using AiCare.Application.Accounts;
using AiCare.Application.Email;
using AiCare.Domain;
using AiCare.Infrastructure;
using AiCare.Infrastructure.Accounts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using Xunit;

namespace AiCare.Tests;

[Collection("Postgres regression")]
public sealed class AccountInvitationReissueTests(PostgresRegressionFactory factory) : IClassFixture<PostgresRegressionFactory>
{
    private sealed class Sender : IAccountInvitationEmailSender
    {
        public int Count; public AccountInvitationEmailRequest? Last; public bool Fail; public bool ConfigurationFailure;
        public void ValidateConfiguration() { if (ConfigurationFailure) throw new AccountInvitationDeliveryException("Synthetic disabled sender"); }
        public Task SendAsync(AccountInvitationEmailRequest request, CancellationToken ct)
        { Interlocked.Increment(ref Count); Last = request; if (Fail) throw new HttpRequestException("Synthetic failure"); return Task.CompletedTask; }
    }
    private async Task<(Guid Source, Guid User, Guid Actor)> Seed(string status = "Failed", bool expired = false)
    {
        await factory.EnsureClinicalSeedAsync();
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
        var actor = await db.AppUsers.SingleAsync(x => x.UserName == "admin"); var key = Guid.NewGuid().ToString("N");
        var result = await new AccountInvitationStore(db).CreateAsync(TenantDefaults.OrganizationId, TenantDefaults.BranchId, actor.Id, actor.UserName,
            new("reissue." + key, key + "@example.invalid", UserRole.CareCoordinator, TenantDefaults.BranchId, null), key,
            expired ? DateTimeOffset.UtcNow.AddHours(-1) : DateTimeOffset.UtcNow.AddHours(1), default);
        if (status == "Revoked") await new AccountInvitationStore(db).RevokeAsync(result.InvitationId, TenantDefaults.OrganizationId, null, true, actor.Id, actor.UserName, "Synthetic explicit revocation", DateTimeOffset.UtcNow, default);
        else await db.Database.ExecuteSqlInterpolatedAsync($"update account_invitations set status={status} where id={result.InvitationId}");
        return (result.InvitationId, result.UserId, actor.Id);
    }
    private async Task<InvitationReissueResult> Run(Guid source, Guid actor, Guid request, Sender sender, Guid? organization = null)
    {
        using var scope = factory.Services.CreateScope();
        return await new AccountInvitationReissueService(scope.ServiceProvider.GetRequiredService<CareDbContext>(), sender)
            .ReissueAsync(organization ?? TenantDefaults.OrganizationId, actor, "synthetic-admin", source, request, "ProviderReconciled", "https://example.invalid", default);
    }
    [Fact]
    public async Task ConcurrentReplaySendsOnceRevokesOldLinkAndPreservesBindings()
    {
        var seed = await Seed(); var sender = new Sender(); var request = Guid.NewGuid();
        var results = await Task.WhenAll(Run(seed.Source, seed.Actor, request, sender), Run(seed.Source, seed.Actor, request, sender));
        Assert.Equal(1, sender.Count); Assert.Equal(results[0].InvitationId, results[1].InvitationId); Assert.Single(results.Where(x => x.Replayed));
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
        Assert.Equal("Revoked", await db.Database.SqlQuery<string>($"select status as \"Value\" from account_invitations where id={seed.Source}").SingleAsync());
        var oldHash = await db.Database.SqlQuery<string>($"select token_hash as \"Value\" from account_invitations where id={seed.Source}").SingleAsync();
        Assert.False((await new AccountInvitationStore(db).ValidateAsync(oldHash, DateTimeOffset.UtcNow, default)).Valid);
        Assert.Equal(seed.User, results[0].UserId);
        Assert.Equal("CareCoordinator", sender.Last!.Role);
        Assert.False((await db.AppUsers.SingleAsync(x => x.Id == seed.User)).IsActive);
        var token = Uri.UnescapeDataString(new Uri(sender.Last.ActivationUrl).Query.Split('=')[1]);
        var service = new AccountInvitationService(new AccountInvitationStore(db), sender);
        Assert.True((await service.ValidateAsync(token, default)).Valid);
        await service.AcceptAsync(token, "SyntheticPassword123!", true, default);
        Assert.Equal("Accepted", await db.Database.SqlQuery<string>($"select status as \"Value\" from account_invitations where id={results[0].InvitationId}").SingleAsync());
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("delete from account_invitation_reissues"));
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("truncate account_invitation_reissues"));
    }
    [Theory]
    [InlineData("Sent", false)] [InlineData("Pending", false)] [InlineData("Accepted", false)] [InlineData("Revoked", true)]
    public async Task IneligibleSourcesNeverSend(string status, bool expired)
    {
        var seed = await Seed(status, expired); var sender = new Sender { ConfigurationFailure = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(seed.Source, seed.Actor, Guid.NewGuid(), sender)); Assert.Equal(0, sender.Count);
    }
    [Theory]
    [InlineData("Sent")] [InlineData("Pending")] [InlineData("Expired")]
    public async Task ExpiredSourcesCanBeReissued(string status)
    {
        var seed = await Seed(status, true); var sender = new Sender();
        Assert.False((await Run(seed.Source, seed.Actor, Guid.NewGuid(), sender)).Replayed); Assert.Equal(1, sender.Count);
    }
    [Fact]
    public async Task FailedSubmissionReplayDoesNotSendAgain()
    {
        var seed = await Seed(); var sender = new Sender { Fail = true }; var request = Guid.NewGuid();
        var first = await Run(seed.Source, seed.Actor, request, sender); Assert.Equal("Unconfirmed", first.Submission);
        sender.ConfigurationFailure = true;
        Assert.True((await Run(seed.Source, seed.Actor, request, sender)).Replayed); Assert.Equal(1, sender.Count);
    }
    [Fact]
    public async Task ConcurrentDifferentRequestsCannotReplaceTheSameSourceTwice()
    {
        var seed = await Seed(); var sender = new Sender();
        async Task<bool> Attempt()
        {
            try { await Run(seed.Source, seed.Actor, Guid.NewGuid(), sender); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var results = await Task.WhenAll(Attempt(), Attempt());
        Assert.Single(results.Where(x => x)); Assert.Equal(1, sender.Count);
    }
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task AcceptanceAndRevocationRacesCannotOverwriteAReissue(bool accepting)
    {
        var seed = await Seed("Sent", true); var sender = new Sender();
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
        var hash = await db.Database.SqlQuery<string>($"select token_hash as \"Value\" from account_invitations where id={seed.Source}").SingleAsync();
        async Task<bool> Reissue()
        { try { await Run(seed.Source, seed.Actor, Guid.NewGuid(), sender); return true; } catch (InvalidOperationException) { return false; } }
        async Task<bool> Close()
        {
            using var other = factory.Services.CreateScope(); var store = new AccountInvitationStore(other.ServiceProvider.GetRequiredService<CareDbContext>());
            try
            {
                // Model an acceptance started before expiry and finishing concurrently.
                if (accepting) await store.AcceptAsync(hash, "SyntheticPassword123!", DateTimeOffset.UtcNow.AddHours(-2), default);
                else Assert.True(await store.RevokeAsync(seed.Source, TenantDefaults.OrganizationId, null, true, seed.Actor, "synthetic-admin", "Synthetic concurrent revocation", DateTimeOffset.UtcNow, default));
                return true;
            }
            catch (InvalidOperationException) { return false; }
        }
        var results = await Task.WhenAll(Reissue(), Close());
        Assert.Single(results.Where(x => x)); Assert.Equal(results[0] ? 1 : 0, sender.Count);
        var status = await db.Database.SqlQuery<string>($"select status as \"Value\" from account_invitations where id={seed.Source}").SingleAsync();
        Assert.Equal(!results[0] && accepting ? "Accepted" : "Revoked", status);
        Assert.Equal(!results[0] && accepting, (await db.AppUsers.AsNoTracking().SingleAsync(x => x.Id == seed.User)).IsActive);
    }
    [Fact]
    public async Task EvidenceWriteFailureRollsBackRevocationAndReplacementBeforeSending()
    {
        var seed = await Seed(); var sender = new Sender();
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
        var trigger = "reissue_fault_" + Guid.NewGuid().ToString("N");
        await db.Database.ExecuteSqlRawAsync($"create trigger {trigger} before insert on account_invitation_reissues for each row when (new.source_id='{seed.Source}') execute function reject_invitation_reissue_mutation()");
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => Run(seed.Source, seed.Actor, Guid.NewGuid(), sender));
            Assert.Equal(0, sender.Count);
            Assert.Equal("Failed", await db.Database.SqlQuery<string>($"select status as \"Value\" from account_invitations where id={seed.Source}").SingleAsync());
            Assert.Equal(1, await db.Database.SqlQuery<int>($"select count(*)::int as \"Value\" from account_invitations where user_id={seed.User}").SingleAsync());
        }
        finally { await db.Database.ExecuteSqlRawAsync($"drop trigger {trigger} on account_invitation_reissues"); }
    }
    [Fact]
    public async Task ForeignTenantActorAndConflictingIdentityAreRejected()
    {
        var first = await Seed(); var second = await Seed(); var sender = new Sender(); var request = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(first.Source, first.Actor, request, sender, Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(first.Source, Guid.NewGuid(), request, sender));
        await Run(first.Source, first.Actor, request, sender);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(second.Source, second.Actor, request, sender)); Assert.Equal(1, sender.Count);
    }
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task ActiveOrChangedAccountNeverSends(bool active)
    {
        var seed = await Seed(); var sender = new Sender();
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
        if (active) await db.Database.ExecuteSqlInterpolatedAsync($"update \"AppUsers\" set \"IsActive\"=true where \"Id\"={seed.User}");
        else await db.Database.ExecuteSqlInterpolatedAsync($"update \"AppUsers\" set \"Role\"='Administrator' where \"Id\"={seed.User}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(seed.Source, seed.Actor, Guid.NewGuid(), sender)); Assert.Equal(0, sender.Count);
    }
    [Fact]
    public void ReissueRequiresDedicatedSingleUseMfaRule()
    {
        var context = new DefaultHttpContext(); context.Request.Method = "POST";
        context.Request.Path = $"/api/phase1/account-invitations/{Guid.NewGuid()}/reissue";
        Assert.Equal(new Rule("admin", "account.invitation.reissue"), Rule.For(context.Request));
    }

    [Fact]
    public async Task EligibleListUsesCurrentTenantAccountBindingsAndOmitsClosedSources()
    {
        var eligible = await Seed(); var live = await Seed("Sent"); var revoked = await Seed("Revoked", true);
        var changed = await Seed(); var active = await Seed(); var expired = await Seed("Pending", true);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"update \"AppUsers\" set \"Email\"='changed@example.invalid' where \"Id\"={changed.User}");
        await db.Database.ExecuteSqlInterpolatedAsync($"update \"AppUsers\" set \"IsActive\"=true where \"Id\"={active.User}");
        var service = new AccountInvitationReissueService(db, new Sender());
        var rows = await service.ListEligibleAsync(TenantDefaults.OrganizationId, eligible.Actor, default);
        Assert.Contains(rows, row => row.InvitationId == eligible.Source);
        Assert.Contains(rows, row => row.InvitationId == expired.Source);
        Assert.DoesNotContain(rows, row => new[] { live.Source, revoked.Source, changed.Source, active.Source }.Contains(row.InvitationId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ListEligibleAsync(Guid.NewGuid(), eligible.Actor, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ListEligibleAsync(TenantDefaults.OrganizationId, eligible.User, default));
        await Run(eligible.Source, eligible.Actor, Guid.NewGuid(), new Sender());
        Assert.DoesNotContain(await service.ListEligibleAsync(TenantDefaults.OrganizationId, eligible.Actor, default), row => row.InvitationId == eligible.Source);
    }

    [Fact]
    public async Task EligibleEndpointIsRestrictedAndReturnsOnlyMetadataWithNoStore()
    {
        var seed = await Seed(); using var client = factory.CreateClient();
        const string route = "/api/phase1/account-invitations/reissue-eligible";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(route)).StatusCode);
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "Admin123!" });
        login.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
        using var response = await client.GetAsync(route); response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl!.NoStore);
        var rows = await response.Content.ReadFromJsonAsync<JsonElement>();
        var row = rows.EnumerateArray().Single(x => x.GetProperty("invitationId").GetGuid() == seed.Source);
        Assert.Equal(new[] { "expiresAt", "invitationId", "role", "status" }, row.EnumerateObject().Select(x => x.Name).OrderBy(x => x).ToArray());
        var workerName = "synthetic.list.worker." + Guid.NewGuid().ToString("N");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
            db.AppUsers.Add(new AppUser(Guid.NewGuid(), workerName, workerName + "@example.invalid", PasswordHasher.HashPassword("Worker123!"), UserRole.CareWorker, true, TenantDefaults.OrganizationId, TenantDefaults.BranchId));
            await db.SaveChangesAsync();
        }
        using var workerLogin = await client.PostAsJsonAsync("/api/auth/login", new { userName = workerName, password = "Worker123!" });
        workerLogin.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await workerLogin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route)).StatusCode);
    }

    [Fact]
    public async Task EndpointRequiresAuthenticationAndConsumesSingleUseMfa()
    {
        await factory.EnsureClinicalSeedAsync();
        using var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "Admin123!" });
        login.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
        var route = $"/api/phase1/account-invitations/{Guid.NewGuid()}/reissue";
        var request = new { requestId = Guid.NewGuid(), reconciliation = "ProviderReconciled" };
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(route, request)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(route, request)).StatusCode);
        await StepUpTestGrants.GrantAsync(factory, client, "admin");
        // No source exists: either configuration or source validation rejects before mutation.
        Assert.Contains((await client.PostAsJsonAsync(route, request)).StatusCode,
            new[] { HttpStatusCode.ServiceUnavailable, HttpStatusCode.Conflict });
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(route, request)).StatusCode);
    }

    [Theory]
    [InlineData("expired")] [InlineData("scope")] [InlineData("session")] [InlineData("purpose")] [InlineData("consumed")]
    public async Task ReissueRejectsInappropriateMfaGrant(string mode)
    {
        await factory.EnsureClinicalSeedAsync(); using var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "Admin123!" });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var claims = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(token).Claims.ToList();
        var actor = Guid.Parse(claims.Single(x => x.Type == "sub").Value);
        var session = Guid.Parse(claims.Single(x => x.Type == "sid").Value);
        if (mode == "session")
        {
            using var other = factory.CreateClient();
            using var otherLogin = await other.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "Admin123!" });
            otherLogin.EnsureSuccessStatusCode();
            var otherToken = (await otherLogin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
            session = Guid.Parse(new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(otherToken).Claims.Single(x => x.Type == "sid").Value);
        }
        var organization = Guid.Parse(claims.Single(x => x.Type == "organization_id").Value);
        var expiry = DateTimeOffset.UtcNow.AddMinutes(mode == "expired" ? -1 : 10);
        var purpose = mode == "purpose" ? "export" : "admin";
        var operation = mode == "scope" ? "email.recovery" : "account.invitation.reissue";
        DateTimeOffset? consumed = mode == "consumed" ? DateTimeOffset.UtcNow : null;
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"insert into auth_step_up_grants(id,user_id,session_id,organization_id,purpose,operation_scope,evidence,expires_at,consumed_at) values({Guid.NewGuid()},{actor},{session},{organization},{purpose},{operation},{"Synthetic grant rejection fixture"},{expiry},{consumed})");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/phase1/account-invitations/{Guid.NewGuid()}/reissue", new { requestId = Guid.NewGuid(), reconciliation = "ProviderReconciled" })).StatusCode);
    }

    [Fact]
    public async Task AdditiveMigrationRehearsalPreservesPopulatedSourceAndReplaysIndependently()
    {
        var seed = await Seed();
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
        var script = db.GetService<IMigrator>().GenerateScript("20261223170000_AddEmailRecoveryReview", "20261224120000_AddAccountInvitationReissue", MigrationsSqlGenerationOptions.Idempotent);
        Assert.DoesNotContain("AddCalendar", script); Assert.DoesNotContain("AddIntegrationPreferences", script);
        if (Environment.GetEnvironmentVariable("AICARE_EMAIL_PACKAGE") is { } evidence)
            await File.WriteAllTextAsync(Path.Combine(evidence, "reissue-migration.sql"), script);
        var schema = "reissue_rehearsal_" + Guid.NewGuid().ToString("N");
        await db.Database.OpenConnectionAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync($"create schema {schema}; set search_path to {schema}; create table account_invitations (like public.account_invitations including all); insert into account_invitations select * from public.account_invitations; create table \"__EFMigrationsHistory\" (like public.\"__EFMigrationsHistory\" including all); insert into \"__EFMigrationsHistory\" select * from public.\"__EFMigrationsHistory\" where \"MigrationId\" <> '20261224120000_AddAccountInvitationReissue'");
            await db.Database.ExecuteSqlRawAsync(script);
            await db.Database.ExecuteSqlRawAsync(script);
            Assert.Equal("Failed", await db.Database.SqlQuery<string>($"select status as \"Value\" from account_invitations where id={seed.Source}").SingleAsync());
            Assert.Equal(1, await db.Database.SqlQuery<int>($"select count(*)::int as \"Value\" from \"__EFMigrationsHistory\" where \"MigrationId\"='20261224120000_AddAccountInvitationReissue'").SingleAsync());
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync($"rollback; set search_path to public; drop schema {schema} cascade");
        }
    }
}
