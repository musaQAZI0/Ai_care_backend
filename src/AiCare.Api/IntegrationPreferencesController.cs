using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using AiCare.Application;
using AiCare.Domain;
using AiCare.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AiCare.Api;

[ApiController, Authorize(Roles = "Administrator")]
[Route("api/phase1/integration-preferences")]
public sealed class IntegrationPreferencesController(CareDbContext db, ITenantContext tenant, ICurrentUserContext user) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken token)
    {
        if (!tenant.IsOrganizationWide || tenant.OrganizationId == Guid.Empty) return Forbid();
        Response.Headers.CacheControl = "no-store";
        var rows = await db.Database.SqlQuery<IntegrationPreferencesRequest>($"""
            select accounting_product as "AccountingProduct",accounting_other as "AccountingOther",
              accounting_version as "AccountingVersion",payroll_product as "PayrollProduct",
              backup_provider as "BackupProvider",backup_destination as "BackupDestination",
              backup_region as "BackupRegion",revision as "Revision"
            from integration_preferences where organization_id={tenant.OrganizationId}
            """).ToListAsync(token);
        return Ok(rows.SingleOrDefault() ?? new IntegrationPreferencesRequest());
    }

    [HttpPut]
    public async Task<IActionResult> Save(IntegrationPreferencesRequest request, CancellationToken token)
    {
        if (!tenant.IsOrganizationWide || tenant.OrganizationId == Guid.Empty) return Forbid();
        if (request.AccountingProduct is not ("Undecided" or "Sage50Accounts" or "GnuCash" or "Other" or "None") ||
            request.BackupProvider is not ("Undecided" or "S3" or "AzureBlob" or "GoogleCloudStorage" or "Other"))
            return BadRequest(new { message = "Choose a supported option or Other." });
        if (request.AccountingProduct == "Other" && string.IsNullOrWhiteSpace(request.AccountingOther))
            return BadRequest(new { message = "Name the accounting product." });
        if (request.BackupProvider == "Other" && string.IsNullOrWhiteSpace(request.BackupDestination))
            return BadRequest(new { message = "Name the proposed backup destination." });
        return await db.Database.CreateExecutionStrategy().ExecuteAsync<IActionResult>(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            // This is a selection record only. It never creates connectors, jobs or cloud resources.
            var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into integration_preferences(organization_id,accounting_product,accounting_other,accounting_version,
                    payroll_product,backup_provider,backup_destination,backup_region,revision)
                select {tenant.OrganizationId},{request.AccountingProduct},{request.AccountingOther.Trim()},
                    {request.AccountingVersion.Trim()},{request.PayrollProduct.Trim()},{request.BackupProvider},
                    {request.BackupDestination.Trim()},{request.BackupRegion.Trim()},1
                where {request.Revision}=0
                on conflict(organization_id) do nothing
                """, token);
            if (changed == 0 && request.Revision > 0)
                changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    update integration_preferences set accounting_product={request.AccountingProduct},
                        accounting_other={request.AccountingOther.Trim()},accounting_version={request.AccountingVersion.Trim()},
                        payroll_product={request.PayrollProduct.Trim()},backup_provider={request.BackupProvider},
                        backup_destination={request.BackupDestination.Trim()},backup_region={request.BackupRegion.Trim()},
                        revision=revision+1,updated_at=now()
                    where organization_id={tenant.OrganizationId} and revision={request.Revision}
                    """, token);
            if (changed == 0) return Conflict(new { message = "Selections changed. Reload before saving." });
            db.AuditEvents.Add(new AuditEvent(Guid.NewGuid(), "admin.integration_preferences_saved", user.UserName,
                "Organization", tenant.OrganizationId, DateTimeOffset.UtcNow, tenant.OrganizationId,
                tenant.BranchId ?? TenantDefaults.BranchId));
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return Ok(request with { Revision = request.Revision + 1 });
        });
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IntegrationPreferencesRequest
{
    [Required, MaxLength(30)] public string AccountingProduct { get; init; } = "Undecided";
    [Required(AllowEmptyStrings = true), MaxLength(100)] public string AccountingOther { get; init; } = "";
    [Required(AllowEmptyStrings = true), MaxLength(100)] public string AccountingVersion { get; init; } = "";
    [Required(AllowEmptyStrings = true), MaxLength(100)] public string PayrollProduct { get; init; } = "";
    [Required, MaxLength(30)] public string BackupProvider { get; init; } = "Undecided";
    [Required(AllowEmptyStrings = true), MaxLength(100)] public string BackupDestination { get; init; } = "";
    [Required(AllowEmptyStrings = true), MaxLength(100)] public string BackupRegion { get; init; } = "";
    [Range(0, int.MaxValue - 1)] public int Revision { get; init; }
}
