using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace AiCare.Api;

/// <summary>One bounded, same-project signed-download contract for staff and family documents.</summary>
public static class PrivateDocumentSigning
{
    public static async Task<string> CreateAsync(string storagePath, IConfiguration configuration,
        IHttpClientFactory clients, CancellationToken cancellationToken = default)
    {
        var project = configuration["Supabase:Url"]?.TrimEnd('/');
        var key = configuration["Supabase:ServiceRoleKey"];
        if (!Uri.TryCreate(project, UriKind.Absolute, out var projectUri) ||
            (projectUri.Scheme != "https" && !(projectUri.Scheme == "http" && projectUri.IsLoopback)) ||
            projectUri.UserInfo.Length != 0 || projectUri.Query.Length != 0 || projectUri.Fragment.Length != 0 ||
            string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("Private document storage requires a valid project URL and backend credentials.");
        if (!storagePath.StartsWith("supabase://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid private document storage reference.");
        var segments = storagePath["supabase://".Length..].Split('/');
        if (segments.Length < 2 || segments.Any(x => x.Length == 0 || x is "." or ".." || x.Any(char.IsControl) || x.Contains('\\')))
            throw new InvalidOperationException("Invalid private document storage reference.");
        var expected = new Uri(project + "/storage/v1/object/sign/" + string.Join('/', segments.Select(Uri.EscapeDataString)));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, expected) { Content = JsonContent.Create(new { expiresIn = 900 }) };
            request.Headers.TryAddWithoutValidation("apikey", key);
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
            using var response = await clients.CreateClient("PrivateDocumentStorage").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Document download authorization failed (HTTP {(int)response.StatusCode}).");

            // Do not include provider JSON or signed links in exceptions, even for malformed success responses.
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var bytes = new byte[16385]; var count = 0;
            while (count < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(count), timeout.Token);
                if (read == 0) break;
                count += read;
            }
            if (count == bytes.Length) throw InvalidResponse();
            using var body = JsonDocument.Parse(bytes.AsMemory(0, count));
            if (body.RootElement.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            string? value = null;
            foreach (var property in body.RootElement.EnumerateObject())
            {
                if (property.Name is not ("signedURL" or "signedUrl")) continue;
                if (property.Value.ValueKind != JsonValueKind.String || value is not null) throw InvalidResponse();
                value = property.Value.GetString();
            }
            if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) || value.Contains('\\')) throw InvalidResponse();
            Uri? signed;
            if (value.StartsWith("/object/sign/", StringComparison.Ordinal)) signed = new Uri(project + "/storage/v1" + value);
            else if (value.StartsWith("object/sign/", StringComparison.Ordinal)) signed = new Uri(project + "/storage/v1/" + value);
            else if (value.StartsWith("/storage/v1/object/sign/", StringComparison.Ordinal)) signed = new Uri(projectUri, value);
            else if (!Uri.TryCreate(value, UriKind.Absolute, out signed)) throw InvalidResponse();
            if (signed.Scheme != expected.Scheme || signed.Host != expected.Host || signed.Port != expected.Port ||
                signed.UserInfo.Length != 0 || signed.Fragment.Length != 0 ||
                Uri.UnescapeDataString(signed.AbsolutePath) != Uri.UnescapeDataString(expected.AbsolutePath) ||
                !QueryHelpers.ParseQuery(signed.Query).TryGetValue("token", out var token) || token.Count != 1 || string.IsNullOrWhiteSpace(token[0]))
                throw InvalidResponse();
            return signed.AbsoluteUri;
        }
        catch (JsonException) { throw InvalidResponse(); }
        catch (UriFormatException) { throw InvalidResponse(); }
        catch (HttpRequestException) { throw new InvalidOperationException("Private document signing service is unavailable."); }
        catch (IOException) { throw new InvalidOperationException("Private document signing service is unavailable."); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new InvalidOperationException("Private document signing service timed out."); }
    }
    private static InvalidOperationException InvalidResponse() => new("Private document signing service returned an invalid response.");
}
