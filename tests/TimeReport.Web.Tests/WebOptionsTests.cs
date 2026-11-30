using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using TimeReport.Web.Configuration;

namespace TimeReport.Web.Tests;

public sealed class WebOptionsTests
{
    [Fact]
    public void PasskeyOriginsAndSharedRpIdAreLoaded()
    {
        var options = Load(
            ("TIMEREPORT_WEBAUTHN_ORIGINS", "https://a.example.com,https://b.example.com"),
            ("TIMEREPORT_WEBAUTHN_RP_ID", "example.com"),
            ("TIMEREPORT_PASSKEY_REQUIRE_TOTP", "true"));

        Assert.True(options.PasskeysEnabled);
        Assert.Equal(
            ["https://a.example.com", "https://b.example.com"],
            options.WebAuthnOrigins);
        Assert.Equal("example.com", options.WebAuthnRpId);
        Assert.True(options.PasskeyRequireTotp);
    }

    [Fact]
    public void PasskeysAreDisabledWithoutOrigins()
    {
        var options = Load();

        Assert.False(options.PasskeysEnabled);
        Assert.Empty(options.WebAuthnOrigins);
    }

    [Fact]
    public void PasskeyOriginsRejectPlainHttpOutsideLoopback()
    {
        Assert.Throws<InvalidOperationException>(() => Load(
            ("TIMEREPORT_WEBAUTHN_ORIGINS", "http://time.example.com")));
    }

    [Fact]
    public void SharedRpIdMustBeAParentOfEveryOrigin()
    {
        Assert.Throws<InvalidOperationException>(() => Load(
            ("TIMEREPORT_WEBAUTHN_ORIGINS", "https://time.example.com"),
            ("TIMEREPORT_WEBAUTHN_RP_ID", "other.example")));
    }

    [Fact]
    public void SharedRpIdMustBeABareDnsName()
    {
        Assert.Throws<InvalidOperationException>(() => Load(
            ("TIMEREPORT_WEBAUTHN_ORIGINS", "https://time.example.com"),
            ("TIMEREPORT_WEBAUTHN_RP_ID", "https://example.com")));
    }

    private static WebOptions Load(params (string Key, string Value)[] values)
    {
        var settings = new Dictionary<string, string?>
        {
            ["TIMEREPORT_MASTER_KEY"] = Convert.ToBase64String(
                RandomNumberGenerator.GetBytes(32)),
            ["TIMEREPORT_DATA_DIR"] = Path.Combine(
                Path.GetTempPath(),
                "timereport-web-options-tests"),
        };
        foreach (var (key, value) in values)
        {
            settings[key] = value;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
        return WebOptions.Load(configuration);
    }
}
