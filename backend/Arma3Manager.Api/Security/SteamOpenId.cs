using System.Globalization;
using System.Text.RegularExpressions;

namespace Arma3Manager.Api.Security;

/// <summary>A Steam OpenID response that passed the local checks (Steam itself still has to confirm it).</summary>
public sealed record SteamAssertion(string SteamId, string ResponseNonce);

/// <summary>
/// Steam OpenID 2.0 sign-in. Steam login is only used to (a) sign in as one of the configured owner accounts or
/// (b) attach a Steam identity to a session that already signed in with the panel password.
/// Every check here rejects by default: the previous handler let any Steam account in when no owners were configured,
/// trusted an unsigned claimed_id and accepted assertions addressed to any site.
/// </summary>
public static class SteamOpenId
{
    public const string Endpoint = "https://steamcommunity.com/openid/login";
    public const string Namespace = "http://specs.openid.net/auth/2.0";
    public static readonly TimeSpan MaxNonceAge = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxFlowAge = TimeSpan.FromMinutes(10);

    static readonly Regex ClaimedIdPattern = new(@"^https://steamcommunity\.com/openid/id/(\d{17})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    // Without these in openid.signed, Steam's signature check would not cover them and they could be swapped freely.
    static readonly string[] RequiredSignedFields = ["op_endpoint", "claimed_id", "identity", "return_to", "response_nonce"];
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>
    /// The configured public URL of the panel, when it is a usable absolute http(s) URL. Request headers (Host,
    /// X-Forwarded-Host) are sent by the client and pass through nginx, so they cannot prove which site a Steam
    /// assertion was meant for; signing in with Steam therefore needs this value.
    /// </summary>
    public static string? TrustedBaseUrl(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return null;
        if (!Uri.TryCreate(configured.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return null;
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo)) return null;
        return configured.Trim().TrimEnd('/');
    }

    /// <summary>Signing in (not just linking) with Steam needs owner accounts and a trusted public URL.</summary>
    public static bool SignInEnabled(IReadOnlyCollection<string> ownerIds, string? baseUrl) =>
        ownerIds.Count > 0 && TrustedBaseUrl(baseUrl) is not null;

    public static string ReturnUrl(string baseUrl) => $"{baseUrl.TrimEnd('/')}/auth/steam/return";

    public static string LoginUrl(string baseUrl) =>
        Endpoint + QueryString(new Dictionary<string, string>
        {
            ["openid.ns"] = Namespace,
            ["openid.mode"] = "checkid_setup",
            ["openid.return_to"] = ReturnUrl(baseUrl),
            ["openid.realm"] = baseUrl.TrimEnd('/'),
            ["openid.identity"] = "http://specs.openid.net/auth/2.0/identifier_select",
            ["openid.claimed_id"] = "http://specs.openid.net/auth/2.0/identifier_select",
        });

    /// <summary>
    /// Local checks before asking Steam: the response must come from Steam, sign every field we rely on, be addressed
    /// to this panel's return URL, carry a SteamID64 and be fresh. Error codes match the panel's steam_error values.
    /// </summary>
    public static (SteamAssertion? Assertion, string? Error) ValidateResponse(
        IReadOnlyDictionary<string, string> query, string expectedReturnTo, DateTimeOffset now)
    {
        string Field(string name) => query.TryGetValue($"openid.{name}", out var value) ? value : "";

        if (Field("mode") != "id_res") return (null, "cancelled");
        if (Field("ns") != Namespace || Field("op_endpoint") != Endpoint) return (null, "invalid");

        var signed = Field("signed").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        if (RequiredSignedFields.Any(field => !signed.Contains(field))) return (null, "invalid");
        if (!string.Equals(Field("return_to"), expectedReturnTo, StringComparison.Ordinal)) return (null, "invalid");

        var claimedId = Field("claimed_id");
        if (!string.Equals(claimedId, Field("identity"), StringComparison.Ordinal)) return (null, "invalid");
        var match = ClaimedIdPattern.Match(claimedId);
        if (!match.Success) return (null, "no_id");

        var nonce = Field("response_nonce");
        if (!TryReadNonceTime(nonce, out var issued) || (now - issued).Duration() > MaxNonceAge) return (null, "expired");

        return (new SteamAssertion(match.Groups[1].Value, nonce), null);
    }

    /// <summary>OpenID nonces start with their UTC issue time, e.g. "2026-12-02T15:50:07Z..." .</summary>
    public static bool TryReadNonceTime(string nonce, out DateTimeOffset issued)
    {
        issued = default;
        return nonce.Length >= 20 && DateTimeOffset.TryParseExact(nonce[..20], "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out issued);
    }

    /// <summary>Only the openid.* fields of the response go back to Steam, with mode switched to check_authentication.</summary>
    public static Dictionary<string, string> CheckAuthenticationForm(IReadOnlyDictionary<string, string> query)
    {
        var form = query.Where(pair => pair.Key.StartsWith("openid.", StringComparison.Ordinal)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        form["openid.mode"] = "check_authentication";
        return form;
    }

    /// <summary>Steam answers with key:value lines; only an exact "is_valid:true" line counts.</summary>
    public static bool IsValidCheckResponse(string body) =>
        body.Split('\n').Any(line => line.Trim() == "is_valid:true");

    public static async Task<bool> VerifyWithSteamAsync(IReadOnlyDictionary<string, string> query, CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(CheckAuthenticationForm(query));
        using var response = await Http.PostAsync(Endpoint, content, cancellationToken);
        if (!response.IsSuccessStatusCode) return false;
        return IsValidCheckResponse(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    static string QueryString(Dictionary<string, string> values) =>
        "?" + string.Join('&', values.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
}

/// <summary>Remembers accepted Steam nonces for a while so one Steam response cannot sign in twice.</summary>
public sealed class SteamNonceCache
{
    static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);
    readonly Dictionary<string, DateTimeOffset> seen = new(StringComparer.Ordinal);
    readonly object gate = new();

    public bool TryUse(string nonce, DateTimeOffset now)
    {
        lock (gate)
        {
            foreach (var expired in seen.Where(pair => now - pair.Value > Retention).Select(pair => pair.Key).ToList())
                seen.Remove(expired);
            if (seen.ContainsKey(nonce)) return false;
            seen[nonce] = now;
            return true;
        }
    }
}
