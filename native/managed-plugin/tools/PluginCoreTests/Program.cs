using System.Text.Json;
using Etch.Plugin;

var passed = new List<string>();
var failed = new List<string>();
void Case(string name, Func<bool> check)
{
    try { (check() ? passed : failed).Add(name); }
    catch (Exception error) { failed.Add(name + ": " + error.Message); }
}
string Fresh(string name)
{
    var path = Path.Combine(Path.GetTempPath(), "etch-plugin-core-tests", Guid.NewGuid().ToString("N"), name);
    Directory.CreateDirectory(path);
    return path;
}

// --- IPC failed-run output cleanup ---
Case("ipc_failed_run_output_removed", () =>
{
    var output = Fresh("out");
    File.WriteAllText(Path.Combine(output, "SOIC8.PcbLib"), "lib");
    File.WriteAllText(Path.Combine(output, "report.htm"), "report");
    var models = Directory.CreateDirectory(Path.Combine(output, "STEP Models")).FullName;
    File.WriteAllText(Path.Combine(models, "SOIC8.step"), "step");
    var readOnly = Path.Combine(output, "locked-by-attribute.PcbLib");
    File.WriteAllText(readOnly, "ro");
    File.SetAttributes(readOnly, FileAttributes.ReadOnly);
    var result = IpcOutputCleanup.CleanFailedRun(output);
    return Directory.Exists(output) && !Directory.EnumerateFileSystemEntries(output).Any()
        && result.Removed.Length == 5 && result.Remaining.Length == 0 && result.Error is null;
});
Case("ipc_retry_precondition_satisfied_after_cleanup", () =>
{
    var output = Fresh("out");
    File.WriteAllText(Path.Combine(output, "partial.PcbLib"), "half");
    IpcOutputCleanup.CleanFailedRun(output);
    return !Directory.EnumerateFileSystemEntries(output).Any();   // the batch start check: directory must be empty
});
Case("ipc_missing_directory_is_noop", () =>
{
    var output = Path.Combine(Fresh("parent"), "never-created");
    var result = IpcOutputCleanup.CleanFailedRun(output);
    return result.Removed.Length == 0 && result.Remaining.Length == 0 && result.Error is null && !Directory.Exists(output);
});
Case("ipc_link_removed_not_followed", () =>
{
    var output = Fresh("out");
    var outside = Fresh("outside");
    var keep = Path.Combine(outside, "keep.txt");
    File.WriteAllText(keep, "keep");
    Directory.CreateSymbolicLink(Path.Combine(output, "link"), outside);
    var result = IpcOutputCleanup.CleanFailedRun(output);
    return File.Exists(keep) && !Directory.EnumerateFileSystemEntries(output).Any() && result.Removed.Length == 1;
});
Case("ipc_undeletable_entry_reported", () =>
{
    if (OperatingSystem.IsWindows())
        return true;   // the Windows lock case is a file Altium holds open; the Unix analogue is a read-only folder
    var output = Fresh("out");
    var held = Directory.CreateDirectory(Path.Combine(output, "held")).FullName;
    File.WriteAllText(Path.Combine(held, "open.PcbLib"), "open");
    File.WriteAllText(Path.Combine(output, "free.PcbLib"), "free");
    File.SetUnixFileMode(held, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    try
    {
        var result = IpcOutputCleanup.CleanFailedRun(output);
        return result.Remaining.Any(path => path.EndsWith("open.PcbLib", StringComparison.Ordinal))
            && result.Removed.Any(path => path.EndsWith("free.PcbLib", StringComparison.Ordinal))
            && !File.Exists(Path.Combine(output, "free.PcbLib")) && Directory.Exists(held);
    }
    finally { File.SetUnixFileMode(held, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
});
Case("ipc_sample_entries_sorted_and_limited", () =>
{
    var output = Fresh("out");
    foreach (var name in new[] { "b.PcbLib", "A.PcbLib", "c.htm" })
        File.WriteAllText(Path.Combine(output, name), "x");
    var sample = IpcOutputCleanup.SampleEntries(output, 2);
    return sample.SequenceEqual(["A.PcbLib", "b.PcbLib"]);
});

// --- BOM table reader (bom.validate input) ---
string Code(Action action)
{
    try { action(); return "none"; }
    catch (ApiException error) { return error.Code; }
}
// The shape bom.export writes (JsonSerializerDefaults.Web: camelCase, parameters as an object).
const string ExportJson = """
{
  "schema": "org.etch.bom", "version": "2.0.0", "content_sha256": "sha256:00", "project_path": "C:\\w\\p.PrjPcb",
  "parts": [
    {"designator": "C1", "logicalDesignator": "C1", "uniqueId": "A", "libraryReference": "CAP", "sourceLibrary": "Lib.SchLib", "footprint": "C0603", "description": "100nF, 16 V", "fitted": true, "alternate": "", "parameters": {"Value": "100nF"}},
    {"designator": "R7", "logicalDesignator": "R7", "uniqueId": "B", "libraryReference": "RES", "sourceLibrary": "Lib.SchLib", "footprint": "R0603", "description": "10k", "fitted": false, "alternate": "", "parameters": {}}
  ],
  "groups": [{"group_id": "g", "quantity": 1, "designators": ["C1"]}]
}
""";
int Col(List<string[]> rows, string name) => Array.FindIndex(rows[0], value => value.Equals(name, StringComparison.OrdinalIgnoreCase));
Case("bom_export_json_has_default_columns", () =>
{
    var rows = BomTableReader.Parse(ExportJson, ".json");
    return rows.Count == 3 && Col(rows, "designator") >= 0 && Col(rows, "footprint") >= 0 && Col(rows, "library_reference") >= 0 && Col(rows, "fitted") >= 0;
});
Case("bom_export_json_rows_carry_values", () =>
{
    var rows = BomTableReader.Parse(ExportJson, ".json");
    var r7 = rows.Single(row => row[Col(rows, "designator")] == "R7");
    var c1 = rows.Single(row => row[Col(rows, "designator")] == "C1");
    return r7[Col(rows, "fitted")] == "false" && r7[Col(rows, "footprint")] == "R0603" && c1[Col(rows, "library_reference")] == "CAP"
        && c1[Col(rows, "description")] == "100nF, 16 V" && Col(rows, "parameters") < 0;
});
Case("bom_json_detected_without_extension", () => BomTableReader.Parse("\uFEFF  " + ExportJson, ".txt").Count == 3);
Case("bom_pascal_case_json_maps_to_snake_case", () =>
{
    var rows = BomTableReader.Parse("""{"schema":"org.etch.bom","parts":[{"Designator":"U1","LibraryReference":"MCU","Footprint":"QFN32","Fitted":true}]}""", ".json");
    return Col(rows, "library_reference") >= 0 && rows[1][Col(rows, "designator")] == "U1";
});
Case("bom_foreign_json_refused", () => Code(() => BomTableReader.Parse("""{"rows":[{"Designator":"U1"}]}""", ".json")) == "BOM_JSON_UNSUPPORTED");
Case("bom_invalid_json_refused", () => Code(() => BomTableReader.Parse("{\"schema\": ", ".json")) == "BOM_JSON_INVALID");
Case("bom_csv_unchanged", () =>
{
    var rows = BomTableReader.Parse("Quantity,Designator,Comment,Footprint,Fitted\r\n2,\"C1,C2\",\"100nF, \"\"X7R\"\"\",C0603,Yes\r\n", ".csv");
    return rows.Count == 2 && rows[1][1] == "C1,C2" && rows[1][2] == "100nF, \"X7R\"" && rows[1][4] == "Yes";
});
Case("bom_csv_unterminated_quote_refused", () => Code(() => BomTableReader.Parse("Designator\n\"C1", ".csv")) == "BOM_CSV_INVALID");

Console.WriteLine(JsonSerializer.Serialize(new { passed, failed }));
return failed.Count == 0 ? 0 : 1;

namespace Etch.Plugin
{
    // Stand-in for the plugin's ApiException (MainThreadDispatcher.cs needs Altium types).
    internal sealed class ApiException(int httpStatus, string code, string message, object? details = null) : Exception(message)
    {
        internal int HttpStatus { get; } = httpStatus;
        internal string Code { get; } = code;
        internal object? Details { get; } = details;
    }
}
