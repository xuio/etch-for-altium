using System.IO;
using System.Text.Json;

namespace Etch.Plugin;

/// <summary>
/// The "Pause changes by agents" switch of the etch panel: policy and state file, without Altium or Windows types
/// (the test tool compiles this file as is). While paused every mutating or self-test job and every changing HTTP route
/// is refused with 409 ETCH_PAUSED; reads keep working; a job that is already running finishes. Only the panel (UI
/// thread) can change the state: no HTTP, MCP or CLI route sets or clears it.
/// State file: &lt;config root&gt;\etch-pause.json, written atomically (temp file + replace). A missing file means not
/// paused; an unreadable or malformed file means paused (fail closed: the user turns it off in the panel, which
/// rewrites the file).
/// </summary>
internal static class EtchPauseCore
{
    internal const string Code = "ETCH_PAUSED";
    internal const string Hint = "etch changes are paused by the user in Altium's etch panel; reads still work";
    internal const string FileName = "etch-pause.json";
    internal const string Schema = "org.etch.pause";

    /// <summary>Changing HTTP routes other than POST /v1/jobs and replay (those follow the action's capability).
    /// Job cancel and the dialog-latch clear stay allowed: they stop or unblock work, they change nothing.</summary>
    internal static readonly string[] ChangingRoutes =
    [
        "/v1/artifacts/content",
        "/v1/artifacts/batch/write",
        "/v1/altium-compat/records",
        "/v1/upgrade-check/cleanup",
        "/v1/dialog-policy/dismiss",
        "/v1/etch/sync",
        "/v1/etch/user-save"
    ];

    /// <summary>True when a job must be refused: paused and the action changes something or is a self-test job.</summary>
    internal static bool RefusesJob(bool paused, bool mutating, bool selfTest) => paused && (mutating || selfTest);

    /// <summary>True when an HTTP route call must be refused while paused.</summary>
    internal static bool RefusesRoute(bool paused, string method, string path) =>
        paused && method == "POST" && Array.IndexOf(ChangingRoutes, path) >= 0;

    /// <summary>How the panel switch was changed: a mouse click, the keyboard (Space on the focused box), or code.</summary>
    internal static readonly string[] ChangeSources = ["mouse", "keyboard", "code"];

    internal sealed record State(bool Paused, DateTimeOffset? ChangedUtc, string? Error, string? ChangedVia = null);

    /// <summary>Reads the state file; never throws. Missing: not paused. Unreadable or malformed: paused, with Error set.</summary>
    internal static State Read(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new State(false, null, null);
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("paused", out var paused) || paused.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return new State(true, null, "etch-pause.json has no boolean 'paused'; treated as paused");
            DateTimeOffset? changed = root.TryGetProperty("changed_utc", out var at) && at.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(at.GetString(), out var parsed) ? parsed : null;
            var via = root.TryGetProperty("changed_via", out var source) && source.ValueKind == JsonValueKind.String ? source.GetString() : null;
            return new State(paused.GetBoolean(), changed, null, via);
        }
        catch (Exception ex)
        {
            return new State(true, null, "etch-pause.json unreadable (" + ex.GetType().Name + "); treated as paused");
        }
    }

    /// <summary>Writes the state atomically (temp file in the same folder, then replace). Throws on failure so the panel
    /// can show it; the caller keeps the previous state then.</summary>
    internal static void Write(string path, bool paused, DateTimeOffset changedUtc, string changedVia)
    {
        if (Array.IndexOf(ChangeSources, changedVia) < 0)
            throw new ArgumentException("Unknown pause change source '" + changedVia + "' (mouse, keyboard or code).", nameof(changedVia));
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, "." + FileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = Schema,
                version = 1,
                paused,
                changed_utc = changedUtc.ToUniversalTime().ToString("o"),
                changed_by = "etch panel",
                changed_via = changedVia
            }));
            File.Move(temp, path, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The 409 error details every refused request carries.</summary>
    internal static object Details(string? action, string? route) => new
    {
        action,
        route,
        paused = true,
        hint = Hint
    };
}
