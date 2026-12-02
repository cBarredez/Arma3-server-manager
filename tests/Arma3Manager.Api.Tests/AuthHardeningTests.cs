using Arma3Manager.Api.Configuration;
using Arma3Manager.Api.Security;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Xunit;

namespace Arma3Manager.Api.Tests;

/// <summary>Steam OpenID sign-in checks and the cross-origin policy.</summary>
public sealed class AuthHardeningTests
{
    const string Base = "https://panel.example.com";
    const string SteamId = "76561198000000001";
    static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    static Dictionary<string, string> ValidResponse(Action<Dictionary<string, string>>? change = null)
    {
        var query = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["openid.ns"] = SteamOpenId.Namespace,
            ["openid.mode"] = "id_res",
            ["openid.op_endpoint"] = SteamOpenId.Endpoint,
            ["openid.claimed_id"] = $"https://steamcommunity.com/openid/id/{SteamId}",
            ["openid.identity"] = $"https://steamcommunity.com/openid/id/{SteamId}",
            ["openid.return_to"] = SteamOpenId.ReturnUrl(Base),
            ["openid.response_nonce"] = "2026-12-02T11:59:30Zabc123",
            ["openid.assoc_handle"] = "1234567890",
            ["openid.signed"] = "signed,op_endpoint,claimed_id,identity,return_to,response_nonce,assoc_handle",
            ["openid.sig"] = "c2lnbmF0dXJl",
        };
        change?.Invoke(query);
        return query;
    }

    static string? ErrorOf(Dictionary<string, string> query) =>
        SteamOpenId.ValidateResponse(query, SteamOpenId.ReturnUrl(Base), Now).Error;

    // ── Steam sign-in is off unless explicitly configured ───────────────────────────────────────

    [Fact]
    public void SteamSignInNeedsOwnersAndATrustedPublicUrl()
    {
        Assert.False(SteamOpenId.SignInEnabled([], Base));
        Assert.False(SteamOpenId.SignInEnabled([SteamId], ""));
        Assert.False(SteamOpenId.SignInEnabled([SteamId], "panel.example.com"));
        Assert.False(SteamOpenId.SignInEnabled([SteamId], "ftp://panel.example.com"));
        Assert.True(SteamOpenId.SignInEnabled([SteamId], Base + "/"));
        Assert.Equal(Base, SteamOpenId.TrustedBaseUrl(Base + "/"));
    }

    // ── The Steam response ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void AGenuineLookingResponseIsAccepted()
    {
        var (assertion, error) = SteamOpenId.ValidateResponse(ValidResponse(), SteamOpenId.ReturnUrl(Base), Now);
        Assert.Null(error);
        Assert.Equal(SteamId, assertion!.SteamId);
    }

    [Fact]
    public void ACancelledLoginIsReportedAsCancelled() =>
        Assert.Equal("cancelled", ErrorOf(ValidResponse(q => q["openid.mode"] = "cancel")));

    [Fact]
    public void AResponseFromAnotherProviderIsRejected() =>
        Assert.Equal("invalid", ErrorOf(ValidResponse(q => q["openid.op_endpoint"] = "https://evil.example/openid/login")));

    [Theory]
    [InlineData("signed,op_endpoint,identity,return_to,response_nonce")]       // claimed_id not signed: could be swapped
    [InlineData("signed,op_endpoint,claimed_id,identity,response_nonce")]      // return_to not signed
    [InlineData("")]
    public void EveryFieldWeRelyOnMustBeSigned(string signed) =>
        Assert.Equal("invalid", ErrorOf(ValidResponse(q => q["openid.signed"] = signed)));

    [Fact]
    public void AnAssertionMeantForAnotherSiteIsRejected() =>
        Assert.Equal("invalid", ErrorOf(ValidResponse(q => q["openid.return_to"] = "https://attacker.example/auth/steam/return")));

    [Theory]
    [InlineData("https://evil.example/openid/id/76561198000000001")]
    [InlineData("http://steamcommunity.com/openid/id/76561198000000001")]
    [InlineData("https://steamcommunity.com/openid/id/123")]
    public void OnlyAGenuineSteamId64IsAccepted(string claimedId) =>
        Assert.Equal("no_id", ErrorOf(ValidResponse(q => { q["openid.claimed_id"] = claimedId; q["openid.identity"] = claimedId; })));

    [Fact]
    public void ClaimedIdAndIdentityMustMatch() =>
        Assert.Equal("invalid", ErrorOf(ValidResponse(q => q["openid.identity"] = "https://steamcommunity.com/openid/id/76561198000000002")));

    [Theory]
    [InlineData("2026-12-02T11:50:00Zold")]
    [InlineData("2026-12-02T12:10:00Zfuture")]
    [InlineData("not-a-nonce")]
    public void StaleOrMalformedNoncesAreRejected(string nonce) =>
        Assert.Equal("expired", ErrorOf(ValidResponse(q => q["openid.response_nonce"] = nonce)));

    [Fact]
    public void ANonceCanOnlyBeUsedOnce()
    {
        var cache = new SteamNonceCache();
        Assert.True(cache.TryUse("2026-12-02T11:59:30Zabc", Now));
        Assert.False(cache.TryUse("2026-12-02T11:59:30Zabc", Now.AddMinutes(1)));
        Assert.True(cache.TryUse("2026-12-02T11:59:31Zdef", Now));
    }

    [Theory]
    [InlineData("ns:http://specs.openid.net/auth/2.0\nis_valid:true\n", true)]
    [InlineData("ns:http://specs.openid.net/auth/2.0\nis_valid:false\n", false)]
    [InlineData("<html>is_valid:true</html>", false)]
    [InlineData("", false)]
    public void OnlyAnExactIsValidLineCountsAsConfirmed(string body, bool expected) =>
        Assert.Equal(expected, SteamOpenId.IsValidCheckResponse(body));

    [Fact]
    public void OnlyOpenIdFieldsAreSentBackToSteam()
    {
        var form = SteamOpenId.CheckAuthenticationForm(new Dictionary<string, string>(ValidResponse()) { ["extra"] = "x" });
        Assert.Equal("check_authentication", form["openid.mode"]);
        Assert.DoesNotContain("extra", form.Keys);
    }

    [Fact]
    public void TheLoginRedirectPointsBackToThePanel()
    {
        var url = SteamOpenId.LoginUrl(Base);
        Assert.StartsWith(SteamOpenId.Endpoint + "?", url);
        Assert.Contains(Uri.EscapeDataString(SteamOpenId.ReturnUrl(Base)), url);
        Assert.Contains("openid.realm=" + Uri.EscapeDataString(Base), url);
    }

    // ── Cross-origin policy ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void WithoutConfiguredOriginsNoOtherSiteIsAllowed()
    {
        var policy = Build([]);
        Assert.False(policy.IsOriginAllowed("https://evil.example"));
        Assert.False(policy.IsOriginAllowed("http://localhost:4321"));
    }

    [Fact]
    public void OnlyConfiguredOriginsAreAllowedWithCredentials()
    {
        var policy = Build(AppConfig.ParseOrigins("https://panel.example.com/, http://localhost:4321"));
        Assert.True(policy.SupportsCredentials);
        Assert.True(policy.IsOriginAllowed("https://panel.example.com"));
        Assert.True(policy.IsOriginAllowed("http://localhost:4321"));
        Assert.False(policy.IsOriginAllowed("https://evil.example"));
        Assert.False(policy.IsOriginAllowed("https://panel.example.com.evil.example"));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("https://*.example.com")]
    [InlineData("https://panel.example.com/app")]
    [InlineData("panel.example.com")]
    [InlineData("https://panel.example.com?x=1")]
    public void InvalidOriginsFailAtStartup(string value) =>
        Assert.Throws<InvalidDataException>(() => AppConfig.ParseOrigins(value));

    [Fact]
    public void EmptyOriginSettingMeansSameOriginOnly()
    {
        Assert.Empty(AppConfig.ParseOrigins(null));
        Assert.Empty(AppConfig.ParseOrigins("  "));
    }

    static CorsPolicy Build(IReadOnlyList<string> origins)
    {
        var builder = new CorsPolicyBuilder();
        CorsSetup.Apply(builder, origins);
        return builder.Build();
    }
}
