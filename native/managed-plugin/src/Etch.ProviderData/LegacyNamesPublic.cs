#if !ETCH_LEGACY_NAMES
namespace Etch;

/// <summary>
/// Public build: no pre-rename names and no private paths. Same members as the private overlay's LegacyNames.cs (etch-re-overlay/provider-data),
/// all empty, so readers accept only current names.
/// </summary>
public static class LegacyNames
{
    public const bool Compiled = false;
    public static readonly IReadOnlyDictionary<string, string> Sidecars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public static readonly string? RoomSeed = null;
    public static readonly string? SchemaRoot = null;
    public static readonly string[] SchemaPrefixes = [];
    public static readonly string? IrNamespacePrefix = null;
    public static readonly string? IrNamespaceStepId = null;
    public static readonly string? DesiredStateSchema = null;
    public static readonly string[] ProjectRefPrefixes = [];
    public static readonly string[] LayerProfileFiles = [];
    public static readonly string[] ProtectedLibrarySuffixes = [];
    public static readonly IReadOnlyDictionary<string, string> ServerJsonKeys = new Dictionary<string, string>(StringComparer.Ordinal);
    /// <summary>File-name stem of the library validation project the project-review benchmark measures.</summary>
    public const string ValidationProject = "library-validation";
}
#endif
