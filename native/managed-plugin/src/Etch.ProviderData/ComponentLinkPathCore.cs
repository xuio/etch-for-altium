using System;
using System.Collections.Generic;
using System.IO;

namespace Etch.ProviderData;

/// <summary>
/// Library paths of schematic.component_links (Altium-free, reached by the ProviderDataCli). Plan, apply and the
/// post-save readback all use the same normalised form (Path.GetFullPath, the form ServerConfig.RequireAllowedPath
/// returns and the plan writes), compared case-insensitively as Windows paths are. The library kinds per field are
/// the project-library kinds etch already uses (OutJobActions.LibraryDocumentKinds) split by role.
/// </summary>
public static class ComponentLinkPathCore
{
    public const string KindInvalid = "LINK_LIBRARY_KIND_INVALID";

    public static readonly IReadOnlyDictionary<string, string[]> Kinds = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["library_path"] = [".SchLib", ".IntLib", ".DbLib", ".SvnDbLib"],
        ["footprint_library_path"] = [".PcbLib", ".IntLib"],
    };

    public static string Normalise(string raw) => Path.GetFullPath(raw);

    public static bool Same(string? stored, string normalised) => string.Equals(stored, normalised, StringComparison.OrdinalIgnoreCase);

    /// <summary>Null when the file's extension is a library kind Altium accepts for the field, else a message.</summary>
    public static string? KindError(string field, string path)
    {
        if (!Kinds.TryGetValue(field, out var kinds))
            return null;
        var extension = Path.GetExtension(path);
        foreach (var kind in kinds)
            if (string.Equals(extension, kind, StringComparison.OrdinalIgnoreCase))
                return null;
        return $"{field} must name a {string.Join(", ", kinds)} file (got '{extension}').";
    }
}
