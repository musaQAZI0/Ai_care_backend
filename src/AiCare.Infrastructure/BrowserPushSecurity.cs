using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace AiCare.Infrastructure;
public static class BrowserPushSecurity
{
    public const string ConsentVersion = "generic-v1";
    public static bool BranchAllowed(IConfiguration c, Guid branch) => branch != Guid.Empty &&
        (AllBranchesAllowed(c) || c.GetSection("Push:AllowedBranchIds").GetChildren().Any(x => Guid.TryParse(x.Value, out var id) && id == branch));
    public static bool AllBranchesAllowed(IConfiguration c) =>
        bool.TryParse(c["Push:AllowAllBranches"], out var allowed) && allowed;
    public static bool FidValid(string? fid) => fid is { Length: 22 } &&
        fid.All(x => char.IsAsciiLetterOrDigit(x) || x is '-' or '_');
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static byte[] Key(IConfiguration c, string id)
    {
        if (id.Length is < 1 or > 40 || id.Any(x => !char.IsAsciiLetterOrDigit(x) && x != '_')) throw new ArgumentException("Invalid push encryption configuration.");
        byte[] key;
        try { key = Convert.FromBase64String(c["Push:EncryptionKeys:" + id] ?? ""); }
        catch (FormatException) { throw new ArgumentException("Invalid push encryption configuration."); }
        if (key.Length != 32) throw new ArgumentException("Invalid push encryption configuration.");
        return key;
    }
    public static bool Configured(IConfiguration c)
    {
        try { _ = Key(c, c["Push:ActiveKeyId"] ?? ""); }
        catch (ArgumentException) { return false; }
        return !string.IsNullOrWhiteSpace(c["Push:ProjectId"]) && !string.IsNullOrWhiteSpace(c["Push:Web:ApiKey"]) &&
            !string.IsNullOrWhiteSpace(c["Push:Web:AppId"]) && !string.IsNullOrWhiteSpace(c["Push:Web:MessagingSenderId"]) &&
            !string.IsNullOrWhiteSpace(c["Push:Web:VapidPublicKey"]);
    }
    public static (string KeyId, byte[] Value) Protect(string fid, IConfiguration c, Guid org, Guid user, Guid device)
    {
        var id = c["Push:ActiveKeyId"] ?? ""; var nonce = RandomNumberGenerator.GetBytes(12); var tag = new byte[16];
        var plain = Encoding.UTF8.GetBytes(fid); var encrypted = new byte[plain.Length];
        using var aes = new AesGcm(Key(c, id), 16);
        aes.Encrypt(nonce, plain, encrypted, tag, Encoding.UTF8.GetBytes($"push:{org:N}:{user:N}:{device:N}"));
        return (id, nonce.Concat(tag).Concat(encrypted).ToArray());
    }
    public static string Unprotect(byte[] value, string id, IConfiguration c, Guid org, Guid user, Guid device)
    {
        if (value.Length < 28) throw new CryptographicException("Invalid stored push device.");
        var plain = new byte[value.Length - 28]; using var aes = new AesGcm(Key(c, id), 16);
        aes.Decrypt(value.AsSpan(0, 12), value.AsSpan(28), value.AsSpan(12, 16), plain, Encoding.UTF8.GetBytes($"push:{org:N}:{user:N}:{device:N}"));
        return Encoding.UTF8.GetString(plain);
    }
}
