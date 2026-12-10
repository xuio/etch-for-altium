using System.Text.Json;
using Etch.Plugin;

var passed = new List<string>();
var failed = new List<string>();
var skipped = new List<string>();
void Case(string name, Func<bool> check)
{
    try { (check() ? passed : failed).Add(name); }
    catch (SkipCase reason) { skipped.Add(name + ": " + reason.Message); }
    catch (Exception error) { failed.Add(name + ": " + error.Message); }
}
string Fresh(string name)
{
    var path = Path.Combine(Path.GetTempPath(), "etch-plugin-core-tests", Guid.NewGuid().ToString("N"), name);
    Directory.CreateDirectory(path);
    return path;
}
// Links need Developer Mode or admin on Windows: report the case as skipped there instead of failed.
void Link(string path, string target, bool directory)
{
    try
    {
        if (directory) Directory.CreateSymbolicLink(path, target);
        else File.CreateSymbolicLink(path, target);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    {
        throw new SkipCase("symbolic links cannot be created here: " + error.Message);
    }
}
string[] Libs(string output, params string[] names) => names.Select(name => Path.Combine(output, name)).ToArray();
string ApiCode(Action action)
{
    try { action(); return "none"; }
    catch (ApiException error) { return error.Code; }
}

// --- IPC batch start (lease, then empty check) and failed-run output cleanup ---
Case("ipc_begin_run_takes_lease_before_empty_check", () =>
{
    // Another run's output lands while this run waits for the lease: the check after the lease must see it.
    var output = Fresh("out");
    var lease = new FakeLease();
    var start = IpcOutputCleanup.BeginRun(output, false, () =>
    {
        File.WriteAllText(Path.Combine(output, "Other.PcbLib"), "finished run");
        return lease;
    });
    return start.Lease is null && start.NonEmptyEntries!.SequenceEqual(["Other.PcbLib"]) && lease.Disposed
        && File.Exists(Path.Combine(output, "Other.PcbLib"));
});
Case("ipc_begin_run_empty_directory_keeps_lease", () =>
{
    var output = Fresh("out");
    var lease = new FakeLease();
    var before = DateTime.UtcNow;
    var start = IpcOutputCleanup.BeginRun(output, false, () => lease);
    return ReferenceEquals(start.Lease, lease) && !lease.Disposed && start.NonEmptyEntries is null && start.StartedUtc >= before && start.StartedUtc <= DateTime.UtcNow;
});
Case("ipc_begin_run_probe_only_skips_empty_check", () =>
{
    var output = Fresh("out");
    File.WriteAllText(Path.Combine(output, "keep.txt"), "x");
    var lease = new FakeLease();
    var start = IpcOutputCleanup.BeginRun(output, true, () => lease);
    return !lease.Disposed && ReferenceEquals(start.Lease, lease);
});
Case("ipc_failed_run_output_removed", () =>
{
    var output = Fresh("out");
    var started = DateTime.UtcNow;
    File.WriteAllText(Path.Combine(output, "SOIC8.PcbLib"), "lib");
    File.WriteAllText(Path.Combine(output, "report.htm"), "report");
    File.WriteAllText(Path.Combine(output, "summary.html"), "report");
    var models = Directory.CreateDirectory(Path.Combine(output, "STEP Models")).FullName;
    File.WriteAllText(Path.Combine(models, "SOIC8.step"), "step");
    var readOnly = Path.Combine(output, "QFN16.PcbLib");
    File.WriteAllText(readOnly, "ro");
    File.SetAttributes(readOnly, FileAttributes.ReadOnly);
    var result = IpcOutputCleanup.CleanFailedRun(output, Libs(output, "SOIC8.PcbLib", "qfn16.pcblib", "Never.PcbLib"), started);
    return Directory.Exists(output) && !Directory.EnumerateFileSystemEntries(output).Any()
        && result.Removed.Length == 6 && result.Remaining.Length == 0 && result.Error is null;
});
Case("ipc_wait_for_quiet_waits_for_late_writes", () =>
{
    // Altium's generator writes libraries after its dialog closed; cleanup must see them.
    var output = Fresh("out");
    var started = DateTime.UtcNow;
    var writer = Task.Run(async () => { await Task.Delay(300); File.WriteAllText(Path.Combine(output, "LATE.PcbLib"), "late"); });
    var settle = IpcOutputCleanup.WaitForQuiet(output, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(10), () => false, 50);
    writer.Wait();
    var result = IpcOutputCleanup.CleanFailedRun(output, Libs(output, "LATE.PcbLib"), started);
    return settle.Settled && settle.WaitedMs >= 750 && result.Removed.Length == 1 && !File.Exists(Path.Combine(output, "LATE.PcbLib"));
});
Case("ipc_wait_for_quiet_waits_while_busy", () =>
{
    var output = Fresh("out");
    var clock = System.Diagnostics.Stopwatch.StartNew();
    var settle = IpcOutputCleanup.WaitForQuiet(output, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(10), () => clock.ElapsedMilliseconds < 600, 50);
    return settle.Settled && settle.WaitedMs >= 850;
});
Case("ipc_wait_for_quiet_gives_up_at_limit", () =>
{
    var output = Fresh("out");
    var settle = IpcOutputCleanup.WaitForQuiet(output, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(700), () => true, 50);
    return !settle.Settled && settle.WaitedMs >= 700 && settle.WaitedMs < 3000;
});
Case("ipc_own_assets_folder_removed_foreign_assets_kept", () =>
{
    var output = Fresh("out");
    var started = DateTime.UtcNow;
    var cache = Directory.CreateDirectory(Path.Combine(output, "SOIC8.assets", ".provider-cache", "observed")).FullName;
    File.WriteAllText(Path.Combine(cache, "x.json"), "{}");
    var other = Directory.CreateDirectory(Path.Combine(output, "Other.assets")).FullName;
    File.WriteAllText(Path.Combine(other, "keep.json"), "{}");
    var result = IpcOutputCleanup.CleanFailedRun(output, Libs(output, "SOIC8.PcbLib"), started);
    return !Directory.Exists(Path.Combine(output, "SOIC8.assets")) && File.Exists(Path.Combine(other, "keep.json"))
        && result.Remaining.SequenceEqual([other]) && result.Error is null;
});
Case("ipc_retry_precondition_satisfied_after_cleanup", () =>
{
    var output = Fresh("out");
    var started = DateTime.UtcNow;
    File.WriteAllText(Path.Combine(output, "partial.PcbLib"), "half");
    IpcOutputCleanup.CleanFailedRun(output, Libs(output, "partial.PcbLib"), started);
    var lease = new FakeLease();
    var start = IpcOutputCleanup.BeginRun(output, false, () => lease);   // the batch start check: directory must be empty
    return start.NonEmptyEntries is null && !lease.Disposed;
});
Case("ipc_foreign_entries_kept_and_listed", () =>
{
    // Written during the run by someone else: not a name the batch produces, so it stays.
    var output = Fresh("out");
    var started = DateTime.UtcNow;
    File.WriteAllText(Path.Combine(output, "SOIC8.PcbLib"), "lib");
    File.WriteAllText(Path.Combine(output, "notes.txt"), "user");
    File.WriteAllText(Path.Combine(output, "Unexpected.PcbLib"), "export");
    var folder = Directory.CreateDirectory(Path.Combine(output, "exports")).FullName;
    File.WriteAllText(Path.Combine(folder, "a.csv"), "x");
    var models = Directory.CreateDirectory(Path.Combine(output, "STEP Models")).FullName;
    File.WriteAllText(Path.Combine(models, "SOIC8.step"), "step");
    var oldModel = Path.Combine(models, "vendor.step");
    File.WriteAllText(oldModel, "vendor");
    File.SetLastWriteTimeUtc(oldModel, started.AddHours(-1));
    File.SetCreationTimeUtc(oldModel, started.AddHours(-1));
    var result = IpcOutputCleanup.CleanFailedRun(output, Libs(output, "SOIC8.PcbLib"), started);
    var left = Directory.EnumerateFileSystemEntries(output).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
    return left.SequenceEqual(["STEP Models", "Unexpected.PcbLib", "exports", "notes.txt"]) && File.Exists(oldModel)
        && !File.Exists(Path.Combine(models, "SOIC8.step")) && File.Exists(Path.Combine(folder, "a.csv"))
        && result.Remaining.Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(["Unexpected.PcbLib", "exports", "notes.txt", "vendor.step"])
        && result.Removed.Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(["SOIC8.PcbLib", "SOIC8.step"]);
});
Case("ipc_entries_older_than_run_kept", () =>
{
    var output = Fresh("out");
    File.WriteAllText(Path.Combine(output, "SOIC8.PcbLib"), "lib");
    File.WriteAllText(Path.Combine(output, "report.htm"), "report");
    var result = IpcOutputCleanup.CleanFailedRun(output, Libs(output, "SOIC8.PcbLib"), DateTime.UtcNow.AddHours(1));
    return result.Removed.Length == 0 && result.Remaining.Length == 2 && Directory.EnumerateFileSystemEntries(output).Count() == 2;
});
Case("ipc_missing_directory_is_noop", () =>
{
    var output = Path.Combine(Fresh("parent"), "never-created");
    var result = IpcOutputCleanup.CleanFailedRun(output, Libs(output, "SOIC8.PcbLib"), DateTime.UtcNow);
    return result.Removed.Length == 0 && result.Remaining.Length == 0 && result.Error is null && !Directory.Exists(output);
});
Case("ipc_links_kept_not_followed", () =>
{
    // Links named like batch output (top level and inside STEP Models) stay; targets keep content and attributes.
    var output = Fresh("out");
    var outside = Fresh("outside");
    var keep = Path.Combine(outside, "keep.txt");
    File.WriteAllText(keep, "keep");
    File.SetAttributes(keep, FileAttributes.ReadOnly);
    var started = DateTime.UtcNow;
    Link(Path.Combine(output, "SOIC8.PcbLib"), keep, directory: false);
    Link(Path.Combine(output, "report.htm"), Path.Combine(outside, "dangling.htm"), directory: false);
    var models = Directory.CreateDirectory(Path.Combine(output, "STEP Models")).FullName;
    Link(Path.Combine(models, "nested"), outside, directory: true);
    try
    {
        var result = IpcOutputCleanup.CleanFailedRun(output, Libs(output, "SOIC8.PcbLib"), started);
        return File.Exists(keep) && File.GetAttributes(keep).HasFlag(FileAttributes.ReadOnly)
            && File.Exists(Path.Combine(output, "SOIC8.PcbLib")) && Directory.Exists(Path.Combine(models, "nested"))
            && result.Remaining.Length == 3 && result.Removed.Length == 0;
    }
    finally { File.SetAttributes(keep, FileAttributes.Normal); }
});
Case("ipc_undeletable_entry_reported", () =>
{
    if (OperatingSystem.IsWindows())
        throw new SkipCase("the Windows lock case is a file Altium holds open; the Unix analogue is a read-only folder");
    var output = Fresh("out");
    var started = DateTime.UtcNow;
    var held = Directory.CreateDirectory(Path.Combine(output, "STEP Models")).FullName;
    File.WriteAllText(Path.Combine(held, "open.step"), "open");
    File.WriteAllText(Path.Combine(output, "free.PcbLib"), "free");
    File.SetUnixFileMode(held, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    try
    {
        var result = IpcOutputCleanup.CleanFailedRun(output, Libs(output, "free.PcbLib"), started);
        return result.Remaining.Any(path => path.EndsWith("open.step", StringComparison.Ordinal))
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
string Code(Action action) => ApiCode(action);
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
Case("bom_grouped_export_refused_clearly", () =>
{
    var grouped = """{"schema":"org.etch.bom","parts":[],"groups":[{"group_id":"g","quantity":2,"designators":["C1","C2"]}]}""";
    try { BomTableReader.Parse(grouped, ".json"); return false; }
    catch (ApiException error) { return error.Code == "BOM_JSON_UNSUPPORTED" && error.Message.Contains("grouped=false", StringComparison.Ordinal); }
});
Case("bom_empty_ungrouped_export_still_empty", () => BomTableReader.Parse("""{"schema":"org.etch.bom","parts":[],"groups":[]}""", ".json").Count <= 1);
Case("bom_invalid_json_refused", () => Code(() => BomTableReader.Parse("{\"schema\": ", ".json")) == "BOM_JSON_INVALID");
Case("bom_csv_unchanged", () =>
{
    var rows = BomTableReader.Parse("Quantity,Designator,Comment,Footprint,Fitted\r\n2,\"C1,C2\",\"100nF, \"\"X7R\"\"\",C0603,Yes\r\n", ".csv");
    return rows.Count == 2 && rows[1][1] == "C1,C2" && rows[1][2] == "100nF, \"X7R\"" && rows[1][4] == "Yes";
});
Case("bom_csv_unterminated_quote_refused", () => Code(() => BomTableReader.Parse("Designator\n\"C1", ".csv")) == "BOM_CSV_INVALID");
// --- BOM file hash (bom.export sha256 == bom.diff before_sha256/after_sha256 for the same file) ---
string BytesSha256(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
Case("bom_export_hash_equals_diff_before_hash", () =>
{
    // Written the way bom.export writes JSON (UTF-8 without BOM); export reports BomFileHash.Sha256, diff reads LoadJson.
    var path = Path.Combine(Fresh("bomhash"), "bom-a.json");
    File.WriteAllText(path, ExportJson, new System.Text.UTF8Encoding(false));
    var exported = BomFileHash.Sha256(path);
    var (root, diffBefore) = BomFileHash.LoadJson(path);
    return exported == diffBefore && exported == BytesSha256(path) && root.GetProperty("parts").GetArrayLength() == 2;
});
Case("bom_file_hash_covers_bom_bytes", () =>
{
    // A BOM-prefixed file still parses, and its hash stays the hash of the bytes on disk (BOM included).
    var path = Path.Combine(Fresh("bomhash"), "bom-b.json");
    File.WriteAllText(path, ExportJson, new System.Text.UTF8Encoding(true));
    var (root, sha) = BomFileHash.LoadJson(path);
    return sha == BytesSha256(path) && sha == BomFileHash.Sha256(path) && root.GetProperty("schema").GetString() == "org.etch.bom";
});
Case("bom_csv_export_hash_is_file_bytes", () =>
{
    var path = Path.Combine(Fresh("bomhash"), "bom.csv");
    File.WriteAllText(path, "Quantity,Designator,Comment,Footprint\r\n2,\"C1,C2\",100nF,C0603\r\n", new System.Text.UTF8Encoding(false));
    return BomFileHash.Sha256(path) == BytesSha256(path);
});

// CSTRSCH28 (ruling main 06:10): a project close/reopen reopens exactly the operator's open project documents.
Case("reopen_keeps_operator_project_documents_in_order", () =>
    ProjectReopenSet.DocumentsToReopen(
        [@"C:\p\B.SchDoc", @"C:\p\A.PcbDoc", @"C:\p\a.pcbdoc", @"C:\p\P.PrjPcb"],
        [@"C:\p\a.PcbDoc", @"C:\p\B.SchDoc", @"C:\p\P.PrjPcb"],
        [@"C:\p\A.PcbDoc", @"C:\p\B.SchDoc"], [@"C:\p\P.PrjPcb"])
    .SequenceEqual([@"C:\p\B.SchDoc", @"C:\p\A.PcbDoc"]));
Case("reopen_leaves_job_opened_documents_closed", () =>
    ProjectReopenSet.DocumentsToReopen([@"C:\p\A.PcbDoc", @"C:\p\B.SchDoc"], [@"C:\p\B.SchDoc"],
        [@"C:\p\A.PcbDoc", @"C:\p\B.SchDoc"], []).SequenceEqual([@"C:\p\B.SchDoc"]));
Case("reopen_skips_foreign_and_excluded_documents", () =>
    ProjectReopenSet.DocumentsToReopen([@"C:\q\Other.SchDoc", @"C:\p\Constraints.xml", @"C:\p\A.PcbDoc"],
        [@"C:\q\Other.SchDoc", @"C:\p\Constraints.xml", @"C:\p\A.PcbDoc"],
        [@"C:\p\A.PcbDoc", @"C:\p\Constraints.xml"], [@"C:\p\Constraints.xml"]).SequenceEqual([@"C:\p\A.PcbDoc"]));
// Ruling main 06:25: the project file is never in the reopen set (ResolveProject owns it), even when listed as
// open, at job start and among the project documents with nothing excluded.
Case("reopen_never_lists_the_project_file", () =>
    ProjectReopenSet.DocumentsToReopen([@"C:\p\P.PrjPcb", @"C:\p\A.SchDoc", @"C:\p\q.prjpcb"],
        [@"C:\p\P.PrjPcb", @"C:\p\A.SchDoc", @"C:\p\q.prjpcb"],
        [@"C:\p\A.SchDoc", @"C:\p\P.PrjPcb", @"C:\p\q.prjpcb"], []).SequenceEqual([@"C:\p\A.SchDoc"]));
Case("reopen_lists_documents_still_closed", () =>
    ProjectReopenSet.NotReopened([@"C:\p\B.SchDoc", @"C:\p\A.PcbDoc", @"C:\p\P.PrjPcb"], [@"c:\p\a.pcbdoc", @"C:\p\P.PrjPcb"])
        .SequenceEqual([@"C:\p\B.SchDoc"]));
// CSTRSCH30: reopened[] of a success reply lists the reopen set's documents open after the restore, in order.
Case("reopen_reports_reopened_documents_in_order", () =>
    ProjectReopenSet.Reopened([@"C:\p\B.SchDoc", @"C:\p\A.PcbDoc", @"C:\p\C.SchDoc"], [@"c:\p\a.pcbdoc", @"C:\p\B.SchDoc"])
        .SequenceEqual([@"C:\p\B.SchDoc", @"C:\p\A.PcbDoc"]));
// CSTRSCH30: pcb.constraints.schematic.plan diffs the managed rows against the desired set.
Case("schematic_plan_adds_missing_keeps_present_removes_undesired", () =>
{
    var steps = SchematicConstraintPlan.Diff(
        [new("GND", "width", "U1", true), new("VCC", "width", "U2", true)],
        [new("gnd", "Width"), new("NET3", "width")]);
    return steps.Select(step => step.Op + ":" + step.Net + ":" + step.UniqueId).SequenceEqual(["keep:GND:U1", "add:NET3:", "remove:VCC:U2"])
        && SchematicConstraintPlan.Writes(steps).Length == 2;
});
Case("schematic_plan_changes_stale_rows_and_drops_duplicates", () =>
    SchematicConstraintPlan.Diff([new("GND", "width", "U1", false), new("GND", "width", "U9", true)], [new("GND", "width"), new("GND", "WIDTH")])
        .Select(step => step.Op + ":" + step.UniqueId).SequenceEqual(["change:U1", "remove:U9"]));
Case("schematic_plan_attributes_compare_as_pairs", () =>
    SchematicConstraintPlan.SameAttributes("|A=1|B=2", "|B=2|A=1|") && !SchematicConstraintPlan.SameAttributes("|A=1", "|A=2"));
Case("schematic_plan_of_applied_state_is_empty", () =>
    SchematicConstraintPlan.Writes(SchematicConstraintPlan.Diff([new("GND", "width", "U1", true)], [new("GND", "width")])).Length == 0
    && SchematicConstraintPlan.Writes(SchematicConstraintPlan.Diff([], [])).Length == 0);
Case("schematic_plan_refuses_unknown_kind_and_empty_net", () =>
    SchematicConstraintPlan.InvalidDesired([new("GND", "clearance")]) == "SCHEMATIC_CONSTRAINT_KIND_UNSUPPORTED"
    && SchematicConstraintPlan.InvalidDesired([new(" ", "width")]) == "SCHEMATIC_CONSTRAINT_NET_REQUIRED"
    && SchematicConstraintPlan.InvalidDesired([new("GND", "width")]) is null);
Case("schematic_apply_if_hash_refuses_missing_and_stale", () =>
{
    var state = SchematicConstraintPlan.StateHash("AB12", null);
    return SchematicConstraintPlan.IfHashRefusal(null, state) == "IF_HASH_REQUIRED"
        && SchematicConstraintPlan.IfHashRefusal(SchematicConstraintPlan.StateHash("ab12", "cd"), state) == "SCHEMATIC_PLAN_STALE"
        && SchematicConstraintPlan.IfHashRefusal("sha256:" + state.ToUpperInvariant(), state) is null
        && state == SchematicConstraintPlan.StateHash("ab12", null) && state != SchematicConstraintPlan.StateHash("ab12", "cd");
});

Console.WriteLine(JsonSerializer.Serialize(new { passed, failed, skipped }));
return failed.Count == 0 ? 0 : 1;

internal sealed class SkipCase(string reason) : Exception(reason);

internal sealed class FakeLease : IDisposable
{
    internal bool Disposed { get; private set; }
    public void Dispose() => Disposed = true;
}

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
