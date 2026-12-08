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

Console.WriteLine(JsonSerializer.Serialize(new { passed, failed }));
return failed.Count == 0 ? 0 : 1;
