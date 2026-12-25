using System.Net.Mail;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace AiCare.Infrastructure;

public sealed class ProductionConfigurationValidationService(
    IConfiguration configuration,
    IHostEnvironment environment) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        RenderVercelTestConfiguration.Normalize(configuration, environment.EnvironmentName);
        ProductionConfigurationValidator.Validate(configuration, environment.EnvironmentName);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class ProductionConfigurationValidator
{
    public static void Validate(IConfiguration configuration, string environmentName)
    {
        if (!string.Equals(environmentName, Environments.Production, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var errors = new List<string>();
        if (configuration.GetValue<bool>("Push:Enabled"))
        {
            if (!BrowserPushSecurity.Configured(configuration)) errors.Add("Push requires valid Firebase web settings and a separate FID-encryption key.");
            if (!BrowserPushSecurity.AllBranchesAllowed(configuration) && !configuration.GetSection("Push:AllowedBranchIds").GetChildren().Any(x => Guid.TryParse(x.Value, out var id) && id != Guid.Empty))
                errors.Add("Push requires an explicit approved branch allow-list or explicit all-branch approval.");
        }
        if (configuration.GetValue<bool>("PilotSeed:Enabled"))
            errors.Add("PilotSeed:Enabled must be false in Production.");
        if (configuration.GetValue<bool>("Integrations:SandboxEnabled"))
            errors.Add("Integrations:SandboxEnabled must be false in Production.");
        if (configuration.GetValue<bool>("EmailQueue:Enabled"))
        {
            RequireHttpsUrl(configuration["EmailQueue:QueueUrl"], "EmailQueue:QueueUrl", errors);
            RequireHttpsUrl(configuration["EmailQueue:DeadLetterQueueUrl"], "EmailQueue:DeadLetterQueueUrl", errors);
            Require(configuration["Resend:WebhookSigningSecret"], "Resend:WebhookSigningSecret", errors);
        }

        Require(configuration.GetConnectionString("DefaultConnection"), "ConnectionStrings:DefaultConnection", errors);
        Require(configuration["JwtOptions:Issuer"], "JwtOptions:Issuer", errors);
        Require(configuration["JwtOptions:Audience"], "JwtOptions:Audience", errors);

        var signingKey = configuration["JwtOptions:SigningKey"];
        Require(signingKey, "JwtOptions:SigningKey", errors);
        if (!string.IsNullOrWhiteSpace(signingKey) && Encoding.UTF8.GetByteCount(signingKey) < 32)
        {
            errors.Add("JwtOptions:SigningKey must contain at least 32 bytes of secret material.");
        }
        if (LooksLikePlaceholder(signingKey))
        {
            errors.Add("JwtOptions:SigningKey must not use a placeholder/default value.");
        }

        var storageProvider = configuration["Storage:Provider"];
        if (!string.Equals(storageProvider, "Supabase", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("Storage:Provider must be Supabase in Production.");
        }

        var supabaseUrl = configuration["Supabase:Url"];
        RequireHttpsUrl(supabaseUrl, "Supabase:Url", errors);
        var serviceRoleKey = configuration["Supabase:ServiceRoleKey"];
        Require(serviceRoleKey, "Supabase:ServiceRoleKey", errors);
        if (LooksLikePlaceholder(serviceRoleKey))
        {
            errors.Add("Supabase:ServiceRoleKey must not use a placeholder/default value.");
        }
        Require(configuration["Supabase:Bucket"], "Supabase:Bucket", errors);
        if (!string.IsNullOrWhiteSpace(configuration["Supabase:PublicFileBaseUrl"]))
        {
            errors.Add("Supabase:PublicFileBaseUrl must be empty in Production so care documents use short-lived signed URLs.");
        }

        var origins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        var configuredOrigins = origins.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        if (configuredOrigins.Length == 0)
        {
            errors.Add("Cors:AllowedOrigins must contain at least one Production origin.");
        }
        foreach (var origin in configuredOrigins)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                uri.IsLoopback)
            {
                errors.Add("Cors:AllowedOrigins may contain only non-loopback HTTPS origins in Production.");
                break;
            }
        }

        RequireHttpsUrl(configuration["FamilyPortal:FrontendBaseUrl"], "FamilyPortal:FrontendBaseUrl", errors);

        if (configuration.GetValue<bool>("Email:RequiredInProduction"))
        {
            if (!configuration.GetValue<bool>("Email:Enabled"))
            {
                errors.Add("Email:Enabled must be true when Email:RequiredInProduction is enabled.");
            }
            var resendKey = configuration["Resend:ApiKey"];
            Require(resendKey, "Resend:ApiKey", errors);
            if (LooksLikePlaceholder(resendKey)) errors.Add("Resend:ApiKey must not use a placeholder/default value.");
            ValidateEmailAddress(configuration["Resend:FromAddress"], "Resend:FromAddress", true, errors);
            ValidateEmailAddress(configuration["Resend:ReplyToAddress"], "Resend:ReplyToAddress", false, errors);
        }

        if (string.Equals(configuration["Demo:Enabled"], "true", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("Demo:Enabled must be false in Production.");
        }

        if (!configuration.GetValue<bool>("Monitoring:Enabled"))
        {
            errors.Add("Monitoring:Enabled must be true in Production.");
        }
        if(!configuration.GetValue<bool>("Monitoring:DurableAlertsEnabled"))
            errors.Add("Monitoring:DurableAlertsEnabled must be true in Production.");
        if(!ProductionAlertPrivacy.IsDestination(configuration["Monitoring:AlertWebhookUrl"],out _))
            errors.Add("Monitoring:AlertWebhookUrl must be a non-loopback HTTPS URL without user information or fragments.");
        Require(configuration["Monitoring:Provider"], "Monitoring:Provider", errors);
        Require(configuration["Monitoring:AlertContact"], "Monitoring:AlertContact", errors);

        if (configuration.GetValue<bool>("MedicationSafety:EmarProductionEnabled"))
        {
            if (!Guid.TryParse(configuration["MedicationSafety:PilotBranchId"], out var pilotBranchId) || pilotBranchId == Guid.Empty)
            {
                errors.Add("MedicationSafety:PilotBranchId must identify the approved pilot branch when eMAR is enabled.");
            }
            Require(configuration["MedicationSafety:ClinicalSafetyOfficer"], "MedicationSafety:ClinicalSafetyOfficer", errors);
            Require(configuration["MedicationSafety:MedicationSafetyLead"], "MedicationSafety:MedicationSafetyLead", errors);
            Require(configuration["MedicationSafety:ClinicalSafetyCaseReference"], "MedicationSafety:ClinicalSafetyCaseReference", errors);
            Require(configuration["MedicationSafety:MedicationUatEvidenceReference"], "MedicationSafety:MedicationUatEvidenceReference", errors);
        }

        if (!configuration.GetValue<bool>("Backup:RestoreTested"))
        {
            errors.Add("Backup:RestoreTested must be true before Production pilot use.");
        }
        Require(configuration["Backup:Provider"], "Backup:Provider", errors);
        Require(configuration["Backup:Schedule"], "Backup:Schedule", errors);
        Require(configuration["Backup:RestoreRunbookUrl"], "Backup:RestoreRunbookUrl", errors);
        Require(configuration["Backup:Rpo"], "Backup:Rpo", errors);
        Require(configuration["Backup:Rto"], "Backup:Rto", errors);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "Invalid production configuration: " + string.Join(" ", errors.Distinct(StringComparer.Ordinal)));
        }
    }

    private static void Require(string? value, string key, ICollection<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{key} is required in Production.");
        }
    }

    private static void ValidateEmailAddress(string? value, string key, bool required, ICollection<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required) errors.Add($"{key} is required in Production.");
            return;
        }

        if (!MailAddress.TryCreate(value, out _))
            errors.Add($"{key} must be a valid email address in Production.");
    }

    private static void RequireHttpsUrl(string? value, string key, ICollection<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{key} is required in Production.");
            return;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            uri.IsLoopback)
        {
            errors.Add($"{key} must be a non-loopback HTTPS URL in Production.");
        }
    }

    private static bool LooksLikePlaceholder(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Trim().ToLowerInvariant();
        return normalized.Contains("change-me", StringComparison.Ordinal) ||
               normalized.Contains("change_me", StringComparison.Ordinal) ||
               normalized.Contains("changeme", StringComparison.Ordinal) ||
               normalized.Contains("your_", StringComparison.Ordinal) ||
               normalized.Contains("placeholder", StringComparison.Ordinal) ||
               normalized.Contains("example-secret", StringComparison.Ordinal) ||
               normalized == "secret";
    }
}
