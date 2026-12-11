using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// PULL-SAFE1: the target check every mirror publisher (design.pcb.pull, design.mba.pull, design.variant.pull) runs
/// before it reads the document. A publish moves the existing output_directory aside and deletes it, so the target
/// must be safe to replace: it must not be (or contain) the folder of the source document, and if it exists and is not
/// empty it must be an earlier bundle of the same kind (manifest.json, schema org.etch.design-manifest, the same
/// document_kind). Anything else is refused with BUNDLE_OUTPUT_UNSAFE; nothing is moved or deleted. No Altium calls.
/// </summary>
public static class MirrorBundleTarget
{
    public const string Code = "BUNDLE_OUTPUT_UNSAFE";

    public sealed record Refusal(string Reason, string Output, string SourceFolder, string? FoundKind, string Hint);

    /// <summary>Null when <paramref name="output"/> is safe to replace with a new bundle of <paramref name="documentKind"/>.</summary>
    public static Refusal? Check(string output, string sourcePath, string documentKind)
    {
        var target = Normalize(output);
        var sourceFolder = Normalize(Path.GetDirectoryName(Path.GetFullPath(sourcePath)) ?? sourcePath);
        if (IsSameOrInside(sourceFolder, target))
            return new Refusal("output-holds-source", target, sourceFolder, null,
                "output_directory is the source document's folder or a parent of it, and a pull replaces that folder; "
                + "pass a new or empty folder of its own (for example a sibling folder named after the pull)");
        if (!Directory.Exists(target) || !Directory.EnumerateFileSystemEntries(target).Any())
            return null;
        var manifestPath = Path.Combine(target, "manifest.json");
        if (!File.Exists(manifestPath))
            return new Refusal("output-not-a-bundle", target, sourceFolder, null,
                "output_directory exists, is not empty and holds no earlier bundle (no manifest.json), and a pull "
                + "replaces it; pass a new or empty folder, or empty this one yourself");
        string? foundKind = null;
        try
        {
            if (JsonNode.Parse(File.ReadAllBytes(manifestPath)) is JsonObject manifest
                && manifest["schema"] is JsonValue schema && schema.TryGetValue<string>(out var schemaText)
                && schemaText == "org.etch.design-manifest"
                && manifest["document_kind"] is JsonValue kind && kind.TryGetValue<string>(out var kindText))
                foundKind = kindText;
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidOperationException) { }
        if (foundKind == documentKind)
            return null;
        return new Refusal("output-other-bundle-kind", target, sourceFolder, foundKind,
            "output_directory holds a manifest.json that is not an earlier " + documentKind + " bundle, and a pull "
            + "replaces the folder; pass a new or empty folder, or the folder of an earlier " + documentKind + " pull");
    }

    /// <summary>The refusal as the details object of the error reply.</summary>
    public static JsonObject Details(Refusal refusal) => new()
    {
        ["reason"] = refusal.Reason,
        ["output_directory"] = refusal.Output,
        ["source_folder"] = refusal.SourceFolder,
        ["found_document_kind"] = refusal.FoundKind,
        ["fix"] = refusal.Hint
    };

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    private static bool IsSameOrInside(string candidate, string folder)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(candidate, folder, comparison))
            return true;
        var prefix = folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, comparison);
    }
}
