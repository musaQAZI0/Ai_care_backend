using AiCare.Application;
using AiCare.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AiCare.Api;

[ApiController]
[Authorize(Roles = "Administrator")]
[Route("api/phase1/email-deliveries")]
public sealed class EmailDeliveryController(CareDbContext db, ITenantContext tenant) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token)
    {
        // Legacy delivery metadata has no branch identifier. Never expose it to branch-scoped staff.
        if (!tenant.IsOrganizationWide || tenant.OrganizationId == Guid.Empty) return Forbid();
        Response.Headers.CacheControl = "no-store";
        if (!db.Database.IsNpgsql()) return StatusCode(503, new { message = "Email delivery history is unavailable." });
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select job_id,status,attempt_count,created_at,updated_at
            from email_deliveries where tenant_id=@tenant
            order by created_at desc,job_id desc limit 100
            """;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "tenant"; parameter.Value = tenant.OrganizationId;
        command.Parameters.Add(parameter);
        var deliveries = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            deliveries.Add(new
            {
                jobId = reader.GetGuid(0), status = reader.GetString(1), attempts = reader.GetInt32(2),
                createdAt = reader.GetFieldValue<DateTimeOffset>(3), updatedAt = reader.GetFieldValue<DateTimeOffset>(4)
            });
        return Ok(deliveries);
    }
}
