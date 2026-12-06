using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>
/// Pure rules of the native binding table that do not need Altium (compiled into the test tool too): which build
/// entry applies, the precedence of the sources, and the signed binding update (<c>etch-native-bindings.json</c>,
/// schema <c>org.etch.altium-native-bindings.update</c> v1, Ed25519 with the update key, like the known-good list).
/// <para>Precedence on the running Altium: the embedded entry of exactly this version; otherwise every S1-S3
/// operation resolves automatically by name and signature, and an S4 operation takes the self-discovered entry
/// that passed its live validation, else the entry of the newest verified signed update, else it stays off.</para>
/// </summary>
internal static class NativeBindingsCore
{
    internal const string UpdateSchema = "org.etch.altium-native-bindings.update";
    internal const string UpdateAsset = "etch-native-bindings.json";
    internal const int MaxUpdateBytes = 2 * 1024 * 1024;

    /// <summary>Where an operation's entry came from (reported per operation by the status route and the doctor).</summary>
    internal static class Sources
    {
        internal const string Embedded = "embedded";
        internal const string Automatic = "automatic";
        internal const string Discovered = "self-discovered";
        internal const string Update = "signed-update";
        internal const string Off = "off";
    }

    /// <summary>The embedded declaration an update or a discovery may supply data for (the operation's identity).</summary>
    internal sealed record Known(string Operation, string StabilityClass, string Classification, string Module, string[] ResolutionKeys, string[] LayoutKeys, string? Verifier);

    internal static Known Describe(string operation, JsonElement binding)
    {
        var resolution = binding.GetProperty("resolution");
        return new(operation, binding.GetProperty("class").GetString() ?? "", binding.GetProperty("classification").GetString() ?? "",
            binding.GetProperty("module").GetString() ?? "", Keys(resolution),
            resolution.TryGetProperty("layout", out var layout) && layout.ValueKind == JsonValueKind.Object ? Keys(layout) : [],
            resolution.TryGetProperty("manual_verifier", out var verifier) ? verifier.GetString() : null);
    }

    private static string[] Keys(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object ? value.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray() : [];

    /// <summary>The newest embedded build (by Altium version): the template whose operations exist on an unknown build.</summary>
    internal static JsonProperty? NewestBuild(JsonElement table) =>
        table.GetProperty("builds").EnumerateObject()
            .OrderByDescending(build => System.Version.TryParse(build.Value.GetProperty("altium_version").GetString(), out var version) ? version : new System.Version(0, 0))
            .Cast<JsonProperty?>().FirstOrDefault();

    internal sealed record UpdateEntry(string Operation, string Module, string ModuleSha256, JsonElement Binding);

    internal sealed record UpdateVerdict(long Serial, string Sha256, IReadOnlyList<UpdateEntry> Entries, IReadOnlyList<string> Rejected, string? BuildKey);

    /// <summary>Verify and filter a signed binding update for the running build. Throws <see cref="InvalidDataException"/>
    /// (code first) when the signature or the document is invalid; per-operation violations reject only that
    /// operation. An update supplies resolution data for operations the plugin already knows, of class S4 only, with
    /// the same module, classification, verifier and field names; it applies only to the build whose every listed
    /// module hash equals the running Altium's (<paramref name="runningModules"/>, lower-case hex by file name).</summary>
    internal static UpdateVerdict ParseUpdate(byte[] data, byte[] signature, byte[] key, IReadOnlyDictionary<string, Known> known,
        string altiumVersion, Func<string, string?> runningModules)
    {
        if (data.Length > MaxUpdateBytes) throw new InvalidDataException("NATIVE_BINDING_UPDATE_TOO_LARGE");
        if (!Ed25519Verify.Verify(key, data, signature)) throw new InvalidDataException("NATIVE_BINDING_UPDATE_SIGNATURE_INVALID");
        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.GetProperty("schema").GetString() != UpdateSchema || root.GetProperty("version").GetInt32() != 1
            || root.GetProperty("serial").ValueKind != JsonValueKind.Number || root.GetProperty("serial").GetInt64() < 1)
            throw new InvalidDataException("NATIVE_BINDING_UPDATE_INVALID");
        var serial = root.GetProperty("serial").GetInt64();
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();
        var entries = new List<UpdateEntry>();
        var rejected = new List<string>();
        string? buildKey = null;
        foreach (var build in root.GetProperty("builds").EnumerateObject())
        {
            if (build.Value.GetProperty("altium_version").GetString() != altiumVersion) continue;
            var modules = build.Value.GetProperty("modules").EnumerateObject()
                .ToDictionary(module => module.Name, module => (module.Value.GetString() ?? "").ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);
            if (modules.Count == 0 || modules.Any(module => runningModules(module.Key) != module.Value)) continue;
            if (buildKey is not null) throw new InvalidDataException("NATIVE_BINDING_UPDATE_BUILD_AMBIGUOUS");
            buildKey = build.Name;
            foreach (var operation in build.Value.GetProperty("operations").EnumerateObject())
            {
                var why = Violation(operation.Name, operation.Value, known, modules);
                if (why is not null) { rejected.Add($"{operation.Name}: {why}"); continue; }
                var module = operation.Value.GetProperty("module").GetString()!;
                entries.Add(new(operation.Name, module, modules[module], operation.Value.Clone()));
            }
        }
        return new(serial, sha, entries, rejected, buildKey);
    }

    /// <summary>Why an update (or a discovered) entry may not stand in for the embedded declaration; null when it may.</summary>
    internal static string? Violation(string operation, JsonElement binding, IReadOnlyDictionary<string, Known> known, IReadOnlyDictionary<string, string>? modules)
    {
        if (!known.TryGetValue(operation, out var declared)) return "unknown operation (an update never adds operations)";
        Known offered;
        try { offered = Describe(operation, binding); }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException) { return "malformed entry"; }
        if (declared.StabilityClass != "S4" || offered.StabilityClass != "S4") return "only S4 entries ship as data; S1-S3 resolve by name";
        if (offered.Classification != declared.Classification) return "classification differs";
        if (!string.Equals(offered.Module, declared.Module, StringComparison.OrdinalIgnoreCase)) return "module differs";
        if (offered.Verifier != declared.Verifier) return "verifier differs";
        if (!offered.ResolutionKeys.SequenceEqual(declared.ResolutionKeys) || !offered.LayoutKeys.SequenceEqual(declared.LayoutKeys)) return "fields differ";
        if (modules is not null && !modules.ContainsKey(offered.Module)) return "module hash not listed";
        foreach (var field in binding.EnumerateObject().Select(property => property.Name))
            if (field is "module_locator" or "required_modules") return "locators and dependencies come from the embedded declaration only";
        return null;
    }

    /// <summary>The validation states of a self-discovered entry (cached per build). Only <c>validated</c> enables it.</summary>
    internal static class Validation
    {
        internal const string Pending = "pending";
        internal const string Attempting = "attempting";
        internal const string Validated = "validated";
        internal const string Failed = "failed";

        /// <summary>A state read back from disk: an attempt outside the still-open run of this process (crash, kill) is a failure.</summary>
        internal static string Recovered(string? state, bool inOpenRun = false) => state switch
        {
            Validated => Validated,
            Pending => Pending,
            Attempting when inOpenRun => Attempting,
            _ => Failed
        };
    }

    /// <summary>A discovery cache document is used only for exactly the build it was made on.</summary>
    internal static bool CacheApplies(JsonNode? cache, string altiumVersion, Func<string, string?> runningModules, string rulesSha256)
    {
        if (cache?["altium_version"]?.GetValue<string>() != altiumVersion || cache["rules_sha256"]?.GetValue<string>() != rulesSha256
            || cache["modules"] is not JsonObject modules || modules.Count == 0)
            return false;
        return modules.All(module => runningModules(module.Key) == module.Value?.GetValue<string>()?.ToLowerInvariant());
    }
}
