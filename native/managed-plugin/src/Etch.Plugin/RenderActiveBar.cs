using System;
using System.Collections.Generic;
using System.Drawing;
using DXP;

namespace Etch.Plugin;

/// <summary>SchDoc highlight captures with the Active Bar hidden for the capture only.
/// The Schematic editor's Active Bar (window class TDxpSideBar) floats over the top of the canvas, so a canvas
/// capture of a highlighted sheet is refused RENDER_CANVAS_OBSCURED while it shows (the vector export does not
/// draw Altium's filter highlight). The route is Altium's own View -> Toolbars -> Active Bar entry, which Altium
/// builds at runtime (PLClient:ViewToolsMenuToolbar_N in the installed menu resources). It is read through the public
/// GUI manager (process launcher info of those entries, the Toolbars menu's action list), read-only, and the
/// entry's own process and parameters are dispatched through NativeProcessPolicy (else the entry's own action item is
/// executed). A fixed <c>Client:CustomizeResources ... ID=TopBarSchematic</c> toggle had no effect on 26.12.
/// The scope records whether the bar covers the canvas, toggles it only then, and always toggles it back the same
/// way (<see cref="ActiveBarScope.Restore"/> in a finally block, also after a failed capture), then reads back that
/// the bar covers the canvas again. The readback only reads window class, visibility and position; no window is
/// shown, hidden or sent a message by this code. No action dialog allow-list is declared, so any dialog meets the
/// global dialog monitor, which blocks unknown dialogs for the operator and never confirms them.</summary>
internal static partial class RenderActions
{
    internal const string ActiveBarWindowClass = "TDxpSideBar";
    internal const string ActiveBarCaption = "Active Bar";
    internal const string ToolbarsMenuLauncher = "PLClient:ViewToolsMenuToolbar_";
    internal static readonly string[] ToolbarsMenuTrees = ["MNToolbarsMenu_Sch", "MNSch_Toolbars", "MNToolbarsMenu"];

    internal static bool IsActiveBarCaption(string? caption) =>
        caption is not null && string.Equals(caption.Replace("&", "").Trim(), ActiveBarCaption, StringComparison.OrdinalIgnoreCase);

    /// <summary>The runtime Toolbars-menu entry for the Active Bar: its process + parameters, or its action item.</summary>
    internal sealed record ActiveBarRoute(string Source, string? Id, string? Command, string? Parameters, RT_ClientServerInterface.IExternalActionItem? Item);

    internal sealed class ActiveBarScope
    {
        private readonly IClient client;
        private readonly Rectangle canvas;
        private readonly int before;
        private bool toggled;
        private ActiveBarRoute? route;
        private readonly List<object> steps = [];
        private readonly List<object> probe = [];
        private object? useActiveBarOption;
        internal bool Hidden { get; private set; }
        internal bool? Restored { get; private set; }

        private ActiveBarScope(IClient client, Rectangle canvas)
        {
            this.client = client;
            this.canvas = canvas;
            before = ActiveBarWindowsOver(canvas).Length;
        }

        /// <summary>Records the state and hides the bar when it covers the canvas. Never throws: a failed hide
        /// leaves the bar as it was and the capture refuses RENDER_CANVAS_OBSCURED as before.</summary>
        internal static ActiveBarScope Hide(IClient client)
        {
            var scope = new ActiveBarScope(client, EditorCanvasOf(client, "schdoc").Rect);
            if (scope.before == 0)
                return scope;
            scope.useActiveBarOption = ReadUseActiveBarOption(client);
            try
            {
                scope.route = FindActiveBarRoute(client, scope.probe);
            }
            catch (Exception error) { scope.probe.Add(new { error = error.Message }); }
            if (scope.route is null || !scope.Toggle("hide"))
                return scope;   // no entry, or the dispatch failed: nothing was toggled
            scope.toggled = true;
            scope.Hidden = scope.WaitFor(0);
            scope.steps.Add(new { step = "hide_readback", active_bar_windows_over_canvas = ActiveBarWindowsOver(scope.canvas).Length });
            return scope;
        }

        /// <summary>Toggles the bar back when this scope toggled it and reads back that it covers the canvas as
        /// before. Idempotent; never throws (the caller checks <see cref="Restored"/>).</summary>
        internal void Restore()
        {
            if (Restored is not null)
                return;
            if (!toggled)
            {
                Restored = true;
                return;
            }
            Restored = Toggle("restore") && WaitFor(before);
            steps.Add(new { step = "restore_readback", active_bar_windows_over_canvas = ActiveBarWindowsOver(canvas).Length });
        }

        internal object Receipt => new
        {
            window_class = ActiveBarWindowClass,
            route = route is null ? null : new { source = route.Source, id = route.Id, process = route.Command, parameters = route.Parameters },
            covered_canvas_before = before > 0,
            hidden_for_capture = Hidden,
            toggled,
            restored = Restored,
            steps,
            toolbar_menu_probe = probe,
            use_active_bar_option = useActiveBarOption
        };

        /// <summary>One dispatch of the entry: its process through NativeProcessPolicy (RunProcess), else its own
        /// action item. Never throws.</summary>
        private bool Toggle(string step)
        {
            Exception? failure = null;
            bool? executed = null;
            try
            {
                if (route!.Command is { Length: > 0 } command)
                    RunProcess(client, command, route.Parameters ?? "");
                else
                    executed = route.Item!.Execute();
            }
            catch (Exception error) { failure = error; }
            steps.Add(new { step, dispatched = failure is null && executed != false, executed, error = failure?.Message });
            return failure is null && executed != false;
        }

        /// <summary>Pumps until the number of Active Bar windows over the canvas equals <paramref name="expected"/>
        /// (up to 1.5 s; the bar repaints asynchronously after the toggle).</summary>
        private bool WaitFor(int expected)
        {
            var until = Environment.TickCount64 + 1500;
            do
            {
                Pump(50);
                if (ActiveBarWindowsOver(canvas).Length == expected)
                    return true;
            } while (Environment.TickCount64 < until);
            return false;
        }
    }

    /// <summary>Reads Altium's runtime Toolbars menu (read-only): the process launcher info of each
    /// PLClient:ViewToolsMenuToolbar_N entry, then the action items of the Toolbars menu trees. Every entry seen is
    /// recorded in <paramref name="probe"/>. Returns the Active Bar entry with a process (preferred) or an action item.</summary>
    private static ActiveBarRoute? FindActiveBarRoute(IClient client, List<object> probe)
    {
        var gui = IClientHelper.GetGUIManager(client);
        if (gui is null)
        {
            probe.Add(new { error = "no GUI manager" });
            return null;
        }
        ActiveBarRoute? found = null;
        for (var index = 1; index <= 16; index++)
        {
            var id = ToolbarsMenuLauncher + index;
            try
            {
                if (gui.Internal_GetProcessLauncherInfoByID(id) is not RT_ClientServerInterface.IProcessLauncherInfo info)
                    continue;
                var caption = info.GetCaption();
                var command = info.GetServerCommand();
                var parameters = info.GetParameters();
                probe.Add(new { source = "process_launcher", id, caption, process = command, parameters });
                if (found is null && IsActiveBarCaption(caption) && !string.IsNullOrWhiteSpace(command) && command.Contains(':'))
                    found = new("process_launcher", id, command, parameters, null);
            }
            catch (Exception error) { probe.Add(new { source = "process_launcher", id, error = error.Message }); }
        }
        foreach (var tree in ToolbarsMenuTrees)
        {
            try
            {
                if (gui.Internal_GetActionListFromTree(tree) is not RT_ClientServerInterface.IExternalActionItemList list)
                {
                    probe.Add(new { source = "action_list", id = tree, items = (object?)null });
                    continue;
                }
                var items = new List<object>();
                void Visit(RT_ClientServerInterface.IExternalActionItem item, string path)
                {
                    var caption = item.GetCaption();
                    var visible = item.GetVisible();
                    var children = item.GetActionItemCount();
                    items.Add(new { path, caption, visible, enabled = item.GetEnabled(), children });
                    if (found is null && IsActiveBarCaption(caption) && visible)
                        found = new("action_item", tree + "/" + path, null, null, item);
                    for (var child = 0; child < Math.Min(children, 32) && items.Count < 64; child++)
                        if (item.GetActionItem(child) is { } next)
                            Visit(next, path + "/" + child);
                }
                for (var index = 0; index < 32 && items.Count < 64; index++)
                {
                    RT_ClientServerInterface.IExternalActionItem? item;
                    try { item = list.GetActionItem(index); }
                    catch { break; }
                    if (item is null)
                        break;
                    Visit(item, index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                probe.Add(new { source = "action_list", id = tree, items });
            }
            catch (Exception error) { probe.Add(new { source = "action_list", id = tree, error = error.Message }); }
        }
        return found;
    }

    /// <summary>The Advanced Settings key that turns the Active Bar off (read-only here; Altium applies it at the next start).</summary>
    internal const string UseActiveBarOptionKey = "UI.UseActiveBar";

    private static object ReadUseActiveBarOption(IClient client)
    {
        try
        {
            if (client.Internal_GetInternalOptions() is not RT_ClientServerInterface.IInternalOptions options)
                return new { key = UseActiveBarOptionKey, error = "no internal options" };
            var exists = options.OptionExists(UseActiveBarOptionKey);
            return new { key = UseActiveBarOptionKey, exists, value = exists ? options.ReadBoolean(UseActiveBarOptionKey) : (bool?)null };
        }
        catch (Exception error) { return new { key = UseActiveBarOptionKey, error = error.Message }; }
    }

    /// <summary>Visible Active Bar windows of this process that overlap the canvas (screen rectangles). Read-only.</summary>
    internal static Rectangle[] ActiveBarWindowsOver(Rectangle canvas)
    {
        var found = new List<Rectangle>();
        void Inspect(IntPtr handle)
        {
            if (!IsWindowVisible(handle) || !string.Equals(WindowClass(handle), ActiveBarWindowClass, StringComparison.Ordinal))
                return;
            GetWindowRect(handle, out var r);
            var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            if (rect.Width > 0 && rect.Height > 0 && rect.IntersectsWith(canvas))
                found.Add(rect);
        }
        EnumWindows((top, _) =>
        {
            GetWindowThreadProcessId(top, out var pid);
            if (pid != Environment.ProcessId)
                return true;
            Inspect(top);
            EnumChildWindows(top, (child, __) => { Inspect(child); return true; }, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
        return [.. found];
    }
}
