using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Etch.Plugin;

/// <summary>CAMtastic-only process-owned dialog census used to establish a build-bound control fingerprint.</summary>
internal sealed class CamBitmapDialogDriver : IDisposable
{
    private const uint WmClose = 0x0010;
    private readonly CancellationTokenSource stop = new();
    private readonly Task<CamDialogProbeResult> task;
    private readonly HashSet<nint> initialWindows;
    private nint observed;

    private CamBitmapDialogDriver(TimeSpan timeout)
    {
        initialWindows = OwnedTopLevelWindows().Select(row => row.Handle).ToHashSet();
        task = Task.Run(() => Observe(timeout));
    }

    internal static CamBitmapDialogDriver ObserveAndDismiss(TimeSpan timeout) => new(timeout);

    internal CamDialogProbeResult Complete(TimeSpan timeout)
    {
        try
        {
            if (Task.WhenAny(task, Task.Delay(timeout)).GetAwaiter().GetResult() != task)
            {
                stop.Cancel();
                DismissAnyObserved();
                throw new ApiException(504, "CAM_DIALOG_PROBE_TIMEOUT", "CAMtastic did not expose a new process-owned modal window before the timeout.");
            }
        }
        catch
        {
            stop.Cancel();
            DismissAnyObserved();
            throw;
        }
        return task.GetAwaiter().GetResult();
    }

    internal void DismissAnyObserved()
    {
        if (observed != IntPtr.Zero && IsWindow(observed))
            _ = PostMessage(observed, WmClose, IntPtr.Zero, IntPtr.Zero);
        foreach (var row in OwnedTopLevelWindows().Where(row => !initialWindows.Contains(row.Handle) && LooksCamExportRelated(row.Title)))
            _ = PostMessage(row.Handle, WmClose, IntPtr.Zero, IntPtr.Zero);
    }

    private async Task<CamDialogProbeResult> Observe(TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline && !stop.IsCancellationRequested)
        {
            var candidate = OwnedTopLevelWindows().FirstOrDefault(row => !initialWindows.Contains(row.Handle) && row.Visible && LooksCamExportRelated(row.Title));
            if (candidate is not null)
            {
                observed = candidate.Handle;
                var fingerprint = Fingerprint(candidate.Handle);
                if (!PostMessage(candidate.Handle, WmClose, IntPtr.Zero, IntPtr.Zero))
                    throw new ApiException(422, "CAM_DIALOG_DISMISS_FAILED", "Could not dismiss the observed CAMtastic dialog after fingerprinting.", fingerprint);
                var closeDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
                while (IsWindow(candidate.Handle) && DateTimeOffset.UtcNow < closeDeadline)
                    await Task.Delay(20, stop.Token).ConfigureAwait(false);
                if (IsWindow(candidate.Handle))
                    throw new ApiException(422, "CAM_DIALOG_REMAINED_OPEN", "Observed CAMtastic dialog ignored WM_CLOSE.", fingerprint);
                return new CamDialogProbeResult(fingerprint, "WM_CLOSE", DateTimeOffset.UtcNow, GetForegroundWindow().ToInt64(), Process.GetCurrentProcess().MainWindowHandle.ToInt64());
            }
            await Task.Delay(15, stop.Token).ConfigureAwait(false);
        }
        throw new ApiException(504, "CAM_DIALOG_NOT_FOUND", "No new process-owned CAMtastic dialog was observed.");
    }

    internal static CamWindowFingerprint Fingerprint(IntPtr window)
    {
        var controls = new List<CamControlFingerprint>();
        EnumerateChildren(window, "", controls);
        return new CamWindowFingerprint(Class(window), DialogPrivacy.PublicText(Text(window)), GetDlgCtrlID(window), Style(window), ExtendedStyle(window), IsWindowVisible(window), IsWindowEnabled(window), controls);
    }

    private static void EnumerateChildren(IntPtr parent, string parentPath, List<CamControlFingerprint> output)
    {
        var children = new List<IntPtr>();
        _ = EnumChildWindows(parent, (window, _) => { if (GetParent(window) == parent) children.Add(window); return true; }, IntPtr.Zero);
        for (var index = 0; index < children.Count; index++)
        {
            var child = children[index];
            var path = string.IsNullOrEmpty(parentPath) ? index.ToString() : parentPath + "/" + index;
            output.Add(new CamControlFingerprint(path, Class(child), PublicControlText(Class(child), Text(child)), GetDlgCtrlID(child), Style(child), ExtendedStyle(child), IsWindowVisible(child), IsWindowEnabled(child)));
            EnumerateChildren(child, path, output);
        }
    }

    /// <summary>Button captions are structure; any other control text (a Save As dialog's address bar,
    /// file name or folder list) is withheld from the result and its errors.</summary>
    private static string PublicControlText(string className, string text) =>
        className.Contains("Button", StringComparison.OrdinalIgnoreCase) || className.Contains("Btn", StringComparison.Ordinal)
            ? DialogPrivacy.PublicText(text) : text.Length == 0 ? "" : DialogPrivacy.Redacted;

    internal static List<OwnedWindow> OwnedTopLevelWindows()
    {
        var result = new List<OwnedWindow>();
        _ = EnumWindows((window, parameter) =>
        {
            _ = GetWindowThreadProcessId(window, out var owner);
            if (owner == (uint)Environment.ProcessId)
                result.Add(new OwnedWindow(window, Text(window), Class(window), IsWindowVisible(window), IsWindowEnabled(window)));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static bool LooksCamExportRelated(string title) => title.Contains("Export Bitmap", StringComparison.OrdinalIgnoreCase) || title.Contains("Save As", StringComparison.OrdinalIgnoreCase);
    private static string Text(IntPtr window)
    {
        var length = GetWindowTextLength(window);
        if (length <= 0)
            return "";
        var value = new StringBuilder(length + 1);
        _ = GetWindowText(window, value, value.Capacity);
        return value.ToString();
    }
    private static string Class(IntPtr window)
    {
        var value = new StringBuilder(256);
        _ = GetClassName(window, value, value.Capacity);
        return value.ToString();
    }
    private static long Style(IntPtr window) => GetWindowLongPtr(window, -16).ToInt64();
    private static long ExtendedStyle(IntPtr window) => GetWindowLongPtr(window, -20).ToInt64();
    public void Dispose()
    {
        stop.Cancel();
        DismissAnyObserved();
        try
        {
            task.Wait(500);
        }
        catch { }
        stop.Dispose();
    }

    internal sealed record OwnedWindow(IntPtr Handle, string Title, string Class, bool Visible, bool Enabled);
    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
}

internal sealed record CamDialogProbeResult(CamWindowFingerprint Dialog, string Dismissal, DateTimeOffset CompletedUtc, long ForegroundWindow, long AltiumMainWindow);
internal sealed record CamWindowFingerprint(string Class, string Title, int ControlId, long Style, long ExtendedStyle, bool Visible, bool Enabled, IReadOnlyList<CamControlFingerprint> Controls);
internal sealed record CamControlFingerprint(string Path, string Class, string Text, int ControlId, long Style, long ExtendedStyle, bool Visible, bool Enabled);
