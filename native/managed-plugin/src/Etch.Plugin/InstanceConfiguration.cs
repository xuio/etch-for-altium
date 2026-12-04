using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Etch.Plugin;

/// <summary>Immutable process identity; never changes native Altium preferences or network settings.</summary>
internal static class InstanceConfiguration
{
    internal const string EnvironmentKey = "ETCH_ALTIUM_INSTANCE";
    internal static readonly string Id = Validate(Environment.GetEnvironmentVariable(EnvironmentKey));
    internal static string Validate(string? supplied)
    {
        if (string.IsNullOrEmpty(supplied) || supplied == "default") return "default";
        if (!Regex.IsMatch(supplied, "^[a-z][a-z0-9-]{0,31}$", RegexOptions.CultureInvariant))
            throw new InvalidDataException("Etch instance id must be default or a lowercase bounded slug; no path/whitespace is allowed.");
        return supplied;
    }
    internal static string BaseRoot => EtchPaths.ProgramDataRoot;
    internal static string Root => ConfigRoot(BaseRoot, Id);
    internal static string ConfigRoot(string baseRoot, string id) => Validate(id) == "default" ? baseRoot : Path.Combine(baseRoot, "instances", id);
    internal static string WorkRoot => Id == "default" ? EtchPaths.Sub("work") : EtchPaths.Sub("instances", Id, "work");
    internal static string WatchdogRoot => Id == "default" ? EtchPaths.Sub("evidence", "managed-watchdog") : Path.Combine(Root, "watchdog");

    internal static FileStream AcquireLease(string root)
    {
        Directory.CreateDirectory(root);
        // File share rules are OS-enforced across processes. Hold until this X2 exits:
        // duplicate same-id startup cannot overwrite markers or clean active shadows.
        var stream = new FileStream(Path.Combine(root, "instance-owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            stream.SetLength(0);
            JsonSerializer.Serialize(stream, new { instance_id = Id, process_id = Environment.ProcessId, process_started_utc = Process.GetCurrentProcess().StartTime.ToUniversalTime(), acquired_utc = DateTimeOffset.UtcNow });
            stream.Flush(true);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }
}
