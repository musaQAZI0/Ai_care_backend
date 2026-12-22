using AiCare.Application;
using AiCare.Domain;
using AiCare.Infrastructure;
using System.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AiCare.Api;

[ApiController]
[Route("api/phase1/data-governance")]
[Authorize(Policy = "Phase1User")]
public sealed class DataGovernanceController(
    CareDbContext db,
    ITenantContext tenant,
    ICurrentUserContext currentUser) : ControllerBase
{
    [HttpGet("retention-policies")]
    public async Task<IActionResult> GetRetentionPolicies(CancellationToken ct)
    {
        if (!IsGovernanceStaff()) return Forbid();
        var policies = await db.RetentionPolicies.AsNoTracking()
            .Where(x => x.OrganizationId == tenant.OrganizationId)
            .OrderBy(x => x.DataCategory)
            .ToListAsync(ct);
        return Ok(policies);
    }

    [HttpPut("retention-policies/{dataCategory}")]
    public async Task<IActionResult> UpsertRetentionPolicy(string dataCategory, UpsertRetentionPolicyRequest request, CancellationToken ct)
    {
        if (!currentUser.IsAdministrator) return Forbid();
        dataCategory = (dataCategory ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(dataCategory)) return BadRequest(new { message = "Data category is required." });
        if (request.RetentionDays < 30 || request.RetentionDays > 36500) return BadRequest(new { message = "Retention days must be between 30 and 36500." });
        if (string.IsNullOrWhiteSpace(request.LegalBasis)) return BadRequest(new { message = "Legal basis is required." });
        if (request.DispositionAction is not ("Review" or "Anonymize" or "Delete")) return BadRequest(new { message = "Disposition action must be Review, Anonymize, or Delete." });
        if (request.ReviewDueAt <= DateTimeOffset.UtcNow) return BadRequest(new { message = "Review due date must be in the future." });

        if (request.CalendarYears is not null && (request.CalendarYears is < 1 or > 100 ||
            request.StartEvent != "CareClosure" || request.DispositionAction != "Review" ||
            string.IsNullOrWhiteSpace(request.ApprovalReference) || dataCategory != "CareRecords"))
            return BadRequest(new { message = "Calendar care retention requires CareRecords, CareClosure, Review and an approval reference." });
        if (request.CalendarYears is null && (request.StartEvent is not null || request.ApprovalReference is not null))
            return BadRequest(new { message = "Calendar retention fields must be supplied together." });
        var existing = await db.RetentionPolicies.FirstOrDefaultAsync(
            x => x.OrganizationId == tenant.OrganizationId && x.DataCategory == dataCategory, ct);
        var policy = new RetentionPolicy(
            existing?.Id ?? Guid.NewGuid(),
            dataCategory,
            request.RetentionDays,
            request.LegalBasis.Trim(),
            request.DispositionAction,
            request.IsActive,
            request.ReviewDueAt,
            DateTimeOffset.UtcNow,
            tenant.OrganizationId,
            tenant.BranchId, request.CalendarYears, request.StartEvent, request.ApprovalReference?.Trim());

        if (existing is null) db.RetentionPolicies.Add(policy);
        else db.Entry(existing).CurrentValues.SetValues(policy);

        AddAudit("governance.retention_policy_updated", nameof(RetentionPolicy), policy.Id);
        await db.SaveChangesAsync(ct);
        return Ok(policy);
    }

    [HttpGet("service-users/{serviceUserId:guid}/retention")]
    public async Task<IActionResult> RetentionStatus(Guid serviceUserId, CancellationToken ct)
    {
        if (!IsGovernanceStaff()) return Forbid();
        var person = await db.ServiceUsers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == serviceUserId && x.OrganizationId == tenant.OrganizationId, ct);
        if (person is null || !tenant.CanAccess(person.OrganizationId, person.BranchId)) return NotFound();
        return Ok(await EvaluateRetention(person, ct));
    }

    private async Task<CareRetentionResult> EvaluateRetention(ServiceUser person, CancellationToken ct)
    {
        if (!IsPostgres()) return new("HoldCheckUnavailable", null);
        var policy = await db.RetentionPolicies.AsNoTracking().FirstOrDefaultAsync(x => x.OrganizationId == tenant.OrganizationId &&
            x.DataCategory == "CareRecords" && (x.BranchId == null || x.BranchId == person.BranchId), ct);
        var record = await db.PersonRecords.AsNoTracking().FirstOrDefaultAsync(x => x.ServiceUserId == person.Id && x.OrganizationId == tenant.OrganizationId, ct);
        if (record?.DischargedAt is DateTimeOffset closure && person.DateOfBirth.AddYears(18) > DateOnly.FromDateTime(closure.UtcDateTime))
            return new("SeparateChildrensScheduleRequired", null);
        if (await db.Incidents.AnyAsync(x => x.OrganizationId == tenant.OrganizationId && x.ServiceUserId == person.Id && x.Status != "Closed", ct))
            return new("OpenIncident", null);
        var lastVisit = await db.Visits.Where(x => x.OrganizationId == tenant.OrganizationId && x.ServiceUserId == person.Id && x.Status != VisitStatus.Cancelled)
            .Select(x => (DateTimeOffset?)x.StartsAt).MaxAsync(ct);
        var lastNote = await db.CareNotes.Where(x => x.OrganizationId == tenant.OrganizationId && x.ServiceUserId == person.Id)
            .Select(x => (DateTimeOffset?)x.CreatedAt).MaxAsync(ct);
        var lastObservation = await db.HealthObservations.Where(x => x.OrganizationId == tenant.OrganizationId && x.ServiceUserId == person.Id)
            .Select(x => (DateTimeOffset?)x.RecordedAt).MaxAsync(ct);
        var lastIncident = await db.Incidents.Where(x => x.OrganizationId == tenant.OrganizationId && x.ServiceUserId == person.Id)
            .Select(x => (DateTimeOffset?)x.ReportedAt).MaxAsync(ct);
        var lastUse = new[] { lastVisit, lastNote, lastObservation, lastIncident }.Max();
        // Unknown hold infrastructure cannot establish disposal/review eligibility.
        var hold = await HasActiveLegalHold(person.Id, ct);
        return CareRetention.Evaluate(policy, person.Status, record?.DischargedAt, record?.AdmittedAt, lastUse, hold, DateTimeOffset.UtcNow);
    }

    [HttpGet("service-users/{serviceUserId:guid}/export")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> ExportSubjectData(Guid serviceUserId, CancellationToken ct)
    {
        if (!IsGovernanceStaff()) return Forbid();
        var person = await db.ServiceUsers.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == serviceUserId && x.OrganizationId == tenant.OrganizationId, ct);
        if (person is null || !tenant.CanAccess(person.OrganizationId, person.BranchId)) return NotFound();
        if (await HasActiveProcessingRestriction(serviceUserId, ct))
            return Conflict(new { message = "A processing restriction prevents direct export. Use the reviewed privacy disclosure workflow." });

        var request = new DataGovernanceRequest(
            Guid.NewGuid(), serviceUserId, "SubjectAccessExport", "Completed", currentUser.UserName,
            "Authorized data subject export", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            tenant.OrganizationId, tenant.BranchId);
        db.DataGovernanceRequests.Add(request);
        AddAudit("governance.subject_exported", nameof(ServiceUser), serviceUserId);
        await db.SaveChangesAsync(ct);

        var payload = new
        {
            generatedAt = DateTimeOffset.UtcNow,
            requestId = request.Id,
            serviceUser = person,
            personRecord = await db.PersonRecords.AsNoTracking().FirstOrDefaultAsync(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId, ct),
            personRecordRevisions = await db.PersonRecordRevisions.AsNoTracking().Where(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId).ToListAsync(ct),
            profileRevisions = await db.ServiceUserProfileRevisions.AsNoTracking().Where(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId).ToListAsync(ct),
            assessments = await db.CareAssessments.AsNoTracking().Where(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId).ToListAsync(ct),
            carePlans = await db.CarePlans.AsNoTracking().Where(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId).ToListAsync(ct),
            risks = await db.RiskAssessments.AsNoTracking().Where(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId).ToListAsync(ct),
            family = await db.FamilyMembers.AsNoTracking().Where(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId).ToListAsync(ct),
            visits = await db.Visits.AsNoTracking().Where(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId).ToListAsync(ct),
            medications = await db.Medications.AsNoTracking().Where(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId).ToListAsync(ct),
            careNotes = await db.CareNotes.AsNoTracking().Where(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId).ToListAsync(ct),
            observations = await db.HealthObservations.AsNoTracking().Where(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId).ToListAsync(ct),
            incidents = await db.Incidents.AsNoTracking().Where(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId).ToListAsync(ct),
            documents = await db.Documents.AsNoTracking().Where(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId).Select(x => new { x.Id, x.FileName, x.Category, x.UploadedBy, x.UploadedAt }).ToListAsync(ct),
            invoices = await db.Invoices.AsNoTracking().Where(x => x.ServiceUserId == serviceUserId && x.OrganizationId == tenant.OrganizationId).ToListAsync(ct)
        };
        return Ok(payload);
    }

    [HttpPost("service-users/{serviceUserId:guid}/anonymize")]
    [TransactionalAction]
    public async Task<IActionResult> Anonymize(Guid serviceUserId, AnonymizeServiceUserRequest request, CancellationToken ct)
    {
        if (!currentUser.IsAdministrator) return Forbid();
        if (!string.Equals(request.Confirmation, "ANONYMIZE", StringComparison.Ordinal))
            return BadRequest(new { message = "Confirmation must exactly equal ANONYMIZE." });
        if (string.IsNullOrWhiteSpace(request.Reason))
            return BadRequest(new { message = "A governance reason is required." });

        if (IsPostgres()) await LockServiceUser(serviceUserId, ct);
        var person = await db.ServiceUsers.FirstOrDefaultAsync(x => x.Id == serviceUserId && x.OrganizationId == tenant.OrganizationId, ct);
        if (person is null || !tenant.CanAccess(person.OrganizationId, person.BranchId)) return NotFound();
        if (await HasActiveLegalHold(serviceUserId, ct))
            return Conflict(new { message = "An active legal hold prevents anonymisation or disposal." });
        if (string.Equals(person.Status, "Active", StringComparison.OrdinalIgnoreCase))
            return Conflict(new { message = "Active service users cannot be anonymized. Complete discharge/closure first." });

        var retention = await EvaluateRetention(person, ct);
        if (!retention.ReviewEligible || await db.RetentionPolicies.AnyAsync(x => x.OrganizationId == tenant.OrganizationId && x.DataCategory == "CareRecords" && x.DispositionAction == "Review", ct))
            return Conflict(new { message = "Retention must permit disposition; elapsed review-only policies do not authorize anonymisation.", retention });

        var now = DateTimeOffset.UtcNow;
        if (await db.Visits.AnyAsync(x => x.OrganizationId == tenant.OrganizationId && x.ServiceUserId == serviceUserId && x.StartsAt > now, ct))
            return Conflict(new { message = "Future visits must be cancelled or completed before anonymisation." });
        if (await db.Incidents.AnyAsync(x => x.OrganizationId == tenant.OrganizationId && x.ServiceUserId == serviceUserId && x.Status != "Closed", ct))
            return Conflict(new { message = "Open incidents must be resolved before anonymisation." });

        var governanceRequest = new DataGovernanceRequest(
            Guid.NewGuid(), serviceUserId, "Anonymization", "Completed", currentUser.UserName,
            request.Reason.Trim(), now, now, tenant.OrganizationId, tenant.BranchId);
        db.DataGovernanceRequests.Add(governanceRequest);

        var anonymousLabel = $"Anonymized-{serviceUserId:N}";
        db.Entry(person).CurrentValues.SetValues(person with
        {
            FullName = anonymousLabel,
            PhoneNumber = "REDACTED",
            EmergencyContact = "REDACTED",
            Address = "REDACTED",
            PhotoUrl = string.Empty,
            Gender = "REDACTED",
            CulturalPreferences = "REDACTED",
            Status = "Anonymized"
        });

        var record = await db.PersonRecords.FirstOrDefaultAsync(x => x.OrganizationId == tenant.OrganizationId && x.ServiceUserId == serviceUserId, ct);
        if (record is not null)
        {
            db.Entry(record).CurrentValues.SetValues(record with
            {
                PreferredName = anonymousLabel,
                Pronouns = "REDACTED",
                HealthIdentifier = "REDACTED",
                GpDetails = "REDACTED",
                PharmacyDetails = "REDACTED",
                LegalRepresentative = "REDACTED",
                CommunicationPassport = "REDACTED",
                PersonalHistory = "REDACTED"
            });
        }

        // Historical snapshots must not retain identifiers removed by this governed action.
        var revisions = await db.PersonRecordRevisions.Where(x => x.OrganizationId == tenant.OrganizationId && x.ServiceUserId == serviceUserId).ToListAsync(ct);
        foreach (var revision in revisions)
            db.Entry(revision).CurrentValues.SetValues(revision with { BeforeJson = null, AfterJson = "{}" });
        var profileRevisions = await db.ServiceUserProfileRevisions.Where(x => x.OrganizationId == tenant.OrganizationId && x.ServiceUserId == serviceUserId).ToListAsync(ct);
        foreach (var revision in profileRevisions)
            db.Entry(revision).CurrentValues.SetValues(revision with { BeforeJson = null, AfterJson = "{}" });

        var family = await db.FamilyMembers.Where(x => x.OrganizationId == tenant.OrganizationId && x.ServiceUserId == serviceUserId).ToListAsync(ct);
        foreach (var member in family)
        {
            db.Entry(member).CurrentValues.SetValues(member with
            {
                FullName = "Anonymized family member",
                Email = $"anonymized-{member.Id:N}@invalid.local",
                Status = "Revoked"
            });
        }
        var familyIds = family.Select(x => x.Id).ToList();
        var familyUsers = await db.AppUsers.Where(x => x.OrganizationId == tenant.OrganizationId && x.FamilyMemberId != null && familyIds.Contains(x.FamilyMemberId.Value)).ToListAsync(ct);
        foreach (var user in familyUsers)
            db.Entry(user).CurrentValues.SetValues(user with { IsActive = false, Email = $"anonymized-{user.Id:N}@invalid.local", UserName = $"anonymized-{user.Id:N}" });

        AddAudit("governance.service_user_anonymized", nameof(ServiceUser), serviceUserId);
        await db.SaveChangesAsync(ct);
        return Ok(new { requestId = governanceRequest.Id, serviceUserId, status = "Anonymized", completedAt = now });
    }

    [HttpGet("requests")]
    public async Task<IActionResult> GetGovernanceRequests(CancellationToken ct)
    {
        if (!IsGovernanceStaff()) return Forbid();
        var requests = await db.DataGovernanceRequests.AsNoTracking()
            .Where(x => x.OrganizationId == tenant.OrganizationId)
            .OrderByDescending(x => x.RequestedAt)
            .Take(250)
            .ToListAsync(ct);
        return Ok(requests);
    }

    private bool IsGovernanceStaff() => currentUser.HasAnyRole(UserRole.Administrator, UserRole.CareManager);

    private Task<bool> HasActiveProcessingRestriction(Guid serviceUserId, CancellationToken ct) =>
        IsPostgres() ? Exists("select exists(select 1 from processing_restrictions where organization_id=@organization and service_user_id=@person and status='Active')", serviceUserId, ct) : Task.FromResult(false);

    private Task<bool> HasActiveLegalHold(Guid serviceUserId, CancellationToken ct) =>
        IsPostgres() ? Exists("select exists(select 1 from legal_holds where organization_id=@organization and status in ('Active','ReleaseRequested') and (service_user_id is null or service_user_id=@person))", serviceUserId, ct) : Task.FromResult(false);

    private bool IsPostgres() => db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;

    private async Task LockServiceUser(Guid serviceUserId, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open) await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = """select "Id" from "ServiceUsers" where "Id"=@person and "OrganizationId"=@organization for update""";
        var organization = command.CreateParameter(); organization.ParameterName = "organization"; organization.Value = tenant.OrganizationId; command.Parameters.Add(organization);
        var person = command.CreateParameter(); person.ParameterName = "person"; person.Value = serviceUserId; command.Parameters.Add(person);
        await command.ExecuteScalarAsync(ct);
    }

    private async Task<bool> Exists(string sql, Guid serviceUserId, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open) await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        var organization = command.CreateParameter(); organization.ParameterName = "organization"; organization.Value = tenant.OrganizationId; command.Parameters.Add(organization);
        var person = command.CreateParameter(); person.ParameterName = "person"; person.Value = serviceUserId; command.Parameters.Add(person);
        return Convert.ToBoolean(await command.ExecuteScalarAsync(ct));
    }

    private void AddAudit(string action, string entityType, Guid entityId) => db.AuditEvents.Add(new AuditEvent(
        Guid.NewGuid(), action, currentUser.UserName, entityType, entityId, DateTimeOffset.UtcNow,
        tenant.OrganizationId, tenant.BranchId));
}

public sealed record UpsertRetentionPolicyRequest(
    int RetentionDays,
    string LegalBasis,
    string DispositionAction,
    bool IsActive,
    DateTimeOffset ReviewDueAt,
    int? CalendarYears = null,
    string? StartEvent = null,
    string? ApprovalReference = null);

public sealed record AnonymizeServiceUserRequest(string Confirmation, string Reason);
