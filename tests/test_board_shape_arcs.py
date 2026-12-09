"""pcb.board_shape.apply keeps arcs (finding BOARD-SHAPE-ARCS): offline plan side + source contract."""
from __future__ import annotations

import random
import re
from pathlib import Path

import pytest

from etch_for_altium import board_outline
from etch_for_altium.etch_mcp_capabilities import ACTIONS

ROOT = Path(__file__).resolve().parents[1]
PCB_ACTIONS = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin" / "PcbActions.cs"

W, H, R = 4_000_000, 2_000_000, 200_000  # internal units


def _track(a, b):
    return {"x1_internal": a[0], "y1_internal": a[1], "x2_internal": b[0], "y2_internal": b[1]}


def _arc(vertex, center, start, end):
    return {"vertex_x_internal": vertex[0], "vertex_y_internal": vertex[1], "center_x_internal": center[0],
            "center_y_internal": center[1], "radius_internal": R, "start_angle_deg": start, "end_angle_deg": end}


def filleted_rectangle():
    """Counter-clockwise rectangle with four fillets, as a read-back lists it (tracks, then arcs)."""
    tracks = [_track((R, 0), (W - R, 0)), _track((W, R), (W, H - R)), _track((W - R, H), (R, H)), _track((0, H - R), (0, R))]
    arcs = [_arc((W - R, 0), (W - R, R), 270, 360), _arc((W, H - R), (W - R, H - R), 0, 90),
            _arc((R, H), (R, H - R), 90, 180), _arc((0, R), (R, R), 180, 270)]
    return {"tracks": tracks, "arcs": arcs, "track_count": 4, "arc_count": 4}


def _ring(segments):
    """Rotate so the segment at the lowest vertex comes first (start index is free)."""
    first = min(range(len(segments)), key=lambda i: tuple(segments[i]["vertex_nm"]))
    return segments[first:] + segments[:first]


def test_readback_orders_lines_and_arcs_into_one_closed_outline():
    segments = board_outline.segments_from_readback(filleted_rectangle())
    assert [s["kind"] for s in _ring(segments)][:2] in (["line", "arc"], ["arc", "line"])
    kinds = [s["kind"] for s in segments]
    assert kinds.count("arc") == 4 and kinds.count("line") == 4
    assert all(kinds[i] != kinds[(i + 1) % 8] for i in range(8)), "fillets must sit between straight edges"
    arc = next(s for s in segments if s["kind"] == "arc" and s["center_nm"] == [board_outline.internal_to_nm(W - R), board_outline.internal_to_nm(R)])
    assert arc == {"kind": "arc", "vertex_nm": [board_outline.internal_to_nm(W - R), 0],
                   "center_nm": [board_outline.internal_to_nm(W - R), board_outline.internal_to_nm(R)],
                   "radius_nm": board_outline.internal_to_nm(R), "start_angle_udeg": 270_000_000, "end_angle_udeg": 360_000_000}


def test_readback_order_does_not_depend_on_listing_order():
    outline = filleted_rectangle()
    expected = _ring(board_outline.segments_from_readback(outline))
    rng = random.Random(7)
    for _ in range(5):
        rng.shuffle(outline["tracks"])
        rng.shuffle(outline["arcs"])
        assert _ring(board_outline.segments_from_readback(outline)) == expected


def test_arc_whose_vertex_is_its_end_angle_still_chains():
    # AD26 read-backs may put the vertex at end_angle (design-state sample): the far end is then start_angle.
    outline = filleted_rectangle()
    outline["arcs"][0] = _arc((W - R, 0), (W - R, R), 0, 270)
    assert len(board_outline.segments_from_readback(outline)) == 8


def test_open_outline_is_refused():
    outline = filleted_rectangle()
    outline["tracks"].pop()
    with pytest.raises(board_outline.OutlineChainError):
        board_outline.segments_from_readback(outline)


def test_internal_to_nm_matches_native_grid():
    assert board_outline.internal_to_nm(10_000) == 25_400
    assert board_outline.internal_to_nm(-25) == -64
    assert board_outline.deg_to_udeg(164.440950843097) == 164_440_951


def test_catalogue_offers_segments_nm():
    assert "segments_nm" in ACTIONS["pcb.board_shape.apply"]["params"]


def _apply_source():
    text = PCB_ACTIONS.read_text(encoding="utf-8")
    start = text.index("internal static object ApplyBoardShape(")
    return text[start:text.index("\n    internal static", start + 10)]


def test_apply_accepts_segments_and_writes_arcs():
    source = _apply_source()
    assert '"segments_nm"' in source.split("\n", 3)[2], "segments_nm must be an allowed parameter"
    assert "BoardShapeSegments(segmentsValue)" in source
    assert re.search(r"SetState_Segments\(outline, index, requested\[index\]\)", source), "apply must write the requested segment kinds"
    assert 'Kind = AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"),\n                        Vx = vertices[index].x' not in source


def test_apply_readback_checks_arcs_instead_of_forbidding_them():
    source = _apply_source()
    assert "after.board_outline.arc_count != 0" not in source
    assert "OutlineSegmentsMatch(readSegments, requested, allowRotation: false)" in source
    assert "BOARD_SHAPE_APPLY_ROLLED_BACK" in source


def test_unchanged_outline_is_a_no_op():
    source = _apply_source()
    no_op = source.index('status = "unchanged"')
    assert source.index("OutlineSegmentsMatch(ReadOutlineSegments(currentOutline), requested, allowRotation: true)") < no_op < source.index("File.Copy(path, backup")


# BOARD-ARCS3: the read side returns the outline in Altium's own segment order.
# Real boards (NodeMCU) have a zero-area spike (one vertex visited twice) and a
# 1-unit gap between an arc end and the next vertex; the native order keeps both
# as read, while chaining the separate track/arc lists cannot.
def _spike_native_segments():
    return [
        {"kind": "line", "vertex_nm": [93573000, 97153276]},
        {"kind": "arc", "vertex_nm": [93573000, 97162300], "center_nm": [93573000, 97264300],
         "radius_nm": 101981, "start_angle_udeg": 270000000, "end_angle_udeg": 270000000},
        {"kind": "line", "vertex_nm": [93572947, 97166615]},
        {"kind": "line", "vertex_nm": [93573000, 97162300]},
        {"kind": "line", "vertex_nm": [93573000, 57895000]},
        {"kind": "line", "vertex_nm": [10000000, 57895000]},
    ]


def test_native_order_is_used_verbatim_for_a_spike_outline():
    native = _spike_native_segments()
    snapshot = {"board_outline": {"tracks": [], "arcs": []}, "board_outline_segments_nm": native}
    assert board_outline.outline_segments(snapshot) == native
    assert board_outline.outline_segments(snapshot) is not native, "callers may edit the result"


def test_one_unit_arc_end_gap_is_kept_as_read():
    native = _spike_native_segments()
    native[2]["vertex_nm"] = [93572947 + 3, 97166615]  # 1 internal unit (2.54 nm) off the arc end
    got = board_outline.outline_segments({"board_outline_segments_nm": native})
    assert got[2]["vertex_nm"] == [93572950, 97166615]


def test_without_native_order_the_chain_fallback_keeps_its_clear_error():
    ring = filleted_rectangle()
    assert board_outline.outline_segments({"board_outline": ring}) == board_outline.segments_from_readback(ring)
    spike = {"tracks": [_track((0, 0), (100, 0)), _track((100, 0), (100, 50)), _track((100, 50), (100, 0)),
                        _track((100, 0), (100, 100)), _track((100, 100), (0, 0))], "arcs": []}
    with pytest.raises(board_outline.OutlineChainError):
        board_outline.outline_segments({"board_outline": spike})


def test_inspect_returns_native_segment_order_outside_the_hash():
    text = PCB_ACTIONS.read_text(encoding="utf-8")
    assert re.search(r"board_outline_segments_nm = [^;]*SegmentsNm\(ReadOutlineSegments\(", text)
    assert re.search(r"board_outline_warnings = [^;]*OutlineWarnings\(ReadOutlineSegments\(", text)
    assert "public object[]? board_outline_segments_nm { get; init; }" in text


def test_self_touching_current_outline_is_reported_not_refused_when_unchanged():
    source = _apply_source()
    no_op = source.index('status = "unchanged"')
    # Shape refusals (self-intersection etc.) only guard writes: for segments_nm
    # they run after the no-op check, so a round trip of a spiked outline passes.
    assert no_op < source.rindex("RefuseInvalidShape();") < source.index("File.Copy(path, backup")
    assert "warnings = OutlineWarnings(" in source[no_op:source.index("File.Copy(path, backup")]
    text = PCB_ACTIONS.read_text(encoding="utf-8")
    assert '"BOARD_OUTLINE_SELF_TOUCHING"' in text
