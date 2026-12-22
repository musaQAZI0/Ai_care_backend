using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AiCare.Api;
using AiCare.Application.Email;
using AiCare.Domain;
using AiCare.Infrastructure;
using AiCare.Infrastructure.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AiCare.Tests;

[Collection("Postgres regression")]
public sealed class IntegrationPreferencesRegressionTests(PostgresRegressionFactory factory) : IClassFixture<PostgresRegressionFactory>
{
    [Fact]
    public async Task BranchStaffCannotReadOrChangeOrganizationSelectionsOrEmailHistory()
    {
        var name = $"synthetic.integration.manager.{Guid.NewGuid():N}";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
            db.AppUsers.Add(new AppUser(Guid.NewGuid(), name, $"{name}@example.invalid", PasswordHasher.HashPassword("Admin123!"),
                UserRole.CareManager, true, TenantDefaults.OrganizationId, TenantDefaults.BranchId));
            await db.SaveChangesAsync();
        }
        using var manager = factory.CreateClient();
        using var login = await manager.PostAsJsonAsync("/api/auth/login", new { userName = name, password = "Admin123!" });
        login.EnsureSuccessStatusCode();
        manager.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync("/api/phase1/integration-preferences")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PutAsJsonAsync("/api/phase1/integration-preferences", new IntegrationPreferencesRequest())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync("/api/phase1/email-deliveries")).StatusCode);
    }

    [Fact]
    public async Task ChoicesAreTenantScopedVersionedAuditedAndDoNotActivateAnything()
    {
        using var admin = factory.CreateClient();
        using var login = await admin.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "Admin123!" });
        login.EnsureSuccessStatusCode();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
        const string route = "/api/phase1/integration-preferences";
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(route)).StatusCode);
        long connectorsBefore;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
            connectorsBefore = await db.Database.SqlQuery<long>($"select count(*) as \"Value\" from integration_connectors where organization_id={TenantDefaults.OrganizationId}").SingleAsync();
        }
        var before = await admin.GetFromJsonAsync<IntegrationPreferencesRequest>(route);
        Assert.NotNull(before);
        Assert.Equal("Undecided", before.AccountingProduct);
        var choice = before with { AccountingProduct = "Sage50Accounts", AccountingVersion = "Synthetic test edition", PayrollProduct = "Customer-selected CSV", BackupProvider = "Other", BackupDestination = "Synthetic archive", BackupRegion = "Synthetic approved region" };
        using var saved = await admin.PutAsJsonAsync(route, choice);
        saved.EnsureSuccessStatusCode();
        var current = await saved.Content.ReadFromJsonAsync<IntegrationPreferencesRequest>();
        Assert.Equal(1, current!.Revision);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync(route, choice)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(route, choice with { AccountingProduct = "Unsupported" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(route, new { apiKey = "synthetic-unknown-property" })).StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into integration_preferences(organization_id,accounting_product,accounting_other,accounting_version,
                  payroll_product,backup_provider,backup_destination,backup_region,revision)
                values({Guid.NewGuid()},'Other','Foreign synthetic','','','Undecided','','',1)
                """);
            Assert.True(await db.AuditEvents.AnyAsync(x => x.Action == "admin.integration_preferences_saved" && x.OrganizationId == TenantDefaults.OrganizationId));
            Assert.Equal(connectorsBefore, await db.Database.SqlQuery<long>($"select count(*) as \"Value\" from integration_connectors where organization_id={TenantDefaults.OrganizationId}").SingleAsync());
        }
        var read = await admin.GetFromJsonAsync<IntegrationPreferencesRequest>(route);
        Assert.Equal("Sage50Accounts", read!.AccountingProduct);
        using var updated = await admin.PutAsJsonAsync(route, current with { AccountingProduct = "GnuCash" });
        updated.EnsureSuccessStatusCode();
        Assert.Equal(2, (await updated.Content.ReadFromJsonAsync<IntegrationPreferencesRequest>())!.Revision);
    }

    [Fact]
    public async Task DeliveryHistoryExcludesOtherTenantsAndSensitiveMetadata()
    {
        var ownJob = Guid.NewGuid(); var foreignJob = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var store = new EmailDeliveryStore(scope.ServiceProvider.GetRequiredService<CareDbContext>());
            EmailJobV1 Job(Guid id, Guid tenant) => new(1, id, id.ToString("N"), tenant, "account-invitation", "Synthetic",
                "synthetic@example.invalid", "https://example.invalid/activation-secret", DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow, "synthetic");
            await store.TryStartAsync(Job(ownJob, TenantDefaults.OrganizationId), default);
            await store.TryStartAsync(Job(foreignJob, Guid.NewGuid()), default);
        }
        using var admin = factory.CreateClient();
        using var login = await admin.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "Admin123!" });
        login.EnsureSuccessStatusCode();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
        using var response = await admin.GetAsync("/api/phase1/email-deliveries");
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl!.NoStore);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(ownJob.ToString(), body);
        Assert.DoesNotContain(foreignJob.ToString(), body);
        Assert.DoesNotContain("recipient", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example.invalid", body);
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/phase1/email-deliveries")).StatusCode);
    }
}
