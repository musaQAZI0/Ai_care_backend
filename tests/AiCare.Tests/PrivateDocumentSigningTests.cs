using System.Net;
using System.Net.Http.Json;
using AiCare.Api;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AiCare.Tests;
public sealed class PrivateDocumentSigningTests
{
    private const string Path = "supabase://care-documents/synthetic/plan one.pdf";
    private static IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    { ["Supabase:Url"] = "https://storage.test.invalid", ["Supabase:ServiceRoleKey"] = "synthetic-only" }).Build();

    [Theory]
    [InlineData("/object/sign/care-documents/synthetic/plan%20one.pdf?token=synthetic-only")]
    [InlineData("object/sign/care-documents/synthetic/plan%20one.pdf?token=synthetic-only")]
    [InlineData("/storage/v1/object/sign/care-documents/synthetic/plan%20one.pdf?token=synthetic-only")]
    [InlineData("https://storage.test.invalid/storage/v1/object/sign/care-documents/synthetic/plan%20one.pdf?token=synthetic-only")]
    public async Task ProviderVariantsResolveToExactlyTheAuthorizedObject(string value)
    {
        using var provider = new Provider(JsonContent.Create(new { signedURL = value }));
        var result = await PrivateDocumentSigning.CreateAsync(Path, Configuration(), provider);
        Assert.Equal("https://storage.test.invalid/storage/v1/object/sign/care-documents/synthetic/plan%20one.pdf?token=synthetic-only", result);
        Assert.Equal(1, provider.Calls);
    }

    [Theory]
    [InlineData("https://elsewhere.test.invalid/storage/v1/object/sign/care-documents/synthetic/plan%20one.pdf?token=synthetic-only")]
    [InlineData("http://storage.test.invalid/storage/v1/object/sign/care-documents/synthetic/plan%20one.pdf?token=synthetic-only")]
    [InlineData("//elsewhere.test.invalid/object/sign/care-documents/synthetic/plan%20one.pdf?token=synthetic-only")]
    [InlineData("/object/sign/care-documents/synthetic/other.pdf?token=synthetic-only")]
    [InlineData("/object/public/care-documents/synthetic/plan%20one.pdf?token=synthetic-only")]
    [InlineData("/object/sign/care-documents/synthetic/plan%20one.pdf")]
    [InlineData("/object/sign/care-documents/synthetic/plan%20one.pdf?token=synthetic-only#fragment")]
    [InlineData("/object/sign/care-documents/synthetic/plan%20one.pdf?token=one&token=two")]
    public async Task UnsafeOrMismatchedResponsesFailWithoutDisclosingReturnedValues(string value)
    {
        using var provider = new Provider(JsonContent.Create(new { signedURL = value }));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrivateDocumentSigning.CreateAsync(Path, Configuration(), provider));
        Assert.Equal("Private document signing service returned an invalid response.", error.Message);
        Assert.DoesNotContain(value, error.ToString()); Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"signedURL\":42}")]
    [InlineData("{\"signedURL\":\"x\",\"signedUrl\":\"y\"}")]
    [InlineData("{\"signedURL\":\"x\",\"signedURL\":\"y\"}")]
    [InlineData("SYN-PRIVATE malformed provider body")]
    public async Task MalformedOrAmbiguousSuccessBodiesAreRedacted(string body)
    {
        using var provider = new Provider(new StringContent(body));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrivateDocumentSigning.CreateAsync(Path, Configuration(), provider));
        Assert.Equal("Private document signing service returned an invalid response.", error.Message); Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task CamelCaseResponseIsAcceptedAndOversizedResponseIsRejected()
    {
        using var good = new Provider(JsonContent.Create(new { signedUrl = "/object/sign/care-documents/synthetic/plan%20one.pdf?token=synthetic-only" }));
        Assert.Contains("/storage/v1/object/sign/", await PrivateDocumentSigning.CreateAsync(Path, Configuration(), good));
        using var big = new Provider(new StringContent(new string('x', 20000)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrivateDocumentSigning.CreateAsync(Path, Configuration(), big));
        Assert.Equal("Private document signing service returned an invalid response.", error.Message);
    }

    private sealed class Provider(HttpContent content) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name) { Assert.Equal("PrivateDocumentStorage", name); return new HttpClient(this, false); }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++; Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://storage.test.invalid/storage/v1/object/sign/care-documents/synthetic/plan%20one.pdf", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer synthetic-only", request.Headers.Authorization?.ToString());
            Assert.Equal(900, (await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken)).GetProperty("expiresIn").GetInt32());
            return new(HttpStatusCode.OK) { Content = content };
        }
    }
}
