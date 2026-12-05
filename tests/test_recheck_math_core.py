"""Recheck 2026-12-03 review fixes: the pure maths (RecheckMathCore via ProviderDataCli recheck-math) checked on values, and
the client-side design diff frame handling, region-frame params and part TSV columns."""
from __future__ import annotations

import json
import math
import subprocess
from pathlib import Path

import pytest

from etch_for_altium import etch_design, etch_render_doc
from test_copper_inspect import CLI


def run(tmp_path: Path, **document) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "math.json"
    path.write_text(json.dumps(document), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "recheck-math", "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def test_arc_length_quarter_wrap_and_full_circle(tmp_path):
    assert run(tmp_path, op="arc-length", radius=2.0, start_deg=0, end_deg=90)["length"] == pytest.approx(math.pi)
    assert run(tmp_path, op="arc-length", radius=1.0, start_deg=350, end_deg=10)["length"] == pytest.approx(math.radians(20))
    assert run(tmp_path, op="arc-length", radius=1.0, start_deg=45, end_deg=45)["length"] == pytest.approx(2 * math.pi)


def test_routed_length_null_only_for_zero_with_tracks(tmp_path):
    base = dict(op="routed-length", tracks=3, arcs=0, pours=1, have_copper=True)
    assert run(tmp_path, **{**base, "native_mm": 12.5}) == {"mm": 12.5, "reason": None}
    out = run(tmp_path, **{**base, "native_mm": 0})
    assert out["mm"] is None and out["reason"].startswith("altium-zero-with-pour")
    assert run(tmp_path, **{**base, "native_mm": 0, "pours": 0})["reason"].startswith("altium-zero-with-tracks")
    assert run(tmp_path, **{**base, "native_mm": 0, "tracks": 0}) == {"mm": 0, "reason": None}
    assert run(tmp_path, **{**base, "native_mm": 0, "have_copper": False}) == {"mm": 0, "reason": None}


def test_stable_id_value_and_invariant_numbers(tmp_path):
    out = run(tmp_path, op="stable-id", parts=["1", "2", "3,4"], number=0.1)
    import hashlib
    assert out["id"] == "g1:" + hashlib.sha256("1|2|3,4".encode()).hexdigest()[:16]
    assert out["num"] == "0.1"


def test_viewport_suggestion_only_when_strictly_smaller(tmp_path):
    assert run(tmp_path, op="viewport", width=1100, height=1900, actual_width=1100, actual_height=1860) == {"width": 1076, "height": 1860}
    assert run(tmp_path, op="viewport", width=1000, height=1800, actual_width=1000, actual_height=1800) == {"suggested": None}


IDENTITY_FLIP = [10.0, 0.0, 100.0, 0.0, -10.0, 200.0]   # 10 px/mm, +y up -> +y down


def test_pixel_arc_flip_quarter(tmp_path):
    out = run(tmp_path, op="pixel-arc", affine=IDENTITY_FLIP, cx=1, cy=2, radius=1, start_deg=0, end_deg=90)
    assert (out["cx"], out["cy"], out["r"]) == pytest.approx((110, 180, 10))
    # CCW 0..90 on the board (right -> up) is screen 270..360 clockwise: start 270, sweep 90
    assert (out["start_deg"], out["sweep_deg"]) == pytest.approx((270, 90))


def test_pixel_arc_no_flip_and_rotation(tmp_path):
    no_flip = run(tmp_path, op="pixel-arc", affine=[10, 0, 0, 0, 10, 0], cx=0, cy=0, radius=1, start_deg=0, end_deg=90)
    assert (no_flip["start_deg"], no_flip["sweep_deg"]) == pytest.approx((0, 90))
    rotated = run(tmp_path, op="pixel-arc", affine=[0, -10, 0, -10, 0, 0], cx=0, cy=0, radius=1, start_deg=0, end_deg=90)
    # board +x -> screen -y (up, 270), board +y -> screen -x (180): the arc runs 180..270 clockwise on screen
    assert (rotated["start_deg"], rotated["sweep_deg"]) == pytest.approx((180, 90))
    full = run(tmp_path, op="pixel-arc", affine=IDENTITY_FLIP, cx=0, cy=0, radius=2, start_deg=30, end_deg=30)
    assert full["sweep_deg"] == 360 and full["r"] == pytest.approx(20)


def _export(version, frame, origin, x, y):
    board = {"coordinate_frame": frame, **({"origin_mm": origin} if origin is not None else {})} if frame else {}
    return {"version": version, "content_sha256": f"{version}{x}{y}{origin}", "board": board,
            "components": {"U1": {"placement": {"x_mm": x, "y_mm": y, "rotation_deg": 0, "side": "top"}}}}


def test_diff_origin_move_is_one_entry_not_every_part():
    changes = etch_design.diff(_export("1.2.0", "board-origin", [10.0, 20.0], 5.0, 5.0),
                               _export("1.2.0", "board-origin", [12.0, 20.0], 3.0, 5.0))
    assert changes["board_origin_changed"] == {"before": [10.0, 20.0], "after": [12.0, 20.0]}
    assert changes["components_moved"] == [] and changes["position_frame"] == "absolute"


def test_diff_cross_version_compares_absolute_exactly():
    old = _export("1.1.0", None, None, 15.0, 25.0)                     # 1.1.0: absolute, no frame field
    same = _export("1.2.0", "board-origin", [10.0, 20.0], 5.0, 5.0)
    moved = _export("1.2.0", "board-origin", [10.0, 20.0], 6.0, 5.0)
    assert etch_design.diff(old, same)["components_moved"] == []
    assert etch_design.diff(old, moved)["components_moved"][0]["distance_mm"] == 1.0


def test_diff_refuses_board_frame_without_origin():
    with pytest.raises(etch_design.DesignDiffError, match="origin_mm"):
        etch_design.diff(_export("1.1.0", None, None, 1, 1), _export("1.2.0", "board-origin", None, 1, 1))


class _Bridge:
    def call_job(self, *_args, **_kwargs):
        raise AssertionError("not reached")


def test_region_frame_sent_only_for_board(monkeypatch):
    doc = r"C:\x\B.PcbDoc"
    params, selection = etch_render_doc._document_params(_Bridge(), doc, r"C:\out", size=None, layers=None, parts=None, margin=3, net=None,
                                                      region=[1, 2, 3, 4], force=False)
    assert params["pcb_region_frame"] == "board" and selection["region_frame"] == "board"
    params, selection = etch_render_doc._document_params(_Bridge(), doc, r"C:\out", size=None, layers=None, parts=None, margin=3, net=None,
                                                      region=[1, 2, 3, 4], force=False, region_absolute=True)
    assert "pcb_region_frame" not in params and selection["region_frame"] == "absolute"


def test_region_absolute_needs_region():
    with pytest.raises(ValueError, match="--region-absolute needs --region"):
        etch_render_doc.render_documents(_Bridge(), r"C:\x\B.PcbDoc", None, region_absolute=True)


def test_routed_length_reason_does_not_point_at_a_null_track_length(tmp_path):
    """Altium 0 and unreadable primitives: track_length_mm is null on that row, so the reason must not say
    "use track_length_mm" (old text did)."""
    base = dict(op="routed-length", tracks=3, arcs=0, pours=1, have_copper=True, native_mm=0, unreadable=2)
    out = run(tmp_path, **base)
    assert out["mm"] is None and out["reason"].startswith("altium-zero-with-pour")
    assert "use track_length_mm" not in out["reason"] and "2 copper primitive(s) could not be read" in out["reason"]
    assert out["reason"].endswith("(see track_length_reason)")     # the row's track_length_mm is null: name why
    assert "use track_length_mm" not in run(tmp_path, **{**base, "pours": 0})["reason"]
    assert run(tmp_path, **{**base, "native_mm": 7.5}) == {"mm": 7.5, "reason": None}
    assert run(tmp_path, **{**base, "unreadable": 0})["reason"].endswith("; use track_length_mm")
