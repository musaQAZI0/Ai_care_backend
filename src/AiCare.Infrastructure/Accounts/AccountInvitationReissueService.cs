using System.Security.Cryptography;
using System.Text;
using AiCare.Application.Accounts;
using AiCare.Application.Email;
using AiCare.Domain;
using Microsoft.EntityFrameworkCore;

namespace AiCare.Infrastructure.Accounts;

public sealed record InvitationReissueResult(Guid InvitationId, Guid UserId, DateTimeOffset ExpiresAt, bool Replayed, string Submission);

// Only the winning transaction holds a payload, in memory. A committed replay never sends.
public sealed class AccountInvitationReissueService(CareDbContext db, IAccountInvitationEmailSender sender)
{
    public async Task<List<EligibleInvitation>> ListEligibleAsync(Guid organization, Guid actor, CancellationToken ct)
    {
        if (organization == Guid.Empty || actor == Guid.Empty || !await db.AppUsers.AnyAsync(u => u.Id == actor && u.OrganizationId == organization && u.IsActive && u.Role == UserRole.Administrator, ct))
            throw new UnauthorizedAccessException();
        var now = DateTimeOffset.UtcNow;
        return await db.Database.SqlQuery<EligibleInvitation>($"""
            select i.id as "InvitationId", i.role as "Role", i.status as "Status", i.expires_at as "ExpiresAt"
            from account_invitations i join "AppUsers" u on u."Id"=i.user_id
            where i.organization_id={organization} and u."OrganizationId"={organization} and not u."IsActive"
              and u."Email"=i.email and u."Role"=i.role
              and i.role in ('Administrator','CareManager','CareCoordinator','CareWorker')
              and (i.status='Failed' or (i.status in ('Pending','Sent','Expired') and i.expires_at<={now}))
              and not exists (select 1 from account_invitations other where other.user_id=i.user_id and other.id<>i.id
                and other.status in ('Accepted','Pending','Sent'))
            order by i.created_at, i.id limit 100
            """).ToListAsync(ct);
    }

    public async Task<InvitationReissueResult> ReissueAsync(Guid organization, Guid actor, string actorName,
        Guid invitation, Guid request, string reconciliation, string frontend, CancellationToken ct)
    {
        if (organization == Guid.Empty || actor == Guid.Empty || invitation == Guid.Empty || request == Guid.Empty || reconciliation != "ProviderReconciled")
            throw new InvalidOperationException("A stable request identifier and provider reconciliation attestation are required.");
        var raw = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        var replacement = Guid.NewGuid();
        var expiry = DateTimeOffset.UtcNow.AddHours(48);
        var outcome = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Serialize the request identity even if a conflicting caller names another source.
            await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({request.ToString()},0))", ct);
            if (!await db.AppUsers.AnyAsync(u => u.Id == actor && u.OrganizationId == organization && u.IsActive && u.Role == UserRole.Administrator, ct))
                throw new InvalidOperationException("An active organization-wide administrator is required.");
            var prior = await db.Database.SqlQuery<ReissueRow>($"""
                select organization_id as "Organization",actor_id as "Actor",source_id as "Source",
                  replacement_id as "Replacement",user_id as "UserId",expires_at as "ExpiresAt"
                from account_invitation_reissues where request_id={request}
                """).SingleOrDefaultAsync(ct);
            if (prior is not null)
            {
                if (prior.Organization != organization || prior.Actor != actor || prior.Source != invitation)
                    throw new InvalidOperationException("Reissue request conflicts with an existing request.");
                await tx.CommitAsync(ct);
                return (Result: new InvitationReissueResult(prior.Replacement, prior.UserId, prior.ExpiresAt, true, "PreviouslyCommitted"), Payload: (AccountInvitationEmailRequest?)null);
            }
            // Committed request recovery must remain available if delivery configuration changes.
            var source = await db.Database.SqlQuery<SourceRow>($"""
                select id as "Id",user_id as "UserId",email as "Email",role as "Role",status as "Status",
                  expires_at as "ExpiresAt",branch_id as "BranchId"
                from account_invitations where id={invitation} and organization_id={organization} for update
                """).SingleOrDefaultAsync(ct) ?? throw new InvalidOperationException("Invitation is unavailable.");
            var now = DateTimeOffset.UtcNow;
            if (source.Status != "Failed" && !(source.Status is "Pending" or "Sent" or "Expired" && source.ExpiresAt <= now))
                throw new InvalidOperationException("Only failed or expired invitations can be reissued.");
            var user = await db.AppUsers.FromSqlInterpolated($"""select * from "AppUsers" where "Id"={source.UserId} for update""").AsNoTracking().SingleAsync(ct);
            if (user.IsActive || user.OrganizationId != organization || user.Email != source.Email || user.Role.ToString() != source.Role ||
                user.Role is not (UserRole.Administrator or UserRole.CareManager or UserRole.CareCoordinator or UserRole.CareWorker))
                throw new InvalidOperationException("Invitation no longer matches an eligible inactive staff account.");
            if (await db.Database.SqlQuery<int>($"""
                select count(*)::int as "Value" from account_invitations where user_id={source.UserId}
                  and id<>{invitation} and (status='Accepted' or status in ('Pending','Sent'))
                """).SingleAsync(ct) != 0)
                throw new InvalidOperationException("Another active or accepted invitation exists.");
                if (!Uri.TryCreate(frontend, UriKind.Absolute, out var origin) || origin.Scheme is not ("https" or "http") || origin.Query != "" || origin.Fragment != "")
                    throw new AccountInvitationDeliveryException("Invitation frontend URL is unavailable.");
                sender.ValidateConfiguration();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                update account_invitations set status='Revoked',revoked_at={now},revoked_by_user_id={actor},
                  revoked_by={actorName},revocation_reason='Superseded by governed invitation reissue' where id={invitation}
                """, ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into account_invitations(id,user_id,token_hash,email,role,status,expires_at,created_at,created_by_user_id,created_by,organization_id,branch_id)
                values({replacement},{source.UserId},{hash},{source.Email},{source.Role},'Sent',{expiry},{now},{actor},{actorName},{organization},{source.BranchId})
                """, ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into account_invitation_reissues(request_id,organization_id,actor_id,source_id,replacement_id,user_id,expires_at,reconciliation)
                values({request},{organization},{actor},{invitation},{replacement},{source.UserId},{expiry},{reconciliation})
                """, ct);
            db.AuditEvents.Add(new AuditEvent(Guid.NewGuid(), "account.invitation_reissued", actorName, nameof(AppUser), source.UserId, now, organization, source.BranchId ?? TenantDefaults.BranchId));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (Result: new InvitationReissueResult(replacement, source.UserId, expiry, false, "Submitted"),
                Payload: (AccountInvitationEmailRequest?)new AccountInvitationEmailRequest(replacement, organization, user.UserName, source.Email,
                    $"{frontend.TrimEnd('/')}/staff/activate?token={Uri.EscapeDataString(raw)}", expiry, source.Role));
        });
        if (outcome.Payload is null) return outcome.Result;
        try { await sender.SendAsync(outcome.Payload, ct); }
        catch (Exception)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await new AccountInvitationStore(db).MarkQueueFailedAsync(outcome.Result.InvitationId, "ReissueSubmissionUnconfirmed", timeout.Token);
            return outcome.Result with { Submission = "Unconfirmed" };
        }
        return outcome.Result;
    }

    private sealed class SourceRow
    {
        public Guid Id { get; set; } public Guid UserId { get; set; } public string Email { get; set; } = "";
        public string Role { get; set; } = ""; public string Status { get; set; } = "";
        public DateTimeOffset ExpiresAt { get; set; } public Guid? BranchId { get; set; }
    }
    private sealed class ReissueRow
    {
        public Guid Organization { get; set; } public Guid Actor { get; set; } public Guid Source { get; set; }
        public Guid Replacement { get; set; } public Guid UserId { get; set; } public DateTimeOffset ExpiresAt { get; set; }
    }
}

public sealed class EligibleInvitation
{
    public Guid InvitationId { get; set; }
    public string Role { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}
