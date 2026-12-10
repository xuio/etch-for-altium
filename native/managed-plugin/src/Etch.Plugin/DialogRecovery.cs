using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Etch.Plugin;

/// <summary>
/// <c>system.dialog.dismiss</c> (POST /v1/dialog-policy/dismiss): recovery for a latched blocking dialog without ssh.
/// The plugin starts its OWN shipped <c>dismiss-altium-dialog.ps1</c> (next to the plugin DLL) as a separate, hidden,
/// timeout-bounded helper process in the desktop session Altium runs in; UIA/window work never runs on Altium's UI
/// thread (HTTP requests are served on thread-pool threads, so this works while a modal dialog blocks the UI thread).
/// The client supplies only the latched incident's title and class (validated, and they must match the incident this
/// plugin itself reported); the process id is always this Altium process. No client command, path or script.
/// </summary>
internal static class DialogRecovery
{
    internal const string Action = "system.dialog.dismiss";
    internal const string ScriptName = "dismiss-altium-dialog.ps1";
    internal const int DefaultTimeoutSeconds = 30;
    internal const int MaxTimeoutSeconds = 60;
    private const int MaxTitleLength = 256;
    private const long MaxScreenshotBytes = 16L * 1024 * 1024;
    private static readonly SemaphoreSlim Busy = new(1, 1);
    // Same deny list as dismiss-altium-dialog.ps1: account/license forms stay with the in-process deny/cancel policy.
    private static readonly Regex Denied = new(@"license|licensing|sign[\s_-]*in|signin|\blog[\s_-]*in\b|\blogin\b|\ba365\b|account|altium[\s_-]*365|enterprise[\s_-]*login|workspace[\s_-]*(login|sign)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Classes whose blocking window has no title: recovery may target them by exact class alone (title ""). Same list as
    // etch_dialogs.UNTITLED_RECOVERY_CLASSES and dismiss-altium-dialog.ps1. TGoldenHintForm = Altium's benign hint popup
    // (no controls), latched as incident e8748067 (2026-12-10). Any other untitled window stays refused.
    private static readonly HashSet<string> UntitledClasses = new(StringComparer.Ordinal) { "TGoldenHintForm" };

    internal sealed record Target(string Title, string Class, int TimeoutSeconds, bool Screenshots);

    /// <summary>Structural validation of the request parameters (no state access).</summary>
    internal static Target Validate(JsonElement parameters)
    {
        JsonFields.Only(parameters, Action, "title", "class", "timeout_s", "screenshots");
        static string Text(JsonElement value, string name) =>
            value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : "";
        var title = Text(parameters, "title");
        var windowClass = Text(parameters, "class");
        if ((title.Length == 0 ? !UntitledClasses.Contains(windowClass) : string.IsNullOrWhiteSpace(title)) ||
            title.Length > MaxTitleLength || title.Any(char.IsControl))
            throw new ApiException(400, "DIALOG_RECOVERY_TITLE_INVALID", $"title must be 1-{MaxTitleLength} printable characters (empty only for a registered untitled class).");
        if (!DialogStructuralIdentity.IsRecoveryWindowClass(windowClass))
            throw new ApiException(400, "DIALOG_RECOVERY_CLASS_INVALID", "class must be a Win32 window class name (letters, digits, _ . : # $ @ -) or a WPF host class HwndWrapper[<app-domain>;;<guid>].");
        if (windowClass is "TDocumentForm" or "TApplication" || Denied.IsMatch(windowClass + "\n" + title))
            throw new ApiException(403, "DIALOG_RECOVERY_TARGET_DENIED", "Main-window and account/license dialogs are never closed by recovery.");
        var timeout = DefaultTimeoutSeconds;
        if (parameters.TryGetProperty("timeout_s", out var timeoutValue) &&
            (timeoutValue.ValueKind != JsonValueKind.Number || !timeoutValue.TryGetInt32(out timeout) || timeout < 5 || timeout > MaxTimeoutSeconds))
            throw new ApiException(400, "DIALOG_RECOVERY_TIMEOUT_INVALID", $"timeout_s must be an integer from 5 through {MaxTimeoutSeconds}.");
        var screenshots = true;
        if (parameters.TryGetProperty("screenshots", out var shotsValue))
        {
            if (shotsValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ApiException(400, "DIALOG_RECOVERY_SCREENSHOTS_INVALID", "screenshots must be a boolean.");
            screenshots = shotsValue.GetBoolean();
        }
        return new Target(title, windowClass, timeout, screenshots);
    }

    internal static async Task<object> RunAsync(JsonElement parameters, CancellationToken stoppingToken)
    {
        var target = Validate(parameters);
        // Only the incident that latched the hard stop (never idle/delegated/auto-acknowledged incidents, never when not latched).
        var latched = DialogPolicyMonitor.LatchedIncident
            ?? throw new ApiException(409, "DIALOG_RECOVERY_NOT_LATCHED", "No dialog hard stop is latched; recovery has nothing to close.");
        if (!string.Equals(latched.Incident.DialogTitle, target.Title, StringComparison.Ordinal) ||
            !string.Equals(latched.Incident.DialogClass, target.Class, StringComparison.Ordinal))
            throw new ApiException(409, "DIALOG_RECOVERY_TARGET_NOT_LATCHED", "Recovery closes only the dialog of the incident that latched the hard stop.");
        var script = Path.Combine(Path.GetDirectoryName(typeof(DialogRecovery).Assembly.Location)!, ScriptName);
        if (!File.Exists(script))
            throw new ApiException(409, "DIALOG_RECOVERY_SCRIPT_MISSING", $"{ScriptName} is not installed next to the plugin; reinstall the plugin release.");
        if (!await Busy.WaitAsync(0, stoppingToken).ConfigureAwait(false))
            throw new ApiException(409, "DIALOG_RECOVERY_BUSY", "Another dialog recovery is running.");
        var work = Path.Combine(Path.GetTempPath(), "etch-dialog-recovery", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(work);
            File.WriteAllText(Path.Combine(work, "dialog-target.json"), JsonSerializer.Serialize(new
            {
                title = target.Title,
                @class = target.Class,
                process_id = Environment.ProcessId
            }));
            // The ONE sanctioned exception to BannedSymbols "plugin-never-starts-processes" (owner decision 2026-12-04,
            // dialog recovery without ssh): a fixed executable, the plugin's own shipped script and a plugin-made temp
            // folder; nothing from the client reaches the command line. tests/test_native_source_rules.py pins this file.
#pragma warning disable RS0030
            var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var start = new ProcessStartInfo(powershell)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = work
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", script, "-WorkDir", work })
                start.ArgumentList.Add(argument);
            var timedOut = false;
            var stopping = false;
            int? exitCode = null;
            using (var process = Process.Start(start) ?? throw new ApiException(500, "DIALOG_RECOVERY_START_FAILED", "The dismiss helper did not start."))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(target.TimeoutSeconds));
                try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); exitCode = process.ExitCode; }
                catch (OperationCanceledException)
                {
                    stopping = stoppingToken.IsCancellationRequested;   // plugin shutdown, not the helper's deadline
                    timedOut = !stopping;
                    try { process.Kill(entireProcessTree: true); } catch { }
                }
            }
#pragma warning restore RS0030
            var resultPath = Path.Combine(work, "dialog-result.txt");
            var result = stopping ? "refused=plugin-stopping input=0" : timedOut ? "refused=timeout input=0" : File.Exists(resultPath) ? File.ReadAllText(resultPath).Trim() : "";
            string? Shot(string name)
            {
                var path = Path.Combine(work, name);
                if (!target.Screenshots || !File.Exists(path) || new FileInfo(path).Length > MaxScreenshotBytes)
                    return null;
                return Convert.ToBase64String(File.ReadAllBytes(path));
            }
            return new
            {
                action = Action,
                result,
                found = result.StartsWith("found=1", StringComparison.Ordinal),
                closed = result.Contains("closed=True", StringComparison.Ordinal),
                exit_code = exitCode,
                timed_out = timedOut,
                stopping,
                incident_sequence = latched.Sequence,
                process_id = Environment.ProcessId,
                title = target.Title,
                @class = target.Class,
                screenshots = new { screen_png_base64 = Shot("screen.png"), dialog_png_base64 = Shot("dialog.png") },
                authority = "plugin-shipped dismiss script in a separate helper process: exact process/class/title WM_CLOSE; no buttons, global input or latch clear"
            };
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
            Busy.Release();
        }
    }
}
