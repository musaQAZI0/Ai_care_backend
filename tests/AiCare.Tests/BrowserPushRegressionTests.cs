using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AiCare.Domain;
using AiCare.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AiCare.Tests;
[Collection("Postgres regression")]
public sealed class BrowserPushRegressionTests(PostgresRegressionFactory factory) : IClassFixture<PostgresRegressionFactory>
{
    [Fact]
    public async Task BrowserPushEnforcesConsentIsolationRetryScopeAndSessionRevocation()
    {
        await factory.EnsureClinicalSeedAsync();
        var config = factory.Services.GetRequiredService<IConfiguration>();
        var settings = new Dictionary<string, string?>
        {
            ["Push:Enabled"] = "true", ["Push:AllowedBranchIds:0"] = TenantDefaults.BranchId.ToString(),
            ["Push:ProjectId"] = "synthetic-project", ["Push:Web:ApiKey"] = "synthetic-public-setting", ["Push:Web:AppId"] = "synthetic-app",
            ["Push:Web:MessagingSenderId"] = "synthetic-sender", ["Push:Web:VapidPublicKey"] = "synthetic-public-setting",
            ["Push:ActiveKeyId"] = "synthetic", ["Push:EncryptionKeys:synthetic"] = Convert.ToBase64String(Enumerable.Repeat((byte)33, 32).ToArray())
        };
        var previous = settings.Keys.ToDictionary(key => key, key => config[key]);
        try
        {
            Guid workerUser; string name; string otherName; Guid visitId;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CareDbContext>(); var visit = await db.Visits.FirstAsync(); visitId = visit.Id;
                workerUser = Guid.NewGuid(); name = "push.synthetic." + workerUser.ToString("N");
                var otherId = Guid.NewGuid(); otherName = "push.other." + otherId.ToString("N");
                db.AppUsers.Add(new AppUser(workerUser, name, name + "@test.invalid", PasswordHasher.HashPassword("SyntheticPassword123!"), UserRole.CareWorker, true,
                    TenantDefaults.OrganizationId, TenantDefaults.BranchId, visit.CareWorkerId));
                db.AppUsers.Add(new AppUser(otherId, otherName, otherName + "@test.invalid", PasswordHasher.HashPassword("SyntheticPassword123!"), UserRole.CareWorker, true,
                    TenantDefaults.OrganizationId, TenantDefaults.BranchId));
                await db.SaveChangesAsync();
            }
            using var owner = await Login(name, "SyntheticPassword123!");
            config["Push:Enabled"] = "false";
            Assert.False((await owner.GetFromJsonAsync<JsonElement>("/api/push/configuration")).GetProperty("enabled").GetBoolean());
            foreach (var setting in settings) config[setting.Key] = setting.Value;
            var device = Guid.NewGuid(); var body = new { installationId = "syntheticFID1234567890", consentAccepted = true, consentVersion = "generic-v1" };
            await Good(await owner.PutAsJsonAsync($"/api/push/devices/{device}", body));
            await Good(await owner.PutAsJsonAsync($"/api/push/devices/{device}", body));
            var list = await owner.GetStringAsync("/api/push/devices");
            Assert.DoesNotContain(body.installationId, list); Assert.DoesNotContain("protected_fid", list); Assert.DoesNotContain("fid_hash", list);
            using var other = await Login(otherName, "SyntheticPassword123!");
            Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/push/devices/{device}")).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await other.PutAsJsonAsync($"/api/push/devices/{device}", body)).StatusCode);
            Assert.Equal("[]", await other.GetStringAsync($"/api/push/devices/{device}/deliveries"));
            var request = Guid.NewGuid();
            var races = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => owner.PostAsJsonAsync($"/api/push/devices/{device}/test", new { requestId = request })));
            foreach (var r in races) await Good(r);
            using var inspect = factory.Services.CreateScope(); var dbInspect = inspect.ServiceProvider.GetRequiredService<CareDbContext>();
            var store = inspect.ServiceProvider.GetRequiredService<BrowserPushStore>();
            var abortedDevice = Guid.NewGuid();
            await dbInspect.Database.ExecuteSqlRawAsync("alter table \"AuditEvents\" add constraint push_test_audit_failure check (\"Action\" <> 'push.consent_granted') not valid");
            try
            {
                Assert.False((await owner.PutAsJsonAsync($"/api/push/devices/{abortedDevice}", new { installationId = "syntheticFID1234567890", consentAccepted = true, consentVersion = "generic-v1" })).IsSuccessStatusCode);
                Assert.Equal(0, await dbInspect.Database.SqlQueryRaw<int>("select count(*)::int as \"Value\" from push_devices where id={0}", abortedDevice).SingleAsync());
                Assert.Equal(0, await dbInspect.Database.SqlQueryRaw<int>("select count(*)::int as \"Value\" from push_events where device_id={0}", abortedDevice).SingleAsync());
            }
            finally { await dbInspect.Database.ExecuteSqlRawAsync("alter table \"AuditEvents\" drop constraint push_test_audit_failure"); }
            Assert.Equal(1, await dbInspect.Database.SqlQueryRaw<int>("select count(*)::int as \"Value\" from push_deliveries where device_id={0}", device).SingleAsync());
            var sender = new SyntheticSender { Result = BrowserPushResult.Retryable };
            var worker = new BrowserPushDeliveryWorker(factory.Services.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<BrowserPushDeliveryWorker>.Instance);
            await worker.ProcessOne(dbInspect, store, sender, default);
            Assert.Equal("Retryable", await Status(dbInspect, device));
            await dbInspect.Database.ExecuteSqlRawAsync("update push_deliveries set next_attempt_at=now()-interval '1 minute' where device_id={0}", device);
            sender.Result = BrowserPushResult.Accepted; await worker.ProcessOne(dbInspect, store, sender, default);
            Assert.Equal("Accepted", await Status(dbInspect, device)); Assert.Equal(2, sender.Ids.Count); Assert.Equal(sender.Ids[0], sender.Ids[1]);
            // A cancelled queued attempt must never reach the transport.
            await Age(dbInspect, device); await Good(await owner.PostAsJsonAsync($"/api/push/devices/{device}/test", new { requestId = Guid.NewGuid() }));
            await Good(await owner.DeleteAsync($"/api/push/devices/{device}")); await worker.ProcessOne(dbInspect, store, sender, default); Assert.Equal(2, sender.Ids.Count);
            Assert.True(await dbInspect.Database.SqlQueryRaw<bool>("select protected_fid is null and fid_hash is null as \"Value\" from push_devices where id={0}", device).SingleAsync());
            // Only a rota participant receives the publication update, never all browsers in the branch.
            var workerDevice = Guid.NewGuid();
            await Good(await owner.PutAsJsonAsync($"/api/push/devices/{workerDevice}", body));
            var publication = Guid.NewGuid();
            await dbInspect.Database.ExecuteSqlRawAsync("""
                insert into rota_publications(id,organization_id,branch_id,week_start,revision,published_by) values({0},{1},{2},'2049-04-05',1,'Synthetic operator');
                insert into rota_publication_visits(publication_id,visit_id,care_worker_id,starts_at,duration_minutes,visit_type)
                select {0},"Id","CareWorkerId","StartsAt","DurationMinutes","VisitType" from "Visits" where "Id"={3};
                """, publication, TenantDefaults.OrganizationId, TenantDefaults.BranchId, visitId);
            await using (var rollback = await dbInspect.Database.BeginTransactionAsync())
            { await store.QueueRota(publication, TenantDefaults.OrganizationId, TenantDefaults.BranchId, default); await rollback.RollbackAsync(); }
            Assert.Equal(0, await dbInspect.Database.SqlQueryRaw<int>("select count(*)::int as \"Value\" from push_deliveries where kind='RotaPublished'").SingleAsync());
            await using (var tx = await dbInspect.Database.BeginTransactionAsync())
            { Assert.Equal(1, await store.QueueRota(publication, TenantDefaults.OrganizationId, TenantDefaults.BranchId, default)); await tx.CommitAsync(); }
            Assert.Equal(1, await dbInspect.Database.SqlQueryRaw<int>("select count(*)::int as \"Value\" from push_deliveries where kind='RotaPublished' and user_id={0}", workerUser).SingleAsync());
            await worker.ProcessOne(dbInspect, store, sender, default); Assert.Equal(3, sender.Ids.Count);
            await dbInspect.Database.ExecuteSqlRawAsync("insert into push_deliveries(id,device_id,organization_id,user_id,source_id,kind) values({0},{1},{2},{3},{4},'Test')", Guid.NewGuid(), workerDevice, TenantDefaults.OrganizationId, workerUser, Guid.NewGuid());
            await dbInspect.Database.ExecuteSqlRawAsync("update auth_refresh_tokens set revoked_at=now() where user_id={0}", workerUser);
            await worker.ProcessOne(dbInspect, store, sender, default); Assert.Equal(3, sender.Ids.Count);
            Assert.Equal("Cancelled", await Status(dbInspect, workerDevice));
            await Assert.ThrowsAnyAsync<Exception>(() => dbInspect.Database.ExecuteSqlRawAsync("delete from push_events where device_id={0}", device));
        }
        finally { foreach (var setting in previous) config[setting.Key] = setting.Value; }
    }
    private static Task Age(CareDbContext db, Guid device) => db.Database.ExecuteSqlRawAsync("update push_deliveries set created_at=now()-interval '2 minutes' where device_id={0}", device);
    private static Task<string> Status(CareDbContext db, Guid device) => db.Database.SqlQueryRaw<string>("select status as \"Value\" from push_deliveries where device_id={0} order by created_at desc,id desc limit 1", device).SingleAsync();
    private async Task<HttpClient> Login(string name, string password)
    {
        var client = factory.CreateClient(); var response = await client.PostAsJsonAsync("/api/auth/login", new { userName = name, password }); await Good(response);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()); return client;
    }
    private static async Task Good(HttpResponseMessage response) => Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    private sealed class SyntheticSender : IBrowserPushTransport
    {
        public BrowserPushResult Result { get; set; } public List<Guid> Ids { get; } = [];
        public Task<BrowserPushResult> Send(string fid, Guid delivery, CancellationToken ct) { Ids.Add(delivery); return Task.FromResult(Result); }
    }
}
