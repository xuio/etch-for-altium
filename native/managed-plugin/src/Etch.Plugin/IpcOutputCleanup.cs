using System.IO;

namespace Etch.Plugin;

/// <summary>
/// Altium-free cleanup of a native IPC batch output directory after a failed or canceled run.
/// The batch refuses to start unless the directory is empty and runs under the exclusive IPC lease, so every entry
/// found afterwards was written by that run. Removing them lets a retry use the same directory. Links (reparse points)
/// are removed as links and never followed. Entries that cannot be removed (still open in Altium) are reported.
/// </summary>
internal static class IpcOutputCleanup
{
    internal sealed record Result(string Directory, string[] Removed, string[] Remaining, string? Error);

    internal static Result CleanFailedRun(string directory)
    {
        if (!System.IO.Directory.Exists(directory))
            return new(directory, [], [], null);
        var removed = new List<string>();
        var remaining = new List<string>();
        try
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                RemoveEntry(entry, removed, remaining);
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

    private static void RemoveEntry(FileSystemInfo entry, List<string> removed, List<string> remaining)
    {
        try
        {
            if (entry is DirectoryInfo folder && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                foreach (var child in folder.EnumerateFileSystemInfos())
                    RemoveEntry(child, removed, remaining);
                if (folder.EnumerateFileSystemInfos().Any())
                    return;
                folder.Delete(false);
            }
            else if (entry is DirectoryInfo link)
                link.Delete(false);
            else
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                    entry.Attributes &= ~FileAttributes.ReadOnly;
                entry.Delete();
            }
            removed.Add(entry.FullName);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            remaining.Add(entry.FullName);
        }
    }
}
