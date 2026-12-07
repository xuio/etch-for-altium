using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using DXP;

namespace Etch.Plugin;

/// <summary>SchDoc highlight captures with the Active Bar hidden for the capture only.
/// The Schematic editor's Active Bar (window class TDxpSideBar) floats over the top of the canvas, so a canvas
/// capture of a highlighted sheet is refused RENDER_CANVAS_OBSCURED while it shows (the vector export does not
/// draw Altium's filter highlight). Altium's own toolbar toggle - the public process launcher
/// <c>Client:CustomizeResources</c> with <c>Action=Toggle | ObjectKind=Tree | ID=TopBarSchematic</c>, the same
/// process and parameter shape as the editor's View -> Toolbars entries in the installed resource files - hides it.
/// The scope records whether the bar covers the canvas, toggles it only then, and always toggles it back
/// (<see cref="ActiveBarScope.Restore"/> in a finally block, also after a failed capture), then reads back that the
/// bar covers the canvas again. The readback only reads window class, visibility and position; no window is
/// shown, hidden or sent a message by this code. A dialog during either toggle is closed by the dialog policy
/// and fails the step (no sign-in or account dialog is ever completed).</summary>
internal static partial class RenderActions
{
    internal const string ActiveBarWindowClass = "TDxpSideBar";
    internal const string ActiveBarToggleProcess = "Client:CustomizeResources";
    internal const string ActiveBarToggleParameters = "Action=Toggle | ObjectKind=Tree | ID=TopBarSchematic";

    internal sealed class ActiveBarScope
    {
        private readonly IClient client;
        private readonly Rectangle canvas;
        private readonly int before;
        private bool toggled;
        private readonly List<object> steps = [];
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
            if (!scope.Toggle("hide"))
                return scope;   // a dialog or an error: nothing was toggled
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
            process = ActiveBarToggleProcess,
            parameters = ActiveBarToggleParameters,
            covered_canvas_before = before > 0,
            hidden_for_capture = Hidden,
            toggled,
            restored = Restored,
            steps
        };

        private bool Toggle(string step)
        {
            var parameters = ActiveBarToggleParameters;
            Exception? failure = null;
            ActionDialogPolicy.Event[] events;
            using (var policy = ActionDialogPolicy.Start("render.document", [], TimeSpan.FromSeconds(10)))
            {
                try
                {
                    RunProcess(client, ActiveBarToggleProcess, parameters);
                }
                catch (Exception error) { failure = error; }
                events = policy.Complete(TimeSpan.FromMilliseconds(300));
            }
            steps.Add(new { step, dispatched = failure is null, error = failure?.Message, dialogs = events.Select(value => new { value.Status, value.DialogClass }).ToArray() });
            return failure is null && events.Length == 0;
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
