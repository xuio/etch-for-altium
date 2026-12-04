using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using System.IO;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static class WorkspaceMirrorActions
{
    internal static object Pull(JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.workspace.pull params", "path", "output_directory", "snapshot_path", "policy_hash", "force_refresh");
        JsonFields.Require(parameters, "path", "output_directory");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".DsnWrk", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "WORKSPACE_NOT_FOUND", path);
        var output = config.RequireAllowedPath(Required(parameters, "output_directory"));
        var policy = JsonFields.String(parameters, "policy_hash") ?? WorkspaceMirrorCodec.DefaultPolicyHash;
        var nativeHash = Hash(path);
        var manifestPath = Path.Combine(output, "manifest.json");
        JsonObject? prior = null;
        if (File.Exists(manifestPath))
        {
            var manifest = ProviderDocuments.Read(manifestPath);
            if (!JsonFields.Bool(parameters, "force_refresh", false) && manifest["native"]?["sha256"]?.GetValue<string>() == nativeHash && manifest["native"]?["provider_fingerprint"]?.GetValue<string>() == WorkspaceMirrorCodec.ProviderFingerprint && manifest["policy_hash"]?.GetValue<string>() == policy)
                return new
                {
                    status = "cache-hit",
                    path,
                    output_directory = output,
                    native_sha256 = nativeHash,
                    manifest_hash = manifest["content_hash"]?.GetValue<string>(),
                    verified = DesignMerkle.VerifyBundle(manifestPath, output),
                    altium_object_model_touched = false,
                    dirty_resource_count = 0,
                    authority = "DsnWrk native hash/provider/policy cache over recursively verified bundle"
                };
            prior = DesignMerkle.ReadCollections(manifestPath, output);
        }
        var snapshot = Parse(path, nativeHash);
        if (JsonFields.String(parameters, "snapshot_path") is string snapshotPath)
            DesignMerkle.WriteBomFree(config.RequireAllowedPath(snapshotPath), snapshot, true);
        var projection = WorkspaceMirrorCodec.Project(snapshot, prior, policy);
        var stage = output + ".stage-" + Guid.NewGuid().ToString("N");
        var backup = output + ".previous-" + Guid.NewGuid().ToString("N");
        try
        {
            var built = DesignMerkle.BuildBundle(projection.BundleInput, stage);
            var verified = DesignMerkle.VerifyBundle(Path.Combine(stage, "manifest.json"), stage);
            if (Directory.Exists(output))
                Directory.Move(output, backup);
            Directory.Move(stage, output);
            if (Directory.Exists(backup))
                Directory.Delete(backup, true);
            var manifest = ProviderDocuments.Read(Path.Combine(output, "manifest.json"));
            return new
            {
                status = "pulled",
                path,
                output_directory = output,
                native_sha256 = nativeHash,
                manifest_hash = manifest["content_hash"]?.GetValue<string>(),
                provider_fingerprint = WorkspaceMirrorCodec.ProviderFingerprint,
                dirty_resource_count = projection.DirtyAddresses.Length,
                dirty_addresses = projection.DirtyAddresses,
                reused_resource_count = projection.ReusedAddresses.Length,
                reused_addresses = projection.ReusedAddresses,
                removed_resource_count = projection.RemovedAddresses.Length,
                removed_addresses = projection.RemovedAddresses,
                loss_complete = projection.BundleInput["loss_report"]?["complete"]?.GetValue<bool>(),
                loss_blocker_count = projection.BundleInput["loss_report"]?["blockers"]?.AsArray().Count,
                object_count = built["object_count"]?.GetValue<int>(),
                verified,
                altium_object_model_touched = false,
                read_only_unchanged = Hash(path) == nativeHash,
                authority = "strict file-backed AD26 DsnWrk parser and shared .NET IR-v2 projection; open-window state excluded"
            };
        }
        catch { if (Directory.Exists(stage)) Directory.Delete(stage, true); if (!Directory.Exists(output) && Directory.Exists(backup)) Directory.Move(backup, output); throw; }
    }

    internal static object Query(JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.workspace.query params", "manifest_path", "objects_path", "artifact_path");
        JsonFields.Require(parameters, "manifest_path", "objects_path");
        var config = ServerConfig.Load();
        var result = WorkspaceMirrorCodec.Query(config.RequireAllowedPath(Required(parameters, "manifest_path")), config.RequireAllowedPath(Required(parameters, "objects_path")));
        return InspectionArtifacts.Complete(parameters, result);
    }

    private static JsonObject Parse(string path, string nativeHash)
    {
        var settings = new JsonObject();
        var members = new List<JsonObject>();
        var blockers = new JsonArray();
        string? section = null;
        var sectionValues = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        var sectionOrder = new List<string>();
        var lineNumber = 0;
        foreach (var raw in File.ReadLines(path, Encoding.UTF8))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';'))
                continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1];
                if (!sectionValues.TryAdd(section, new JsonObject()))
                    blockers.Add(new JsonObject { { "code", "WORKSPACE_DUPLICATE_SECTION" }, { "detail", section } });
                else
                    sectionOrder.Add(section);
                continue;
            }
            var split = line.IndexOf('=');
            if (section is null || split <= 0)
            {
                blockers.Add(new JsonObject { { "code", "WORKSPACE_LINE_UNPARSEABLE" }, { "detail", lineNumber } });
                continue;
            }
            var key = line[..split].Trim();
            var value = line[(split + 1)..];
            var values = sectionValues[section];
            if (values.ContainsKey(key))
                blockers.Add(new JsonObject { { "code", "WORKSPACE_DUPLICATE_KEY" }, { "detail", section + "." + key } });
            else
                values[key] = value;
        }
        string? version = null;
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenOrders = new HashSet<int>();
        foreach (var name in sectionOrder)
        {
            var values = sectionValues[name];
            if (name.Equals("ProjectGroup", StringComparison.OrdinalIgnoreCase))
            {
                version = values["Version"]?.GetValue<string>();
                foreach (var pair in values)
                    settings[name + "." + pair.Key] = pair.Value?.DeepClone();
                continue;
            }
            if (name.StartsWith("Project", StringComparison.OrdinalIgnoreCase) && int.TryParse(name[7..], out var index))
            {
                var rawPath = values["ProjectPath"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    blockers.Add(new JsonObject { { "code", "WORKSPACE_MEMBER_PATH_MISSING" }, { "detail", name } });
                    continue;
                }
                var resolved = Path.IsPathRooted(rawPath) ? Path.GetFullPath(rawPath) : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, rawPath));
                if (!seenPaths.Add(resolved))
                    blockers.Add(new JsonObject { { "code", "WORKSPACE_DUPLICATE_MEMBER" }, { "detail", resolved } });
                if (!seenOrders.Add(index - 1))
                    blockers.Add(new JsonObject { { "code", "WORKSPACE_DUPLICATE_ORDER" }, { "detail", index - 1 } });
                if (!File.Exists(resolved))
                    blockers.Add(new JsonObject { { "code", "WORKSPACE_MEMBER_MISSING" }, { "detail", resolved } });
                var canonicalProperties = values.DeepClone().AsObject();
                canonicalProperties["ProjectPath"] = resolved;
                members.Add(new JsonObject { { "section", name }, { "project_path", resolved }, { "order", index - 1 }, { "enabled", true }, { "properties", canonicalProperties } });
                continue;
            }
            foreach (var pair in values)
            {
                settings[name + "." + pair.Key] = pair.Value?.DeepClone();
                if (IsMachineLocal(name, pair.Key, pair.Value?.GetValue<string>() ?? ""))
                    blockers.Add(new JsonObject { { "code", "WORKSPACE_MACHINE_LOCAL_PREFERENCE" }, { "detail", name + "." + pair.Key } });
            }
        }
        if (sectionOrder.Count == 0 || !sectionValues.ContainsKey("ProjectGroup"))
            blockers.Add(new JsonObject { { "code", "WORKSPACE_PROJECT_GROUP_MISSING" } });
        if (version != "1.0")
            blockers.Add(new JsonObject { { "code", "WORKSPACE_VERSION_UNSUPPORTED" }, { "detail", version } });
        members.Sort((left, right) => left["order"]!.GetValue<int>().CompareTo(right["order"]!.GetValue<int>()));
        return new JsonObject { { "schema", WorkspaceMirrorCodec.SnapshotSchema }, { "version", DesignMerkle.Version }, { "document_id", "workspace:" + Path.GetFileName(path) }, { "path", path }, { "native_sha256", nativeHash }, { "workspace_version", version }, { "settings", settings }, { "members", new JsonArray(members.Select(value => (JsonNode?)value).ToArray()) }, { "blockers", blockers } };
    }
    private static bool IsMachineLocal(string section, string key, string value)
    {
        var name = (section + "." + key).ToLowerInvariant();
        var text = value.ToLowerInvariant();
        return name.Contains("recent") || name.Contains("lastfolder") || name.Contains("preference") || text.Contains("\\appdata\\") || text.Contains("%userprofile%");
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Hash(string path) => "sha256:" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
}
