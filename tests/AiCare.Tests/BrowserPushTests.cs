using AiCare.Infrastructure;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AiCare.Tests;
public sealed class BrowserPushTests
{
    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("synthetic-token-with\nnewline")]
    [InlineData("https://elsewhere.invalid/token")]
    public void InvalidRegistrationsAreRejected(string fid) => Assert.False(BrowserPushSecurity.FidValid(fid));

    [Fact]
    public void MissingConfigurationAndBranchApprovalFailClosed()
    {
        var c = new ConfigurationBuilder().Build();
        Assert.False(BrowserPushSecurity.Configured(c)); Assert.False(BrowserPushSecurity.BranchAllowed(c, Guid.NewGuid()));
    }

    [Fact]
    public void StoredFidUsesRetainedKeyAndBoundOwnerContext()
    {
        var c = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Push:ActiveKeyId"] = "synthetic", ["Push:EncryptionKeys:synthetic"] = Convert.ToBase64String(Enumerable.Repeat((byte)31, 32).ToArray()) }).Build();
        var org = Guid.NewGuid(); var user = Guid.NewGuid(); var device = Guid.NewGuid(); const string fid = "syntheticFID1234567890";
        var encrypted = BrowserPushSecurity.Protect(fid, c, org, user, device);
        Assert.Equal(fid, BrowserPushSecurity.Unprotect(encrypted.Value, encrypted.KeyId, c, org, user, device));
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => BrowserPushSecurity.Unprotect(encrypted.Value, encrypted.KeyId, c, Guid.NewGuid(), user, device));
        c["Push:ActiveKeyId"] = "next";
        Assert.Equal(fid, BrowserPushSecurity.Unprotect(encrypted.Value, encrypted.KeyId, c, org, user, device));
    }

    [Fact]
    public void ProviderPayloadContainsOnlyGenericCategoryAndDeliveryIdentifier()
    {
        var id = Guid.NewGuid(); var message = FirebaseBrowserPushTransport.MessageFor("syntheticFID1234567890", id);
        Assert.Equal("syntheticFID1234567890", message.Fid); Assert.Null(message.Notification); Assert.Null(message.Topic); Assert.Null(message.Condition);
        Assert.Equal(2, message.Data.Count); Assert.Equal("aicare.update", message.Data["type"]); Assert.Equal(id.ToString("D"), message.Data["deliveryId"]);
        Assert.Equal("300", message.Webpush.Headers["TTL"]);
    }
}
