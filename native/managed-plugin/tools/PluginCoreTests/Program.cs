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
// BATCH-FIX21B F29: bom.validate refuses a native BOM document (.BomDoc etc.) by extension before any Altium call.
Case("bom_native_bomdoc_refused_before_parse", () =>
{
    try { BomTableReader.RequireSupportedPath(@"C:\x\Board.BomDoc"); return false; }
    catch (ApiException error) { return error.HttpStatus == 422 && error.Code == "BOM_FORMAT_UNSUPPORTED" && error.Message.Contains("bom.export", StringComparison.Ordinal); }
});
Case("bom_supported_extensions_pass", () =>
{
    foreach (var path in new[] { "a.csv", "a.CSV", "a.json", "a.txt", "a", @"C:\dir.v2\bom" }) BomTableReader.RequireSupportedPath(path);
    return Code(() => BomTableReader.RequireSupportedPath("a.xlsx")) == "BOM_FORMAT_UNSUPPORTED";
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

// --- Build identity (WORKER-BUILD-SHA): the stamp BuildIdentity.targets writes reads back without git ---
Case("build_identity_reads_stamped_metadata", () =>
{
    var identity = BuildIdentity.Read(typeof(BuildIdentity).Assembly);
    return identity.commit == "0123456789abcdef0123456789abcdef01234567" && identity.dirty == true
        && identity.kind == "dev-reload" && identity.built_at == "2026-01-01T00:00:00Z"
        && !string.IsNullOrEmpty(identity.sdk) && identity.ref_packs is { } packs && packs.Contains("Microsoft.NETCore.App.Ref ", StringComparison.Ordinal);
});
Case("build_identity_unstamped_assembly_is_unknown", () =>
{
    var identity = BuildIdentity.Read(typeof(object).Assembly);
    return identity.commit is null && identity.dirty is null && identity.kind == "unknown";
});

// --- library.cmplib.create.apply publish protocol (CmpLibCreateCore): temp file, readback, atomic move, no overwrite ---
IReadOnlyList<CmpLibComponentSpec> CmpSpecs(params (string id, string name, string value)[] rows) =>
    rows.GroupBy(row => row.id).Select(g => new CmpLibComponentSpec(g.Key,
        g.Where(row => row.name.Length > 0).ToDictionary(row => row.name, row => row.value, StringComparer.OrdinalIgnoreCase))).ToList();
JsonElement CmpParams(string json) => JsonDocument.Parse(json).RootElement;
bool OnlyEntry(string dir, string name) => Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).SequenceEqual(new[] { name });
Case("cmplib_create_publishes_after_readback", () =>
{
    var output = Fresh("cmp");
    var specs = CmpSpecs(("R1K", "Value", "1k"));
    string? saved = null;
    var receipt = JsonSerializer.SerializeToElement(CmpLibCreateCore.Publish(output, "Parts.CmpLib", specs,
        temp => { saved = temp; File.WriteAllText(temp, "cmplib"); return true; }, temp => specs));
    var target = Path.Combine(output, "Parts.CmpLib");
    return saved is not null && Path.GetDirectoryName(saved) == output && saved.EndsWith(".CmpLib", StringComparison.Ordinal)
        && saved != target && OnlyEntry(output, "Parts.CmpLib") && File.ReadAllText(target) == "cmplib"
        && receipt.GetProperty("sha256").GetString() == Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(target))).ToLowerInvariant()
        && receipt.GetProperty("components").GetInt32() == 1 && receipt.GetProperty("readback").GetBoolean();
});
Case("cmplib_create_existing_target_refused_untouched", () =>
{
    var output = Fresh("cmp");
    var target = Path.Combine(output, "Parts.CmpLib");
    File.WriteAllText(target, "owner");
    var called = false;
    var code = ApiCode(() => CmpLibCreateCore.Publish(output, "parts.cmplib", CmpSpecs(), temp => { called = true; return true; }, temp => CmpSpecs()));
    return code == "OUTPUT_EXISTS" && !called && File.ReadAllText(target) == "owner" && OnlyEntry(output, "Parts.CmpLib");
});
Case("cmplib_create_readback_mismatch_deletes_temp", () =>
{
    var output = Fresh("cmp");
    var code = ApiCode(() => CmpLibCreateCore.Publish(output, "Parts.CmpLib", CmpSpecs(("R1K", "Value", "1k")),
        temp => { File.WriteAllText(temp, "x"); return true; }, temp => CmpSpecs(("R1K", "Value", "2k"))));
    return code == "LIBRARY_CMPLIB_READBACK_MISMATCH" && Directory.GetFileSystemEntries(output).Length == 0;
});
Case("cmplib_create_late_target_kept_not_replaced", () =>
{
    // A target that appears while the call runs is never replaced and never deleted.
    var output = Fresh("cmp");
    var target = Path.Combine(output, "Parts.CmpLib");
    var code = ApiCode(() => CmpLibCreateCore.Publish(output, "Parts.CmpLib", CmpSpecs(("A", "", "")),
        temp => { File.WriteAllText(temp, "x"); File.WriteAllText(target, "late"); return true; }, temp => CmpSpecs(("A", "", ""))));
    return code == "OUTPUT_EXISTS" && OnlyEntry(output, "Parts.CmpLib") && File.ReadAllText(target) == "late";
});
Case("cmplib_create_save_false_deletes_temp", () =>
{
    var output = Fresh("cmp");
    var code = ApiCode(() => CmpLibCreateCore.Publish(output, "Parts.CmpLib", CmpSpecs(),
        temp => { File.WriteAllText(temp, "partial"); return false; }, temp => CmpSpecs()));
    return code == "LIBRARY_CMPLIB_SAVE_FAILED" && Directory.GetFileSystemEntries(output).Length == 0;
});
Case("cmplib_create_save_throw_deletes_temp", () =>
{
    var output = Fresh("cmp");
    var code = ApiCode(() => CmpLibCreateCore.Publish(output, "Parts.CmpLib", CmpSpecs(),
        temp => { File.WriteAllText(temp, "partial"); throw new InvalidOperationException("com"); }, temp => CmpSpecs()));
    return code == "LIBRARY_CMPLIB_SAVE_FAILED" && Directory.GetFileSystemEntries(output).Length == 0;
});
Case("cmplib_create_save_true_without_file_fails", () =>
{
    var output = Fresh("cmp");
    var code = ApiCode(() => CmpLibCreateCore.Publish(output, "Parts.CmpLib", CmpSpecs(), temp => true, temp => CmpSpecs()));
    return code == "LIBRARY_CMPLIB_SAVE_NO_FILE" && Directory.GetFileSystemEntries(output).Length == 0;
});
Case("cmplib_create_save_false_fails", () =>
{
    var output = Fresh("cmp");
    var seen = "";
    var code = ApiCode(() => CmpLibCreateCore.Publish(output, "Parts.CmpLib", CmpSpecs(), temp => { seen = temp; return false; }, temp => CmpSpecs()));
    var name = Path.GetFileName(seen);
    return code == "LIBRARY_CMPLIB_SAVE_FAILED" && Directory.GetFileSystemEntries(output).Length == 0
        && name.StartsWith("etchtmp", StringComparison.Ordinal) && name.Count(c => c == '.') == 1;
});
Case("cmplib_create_save_failed_names_the_stage", () =>
{
    var output = Fresh("cmp");
    ApiException? thrown = null;
    try
    {
        CmpLibCreateCore.Publish(output, "Parts.CmpLib", CmpSpecs(("A", "Value", "1")),
            (temp, stage) => { stage.SetSource = "created"; stage.Enter("set component set"); throw new InvalidOperationException("Access violation"); },
            temp => CmpSpecs());
    }
    catch (ApiException error) { thrown = error; }
    var details = thrown is null ? default : JsonSerializer.SerializeToElement(thrown.Details);
    var falseStage = "";
    try { CmpLibCreateCore.Publish(output, "Parts.CmpLib", CmpSpecs(), (temp, stage) => { stage.Enter("save"); return false; }, temp => CmpSpecs()); }
    catch (ApiException error) { falseStage = JsonSerializer.SerializeToElement(error.Details).GetProperty("stage").GetString() ?? ""; }
    return thrown?.Code == "LIBRARY_CMPLIB_SAVE_FAILED" && thrown.Message.Contains("stage set component set", StringComparison.Ordinal)
        && thrown.Message.Contains("Access violation", StringComparison.Ordinal)
        && details.GetProperty("stage").GetString() == "set component set" && details.GetProperty("set_source").GetString() == "created"
        && falseStage == "save"
        && Directory.GetFileSystemEntries(output).Length == 0;
});
Case("cmplib_create_save_plan_reads_only", () =>
{
    // CMPLIB-CODEONLY: apply refuses with LIBRARY_CMPLIB_SAVE_UNAVAILABLE; details carry the validated plan, no write.
    var output = Fresh("cmp");
    File.WriteAllText(Path.Combine(output, "Old.CmpLib"), "owner");
    var specs = CmpSpecs(("R1K", "Value", "1k"), ("R1K", "Tolerance", "1%"), ("C1", "", ""));
    var fresh = JsonSerializer.SerializeToElement(CmpLibCreateCore.SavePlan(output, "New.CmpLib", specs));
    var existing = JsonSerializer.SerializeToElement(CmpLibCreateCore.SavePlan(output, "Old.CmpLib", specs)).GetProperty("plan");
    var missing = JsonSerializer.SerializeToElement(CmpLibCreateCore.SavePlan(Path.Combine(output, "gone"), "New.CmpLib", specs)).GetProperty("plan");
    var plan = fresh.GetProperty("plan");
    var components = plan.GetProperty("components");
    return fresh.GetProperty("reason").GetString() == "workspace_connection_required"
        && plan.GetProperty("target").GetString() == Path.Combine(output, "New.CmpLib") && plan.GetProperty("name").GetString() == "New.CmpLib"
        && plan.GetProperty("out_dir_exists").GetBoolean() && !plan.GetProperty("target_exists").GetBoolean()
        && components.GetArrayLength() == 2 && components[0].GetProperty("id").GetString() == "R1K" && components[0].GetProperty("parameters").GetInt32() == 2
        && components[1].GetProperty("parameters").GetInt32() == 0
        && existing.GetProperty("target_exists").GetBoolean() && !missing.GetProperty("out_dir_exists").GetBoolean()
        && OnlyEntry(output, "Old.CmpLib") && File.ReadAllText(Path.Combine(output, "Old.CmpLib")) == "owner";
});
Case("cmplib_create_load_failed_deletes_temp", () =>
{
    var output = Fresh("cmp");
    var code = ApiCode(() => CmpLibCreateCore.Publish(output, "Parts.CmpLib", CmpSpecs(),
        temp => { File.WriteAllText(temp, "x"); return true; }, temp => null));
    return code == "LIBRARY_CMPLIB_LOAD_FAILED" && Directory.GetFileSystemEntries(output).Length == 0;
});
Case("cmplib_create_missing_out_dir_refused", () =>
    ApiCode(() => CmpLibCreateCore.Publish(Path.Combine(Fresh("cmp"), "absent"), "Parts.CmpLib", CmpSpecs(), temp => true, temp => CmpSpecs()))
        == "LIBRARY_CMPLIB_FILE_REQUIRED");
Case("cmplib_create_if_absent_only_true", () =>
    ApiCode(() => CmpLibCreateCore.RequireIfAbsent(CmpParams("{\"if_absent\":false}"))) == "LIBRARY_CMPLIB_FILE_REQUIRED"
    && ApiCode(() => CmpLibCreateCore.RequireIfAbsent(CmpParams("{\"if_absent\":\"yes\"}"))) == "LIBRARY_CMPLIB_FILE_REQUIRED"
    && ApiCode(() => CmpLibCreateCore.RequireIfAbsent(CmpParams("{\"if_absent\":true}"))) == "none"
    && ApiCode(() => CmpLibCreateCore.RequireIfAbsent(CmpParams("{}"))) == "none");
Case("cmplib_create_name_must_be_plain_cmplib", () =>
    new[] { "Parts.SchLib", "..\\Parts.CmpLib", "sub/Parts.CmpLib", ".CmpLib", "C:Parts.CmpLib", " Parts.CmpLib", "" }
        .All(name => ApiCode(() => CmpLibCreateCore.ValidateName(name)) == "LIBRARY_CMPLIB_FILE_REQUIRED")
    && CmpLibCreateCore.ValidateName("Parts.cmplib") == "Parts.cmplib");
Case("cmplib_create_components_validated", () =>
{
    string Parse(string json) => ApiCode(() => CmpLibCreateCore.ParseComponents(CmpParams(json)));
    var many = "{\"components\":[" + string.Join(",", Enumerable.Range(0, CmpLibCreateCore.MaxComponents + 1).Select(i => $"{{\"id\":\"C{i}\"}}")) + "]}";
    var ok = CmpLibCreateCore.ParseComponents(CmpParams("{\"components\":[{\"id\":\"A\",\"parameters\":{\"Value\":\"1k\"}},{\"id\":\"B\"}]}"));
    return Parse("{\"components\":{}}") == "LIBRARY_CMPLIB_FILE_REQUIRED"
        && Parse("{\"components\":[{\"id\":\"A\"},{\"id\":\"a\"}]}") == "LIBRARY_CMPLIB_FILE_REQUIRED"
        && Parse("{\"components\":[{\"id\":\"\"}]}") == "LIBRARY_CMPLIB_FILE_REQUIRED"
        && Parse("{\"components\":[{\"id\":\"A\",\"parameters\":{\"V\":1}}]}") == "LIBRARY_CMPLIB_FILE_REQUIRED"
        && Parse("{\"components\":[{\"id\":\"A\",\"models\":[]}]}") == "UNKNOWN_FIELD"
        && Parse(many) == "LIBRARY_CMPLIB_FILE_REQUIRED"
        && CmpLibCreateCore.ParseComponents(CmpParams("{}")).Count == 0
        && ok.Count == 2 && ok[0].Parameters["value"] == "1k" && ok[1].Parameters.Count == 0;
});
Case("cmplib_create_readback_compare_rules", () =>
{
    var requested = CmpSpecs(("A", "Value", "1k"), ("B", "", ""));
    return CmpLibCreateCore.Difference(requested, CmpSpecs(("B", "Value", ""), ("A", "Value", "1k"))) is null
        && CmpLibCreateCore.Difference(requested, CmpSpecs(("B", "Value", "9"), ("A", "Value", "1k"))) is not null
        && CmpLibCreateCore.Difference(requested, CmpSpecs(("A", "Value", "1k"))) is not null
        && CmpLibCreateCore.Difference(requested, CmpSpecs(("A", "", ""), ("B", "", ""))) is not null
        && CmpLibCreateCore.Difference(requested, CmpSpecs(("A", "Value", "1k"), ("C", "", ""))) is not null;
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
// RULES-LAYERWIDTH: pcb.rules.apply width properties.layers (Altium-free plan core).
JsonElement WidthProps(string json) => JsonDocument.Parse(json).RootElement.Clone();
RuleLayerWidthPlan.Target? WidthLookup(string name) => name.ToUpperInvariant() switch
{
    "TOPLAYER" or "1_TOP" => new(1, "1_Top", "signal"),
    "MIDLAYER4" or "5_INT4_(SIGN)" => new(0x1000005, "5_Int4_(sign)", "signal"),
    "GND_PLANE" => new(0x1000040, "GND_Plane", "plane"),
    _ => null,
};
string[] WidthSignals = ["1_Top", "5_Int4_(sign)"];
Case("rule_layer_width_parses_unit_strings_and_absent_layers", () =>
{
    var entries = RuleLayerWidthPlan.Parse(WidthProps("""{"min_nm": 100000, "layers": [{"layer": "MIDLAYER4", "max": "0.2mm"}, {"layer": "TopLayer", "min": "4mil", "preferred": "0.15mm", "max": "0.3mm"}]}"""));
    return entries.Length == 2 && entries[0].MaxNm == 200_000 && entries[0].MinNm is null && entries[0].PreferredNm is null
        && entries[1].MinNm == 101_600 && entries[1].PreferredNm == 150_000
        && RuleLayerWidthPlan.Parse(WidthProps("""{"min_nm": 100000}""")).Length == 0;
});
Case("rule_layer_width_refuses_bare_number", () =>
    ApiCode(() => RuleLayerWidthPlan.Parse(WidthProps("""{"layers": [{"layer": "MIDLAYER4", "max": 0.2}]}"""))) == "BARE_LENGTH");
Case("rule_layer_width_refuses_empty_or_valueless_layers", () =>
    ApiCode(() => RuleLayerWidthPlan.Parse(WidthProps("""{"layers": []}"""))) == "WIDTH_LAYERS_INVALID"
    && ApiCode(() => RuleLayerWidthPlan.Parse(WidthProps("""{"layers": [{"layer": "MIDLAYER4"}]}"""))) == "WIDTH_LAYERS_INVALID"
    && ApiCode(() => RuleLayerWidthPlan.Parse(WidthProps("""{"layers": [{"max": "1mm"}]}"""))) == "WIDTH_LAYERS_INVALID"
    && ApiCode(() => RuleLayerWidthPlan.Parse(WidthProps("""{"layers": "MIDLAYER4"}"""))) == "WIDTH_LAYERS_INVALID");
Case("rule_layer_width_resolves_and_refuses_duplicate_plane_unknown", () =>
{
    var ok = RuleLayerWidthPlan.Resolve(RuleLayerWidthPlan.Parse(WidthProps("""{"layers": [{"layer": "MIDLAYER4", "max": "0.2mm"}, {"layer": "TOPLAYER", "min": "0.1mm"}]}""")), WidthLookup, name => "no " + name, WidthSignals);
    return ok.Length == 2 && ok[0].Target.LayerId == 0x1000005 && ok[1].Target.LayerId == 1
        && ApiCode(() => RuleLayerWidthPlan.Resolve(RuleLayerWidthPlan.Parse(WidthProps("""{"layers": [{"layer": "MIDLAYER4", "max": "0.2mm"}, {"layer": "5_Int4_(sign)", "min": "0.1mm"}]}""")), WidthLookup, name => "no " + name, WidthSignals)) == "DUPLICATE_LAYER"
        && ApiCode(() => RuleLayerWidthPlan.Resolve(RuleLayerWidthPlan.Parse(WidthProps("""{"layers": [{"layer": "GND_Plane", "max": "0.2mm"}]}""")), WidthLookup, name => "no " + name, WidthSignals)) == "WIDTH_LAYER_NOT_SIGNAL"
        && ApiCode(() => RuleLayerWidthPlan.Resolve(RuleLayerWidthPlan.Parse(WidthProps("""{"layers": [{"layer": "MIDLAYER9", "max": "0.2mm"}]}""")), WidthLookup, name => "no " + name, WidthSignals)) == "PCB_LAYER_NOT_FOUND";
});
Case("rule_layer_width_merge_keeps_absent_values_and_checks_order", () =>
{
    var entry = RuleLayerWidthPlan.Parse(WidthProps("""{"layers": [{"layer": "MIDLAYER4", "max": "0.2mm"}]}"""))[0];
    var merged = RuleLayerWidthPlan.Merge(entry, 100_000, 150_000, 300_000);
    return merged == (100_000L, 150_000L, 200_000L)
        && ApiCode(() => RuleLayerWidthPlan.CheckOrder("MIDLAYER4", 300_000, 150_000, 200_000)) == "RULE_VALUE_OUT_OF_RANGE"
        && ApiCode(() => RuleLayerWidthPlan.CheckOrder("MIDLAYER4", merged.Min, merged.Preferred, merged.Max)) == "none"
        && ApiCode(() => RuleLayerWidthPlan.Parse(WidthProps("""{"layers": [{"layer": "MIDLAYER4", "min": "-1mm"}]}"""))) == "RULE_VALUE_OUT_OF_RANGE";
});
Case("rule_layer_width_readback_tolerance_is_10nm", () =>
    RuleLayerWidthPlan.Same((100_000, 150_000, 200_000), (100_010, 149_990, 200_000))
    && !RuleLayerWidthPlan.Same((100_000, 150_000, 200_000), (100_000, 150_000, 200_011)));
Case("schematic_apply_if_hash_refuses_missing_and_stale", () =>
{
    var state = SchematicConstraintPlan.StateHash("AB12", null);
    return SchematicConstraintPlan.IfHashRefusal(null, state) == "IF_HASH_REQUIRED"
        && SchematicConstraintPlan.IfHashRefusal(SchematicConstraintPlan.StateHash("ab12", "cd"), state) == "SCHEMATIC_PLAN_STALE"
        && SchematicConstraintPlan.IfHashRefusal("sha256:" + state.ToUpperInvariant(), state) is null
        && state == SchematicConstraintPlan.StateHash("ab12", null) && state != SchematicConstraintPlan.StateHash("ab12", "cd");
});

// --- Schematic content hash (SAVE-HASH): two saves of the same op differ only in volatile ids; the content hash
// masks exactly those (CFB container CLSID, document UniqueID, PinUniqueId parameter UniqueIDs) and nothing else ---
byte[] SchRecord(string text)
{
    var body = System.Text.Encoding.ASCII.GetBytes(text + "\0");
    return new byte[] { (byte)body.Length, (byte)(body.Length >> 8), (byte)(body.Length >> 16), 0 }.Concat(body).ToArray();
}
byte[] SchFileHeader(string docUid, string pinUid, string commentUid, string text)
{
    var records = new List<byte[]>
    {
        SchRecord("|HEADER=Protel for Windows - Schematic Capture Binary File Version 5.0|Weight=4|MinorVersion=13|UniqueID=" + docUid),
        SchRecord("|RECORD=1|LibReference=R|UniqueID=KEEPKEEP"),
        SchRecord("|RECORD=2|OwnerIndex=1|Name=1|UniqueID=PINPINPN"),
        SchRecord("|RECORD=41|OwnerIndex=2|Text=MPJHJMOA|Name=PinUniqueId|UniqueID=" + pinUid),
        SchRecord("|RECORD=41|OwnerIndex=1|Text=" + text + "|Name=Comment|UniqueID=" + commentUid),
    };
    for (var i = 0; records.Sum(r => r.Length) < 5000; i++) records.Add(SchRecord("|RECORD=4|Text=filler" + i + "|Location.X=" + i));
    return records.SelectMany(r => r).ToArray();
}
// Minimal CFB v3 writer: one FAT sector, a root with streams sorted as a right-sibling chain, small streams in the mini stream.
byte[] Cfb(byte[] clsid, params (string Name, byte[] Data)[] streams)
{
    const int S = 512, M = 64; const uint End = 0xFFFFFFFE, Free = 0xFFFFFFFF, FatSect = 0xFFFFFFFD;
    int Secs(int n, int size) => (n + size - 1) / size;
    var small = streams.Where(s => s.Data.Length < 4096).ToArray();
    var miniData = small.SelectMany(s => s.Data.Concat(new byte[Secs(s.Data.Length, M) * M - s.Data.Length])).ToArray();
    var miniFat = new List<uint>(); var miniStart = new Dictionary<string, int>();
    foreach (var s in small) { var n = Secs(s.Data.Length, M); miniStart[s.Name] = miniFat.Count; for (var i = 0; i < n; i++) miniFat.Add(i == n - 1 ? End : (uint)(miniFat.Count + 1)); }
    var dirSecs = Secs((streams.Length + 1) * 128, S); var miniFatSecs = Secs(miniFat.Count * 4, S); var miniSecs = Secs(miniData.Length, S);
    var fat = new List<uint> { FatSect }; var sectors = new List<byte[]> { new byte[S] };
    int Chain(byte[] data, int count)
    {
        if (count == 0) return unchecked((int)End);
        var first = fat.Count;
        for (var i = 0; i < count; i++)
        {
            fat.Add(i == count - 1 ? End : (uint)(fat.Count + 1));
            var sector = new byte[S]; Array.Copy(data, i * S, sector, 0, Math.Min(S, data.Length - i * S)); sectors.Add(sector);
        }
        return first;
    }
    var dirFirst = fat.Count; for (var i = 0; i < dirSecs; i++) { fat.Add(i == dirSecs - 1 ? End : (uint)(fat.Count + 1)); sectors.Add(new byte[S]); }
    var miniFatBytes = miniFat.SelectMany(BitConverter.GetBytes).ToArray();
    var miniFatFirst = Chain(miniFatBytes, miniFatSecs); var miniFirst = Chain(miniData, miniSecs);
    var bigStart = streams.Where(s => s.Data.Length >= 4096).ToDictionary(s => s.Name, s => Chain(s.Data, Secs(s.Data.Length, S)));
    var dir = new byte[dirSecs * S];
    for (var i = 0; i < dirSecs * S / 128; i++) { BitConverter.GetBytes(Free).CopyTo(dir, i * 128 + 0x44); BitConverter.GetBytes(Free).CopyTo(dir, i * 128 + 0x48); BitConverter.GetBytes(Free).CopyTo(dir, i * 128 + 0x4C); }
    void Entry(int index, string name, byte type, uint right, uint child, byte[]? id, int start, int size)
    {
        var o = index * 128; var n = System.Text.Encoding.Unicode.GetBytes(name + "\0"); n.CopyTo(dir, o);
        BitConverter.GetBytes((ushort)n.Length).CopyTo(dir, o + 0x40); dir[o + 0x42] = type; dir[o + 0x43] = 1;
        BitConverter.GetBytes(right).CopyTo(dir, o + 0x48); BitConverter.GetBytes(child).CopyTo(dir, o + 0x4C);
        id?.CopyTo(dir, o + 0x50); BitConverter.GetBytes(start).CopyTo(dir, o + 0x74); BitConverter.GetBytes(size).CopyTo(dir, o + 0x78);
    }
    Entry(0, "Root Entry", 5, Free, streams.Length > 0 ? 1u : Free, clsid, miniFirst, miniData.Length);
    for (var i = 0; i < streams.Length; i++)
    {
        var s = streams[i];
        Entry(i + 1, s.Name, 2, i + 1 < streams.Length ? (uint)(i + 2) : Free, Free, null,
            s.Data.Length < 4096 ? miniStart[s.Name] : bigStart[s.Name], s.Data.Length);
    }
    for (var i = 0; i < dirSecs; i++) Array.Copy(dir, i * S, sectors[dirFirst + i], 0, S);
    if (fat.Count > S / 4) throw new InvalidOperationException("test CFB writer: one FAT sector only");
    var fatSector = Enumerable.Range(0, S / 4).SelectMany(i => BitConverter.GetBytes(i < fat.Count ? fat[i] : Free)).ToArray(); sectors[0] = fatSector;
    var header = new byte[S];
    new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(header, 0);
    BitConverter.GetBytes((ushort)0x3E).CopyTo(header, 0x18); BitConverter.GetBytes((ushort)3).CopyTo(header, 0x1A);
    BitConverter.GetBytes((ushort)0xFFFE).CopyTo(header, 0x1C); BitConverter.GetBytes((ushort)9).CopyTo(header, 0x1E); BitConverter.GetBytes((ushort)6).CopyTo(header, 0x20);
    BitConverter.GetBytes(1).CopyTo(header, 0x2C); BitConverter.GetBytes(dirFirst).CopyTo(header, 0x30); BitConverter.GetBytes(4096).CopyTo(header, 0x38);
    BitConverter.GetBytes(miniFatFirst).CopyTo(header, 0x3C); BitConverter.GetBytes(miniFatSecs).CopyTo(header, 0x40);
    BitConverter.GetBytes(End).CopyTo(header, 0x44); BitConverter.GetBytes(0).CopyTo(header, 0x48);
    for (var i = 0; i < 109; i++) BitConverter.GetBytes(i == 0 ? 0u : Free).CopyTo(header, 0x4C + i * 4);
    return header.Concat(sectors.SelectMany(s => s)).ToArray();
}
string SchDoc(string dir, string name, byte clsidByte, string docUid, string pinUid, string commentUid = "CMTCMTCM", string text = "10k", byte storage = 1)
{
    var path = Path.Combine(dir, name);
    File.WriteAllBytes(path, Cfb(Enumerable.Repeat(clsidByte, 16).ToArray(),
        ("Additional", SchRecord("|HEADER=Protel for Windows - Schematic Capture Binary File Version 5.0|Weight=0")),
        ("FileHeader", SchFileHeader(docUid, pinUid, commentUid, text)), ("Storage", new byte[] { storage, 2, 3 })));
    return path;
}
Case("schdoc_content_hash_equal_across_volatile_ids", () =>
{
    var dir = Fresh("content-hash");
    var a = SchDoc(dir, "A.SchDoc", 0x11, "IXPFNXAT", "PQIHLMNH");
    var b = SchDoc(dir, "B.SchDoc", 0x22, "QWERTYUI", "ZXCVBNMA");
    return BomFileHash.Sha256(a) != BomFileHash.Sha256(b)
        && SchDocContentHash.Sha256(a) == SchDocContentHash.Sha256(b)
        && SchDocContentHash.Sha256(a).Length == 64 && SchDocContentHash.Sha256(a) == SchDocContentHash.Sha256(a).ToLowerInvariant();
});
Case("schdoc_content_hash_sees_real_changes", () =>
{
    var dir = Fresh("content-hash");
    var a = SchDocContentHash.Sha256(SchDoc(dir, "A.SchDoc", 0x11, "IXPFNXAT", "PQIHLMNH"));
    var text = SchDocContentHash.Sha256(SchDoc(dir, "T.SchDoc", 0x11, "IXPFNXAT", "PQIHLMNH", text: "22k"));
    var otherUid = SchDocContentHash.Sha256(SchDoc(dir, "U.SchDoc", 0x11, "IXPFNXAT", "PQIHLMNH", commentUid: "OTHEROTH"));
    var mini = SchDocContentHash.Sha256(SchDoc(dir, "M.SchDoc", 0x11, "IXPFNXAT", "PQIHLMNH", storage: 9));
    return new[] { a, text, otherUid, mini }.Distinct().Count() == 4;
});
Case("schdoc_content_hash_not_cfb_is_null", () =>
{
    var path = Path.Combine(Fresh("content-hash"), "x.SchDoc");
    File.WriteAllText(path, "not a compound file");
    return SchDocContentHash.TrySha256(path) is null && SchDocContentHash.TrySha256(path + ".missing") is null;
});

// HARNESS-TYPE-LOC1: harness-connector type label placement (Altium-free plan core).
Case("harness_type_label_default_sits_above_top_left_with_autoposition", () =>
    HarnessTypeLabelPlan.Resolve(30_000_000, 60_000_000, null, null) == new HarnessTypeLabelPlan.Placement(30_000_000, 60_000_000 + HarnessTypeLabelPlan.DefaultGapInternal, true, "default"));
// HARNESS-GAP1: 100 mil, the offset native AD26 example sheets use (HARNESS-TYPE-LIVE1).
Case("harness_type_label_default_gap_is_100_mil", () =>
    HarnessTypeLabelPlan.DefaultGapInternal == 1_000_000
    && HarnessTypeLabelPlan.Resolve(30_000_000, 60_000_000, null, null).Y == 61_000_000);
Case("harness_type_label_explicit_ir_location_wins", () =>
    HarnessTypeLabelPlan.Resolve(30_000_000, 60_000_000, (1_000_000, 2_000_000), new(0, 0, 5, 5, true)) == new HarnessTypeLabelPlan.Placement(1_000_000, 2_000_000, false, "ir"));
Case("harness_type_label_update_keeps_offset_and_autoposition", () =>
    HarnessTypeLabelPlan.Resolve(31_000_000, 59_000_000, null, new(30_000_000, 60_000_000, 30_500_000, 60_200_000, false)) == new HarnessTypeLabelPlan.Placement(31_500_000, 59_200_000, false, "kept")
    && HarnessTypeLabelPlan.Resolve(30_000_000, 60_000_000, null, new(30_000_000, 60_000_000, 30_000_000, 60_100_000, true)).Source == "kept");
Case("harness_type_label_update_repairs_factory_origin_label", () =>
    HarnessTypeLabelPlan.Resolve(30_000_000, 60_000_000, null, new(30_000_000, 60_000_000, 0, 0, true)).Source == "default"
    && HarnessTypeLabelPlan.Resolve(0, 0, null, new(0, 0, 0, 0, false)).Source == "kept");
Case("harness_type_label_with_location_adds_only_missing_at", () =>
{
    var added = HarnessTypeLabelPlan.WithLocation(JsonDocument.Parse("""{"name": "I2C", "entries": []}""").RootElement, 7, 8);
    return added.GetProperty("at_internal")[0].GetInt32() == 7 && added.GetProperty("at_internal")[1].GetInt32() == 8 && added.GetProperty("name").GetString() == "I2C";
});

// --- layer-count change, one rule set for design.pcb.apply + pcb.stackup.apply (STACKUP-INIT1B) ---
const int StTop = 1, StBottom = 32, StMid1 = 2, StPlane1 = 39, StPlane2 = 40, StOverlay = 33;
bool StCopper(int id) => id is >= 1 and <= 32 or >= 39 and <= 54;
string? StKind(int id) => id switch { 1 => "eV6_TopLayer", 32 => "eV6_BottomLayer", 33 => "eV6_TopOverlay", >= 2 and <= 31 => $"eV6_MidLayer{id - 1}", >= 39 and <= 54 => $"eV6_InternalPlane{id - 38}", _ => null };
StackupTopologyPlan.NativeLayer[] TwoLayer() => [new(StTop, "Top Layer"), new(StBottom, "Bottom Layer")];
StackupTopologyPlan.Result StPlan(StackupTopologyPlan.NativeLayer[] native, int[] desired, params int[] used)
    => StackupTopologyPlan.Plan(native, desired, StTop, StBottom, id => used.Contains(id) ? ["track:t1"] : []);
int[] StResolve(StackupTopologyPlan.NativeLayer[] native, params StackupTopologyPlan.DesiredLayer[] rows)
    => StackupTopologyPlan.Resolve(rows, native, StCopper, StKind);
Case("stackup_topology_two_to_four_on_copper_free_inner", () =>
{
    var ids = StResolve(TwoLayer(), new(null, "Top Layer"), new(StPlane1, "GND1"), new(StPlane2, "GND2"), new(null, "Bottom Layer"));
    var plan = StPlan(TwoLayer(), ids, StTop, StBottom);
    return ids.SequenceEqual(new[] { StTop, StPlane1, StPlane2, StBottom }) && plan.Remove.Length == 0 && plan.Insert.SequenceEqual(new[] { StPlane1, StPlane2 });
});
Case("stackup_topology_removes_unused_mid_layer", () =>
{
    var plan = StPlan([new(StTop, "Top Layer"), new(StMid1, "Mid1"), new(StPlane1, "GND"), new(StBottom, "Bottom Layer")], [StTop, StPlane1, StBottom], StTop, StBottom);
    return plan.Remove.SequenceEqual(new[] { StMid1 }) && plan.Insert.Length == 0;
});
Case("stackup_topology_refuses_removing_used_layer", () =>
{
    try { StPlan([new(StTop, "Top Layer"), new(StMid1, "Mid1"), new(StBottom, "Bottom Layer")], [StTop, StBottom], StMid1); return false; }
    catch (ApiException error)
    {
        var details = JsonSerializer.SerializeToElement(error.Details);
        return error.Code == "LAYER_IN_USE" && error.HttpStatus == 409 && details.GetProperty("name").GetString() == "Mid1" && details.GetProperty("layer_id").GetInt32() == StMid1;
    }
});
// STACK-APPLY3 (H215): an internal plane is in use only through real objects; Altium's derived split plane is not one.
Case("stackup_topology_unused_plane_with_only_its_derived_split_plane_is_removable", () =>
{
    var users = StackupTopologyPlan.Users([new("split-plane", "sp1")]);
    var plan = StackupTopologyPlan.Plan([new(StTop, "Top Layer"), new(StPlane1, "GND"), new(StBottom, "Bottom Layer")], [StTop, StBottom], StTop, StBottom,
        id => id == StPlane1 ? users : []);
    return users.Length == 0 && plan.Remove.SequenceEqual(new[] { StPlane1 });
});
// STACK-APPLY6 (H215): the split plane's own fill (Altium's "Polygon Track" pullback border along the board outline and
// its "Polygon Region", InPolygon, no UniqueId; probed on par5) is derived, not a user; a real track beside it still is.
Case("stackup_topology_split_plane_fill_is_not_a_user", () =>
{
    var users = StackupTopologyPlan.Users([new("split-plane", ""), new("track", "", true), new("track", "", true), new("region", "", true)]);
    var plan = StackupTopologyPlan.Plan([new(StTop, "Top Layer"), new(StPlane1, "GND"), new(StBottom, "Bottom Layer")], [StTop, StBottom], StTop, StBottom,
        id => id == StPlane1 ? users : []);
    return users.Length == 0 && plan.Remove.SequenceEqual(new[] { StPlane1 });
});
// STACK-REFUSE1 (ruling main 14:46): plane-layer removal does not survive save + reopen live, so apply refuses it.
Case("stackup_topology_refuses_removing_a_plane_layer", () =>
{
    try { StackupTopologyPlan.Plan([new(StTop, "Top Layer"), new(StPlane1, "GND"), new(StBottom, "Bottom Layer")], [StTop, StBottom], StTop, StBottom, id => [], id => id is >= 39 and <= 54); return false; }
    catch (ApiException error)
    {
        var details = JsonSerializer.SerializeToElement(error.Details);
        return error.Code == "LAYER_REMOVE_PLANE_UNSUPPORTED" && error.HttpStatus == 409 && details.GetProperty("layer_id").GetInt32() == StPlane1
            && error.Message == StackupTopologyPlan.PlaneUnsupportedMessage("GND", StPlane1);
    }
});
Case("stackup_topology_plane_predicate_keeps_mid_layer_removal", () =>
    StackupTopologyPlan.Plan([new(StTop, "Top Layer"), new(StMid1, "Mid1"), new(StBottom, "Bottom Layer")], [StTop, StBottom], StTop, StBottom, id => [], id => id is >= 39 and <= 54)
        .Remove.SequenceEqual(new[] { StMid1 }));
Case("stackup_topology_real_object_beside_plane_fill_is_a_user", () =>
    StackupTopologyPlan.Users([new("region", "", true), new("track", "t1"), new("track", "", true)]).SequenceEqual(new[] { "track:t1" }));
// STACK-APPLY8 (ruling main 14:01): a plane removal deletes its own split planes and warns about the nets whose
// vias/pads lose their plane connection (by net only, no object on the layer, so not a blocker).
Case("stackup_plane_removal_counts_plane_connections_per_split_plane_net", () =>
{
    var removal = StackupTopologyPlan.Removal(["VCC", "GND"], [new("via", "GND"), new("via", "gnd"), new("pad", "GND"), new("via", "SIG"), new("pad", "VCC")]);
    return removal.SplitPlaneNets.SequenceEqual(new[] { "GND", "VCC" })
        && removal.Connections.SequenceEqual(new[] { ("GND", 2, 1), ("VCC", 0, 1) })
        && StackupTopologyPlan.DropsConnectionsMessage("GND", 39, removal.Connections)
            == "Removing layer GND (layer_id 39) drops the plane connection of 2 net(s): GND (2 via(s), 1 pad(s)), VCC (0 via(s), 1 pad(s)).";
});
Case("stackup_plane_removal_without_ties_has_no_connections", () =>
{
    var removal = StackupTopologyPlan.Removal(["", "GND"], [new("via", "SIG")]);
    return removal.SplitPlaneNets.SequenceEqual(new[] { "", "GND" }) && removal.Connections.Length == 0;
});
Case("stackup_topology_signal_pour_still_blocks", () =>
{
    var users = StackupTopologyPlan.Users([new("polygon", "p1"), new("region", "", true), new("track", "", true)]);
    try { StackupTopologyPlan.Plan([new(StTop, "Top Layer"), new(2, "Mid-Layer 1"), new(StBottom, "Bottom Layer")], [StTop, StBottom], StTop, StBottom, id => id == 2 ? users : []); return false; }
    catch (ApiException error) { return error.Code == "LAYER_IN_USE" && users.SequenceEqual(new[] { "polygon:p1" }); }
});
Case("stackup_topology_plane_in_use_names_its_objects", () =>
{
    var users = StackupTopologyPlan.Users([new("split-plane", "sp1"), new("via", "v2"), new("track", "t1")]);
    try { StackupTopologyPlan.Plan([new(StTop, "Top Layer"), new(StPlane2, "GND2"), new(StBottom, "Bottom Layer")], [StTop, StBottom], StTop, StBottom, id => id == StPlane2 ? users : []); return false; }
    catch (ApiException error)
    {
        var details = JsonSerializer.SerializeToElement(error.Details);
        return error.Code == "LAYER_IN_USE" && error.HttpStatus == 409 && users.SequenceEqual(new[] { "track:t1", "via:v2" })
            && details.GetProperty("objects").EnumerateArray().Select(value => value.GetString()).SequenceEqual(users)
            && details.GetProperty("object_count").GetInt32() == 2
            && error.Message == StackupTopologyPlan.InUseMessage("GND2", StPlane2, users)
            && error.Message == "Layer GND2 (layer_id 40) is used by 2 native object(s): track:t1, via:v2; delete or move them first.";
    }
});
Case("stackup_topology_new_layer_needs_kind", () =>
    ApiCode(() => StResolve(TwoLayer(), new(null, "Top Layer"), new(null, "GND1"), new(null, "Bottom Layer"))) == "STACKUP_LAYER_KIND_REQUIRED");
Case("stackup_topology_outer_layers_fixed", () =>
    ApiCode(() => StPlan(TwoLayer(), [StPlane1, StTop, StBottom])) == "LAYER_STACK_BOUNDARIES_INVALID"
    && ApiCode(() => StPlan([new(StTop, "Top Layer"), new(StPlane1, "P"), new(StBottom, "Bottom Layer")], [StTop, StPlane1])) == "LAYER_STACK_BOUNDARIES_INVALID");
Case("stackup_topology_rejects_non_copper_and_duplicates", () =>
    ApiCode(() => StResolve(TwoLayer(), new(null, "Top Layer"), new(StOverlay, "Silk"), new(null, "Bottom Layer"))) == "STACKUP_LAYER_NOT_COPPER"
    && ApiCode(() => StPlan(TwoLayer(), [StTop, StPlane1, StPlane1, StBottom])) == "DUPLICATE_LAYER_ID");
// AD26 stores lengths on a 2.54 nm coordinate grid (STACKUP-INIT1D: 35000 nm requested, 35001 nm read back).
long StNative(long nm) => (long)Math.Round(Math.Round(nm / 2.54, MidpointRounding.AwayFromZero) * 2.54, MidpointRounding.AwayFromZero);
Case("stackup_length_copper_matches_on_native_grid", () =>
    StackupTopologyPlan.LengthMatches(35000, 35001, StNative)
    && !StackupTopologyPlan.LengthMatches(35010, 35001, StNative));
Case("stackup_length_height_matches_on_native_grid", () =>
    StackupTopologyPlan.LengthMatches(15200, 15199, StNative)
    && !StackupTopologyPlan.LengthMatches(15210, 15199, StNative)
    && StackupTopologyPlan.LengthMatches(200000, 200000, StNative));

// BATCH-FIX12 S1: ResolveProject never takes Altium's "Free Documents" pseudo-project and refuses a misnamed project field.
Case("project_lookup_free_documents_is_not_a_project", () =>
    !ProjectLookupCore.IsProjectFile(@"C:\WINDOWS\system32\Free Documents")
    && !ProjectLookupCore.IsProjectFile("Free Documents") && !ProjectLookupCore.IsProjectFile(null) && !ProjectLookupCore.IsProjectFile(""));
Case("project_lookup_project_files_accepted", () =>
    ProjectLookupCore.IsProjectFile(@"C:\Etch\work\Bench1R.PrjPcb") && ProjectLookupCore.IsProjectFile(@"C:\w\h.PrjHar")
    && ProjectLookupCore.IsProjectFile(@"C:\w\m.prjmbd") && !ProjectLookupCore.IsProjectFile(@"C:\w\a.SchDoc")
    && !ProjectLookupCore.IsProjectFile(@"C:\w\a.Prj"));
Case("project_lookup_misnamed_project_field_named", () =>
    ProjectLookupCore.MisnamedProjectField(JsonDocument.Parse("{\"project\":\"C:/w/a.PrjPcb\"}").RootElement) == "project"
    && ProjectLookupCore.MisnamedProjectField(JsonDocument.Parse("{\"project\":\"a\",\"project_path\":\"b\"}").RootElement) is null
    && ProjectLookupCore.MisnamedProjectField(JsonDocument.Parse("{\"project\":true,\"project_path\":\"b\"}").RootElement) is null
    && ProjectLookupCore.MisnamedProjectField(JsonDocument.Parse("{\"project\":false}").RootElement) is null
    && ProjectLookupCore.MisnamedProjectField(JsonDocument.Parse("{}").RootElement) is null);

// --- work.backups.run (BAKPRUNE1): explicit .etch-backups cleanup, newest N per document kept ---
string BackupFixture()
{
    var folder = Fresh("bak");
    File.WriteAllText(Path.Combine(folder, "A.PcbDoc"), "board");
    var root = Path.Combine(folder, ".etch-backups");
    Directory.CreateDirectory(root);
    foreach (var stamp in new[] { "20261201000000001", "20261202000000001", "20261203000000001" })
        File.WriteAllText(Path.Combine(root, "A.PcbDoc." + stamp + ".bak"), "a" + stamp);
    foreach (var stamp in new[] { "20261101000000001", "20261102000000001" })
        File.WriteAllText(Path.Combine(root, "B.SchDoc." + stamp + ".bak"), "b" + stamp);
    File.WriteAllText(Path.Combine(root, "A.PcbDoc.tx1.library-state.bak"), "other");
    Directory.CreateDirectory(Path.Combine(root, "constraint-migration-20261201000000001"));
    return folder;
}
string BackupRefusal(Action run)
{
    try { run(); return "none"; }
    catch (Etch.BackupPruneRefused refused) { return refused.Code; }
}
Case("backups_dry_run_lists_older_keeps_all_files", () =>
{
    var folder = BackupFixture();
    var result = Etch.BackupPrune.Run(Path.Combine(folder, "A.PcbDoc"), 1, false);
    var root = Path.Combine(folder, ".etch-backups");
    return (string?)result["status"] == "dry-run" && (int)result["candidate_count"]! == 3 && (int)result["deleted_count"]! == 0
        && Directory.GetFiles(root).Length == 6;
});
Case("backups_delete_keeps_newest_per_document", () =>
{
    var folder = BackupFixture();
    var result = Etch.BackupPrune.Run(folder, 1, true);
    var root = Path.Combine(folder, ".etch-backups");
    var left = Directory.GetFiles(root).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
    return (string?)result["status"] == "deleted" && (int)result["deleted_count"]! == 3
        && left.SequenceEqual(new[] { "A.PcbDoc.20261203000000001.bak", "A.PcbDoc.tx1.library-state.bak", "B.SchDoc.20261102000000001.bak" })
        && Directory.Exists(Path.Combine(root, "constraint-migration-20261201000000001"))
        && File.Exists(Path.Combine(folder, "A.PcbDoc"));
});
Case("backups_referenced_by_journal_receipt_or_protect_are_kept", () =>
{
    // DOCSTATE1B safety: a library journal (Windows path), a change-set receipt (unparsable, raw text) and a protect
    // entry each name one older backup; none of them is deleted, all three are listed as kept_referenced.
    var folder = BackupFixture();
    var root = Path.Combine(folder, ".etch-backups");
    var journals = Path.Combine(folder, ".etch-library-transactions");
    Directory.CreateDirectory(journals);
    File.WriteAllText(Path.Combine(journals, "tx1.json"), "{\"entries\":[{\"backup_path\":\"C:\\\\Work\\\\.etch-backups\\\\A.PcbDoc.20261201000000001.bak\"}]}");
    var changeSets = Path.Combine(folder, ".etch-change-sets", "cs1");
    Directory.CreateDirectory(changeSets);
    File.WriteAllText(Path.Combine(changeSets, "receipt.json"), "{ broken backup B.SchDoc.20261101000000001.bak");
    var dry = Etch.BackupPrune.Run(folder, 1, false, new[] { "/x/.etch-backups/A.PcbDoc.20261202000000001.bak" });
    var result = Etch.BackupPrune.Run(folder, 1, true, new[] { "/x/.etch-backups/A.PcbDoc.20261202000000001.bak" });
    var referenced = result["kept_referenced"]!.AsArray().Select(n => (string?)n).OrderBy(n => n, StringComparer.Ordinal).ToArray();
    return (int)dry["candidate_count"]! == 0 && dry["kept_referenced"]!.AsArray().Count == 3
        && (int)result["deleted_count"]! == 0 && (int)result["reference_files_scanned"]! == 2
        && referenced.SequenceEqual(new[] { "A.PcbDoc.20261201000000001.bak", "A.PcbDoc.20261202000000001.bak", "B.SchDoc.20261101000000001.bak" })
        && Directory.GetFiles(root).Length == 6;
});
Case("backups_unreferenced_still_deleted_beside_referenced", () =>
{
    var folder = BackupFixture();
    File.WriteAllText(Path.Combine(folder, ".etch-backups", "model-apply-1.json"), "{\"backup\":\"A.PcbDoc.20261201000000001.bak\"}");
    var result = Etch.BackupPrune.Run(folder, 1, true);
    return (int)result["deleted_count"]! == 2 && result["kept_referenced"]!.AsArray().Count == 1
        && File.Exists(Path.Combine(folder, ".etch-backups", "A.PcbDoc.20261201000000001.bak"))
        && !File.Exists(Path.Combine(folder, ".etch-backups", "A.PcbDoc.20261202000000001.bak"));
});
Case("backups_keep_two_and_other_entries_listed", () =>
{
    var folder = BackupFixture();
    var result = Etch.BackupPrune.Run(folder, 2, true);
    var other = result["other"]!.AsArray().Select(n => (string?)n).ToArray();
    return (int)result["deleted_count"]! == 1 && other.Length == 2 && other.Contains("constraint-migration-20261201000000001")
        && File.Exists(Path.Combine(folder, ".etch-backups", "A.PcbDoc.20261202000000001.bak"));
});
Case("backups_refusals_keep_zero_inside_backups_missing", () =>
{
    var folder = BackupFixture();
    var root = Path.Combine(folder, ".etch-backups");
    return BackupRefusal(() => Etch.BackupPrune.Run(folder, 0, true)) == "BACKUPS_KEEP_INVALID"
        && BackupRefusal(() => Etch.BackupPrune.Run(root, 1, true)) == "BACKUPS_TARGET_INSIDE_BACKUPS"
        && BackupRefusal(() => Etch.BackupPrune.Run(Path.Combine(root, "A.PcbDoc.20261201000000001.bak"), 1, true)) == "BACKUPS_TARGET_INSIDE_BACKUPS"
        && BackupRefusal(() => Etch.BackupPrune.Run(Path.Combine(folder, "nope"), 1, true)) == "BACKUPS_TARGET_MISSING"
        && Directory.GetFiles(root).Length == 6;
});
Case("backups_no_folder_is_noop", () =>
{
    var folder = Fresh("bak-none");
    var result = Etch.BackupPrune.Run(folder, 1, true);
    return (string?)result["status"] == "no-backups" && (int)result["candidate_count"]! == 0;
});
Case("backups_link_root_refused_link_file_kept", () =>
{
    var folder = Fresh("bak-link");
    var elsewhere = Fresh("bak-elsewhere");
    File.WriteAllText(Path.Combine(elsewhere, "A.PcbDoc.20261201000000001.bak"), "x");
    File.WriteAllText(Path.Combine(elsewhere, "A.PcbDoc.20261202000000001.bak"), "y");
    Link(Path.Combine(folder, ".etch-backups"), elsewhere, true);
    var refused = BackupRefusal(() => Etch.BackupPrune.Run(folder, 1, true)) == "BACKUPS_ROOT_LINK";
    var other = BackupFixture();
    var target = Path.Combine(elsewhere, "A.PcbDoc.20261201000000001.bak");
    Link(Path.Combine(other, ".etch-backups", "A.PcbDoc.20261130000000001.bak"), target, false);
    var result = Etch.BackupPrune.Run(other, 1, true);
    return refused && File.Exists(target) && Directory.GetFiles(elsewhere).Length == 2
        && result["other"]!.AsArray().Any(n => (string?)n == "A.PcbDoc.20261130000000001.bak");
});
// --- RULESKIND1: enum-like values (pcb.rules.apply kind) map case-insensitively, unknown lists the valid values ---
string[] RuleKinds = ["clearance", "width", "component-clearance"];
Case("enum_canonical_exact_and_case_insensitive", () =>
    JsonFields.Canonical("clearance", RuleKinds, "kind", "RULE_KIND_UNSUPPORTED", "RULE_KIND_AMBIGUOUS") == "clearance"
    && JsonFields.Canonical("Clearance", RuleKinds, "kind", "RULE_KIND_UNSUPPORTED", "RULE_KIND_AMBIGUOUS") == "clearance"
    && JsonFields.Canonical("COMPONENT-Clearance", RuleKinds, "kind", "RULE_KIND_UNSUPPORTED", "RULE_KIND_AMBIGUOUS") == "component-clearance");
Case("enum_canonical_unknown_lists_valid_values", () =>
{
    try { JsonFields.Canonical("clearence", RuleKinds, "rules[0].kind", "RULE_KIND_UNSUPPORTED", "RULE_KIND_AMBIGUOUS"); return false; }
    catch (ApiException error)
    {
        var details = JsonSerializer.SerializeToElement(error.Details);
        return error.Code == "RULE_KIND_UNSUPPORTED" && error.HttpStatus == 400
            && error.Message.Contains("clearance, component-clearance, width", StringComparison.Ordinal)
            && details.GetProperty("valid_values").GetArrayLength() == 3
            && details.GetProperty("field").GetString() == "rules[0].kind";
    }
});
Case("enum_canonical_case_only_clash_refused", () =>
{
    string[] clash = ["Width", "width", "clearance"];
    if (JsonFields.Canonical("width", clash, "kind", "RULE_KIND_UNSUPPORTED", "RULE_KIND_AMBIGUOUS") != "width")
        return false;   // exact spelling still wins
    try { JsonFields.Canonical("WIDTH", clash, "kind", "RULE_KIND_UNSUPPORTED", "RULE_KIND_AMBIGUOUS"); return false; }
    catch (ApiException error)
    {
        return error.Code == "RULE_KIND_AMBIGUOUS" && error.Message.Contains("Width and width", StringComparison.Ordinal);
    }
});

// --- project.documents.compare byte guard (RECOVER1: compile rewrote <stem>.PrjPcbStructure) ---
(string Root, string[] Guarded, string Project) GuardFixture()
{
    var root = Fresh("guard");
    var files = new[] { "Bench.PrjPcb", "TOP.SchDoc", "MCU.SchDoc", "Bench.PcbDoc" }.Select(name => Path.Combine(root, name)).ToArray();
    foreach (var file in files) File.WriteAllText(file, "bytes of " + Path.GetFileName(file));
    File.WriteAllText(Path.Combine(root, "Bench.PrjPcbStructure"), "structure v1");
    return (root, files, files[0]);
}
Case("compare_guard_hashes_all_project_files", () =>
{
    var (root, guarded, project) = GuardFixture();
    var guard = ProjectFileGuard.Capture(guarded.Take(2), [project]);
    guard.Guard(guarded.Skip(2));
    var names = guard.Files.Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
    return names.SequenceEqual(new[] { "Bench.PcbDoc", "Bench.PrjPcb", "Bench.PrjPcbSettings", "Bench.PrjPcbStructure", "Bench.PrjPcbVariants", "MCU.SchDoc", "TOP.SchDoc" })
        && guard.Settle() is { Clean: true, Restored.Length: 0, Removed.Length: 0 };
});
Case("compare_guard_restores_rewritten_structure", () =>
{
    var (root, guarded, project) = GuardFixture();
    var structure = Path.Combine(root, "Bench.PrjPcbStructure");
    var guard = ProjectFileGuard.Capture(guarded, [project]);
    File.WriteAllText(structure, "structure rewritten by compile");
    var outcome = guard.Settle();
    return outcome.Clean && outcome.Restored.SequenceEqual(new[] { structure }) && File.ReadAllText(structure) == "structure v1";
});
Case("compare_guard_removes_created_side_file", () =>
{
    var (root, guarded, project) = GuardFixture();
    var variants = Path.Combine(root, "Bench.PrjPcbVariants");
    var guard = ProjectFileGuard.Capture(guarded, [project]);
    File.WriteAllText(variants, "new");
    var outcome = guard.Settle();
    return outcome.Clean && outcome.Removed.SequenceEqual(new[] { variants }) && !File.Exists(variants);
});
Case("compare_guard_other_changed_file_fails", () =>
{
    var (root, guarded, project) = GuardFixture();
    var guard = ProjectFileGuard.Capture(guarded.Take(2), [project]);
    guard.Guard(guarded.Skip(2));
    File.WriteAllText(guarded[2], "MCU changed");
    File.Delete(guarded[3]);
    var outcome = guard.Settle();
    return !outcome.Clean && outcome.Changed.Order(StringComparer.Ordinal).SequenceEqual(new[] { guarded[3], guarded[2] }.Order(StringComparer.Ordinal));
});
Case("compare_guard_two_projects_sidecars_by_stem", () =>
{
    var a = GuardFixture(); var b = GuardFixture();
    var guard = ProjectFileGuard.Capture(a.Guarded.Concat(b.Guarded), [a.Project, b.Project]);
    File.WriteAllText(Path.Combine(b.Root, "Bench.PrjPcbStructure"), "B rewritten");
    var outcome = guard.Settle();
    return outcome.Clean && outcome.Restored.Length == 1 && outcome.Restored[0].StartsWith(b.Root, StringComparison.Ordinal)
        && File.ReadAllText(Path.Combine(a.Root, "Bench.PrjPcbStructure")) == "structure v1";
});

Case("compare_closes_only_projects_it_opened", () =>
{
    var root = Path.Combine(Path.GetTempPath(), "etch-opened-" + Guid.NewGuid().ToString("N"));
    var a = Path.Combine(root, "A", "Bench.PrjPcb"); var b = Path.Combine(root, "B", "Bench.PrjPcb");
    var none = ProjectFileGuard.OpenedByAction([a, b], []);
    var one = ProjectFileGuard.OpenedByAction([a, b], [a.ToUpperInvariant(), Path.Combine(root, "Other.PrjPcb")]);
    var both = ProjectFileGuard.OpenedByAction([a, b], [b, a]);
    return none.SequenceEqual([a, b]) && one.SequenceEqual([b]) && both.Length == 0;
});
Case("compare_opened_by_action_distinct_same_project", () =>
{
    var a = Path.Combine(Path.GetTempPath(), "etch-same", "Bench.PrjPcb");
    var opened = ProjectFileGuard.OpenedByAction([a, a.ToLowerInvariant()], ["", "  "]);
    return opened.Length == 1 && opened[0] == Path.GetFullPath(a);
});
// ROUTEW1G (review routew1 MEDIUM-3): one native per removed member; duplicates and kept overlaps survive.
JsonElement RmTrack(long a, long b) => JsonDocument.Parse($"{{\"kind\":\"track\",\"layer\":\"Top Layer\",\"start_nm\":[{a},0],\"end_nm\":[{b},0],\"width_nm\":250000}}").RootElement;
System.Text.Json.Nodes.JsonObject RmNative(long a, long b) => System.Text.Json.Nodes.JsonNode.Parse($"{{\"kind\":\"track\",\"layer\":\"Top Layer\",\"start_nm\":[{a},0],\"end_nm\":[{b},0],\"width_nm\":250000}}")!.AsObject();
bool RmCovers(JsonElement member, System.Text.Json.Nodes.JsonObject native)
{
    long M(string name) => member.GetProperty(name)[0].GetInt64();
    long N(string name) => native[name]![0]!.GetValue<long>();
    var (low, high) = (Math.Min(M("start_nm"), M("end_nm")), Math.Max(M("start_nm"), M("end_nm")));
    return N("start_nm") >= low - 10 && N("start_nm") <= high + 10 && N("end_nm") >= low - 10 && N("end_nm") <= high + 10;
}
string RmRun(JsonElement[] remove, JsonElement[] kept, params System.Text.Json.Nodes.JsonObject[] natives) =>
    string.Join("|", RouteRemovalMatch.Match(remove, kept, natives, RmCovers, 10).Select(match => string.Join(",", match)));
Case("route_removal_duplicates_take_one_native_each", () =>
    RmRun([RmTrack(0, 100), RmTrack(0, 100)], [], RmNative(0, 100), RmNative(0, 100)) == "0|1"
    && RmRun([RmTrack(0, 100)], [RmTrack(0, 100)], RmNative(0, 100), RmNative(0, 100)) is "1" or "0");
Case("route_removal_kept_overlap_survives", () =>
    RmRun([RmTrack(0, 100)], [RmTrack(20, 40)], RmNative(0, 100), RmNative(20, 40)) == "0");
Case("route_removal_overlapping_pair_both_removed", () =>
    RmRun([RmTrack(0, 100), RmTrack(20, 40)], [], RmNative(0, 100), RmNative(20, 40)) == "0|1");
Case("route_removal_merged_member_takes_its_pieces", () =>
    RmRun([RmTrack(0, 100)], [], RmNative(0, 50), RmNative(50, 100)) == "0,1"
    && RmRun([RmTrack(0, 100)], [RmTrack(50, 100)], RmNative(0, 50), RmNative(50, 100)) == "0");
Case("route_removal_missing_member_is_empty", () =>
    RmRun([RmTrack(0, 100), RmTrack(200, 300)], [], RmNative(0, 100)) == "0|");
// LOADMOD1B: behavioural pins for the two hash-mismatch drop rules (pure functions in LifecycleRecovery).
Case("held_mismatch_drop_on_close_same_project", () =>
    Etch.ProviderData.LifecycleRecovery.MismatchDropOnClose(@"C:\w\a\MCU.SchDoc", @"C:\w\a\A.PrjPcb", @"c:\W\A\a.prjpcb", []));
Case("held_mismatch_drop_on_close_member_sheet", () =>
    Etch.ProviderData.LifecycleRecovery.MismatchDropOnClose(@"C:\w\a\MCU.SchDoc", null, @"C:\w\a\A.PrjPcb", [@"C:\w\a\TOP.SchDoc", @"c:\w\A\mcu.schdoc"]));
Case("held_mismatch_kept_on_close_other_project", () =>
    !Etch.ProviderData.LifecycleRecovery.MismatchDropOnClose(@"C:\w\a\MCU.SchDoc", @"C:\w\a\A.PrjPcb", @"C:\w\b\B.PrjPcb", [@"C:\w\b\MCU.SchDoc"])
    && !Etch.ProviderData.LifecycleRecovery.MismatchDropOnClose(@"C:\w\a\MCU.SchDoc", " ", @"C:\w\b\B.PrjPcb", []));
Case("held_mismatch_drop_on_write_saved_clean", () =>
    Etch.ProviderData.LifecycleRecovery.MismatchDropOnWrite(true, true, "aa11", "BB22", false)
    && Etch.ProviderData.LifecycleRecovery.MismatchDropOnWrite(true, true, null, "bb22", null));
Case("held_mismatch_kept_on_write_any_condition_missing", () =>
    !Etch.ProviderData.LifecycleRecovery.MismatchDropOnWrite(false, true, "aa11", "bb22", false)
    && !Etch.ProviderData.LifecycleRecovery.MismatchDropOnWrite(true, false, "aa11", "bb22", false)
    && !Etch.ProviderData.LifecycleRecovery.MismatchDropOnWrite(true, null, "aa11", "bb22", false)
    && !Etch.ProviderData.LifecycleRecovery.MismatchDropOnWrite(true, true, "aa11", "AA11", false)
    && !Etch.ProviderData.LifecycleRecovery.MismatchDropOnWrite(true, true, "aa11", null, false)
    && !Etch.ProviderData.LifecycleRecovery.MismatchDropOnWrite(true, true, "aa11", "bb22", true));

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
