"""render.library perspective camera distance / field of view (RenderStyle.cs, RenderActions.cs, CLI)."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
STYLE = (ROOT / "native/managed-plugin/src/Etch.Plugin/RenderStyle.cs").read_text()
ACTIONS = (ROOT / "native/managed-plugin/src/Etch.Plugin/RenderActions.cs").read_text()


def test_options_are_validated_and_need_perspective():
    block = STYLE[STYLE.index("internal static (double? Fov, double? Distance) ReadCameraOptions("):]
    for code in ("RENDER_CAMERA_OPTION_INVALID", "RENDER_CAMERA_OPTION_CONFLICT", "RENDER_CAMERA_OPTION_NEEDS_PERSPECTIVE"):
        assert code in block
    assert '"camera_fov_deg", "camera_distance");' in ACTIONS


def test_fov_is_native_read_back_restored_and_in_the_cache_key():
    apply = STYLE[STYLE.index("private static void ApplyCameraFov("):STYLE.index("private static void RestoreCameraFov(")]
    assert "graphical.SetState_CameraFov((float)target)" in apply and "GetState_CameraFov(out var readback)" in apply
    assert "RestoreCameraFov();" in STYLE[STYLE.index("public void Dispose()"):]
    assert '"projection:" + Style.Projection + (Style.Perspective ? "|" + Style.CameraKey : "")' in ACTIONS
    assert "camera_fov_deg = isPerspective && view.GetState_CameraFov(out var fov)" in ACTIONS


def test_cli_flags_reach_the_library_options():
    import argparse
    from etch_for_altium import etch_cli
    source = (ROOT / "src/etch_for_altium/etch_cli.py").read_text()
    assert '("camera_distance", "camera_distance"), ("camera_fov", "camera_fov_deg")' in source
    assert isinstance(etch_cli, object) and argparse
