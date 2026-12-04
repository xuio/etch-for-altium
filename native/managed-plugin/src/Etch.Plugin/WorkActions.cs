using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// The daily work root (C:\Etch\work) collects one folder per staged local file or
/// project ("slots"): repo files at their repo-relative path, everything else under
/// <c>_local\&lt;id&gt;</c>. <c>work.inventory</c> describes the slots; <c>work.remove</c> deletes whole
/// slots and nothing else: never the root, a release root, or a slot with a document open in Altium.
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
                    kind = IsLocalSlot(root, slot) ? "local" : "repo",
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

    /// <summary><c>_local\&lt;id&gt;</c> folders, plus every repo-mirror folder that directly holds a design document.</summary>
    private static IEnumerable<string> Slots(string root)
    {
        var local = Path.Combine(root, "_local");
        if (Directory.Exists(local))
            foreach (var directory in Directory.EnumerateDirectories(local).Order(StringComparer.OrdinalIgnoreCase))
                if (!Path.GetFileName(directory).StartsWith('.'))
                    yield return directory;
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (Under(directory, local) || Path.GetFileName(directory).StartsWith('.') || directory.Contains("\\.", StringComparison.Ordinal))
                continue;
            if (Directory.EnumerateFiles(directory).Any(path => DesignExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))))
                yield return directory;
        }
    }

    private static bool IsLocalSlot(string root, string slot) => Under(slot, Path.Combine(root, "_local"));

    private static bool Under(string path, string directory)
        => Path.GetFullPath(path).StartsWith(Path.GetFullPath(directory).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static string[] OpenDocumentPaths(IClient client)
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
