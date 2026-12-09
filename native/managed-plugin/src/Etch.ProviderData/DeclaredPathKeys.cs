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
    public static bool IsGuarded(string key) =>
        key != "expected_paths" &&
        (key is "project" or "pcb" or "pcblib" or "schlib" or "schdoc" ||
         key.Contains("path", StringComparison.OrdinalIgnoreCase) && Names.Contains(key));

    /// <summary>Every guarded string under <paramref name="value"/> (objects and arrays walked; an array item keeps its
    /// key), passed through <paramref name="requireAllowed"/> (throws on refusal). A project-relative folder the action
    /// settles itself (<see cref="OutputFolderCore.LeftToAction"/>) is skipped.</summary>
    public static IEnumerable<string> GuardedPaths(JsonElement value, string? action, string? key, Func<string, string> requireAllowed)
    {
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
}
