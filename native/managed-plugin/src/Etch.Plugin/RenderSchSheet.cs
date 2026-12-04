using System;
using System.IO;
using System.Text.Json;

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
                $"{name}: the {editor} canvas capture is a screen-area copy and part of it is covered or off-screen; refused instead of returning foreign pixels. "
                + (activeBar ? "The covering window is Altium's Active Bar (hide it in the Schematic editor: View menu -> Toolbars, or right-click the toolbar area; then retry). " : "Close or move the covering window and retry. ")
                + "A build with the vector export renders sheets window-independently.",
                new { editor, canvas_class = canvas.Class, canvas_screen_px = new[] { canvas.Rect.Left, canvas.Rect.Top, canvas.Rect.Right, canvas.Rect.Bottom }, cause = error.Details });
        }
    }
}
