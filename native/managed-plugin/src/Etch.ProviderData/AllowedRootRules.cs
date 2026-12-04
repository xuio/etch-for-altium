using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Etch;

/// <summary>
/// What an allowedRoots entry may be (server.json; `etch setup --add-root` applies the same rules plus a link check
/// on every segment). An allowed root may not be, contain or sit inside a protected folder (the plugin config,
/// ProgramData, Windows), compared both as written and, for an existing folder, by its final resolved path (catches
/// subst drives and junctions in a parent). Spellings Windows silently rewrites are refused outright: trailing dots
/// or spaces on a segment, 8.3 short names (PROGRA~3), alternate data streams, device paths and local admin-share UNC.
/// </summary>
public static partial class AllowedRootRules
{
    [GeneratedRegex(@"~\d", RegexOptions.CultureInvariant)]
    private static partial Regex ShortName();

    // IPv4/IPv6 literals in any spelling Windows accepts (dotted, decimal, hex 0x7f000001, bracketed, mapped).
    [GeneratedRegex(@"^(\[.*\]|(?=.*\d)[0-9a-fx.:]+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex IpLike();

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static IReadOnlyList<string> DefaultProtectedFolders() =>
    [
        EtchPaths.ProgramDataRoot,
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.Windows)
    ];

    /// <summary>Null when acceptable, else the reason. <paramref name="finalPath"/> resolves an existing folder to its
    /// final path (null when it does not exist or cannot be opened); defaults to the Windows resolver.</summary>
    public static string? Problem(string? root, IEnumerable<string> protectedFolders, Func<string, string?>? finalPath = null)
    {
        if (string.IsNullOrWhiteSpace(root))
            return "An allowed root must not be empty.";
        if (root != root.Trim())
            return $"Allowed root '{root}' has leading or trailing whitespace.";
        var text = root.Replace('/', '\\');
        if (text.StartsWith(@"\\?\", StringComparison.Ordinal) || text.StartsWith(@"\\.\", StringComparison.Ordinal))
            return $"Allowed root {root} is a device path; name a normal folder.";
        var drive = text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] == '\\';
        var unc = text.StartsWith(@"\\", StringComparison.Ordinal);
        if (!drive && !unc)
            return $"Allowed root {root} must be an absolute folder (D:\\Work).";
        if (text[(drive ? 2 : 0)..].Contains(':') || text.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0)
            return $"Allowed root {root} contains ':' after the drive or a wildcard character.";
        var segments = text[(drive ? 3 : 2)..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || (unc && segments.Length < 3))
            return $"Allowed root {root} is a whole drive or share; name a folder on it.";
        foreach (var segment in segments)
        {
            if (segment is "." or "..")
                continue;
            if (segment.EndsWith('.') || segment.EndsWith(' '))
                return $"Allowed root {root} has a segment ending in a dot or space, which Windows strips.";
            if (ShortName().IsMatch(segment))
                return $"Allowed root {root} uses an 8.3 short name ({segment}); write the long folder name.";
            if (ReservedNames.Contains(segment.Split('.')[0].TrimEnd()))
                return $"Allowed root {root} uses the reserved device name {segment}.";
        }
        if (unc && segments[1].EndsWith('$'))
            return $"Allowed root {root} names an administrative share ({segments[1]}); use a normal share or a local folder.";
        if (unc && (IsLocalHost(segments[0]) || IpLike().IsMatch(segments[0])))
            return $"Allowed root {root} names its server by this machine's name or an IP address; use a local folder, or a share by its server name.";
        var kept = new List<string>();
        foreach (var segment in segments)
        {
            if (segment == ".") continue;
            if (segment == "..") { if (kept.Count > (unc ? 2 : 0)) kept.RemoveAt(kept.Count - 1); continue; }
            kept.Add(segment);
        }
        if (kept.Count == 0 || (unc && kept.Count < 3))
            return $"Allowed root {root} is a whole drive or share; name a folder on it.";
        var full = (drive ? text[..2] + "\\" : @"\\") + string.Join('\\', kept);
        var resolved = (finalPath ?? WindowsFinalPath)(full);
        foreach (var folder in protectedFolders.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            var guard = folder.Replace('/', '\\').TrimEnd('\\');
            if (Overlaps(full, guard) || (resolved is not null && Overlaps(resolved, guard)))
                return $"Allowed root {root} overlaps the protected folder {guard} (plugin config, ProgramData or Windows).";
        }
        return null;
    }

    private static bool IsLocalHost(string host)
    {
        var name = host.ToLowerInvariant();
        var machine = Environment.MachineName.ToLowerInvariant();
        return name is "localhost" or "." or "?" || name.StartsWith("localhost.", StringComparison.Ordinal) ||
               name == machine || name.StartsWith(machine + ".", StringComparison.Ordinal);
    }

    private static bool Overlaps(string a, string b) => Below(a, b) || Below(b, a);

    private static bool Below(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Final path of an existing folder (subst drives and junctions resolved), without the \\?\ prefix.</summary>
    public static string? WindowsFinalPath(string path)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(path))
            return null;
        using var handle = CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);   // share all, OPEN_EXISTING, BACKUP_SEMANTICS
        if (handle.IsInvalid)
            return null;
        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity)
            return null;
        var value = buffer.ToString();
        if (value.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            return @"\\" + value[8..].TrimEnd('\\');
        return (value.StartsWith(@"\\?\", StringComparison.Ordinal) ? value[4..] : value).TrimEnd('\\');
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle handle, StringBuilder path, uint length, uint flags);
}
