using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Disposable exact-input cache for native SCH↔PCB comparison results.  The
/// cache is deliberately file-only: a hit is verified and replayed without an
/// Altium process or object-model access.  Paths are locator metadata and are
/// never part of the portable result identity.
/// </summary>
public static class SyncResultCache
{
    public const string LocatorSchema = "org.etch.design-sync-cache-locator";
    public const string Version = "1.0.0";
    public const int ColdCompareInterval = 32;

    public static bool ColdCompareDue(string cacheDirectory, string inputKey)
    {
        var directory = Path.Combine(cacheDirectory, "cold-counters");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Bare(inputKey) + ".json");
        var count = 0;
        if (File.Exists(path))
        {
            var value = ProviderDocuments.Read(path);
            count = value["cache_hit_count"]?.GetValue<int>() ?? 0;
        }
        count++;
        var due = count >= ColdCompareInterval;
        ProviderDocuments.Write(path, new JsonObject { { "schema", "org.etch.sync-cache-cold-counter" }, { "version", "1.0.0" }, { "input_key", inputKey }, { "cache_hit_count", due ? 0 : count }, { "cold_compare_interval", ColdCompareInterval } });
        return due;
    }

    public static string InputKey(JsonObject artifact)
    {
        var verified = SyncResultCore.Verify(artifact);
        var canonical = verified["canonical"]!.AsObject();
        var sources = canonical["source_hashes"]!.AsObject();
        var projectState = new JsonObject
        {
            ["project_sha256"] = sources["project_sha256"]!.DeepClone(),
            ["schematic_documents_sha256"] = sources["schematic_documents_sha256"]!.DeepClone()
        };
        return DesignMerkle.QualifiedHash(new JsonObject
        {
            // "project hash" is the complete project source state, not merely
            // the .PrjPcb container bytes.
            ["project_hash"] = DesignMerkle.QualifiedHash(projectState),
            ["pcb_hash"] = sources["pcb_sha256"]!.DeepClone(),
            ["project_options_hash"] = sources["project_options_hash"]!.DeepClone(),
            ["comparison_policy"] = canonical["comparison_policy"]!.DeepClone(),
            ["provider_fingerprint"] = canonical["provider_fingerprint"]!.DeepClone()
        });
    }

    public static JsonObject Store(string cacheDirectory, string projectPath, string pcbPath,
        string reportPath, JsonObject artifact)
    {
        var verified = SyncResultCore.Verify(artifact);
        var sourceRows = SourceRows(verified);
        var inputKey = InputKey(verified);
        var entryDirectory = Path.Combine(cacheDirectory, "entries", Bare(inputKey));
        Directory.CreateDirectory(entryDirectory);
        ProviderDocuments.Write(Path.Combine(entryDirectory, "artifact.json"), verified);
        string? reportHash = null;
        if (File.Exists(reportPath))
        {
            reportHash = QualifiedHashFile(reportPath);
            File.Copy(reportPath, Path.Combine(entryDirectory, "native-report.txt"), true);
        }
        var locator = new JsonObject
        {
            ["schema"] = LocatorSchema,
            ["version"] = Version,
            ["entry_key"] = inputKey,
            ["project_path"] = Path.GetFullPath(projectPath),
            ["pcb_path"] = Path.GetFullPath(pcbPath),
            ["project_sha256"] = QualifiedHashFile(projectPath),
            ["pcb_sha256"] = QualifiedHashFile(pcbPath),
            ["schematic_documents"] = sourceRows,
            ["native_report_sha256"] = reportHash
        };
        var locatorDirectory = Path.Combine(cacheDirectory, "locators");
        Directory.CreateDirectory(locatorDirectory);
        ProviderDocuments.Write(Path.Combine(locatorDirectory, LocatorName(projectPath, pcbPath) + ".json"), locator);
        return new JsonObject { ["status"] = "stored", ["input_key"] = inputKey, ["locator"] = locator.DeepClone() };
    }

    public static JsonObject? TryReplay(string cacheDirectory, string projectPath, string pcbPath,
        string expectedProjectSha256, string expectedPcbSha256, string reportPath)
    {
        var locatorPath = Path.Combine(cacheDirectory, "locators", LocatorName(projectPath, pcbPath) + ".json");
        if (!File.Exists(locatorPath))
            return null;
        var locator = ProviderDocuments.Read(locatorPath);
        RequireOnly(locator, "cache locator", "schema", "version", "entry_key", "project_path", "pcb_path",
            "project_sha256", "pcb_sha256", "schematic_documents", "native_report_sha256");
        if (Text(locator, "schema") != LocatorSchema || Text(locator, "version") != Version)
            throw new InvalidDataException("Unsupported sync-cache locator schema/version.");
        if (!SamePath(Text(locator, "project_path"), projectPath) || !SamePath(Text(locator, "pcb_path"), pcbPath))
            return null;
        var currentProject = QualifiedHashFile(projectPath);
        var currentPcb = QualifiedHashFile(pcbPath);
        if (!FileSha256.Matches(Qualified(expectedProjectSha256), currentProject) || !FileSha256.Matches(Qualified(expectedPcbSha256), currentPcb))
            return null;
        if (currentProject != Text(locator, "project_sha256") || currentPcb != Text(locator, "pcb_sha256"))
            return null;
        var rows = locator["schematic_documents"] as JsonArray ?? throw new InvalidDataException("Sync-cache locator has no schematic_documents array.");
        var currentSchematicHashes = new List<string>();
        foreach (var node in rows)
        {
            var row = node as JsonObject ?? throw new InvalidDataException("Sync-cache schematic locator must be an object.");
            RequireOnly(row, "schematic locator", "path", "sha256");
            var path = Text(row, "path");
            if (!File.Exists(path))
                return null;
            var hash = QualifiedHashFile(path);
            if (hash != Text(row, "sha256"))
                return null;
            currentSchematicHashes.Add(hash);
        }
        currentSchematicHashes.Sort(StringComparer.Ordinal);
        var entryKey = Text(locator, "entry_key");
        var entryDirectory = Path.Combine(cacheDirectory, "entries", Bare(entryKey));
        var artifactPath = Path.Combine(entryDirectory, "artifact.json");
        if (!File.Exists(artifactPath))
            return null;
        var artifact = SyncResultCore.Verify(ProviderDocuments.Read(artifactPath));
        var sources = artifact["canonical"]!["source_hashes"]!.AsObject();
        var expectedSchematic = sources["schematic_documents_sha256"]!.AsArray().Select(value => value!.GetValue<string>()).ToArray();
        if (!currentSchematicHashes.SequenceEqual(expectedSchematic, StringComparer.Ordinal) || InputKey(artifact) != entryKey)
            return null;
        var cachedReport = Path.Combine(entryDirectory, "native-report.txt");
        var declaredReportHash = locator["native_report_sha256"]?.GetValue<string>();
        if (declaredReportHash is not null)
        {
            if (!File.Exists(cachedReport) || QualifiedHashFile(cachedReport) != declaredReportHash)
                throw new InvalidDataException("Cached native sync report failed its content-address check.");
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            File.Copy(cachedReport, reportPath, true);
        }
        else if (artifact["difference_count"]!.GetValue<int>() > 0)
            throw new InvalidDataException("A cached nonempty sync result has no native report.");
        var replay = artifact.DeepClone().AsObject();
        var advisory = replay["advisory"]!.AsObject();
        advisory["project_path"] = Path.GetFullPath(projectPath);
        advisory["pcb_path"] = Path.GetFullPath(pcbPath);
        advisory["native_report"] = new JsonObject
        {
            ["path"] = Path.GetFullPath(reportPath),
            ["exists"] = declaredReportHash is not null,
            ["bytes"] = declaredReportHash is null ? 0 : new FileInfo(reportPath).Length,
            ["sha256"] = declaredReportHash,
            ["zero_difference_absence_allowed"] = artifact["difference_count"]!.GetValue<int>() == 0
        };
        advisory["cache"] = new JsonObject
        {
            ["hit"] = true,
            ["input_key"] = entryKey,
            ["altium_process_required"] = false,
            ["altium_object_model_access"] = false,
            ["invalidation"] = "input-hash-only"
        };
        return SyncResultCore.Verify(replay);
    }

    private static JsonArray SourceRows(JsonObject artifact)
    {
        var advisory = artifact["advisory"]!.AsObject();
        var rows = advisory["schematic_documents"] as JsonArray ?? throw new InvalidDataException("Sync artifact advisory lacks schematic document locators required for caching.");
        var result = new JsonArray();
        foreach (var node in rows)
        {
            var row = node as JsonObject ?? throw new InvalidDataException("Schematic document locator must be an object.");
            RequireOnly(row, "schematic document locator", "path", "sha256");
            result.Add(row.DeepClone());
        }
        return result;
    }

    private static string LocatorName(string projectPath, string pcbPath) => Bare(DesignMerkle.QualifiedHash(new JsonObject
    {
        ["project_path"] = Path.GetFullPath(projectPath).ToUpperInvariant(),
        ["pcb_path"] = Path.GetFullPath(pcbPath).ToUpperInvariant()
    }));
    private static bool SamePath(string left, string right) => Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
    private static string QualifiedHashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Qualified(string value)
    {
        var result = value.StartsWith("sha256:", StringComparison.Ordinal) ? value : "sha256:" + value.ToLowerInvariant();
        if (result.Length != 71)
            throw new InvalidDataException("Invalid SHA-256 value.");
        return result;
    }
    private static string Bare(string value) => value.StartsWith("sha256:", StringComparison.Ordinal) ? value[7..] : value;
    private static string Text(JsonObject value, string key) => value[key]?.GetValue<string>() is { Length: > 0 } text ? text : throw new InvalidDataException("Required cache field missing: " + key);
    private static void RequireOnly(JsonObject value, string context, params string[] names)
    {
        var allowed = names.ToHashSet(StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new InvalidDataException($"Unknown {context} fields: {string.Join(", ", unknown)}");
    }
}
