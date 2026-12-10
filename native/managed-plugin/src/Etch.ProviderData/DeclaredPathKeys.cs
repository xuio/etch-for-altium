using System.Text.Json;

namespace Etch.ProviderData;

/// <summary>
/// Which job-param keys the host's document lease treats as file paths. A key counts only when the action catalogue
/// declares that name with a file-path role (<see cref="Names"/>, generated from the catalogue by
/// scripts/generate_api_surface.py) or it is one of the bare document keys (project, pcb, ...). Any other string,
/// e.g. a plan's <c>source_hierarchical_path</c> ("Top\CH2"), is data and is never resolved against the allowed roots.
/// </summary>
public static partial class DeclaredPathKeys
{
    /// <summary>expected_paths holds artifact names relative to the action's output folder (strings or
    /// {"path", "allow_empty"} objects), never host paths: neither walk enters it.</summary>
    public static bool IsRelativeArtifactList(string? key) => key == "expected_paths";

    public static bool IsGuarded(string key) =>
        !IsRelativeArtifactList(key) &&
        (key is "project" or "pcb" or "pcblib" or "schlib" or "schdoc" ||
         key.Contains("path", StringComparison.OrdinalIgnoreCase) && Names.Contains(key));

    /// <summary>Every guarded string under <paramref name="value"/> (objects and arrays walked; an array item keeps its
    /// key), passed through <paramref name="requireAllowed"/> (throws on refusal). A project-relative folder the action
    /// settles itself (<see cref="OutputFolderCore.LeftToAction"/>) is skipped.</summary>
    public static IEnumerable<string> GuardedPaths(JsonElement value, string? action, string? key, Func<string, string> requireAllowed)
    {
        if (IsRelativeArtifactList(key))
            yield break;
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
                foreach (var path in GuardedPaths(property.Value, action, property.Name, requireAllowed))
                    yield return path;
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                foreach (var path in GuardedPaths(item, action, key, requireAllowed))
                    yield return path;
        else if (value.ValueKind == JsonValueKind.String && key is not null && IsGuarded(key))
        {
            var supplied = value.GetString();
            if (!string.IsNullOrWhiteSpace(supplied) && !(action is not null && OutputFolderCore.LeftToAction(action, key, supplied)))
                yield return requireAllowed(supplied);
        }
    }

    /// <summary>Document extensions the job lifecycle's start snapshot treats as declared documents.</summary>
    public static readonly string[] LifecycleDocumentExtensions =
        [".schdoc", ".schlib", ".pcbdoc", ".pcblib", ".prjpcb", ".prjhar", ".libpkg", ".outjob", ".cam", ".camdoc", ".pcbdwf", ".mbsdoc", ".dsnwrk"];

    /// <summary>The documents a job's lifecycle snapshot declares: every string under a key containing "path" whose
    /// extension is a document kind, through <paramref name="requireAllowed"/> (throws on refusal). A value the action
    /// resolves itself (<see cref="OutputFolderCore.LeftToAction"/>, e.g. the sheet book's template_path, resolved under
    /// etch's template root) is skipped, so the host never resolves it against Altium's working folder.</summary>
    public static IEnumerable<string> LifecycleDocumentPaths(JsonElement value, string? action, string? key, Func<string, string> requireAllowed)
    {
        if (IsRelativeArtifactList(key))
            yield break;
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
                foreach (var path in LifecycleDocumentPaths(property.Value, action, property.Name, requireAllowed))
                    yield return path;
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                foreach (var path in LifecycleDocumentPaths(item, action, key, requireAllowed))
                    yield return path;
        else if (value.ValueKind == JsonValueKind.String && key?.Contains("path", StringComparison.OrdinalIgnoreCase) == true)
        {
            var supplied = value.GetString();
            if (string.IsNullOrWhiteSpace(supplied) || !LifecycleDocumentExtensions.Contains(Path.GetExtension(supplied).ToLowerInvariant())
                || action is not null && OutputFolderCore.LeftToAction(action, key, supplied))
                yield break;
            yield return requireAllowed(supplied);
        }
    }
}
