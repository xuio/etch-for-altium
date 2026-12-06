"""sch_region_mils zooms the canvas onto the region before the crop (RenderSchRegion.cs)."""
from pathlib import Path

SOURCE = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/RenderSchRegion.cs").read_text()


def test_region_zoom_runs_before_the_crop_and_is_checked():
    capture = SOURCE[SOURCE.index("private static CaptureResult CaptureSchRegion("):]
    assert capture.index("zoom = ZoomCanvasToRegion(client, calibration, schematic, region);") < capture.index("EditorCanvasOf(client")
    zoom = SOURCE[SOURCE.index("private static string ZoomCanvasToRegion("):SOURCE.index("private sealed record SchFit(")]
    assert 'NativeProcessPolicy.Dispatch(client, "Sch:Zoom", ref parameters' in zoom      # policy-checked, documented process
    assert "after.Width > before.Width * 1.5 && OnCanvas()" in zoom                     # verified through SCHLocationToClient
    assert ".Zoom_All();" in zoom                                                      # otherwise back to the old framing
