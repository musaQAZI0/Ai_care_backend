using AiCare.Domain;
using AiCare.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace AiCare.Tests;

[Collection("Postgres regression")]
public sealed class IntegrationReleaseUpgradeTests
{
    [Fact]
    public async Task PopulatedBaselineUpgradePreservesLegacyPoliciesEmailAndAudit()
    {
        var source = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("AICARE_REGRESSION_CONNECTION")
            ?? throw new InvalidOperationException("Use the synthetic PostgreSQL harness."));
        Assert.Equal("127.0.0.1", source.Host);
        Assert.Equal(15439, source.Port);
        Assert.Equal("aicare_synthetic", source.Username);
        var database = "aicare_upgrade_" + Guid.NewGuid().ToString("N");
        var admin = new NpgsqlConnectionStringBuilder(source.ConnectionString) { Database = "postgres", Pooling = false };
        var target = new NpgsqlConnectionStringBuilder(source.ConnectionString) { Database = database, Pooling = false };
        await using var control = new NpgsqlConnection(admin.ConnectionString);
        await control.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", control))
            await create.ExecuteNonQueryAsync();
        try
        {
            await using var db = new CareDbContext(new DbContextOptionsBuilder<CareDbContext>().UseNpgsql(target.ConnectionString).Options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261122090000_AddAdminBranchChangeEvents");
            var policy = Guid.NewGuid(); var job = Guid.NewGuid(); var audit = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into "RetentionPolicies"("Id","DataCategory","RetentionDays","LegalBasis","DispositionAction",
                    "IsActive","ReviewDueAt","UpdatedAt","OrganizationId","BranchId")
                values({policy},'CareRecords',2922,'Synthetic legacy schedule','Review',true,{now.AddYears(1)},{now},
                    {TenantDefaults.OrganizationId},{TenantDefaults.BranchId})
                """);
            db.AuditEvents.Add(new AuditEvent(audit, "synthetic.release_rehearsal", "Synthetic operator", "RetentionPolicy",
                policy, now, TenantDefaults.OrganizationId, TenantDefaults.BranchId));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into email_deliveries(id,tenant_id,job_id,idempotency_key,email_type,recipient,status,attempt_count,created_at,updated_at)
                values({Guid.NewGuid()},{TenantDefaults.OrganizationId},{job},{job.ToString("N")},'synthetic',
                    'synthetic@example.invalid','Processing',1,{now},{now})
                """);

            var script = migrator.GenerateScript("20261122090000_AddAdminBranchChangeEvents",
                "20261222150000_AddIntegrationPreferences", MigrationsSqlGenerationOptions.Idempotent);
            var package = Environment.GetEnvironmentVariable("AICARE_RELEASE_PACKAGE");
            if (!string.IsNullOrWhiteSpace(package))
            {
                Assert.Equal(script.Replace("\r\n", "\n").Trim(),
                    File.ReadAllText(Path.Combine(package, "migrations.sql")).Replace("\r\n", "\n").Trim());
                await db.Database.OpenConnectionAsync();
                await using var check = db.Database.GetDbConnection().CreateCommand();
                check.CommandText = File.ReadAllText(Path.Combine(package, "preflight.sql"));
                await using var issues = await check.ExecuteReaderAsync();
                Assert.False(await issues.ReadAsync(), "Packaged baseline preflight reported a migration mismatch.");
            }
            // Apply and repeat the same generated upgrade used in the release package.
            await db.Database.ExecuteSqlRawAsync(script);
            await db.Database.ExecuteSqlRawAsync(script);
            var retained = await db.RetentionPolicies.SingleAsync(x => x.Id == policy);
            Assert.Equal(2922, retained.RetentionDays);
            Assert.Equal("Synthetic legacy schedule", retained.LegalBasis);
            Assert.Null(retained.CalendarYears);
            Assert.Null(retained.StartEvent);
            Assert.Null(retained.ApprovalReference);
            Assert.True(await db.AuditEvents.AnyAsync(x => x.Id == audit));
            Assert.Equal("Processing", await db.Database.SqlQuery<string>($"select status as \"Value\" from email_deliveries where job_id={job}").SingleAsync());
            Assert.Equal(0L, await db.Database.SqlQueryRaw<long>("select count(*) as \"Value\" from integration_preferences").SingleAsync());
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            var invalid = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                update "RetentionPolicies" set "CalendarYears"=8 where "Id"={policy}
                """));
            Assert.Equal(PostgresErrorCodes.CheckViolation, invalid.SqlState);
        }
        finally
        {
            // Only this fixed prefix plus generated UUID is ever used as a database identifier.
            await using var drop = new NpgsqlCommand($"DROP DATABASE \"{database}\" WITH (FORCE)", control);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
