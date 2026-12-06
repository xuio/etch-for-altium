using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>Self-test canary rule: during `etch upgrade check`, the approval-gated routes (ECO, design.pcb.apply)
/// may apply without an approval ONLY on scratch files etch itself staged into the self-test work dir of this run.
/// Everywhere else the approval rule is unchanged. Pure parts (no Altium, no host state), shared with the Mac tests.
/// <list type="number">
/// <item>The host records every file it writes into a self-test work dir through the artifact upload route
/// (<see cref="Ledger"/>: normalized path -> sha256; in memory, so nothing on disk can forge an entry).</item>
/// <item>For a self-test job of an exempt action whose self_test marker the host allowed, the host builds a
/// <see cref="Grant"/>: every design target (<c>path</c>, <c>pcb_path</c>, <c>project_path</c>) lies inside the job's own
/// work dir, no directory between the canary root and the file is a reparse point (symlink/junction), the file is in
/// the ledger, and its current sha256 equals the recorded one (unchanged since etch staged it). It adds the grant to
/// the worker params under <see cref="ReservedParam"/>; a client that sends that key itself is refused.</item>
/// <item>The worker removes the key and lets an action skip the approval only for a path the grant names
/// (<see cref="Covers"/>), re-checking containment, reparse points and the hash at that moment.</item>
/// </list></summary>
internal static class SelfTestCanaryCore
{
    internal const string ReservedParam = "etch_self_test_canary";
    internal static readonly string[] ExemptActions = ["pcb.eco_from_schematic", "design.pcb.apply"];
    private static readonly string[] TargetKeys = ["path", "pcb_path", "project_path"];

    /// <summary>Files the host wrote into self-test work dirs (normalized path, case-insensitive -> sha256).</summary>
    internal sealed class Ledger
    {
        private readonly ConcurrentDictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Records an upload when the path lies in a self-test work dir of this instance; false otherwise.</summary>
        internal bool Record(string path, string sha256, string instanceId)
        {
            var normal = AltiumCompatCore.Normal(path);
            if (normal is null || WorkDirOf(normal, instanceId) is null)
                return false;
            _files[normal] = sha256.ToLowerInvariant();
            return true;
        }

        internal string? Sha256(string path) => AltiumCompatCore.Normal(path) is { } n && _files.TryGetValue(n, out var sha) ? sha : null;

        internal int Count => _files.Count;
    }

    /// <summary>The self-test work dir (canary root\[instances\id\]upgrade-check-stamp) that contains <paramref name="normal"/>.</summary>
    internal static string? WorkDirOf(string normal, string instanceId)
    {
        var parent = instanceId == "default" ? AltiumCompatCore.CanaryRoot : AltiumCompatCore.CanaryRoot + @"\instances\" + instanceId;
        var prefix = parent + @"\upgrade-check-";
        if (!normal.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var cut = normal.IndexOf('\\', prefix.Length);
        return cut > prefix.Length ? AltiumCompatCore.SelfTestWorkDir(normal[..cut], instanceId) : null;
    }

    /// <summary>True when the client params carry the reserved key (refused: only the host may add it).</summary>
    internal static bool HasReserved(JsonElement parameters) =>
        parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty(ReservedParam, out _);

    /// <summary>The grant for one job, or null with the reason. <paramref name="isReparsePoint"/> answers for a directory
    /// or file path; <paramref name="sha256"/> hashes a file now (null when absent).</summary>
    internal static JsonObject? Grant(string action, JsonElement parameters, string? workDir, bool markerAllowed, string instanceId,
        Func<string, string?> ledgerSha256, Func<string, bool> isReparsePoint, Func<string, string?> sha256, out string reason)
    {
        if (!ExemptActions.Contains(action, StringComparer.Ordinal)) { reason = "not an approval-exempt self-test action"; return null; }
        if (workDir is null || !markerAllowed || AltiumCompatCore.SelfTestWorkDir(workDir, instanceId) is not { } dir)
        { reason = "not an allowed self-test job"; return null; }
        var files = new JsonArray();
        foreach (var key in TargetKeys)
        {
            if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
                continue;
            if (!Inside(value.GetString()!, dir, isReparsePoint, out var normal, out reason))
                return null;
            var recorded = ledgerSha256(normal);
            if (recorded is null) { reason = $"{key} was not staged by this self test"; return null; }
            if (!string.Equals(sha256(normal), recorded, StringComparison.OrdinalIgnoreCase)) { reason = $"{key} changed since the self test staged it"; return null; }
            files.Add(new JsonObject { ["path"] = normal, ["sha256"] = recorded });
        }
        if (files.Count == 0) { reason = "the job names no design target"; return null; }
        reason = "";
        return new JsonObject { ["work_dir"] = dir, ["instance"] = instanceId, ["files"] = files };
    }

    /// <summary>Worker side: the grant names <paramref name="path"/>, which is still inside the grant's work dir with no
    /// reparse point on the way and still has the granted sha256.</summary>
    internal static bool Covers(JsonObject? grant, string path, Func<string, bool> isReparsePoint, Func<string, string?> sha256)
    {
        if (grant?["work_dir"]?.GetValue<string>() is not { } dir || grant["instance"]?.GetValue<string>() is not { } instance
            || AltiumCompatCore.SelfTestWorkDir(dir, instance) is null || !Inside(path, dir, isReparsePoint, out var normal, out _))
            return false;
        var entry = grant["files"]?.AsArray().OfType<JsonObject>()
            .FirstOrDefault(f => string.Equals(f["path"]?.GetValue<string>(), normal, StringComparison.OrdinalIgnoreCase));
        return entry?["sha256"]?.GetValue<string>() is { } granted && string.Equals(sha256(normal), granted, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The running worker job's grant (set and cleared by the worker entry; null for every other job).</summary>
    [ThreadStatic] private static JsonObject? _current;
    internal static JsonObject? Current { get => _current; set => _current = value; }

    /// <summary>Worker: the running self-test job may skip the approval for this path (see <see cref="Covers"/>).</summary>
    internal static bool CurrentCovers(string path) => _current is not null && Covers(_current, path, FileIsReparsePoint, FileSha256);

    /// <summary>Splits the host's grant off the worker params: (params without the key, grant or null).</summary>
    internal static (string Params, JsonObject? Grant) Split(string parametersJson)
    {
        if (JsonNode.Parse(parametersJson) is not JsonObject obj || !obj.ContainsKey(ReservedParam))
            return (parametersJson, null);
        var grant = obj[ReservedParam] as JsonObject;
        obj.Remove(ReservedParam);
        return (obj.ToJsonString(), (JsonObject?)grant?.DeepClone());
    }

    internal static bool FileIsReparsePoint(string path)
    {
        try { return (System.IO.File.GetAttributes(path) & System.IO.FileAttributes.ReparsePoint) != 0; }
        catch (System.IO.FileNotFoundException) { return false; }
        catch (System.IO.DirectoryNotFoundException) { return false; }
    }

    internal static string? FileSha256(string path) => System.IO.File.Exists(path)
        ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(path))).ToLowerInvariant() : null;

    private static bool Inside(string path, string dir, Func<string, bool> isReparsePoint, out string normal, out string reason)
    {
        normal = AltiumCompatCore.Normal(path) ?? "";
        if (normal.Length == 0 || !normal.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase))
        { reason = $"{path} is outside the self-test work dir"; return false; }
        // Every directory from the canary root down to the file (and the file) must be a plain one: a junction or
        // symlink could point the "scratch" file at a real design.
        var parts = normal[(AltiumCompatCore.CanaryRoot.Length + 1)..].Split('\\');
        var current = AltiumCompatCore.CanaryRoot;
        if (isReparsePoint(current)) { reason = $"{current} is a reparse point"; return false; }
        foreach (var part in parts)
        {
            current += "\\" + part;
            if (isReparsePoint(current)) { reason = $"{current} is a reparse point"; return false; }
        }
        reason = "";
        return true;
    }
}
