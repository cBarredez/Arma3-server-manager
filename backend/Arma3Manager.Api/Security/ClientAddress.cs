using System.Net;

namespace Arma3Manager.Api.Security;

/// <summary>
/// The address of the browser behind the bundled nginx. Behind a proxy every request arrives from the proxy's own
/// address, so limiting by that would let one attacker lock the admin out too. X-Forwarded-For is only believed when
/// the request comes from a trusted proxy, and it is read right to left: each trusted hop is skipped, and the first
/// address that is not a trusted proxy is the client. Values a browser puts at the left of the header are ignored.
/// </summary>
public static class ClientAddress
{
    /// <summary>
    /// Trusted by default: loopback and the private ranges container networks use (Podman 10.88-10.89.x.x, Docker
    /// 172.16-31.x.x). Home LANs (192.168.x.x) are NOT trusted by default, so a machine on the LAN that can reach the
    /// API port directly cannot fake its address. Extra proxies come from web.trusted_proxies.
    /// </summary>
    public static readonly IReadOnlyList<IPNetwork> DefaultTrustedProxies =
    [
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("::1/128"),
        IPNetwork.Parse("fc00::/7"),
    ];

    /// <summary>Parses "10.0.0.5" or "192.168.1.0/24" entries; a single address becomes a /32 (or /128).</summary>
    public static IReadOnlyList<IPNetwork> ParseNetworks(IEnumerable<string> values)
    {
        var networks = new List<IPNetwork>();
        foreach (var raw in values.Select(value => value.Trim()).Where(value => value.Length > 0))
        {
            if (IPNetwork.TryParse(raw, out var network)) networks.Add(network);
            else if (IPAddress.TryParse(raw, out var address))
                networks.Add(new IPNetwork(Normalize(address), address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128));
            else throw new InvalidDataException($"web.trusted_proxies entry '{raw}' must be an IP address or a CIDR range like 192.168.1.0/24");
        }
        return networks;
    }

    public static string Resolve(HttpContext http, IReadOnlyList<IPNetwork> trustedProxies) =>
        Resolve(http.Connection.RemoteIpAddress, http.Request.Headers["X-Forwarded-For"].ToString(), trustedProxies);

    public static string Resolve(IPAddress? remote, string? forwardedFor, IReadOnlyList<IPNetwork> trustedProxies)
    {
        if (remote is null) return "unknown";
        var current = Normalize(remote);
        var hops = (forwardedFor ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var index = hops.Length - 1; index >= 0 && IsTrusted(current, trustedProxies); index--)
        {
            if (!IPAddress.TryParse(hops[index], out var hop)) break;
            current = Normalize(hop);
        }
        return current.ToString();
    }

    static bool IsTrusted(IPAddress address, IReadOnlyList<IPNetwork> trustedProxies) =>
        trustedProxies.Any(network => network.Contains(address));

    static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
