using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Canonical document classification shared by the in-Altium save hook and the
/// standalone CLI. Classification is extension based; native state is never
/// inferred from the active editor or a display caption.
/// </summary>
public static class ManagedDocumentSyncContract
{
    private sealed record Entry(
        string Kind,
        string[] Extensions,
        string? PullAction,
        string Fidelity,
        bool Managed,
        string? BlockerCode,
        string IdentityScope,
        string[] RequiredOutputs);

    private static readonly Entry[] Entries =
    [
        new("schlib", [".schlib"], "library.refresh", "lossless-or-explicit-loss", true, null, "document", ["bundle_path", "asset_directory"]),
        new("pcblib", [".pcblib"], "library.refresh", "lossless-or-explicit-loss", true, null, "document", ["bundle_path", "asset_directory", "layer_profile"]),
        new("schdoc", [".schdoc"], "schematic.refresh", "lossless-or-explicit-loss", true, null, "document", ["bundle_path", "asset_directory"]),
        new("pcbdoc", [".pcbdoc"], "design.pcb.pull", "lossless-or-explicit-loss", true, null, "document", ["bundle_path", "objects_directory"]),
        new("project", [".prjpcb"], "project.snapshot", "compiled-project-snapshot", true, null, "project", ["artifact_path"]),
        new("outjob", [".outjob"], "design.outjob.pull", "lossless-or-explicit-loss", true, null, "document", ["bundle_path", "objects_directory"]),
        new("draftsman", [".pcbdwf"], "design.draftsman.pull", "lossless-or-explicit-loss", true, null, "document", ["bundle_path", "objects_directory"]),
        new("workspace", [".dsnwrk"], "design.workspace.pull", "lossless-or-explicit-loss", true, null, "workspace", ["bundle_path", "objects_directory"]),
        new("multiboard-assembly", [".mbadoc"], "design.mba.pull", "lossless-or-explicit-loss", true, null, "document", ["bundle_path", "objects_directory", "bindings_path"]),
        new("multiboard-schematic", [".mbsdoc"], null, "observe-only", false, "NO_MANAGED_PULL_ACTION", "document", []),
        new("multiboard-project", [".prjmbd"], null, "observe-only", false, "NO_MANAGED_PULL_ACTION", "project", []),
        new("library-package", [".libpkg"], null, "derived-compile-input", false, "NO_LOSSLESS_PROJECT_MIRROR", "project", [])
    ];

    public static JsonObject Describe(string? path = null)
    {
        var rows = new JsonArray(Entries.Select(ToJson).ToArray());
        var result = new JsonObject
        {
            ["schema"] = "org.etch.document-sync-contract",
            ["version"] = "1.0.0",
            ["identity_authority"] = "canonical absolute file path plus typed document kind; never active-view state",
            ["debounce_authority"] = "sha256(stable document identity + NUL + native sha256)",
            ["event_sources"] = new JsonArray("native-notification", "modified-to-saved-edge", "explicit-command"),
            ["save_callback_policy"] = "classify and enqueue only; never pull inline",
            ["unknown_policy"] = "fail-closed",
            ["contracts"] = rows
        };
        if (!string.IsNullOrWhiteSpace(path))
            result["classification"] = Classify(path);
        return result;
    }

    public static JsonObject Classify(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("Document path is required.");
        var normalized = NormalizePath(path);
        var extension = Path.GetExtension(normalized).ToLowerInvariant();
        var entry = Entries.SingleOrDefault(candidate => candidate.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase));
        if (entry is null)
            return new JsonObject
            {
                ["path"] = Path.GetFullPath(path),
                ["canonical_path"] = normalized,
                ["extension"] = extension,
                ["managed"] = false,
                ["blocker_code"] = "UNSUPPORTED_DOCUMENT_KIND",
                ["blocker_message"] = "No managed save-sync contract exists for this document extension."
            };

        var identityMaterial = entry.Kind + "\0" + normalized;
        var identityHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identityMaterial))).ToLowerInvariant();
        var nativeSha256 = File.Exists(Path.GetFullPath(path)) ? HashFile(Path.GetFullPath(path)) : null;
        var classified = ToJson(entry);
        classified["path"] = Path.GetFullPath(path);
        classified["canonical_path"] = normalized;
        classified["stable_identity"] = "document:" + entry.Kind + ":sha256:" + identityHash;
        classified["native_sha256"] = nativeSha256;
        classified["debounce_key"] = nativeSha256 is null ? null : "sha256:" + HashText(identityHash + "\0" + nativeSha256);
        classified["debounce_key_template"] = "sha256(stable_identity_hash + NUL + native_sha256)";
        classified["event_class"] = entry.Managed ? "managed-document-saved" : "blocked-document-saved";
        classified["enqueue_only"] = true;
        return classified;
    }

    public static bool TryClassify(string path, out string kind, out bool managed)
    {
        kind = "unsupported";
        managed = false;
        try
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            // This runs on both the dispatcher timer and ApplicationIdle.  It
            // must never enter Classify(), which hashes entire open PcbDocs.
            // The save/sync path still calls Classify() for a fresh content
            // hash and content-dependent debounce key.
            var extension = Path.GetExtension(NormalizePath(path));
            var entry = Entries.SingleOrDefault(candidate =>
                candidate.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase));
            if (entry is null)
                return false;
            kind = entry.Kind;
            managed = entry.Managed;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static JsonObject ToJson(Entry entry) => new()
    {
        ["kind"] = entry.Kind,
        ["extensions"] = new JsonArray(entry.Extensions.Select(value => (JsonNode?)value).ToArray()),
        ["pull_action"] = entry.PullAction,
        ["fidelity"] = entry.Fidelity,
        ["managed"] = entry.Managed,
        ["blocker_code"] = entry.BlockerCode,
        ["identity_scope"] = entry.IdentityScope,
        ["required_outputs"] = new JsonArray(entry.RequiredOutputs.Select(value => (JsonNode?)value).ToArray())
    };

    private static string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path).Replace('/', '\\').TrimEnd('\\');
        return full.ToLowerInvariant();
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string HashText(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
