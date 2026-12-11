using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Advisory, host-side check for schematic.sheet_plan.plan (BATCH-FIX17 F24): a new sheet added to an existing
/// project that no sheet symbol references compiles as an extra top-level document ("Multiple top level documents").
/// Read-only: the project's document list comes from the PrjPcb text, and each other project SchDoc is searched for
/// the new sheet's file name (a sheet symbol stores it as plain text). Never a blocker; the native compile stays the
/// authority on the hierarchy.
/// </summary>
public static class SheetParentCheck
{
    public const string Code = "NEW_SHEET_TOP_LEVEL";

    /// <summary>The warning, or null when the project is new, has no other SchDoc, or another sheet names the target.</summary>
    public static JsonObject? Warning(string projectPath, string targetPath)
    {
        if (!File.Exists(projectPath) || File.Exists(targetPath))
            return null;
        var folder = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var target = Path.GetFileName(targetPath);
        var sheets = SchematicDocuments(projectPath)
            .Select(relative => Path.GetFullPath(Path.Combine(folder, relative.Replace('\\', Path.DirectorySeparatorChar))))
            .Where(path => File.Exists(path) && !string.Equals(Path.GetFileName(path), target, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (sheets.Length == 0)
            return null;
        if (sheets.Any(path => Names(File.ReadAllBytes(path), target)))
            return null;
        return new JsonObject
        {
            ["code"] = Code,
            ["severity"] = "advisory",
            ["message"] = "No sheet symbol in the project references " + target + "; after the apply it compiles as an extra top-level sheet (\"Multiple top level documents\").",
            ["hint"] = "Add a sheet symbol for " + target + " on its parent sheet, or set the parent before the apply.",
            ["target"] = target,
            ["project_sheet_count"] = sheets.Length
        };
    }

    internal static IEnumerable<string> SchematicDocuments(string projectPath) =>
        File.ReadAllLines(projectPath)
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("DocumentPath=", StringComparison.OrdinalIgnoreCase))
            .Select(line => line["DocumentPath=".Length..].Trim())
            .Where(path => path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase));

    private static bool Names(byte[] bytes, string fileName) =>
        Contains(bytes, Encoding.ASCII.GetBytes(fileName.ToUpperInvariant()), 1) || Contains(bytes, Encoding.Unicode.GetBytes(fileName.ToUpperInvariant()), 2);

    // Case-insensitive (ASCII letters) search; step 2 matches UTF-16LE text with zero high bytes.
    private static bool Contains(byte[] haystack, byte[] needle, int step)
    {
        for (var start = 0; start + needle.Length <= haystack.Length; start++)
        {
            var match = true;
            for (var index = 0; index < needle.Length && match; index++)
            {
                var value = haystack[start + index];
                if (step == 1 || index % 2 == 0)
                    value = value is >= (byte)'a' and <= (byte)'z' ? (byte)(value - 32) : value;
                match = value == needle[index];
            }
            if (match)
                return true;
        }
        return false;
    }
}
