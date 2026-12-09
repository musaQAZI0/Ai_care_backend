using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using AiCare.Domain;
using AiCare.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AiCare.Tests;

public sealed partial class ReportingComplianceRegressionTests
{
    [Fact]
    public async Task EvidenceArchiveIncludesMoreThanDashboardLimitAndPreservesVerifiedSnapshot()
    {
        await factory.EnsureClinicalSeedAsync();
        var name = $"export.{Guid.NewGuid():N}";
        var domain = $"export-{Guid.NewGuid():N}";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
            db.AppUsers.Add(User(name, UserRole.CareManager, null));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into compliance_evidence_items(id,organization_id,branch_id,domain,requirement,evidence_type,evidence_reference,status,owner,notes)
                select gen_random_uuid(),{TenantDefaults.OrganizationId},{TenantDefaults.BranchId},{domain},
                  'Evidence '||n,'Report','REF-'||n,'Ready','Quality lead',{'=' + "SUM(1,2)\nsecond line"}
                from generate_series(1,101) n
                """);
        }
        using var client = await Client(name);
        var path = $"/api/phase1/reporting-compliance/evidence-pack.csv?format=zip&domain={domain}";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        await StepUpTestGrants.GrantAsync(factory, client, "export");
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("101", response.Headers.GetValues("X-AiCare-Row-Count").Single());
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), response.Headers.GetValues("X-AiCare-Content-SHA256").Single());
        var id = Guid.Parse(response.Headers.GetValues("X-AiCare-Export-Id").Single());
        using (var archive = new ZipArchive(new MemoryStream(bytes)))
        {
            Assert.Equal(4, archive.Entries.Count);
            using var manifestStream = archive.GetEntry("manifest.json")!.Open();
            using var manifest = await JsonDocument.ParseAsync(manifestStream);
            Assert.Equal(101, manifest.RootElement.GetProperty("evidenceCount").GetInt32());
            Assert.False(manifest.RootElement.GetProperty("externalEvidenceFilesIncluded").GetBoolean());
            foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
            {
                using var stream = archive.GetEntry(file.GetProperty("name").GetString()!)!.Open();
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                Assert.Equal(file.GetProperty("sha256").GetString(), Convert.ToHexString(SHA256.HashData(buffer.ToArray())));
            }
            using var csv = new StreamReader(archive.GetEntry("evidence.csv")!.Open());
            var text = await csv.ReadToEndAsync();
            Assert.Contains("Evidence 101", text);
            Assert.Contains("\"'=SUM(1,2)\nsecond line\"", text);
        }
        var download = $"/api/phase1/reporting-compliance/evidence-packs/{id}/download";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(download)).StatusCode);
        await StepUpTestGrants.GrantAsync(factory, client, "export");
        var saved = await client.GetAsync(download);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(bytes, await saved.Content.ReadAsByteArrayAsync());
        Assert.True(saved.Headers.CacheControl!.NoStore);
        using var verify = factory.Services.CreateScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<CareDbContext>();
        Assert.True(await verifyDb.AuditEvents.AnyAsync(x => x.EntityId == id && x.Action == "compliance_evidence_pack.exported"));
        Assert.True(await verifyDb.AuditEvents.AnyAsync(x => x.EntityId == id && x.Action == "compliance_evidence_pack.downloaded"));
    }
}
