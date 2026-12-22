using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AiCare.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AiCare.Tests;

public sealed class DocumentPngRoundTripTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyntheticPngPersistsDownloadsUnchangedAndWithdrawalBlocksNewAccess(bool supabase)
    {
        using var provider = new PngStorageProvider();
        using var factory = new AiCareApiFactory();
        using var application = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:Provider"] = supabase ? "Supabase" : "Local",
                ["Supabase:Url"] = "https://storage.test.invalid",
                ["Supabase:ServiceRoleKey"] = "synthetic-png-key",
                ["Supabase:Bucket"] = "care-documents"
            }));
            builder.ConfigureTestServices(services =>
            {
                // This HTTP/storage test must not start unrelated background delivery workers.
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(provider);
            });
        });
        using var client = application.CreateClient();
        using var anonymous = application.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new
        { userName = "manager", password = "ManagerPassword123!" });
        login.EnsureSuccessStatusCode();
        var session = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("token").GetString());
        // Complete one-pixel synthetic PNG, rather than only a file signature.
        var payload = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(TestIds.ServiceUserId.ToString()), "serviceUserId");
        form.Add(new StringContent("Care plan"), "category");
        var file = new ByteArrayContent(payload);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "synthetic-pixel.png");
        string? localPath = null;
        try
        {
            using var upload = await client.PostAsync("/api/phase1/documents/upload", form);
            Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
            var document = await upload.Content.ReadFromJsonAsync<JsonElement>();
            var id = document.GetProperty("id").GetGuid();
            Assert.False(document.TryGetProperty("storagePath", out _));
            using (var scope = application.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
                var stored = await db.Documents.AsNoTracking().SingleAsync(x => x.Id == id);
                Assert.Equal("synthetic-pixel.png", stored.FileName);
                if (!supabase) localPath = stored.StoragePath;
                Assert.True(await db.AuditEvents.AnyAsync(x => x.EntityId == id && x.Action == "document.uploaded"));
            }
            var route = $"/api/phase1/documents/{id}/download-url";
            using var denied = await anonymous.GetAsync(route);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.Equal(0, provider.SigningCalls);
            using var authorized = await client.GetAsync(route);
            Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
            var link = await authorized.Content.ReadFromJsonAsync<JsonElement>();
            var url = link.GetProperty("url").GetString()!;
            byte[] downloaded;
            if (supabase)
            {
                Assert.True(authorized.Headers.CacheControl?.NoStore);
                Assert.Equal(900, link.GetProperty("expiresInSeconds").GetInt32());
                using var browser = provider.CreateClient("SyntheticBrowser");
                downloaded = await browser.GetByteArrayAsync(url);
            }
            else downloaded = await client.GetByteArrayAsync(new Uri(url).PathAndQuery);
            Assert.Equal(payload, downloaded);
            using var withdrawn = await client.DeleteAsync($"/api/phase1/documents/{id}?reason=Synthetic%20verification%20complete");
            Assert.Equal(HttpStatusCode.NoContent, withdrawn.StatusCode);
            using var unavailable = await client.GetAsync(route);
            Assert.Equal(HttpStatusCode.NotFound, unavailable.StatusCode);
            using var noContent = await client.GetAsync($"/api/phase1/documents/{id}/content");
            Assert.Equal(HttpStatusCode.NotFound, noContent.StatusCode);
            Assert.Equal(supabase ? 1 : 0, provider.SigningCalls);
        }
        finally
        {
            // Only delete the exact synthetic object created by this test.
            if (localPath is not null && File.Exists(localPath)) File.Delete(localPath);
        }
    }

    private sealed class PngStorageProvider : HttpMessageHandler, IHttpClientFactory
    {
        private byte[]? bytes;
        private string? objectPath;
        public int SigningCalls { get; private set; }
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal("storage.test.invalid", uri.Host);
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal(objectPath!.Replace("/object/", "/object/sign/"), uri.AbsolutePath);
                Assert.Equal("?token=synthetic-only", uri.Query);
                Assert.Null(request.Headers.Authorization);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes!) };
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("Bearer synthetic-png-key", request.Headers.Authorization?.ToString());
            Assert.Equal("synthetic-png-key", Assert.Single(request.Headers.GetValues("apikey")));
            if (uri.AbsolutePath.StartsWith("/storage/v1/object/sign/", StringComparison.Ordinal))
            {
                SigningCalls++;
                Assert.Equal(objectPath!.Replace("/object/", "/object/sign/"), uri.AbsolutePath);
                return new(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { signedURL = uri.AbsolutePath["/storage/v1".Length..] + "?token=synthetic-only" }) };
            }
            Assert.Equal("false", Assert.Single(request.Headers.GetValues("x-upsert")));
            Assert.Equal("image/png", request.Content!.Headers.ContentType!.MediaType);
            objectPath = uri.AbsolutePath;
            bytes = await request.Content.ReadAsByteArrayAsync(ct);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { }) };
        }
    }
}
