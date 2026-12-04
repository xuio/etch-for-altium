using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Drives Altium's own file-library Component Rule Check command.  This is a
/// native-generator gate: etch never reimplements the checker or interprets
/// library geometry in its place.
/// </summary>
internal static class LibraryRuleCheckActions
{
    internal static object Run(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.component_rule_check params", "path", "mode");
        var path = ServerConfig.Load().RequireAllowedPath(
            JsonFields.String(parameters, "path") ?? throw new ApiException(400, "PATH_REQUIRED", "library.component_rule_check requires params.path."));
        if (!File.Exists(path))
            throw new ApiException(404, "LIBRARY_NOT_FOUND", path);
        var extension = Path.GetExtension(path);
        var isSch = extension.Equals(".SchLib", StringComparison.OrdinalIgnoreCase);
        var isPcb = extension.Equals(".PcbLib", StringComparison.OrdinalIgnoreCase);
        if (!isSch && !isPcb)
            throw new ApiException(400, "LIBRARY_KIND_UNSUPPORTED", path);
        var mode = JsonFields.String(parameters, "mode") ?? "run";
        if (mode is not ("probe" or "run"))
            throw new ApiException(400, "RULE_CHECK_MODE_UNSUPPORTED", mode);

        var normalized = Path.GetFullPath(path).Replace('/', '\\');
        if (!EtchPaths.HasRootSegment(normalized, "canaries") ||
            ServerConfig.Load().IsProtectedPath(normalized))
            throw new ApiException(403, "RULE_CHECK_CANDIDATE_REQUIRED", "Native library rule checking is candidate-only until its exact modal contract is promoted.", new
            {
                path = normalized
            });

        var before = Hash(path);
        var reportPath = Path.ChangeExtension(path, ".ERR");
        var reportBefore = File.Exists(reportPath) ? Hash(reportPath) : null;
        var reportWrittenBefore = File.Exists(reportPath) ? File.GetLastWriteTimeUtc(reportPath) : (DateTime?)null;
        var document = WorkspaceActions.OpenShownDocument(client, isSch ? "SCHLIB" : "PCBLIB", path);
        if (document.GetModified())
            throw new ApiException(409, "LIBRARY_MODIFIED", "Component Rule Check requires a saved candidate library.", new
            {
                path
            });

        AutomationModule.ReportActivity("library.component-rule-check", $"Running native Component Rule Check for {Path.GetFileName(path)}", 0, 1,
            new
            {
                path,
                process = isSch ? "Sch:ComponentRuleCheck" : "PCB:ComponentRuleCheck",
                mode,
                restart_safe = false
            });
        var process = isSch ? "Sch:ComponentRuleCheck" : "PCB:ComponentRuleCheck";
        var processParameters = "";
        var visualPath = Path.ChangeExtension(path, isSch ? ".sch-rule-dialog.png" : ".pcb-rule-dialog.png");
        var dialogMarker = Path.Combine(ServerConfig.Root, "component-rule-check-dialog.active");
        var dialogDeadline = DateTimeOffset.UtcNow.AddSeconds(45);
        File.WriteAllText(dialogMarker, JsonSerializer.Serialize(new
        {
            schema = "org.etch.armed-dialog-token",
            version = "1.0.0",
            action = "library.component_rule_check",
            candidate_path = path,
            source_sha256 = before,
            process_id = Environment.ProcessId,
            candidate_only = true,
            armed_utc = DateTimeOffset.UtcNow,
            expires_utc = dialogDeadline
        }));
        var dialogDriver = Task.Run(() => DriveRuleCheckDialog(dialogDeadline, isSch, mode, visualPath));
        RuleDialogEvidence dialogEvidence;
        try
        {
            NativeProcessPolicy.Dispatch(client, process, ref processParameters, IClientHelper.GetCurrentView(client));
            System.Windows.Forms.Application.DoEvents();
            dialogEvidence = dialogDriver.GetAwaiter().GetResult();
        }
        finally
        {
            try
            {
                File.Delete(dialogMarker);
            }
            catch { }
        }

        var after = Hash(path);
        if (after != before)
            throw new ApiException(422, "RULE_CHECK_MUTATED_LIBRARY", "Altium's native Component Rule Check changed the candidate library bytes.", new
            {
                before,
                after
            });
        var reportAfter = File.Exists(reportPath) ? Hash(reportPath) : null;
        var reportWrittenAfter = File.Exists(reportPath) ? File.GetLastWriteTimeUtc(reportPath) : (DateTime?)null;
        if (mode == "run" && reportAfter is null)
            throw new ApiException(422, "RULE_CHECK_REPORT_MISSING", "Altium returned from Component Rule Check without producing the documented .ERR report.", new
            {
                report_path = reportPath
            });
        if (mode == "run" && reportAfter == reportBefore && reportWrittenAfter <= reportWrittenBefore)
            throw new ApiException(422, "RULE_CHECK_REPORT_NOT_FRESH", "Component Rule Check did not produce a fresh report artifact.", new
            {
                report_path = reportPath,
                report_sha256 = reportAfter,
                report_written_before_utc = reportWrittenBefore,
                report_written_after_utc = reportWrittenAfter
            });

        var findings = mode == "run" ? ParseFindings(reportPath, isSch) : Array.Empty<RuleCheckFinding>();
        var clean = mode == "run" && findings.Length == 0;

        AutomationModule.ReportActivity("library.component-rule-check", "Native Component Rule Check completed", 1, 1,
            new
            {
                path,
                report_path = reportPath,
                restart_safe = true
            });
        return new
        {
            schema = "org.etch.library-component-rule-check",
            version = "0.1.0",
            status = mode == "probe" ? "probed" : clean ? "clean" : "completed-with-findings",
            candidate_only = true,
            path,
            library_kind = isSch ? "SchLib" : "PcbLib",
            process,
            mode,
            native_sha256_before = before,
            native_sha256_after = after,
            source_unchanged = true,
            report_path = reportAfter is null ? null : reportPath,
            report_sha256 = reportAfter,
            report_bytes = reportAfter is null ? 0 : new FileInfo(reportPath).Length,
            report_rewritten = mode == "run" && reportWrittenAfter > reportWrittenBefore,
            report_written_utc = reportWrittenAfter,
            clean = mode == "probe" ? (bool?)null : clean,
            finding_count = findings.Length,
            findings,
            dialog_configuration = dialogEvidence,
            resource_actuals = new
            {
                document_paths = new[] { path, reportPath },
                render_count = 0,
                native_passes = 1
            },
            authority = "installed Altium file-library ComponentRuleCheck process plus native .ERR artifact and byte-exact source nonmutation proof"
        };
    }

    private static RuleCheckFinding[] ParseFindings(string reportPath, bool isSch)
    {
        var findings = new List<RuleCheckFinding>();
        var inTable = false;
        foreach (var raw in File.ReadLines(reportPath))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("---", StringComparison.Ordinal))
            {
                inTable = true;
                continue;
            }
            if (!inTable || string.IsNullOrWhiteSpace(line))
                continue;
            var markers = isSch
                ? new[] { "(" }
                : new[] { "Duplicate Pad Name", "Duplicate Primitives", "Duplicate Footprints", "Missing Pad Names", "Shorted Copper", "Mirrored Component", "Unconnected Copper", "Offset Component Reference" };
            var split = markers.Select(marker => line.IndexOf(marker, StringComparison.Ordinal)).Where(index => index > 0).DefaultIfEmpty(-1).Min();
            if (split <= 0)
                continue;
            var component = line[..split].Trim();
            var message = line[split..].Trim();
            if (component.Length == 0 || message.Length == 0)
                continue;
            findings.Add(new RuleCheckFinding(component, isSch ? "error" : "warning", message));
        }
        return findings.ToArray();
    }

    private static RuleDialogEvidence DriveRuleCheckDialog(DateTimeOffset deadline, bool isSch, string mode, string visualPath)
    {
        var required = isSch ? new[]
        {
            "PinsInSequence", "PinName", "Description", "Footprint",
            "DefaultDesignator", "PinNumber", "ComponentNames", "Pins"
        } : new[] {
            "DuplicatePads", "DuplicatePrimitives", "DuplicateFootprints",
            "MissingPadNames", "ShortedCopper", "MirroredComponent",
            "UnconnectedCopper", "OffsetComponentRef", "CheckAllComponents"
        };
        var expectedClass = isSch ? "TLibraryRuleCheckDialog" : "TComponentRuleCheck";
        var expectedTitle = isSch ? "Library Component Rule Check" : "Component Rule Check";
        IntPtr handle = IntPtr.Zero;
        try
        {
            while (DateTimeOffset.UtcNow < deadline)
            {
                handle = ProcessWindows().FirstOrDefault(window =>
                    WindowClass(window) == expectedClass && WindowTitle(window) == expectedTitle);
                if (handle != IntPtr.Zero)
                    break;
                Thread.Sleep(25);
            }
            if (handle == IntPtr.Zero)
                throw new InvalidOperationException("COMPONENT_RULE_CHECK_DIALOG_NOT_FOUND");
            var root = AutomationElement.FromHandle(handle);
            if (mode == "probe")
            {
                CaptureDialog(handle, visualPath);
                Invoke(root, "Cancel");
                WaitForClose(handle, deadline);
                return new(Array.Empty<string>(), true, "visual probe captured; UIA InvokePattern on exact Cancel", false, false, true, visualPath, "pre-configuration-probe");
            }
            foreach (var automationId in required)
            {
                var element = root.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, automationId))
                    ?? throw new InvalidOperationException($"COMPONENT_RULE_CHECK_CONTROL_MISSING:{automationId}");
                if (!element.TryGetCurrentPattern(TogglePattern.Pattern, out var rawToggle))
                    throw new InvalidOperationException($"COMPONENT_RULE_CHECK_TOGGLE_UNAVAILABLE:{automationId}");
                var toggle = (TogglePattern)rawToggle;
                if (toggle.Current.ToggleState != ToggleState.On)
                    toggle.Toggle();
                if (toggle.Current.ToggleState != ToggleState.On)
                    throw new InvalidOperationException($"COMPONENT_RULE_CHECK_TOGGLE_READBACK_FAILED:{automationId}");
            }
            // The visual artifact is evidence of the state used by the check,
            // not merely proof that the dialog appeared. Capture only after
            // every exact control has been toggled and read back.
            CaptureDialog(handle, visualPath);
            Invoke(root, "OK");
            WaitForClose(handle, deadline);
            return new(required, true, "UIA TogglePattern with exact automation IDs; UIA InvokePattern on exact OK", false, false, true, visualPath, "post-toggle-readback");
        }
        catch
        {
            if (handle != IntPtr.Zero && IsWindow(handle))
            {
                _ = PostMessage(handle, 0x0010, IntPtr.Zero, IntPtr.Zero);
                var closeDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
                while (IsWindow(handle) && DateTimeOffset.UtcNow < closeDeadline)
                    Thread.Sleep(20);
            }
            throw;
        }
    }

    private static void Invoke(AutomationElement root, string automationId)
    {
        var element = root.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, automationId))
            ?? throw new InvalidOperationException($"COMPONENT_RULE_CHECK_BUTTON_MISSING:{automationId}");
        if (!element.TryGetCurrentPattern(InvokePattern.Pattern, out var rawInvoke))
            throw new InvalidOperationException($"COMPONENT_RULE_CHECK_BUTTON_INVOKE_UNAVAILABLE:{automationId}");
        ((InvokePattern)rawInvoke).Invoke();
    }

    private static void WaitForClose(IntPtr handle, DateTimeOffset deadline)
    {
        while (IsWindow(handle) && DateTimeOffset.UtcNow < deadline)
            Thread.Sleep(20);
        if (IsWindow(handle))
            throw new InvalidOperationException("COMPONENT_RULE_CHECK_DIALOG_CLOSE_TIMEOUT");
    }

    private static void CaptureDialog(IntPtr handle, string path)
    {
        if (!GetWindowRect(handle, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top)
            throw new InvalidOperationException("COMPONENT_RULE_CHECK_DIALOG_BOUNDS_INVALID");
        using var bitmap = new Bitmap(rect.Right - rect.Left, rect.Bottom - rect.Top, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        var hdc = graphics.GetHdc();
        try
        {
            if (!PrintWindow(handle, hdc, 2))
                throw new InvalidOperationException("COMPONENT_RULE_CHECK_DIALOG_CAPTURE_FAILED");
        }
        finally { graphics.ReleaseHdc(hdc); }
        bitmap.Save(path, ImageFormat.Png);
    }

    private static IntPtr[] ProcessWindows()
    {
        var values = new List<IntPtr>();
        _ = EnumWindows((handle, unused) =>
        {
            GetWindowThreadProcessId(handle, out var owner);
            if (owner == (uint)Environment.ProcessId && IsWindowVisible(handle))
                values.Add(handle);
            return true;
        }, IntPtr.Zero);
        return values.ToArray();
    }

    private static string WindowClass(IntPtr handle)
    {
        var value = new StringBuilder(256);
        _ = GetClassName(handle, value, value.Capacity);
        return value.ToString();
    }
    private static string WindowTitle(IntPtr handle)
    {
        var value = new StringBuilder(512);
        _ = GetWindowText(handle, value, value.Capacity);
        return value.ToString();
    }
    private delegate bool WindowCallback(IntPtr handle, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder value, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr handle, StringBuilder value, int count);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr handle, IntPtr hdc, uint flags);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        internal int Left; internal int Top; internal int Right; internal int Bottom;
    }

    private sealed record RuleDialogEvidence(string[] EnabledRules, bool AllReadBackChecked, string Interaction, bool FocusRequired, bool GlobalInput, bool Pixels, string VisualArtifactPath, string CaptureStage);
    private sealed record RuleCheckFinding(string Component, string Severity, string Message);

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
