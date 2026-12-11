using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Pure parts of the per-feature Altium compatibility gate (no Altium, no host state), shared with the Mac tests:
/// qualification records (org.etch.altium-qualification v1), the maintainer list (org.etch.altium-compat v1, Ed25519),
/// the self-test path rule and the hint lines the client prints verbatim.</summary>
internal static class AltiumCompatCore
{
    internal const string RecordsSchema = "org.etch.altium-qualification";
    internal const string ListSchema = "org.etch.altium-compat";
    internal const string CanaryRoot = @"C:\Etch\canaries";
    internal static readonly string[] Kinds = ["maintainer", "selftest", "manual"];   // precedence order

    internal static string UnqualifiedHint(string altiumVersion, string? family) =>
        $"Altium {altiumVersion} is new for etch: run `etch upgrade check` (self test) or " +
        $"`etch upgrade qualify --manual --family {family ?? "<family>"} --reason \"...\"`, " +
        "or wait for the maintainer list (`etch update check`)";

    internal static string IncompatibleHint(string altiumVersion, string action) =>
        $"{action} does not work with Altium {altiumVersion} (its Altium API changed); update etch (`etch update check`)";

    internal const string HostIncompatibleMessage = "this etch does not support this Altium version; update etch";

    internal sealed record Refused(string Code, string Message, Dictionary<string, object?> Details);

    /// <summary>The oldest Altium release etch writes on (the Python side's ALTIUM_MINIMUM_SUPPORTED). Older builds keep
    /// reads; a write is refused even when an old qualification record (for example a 26.10 compat record) applies.</summary>
    internal const string MinimumSupported = "26.12";
    internal const string UnsupportedMessage = "etch writes need Altium " + MinimumSupported + " or newer; reads still work";

    /// <summary>True when an Altium version (<c>26.12.2.9</c>, <c>26.12</c>) is <see cref="MinimumSupported"/> or newer. Unreadable = false.</summary>
    internal static bool Supported(string? altiumVersion)
    {
        static int[]? Key(string? value)
        {
            var parts = (value ?? "").Split('.');
            if (parts.Length < 2) return null;
            var key = new int[2];
            for (var i = 0; i < 2; i++)
                if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out key[i])) return null;
            return key;
        }
        var version = Key(altiumVersion);
        var minimum = Key(MinimumSupported)!;
        return version is not null && (version[0] > minimum[0] || (version[0] == minimum[0] && version[1] >= minimum[1]));
    }

    /// <summary>The dispatcher's compatibility decision before any lease (null = run): an incompatible host serves only
    /// system.ping/system.worker.status; an action the probe hid is refused (reads and writes); a write needs a qualified
    /// family, or a self-test marker whose targets are all inside its work dir. Reads are never blocked by qualification.</summary>
    internal static Refused? Refusal(string action, string family, bool mutating, string altiumVersion, SurfaceVerdict host,
        SurfaceVerdict? verdict, Func<bool> familyQualified, (bool Allowed, string Reason)? selfTest)
    {
        Dictionary<string, object?> Details(string hint) => new() { ["hint"] = hint, ["altium_version"] = altiumVersion, ["family"] = family, ["action"] = action };
        if (host.State == "incompatible" && action is not ("system.ping" or "system.worker.status"))
        {
            var d = Details(HostIncompatibleMessage + " (`etch update check`)");
            d["reasons"] = host.Reasons;
            return new("ALTIUM_HOST_INCOMPATIBLE", HostIncompatibleMessage, d);
        }
        if (verdict?.State == "incompatible")
        {
            var d = Details(IncompatibleHint(altiumVersion, action));
            d["reasons"] = verdict.Reasons;
            return new("ALTIUM_SURFACE_INCOMPATIBLE", IncompatibleHint(altiumVersion, action), d);
        }
        if (mutating && !Supported(altiumVersion))
            return new("ALTIUM_UNSUPPORTED", UnsupportedMessage, Details("update Altium Designer to " + MinimumSupported + " or newer; etch 1.8.0 still writes on 26.10"));
        if (!mutating || familyQualified() || selfTest is { Allowed: true })
            return null;
        var u = Details(UnqualifiedHint(altiumVersion, family));
        if (selfTest is { } st)
            u["self_test"] = st.Reason;
        return new("ALTIUM_FAMILY_UNQUALIFIED", UnqualifiedHint(altiumVersion, family), u);
    }

    /// <summary>A record applies when it names this Altium version and every module hash it lists (at least one) matches.</summary>
    internal static bool Applies(JsonNode? record, string altiumVersion, IReadOnlyDictionary<string, string> running)
    {
        if (record is not JsonObject o || o["altium_version"]?.GetValueKind() != JsonValueKind.String || (string?)o["altium_version"] != altiumVersion)
            return false;
        if (o["modules_sha256"] is not JsonObject modules || modules.Count == 0)
            return false;
        return modules.All(pair => pair.Value?.GetValueKind() == JsonValueKind.String && running.TryGetValue(pair.Key, out var sha)
            && string.Equals(sha, (string?)pair.Value, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The families a compatibility summary qualifies: those of promoted capabilities only, distinct and ordinal
    /// sorted. Test-only diagnostics (the overlay's family <c>test</c>) are admitted but never a family to qualify.</summary>
    internal static string[] QualifiableFamilies(IEnumerable<(string Family, string Maturity)> catalogue) =>
        catalogue.Where(c => c.Maturity != CapabilityMaturityCore.TestOnly).Select(c => c.Family)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    internal static string[] Families(JsonNode? record) =>
        record?["families"] is JsonArray families ? families.Where(f => f?.GetValueKind() == JsonValueKind.String).Select(f => (string)f!).ToArray() : [];

    /// <summary>{family: (kind, at)} of the best applying record per family (maintainer, then selftest, then manual);
    /// families without one are absent (unqualified).</summary>
    internal static Dictionary<string, (string Kind, string? At)> Qualification(IEnumerable<JsonNode?> records, string altiumVersion,
        IReadOnlyDictionary<string, string> running, IEnumerable<string> families)
    {
        if (!Supported(altiumVersion))
            return new Dictionary<string, (string, string?)>(StringComparer.Ordinal);   // no record qualifies an unsupported Altium
        var applying = records.Where(r => Applies(r, altiumVersion, running) && Array.IndexOf(Kinds, (string?)r!["kind"]) >= 0)
            .OrderBy(r => Array.IndexOf(Kinds, (string?)r!["kind"])).ToArray();
        var result = new Dictionary<string, (string, string?)>(StringComparer.Ordinal);
        foreach (var family in families)
            if (applying.FirstOrDefault(r => Families(r).Contains("*") || Families(r).Contains(family)) is { } best)
                result[family] = ((string)best["kind"]!, best["at"]?.GetValueKind() == JsonValueKind.String ? (string?)best["at"] : null);
        return result;
    }

    /// <summary>The records of an org.etch.altium-qualification v1 document; an unreadable document is an error, never "no records".</summary>
    internal static JsonArray ParseRecords(string text)
    {
        var doc = JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException("not a JSON object");
        if ((string?)doc["schema"] != RecordsSchema || doc["version"]?.GetValue<int>() != 1 || doc["records"] is not JsonArray records)
            throw new InvalidDataException($"not an {RecordsSchema} version 1 document");
        return records;
    }

    /// <summary>The document text with <paramref name="records"/> (sorted keys, like the client's writer).</summary>
    internal static string RecordsDocument(IEnumerable<JsonNode?> records) =>
        Sorted(new JsonObject { ["schema"] = RecordsSchema, ["version"] = 1, ["records"] = new JsonArray(records.Select(r => r?.DeepClone()).ToArray()) })!
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";

    internal static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray a => new JsonArray(a.Select(Sorted).ToArray()),
        _ => node?.DeepClone()
    };

    /// <summary>True when every absolute Windows path among the job parameters (string values at any depth; at least one)
    /// lies inside <paramref name="workDir"/>, and the work dir is an upgrade-check folder directly under the canary root.
    /// ".." segments, UNC and device paths never qualify.</summary>
    internal static bool SelfTestTargetsInside(JsonElement parameters, string workDir, out string reason, string instanceId = "default")
    {
        var dir = SelfTestWorkDir(workDir, instanceId);
        if (dir is null)
        {
            reason = $"self_test.work_dir must be {CanaryRoot}\\[instances\\<id>\\]upgrade-check-<stamp> of this instance";
            return false;
        }
        var paths = new List<string>();
        Collect(parameters, paths);
        if (paths.Count == 0)
        {
            reason = "the job names no target path";
            return false;
        }
        foreach (var path in paths)
        {
            var normal = Normal(path);
            if (normal is null || !(normal.Equals(dir, StringComparison.OrdinalIgnoreCase) || normal.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                reason = $"target path {path} is outside the self-test work dir";
                return false;
            }
        }
        reason = "";
        return true;
    }

    /// <summary>The normalized work dir when it is &lt;canary root&gt;\upgrade-check-&lt;stamp&gt; (default instance) or
    /// &lt;canary root&gt;\instances\&lt;id&gt;\upgrade-check-&lt;stamp&gt; (named instance), else null.</summary>
    /// <summary>Clear the read-only attribute of every file below <paramref name="dir"/> (links are not entered) so a
    /// recursive delete can remove it: git marks its object files read-only, and the self test creates a repository.
    /// Returns how many files were changed.</summary>
    internal static int ClearReadOnly(string dir)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        var cleared = 0;
        foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*", options))
        {
            if (!file.Attributes.HasFlag(FileAttributes.ReadOnly))
                continue;
            file.Attributes &= ~FileAttributes.ReadOnly;
            cleared++;
        }
        return cleared;
    }

    internal static string? SelfTestWorkDir(string workDir, string instanceId = "default")
    {
        var dir = Normal(workDir);
        var parent = instanceId == "default" ? CanaryRoot : CanaryRoot + @"\instances\" + instanceId;
        var prefix = parent + @"\upgrade-check-";
        return dir is not null && dir.Length > prefix.Length && dir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && !dir[(parent.Length + 1)..].Contains('\\') ? dir : null;
    }

    private static void Collect(JsonElement value, List<string> paths)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object: foreach (var p in value.EnumerateObject()) Collect(p.Value, paths); break;
            case JsonValueKind.Array: foreach (var v in value.EnumerateArray()) Collect(v, paths); break;
            case JsonValueKind.String:
                var s = value.GetString() ?? "";
                if (s.StartsWith(@"\\", StringComparison.Ordinal) || s.StartsWith("//", StringComparison.Ordinal)
                    || (s.Length >= 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && s[2] is '\\' or '/'))
                    paths.Add(s);
                break;
        }
    }

    /// <summary>Drive-absolute path with '\' separators, no trailing '\', no "." segments; null for UNC/device paths or "..".</summary>
    internal static string? Normal(string path)
    {
        var p = path.Replace('/', '\\');
        if (p.Length < 3 || !char.IsAsciiLetter(p[0]) || p[1] != ':' || p[2] != '\\')
            return null;
        var parts = p[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Where(s => s != ".").ToArray();
        if (parts.Any(s => s == ".." || s.EndsWith('.') || s.EndsWith(' ') || s.Contains(':')))
            return null;
        return char.ToUpperInvariant(p[0]) + @":\" + string.Join('\\', parts);
    }

    /// <summary>Families of the verified list's entries for this etch version and exactly this Altium build (version and the
    /// same module set); null when the list is not an org.etch.altium-compat v1 document.</summary>
    internal static (long Serial, string[] Families)? MaintainerFamilies(byte[] list, string etchVersion, string? surfaceSha256, string altiumVersion,
        IReadOnlyDictionary<string, string> running)
    {
        if (JsonNode.Parse(list) is not JsonObject doc || (string?)doc["schema"] != ListSchema || doc["version"]?.GetValue<int>() != 1
            || doc["serial"]?.GetValueKind() != JsonValueKind.Number || doc["entries"] is not JsonArray entries)
            return null;
        var families = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries.OfType<JsonObject>())
        {
            if ((string?)entry["etch_version"] != etchVersion)
                continue;
            if (surfaceSha256 is not null && entry["etch_surface_sha256"] is { } s && !string.Equals((string?)s, surfaceSha256, StringComparison.OrdinalIgnoreCase))
                continue;
            var build = new JsonObject { ["altium_version"] = entry["altium_version"]?.DeepClone(), ["modules_sha256"] = entry["altium_modules_sha256"]?.DeepClone() };
            if (!Applies(build, altiumVersion, running) || ((JsonObject)build["modules_sha256"]!).Count != running.Count)
                continue;
            foreach (var family in Families(entry))
                families.Add(family);
        }
        return (doc["serial"]!.GetValue<long>(), families.Contains("*") ? ["*"] : families.ToArray());
    }
}

/// <summary>Ed25519 signature verification only (RFC 8032 5.1.7), the same arithmetic as the client's ed25519_verify.py:
/// canonical point decoding, S below the group order, cofactorless [S]B == R + [k]A. Not constant-time (all inputs are public).</summary>
internal static class Ed25519Verify
{
    private static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
    private static readonly BigInteger L = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493");
    private static readonly BigInteger D = Mod(-121665 * Inv(121666));
    private static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) / 4, P);
    private static readonly (BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) G = Base();
    private static readonly byte[] SpkiPrefix = Convert.FromHexString("302a300506032b6570032100");

    private static BigInteger Mod(BigInteger x) { var r = x % P; return r.Sign < 0 ? r + P : r; }
    private static BigInteger Inv(BigInteger x) => BigInteger.ModPow(Mod(x), P - 2, P);
    private static BigInteger Le(ReadOnlySpan<byte> b) => new(b, isUnsigned: true, isBigEndian: false);

    private static (BigInteger, BigInteger, BigInteger, BigInteger) Base()
    {
        var y = Mod(4 * Inv(5));
        var x = RecoverX(y, 0)!.Value;
        return (x, y, 1, Mod(x * y));
    }

    private static BigInteger? RecoverX(BigInteger y, int sign)
    {
        if (y >= P) return null;
        var x2 = Mod((y * y - 1) * Inv(D * y * y + 1));
        if (x2.IsZero) return sign != 0 ? null : BigInteger.Zero;
        var x = BigInteger.ModPow(x2, (P + 3) / 8, P);
        if (!Mod(x * x - x2).IsZero) x = Mod(x * SqrtM1);
        if (!Mod(x * x - x2).IsZero) return null;
        if ((int)(x & 1) != sign) x = P - x;
        return x;
    }

    private static (BigInteger, BigInteger, BigInteger, BigInteger) Add((BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) a, (BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) b)
    {
        var pa = Mod((a.Y - a.X) * (b.Y - b.X));
        var pb = Mod((a.Y + a.X) * (b.Y + b.X));
        var pc = Mod(a.T * 2 * D * b.T);
        var pd = Mod(a.Z * 2 * b.Z);
        BigInteger e = pb - pa, f = pd - pc, g = pd + pc, h = pb + pa;
        return (Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
    }

    private static (BigInteger, BigInteger, BigInteger, BigInteger) Mul(BigInteger s, (BigInteger, BigInteger, BigInteger, BigInteger) point)
    {
        (BigInteger, BigInteger, BigInteger, BigInteger) result = (0, 1, 1, 0);
        while (s.Sign > 0)
        {
            if (!s.IsEven) result = Add(result, point);
            point = Add(point, point);
            s >>= 1;
        }
        return result;
    }

    private static (BigInteger, BigInteger, BigInteger, BigInteger)? Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length != 32) return null;
        var y = Le(data);
        var sign = (int)(y >> 255);
        y &= (BigInteger.One << 255) - 1;
        return RecoverX(y, sign) is { } x ? (x, y, 1, Mod(x * y)) : null;
    }

    internal static bool Verify(byte[] publicKey, byte[] message, byte[] signature)
    {
        if (publicKey.Length != 32 || signature.Length != 64) return false;
        var a = Decode(publicKey);
        var r = Decode(signature.AsSpan(0, 32));
        var s = Le(signature.AsSpan(32));
        if (a is null || r is null || s >= L) return false;
        var k = Le(SHA512.HashData([.. signature.AsSpan(0, 32), .. publicKey, .. message])) % L;
        var left = Mul(s, G);
        var right = Add(r.Value, Mul(k, a.Value));
        return Mod(left.Item1 * right.Item3 - right.Item1 * left.Item3).IsZero && Mod(left.Item2 * right.Item3 - right.Item2 * left.Item3).IsZero;
    }

    /// <summary>The 32-byte key of a PEM "PUBLIC KEY" (SubjectPublicKeyInfo, Ed25519).</summary>
    internal static byte[] PublicKeyFromPem(string pem)
    {
        var body = string.Concat(pem.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("-----", StringComparison.Ordinal)));
        var der = Convert.FromBase64String(body);
        if (der.Length != 44 || !der.AsSpan(0, 12).SequenceEqual(SpkiPrefix))
            throw new InvalidDataException("not an Ed25519 SubjectPublicKeyInfo");
        return der[12..];
    }
}
