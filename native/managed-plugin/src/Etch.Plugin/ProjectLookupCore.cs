using System;
using System.IO;
using System.Text.Json;

namespace Etch.Plugin;

/// <summary>
/// Altium-free rules of WorkspaceActions.ResolveProject (BATCH-FIX12 S1). The project parameter is
/// <c>params.project_path</c> (the name 126 of 128 action schemas declare); a string <c>params.project</c> without it is
/// refused instead of silently falling back to the focused project. The focused-project fallback only accepts a real
/// project file (<c>*.Prj*</c>): Altium's "Free Documents" pseudo-project (a path such as
/// <c>C:\WINDOWS\system32\Free Documents</c>, no extension) is not a project and yields PROJECT_NOT_FOUND.
/// </summary>
internal static class ProjectLookupCore
{
    internal const string ProjectField = "project_path";

    /// <summary>True when <paramref name="fullPath"/> names a project file (.PrjPcb, .PrjMbd, .PrjHar, ...), false for
    /// Altium's "Free Documents" container and for empty paths.</summary>
    internal static bool IsProjectFile(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;
        var name = Path.GetFileName(fullPath.TrimEnd('\\', '/'));
        if (name.Equals("Free Documents", StringComparison.OrdinalIgnoreCase))
            return false;
        var extension = Path.GetExtension(name);
        return extension.Length > 4 && extension.StartsWith(".Prj", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The misnamed field when the caller gave a string <c>project</c> but no <c>project_path</c>; null otherwise
    /// (a boolean <c>project</c>, as in schematic.sheet_book.accept, is a different parameter).</summary>
    internal static string? MisnamedProjectField(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object || parameters.TryGetProperty(ProjectField, out _))
            return null;
        return parameters.TryGetProperty("project", out var project) && project.ValueKind == JsonValueKind.String ? "project" : null;
    }
}
