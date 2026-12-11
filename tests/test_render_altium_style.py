"""Renders true to Altium: DRC display (--drc / --violation), Altium's own 3D projection (--projection), and no
etch-chosen colours in the native render profile or the net composite."""
from __future__ import annotations

import re
from pathlib import Path

import pytest

from etch_for_altium import etch_cli, etch_ops, mcp_server
from test_etch_render_doc import PCB, SCH, FakeBridge, _args, _jobs
from etch_for_altium import etch_render_doc as rd

PLUGIN = Path(__file__).resolve().parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin"
RENDER = (PLUGIN / "RenderActions.cs").read_text(encoding="utf-8")
STYLE = (PLUGIN / "RenderStyle.cs").read_text(encoding="utf-8")
COMPOSITE = (PLUGIN / "RenderNetComposite.cs").read_text(encoding="utf-8")


class DrcBridge(FakeBridge):
    """pcb.drc as the host returns it: violations with primitive identities and absolute mm bounds."""

    def __init__(self, **kwargs):
        super().__init__(**kwargs)
        self.violations = [
            {"short_descriptor": "Clearance Constraint (0.1mm)", "rule": {"name": "Clearance"},
             "primitive1": {"family": "eTrackObject", "net": "GND", "bounds_mm": [1.0, 1.0, 2.0, 2.0]}},
            {"short_descriptor": "Net Antennae: Via", "rule": {"name": "NetAntennae"},
             "primitive1": {"family": "eViaObject", "net": "I2C1_SDA_PMIC", "bounds_mm": [228.88, 185.87, 229.92, 186.91]}},
        ]

    def call(self, action, params=None):
        if action == "pcb.drc":
            self.calls.append((action, params))
            return {"result": {"violations": self.violations, "native_violation_count": len(self.violations)}}
        return super().call(action, params)

    def call_job(self, action, params=None):
        job = super().call_job(action, params)
        if params.get("drc"):
            job["result"]["drc"] = {"display": "altium-violation-markers", "layers": ["DRC Error Markers", "DRC Detail Markers"],
                                    "drc_passed": False, "violation_count": 2, "report": "Board-render-drc.html",
                                    "cleared_after_capture": True, "violations": [{"name": "x"}]}
        return job


def test_drc_flag_asks_the_host_for_altiums_violation_display(tmp_path):
    bridge = DrcBridge()
    manifest = rd.render_documents(bridge, PCB, str(tmp_path), drc=True)
    (params,) = _jobs(bridge)
    assert params["drc"] is True and "pcb_region_nm" not in params
    drc = manifest["documents"][0]["drc"]
    assert drc["display"] == "altium-violation-markers" and drc["cleared_after_capture"] is True
    assert "violations" not in drc                      # the summary only; rows live in etch check --drc


def test_violation_frames_its_objects_plus_margin_and_implies_drc(tmp_path):
    bridge = DrcBridge()
    manifest = rd.render_documents(bridge, PCB, str(tmp_path), violation=2, margin=1.0)
    drc_calls = [params for action, params in bridge.calls if action == "pcb.drc"]
    assert drc_calls and drc_calls[0]["collision_check"] is False
    assert drc_calls[0]["report_path"].endswith("Board-violations.drc.html")
    assert not drc_calls[0]["report_path"].startswith(PCB.rsplit("\\", 1)[0])   # never beside the design
    (params,) = _jobs(bridge)
    assert params["drc"] is True
    assert params["pcb_region_nm"] == [227_880_000, 184_870_000, 230_920_000, 187_910_000]
    selection = manifest["documents"][0]["selection"]
    assert selection["violation"]["number"] == 2 and selection["violation"]["rule"] == "NetAntennae"
    assert selection["region_frame"] == "absolute"


@pytest.mark.parametrize("kwargs, message", [
    ({"violation": 3}, "has 2 DRC violation"),
    ({"violation": 0}, "1-based"),
    ({"violation": 1, "parts": ["U500"]}, "leave out --part/--region"),
    ({"projection": "fisheye"}, "--projection must be one of"),
])
def test_violation_and_projection_inputs_are_checked(tmp_path, kwargs, message):
    with pytest.raises(ValueError, match=message):
        rd.render_documents(DrcBridge(), PCB, str(tmp_path), **kwargs)


@pytest.mark.parametrize("kwargs", [{"drc": True}, {"violation": 1}, {"projection": "perspective"}])
def test_drc_and_projection_are_pcbdoc_only(tmp_path, kwargs):
    bridge = DrcBridge()
    with pytest.raises(ValueError, match="apply to a PcbDoc only"):
        rd.render_documents(bridge, SCH, str(tmp_path), **kwargs)
    assert not _jobs(bridge)


def test_projection_passes_through_for_pcbdoc_and_defaults_to_none(tmp_path):
    bridge = DrcBridge()
    rd.render_documents(bridge, PCB, str(tmp_path), projection="perspective")
    rd.render_documents(bridge, PCB, str(tmp_path / "b"))
    first, second = _jobs(bridge)
    assert first["projection"] == "perspective" and "projection" not in second and "drc" not in second


def test_cli_render_flags_reach_the_document_render(tmp_path):
    bridge = DrcBridge()
    value, code = etch_cli._render(_args(output_directory=str(tmp_path), violation=2, drc=False, projection=None), bridge)
    assert code == 0 and _jobs(bridge)[0]["drc"] is True
    with pytest.raises(ValueError, match="--drc apply to SchDoc/PcbDoc/PrjPcb renders"):
        etch_cli._render(_args(path="C:\\lib\\x.PcbLib", drc=True, violation=None, projection=None), DrcBridge())
    parser = etch_cli.build_parser()
    args = parser.parse_args(["render", "x.PcbDoc", "--drc", "--violation", "4", "--projection", "perspective"])
    assert (args.drc, args.violation, args.projection) == (True, 4, "perspective")
    with pytest.raises(SystemExit):
        parser.parse_args(["render", "x.PcbDoc", "--projection", "fisheye"])


def test_library_projection_goes_into_render_library_options(monkeypatch):
    seen = {}

    class Stop(Exception):
        pass
    with pytest.raises(ValueError, match="no 3D view"):
        etch_ops.render(object(), "C:\\lib\\x.SchLib", None, only=["R"], projection="perspective", log=lambda _: None)
    with pytest.raises(ValueError, match="projection must be one of"):
        etch_ops.render(object(), "C:\\lib\\x.PcbLib", None, projection="fisheye", log=lambda _: None)

    class Bridge:
        def render_library(self, native, output, **options):
            seen.update(options)
            raise Stop
    with pytest.raises(Stop):
        etch_ops.render(Bridge(), "C:\\lib\\x.PcbLib", "C:\\out", projection="perspective", log=lambda _: None)
    assert seen["projection"] == "perspective"


def test_mcp_etch_render_declares_drc_violation_and_projection():
    tool = next(item for item in mcp_server.TOOLS if item["name"] == "etch_render")
    properties = tool["inputSchema"]["properties"]
    assert properties["drc"]["type"] == "boolean" and properties["violation"]["type"] == "integer"
    assert properties["projection"]["enum"] == ["orthographic", "perspective"]


def test_native_render_profile_keeps_altium_colours():
    profile = RENDER[RENDER.index("private static void ApplyPcbRenderProfile("):RENDER.index("private sealed class PanelScope(")]
    # no etch background, no forced 3D colour source, no recoloured grid/workspace
    for forbidden in ("SetState_3DWorkspaceColor(", "SetState_WorkspaceBeginColor(", "SetState_WorkspaceEndColor(",
                      "SetState_UseSysColorsFor3D(", "SetState_WorkspaceColor1(", "SetState_WorkspaceColor2(",
                      "SetState_LayerColors(", "PCB_BACKGROUND_PROFILE_FAILED"):
        assert forbidden not in profile, forbidden
    assert '"colors:altium-view-configuration"' in RENDER and '"background:white"' not in RENDER
    assert "native-render-v17-side-zoom-backoff" not in RENDER          # cache invalidated for the new look


def test_projection_is_altiums_own_setting_and_read_back():
    assert "configuration.SetState_IsPerspective(false);" not in RENDER
    assert RENDER.count("ApplyProjection(") == 2
    apply = STYLE[STYLE.index("private static void ApplyProjection("):STYLE.index("/// <summary>Shows Altium's DRC")]
    assert "SetState_IsPerspective(Style.Perspective)" in apply and "GetState_IsPerspective() != Style.Perspective" in apply
    assert '"projection:" + Style.Projection' in RENDER                 # projection is part of the cache key


def test_drc_render_uses_altiums_drc_layers_and_clears_afterwards():
    assert '["DRC Error Markers", "DRC Detail Markers"]' in STYLE
    document = STYLE[STYLE.index("internal static object RenderDocument("):]
    assert document.index("PcbActions.RunDrc(") < document.index("RenderDocumentCore(client, JsonSerializer.SerializeToElement(forced))")
    assert 'forced["force"] = true;' in document
    # REMOVE-RESET2E: remove-only after the DRC; the native reset there faulted ADVPCB.DLL (on main too).
    assert "PcbActions.ClearTransientViolations(path);" in document and "PcbActions.ResetViolations(" not in document
    assert "drcMarkerLayers = ShowDrcMarkerLayers(board);" in RENDER
    assert "SetState_LayerIsDisplayed(board, state.Layer, state.Displayed)" in RENDER


def test_drc_marker_layers_come_from_altiums_own_accessors():
    # Live: IPCB_LayerUtils.FromString("DRC Error Markers") did not resolve on Altium 26.12 (LayerName null).
    show = STYLE[STYLE.index("private static List<(PCB.V7_LayerBase Layer, bool Displayed)> ShowDrcMarkerLayers("):STYLE.index("internal static object RenderDocument(")]
    assert "IPCB_LayerUtilsHelper.FromString(" not in show and "IPCB_ServerInterfaceHelper.LayerUtils(" not in show
    assert "factory.DRCDetailLayer() : factory.DRCErrorLayer()" in show
    assert "layer.IsDRCDetailLayer() : layer.IsDRCErrorLayer()" in show


def test_drc_render_cleanup_keeps_a_clean_document_clean():
    # Live: clearing the transient violations marked the job document modified, and the lifecycle refused the render.
    cleanup = STYLE[STYLE.index("PcbActions.ClearTransientViolations(path);") - 400:]
    assert "var modifiedBefore = document?.GetModified() ?? true;" in cleanup
    assert cleanup.index("PcbActions.ClearTransientViolations(path);") < cleanup.index("document!.SetModified(false);")


def test_net_composite_fill_is_the_colour_altium_draws_the_net_in():
    assert "0xFFD400" not in COMPOSITE and "CompositeDefaultFillRgb" not in COMPOSITE
    body = COMPOSITE[COMPOSITE.index("internal static uint CompositeFillRgb("):]
    assert re.search(r"var bgr = colorBgr \?\? DefaultHighlightColorBgr;", body)


def test_altium_color_hex_is_bgr_to_rgb():
    assert 'internal static string AltiumColorHex(uint bgr) => $"#{bgr & 0xFF:X2}{(bgr >> 8) & 0xFF:X2}{(bgr >> 16) & 0xFF:X2}";' in STYLE


def test_render_qa_accepts_altiums_gradient_background(tmp_path):
    from PIL import Image, ImageDraw
    from etch_for_altium.rendering import inspect_png
    image = Image.new("RGB", (200, 120))
    draw = ImageDraw.Draw(image)
    for y in range(120):                      # Altium 3D workspace: begin colour at the top, end colour at the bottom
        shade = 40 + y * 180 // 119
        draw.line([(0, y), (199, y)], fill=(shade, shade, min(255, shade + 30)))
    draw.rectangle([80, 40, 120, 80], fill=(180, 20, 20))
    path = tmp_path / "gradient.png"
    image.save(path)
    result = inspect_png(path)
    assert result["content_bounds"] == [80, 40, 121, 81] and result["possibly_clipped"] is False
