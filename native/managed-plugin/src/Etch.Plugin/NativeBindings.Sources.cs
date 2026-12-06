using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>
/// The binding sources for an Altium build the embedded table does not know (precedence in <see cref="NativeBindingsCore"/>):
/// automatic S1-S3 resolution, self-discovered S4 entries (private overlay; enabled only after a live validation, cached
/// per build in <c>native-bindings/discovery-&lt;version&gt;.json</c>), and the signed binding update
/// (<c>native-bindings/etch-native-bindings.json</c> + <c>.sig</c>, verified here with the update key this etch ships).
/// Every failure leaves the affected operations off with the existing declaration error; everything else keeps working.
/// </summary>
internal static partial class NativeBindings
{
    private static string Folder => Path.Combine(ServerConfig.Root, "native-bindings");
    private static string UpdatePath => Path.Combine(Folder, NativeBindingsCore.UpdateAsset);
    private static string UpdateSerialPath => Path.Combine(Folder, "serial.json");
    private static string DiscoveryPath(string version) => Path.Combine(Folder, $"discovery-{version}.json");
    private static readonly object DiscoveryGate = new();

    /// <summary>The update key this etch ships (the same key as the known-good Altium list and the installer).</summary>
    private static readonly Lazy<byte[]> SigningKey = new(() =>
    {
        using var stream = typeof(NativeBindings).Assembly.GetManifestResourceStream("Etch.UpdateSigningKey.pub")
            ?? throw new InvalidDataException("NATIVE_BINDING_UPDATE_KEY_MISSING");
        using var reader = new StreamReader(stream);
        return Ed25519Verify.PublicKeyFromPem(reader.ReadToEnd());
    });

    private static void WriteAtomic(string path, string text)
    {
        File.WriteAllText(path + ".tmp", text);
        File.Move(path + ".tmp", path, true);
    }

    /// <summary>Local data written by another process (host or worker) since the table was read.</summary>
    private static (DateTime, DateTime, DateTime) Generation()
    {
        try
        {
            var table = loaded.IsValueCreated ? loaded.Value.AltiumVersion : null;
            return (File.GetLastWriteTimeUtc(UpdatePath), File.GetLastWriteTimeUtc(UpdateSerialPath),
                table is null ? default : File.GetLastWriteTimeUtc(DiscoveryPath(table)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { return default; }
    }

    private static (DateTime, DateTime, DateTime) loadedGeneration;

    /// <summary>The table, re-read when the update or discovery files changed (another process installed or validated).</summary>
    private static Table Current
    {
        get
        {
            var generation = Generation();
            if (loaded.IsValueCreated && generation != loadedGeneration) Reload();
            var table = loaded.Value;
            loadedGeneration = Generation();
            return table;
        }
    }

    /// <summary>SHA-256 of a module in the running Altium's System folder, or null when absent.</summary>
    private static string? RunningModule(string name)
    {
        var path = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "System", name);
        return File.Exists(path) ? ModuleHash(path) : null;
    }

    private static string? RunningModulePath(string name)
    {
        var path = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "System", name);
        return File.Exists(path) ? path : null;
    }

    private static Table LoadUnknown(string version, JsonElement root)
    {
        var empty = new Dictionary<string, string>();
        if (NativeBindingsCore.NewestBuild(root) is not { } template)
            return new(version, null, false, empty, new Dictionary<string, Entry>(), NativeBindingsCore.Sources.Off, empty, new Dictionary<string, Entry>(), null, null);
        var build = template.Value;
        var modules = build.GetProperty("modules").EnumerateObject()
            .ToDictionary(value => value.Name, value => value.Value.GetString() ?? "", StringComparer.OrdinalIgnoreCase);
        var declared = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var operation in build.GetProperty("operations").EnumerateObject())
        {
            var value = operation.Value;
            var module = value.GetProperty("module").GetString() ?? "";
            declared[operation.Name] = new(operation.Name, value.GetProperty("class").GetString() ?? "", value.GetProperty("classification").GetString() ?? "",
                module, modules.GetValueOrDefault(module, ""), value.Clone());
        }
        MergeOverlayOperations(template.Name, modules, declared);
        var known = declared.ToDictionary(pair => pair.Key, pair => NativeBindingsCore.Describe(pair.Key, pair.Value.Binding), StringComparer.Ordinal);
        var operations = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var off = new Dictionary<string, string>(StringComparer.Ordinal);
        var pending = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var (discovered, discovery) = ReadDiscovery(version, known);
        var (updated, update) = ReadUpdate(version, known);
        foreach (var (name, entry) in declared)
        {
            if (entry.StabilityClass is "S1" or "S2" or "S3")
                operations[name] = entry with { ModuleSha256 = "", Source = NativeBindingsCore.Sources.Automatic };
            else if (discovered.TryGetValue(name, out var found) && found.State == NativeBindingsCore.Validation.Validated)
                operations[name] = found.Entry;
            else if (updated.TryGetValue(name, out var signed))
                operations[name] = signed;
            else
            {
                off[name] = discovered.TryGetValue(name, out var waiting)
                    ? $"Self-discovered for this build; live validation {waiting.State}."
                    : $"Build-specific ({entry.StabilityClass}) data for Altium {version} is neither self-discovered nor in a verified signed update.";
                if (waiting is not null && (waiting.State == NativeBindingsCore.Validation.Pending || waiting.State == NativeBindingsCore.Validation.Attempting))
                    pending[name] = waiting.Entry;
            }
        }
        return new(version, template.Name, false, modules, operations, NativeBindingsCore.Sources.Automatic, off, pending, update, discovery);
    }

    // ---------------------------------------------------------------- signed binding update

    private static (Dictionary<string, Entry> Entries, object? Report) ReadUpdate(string version, IReadOnlyDictionary<string, NativeBindingsCore.Known> known)
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        if (!File.Exists(UpdatePath)) return (entries, null);
        try
        {
            var verdict = NativeBindingsCore.ParseUpdate(File.ReadAllBytes(UpdatePath), SignatureBytes(File.ReadAllBytes(UpdatePath + ".sig")),
                SigningKey.Value, known, version, RunningModule);
            foreach (var item in verdict.Entries)
                entries[item.Operation] = new(item.Operation, "S4", known[item.Operation].Classification, item.Module, item.ModuleSha256, item.Binding,
                    NativeBindingsCore.Sources.Update);
            return (entries, new { status = verdict.BuildKey is null ? "no-entry-for-this-build" : "applied", serial = verdict.Serial, sha256 = verdict.Sha256,
                build = verdict.BuildKey, operations = entries.Keys.Order(StringComparer.Ordinal).ToArray(), rejected = verdict.Rejected });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
                                      or KeyNotFoundException or InvalidOperationException or FormatException or ApiException)
        {
            return (new Dictionary<string, Entry>(StringComparer.Ordinal), new { status = "rejected", reason = error.Message });
        }
    }

    private static byte[] SignatureBytes(byte[] raw)
    {
        if (raw.Length == 64) return raw;
        try { return Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(raw).Trim()); }
        catch (FormatException) { return raw; }
    }

    /// <summary>Accept a signed binding update handed over by the client (<c>etch update check</c> or the offline install).
    /// The plugin verifies the signature itself; a serial not higher than the stored one is ignored; nothing else changes.</summary>
    internal static object InstallUpdate(byte[] data, byte[] signature)
    {
        var table = loaded.Value;
        NativeBindingsCore.UpdateVerdict verdict;
        try
        {
            using var document = JsonDocument.Parse(ReadResource(typeof(NativeBindings).Assembly, BindingsResource));
            var known = DeclaredForUpdate(document.RootElement);
            verdict = NativeBindingsCore.ParseUpdate(data, signature, SigningKey.Value, known, table.AltiumVersion, RunningModule);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ApiException(409, "NATIVE_BINDING_UPDATE_REJECTED", "The signed binding update was rejected; nothing changed: " + error.Message);
        }
        lock (DiscoveryGate)
        {
            var stored = StoredUpdateSerial();
            if (verdict.Serial <= stored)
                return new { status = "ignored", serial = verdict.Serial, stored_serial = stored, reason = "A binding update with this or a higher serial is already installed." };
            Directory.CreateDirectory(Folder);
            WriteAtomic(UpdatePath + ".sig", Convert.ToBase64String(signature) + "\n");
            File.WriteAllBytes(UpdatePath + ".tmp", data);
            File.Move(UpdatePath + ".tmp", UpdatePath, true);
            WriteAtomic(UpdateSerialPath, new JsonObject { ["serial"] = verdict.Serial, ["sha256"] = verdict.Sha256 }.ToJsonString() + "\n");
        }
        Reload();
        return new { status = "installed", serial = verdict.Serial, sha256 = verdict.Sha256, build = verdict.BuildKey,
            operations = verdict.Entries.Select(entry => entry.Operation).Order(StringComparer.Ordinal).ToArray(), rejected = verdict.Rejected };
    }

    private static long StoredUpdateSerial()
    {
        try { return File.Exists(UpdateSerialPath) ? JsonNode.Parse(File.ReadAllText(UpdateSerialPath))?["serial"]?.GetValue<long>() ?? 0 : 0; }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or FormatException) { return long.MaxValue; }
    }

    /// <summary>The operation identities an update may target: the newest embedded build plus the overlay's operations.</summary>
    private static Dictionary<string, NativeBindingsCore.Known> DeclaredForUpdate(JsonElement root)
    {
        var known = new Dictionary<string, NativeBindingsCore.Known>(StringComparer.Ordinal);
        if (NativeBindingsCore.NewestBuild(root) is not { } template) return known;
        var declared = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var modules = template.Value.GetProperty("modules").EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetString() ?? "", StringComparer.OrdinalIgnoreCase);
        foreach (var operation in template.Value.GetProperty("operations").EnumerateObject())
            declared[operation.Name] = new(operation.Name, "", "", "", "", operation.Value.Clone());
        MergeOverlayOperations(template.Name, modules, declared);
        foreach (var (name, entry) in declared) known[name] = NativeBindingsCore.Describe(name, entry.Binding);
        return known;
    }

    // ---------------------------------------------------------------- self-discovery (private overlay)

    private sealed record DiscoveredEntry(Entry Entry, string State);

    private static string? openRun;

    private static (Dictionary<string, DiscoveredEntry> Entries, object? Report) ReadDiscovery(string version, IReadOnlyDictionary<string, NativeBindingsCore.Known> known)
    {
        var entries = new Dictionary<string, DiscoveredEntry>(StringComparer.Ordinal);
        openRun = null;
        if (OptionalResolver?.DiscoveryRulesSha256 is not { } rules || !File.Exists(DiscoveryPath(version))) return (entries, null);
        try
        {
            var cache = JsonNode.Parse(File.ReadAllText(DiscoveryPath(version)));
            if (!NativeBindingsCore.CacheApplies(cache, version, RunningModule, rules))
                return (entries, new { status = "stale", reason = "The cached discovery was made on other modules or rules; run it again." });
            openRun = OpenRun(cache);
            var modules = cache!["modules"]!.AsObject().ToDictionary(pair => pair.Key, pair => pair.Value!.GetValue<string>().ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);
            var states = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, node) in cache["operations"]!.AsObject())
            {
                using var document = JsonDocument.Parse(node!.ToJsonString());
                var binding = document.RootElement.Clone();
                if (NativeBindingsCore.Violation(name, binding, known, modules) is not null) continue;
                var module = binding.GetProperty("module").GetString()!;
                var record = cache["validation"]?[name];
                var state = NativeBindingsCore.Validation.Recovered(record?["state"]?.GetValue<string>(),
                    OpenRun(cache) is { } open && record?["run"]?.GetValue<string>() == open);
                states[name] = state;
                entries[name] = new(new(name, "S4", known[name].Classification, module, modules[module], binding, NativeBindingsCore.Sources.Discovered), state);
            }
            return (entries, new { status = "cached", at = cache["at"]?.GetValue<string>(), open_run = OpenRun(cache), states, report = cache["report"] });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or NullReferenceException)
        {
            return (new Dictionary<string, DiscoveredEntry>(StringComparer.Ordinal), new { status = "unreadable", reason = error.Message });
        }
    }

    /// <summary>Run the overlay's self-discovery on the running Altium (time-limited, reads module files only, never a user
    /// document) and cache the candidates for this build. Not for user jobs: the status route runs it on request
    /// (<c>etch upgrade check</c>, <c>etch doctor</c>). Validation states of unchanged candidates are kept.</summary>
    internal static object Discover()
    {
        var table = loaded.Value;
        if (table.BuildFound) return new { status = "not-needed", reason = "The embedded table declares this exact Altium build." };
        if (OptionalResolver is not { DiscoveryRulesSha256: { } rules } resolver)
            return new { status = "unavailable", reason = "This etch build has no self-discovery rules." };
        lock (DiscoveryGate)
        {
            var result = JsonNode.Parse(resolver.Discover(RunningModulePath, TimeSpan.FromSeconds(60)))!.AsObject();
            var path = DiscoveryPath(table.AltiumVersion);
            JsonNode? previous = null;
            try { previous = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null; }
            catch (Exception error) when (error is IOException or JsonException) { }
            var keep = NativeBindingsCore.CacheApplies(previous, table.AltiumVersion, RunningModule, rules);
            var validation = new JsonObject();
            foreach (var (name, entry) in result["operations"]!.AsObject())
            {
                var same = keep && JsonNode.DeepEquals(previous?["operations"]?[name], entry);
                var state = same ? NativeBindingsCore.Validation.Recovered(previous?["validation"]?[name]?["state"]?.GetValue<string>()) : NativeBindingsCore.Validation.Pending;
                var discovered = result["report"]!.AsArray().Any(row => row?["operation"]?.GetValue<string>() == name && row["status"]?.GetValue<string>() == "discovered");
                if (discovered) validation[name] = new JsonObject { ["state"] = state };
            }
            var discoveredOnly = new JsonObject();
            foreach (var name in validation.Select(pair => pair.Key).ToArray())
                discoveredOnly[name] = result["operations"]![name]!.DeepClone();
            var cache = new JsonObject
            {
                ["schema"] = "org.etch.altium-native-discovery.cache", ["version"] = 1, ["altium_version"] = table.AltiumVersion,
                ["rules_sha256"] = rules, ["modules"] = result["modules"]!.DeepClone(), ["build"] = result["build"]!.DeepClone(),
                ["at"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
                ["report"] = result["report"]!.DeepClone(), ["operations"] = discoveredOnly, ["validation"] = validation
            };
            Directory.CreateDirectory(Folder);
            WriteAtomic(path, cache.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            Reload();
            return new { status = "cached", path, seconds = result["seconds"]?.GetValue<double>(), report = cache["report"] };
        }
    }

    /// <summary>Open a live validation run for one self-test job (a job whose targets are inside the self-test root).
    /// The run is recorded in the build's discovery cache together with this process id, so the worker (another load
    /// context in the same process) sees it: inside the run a pending self-discovered entry resolves, and its first use
    /// is written to disk as an attempt BEFORE the call. Jobs on an instance run one at a time. No-op without a cache.</summary>
    internal static void BeginValidation(string run) => SetOpenRun(run);

    private static void SetOpenRun(string? run)
    {
        var table = loaded.Value;
        if (table.BuildFound) return;
        lock (DiscoveryGate)
        {
            var path = DiscoveryPath(table.AltiumVersion);
            if (!File.Exists(path)) return;
            var cache = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            cache["open_run"] = run is null ? null : new JsonObject { ["run"] = run, ["process"] = Environment.ProcessId };
            WriteAtomic(path, cache.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
        Reload();
    }

    /// <summary>The open validation run of this process, read from the cache document.</summary>
    private static string? OpenRun(JsonNode? cache) =>
        cache?["open_run"] is JsonObject open && open["process"]?.GetValue<int>() == Environment.ProcessId ? open["run"]?.GetValue<string>() : null;

    private static Entry BeginAttempt(string run, Entry entry)
    {
        SetValidation(entry.Operation, NativeBindingsCore.Validation.Attempting, run);
        return entry;
    }

    /// <summary>Close a validation run: its attempted entries become validated when the canary passed, otherwise failed
    /// (off for this build until a new discovery). A crash leaves "attempting", which reads back as failed.</summary>
    internal static void EndValidation(string run, bool passed)
    {
        var table = loaded.Value;
        if (table.BuildFound) return;
        lock (DiscoveryGate)
        {
            var path = DiscoveryPath(table.AltiumVersion);
            if (!File.Exists(path)) return;
            var cache = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            cache["open_run"] = null;
            foreach (var (_, node) in cache["validation"]!.AsObject())
                if (node?["state"]?.GetValue<string>() == NativeBindingsCore.Validation.Attempting && node["run"]?.GetValue<string>() == run)
                    node["state"] = passed ? NativeBindingsCore.Validation.Validated : NativeBindingsCore.Validation.Failed;
            WriteAtomic(path, cache.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
        Reload();
    }

    private static void SetValidation(string operation, string state, string run)
    {
        lock (DiscoveryGate)
        {
            var path = DiscoveryPath(loaded.Value.AltiumVersion);
            var cache = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var current = cache["validation"]?[operation]?["state"]?.GetValue<string>();
            if (current == NativeBindingsCore.Validation.Attempting) return;
            if (current != NativeBindingsCore.Validation.Pending)
                throw new ApiException(409, "NATIVE_BINDING_DISCOVERY_NOT_PENDING", operation);
            cache["validation"]![operation] = new JsonObject { ["state"] = state, ["run"] = run,
                ["at"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) };
            WriteAtomic(path, cache.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
    }

    /// <summary>Short summary for GET /v1/altium-compat and etch doctor (no module is loaded).</summary>
    internal static object Summary()
    {
        var table = loaded.Value;
        return new
        {
            altium_version = table.AltiumVersion,
            table_source = table.Source,
            sources = table.Operations.Values.GroupBy(entry => entry.Source).ToDictionary(group => group.Key, group => group.Count()),
            off = table.Off.Count,
            pending_validation = table.Pending.Count,
            signed_update = table.Update,
            self_discovery = table.Discovery is null ? null : new { present = true }
        };
    }
}
