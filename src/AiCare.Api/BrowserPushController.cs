using System.Security.Claims;
using System.Text.Json.Serialization;
using AiCare.Application;
using AiCare.Domain;
using AiCare.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AiCare.Api;
[ApiController, Authorize, Route("api/push"), RequestSizeLimit(8192)]
public sealed class BrowserPushController(CareDbContext db, BrowserPushStore store, IConfiguration config, ITenantContext tenant, ICurrentUserContext user) : ControllerBase
{
    [HttpGet("configuration")]
    public IActionResult Configuration()
    {
        var enabled = config.GetValue<bool>("Push:Enabled") && BrowserPushSecurity.Configured(config) &&
            tenant.BranchId is Guid branch && BrowserPushSecurity.BranchAllowed(config, branch);
        Response.Headers.CacheControl = "no-store";
        return Ok(new { enabled, consentVersion = BrowserPushSecurity.ConsentVersion,
            web = enabled ? new { apiKey = config["Push:Web:ApiKey"], appId = config["Push:Web:AppId"], projectId = config["Push:ProjectId"],
                messagingSenderId = config["Push:Web:MessagingSenderId"], vapidPublicKey = config["Push:Web:VapidPublicKey"] } : null });
    }
    [HttpGet("devices")]
    public Task<IActionResult> Devices(CancellationToken ct) => Run(async () => Ok(await store.List(tenant.OrganizationId, user.UserId!.Value, ct)), ct, requireEnabled: false);
    [HttpPut("devices/{id:guid}")]
    public Task<IActionResult> Register(Guid id, BrowserPushRegistration request, CancellationToken ct) => Run(async () =>
    {
        if (id == Guid.Empty || !request.ConsentAccepted || request.ConsentVersion != BrowserPushSecurity.ConsentVersion || !BrowserPushSecurity.FidValid(request.InstallationId))
            return BadRequest(new { message = "Explicit browser consent and a valid registration are required." });
        if (!Guid.TryParse(User.FindFirstValue("sid"), out var session) || tenant.BranchId is not Guid branch) return Forbid();
        await store.Register(id, tenant.OrganizationId, branch, user.UserId!.Value, session, request.InstallationId, ct);
        Audit("push.consent_granted", id); return Ok(new { id, consentVersion = BrowserPushSecurity.ConsentVersion });
    }, ct);
    [HttpPut("devices/{id:guid}/registration")]
    public Task<IActionResult> RefreshRegistration(Guid id, BrowserPushRegistrationUpdate request, CancellationToken ct) => Run(async () =>
    {
        if (id == Guid.Empty || !BrowserPushSecurity.FidValid(request.InstallationId)) return BadRequest();
        if (!Guid.TryParse(User.FindFirstValue("sid"), out var session) || tenant.BranchId is not Guid branch) return Forbid();
        await store.RefreshRegistration(id, tenant.OrganizationId, branch, user.UserId!.Value, session, request.InstallationId, ct);
        Audit("push.registration_refreshed", id); return Ok(new { id });
    }, ct);
    [HttpDelete("devices/{id:guid}")]
    public Task<IActionResult> Disable(Guid id, CancellationToken ct) => Run(async () =>
    {
        if (!await store.Disable(id, tenant.OrganizationId, user.UserId!.Value, ct)) return NotFound();
        Audit("push.consent_removed", id); return NoContent();
    }, ct, requireEnabled: false);
    [HttpPost("devices/{id:guid}/test")]
    public Task<IActionResult> Test(Guid id, BrowserPushTest request, CancellationToken ct) => Run(async () =>
    {
        if (request.RequestId == Guid.Empty) return BadRequest();
        if (!await store.Test(request.RequestId, id, tenant.OrganizationId, user.UserId!.Value, ct)) return NotFound();
        Audit("push.test_queued", id); return Accepted(new { status = "Queued", deliveryConfirmed = false });
    }, ct);
    [HttpGet("devices/{id:guid}/deliveries")]
    public Task<IActionResult> Deliveries(Guid id, CancellationToken ct) => Run(async () => Ok(await store.Deliveries(tenant.OrganizationId, user.UserId!.Value, id, ct)), ct, requireEnabled: false);
    private async Task<IActionResult> Run(Func<Task<IActionResult>> action, CancellationToken ct, bool requireEnabled = true)
    {
        if (user.UserId is null || user.UserId == Guid.Empty) return Unauthorized();
        if (requireEnabled && (!config.GetValue<bool>("Push:Enabled") || !BrowserPushSecurity.Configured(config))) return NotFound();
        if (!requireEnabled && !config.GetValue<bool>("Push:Enabled") && Request.Method == "GET") return Ok(Array.Empty<object>());
        Response.Headers.CacheControl = "no-store";
        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear(); await using var tx = await db.Database.BeginTransactionAsync(ct);
                await store.Exec("select pg_advisory_xact_lock(hashtextextended(@scope,0))", ct, ("scope", $"push:{tenant.OrganizationId}:{user.UserId}"));
                var result = await action();
                if (result is NotFoundResult or ForbidResult or BadRequestResult || result is ObjectResult o && o.StatusCode >= 400) return result;
                await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return result;
            });
        }
        catch (BrowserPushPolicyException e) { return Conflict(new { message = e.Message }); }
        catch (Npgsql.PostgresException e) when (e.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation)
        { return Conflict(new { message = "This browser registration is already in use. Disable its old registration before retrying." }); }
    }
    private void Audit(string action, Guid device) => db.AuditEvents.Add(new AuditEvent(Guid.NewGuid(), action, user.UserName, "BrowserPushDevice", device, DateTimeOffset.UtcNow, tenant.OrganizationId, tenant.BranchId));
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserPushRegistration(string InstallationId, bool ConsentAccepted, string ConsentVersion);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserPushRegistrationUpdate(string InstallationId);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserPushTest(Guid RequestId);
