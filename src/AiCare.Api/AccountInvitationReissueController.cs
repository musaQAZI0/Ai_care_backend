using AiCare.Application;
using AiCare.Application.Accounts;
using AiCare.Infrastructure.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AiCare.Api;

[ApiController]
[Authorize(Roles = "Administrator")]
[Route("api/phase1/account-invitations")]
public sealed class AccountInvitationReissueController(AccountInvitationReissueService reissues, ITenantContext tenant,
    ICurrentUserContext user, IConfiguration configuration) : ControllerBase
{
    [HttpGet("reissue-eligible")]
    public async Task<IActionResult> Eligible(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!user.IsAdministrator || !tenant.IsOrganizationWide || tenant.OrganizationId == Guid.Empty || user.UserId is not { } actor || actor == Guid.Empty) return Forbid();
        try { return Ok(await reissues.ListEligibleAsync(tenant.OrganizationId, actor, ct)); }
        catch (UnauthorizedAccessException) { return Forbid(); }
    }

    [HttpPost("{id:guid}/reissue")]
    public async Task<IActionResult> Reissue(Guid id, ReissueAccountInvitationRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!user.IsAdministrator || !tenant.IsOrganizationWide || tenant.OrganizationId == Guid.Empty || user.UserId is not { } actor || actor == Guid.Empty) return Forbid();
        try
        {
            var result = await reissues.ReissueAsync(tenant.OrganizationId, actor, user.UserName, id, request.RequestId,
                request.Reconciliation, configuration["Frontend:BaseUrl"] ?? "", ct);
            return Ok(result);
        }
        catch (AccountInvitationDeliveryException) { return StatusCode(503, new { message = "Invitation delivery configuration is unavailable." }); }
        catch (InvalidOperationException ex) { return Conflict(new { message = ex.Message }); }
    }
}

public sealed record ReissueAccountInvitationRequest(Guid RequestId, string Reconciliation);
