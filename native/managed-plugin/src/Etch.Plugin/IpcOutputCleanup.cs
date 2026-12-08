using System.IO;

namespace Etch.Plugin;

/// <summary>
/// Altium-free start check and failed-run cleanup for a native IPC batch output directory.
/// <see cref="BeginRun"/> takes the exclusive IPC lease first and only then requires the directory to be empty, so no
/// other IPC run can write between the check and the run. The lease does not stop other tools, the user or a sync client
/// from writing into the directory while the run is in progress, so <see cref="CleanFailedRun"/> removes only what the
/// batch itself can produce (the expected PcbLibs, *.htm* reports and the "STEP Models" folder) and only entries created
/// or changed after the run started. Everything else stays and is listed in Remaining. Links are never something the
/// batch writes: they are left alone, never followed and their targets are never changed. Owned entries that cannot be
/// removed (still open in Altium) are listed in Remaining too.
/// </summary>
internal static class IpcOutputCleanup
{
    internal const string ModelFolderName = "STEP Models";

    /// <summary>Slack for coarse file-system timestamps (the start time is taken before the empty check).</summary>
    private static readonly TimeSpan TimestampSlack = TimeSpan.FromSeconds(2);

    internal sealed record Result(string Directory, string[] Removed, string[] Remaining, string? Error);

    internal sealed record RunStart(IDisposable Lease, DateTime StartedUtc);

    /// <summary>
    /// Takes the lease, then checks that <paramref name="directory"/> is empty. A refusal releases the lease before it
    /// throws IPC_OUTPUT_DIRECTORY_NOT_EMPTY. A probe-only run writes nothing and skips the check.
    /// </summary>
    internal static RunStart BeginRun(string directory, bool probeOnly, Func<IDisposable> takeLease)
    {
        var lease = takeLease();
        var startedUtc = DateTime.UtcNow;
        try
        {
            if (!probeOnly && System.IO.Directory.Exists(directory) && System.IO.Directory.EnumerateFileSystemEntries(directory).Any())
                throw new ApiException(409, "IPC_OUTPUT_DIRECTORY_NOT_EMPTY", "Native IPC batch generation requires a fresh empty output directory; a failed or canceled run removes only its own output, so these entries are from a successful run, another tool, or files Altium still held open. Use a new output_directory or empty this one.", new
                {
                    OutputDirectory = directory,
                    entries = SampleEntries(directory)
                });
        }
        catch
        {
            lease.Dispose();
            throw;
        }
        return new(lease, startedUtc);
    }

    /// <summary>
    /// Removes this run's own output: top-level files named in <paramref name="expectedLibraryPaths"/>, top-level *.htm*
    /// files and the "STEP Models" folder content, each only when created or changed at or after
    /// <paramref name="runStartedUtc"/>. Other entries stay and are listed in Remaining.
    /// </summary>
    internal static Result CleanFailedRun(string directory, IEnumerable<string> expectedLibraryPaths, DateTime runStartedUtc)
    {
        if (!System.IO.Directory.Exists(directory))
            return new(directory, [], [], null);
        var libraries = expectedLibraryPaths.Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var since = runStartedUtc - TimestampSlack;
        var removed = new List<string>();
        var remaining = new List<string>();
        try
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (IsLink(entry) || !WrittenSince(entry, since))
                    remaining.Add(entry.FullName);
                else if (entry is DirectoryInfo folder)
                {
                    if (folder.Name.Equals(ModelFolderName, StringComparison.OrdinalIgnoreCase))
                        RemoveFolder(folder, since, removed, remaining);
                    else
                        remaining.Add(entry.FullName);
                }
                else if (libraries.Contains(entry.Name) || IsReport(entry.Name))
                    RemoveFile(entry, removed, remaining);
                else
                    remaining.Add(entry.FullName);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(directory, [.. removed], [.. remaining], error.Message);
        }
        return new(directory, [.. removed], [.. remaining], null);
    }

    /// <summary>First entries of a non-empty output directory, for the IPC_OUTPUT_DIRECTORY_NOT_EMPTY details.</summary>
    internal static string[] SampleEntries(string directory, int limit = 10) =>
        System.IO.Directory.Exists(directory)
            ? System.IO.Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).OfType<string>().OrderBy(name => name, StringComparer.OrdinalIgnoreCase).Take(limit).ToArray()
            : [];

    private static bool IsReport(string name) => Path.GetExtension(name).StartsWith(".htm", StringComparison.OrdinalIgnoreCase);

    private static bool IsLink(FileSystemInfo entry) =>
        entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry.LinkTarget is not null;

    private static bool WrittenSince(FileSystemInfo entry, DateTime since) =>
        entry.CreationTimeUtc >= since || entry.LastWriteTimeUtc >= since;

    private static void RemoveFolder(DirectoryInfo folder, DateTime since, List<string> removed, List<string> remaining)
    {
        try
        {
            foreach (var child in folder.EnumerateFileSystemInfos())
            {
                if (IsLink(child) || !WrittenSince(child, since))
                    remaining.Add(child.FullName);
                else if (child is DirectoryInfo subfolder)
                    RemoveFolder(subfolder, since, removed, remaining);
                else
                    RemoveFile(child, removed, remaining);
            }
            if (folder.EnumerateFileSystemInfos().Any())
                return;   // kept children are listed already
            folder.Delete(false);
            removed.Add(folder.FullName);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            remaining.Add(folder.FullName);
        }
    }

    private static void RemoveFile(FileSystemInfo entry, List<string> removed, List<string> remaining)
    {
        try
        {
            // Links never reach this point (callers keep them), so the attribute change cannot reach a link target.
            if (!IsLink(entry) && entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                entry.Attributes &= ~FileAttributes.ReadOnly;
            entry.Delete();
            removed.Add(entry.FullName);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            remaining.Add(entry.FullName);
        }
    }
}
