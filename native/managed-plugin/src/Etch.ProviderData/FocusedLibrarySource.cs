namespace Etch.ProviderData;

/// <summary>ipc_footprint.finalize_focused saves the PCB server's current library; it must be the focused document.</summary>
public static class FocusedLibrarySource
{
    public const string Code = "FOCUSED_LIBRARY_MISMATCH";

    /// <summary>Null when the current library is the focused document (full paths, case-insensitive), else the refusal text.</summary>
    public static string? Problem(string? focusedPath, string? currentLibraryPath)
    {
        if (string.IsNullOrWhiteSpace(focusedPath) || string.IsNullOrWhiteSpace(currentLibraryPath))
            return "The focused PcbLib or the PCB server's current library has no file path.";
        return string.Equals(Path.GetFullPath(focusedPath), Path.GetFullPath(currentLibraryPath), StringComparison.OrdinalIgnoreCase)
            ? null
            : "The PCB server's current library is not the focused PcbLib; focus the library to finalize (design.show) and retry.";
    }
}
