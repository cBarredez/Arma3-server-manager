using System.Net;
using Arma3Manager.Api.Configuration;
using Arma3Manager.Api.Security;
using Xunit;

namespace Arma3Manager.Api.Tests;

/// <summary>Sign-in attempt limits and how the client address is worked out behind nginx.</summary>
public sealed class LoginThrottleTests
{
    DateTimeOffset now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    LoginThrottle Throttle() => new(clock: () => now);

    // ── Limits ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void FiveFailuresFromOneAddressBlockItForFifteenMinutes()
    {
        var throttle = Throttle();
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            Assert.False(throttle.RecordFailure("1.1.1.1", true));
            Assert.Null(throttle.RetryAfter("1.1.1.1", true));
        }
        Assert.True(throttle.RecordFailure("1.1.1.1", true));
        Assert.Equal(TimeSpan.FromMinutes(15), throttle.RetryAfter("1.1.1.1", true));

        now += TimeSpan.FromMinutes(14);
        Assert.Equal(TimeSpan.FromMinutes(1), throttle.RetryAfter("1.1.1.1", false));
        now += TimeSpan.FromMinutes(1);
        Assert.Null(throttle.RetryAfter("1.1.1.1", true));
    }

    [Fact]
    public void OneBlockedAddressDoesNotBlockAnother()
    {
        var throttle = Throttle();
        for (var attempt = 0; attempt < 5; attempt++) throttle.RecordFailure("1.1.1.1", false);
        Assert.NotNull(throttle.RetryAfter("1.1.1.1", false));
        Assert.Null(throttle.RetryAfter("2.2.2.2", true));
    }

    [Fact]
    public void FailuresOlderThanTheWindowDoNotCount()
    {
        var throttle = Throttle();
        for (var attempt = 0; attempt < 4; attempt++) throttle.RecordFailure("1.1.1.1", true);
        now += TimeSpan.FromMinutes(16);
        Assert.False(throttle.RecordFailure("1.1.1.1", true));
        Assert.Null(throttle.RetryAfter("1.1.1.1", true));
    }

    [Fact]
    public void ACorrectPasswordClearsThatAddressesFailures()
    {
        var throttle = Throttle();
        for (var attempt = 0; attempt < 4; attempt++) throttle.RecordFailure("1.1.1.1", true);
        throttle.RecordSuccess("1.1.1.1");
        for (var attempt = 0; attempt < 4; attempt++) Assert.False(throttle.RecordFailure("1.1.1.1", true));
    }

    [Fact]
    public void TwentyFailuresAgainstThePanelAccountFromManyAddressesBlockTheAccount()
    {
        var throttle = Throttle();
        for (var attempt = 0; attempt < 19; attempt++) throttle.RecordFailure($"10.20.0.{attempt}", true);
        Assert.Null(throttle.RetryAfter("9.9.9.9", true));
        Assert.True(throttle.RecordFailure("10.20.0.99", true));

        // The account is blocked from any address; other usernames are not (they never match the account anyway).
        Assert.Equal(TimeSpan.FromMinutes(15), throttle.RetryAfter("9.9.9.9", true));
        Assert.Null(throttle.RetryAfter("9.9.9.9", false));
    }

    [Fact]
    public void UnknownUsernamesDoNotCountAgainstThePanelAccount()
    {
        var throttle = Throttle();
        for (var attempt = 0; attempt < 50; attempt++) throttle.RecordFailure($"10.30.0.{attempt}", false);
        Assert.Null(throttle.RetryAfter("9.9.9.9", true));
    }

    [Fact]
    public void TrackedAddressesStayBounded()
    {
        var throttle = new LoginThrottle(new LoginThrottleOptions(MaxTrackedClients: 100), () => now);
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            throttle.RecordFailure($"addr-{attempt}", false);
            now += TimeSpan.FromSeconds(1);
        }
        // The newest address is still tracked after the pruning.
        for (var attempt = 0; attempt < 4; attempt++) throttle.RecordFailure("addr-999", false);
        Assert.NotNull(throttle.RetryAfter("addr-999", false));
    }

    // ── Client address behind nginx ─────────────────────────────────────────────────────────────

    static readonly IReadOnlyList<IPNetwork> Defaults = ClientAddress.DefaultTrustedProxies;

    [Fact]
    public void ADirectClientCannotChooseItsAddress() =>
        Assert.Equal("203.0.113.7", ClientAddress.Resolve(IPAddress.Parse("203.0.113.7"), "1.2.3.4", Defaults));

    [Fact]
    public void BehindTheBundledNginxTheAddressNginxSawIsUsed() =>
        Assert.Equal("203.0.113.7", ClientAddress.Resolve(IPAddress.Parse("10.89.0.5"), "203.0.113.7", Defaults));

    [Fact]
    public void AddressesTheBrowserPrependsAreIgnored() =>
        // nginx appends what it saw; anything to its left came from the browser.
        Assert.Equal("203.0.113.7", ClientAddress.Resolve(IPAddress.Parse("10.89.0.5"), "6.6.6.6, 203.0.113.7", Defaults));

    [Fact]
    public void AChainOfLocalProxiesIsWalkedBack() =>
        Assert.Equal("203.0.113.7", ClientAddress.Resolve(IPAddress.Parse("10.89.0.5"), "203.0.113.7, 127.0.0.1", Defaults));

    [Fact]
    public void AHomeLanMachineIsNotTrustedByDefault() =>
        Assert.Equal("192.168.1.50", ClientAddress.Resolve(IPAddress.Parse("192.168.1.50"), "1.2.3.4", Defaults));

    [Fact]
    public void IPv4MappedAddressesAreNormalized() =>
        Assert.Equal("203.0.113.7", ClientAddress.Resolve(IPAddress.Parse("::ffff:10.89.0.5"), "203.0.113.7", Defaults));

    [Fact]
    public void ExtraProxiesCanBeTrustedByAddressOrRange()
    {
        var networks = ClientAddress.ParseNetworks(["192.168.1.10", "198.51.100.0/24"]);
        Assert.Equal(2, networks.Count);
        var trusted = Defaults.Concat(networks).ToList();
        Assert.Equal("203.0.113.7", ClientAddress.Resolve(IPAddress.Parse("192.168.1.10"), "203.0.113.7", trusted));
        Assert.Throws<InvalidDataException>(() => ClientAddress.ParseNetworks(["not-an-ip"]));
    }

    [Fact]
    public void TrustedProxiesAreReadFromTheConfigFile()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"a3mgr-proxies-{Guid.NewGuid():N}"));
        try
        {
            var file = Path.Combine(directory.FullName, "manager.toml");
            File.WriteAllText(file, "[web]\npassword = \"test-panel-password\"\nsession_secret = \"01234567890123456789012345678901\"\ntrusted_proxies = [\"192.168.1.10\"]\n[server]\narma3_dir = \"/arma3\"\n");
            var config = AppConfig.LoadFiles(file);
            Assert.Contains(config.TrustedProxyNetworks(), network => network.Contains(IPAddress.Parse("192.168.1.10")));

            File.WriteAllText(file, "[web]\npassword = \"test-panel-password\"\nsession_secret = \"01234567890123456789012345678901\"\ntrusted_proxies = [\"nope\"]\n[server]\narma3_dir = \"/arma3\"\n");
            Assert.Throws<InvalidDataException>(() => AppConfig.LoadFiles(file));
        }
        finally { directory.Delete(true); }
    }
}
