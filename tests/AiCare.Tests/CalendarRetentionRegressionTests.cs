using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AiCare.Domain;
using AiCare.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AiCare.Tests;

[Collection("Postgres regression")]
public sealed class CalendarRetentionRegressionTests(PostgresRegressionFactory factory) : IClassFixture<PostgresRegressionFactory>
{
    [Fact]
    public async Task MigratedPolicyEnforcesCalendarReviewScopeHoldsAndDispositionGuard()
    {
        await factory.EnsureClinicalSeedAsync();
        using var admin = factory.CreateClient();
        using var login = await admin.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "Admin123!" });
        login.EnsureSuccessStatusCode();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
        using var save = await admin.PutAsJsonAsync("/api/phase1/data-governance/retention-policies/CareRecords", new
        {
            retentionDays = 2922, calendarYears = 8, startEvent = "CareClosure", approvalReference = "Synthetic approval",
            legalBasis = "Synthetic care schedule", dispositionAction = "Review", isActive = true, reviewDueAt = DateTimeOffset.UtcNow.AddYears(1)
        });
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var personId = Guid.NewGuid();
        var foreignId = Guid.NewGuid();
        var closure = DateTimeOffset.UtcNow.AddYears(-9);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
            var sample = await db.ServiceUsers.FirstAsync();
            db.ServiceUsers.Add(sample with { Id = personId, FullName = "Synthetic retention person", Status = "Discharged", DateOfBirth = new DateOnly(1950, 1, 1) });
            db.ServiceUsers.Add(sample with { Id = foreignId, FullName = "Synthetic other tenant", OrganizationId = Guid.NewGuid(), BranchId = Guid.NewGuid() });
            db.PersonRecords.Add(new PersonRecord(Guid.NewGuid(), personId, "Synthetic", "", "", "", "", "", "", "", "", "", "", "", "",
                closure.AddYears(-1), closure, closure, TenantDefaults.OrganizationId, TenantDefaults.BranchId));
            await db.SaveChangesAsync();
        }
        var route = $"/api/phase1/data-governance/service-users/{personId}/retention";
        var evaluated = await admin.GetFromJsonAsync<JsonElement>(route);
        Assert.True(evaluated.GetProperty("reviewEligible").GetBoolean());
        Assert.Equal(closure.AddYears(8).ToUnixTimeSeconds(), evaluated.GetProperty("reviewEligibleAt").GetDateTimeOffset().ToUnixTimeSeconds());
        using var foreign = await admin.GetAsync($"/api/phase1/data-governance/service-users/{foreignId}/retention");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(route)).StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
            var person = await db.ServiceUsers.SingleAsync(x => x.Id == personId);
            db.Entry(person).CurrentValues.SetValues(person with { DateOfBirth = DateOnly.FromDateTime(closure.UtcDateTime).AddYears(-17) });
            await db.SaveChangesAsync();
        }
        evaluated = await admin.GetFromJsonAsync<JsonElement>(route);
        Assert.Equal("SeparateChildrensScheduleRequired", evaluated.GetProperty("status").GetString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
            var person = await db.ServiceUsers.SingleAsync(x => x.Id == personId);
            db.Entry(person).CurrentValues.SetValues(person with { DateOfBirth = new DateOnly(1950, 1, 1), Status = "Active" });
            await db.SaveChangesAsync();
        }
        evaluated = await admin.GetFromJsonAsync<JsonElement>(route);
        Assert.False(evaluated.GetProperty("reviewEligible").GetBoolean());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
            var person = await db.ServiceUsers.SingleAsync(x => x.Id == personId);
            db.Entry(person).CurrentValues.SetValues(person with { Status = "Discharged" });
            var record = await db.PersonRecords.SingleAsync(x => x.ServiceUserId == personId);
            db.Entry(record).CurrentValues.SetValues(record with { DischargedAt = null });
            await db.SaveChangesAsync();
        }
        evaluated = await admin.GetFromJsonAsync<JsonElement>(route);
        Assert.Equal("ClosureUnverified", evaluated.GetProperty("status").GetString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
            var record = await db.PersonRecords.SingleAsync(x => x.ServiceUserId == personId);
            db.Entry(record).CurrentValues.SetValues(record with { DischargedAt = closure });
            db.Incidents.Add(new Incident(Guid.NewGuid(), personId, null, "Synthetic", "Low", "Synthetic post-closure activity", "Closed",
                closure.AddDays(1), TenantDefaults.OrganizationId, TenantDefaults.BranchId));
            await db.SaveChangesAsync();
        }
        evaluated = await admin.GetFromJsonAsync<JsonElement>(route);
        Assert.Equal("OperationalUseAfterClosure", evaluated.GetProperty("status").GetString());
        // Review eligibility cannot be used as authority to erase the underlying record.
        using var disposition = await admin.PostAsJsonAsync($"/api/phase1/data-governance/service-users/{personId}/anonymize", new
        { confirmation = "ANONYMIZE", reason = "Synthetic review-only guard check" });
        Assert.False(disposition.IsSuccessStatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
            Assert.Equal("Synthetic retention person", (await db.ServiceUsers.SingleAsync(x => x.Id == personId)).FullName);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into legal_holds(id,organization_id,branch_id,service_user_id,scope,reason,authority,review_due_at,created_by)
                values({Guid.NewGuid()},{TenantDefaults.OrganizationId},{TenantDefaults.BranchId},{personId},'All person records','Synthetic hold','Synthetic authority',now()+interval '30 days','Synthetic operator')
                """);
        }
        evaluated = await admin.GetFromJsonAsync<JsonElement>(route);
        Assert.Equal("LegalHold", evaluated.GetProperty("status").GetString());
        Assert.False(evaluated.GetProperty("reviewEligible").GetBoolean());
    }
}
