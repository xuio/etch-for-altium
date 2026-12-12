using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// The daily work root (C:\Etch\work) collects one folder per staged local file or
/// project ("slots"): repo files at their repo-relative path, everything else under
/// <c>_local\&lt;id&gt;</c>. Job result files (<c>_results\&lt;job or key&gt;\</c>, written for results too large for a
/// job reply) are slots of kind "result", one per folder directly below <c>_results</c>, so <c>etch clean</c> removes
/// old ones by the same age rule. That holds for the root's own <c>_results</c> and for the <c>_results</c> of a
/// client's own work root inside it (<c>host_work_root</c> = <c>C:\Etch\work\proj</c>). <c>work.inventory</c> describes the slots; <c>work.remove</c> deletes whole
/// slots and nothing else: never the root, a release root, a link, or a slot with a document open in Altium.
/// </summary>
internal static class WorkActions
{
    private static readonly string[] DesignExtensions = [".PrjPcb", ".PcbLib", ".SchLib", ".PcbDoc", ".SchDoc", ".OutJob", ".PrjMbd", ".MbsDoc"];

    internal static object Inventory(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "work.inventory params");
        var root = Path.GetFullPath(ServerConfig.DailyWorkRoot);
        var open = OpenDocumentPaths(client);
        var slots = new List<object>();
        if (Directory.Exists(root))
            foreach (var slot in Slots(root))
            {
                var files = new DirectoryInfo(slot).EnumerateFiles("*", SearchOption.AllDirectories).ToArray();
                var design = Directory.EnumerateFiles(slot)
                    .Where(path => DesignExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .Select(path => new { name = Path.GetFileName(path), sha256 = Sha256(path) })
                    .ToArray();
                slots.Add(new
                {
                    path = slot,
                    kind = IsLocalSlot(root, slot) ? "local" : IsResultSlot(slot) ? "result" : "repo",
                    file_count = files.Length,
                    size_bytes = files.Sum(file => file.Length),
                    newest_utc = files.Length == 0 ? Directory.GetLastWriteTimeUtc(slot) : files.Max(file => file.LastWriteTimeUtc),
                    design_documents = design,
                    open_documents = open.Where(path => Under(path, slot)).ToArray()
                });
            }
        return new
        {
            root,
            slot_count = slots.Count,
            slots,
            authority = "file system census of the daily work root plus the native server-module document list"
        };
    }

    /// <summary>BAKPRUNE1: explicit .etch-backups cleanup (dry run unless delete=true); see <see cref="BackupPrune"/>.</summary>
    internal static object Backups(JsonElement parameters)
    {
        JsonFields.Only(parameters, "work.backups.run params", "path", "keep", "delete", "protect");
        var supplied = JsonFields.String(parameters, "path") ?? throw JsonFields.Missing("path");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(supplied);
        if (config.IsReleasePath(path))
            throw new ApiException(409, "RELEASE_ROOT_PROTECTED", path);
        try
        {
            var protect = new System.Collections.Generic.List<string>();
            if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("protect", out var listed) && listed.ValueKind == JsonValueKind.Array)
                foreach (var item in listed.EnumerateArray())
                    protect.Add(item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : throw new ApiException(400, "INVALID_FIELD_TYPE", "protect must be a list of backup paths or names."));
            return BackupPrune.Run(path, JsonFields.Int(parameters, "keep", 1), JsonFields.Bool(parameters, "delete", false), protect);
        }
        catch (BackupPruneRefused refused)
        {
            throw new ApiException(409, refused.Code, refused.Message, new { path = refused.Path });
        }
    }

    internal static object Remove(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "work.remove params", "paths");
        var root = Path.GetFullPath(ServerConfig.DailyWorkRoot);
        var requested = JsonFields.Strings(parameters, "paths").Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var slots = new HashSet<string>(Directory.Exists(root) ? Slots(root) : [], StringComparer.OrdinalIgnoreCase);
        var open = OpenDocumentPaths(client);
        foreach (var path in requested)
        {
            if (!slots.Contains(path))
                throw new ApiException(409, "WORK_SLOT_UNKNOWN", "Only whole slots listed by work.inventory can be removed.", new
                {
                    path
                });
            if (ServerConfig.Load().IsReleasePath(path))
                throw new ApiException(409, "RELEASE_ROOT_PROTECTED", path);
            var busy = open.Where(document => Under(document, path)).ToArray();
            if (busy.Length > 0)
                throw new ApiException(409, "WORK_SLOT_DOCUMENT_OPEN", "Close these documents in Altium before removing the slot.", new
                {
                    path,
                    open_documents = busy
                });
        }
        var removed = new List<object>();
        foreach (var path in requested)
        {
            var bytes = new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);
            if (IsResultSlot(path) && (!ArtifactDownloadLimitCore.IsResultSlot(path, ResultWorkRoot(path)) || IsLink(path)
                                       || IsLink(Path.GetDirectoryName(path)!)))
                throw new ApiException(409, "WORK_SLOT_UNKNOWN", "Only plain folders directly below _results can be removed.", new
                {
                    path
                });
            Directory.Delete(path, true);
            if (IsLocalSlot(root, path))
            {
                // etch eco keeps its plans/receipts beside the slot, keyed by the slot name.
                var eco = Path.Combine(root, "_local", ".etch-eco", Path.GetFileName(path));
                if (Directory.Exists(eco))
                    Directory.Delete(eco, true);
            }
            removed.Add(new
            {
                path,
                bytes
            });
        }
        return new
        {
            status = "removed",
            removed,
            authority = "whole-slot directory removal under the daily work root with open-document guard"
        };
    }

    /// <summary><c>_local\&lt;id&gt;</c> folders, the plain (non-link) folders directly below <c>_results</c> (the root's own
    /// and that of any client work root below it), plus every repo-mirror folder that directly holds a design
    /// document.</summary>
    private static IEnumerable<string> Slots(string root)
    {
        var local = Path.Combine(root, "_local");
        if (Directory.Exists(local))
            foreach (var directory in Directory.EnumerateDirectories(local).Order(StringComparer.OrdinalIgnoreCase))
                if (!Path.GetFileName(directory).StartsWith('.'))
                    yield return directory;
        var results = Path.Combine(root, ArtifactDownloadLimitCore.ResultsFolder);
        if (Directory.Exists(results) && !IsLink(results))
            foreach (var directory in Directory.EnumerateDirectories(results).Order(StringComparer.OrdinalIgnoreCase))
                if (ArtifactDownloadLimitCore.IsResultSlot(directory, root) && !IsLink(directory))
                    yield return directory;
        var nested = new List<string>();
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            // _local and the root's own _results were handled above: neither the folders below them nor the two
            // folders themselves (else the root's _results would also match the nested-_results branch: slots twice).
            if (SamePath(directory, local) || SamePath(directory, results) || Under(directory, local) || Under(directory, results)
                || Path.GetFileName(directory).StartsWith('.')
                || directory.Contains("\\.", StringComparison.Ordinal) || nested.Any(folder => Under(directory, folder)))
                continue;
            if (Path.GetFileName(directory).Equals(ArtifactDownloadLimitCore.ResultsFolder, StringComparison.OrdinalIgnoreCase))
            {
                // A client work root's _results (C:\Etch\work\proj\_results): its plain folders are result slots.
                nested.Add(directory);
                if (!IsLink(directory))
                    foreach (var slot in Directory.EnumerateDirectories(directory).Order(StringComparer.OrdinalIgnoreCase))
                        if (ArtifactDownloadLimitCore.IsResultSlot(slot, ResultWorkRoot(slot)) && !IsLink(slot))
                            yield return slot;
                continue;
            }
            if (Directory.EnumerateFiles(directory).Any(path => DesignExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))))
                yield return directory;
        }
    }

    private static bool IsLocalSlot(string root, string slot) => Under(slot, Path.Combine(root, "_local"));

    /// <summary>A folder directly below a folder named <c>_results</c>.</summary>
    private static bool IsResultSlot(string slot) =>
        Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(slot).TrimEnd('\\')) ?? "")
            .Equals(ArtifactDownloadLimitCore.ResultsFolder, StringComparison.OrdinalIgnoreCase);

    /// <summary>The work root a result slot belongs to (the folder holding its <c>_results</c>).</summary>
    private static string ResultWorkRoot(string slot) =>
        Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(slot).TrimEnd('\\'))!)!;

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool SamePath(string path, string other)
        => Path.GetFullPath(path).TrimEnd('\\').Equals(Path.GetFullPath(other).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static bool Under(string path, string directory)
        => Path.GetFullPath(path).StartsWith(Path.GetFullPath(directory).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    internal static string[] OpenDocumentPaths(IClient client)
    {
        var paths = new List<string>();
        for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            if (module is null)
                continue;
            for (var documentIndex = 0; documentIndex < module.GetDocumentCount(); documentIndex++)
                if (module.GetDocuments(documentIndex)?.GetFileName() is { Length: > 0 } path)
                    paths.Add(path);
        }
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
