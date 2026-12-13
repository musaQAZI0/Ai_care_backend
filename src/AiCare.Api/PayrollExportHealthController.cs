using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AiCare.Api;

[ApiController]
[AllowAnonymous]
[Route("health/payroll-csv-encryption")]
public sealed class PayrollExportHealthController(IConfiguration configuration) : ControllerBase
{
    [HttpGet]
    public IActionResult Get()
    {
        Response.Headers.CacheControl = "no-store";

        var configured = PayrollCsvDocument.Configured(configuration);
        var roundTripSucceeded = false;
        if (configured)
        {
            try
            {
                var probe = RandomNumberGenerator.GetBytes(32);
                var (keyId, protectedProbe) = PayrollCsvDocument.Protect(probe, configuration, "payroll-encryption-health-check");
                var recovered = PayrollCsvDocument.Unprotect(protectedProbe, keyId, configuration, "payroll-encryption-health-check");
                roundTripSucceeded = CryptographicOperations.FixedTimeEquals(probe, recovered);
            }
            catch (Exception exception) when (exception is ArgumentException or CryptographicException)
            {
                roundTripSucceeded = false;
            }
        }

        var ready = configured && roundTripSucceeded;
        return Ok(new
        {
            status = ready ? "ready" : "not_ready",
            encryptionConfigured = configured,
            encryptionRoundTripSucceeded = roundTripSucceeded
        });
    }
}
