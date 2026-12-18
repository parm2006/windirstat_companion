using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class DpapiSecretProtectorTests
{
    [Fact]
    public void Protect_and_Unprotect_roundtrips_api_key()
    {
        const string secret = "AIzaSyExampleKey_1234567890_TestOnly";

        string protectedValue = DpapiSecretProtector.Protect(secret);

        Assert.False(string.IsNullOrWhiteSpace(protectedValue));
        Assert.NotEqual(secret, protectedValue);
        Assert.Equal(secret, DpapiSecretProtector.Unprotect(protectedValue));
    }

    [Fact]
    public void Protect_empty_returns_empty_and_Unprotect_invalid_returns_null()
    {
        Assert.Equal(string.Empty, DpapiSecretProtector.Protect(string.Empty));
        Assert.Null(DpapiSecretProtector.Unprotect(null));
        Assert.Null(DpapiSecretProtector.Unprotect(string.Empty));
        Assert.Null(DpapiSecretProtector.Unprotect("   "));
        Assert.Null(DpapiSecretProtector.Unprotect("not-valid-base64!!!"));
        Assert.Null(DpapiSecretProtector.Unprotect(Convert.ToBase64String([1, 2, 3, 4])));
    }
}
