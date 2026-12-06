"""Source assertions for render.document sch_region_mils (RenderSchRegion.cs) and the highlight pixel_mapping."""
from __future__ import annotations

from pathlib import Path

POC = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
REGION = (POC / "RenderSchRegion.cs").read_text(encoding="utf-8")
RENDER = (POC / "RenderActions.cs").read_text(encoding="utf-8")
HIGHLIGHT = (POC / "RenderHighlight.cs").read_text(encoding="utf-8")
WORKER = (POC.parent / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")


def _section(source: str, start: str, end: str) -> str:
    return source[source.index(start):source.index(end)]


def test_region_is_validated_before_native_work_and_guarded_read_only():
    document = _section(RENDER, "private static object RenderDocumentCore(", "internal static IReadOnlyList<SchDocCapture> CaptureSchDocSheets(")
    assert document.index("var schRegion = ReadSchRegion(") < document.index("var framing = ReadFraming(") \
        < document.index("WorkspaceActions.OpenShownDocument(")
    assert "var modifiedBefore = (framing is not null || schRegion is not null) &&" in document
    # sessionQ: guard begun for framed/sch-region renders, verified after the selection restore (finally), never reset
    assert "var guard = framing is not null || schRegion is not null" in document
    assert document.index("finally { foreach (var state in restored)") < document.index("return guard is null ? result : guard.Seal(result);")
    # calibration (Zoom_All) runs before the requested zoom, the crop replaces the resized capture
    assert document.index("schCalibration = CalibrateSchRegion(") < document.index("ZoomSchematic(nativeSch, selected.Length > 0);")
    assert '"Zoom_Selected" : "Zoom_All"' in document
    assert '<Compile Include="..\\Etch.Plugin\\RenderSchRegion.cs"' in WORKER


def test_region_request_refusals():
    read = _section(REGION, "private static SchRegionRequest? ReadSchRegion(", "private static SCH.ISCH_GraphicalViewZoomableInterface ResolveSchZoomable(")
    for code in ("RENDER_FRAMING_DOCUMENT_UNSUPPORTED", "RENDER_FRAMING_CONFLICT", "RENDER_FRAMING_VIEW_UNSUPPORTED", "RENDER_REGION_INVALID"):
        assert f'"{code}"' in read, code
    for other in ('"highlight"', '"pcb_region_nm"', '"camera"', '"resource_type"'):
        assert other in read


def test_mapping_is_native_calibrated_and_never_guessed():
    assert "SCHLocationToClient(" in REGION and "SCH_REGION_MAPPING_UNAVAILABLE" in REGION
    calibrate = _section(REGION, "private static SchRegionCalibration CalibrateSchRegion(", "private static CaptureResult CaptureSchRegion(")
    assert "Zoom_All()" in calibrate and '"SCH_REGION_MAPPING_UNVERIFIED"' in calibrate and "fit >= 0.4 && fit <= 1.6)" in calibrate
    capture = _section(REGION, "private static CaptureResult CaptureSchRegion(", "private static SchFit FitSchAffine(")
    assert '"SCH_REGION_NOT_VISIBLE"' in capture and '"RENDER_DID_NOT_STABILIZE"' in capture
    # review A: every capture is position-proven through the published affine before the PNG is written
    assert capture.index("SchRegionMath.Prove(") < capture.index('"SCH_REGION_MAPPING_UNVERIFIED"') < capture.index("File.WriteAllBytes(path, bytes)")
    assert "fit.Affine.Apply(x, y)" in capture and "RequireUnobscured(hostHandle, cropScreen)" in capture and "RequireSchDpi(hostHandle, cropScreen)" in capture
    # review sessionI4: clamp before mapping, native sheet colour background, ambiguity refusal reason, honest accuracy
    assert "SchRegionMath.ClampToSheet(" in capture and "SchRegionMath.Background(" in capture and '"ambiguous"' in capture and "accuracy_px = accuracy" in REGION
    assert "DrawImage" not in REGION  # native-resolution crop, never resized
    fit = _section(REGION, "private static SchFit FitSchAffine(", "private static object SchAffineMapping(")
    assert '"PIXEL_MAPPING_NOT_AFFINE"' in fit and "SchRegionMath.FitSpan(" in fit
    mapping = _section(REGION, "private static object SchAffineMapping(", "[DllImport")
    assert "mils_to_px" in mapping and "mm_to_px" in mapping and "position_proof = proof" in mapping and "dpi," in mapping
    for forbidden in ("GetType().GetProperty(", "GetMethod(", "BindingFlags", "DoFileSave", "SaveDocument"):
        assert forbidden not in REGION, forbidden


def test_highlighted_pcb_capture_carries_pixel_mapping_or_a_reason():
    tail = _section(HIGHLIGHT, "var highlight = HighlightBlock(", "private static void ClearPcbHighlights(")
    assert "PcbAffineMapping(graphical, width, height, framing.RegionNm, framingMode + \"+highlight\")" in tail
    assert '"PIXEL_MAPPING_UNAVAILABLE"' in tail and "highlighted! with { pixel_mapping = mapping }" in tail


def test_host_window_overlap_dpi_and_overflow_are_refused_by_name():
    # The decisions are pure SchRegionMath functions with behavioural cases in tools/RenderLayerTests (sch_host_*, sch_dpi_*,
    # sch_obscured_*); here only the native wiring to those decisions and the error codes are pinned.
    origin = _section(REGION, "SchClientOrigin(EditorCanvas canvas)", "private static System.Drawing.Point ClientOrigin(")
    assert '"SCH_REGION_HOST_MISMATCH"' in origin and "SchRegionMath.HostProblem(" in origin and "return (canvasOrigin, name, canvas.Handle)" in origin
    dpi = _section(REGION, "private static object RequireSchDpi(", "private static SchRegionMath.WindowInfo WindowInfoOf(")
    assert "GetWindowDpiAwarenessContext(canvas)" in dpi and "GetDpiForMonitor(monitor, 0," in dpi and "MonitorFromRect(" in dpi
    assert "SchRegionMath.DpiProblem(" in dpi and '"SCH_REGION_DPI_UNSUPPORTED"' in dpi and "SetThreadDpiAwarenessContext(previous)" in dpi
    covered = _section(REGION, "private static void RequireUnobscured(", "/// <summary>At Zoom_All the paper")
    assert "GetWindow(w, 3)" in covered and "EnumChildWindows(canvas," in covered and "SchRegionMath.Obscuring(windows, cropScreen, visible)" in covered and "SchRegionMath.VisibleArea(" in covered and "SchRegionMath.CropOutsideVisible(" in covered and "ClientScreenRect(w)" in covered and '"SCH_REGION_CANVAS_OBSCURED"' in covered
    assert "scanWidth: crop.Width, scanHeight: crop.Height" in REGION  # alias scan = the crop extent (sessionI5 item 2)
    assert "checked((int)" not in REGION and "SchRegionMath.ToArg(" in REGION  # no raw OverflowException
