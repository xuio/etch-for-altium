using System.Security.Cryptography;
using System.Text;

namespace Etch;

/// <summary>
/// HMAC request signing shared by the in-process HTTP host and its tests (managed_bridge.py signs the same strings).
/// Two canonical forms: a job form for typed actions (POST /v1/jobs, /v1/jobs/{id}/replay, /v1/dialog-policy/dismiss)
/// and a route form (etch-route-v1) for every other authenticated POST and DELETE plus the two raw-data reads
/// (GET /v1/artifacts/content, GET /v1/ui/snapshot.png). The route form starts with a fixed tag and the job form
/// with digits, so a signature for one can never verify as the other.
/// </summary>
public static class RequestSignatureCore
{
    public enum Kind { None, Job, Route }

    public const string RouteTag = "etch-route-v1";
    public const string MinimumClientVersion = "1.8.0";

    /// <summary>SHA-256 of the empty body, lowercase hex.</summary>
    public const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    /// <summary>Which signature an authenticated request needs. <paramref name="path"/> is route-relative, without query.</summary>
    public static Kind Classify(string method, string path)
    {
        if (method == "POST")
        {
            if (path == "/v1/jobs" || path == "/v1/dialog-policy/dismiss" ||
                (path.StartsWith("/v1/jobs/", StringComparison.Ordinal) && path.EndsWith("/replay", StringComparison.Ordinal)))
                return Kind.Job;
            return Kind.Route;
        }
        if (method == "GET" && (path == "/v1/artifacts/content" || path == "/v1/ui/snapshot.png"))
            return Kind.Route;
        if (method == "DELETE")   // DELETE /v1/profile (clears the profiler): signed like every other changing route
            return Kind.Route;
        return Kind.None;
    }

    /// <summary>The signature the host enforces: <see cref="Classify"/> when the config requires signed requests, else none.</summary>
    public static Kind Needed(bool requireSignedRequests, string method, string path) =>
        requireSignedRequests ? Classify(method, path) : Kind.None;

    /// <summary>server.json rule: a config that allows any client address other than loopback must require
    /// signed requests, so the bearer token alone (sent in every request) never authorizes a remote client. Returns the
    /// refusal message, or null when the config is fine. An entry that does not parse counts as remote (fail closed).</summary>
    public static string? RemoteWithoutSigningProblem(IEnumerable<string?>? allowedClientAddresses, bool requireSignedRequests)
    {
        if (requireSignedRequests)
            return null;
        foreach (var entry in allowedClientAddresses ?? [])
        {
            var value = (entry ?? "").Trim();
            if (value.Length == 0)
                continue;
            if (!IsLoopbackOnlyEntry(value))
                return $"RequireSignedRequests must be true when remote clients are allowed (allowedClientAddresses has {value}); run `etch setup --allow-remote` on the host, which turns signing on.";
        }
        return null;
    }

    /// <summary>Parses an allowedClientAddresses entry: an exact IP address (prefix -1) or address/prefix where the prefix
    /// is 1..32 (IPv4) or 1..128 (IPv6) written as plain digits. False for anything else (fail closed: it matches nothing
    /// and counts as remote).</summary>
    public static bool TryParseClientEntry(string? value, out System.Net.IPAddress address, out int prefix)
    {
        address = System.Net.IPAddress.None;
        prefix = -1;
        var text = (value ?? "").Trim();
        var slash = text.IndexOf('/');
        var host = slash < 0 ? text : text[..slash];
        if (host.Length == 0 || !System.Net.IPAddress.TryParse(host, out var parsed) || parsed is null)
            return false;
        if (slash >= 0)
        {
            var digits = text[(slash + 1)..];
            if (digits.Length is 0 or > 3 || !digits.All(char.IsAsciiDigit))
                return false;
            var bits = parsed.GetAddressBytes().Length * 8;
            prefix = int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
            if (prefix < 1 || prefix > bits)
                return false;
        }
        address = parsed;
        return true;
    }

    /// <summary>Whether an allowlist entry admits <paramref name="address"/>: an exact match, or the first prefix bits
    /// agree (same address family). A malformed entry or an out-of-range prefix matches nothing.</summary>
    public static bool ClientEntryMatches(string? value, System.Net.IPAddress address)
    {
        if (!TryParseClientEntry(value, out var network, out var prefix) || network.AddressFamily != address.AddressFamily)
            return false;
        if (prefix < 0)
            return network.Equals(address);
        var networkBytes = network.GetAddressBytes();
        var addressBytes = address.GetAddressBytes();
        for (var bit = 0; bit < prefix; bit++)
        {
            var mask = 0x80 >> (bit % 8);
            if ((networkBytes[bit / 8] & mask) != (addressBytes[bit / 8] & mask))
                return false;
        }
        return true;
    }

    /// <summary>True only when every address the entry admits is loopback: IPv4 127.x.y.z with no prefix or /8../32, or
    /// ::1 with no prefix or /128. 127.0.0.1/1 (half of IPv4), ::1/1, mapped forms and malformed entries are remote.</summary>
    public static bool IsLoopbackOnlyEntry(string? value)
    {
        if (!TryParseClientEntry(value, out var address, out var prefix))
            return false;
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            return address.GetAddressBytes()[0] == 127 && (prefix < 0 || prefix >= 8);
        return address.Equals(System.Net.IPAddress.IPv6Loopback) && (prefix < 0 || prefix == 128);
    }

    public static string JobCanonical(long unix, string nonce, string action, string? idempotencyKey, string rawParams) =>
        $"{unix}\n{nonce}\n{action}\n{idempotencyKey ?? ""}\n{rawParams}";

    /// <summary>Route form: instance selector header as sent (empty when absent), method, route-relative path,
    /// raw query string as sent (no leading '?'), and the body SHA-256 (lowercase hex).</summary>
    public static string RouteCanonical(long unix, string nonce, string instanceHeader, string method, string path, string rawQuery, string bodySha256) =>
        $"{RouteTag}\n{unix}\n{nonce}\n{instanceHeader}\n{method}\n{path}\n{rawQuery}\n{bodySha256.ToLowerInvariant()}";

    /// <summary>Route-relative path the host routes and signs: the instance route base stripped, trailing '/' trimmed;
    /// null when the request is outside the base.</summary>
    public static string? RoutePath(string absolutePath, string routeBase)
    {
        if (routeBase.Length != 0 && !absolutePath.StartsWith(routeBase + "/", StringComparison.Ordinal))
            return null;
        return absolutePath[routeBase.Length..].TrimEnd('/');
    }

    /// <summary>The raw query string of a request target (absolute or origin form), without the '?'.</summary>
    public static string RawQuery(string? rawUrl)
    {
        if (string.IsNullOrEmpty(rawUrl))
            return "";
        var index = rawUrl.IndexOf('?');
        return index < 0 ? "" : rawUrl[(index + 1)..];
    }

    public static string Sign(string secret, string canonical)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public static bool SignatureMatches(string secret, string canonical, string supplied)
    {
        var expected = Encoding.ASCII.GetBytes(Sign(secret, canonical));
        var actual = Encoding.ASCII.GetBytes(supplied.ToLowerInvariant());
        return actual.Length == expected.Length && CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>Header shape check; null when well formed, else the refusal message (names the client upgrade).</summary>
    public static string? HeaderProblem(string? timestamp, string? nonce, string? signature, out long unix)
    {
        unix = 0;
        if (timestamp is null && nonce is null && signature is null)
            return $"This etch plugin requires HMAC-signed requests on this route; upgrade the etch client to {MinimumClientVersion} or newer and set ETCH_HMAC_SECRET.";
        if (!long.TryParse(timestamp, out unix) || string.IsNullOrWhiteSpace(nonce) || nonce.Length > 128 || string.IsNullOrWhiteSpace(signature) || signature.Length != 64)
            return "Signed requests require the X-Etch-Timestamp, X-Etch-Nonce (at most 128 chars) and X-Etch-Signature (HMAC-SHA256 hex) headers.";
        return null;
    }
}
