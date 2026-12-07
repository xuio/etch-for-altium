using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using DXP;
using System.Text;
using System.Text.Json;

namespace Etch.Plugin;

/// <summary>
/// Altium's Import Wizard (<c>ImporterManager:RunImporterManagerDialog</c>, the File menu's "Import Wizard"):
/// building blocks for a page-by-page driver (not wired to an action yet; KiCad is still refused). The wizard
/// is one process-owned top-level window whose pages change in place. It is owned through an
/// <see cref="ActionDialogPolicy"/> session with deferred declarations of its audited structures, so the
/// dialog policy monitor delegates it to the action; any other window is never pressed and fails the action. Controls are found by exact
/// class and caption (Win32) or automation id / name (UI Automation); there are no coordinates, global input,
/// clipboard or focus changes.
/// </summary>
internal static class ImportWizardDriver
{
    internal const string Process = "ImporterManager:RunImporterManagerDialog";
    internal const string Title = "Import Wizard";
    internal const string WindowClass = "TImporterManagerForm";
    /// <summary>Audited start-page structure (config/dialog-structural-identities.json).</summary>
    internal const string StartPageIdentity = "sha256:88f59a876a6ad32f276d8378149baee20fbc62710cc3fa953e4345a46134c2a5";
    internal const string NextCaption = "&Next";
    /// <summary>Deferred: the session never presses it; the declaration makes the dialog policy monitor
    /// delegate the wizard window to this action, and any other window still fails the action.</summary>
    internal static ActionDialogPolicy.Allow Declaration => new(StartPageIdentity, WindowClass, Title, "TXPBitBtn", NextCaption,
        ActionDialogPolicy.ControlActivation.ExactControlMouse, Deferred: true);
    /// <summary>Audited structure of the Yes/No "Confirm" message Altium shows after the wizard's Cancel.
    /// Deferred: handled only by <see cref="Cancel"/>, only when it is owned by the wizard window.</summary>
    internal const string CancelConfirmIdentity = "sha256:60f9e9ff0dbddd1e414370028fd7d251eb0925c2f2a0473951653186931fc8bb";
    internal static ActionDialogPolicy.Allow CancelConfirm => new(CancelConfirmIdentity, "TMessageForm", "Confirm", "TXPBitBtn", "&Yes",
        ActionDialogPolicy.ControlActivation.ExactControlMouse, Deferred: true);
    private const uint BmClick = 0x00f5;
    private const uint WmClose = 0x0010;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private static readonly object Gate = new();
    private static Armed? Active;

    internal sealed class Armed : IDisposable
    {
        internal readonly string Action;
        internal readonly DateTimeOffset Deadline;
        internal readonly string? RequiredClass;
        internal readonly HashSet<nint> Baseline;
        internal nint Window;
        internal readonly ConcurrentQueue<object> Foreign = new();

        internal Armed(string action, TimeSpan timeout, string? requiredClass)
        {
            Action = action;
            Deadline = DateTimeOffset.UtcNow + timeout;
            RequiredClass = requiredClass;
            Baseline = OwnTopLevel().ToHashSet();
        }

        public void Dispose()
        {
            lock (Gate)
                if (ReferenceEquals(Active, this))
                    Active = null;
        }
    }

    internal static Armed Arm(string action, TimeSpan timeout, string? requiredClass)
    {
        var armed = new Armed(action, timeout, requiredClass);
        lock (Gate)
        {
            if (Active is not null)
            {
                armed.Dispose();
                throw new ApiException(409, "IMPORT_WIZARD_SESSION_ACTIVE", Active.Action);
            }
            Active = armed;
        }
        return armed;
    }

    /// <summary>Driver side: claims the one wizard window of this session (exact title, own process,
    /// top level, new since arming, exact class once mapped).</summary>
    internal static bool Claim(Armed armed, nint window)
    {
        lock (Gate)
        {
            if (DateTimeOffset.UtcNow > armed.Deadline || TextOf(window) != Title || armed.Baseline.Contains(window) || !OwnTopLevelWindow(window))
                return false;
            if (armed.RequiredClass is not null && ClassOf(window) != armed.RequiredClass)
                return false;
            // A page change may hide the form or give it a new handle; the old one must be gone first.
            if (armed.Window != 0 && armed.Window != window && IsWindow(armed.Window) && IsWindowVisible(armed.Window))
                return false;
            armed.Window = window;
            return true;
        }
    }

    private static bool OwnTopLevelWindow(nint window)
    {
        _ = GetWindowThreadProcessId(window, out var owner);
        return owner == Environment.ProcessId && GetAncestor(window, 2) == window;
    }

    // ---------------------------------------------------------------- page capture

    internal sealed record Control(string Path, string Class, string Text, int Id, bool Visible, bool Enabled, [property: System.Text.Json.Serialization.JsonIgnore] nint Handle);
    internal sealed record UiElement(string Path, string Type, string Class, string Name, string AutomationId);
    internal sealed record Page(string Class, string Title, string Signature, Control[] Controls, UiElement[] Elements, string AutomationStatus);

    internal static Page Capture(nint window, bool privateText = false)
    {
        var controls = new List<Control>();
        Walk(window, "", controls, privateText);
        var (status, elements) = DialogAutomationCapture.Descendants(window);
        var ui = elements.Select(element => new UiElement(element.Path, element.ControlType, element.ClassName, PublicText(element.Name, privateText), element.AutomationId)).ToArray();
        // The page signature: visible controls only (class, caption of buttons/labels, id).
        var signature = string.Join("\n", controls.Where(value => value.Visible).Select(value => value.Class + "|" + (IsCaption(value.Class) ? value.Text : "") + "|" + value.Id));
        return new Page(ClassOf(window), TextOf(window), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(signature))).ToLowerInvariant()[..16], controls.ToArray(), ui, status);
    }

    private static void Walk(nint parent, string parentPath, List<Control> output, bool privateText)
    {
        var children = new List<nint>();
        _ = EnumChildWindows(parent, (window, _) => { if (GetParent(window) == parent) children.Add(window); return true; }, 0);
        for (var index = 0; index < children.Count; index++)
        {
            var child = children[index];
            var path = parentPath.Length == 0 ? index.ToString() : parentPath + "/" + index;
            var className = ClassOf(child);
            output.Add(new Control(path, className, IsCaption(className) || privateText ? PublicText(TextOf(child), privateText) : TextOf(child).Length == 0 ? "" : DialogPrivacy.Redacted,
                GetDlgCtrlID(child), IsWindowVisible(child), IsWindowEnabled(child), child));
            Walk(child, path, output, privateText);
        }
    }

    private static bool IsCaption(string className) =>
        className.Contains("Button", StringComparison.OrdinalIgnoreCase) || className.Contains("Btn", StringComparison.Ordinal) ||
        className.Contains("Label", StringComparison.OrdinalIgnoreCase) || className.Contains("CheckBox", StringComparison.OrdinalIgnoreCase) ||
        className.Contains("Radio", StringComparison.OrdinalIgnoreCase) || className.Contains("GroupBox", StringComparison.OrdinalIgnoreCase) ||
        className.Contains("Panel", StringComparison.OrdinalIgnoreCase) || className.Contains("Static", StringComparison.OrdinalIgnoreCase);

    private static string PublicText(string text, bool privateText) => privateText ? text : DialogPrivacy.PublicText(text);

    /// <summary>Fail fast: a new visible window (other than the wizard) is recorded and closed unpressed.</summary>
    internal static ConcurrentQueue<object> StopOnForeign(Armed armed, nint window, List<string> actions)
    {
        foreach (var other in OwnTopLevel().Where(value => value != window && !armed.Baseline.Contains(value) && IsWindowVisible(value)))
        {
            RecordForeign(armed, other);
            _ = PostMessage(other, WmClose, 0, 0);
            actions.Add("foreign-closed:" + ClassOf(other));
        }
        return armed.Foreign;
    }

    /// <summary>Selects (or checks) the one visible list/tree/check item whose UI Automation name
    /// contains <paramref name="text"/>; returns a short receipt. Nothing happens when it is not unique.</summary>
    internal static string SelectItem(nint window, string text)
    {
        var (_, elements) = DialogAutomationCapture.Descendants(window);
        var items = elements.Where(element => element.Name.Contains(text, StringComparison.Ordinal) &&
            (element.ControlType.EndsWith("ListItem", StringComparison.Ordinal) || element.ControlType.EndsWith("TreeItem", StringComparison.Ordinal) ||
             element.ControlType.EndsWith("CheckBox", StringComparison.Ordinal) || element.ControlType.EndsWith("DataItem", StringComparison.Ordinal))).ToArray();
        if (items.Length != 1)
            return "not-unique:" + items.Length;
        var native = items[0].Native;
        if (native.TryGetCurrentPattern(System.Windows.Automation.TogglePattern.Pattern, out var toggle))
        {
            var pattern = (System.Windows.Automation.TogglePattern)toggle;
            if (pattern.Current.ToggleState != System.Windows.Automation.ToggleState.On) pattern.Toggle();
            return "toggled:" + items[0].ControlType;
        }
        if (native.TryGetCurrentPattern(System.Windows.Automation.SelectionItemPattern.Pattern, out var selection))
        {
            ((System.Windows.Automation.SelectionItemPattern)selection).Select();
            return "selected:" + items[0].ControlType;
        }
        return "no-pattern:" + items[0].ControlType;
    }

    // ---------------------------------------------------------------- shared steps

    internal static async Task<nint> WaitWindow(Armed armed, TimeSpan? limit = null)
    {
        var until = limit is { } value ? DateTimeOffset.UtcNow + value : armed.Deadline;
        while (DateTimeOffset.UtcNow < until && DateTimeOffset.UtcNow < armed.Deadline)
        {
            if (armed.Window != 0 && IsWindow(armed.Window) && IsWindowVisible(armed.Window)) return armed.Window;
            // The monitor normally delegates first; claim it directly when it has not looked yet.
            foreach (var window in OwnTopLevel().Where(value => !armed.Baseline.Contains(value) && IsWindowVisible(value)))
            {
                if (Claim(armed, window)) return window;
                RecordForeign(armed, window);
            }
            await Task.Delay(50).ConfigureAwait(false);
        }
        return 0;
    }

    /// <summary>Records (once) a visible own window that is not the wizard; it is never pressed.</summary>
    internal static void RecordForeign(Armed armed, nint window)
    {
        if (window == armed.Window || armed.Baseline.Contains(window) || !IsWindowVisible(window)) return;
        lock (armed.Baseline)
        {
            if (!armed.Baseline.Add(window)) return;
        }
        Page? content = null;
        try { content = Capture(window); } catch { }
        armed.Foreign.Enqueue(new { window_class = ClassOf(window), title = DialogPrivacy.PublicText(TextOf(window)), handle = window.ToInt64(),
            owner_is_wizard = armed.Window != 0 && GetWindow(window, 4) == armed.Window, content });
    }

    internal static void ScanForeign(Armed armed)
    {
        foreach (var window in OwnTopLevel().Where(value => value != armed.Window && !armed.Baseline.Contains(value) && IsWindowVisible(value)))
            RecordForeign(armed, window);
    }

    /// <summary>Waits until the page differs from <paramref name="previous"/> and is stable for 400 ms (bounded 8 s).</summary>
    internal static async Task<Page> Settle(nint window, string? previous, bool privateText = false)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
        Page page = Capture(window, privateText);
        var stableSince = DateTimeOffset.UtcNow;
        while (DateTimeOffset.UtcNow < deadline && IsWindow(window))
        {
            await Task.Delay(150).ConfigureAwait(false);
            var again = Capture(window, privateText);
            if (again.Signature != page.Signature) { page = again; stableSince = DateTimeOffset.UtcNow; continue; }
            if (page.Signature != previous && DateTimeOffset.UtcNow - stableSince > TimeSpan.FromMilliseconds(400)) break;
        }
        return page;
    }

    internal static Control? FindButton(Page page, string caption)
    {
        var matches = page.Controls.Where(value => value.Visible && IsCaption(value.Class) && value.Text == caption).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    /// <summary>BM_CLICK; when the page does not change within 2 s, the same exact control's
    /// client-centre mouse messages (Altium XP buttons that ignore BM_CLICK).</summary>
    internal static string Press(nint control, string pageSignature, nint window)
    {
        _ = PostMessage(control, BmClick, 0, 0);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (DateTimeOffset.UtcNow < deadline)
        {
            Thread.Sleep(100);
            if (!IsWindow(window) || !IsWindow(control) || Capture(window).Signature != pageSignature) return "BM_CLICK";
        }
        if (!GetClientRect(control, out var rect)) return "BM_CLICK_NO_EFFECT";
        var point = (nint)((((rect.Bottom - rect.Top) / 2) << 16) | ((rect.Right - rect.Left) / 2 & 0xffff));
        _ = PostMessage(control, WmLButtonDown, 1, point);
        _ = PostMessage(control, WmLButtonUp, 0, point);
        return "EXACT_CONTROL_MOUSE";
    }

    /// <summary>Cancel: the wizard's own Cancel button, then only the Yes/No "Confirm" that the wizard
    /// itself owns (audited structure, deferred declaration, pressed by the dialog session after the
    /// monitor's independent acknowledgement). Any other window is closed unpressed.</summary>
    internal static async Task<string> Cancel(Armed armed, nint window, ActionDialogPolicy.Driver session)
    {
        if (!IsWindow(window) || !IsWindowVisible(window)) return "closed";
        var page = Capture(window);
        var cancel = FindButton(page, "Cancel");
        if (!IsWindowEnabled(window))
        {
            _ = PostMessage(window, WmClose, 0, 0);
            return "wizard-disabled-by-modal-child:WM_CLOSE";
        }
        if (cancel is null || !cancel.Enabled)
        {
            _ = PostMessage(window, WmClose, 0, 0);
            return "cancel-unavailable:WM_CLOSE";
        }
        _ = PostMessage(cancel.Handle, BmClick, 0, 0);
        var confirmed = false;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (IsWindow(window) && IsWindowVisible(window) && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50).ConfigureAwait(false);
            foreach (var other in OwnTopLevel().Where(value => value != window && !armed.Baseline.Contains(value) && IsWindowVisible(value)))
            {
                if (!confirmed && ClassOf(other) == "TMessageForm" && TextOf(other) == "Confirm" && GetWindow(other, 4) == window)
                {
                    lock (armed.Baseline) armed.Baseline.Add(other);
                    confirmed = true;
                    await session.HandleDeclared(other, CancelConfirm).ConfigureAwait(false);
                    continue;
                }
                RecordForeign(armed, other);
                _ = PostMessage(other, WmClose, 0, 0);
            }
        }
        if (IsWindow(window) && IsWindowVisible(window))
        {
            _ = PostMessage(window, WmClose, 0, 0);
            return "cancel-not-closed:WM_CLOSE";
        }
        return confirmed ? "cancel+confirm-yes" : "cancel";
    }

    internal static List<nint> OwnTopLevel()
    {
        var result = new List<nint>();
        _ = EnumWindows((window, parameter) =>
        {
            _ = GetWindowThreadProcessId(window, out var owner);
            if (owner == (uint)Environment.ProcessId) result.Add(window);
            return true;
        }, 0);
        return result;
    }

    internal static string TextOf(nint window)
    {
        var length = GetWindowTextLength(window);
        if (length <= 0) return "";
        var value = new StringBuilder(length + 1);
        _ = GetWindowText(window, value, value.Capacity);
        return value.ToString();
    }

    internal static string ClassOf(nint window)
    {
        var value = new StringBuilder(256);
        _ = GetClassName(window, value, value.Capacity);
        return value.ToString();
    }

    [StructLayout(LayoutKind.Sequential)] internal struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool WindowCallback(nint window, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, WindowCallback callback, nint parameter);
    [DllImport("user32.dll")] private static extern nint GetParent(nint window);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] internal static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] internal static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(nint window);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] internal static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
}
