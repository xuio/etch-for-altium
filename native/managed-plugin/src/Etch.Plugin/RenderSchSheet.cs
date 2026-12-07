using System;
using System.IO;
using System.Drawing;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>Whole-sheet SchDoc rendering (recheck 2026-12-03 N2/F10, findings register SCH-RENDER-WHOLE).
/// A whole sheet renders through the native vector export, which is window-independent: first as a
/// proven full-sheet region crop (mapping check + pixel mapping, RenderSchRegion), else as the plain
/// sheet export. Only when no vector export is available does the editor canvas get captured, and that
/// capture is refused when any window covers the canvas (CaptureStable -> RequireCanvasUnobscured), so a
/// covered screen area can never be returned as the schematic.</summary>
internal static partial class RenderActions
{
    /// <summary>Drawn sheet size in mm for other actions (F9 zones).</summary>
    internal static bool SchSheetSizeMm(SCH.ISch_Document schematic, out double widthMm, out double heightMm) => TryReadSchDocSheetSizeMm(schematic, null, out widthMm, out heightMm, out _);

    internal const string SchSheetVectorBackend = "native vector export (whole sheet)";

    private static CaptureResult? TrySchSheetVector(SCH.ISch_Document schematic, string output, string name, out string? failure)
    {
        failure = null;
        if (TryReadSchDocSheetSizeMm(schematic, null, out var widthMm, out var heightMm, out _))
        {
            var request = new SchRegionRequest([0, 0, widthMm / MmPerMil, heightMm / MmPerMil], "sheet");
            var crop = SchRegionMath.FallbackOnException((out string? why) => TrySchRegionVector(schematic, output, name, request, out why),
                _ => false, out var cropFailure);
            if (crop is not null)
                return crop;
            failure = "full-sheet crop: " + cropFailure;
        }
        else
            failure = "full-sheet crop: sheet size unreadable";
        var path = Path.Combine(output, Slug(name) + "--2d.svg");
        if (!TrySchDocNativeSvg(schematic, path))
        {
            failure += "; sheet export: vector export produced no SVG (or is not in this build)";
            return null;
        }
        var mapping = new
        {
            kind = "sch_sheet_vector",
            window_independent = true,
            mapping_check = (object?)null,
            mapping_unavailable_reason = failure
        };
        return new CaptureResult(name, 0, "2d", null, path, HashFile(path), "disabled", true, render_backend: SchSheetVectorBackend, pixel_mapping: mapping);
    }

    /// <summary>Before a whole-sheet SchDoc canvas capture (S8 capture-obscured): hide the capture panels, wait until the canvas
    /// window's client rectangle is the same on three reads 60 ms apart (the docking layout has settled after a panel hid;
    /// a capture during the re-layout saw a half-moved canvas), then fit the whole sheet to the settled canvas
    /// (ISchDocument.Zoom_Document; Zoom_All when that is missing) and let it repaint. Dismisses nothing and presses nothing.
    /// Returns the receipt for the capture node.</summary>
    private static object SettleSchCanvas(IClient client, SCH.ISch_Document sheet, PanelScope panels)
    {
        var started = Environment.TickCount64;
        panels.HideVisible();
        var stable = WaitSchCanvasLayout(client, out var reads);
        var native = (SCHInterfaces.ISchDocument)(object)sheet;
        string fit;
        try { native.Zoom_Document(); fit = "Zoom_Document"; }
        catch (Exception error) when (error is MissingMethodException or NotImplementedException or System.Runtime.InteropServices.COMException)
        { native.Zoom_All(); fit = "Zoom_All (Zoom_Document unavailable: " + error.GetType().Name + ")"; }
        sheet.GraphicallyInvalidate();
        Pump(150);
        // A fit can show or hide the scroll bars: settle once more.
        var stableAfterFit = WaitSchCanvasLayout(client, out var readsAfterFit);
        return new { fit, layout_stable = stable && stableAfterFit, layout_reads = reads + readsAfterFit, settle_ms = Environment.TickCount64 - started };
    }

    /// <summary>True when the SchDoc canvas window's screen client rectangle is unchanged on three consecutive reads 60 ms apart
    /// (pumping messages in between), false after 2 s. Reads the window rectangle only (no screen copy).</summary>
    private static bool WaitSchCanvasLayout(IClient client, out int reads)
    {
        reads = 0;
        var deadline = Environment.TickCount64 + 2000;
        Rectangle? last = null;
        var same = 0;
        while (Environment.TickCount64 < deadline)
        {
            Pump(60);
            reads++;
            Rectangle now;
            try { now = SchCanvasWindowRect(client); }
            catch (ApiException) { last = null; same = 0; continue; }
            same = last == now ? same + 1 : 0;
            last = now;
            if (same >= 2)
                return true;
        }
        return false;
    }

    /// <summary>Screen client rectangle of the SchDoc canvas window (SchView, else the windowless TDocumentForm).</summary>
    private static Rectangle SchCanvasWindowRect(IClient client)
    {
        IntPtr handle = IntPtr.Zero;
        long area = 0;
        EnumWindows((root, _) =>
        {
            GetWindowThreadProcessId(root, out var pid);
            if (pid != Environment.ProcessId)
                return true;
            void Consider(IntPtr h)
            {
                if (!IsWindowVisible(h))
                    return;
                var cls = WindowClass(h);
                if (!cls.Equals("SchView", StringComparison.OrdinalIgnoreCase) && !cls.Equals("TDocumentForm", StringComparison.OrdinalIgnoreCase))
                    return;
                GetClientRect(h, out var r);
                long a = (long)(r.Right - r.Left) * (r.Bottom - r.Top) + (cls.Equals("SchView", StringComparison.OrdinalIgnoreCase) ? 1L << 40 : 0);
                if (a > area) { area = a; handle = h; }
            }
            Consider(root);
            EnumChildWindows(root, (child, _) => { Consider(child); return true; }, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
        if (handle == IntPtr.Zero)
            throw new ApiException(422, "EDITOR_CANVAS_NOT_FOUND", "No schdoc editor canvas window found.");
        return ClientScreenRect(handle);
    }

    /// <summary>The window-stack test's own reason (which window covers the crop, or where the crop leaves the visible
    /// client area), without its generic advice, for the canvas refusal message (S8 capture-obscured: the refusal must name
    /// what it saw).</summary>
    internal static string ObscuredReason(string message)
    {
        var cut = message.IndexOf("; the captured pixels would not be the schematic", StringComparison.Ordinal);
        return cut > 0 ? message[..cut] : message;
    }

    /// <summary>A canvas (screen-area) capture is only the document when nothing covers it: refuse otherwise
    /// (same window-stack test as the region crop, RequireUnobscured).</summary>
    private static void RequireCanvasUnobscured(EditorCanvas canvas, string editor, string name)
    {
        try
        {
            RequireUnobscured(canvas.Handle, canvas.Rect);
        }
        catch (ApiException error) when (error.Code == "SCH_REGION_CANVAS_OBSCURED")
        {
            // Test machine 2026-12-04 (public build, test-board ADC sheet): the covering window was Altium's own Active Bar (TDxpSideBar), as in the
            // recheck's F10 pages; name it so the operator knows which window to hide.
            var activeBar = JsonSerializer.Serialize(error.Details, JsonOptions.Default).Contains("TDxpSideBar", StringComparison.Ordinal);
            throw new ApiException(422, "RENDER_CANVAS_OBSCURED",
                $"{name}: the {editor} canvas capture is a screen-area copy and part of it is covered or off-screen ({ObscuredReason(error.Message)}); refused instead of returning foreign pixels. "
                + (activeBar ? "The covering window is Altium's Active Bar (hide it in the Schematic editor: View menu -> Toolbars, or right-click the toolbar area; then retry). " : "Close or move the covering window and retry. ")
                + "A build with the vector export renders sheets window-independently.",
                new { editor, canvas_class = canvas.Class, canvas_screen_px = new[] { canvas.Rect.Left, canvas.Rect.Top, canvas.Rect.Right, canvas.Rect.Bottom }, cause = error.Details });
        }
    }
}
