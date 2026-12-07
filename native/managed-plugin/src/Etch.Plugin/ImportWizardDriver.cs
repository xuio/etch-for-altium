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
/// class and caption (Win32) or automation id / name (UI Automation). The only coordinates are an importer row's
/// centre from its UI Automation rectangle, posted as that exact tree list's own mouse messages; there is no global
/// input, clipboard or focus change. The wizard never answers a message box: any other window is closed unpressed.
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
    /// <summary>The importer row KiCad needs on the type page (exact node text).</summary>
    internal const string KiCadRow = "KiCad Design Files";
    /// <summary>Policy: the wizard never answers a message box. Any "Confirm" or other window that appears while
    /// the wizard runs is closed unpressed (WM_CLOSE), the wizard is cancelled and the action fails.</summary>
    internal const string ForeignWindowPolicy = "close-unpressed-cancel-fail";
    private const uint BmClick = 0x00f5;
    private const uint WmClose = 0x0010;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint VkHome = 0x24;
    private const uint VkDown = 0x28;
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

    /// <summary>The importer rows of the type page's tree list ("Grid_Importer"), in display order, with
    /// their UI Automation selection state. Empty when the page is not the type page.</summary>
    internal sealed record Row(string Name, bool Selected, bool Focused, System.Windows.Automation.AutomationElement Native);

    internal static Row[] ImporterRows(nint window)
    {
        var (_, elements) = DialogAutomationCapture.Descendants(window);
        if (elements.Count(element => element.ClassName == "TdxTreeList" && element.AutomationId == "Grid_Importer") != 1) return [];
        return elements.Where(element => element.ClassName == "TdxTreeListTextNode" && element.AutomationId == "TreeNode " + element.Name)
            .Select(element =>
            {
                var selected = element.Native.TryGetCurrentPattern(System.Windows.Automation.SelectionItemPattern.Pattern, out var pattern) &&
                    ((System.Windows.Automation.SelectionItemPattern)pattern).Current.IsSelected;
                bool focused;
                try { focused = element.Native.Current.HasKeyboardFocus; } catch { focused = false; }
                return new Row(element.Name, selected, focused, element.Native);
            }).ToArray();
    }

    /// <summary>The one selected importer row's exact text, or null when none or several are selected.</summary>
    internal static string? SelectedRow(nint window)
    {
        var selected = ImporterRows(window).Where(row => row.Selected).ToArray();
        return selected.Length == 1 ? selected[0].Name : null;
    }

    /// <summary>Moves the tree list's focused row to the exact importer row <paramref name="text"/> with the tree
    /// list's own input: "mouse" posts the exact control's mouse messages at the centre of the row's UI Automation
    /// rectangle; "keys" posts Home, then Down to the row's display index. UI Automation's Select() is not used: the
    /// tree list does not move its focused row for it. The caller must check <see cref="SelectedRow"/> afterwards.</summary>
    internal static string SelectRow(nint window, string text, string route)
    {
        var rows = ImporterRows(window);
        var index = Array.FindIndex(rows, row => row.Name == text);
        if (index < 0 || rows.Count(row => row.Name == text) != 1) return "row-not-unique";
        var page = Capture(window);
        var trees = page.Controls.Where(value => value.Visible && value.Class == "TdxTreeList").ToArray();
        if (trees.Length != 1) return "tree-not-unique:" + trees.Length;
        var tree = trees[0].Handle;
        if (route == "keys")
        {
            PostKey(tree, VkHome);
            for (var step = 0; step < index; step++) PostKey(tree, VkDown);
            return "keys:home+down*" + index;
        }
        NativePoint point;
        try
        {
            var bounds = rows[index].Native.Current.BoundingRectangle;
            if (bounds.IsEmpty || bounds.Width < 2 || bounds.Height < 2) return "row-rect-empty";
            point = new NativePoint { X = (int)(bounds.Left + bounds.Width / 2), Y = (int)(bounds.Top + bounds.Height / 2) };
        }
        catch (Exception error) { return "row-rect-unavailable:" + error.GetType().Name; }
        if (!ScreenToClient(tree, ref point) || !GetClientRect(tree, out var client) || point.X < 0 || point.Y < 0 || point.X >= client.Right || point.Y >= client.Bottom)
            return "row-outside-tree";
        var lParam = (nint)((point.Y << 16) | (point.X & 0xffff));
        _ = PostMessage(tree, WmLButtonDown, 1, lParam);
        _ = PostMessage(tree, WmLButtonUp, 0, lParam);
        return "mouse:" + point.X + "," + point.Y;
    }

    private static void PostKey(nint control, uint key)
    {
        var scan = MapVirtualKey(key, 0);
        _ = PostMessage(control, WmKeyDown, (nint)key, (nint)(1 | (scan << 16) | (1 << 24)));
        _ = PostMessage(control, WmKeyUp, (nint)key, (nint)(1 | (scan << 16) | (1 << 24) | (3u << 30)));
    }

    /// <summary>Hard pre-Next check: the selected row must read back exactly as <paramref name="text"/>.</summary>
    internal static bool RowIs(nint window, string text) => SelectedRow(window) == text;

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

    /// <summary>Cancel: the wizard's own Cancel button (BM_CLICK can be ignored, so the exact control's mouse
    /// messages follow). The wizard shows no confirmation on Cancel; any window that appears instead (a
    /// "Confirm" included) is recorded and closed unpressed with WM_CLOSE. Nothing in it is ever pressed.</summary>
    internal static async Task<string> Cancel(Armed armed, nint window)
    {
        if (!IsWindow(window) || !IsWindowVisible(window)) return "closed";
        var foreign = CloseForeign(armed, window);
        if (!IsWindowEnabled(window))
        {
            _ = PostMessage(window, WmClose, 0, 0);
            return "wizard-disabled-by-modal-child:WM_CLOSE" + foreign;
        }
        var page = Capture(window);
        var cancel = FindButton(page, "Cancel");
        if (cancel is null || !cancel.Enabled)
        {
            _ = PostMessage(window, WmClose, 0, 0);
            return "cancel-unavailable:WM_CLOSE" + foreign;
        }
        var route = PressExactControl(cancel.Handle, window);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (IsWindow(window) && IsWindowVisible(window) && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50).ConfigureAwait(false);
            foreign += CloseForeign(armed, window);
        }
        if (IsWindow(window) && IsWindowVisible(window))
        {
            _ = PostMessage(window, WmClose, 0, 0);
            return "cancel-not-closed:WM_CLOSE" + foreign;
        }
        return "cancel:" + route + foreign;
    }

    /// <summary>Every visible own top-level window other than the wizard (new since arming) is recorded and
    /// closed unpressed; returns a receipt suffix ("" when there was none).</summary>
    internal static string CloseForeign(Armed armed, nint window)
    {
        var receipt = "";
        foreach (var other in OwnTopLevel().Where(value => value != window && !armed.Baseline.Contains(value) && IsWindowVisible(value)))
        {
            RecordForeign(armed, other);
            _ = PostMessage(other, WmClose, 0, 0);
            receipt += "+foreign-closed-unpressed:" + ClassOf(other);
        }
        return receipt;
    }

    /// <summary>The exact control's client-centre mouse messages (Altium XP buttons ignore BM_CLICK on Cancel).</summary>
    private static string PressExactControl(nint control, nint window)
    {
        _ = PostMessage(control, BmClick, 0, 0);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (DateTimeOffset.UtcNow < deadline)
        {
            Thread.Sleep(100);
            if (!IsWindow(window) || !IsWindowVisible(window)) return "BM_CLICK";
        }
        if (!GetClientRect(control, out var rect)) return "BM_CLICK_NO_EFFECT";
        var point = (nint)((((rect.Bottom - rect.Top) / 2) << 16) | ((rect.Right - rect.Left) / 2 & 0xffff));
        _ = PostMessage(control, WmLButtonDown, 1, point);
        _ = PostMessage(control, WmLButtonUp, 0, point);
        return "EXACT_CONTROL_MOUSE";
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
    [StructLayout(LayoutKind.Sequential)] internal struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint window, ref NativePoint point);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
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
