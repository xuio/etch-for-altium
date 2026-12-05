"""S8-R10: CLI and Python bugs found by the GIF lanes, R9 and the quality triage."""
from __future__ import annotations

import hashlib
import json
from pathlib import Path

from etch_for_altium import etch_design

SRC = Path(__file__).resolve().parents[1] / "src" / "etch_for_altium"


def _doc(rotation=0.0, x=5.0, parameters=None, sha="a"):
    return {"version": "1.2.0", "content_sha256": sha, "board": {},
            "components": {"U1": {"comment": "x", "parameters": parameters or {},
                                  "placement": {"x_mm": x, "y_mm": 5.0, "rotation_deg": rotation, "side": "top"}}}}


# --------------------------------------------------------------------------- 1: rotation 360 -> 0 is not a move

def test_diff_rotation_360_to_0_is_not_a_move():
    changes = etch_design.diff(_doc(360.0), _doc(0.0, sha="b"))
    assert changes["components_moved"] == []          # old: "moved 0.0 mm, rotation 360 -> 0"
    assert etch_design.diff(_doc(-90.0), _doc(270.0, sha="b"))["components_moved"] == []
    assert etch_design.diff(_doc(359.9999), _doc(0.0, sha="b"))["components_moved"] == []


def test_diff_real_rotation_and_moves_are_still_reported():
    rotated = etch_design.diff(_doc(0.0), _doc(90.0, sha="b"))["components_moved"]
    assert len(rotated) == 1 and rotated[0]["distance_mm"] == 0.0
    text = etch_design.format_diff(etch_design.diff(_doc(0.0), _doc(90.0, sha="b")))
    assert any("rotation 0.0 -> 90.0" in line for line in text)
    moved = etch_design.diff(_doc(360.0), _doc(0.0, x=6.0, sha="b"))
    lines = etch_design.format_diff(moved)
    assert moved["components_moved"][0]["distance_mm"] == 1.0
    assert not any("rotation" in line for line in lines)  # same angle: no rotation clause


# --------------------------------------------------------------------------- 2: per-parameter changes

def test_diff_reports_added_removed_and_changed_parameters_compactly():
    before = _doc(parameters={"Value": "10k", "Tolerance": "1%", "Old": "x"})
    after = _doc(parameters={"Value": "4k7", "Tolerance": "1%", "MPN": "RC0402"}, sha="b")
    changes = etch_design.diff(before, after)
    row = changes["components_changed"][0]
    assert row["designator"] == "U1"
    assert row["changes"]["parameters"] == {"added": {"MPN": "RC0402"}, "removed": {"Old": "x"},
                                            "changed": {"Value": {"before": "10k", "after": "4k7"}}}
    assert changes["version"] == etch_design.DIFF_VERSION
    json.dumps(changes)
    text = etch_design.format_diff(changes)
    assert 'U1: parameters +MPN="RC0402", -Old, Value "10k" -> "4k7"' in [line.strip() for line in text]


def test_diff_equal_parameters_are_not_a_change():
    assert etch_design.diff(_doc(parameters={"A": "1"}), _doc(parameters={"A": "1"}, sha="b"))["components_changed"] == []


# --------------------------------------------------------------------------- 3: export result as a file

class _BigBoardBridge:
    """A host whose design.state.inspect result is over the 16 MiB reply limit: inline it fails RESULT_TOO_LARGE,
    with artifact_path it writes the file and replies with its address (InspectionArtifacts.Complete)."""

    def __init__(self, result: dict):
        self.result, self.params, self.downloads = result, None, []
        self.payload = json.dumps(result).encode()

    def call(self, action, params):
        from etch_for_altium.managed_bridge import ManagedBridgeError
        assert action == "design.state.inspect"
        self.params = params
        if "artifact_path" not in params:
            raise ManagedBridgeError(413, {"error": {"code": "RESULT_TOO_LARGE", "message": "over the 16 MiB job limit"}})
        return {"result": {"artifact": {"path": params["artifact_path"], "bytes": len(self.payload),
                                        "sha256": hashlib.sha256(self.payload).hexdigest()},
                           "response_embedded": False}}

    def download_artifact(self, native_path, sha256, destination):
        self.downloads.append((native_path, sha256))
        destination.write_bytes(self.payload)
        return {"path": str(destination), "sha256": sha256}


def test_export_fetches_the_design_state_as_a_file_under_the_work_root(tmp_path):
    from etch_for_altium import etch_daily, etch_ops
    sample = json.loads((Path(__file__).parent / "fixtures" / "design-state-sample.json").read_text())
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "s")})
    stager = etch_daily.Stager(None, settings, log=lambda line: None)
    bridge = _BigBoardBridge(sample)
    document = etch_ops.export(bridge, stager, "C:\\w\\Board.PrjPcb")     # old: RESULT_TOO_LARGE
    assert document["components"]
    artifact = bridge.params["artifact_path"]
    root = str(settings.host_work_root).rstrip("\\/")
    assert artifact.startswith(root + "\\_export\\") and artifact.endswith("\\design-state.json")
    assert "C:\\w\\" not in artifact                                       # never beside the design
    assert bridge.downloads == [(artifact, hashlib.sha256(bridge.payload).hexdigest())]


def test_export_still_accepts_an_inline_result(tmp_path):
    from etch_for_altium import etch_daily, etch_ops
    sample = json.loads((Path(__file__).parent / "fixtures" / "design-state-sample.json").read_text())

    class Inline:
        def call(self, action, params):
            return {"result": sample}

    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "s")})
    assert etch_ops.inspect_design_state(Inline(), settings, "C:\\w\\Board.PrjPcb") == sample


# --------------------------------------------------------------------------- 4: selftest declares library.converge

def test_selftest_declares_the_person_only_converge_it_runs():
    from etch_for_altium import etch_mcp_catalog
    from etch_for_altium.etch_mcp_catalog import Allowed, Call, Refusal, authorize
    assert "library.converge" in etch_mcp_catalog.HUMAN_ONLY
    for kind, name in (("verb", "selftest"), ("tool", "etch_selftest")):
        assert ["library.converge"] in [list(row) for row in etch_mcp_catalog.declaration(kind, name)["reaches"]]
    refused = authorize(Call("tool", "etch_selftest", {}), "restricted")      # old: allowed, no person step
    assert isinstance(refused, Refusal) and refused.code == "USER_STEP" and "library.converge" in str(refused)
    assert isinstance(authorize(Call("tool", "etch_selftest", {}), "full"), Allowed)


# --------------------------------------------------------------------------- 5: eco preview report in the work root

def test_eco_preview_default_report_is_in_the_work_root_not_the_config_root():
    cs = (SRC.parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbEcoActions.cs").read_text()
    core = cs[cs.index("private static object PreviewCore"):cs.index("internal static object Apply(")]
    assert "Path.Combine(ServerConfig.Root" not in core                       # old: ServerConfig.Root\eco-reports (config folder)
    assert "DefaultPreviewReportPath(pcbPath)" in core
    helper = cs[cs.index("internal static string DefaultPreviewReportPath"):]
    assert "ServerConfig.DailyWorkRoot, PreviewReportFolder" in helper.split(";")[0]


# --------------------------------------------------------------------------- 7: rendering QA says why a check failed

def test_inspect_png_reports_a_failed_island_count_and_an_unreadable_image(tmp_path, monkeypatch):
    import pytest
    image_module = pytest.importorskip("PIL.Image")
    from PIL import ImageFilter
    from etch_for_altium import rendering
    image = image_module.new("RGB", (32, 24), (255, 255, 255))
    for x in range(8, 20):
        image.putpixel((x, 10), (0, 0, 0))
    png = tmp_path / "c.png"
    image.save(png)

    def broken(size):
        raise ValueError("filter size")
    monkeypatch.setattr(ImageFilter, "MaxFilter", broken)
    result = rendering.inspect_png(png)
    assert result["salient_components"] is None
    assert result["salient_components_error"] == "ValueError: filter size"     # old: silently dropped
    assert result["perceptual_hash"]                                           # the other checks still ran
    bad = tmp_path / "bad.png"
    bad.write_bytes(b"not a png")
    assert rendering.inspect_png(bad)["inspection_error"].startswith("UnidentifiedImageError")
