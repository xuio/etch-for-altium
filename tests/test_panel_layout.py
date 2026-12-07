"""pcb.panel layout (PanelLayoutCore through ProviderDataCli): outline, rails, array, fiducials, tooling holes,
V-score lines and routed slots with tabs."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
MM = 1_000_000
BOARD = [40 * MM, 30 * MM]


def layout(tmp_path: Path, panel: dict, board: list[int] = BOARD, parts: list[dict] | None = None) -> dict:
    assert CLI.exists(), f"Build ProviderDataCli first: {CLI}"
    spec = tmp_path / "panel.json"
    request: dict = {"panel": {"source_path": "Board.PcbDoc", **panel}, "board_size_nm": board}
    if parts is not None:
        request["parts"] = parts
    spec.write_text(json.dumps(request))
    return json.loads(subprocess.check_output(["dotnet", str(CLI), "panel-layout", "--spec", str(spec)], text=True))


def test_v_score_panel_with_rails_fiducials_and_tooling_holes(tmp_path: Path) -> None:
    result = layout(tmp_path, {"columns": 3, "rows": 2, "rails": {"width_nm": 5 * MM}, "fiducials": {}, "tooling_holes": {}})
    assert result["separation"] == "v-score"
    assert result["outline_nm"] == [0, 0, 120 * MM, 70 * MM]
    assert result["array_nm"] == [0, 5 * MM, 120 * MM, 65 * MM]
    assert result["pitch_nm"] == [40 * MM, 30 * MM]
    assert result["rails_nm"] == [[0, 0, 120 * MM, 5 * MM], [0, 65 * MM, 120 * MM, 70 * MM]]
    # Board edges inside the panel only: two column lines and three row lines (rail edges and the middle).
    assert result["score_lines_nm"] == [
        [40 * MM, 0, 40 * MM, 70 * MM], [80 * MM, 0, 80 * MM, 70 * MM],
        [0, 5 * MM, 120 * MM, 5 * MM], [0, 35 * MM, 120 * MM, 35 * MM], [0, 65 * MM, 120 * MM, 65 * MM],
    ]
    assert result["cutouts_nm"] == []
    pads = {pad["name"]: pad for pad in result["pads"]}
    assert sorted(pads) == ["FID1", "FID2", "FID3", "TH1", "TH2", "TH3", "TH4"]
    assert pads["FID1"]["at_nm"] == [10 * MM, 2_500_000] and pads["FID1"]["mask_opening_nm"] == 2 * MM
    assert pads["FID3"]["at_nm"] == [110 * MM, 67_500_000]
    assert pads["TH4"]["at_nm"] == [116 * MM, 2_500_000] and pads["TH4"]["diameter_nm"] == 1_152_000


def test_four_fiducials_are_not_symmetric(tmp_path: Path) -> None:
    result = layout(tmp_path, {"columns": 2, "rows": 1, "rails": {}, "fiducials": {"count": 4}})
    at = [pad["at_nm"] for pad in result["pads"]]
    width = result["outline_nm"][2]
    assert at[3][0] == width - 15 * MM and at[0][0] == 10 * MM


def test_routed_panel_cuts_channels_and_keeps_one_tab_per_board_edge(tmp_path: Path) -> None:
    result = layout(tmp_path, {"columns": 2, "rows": 2, "gap_nm": 2 * MM, "rails": {"sides": ["bottom", "top"]}, "tab_width_nm": 3 * MM})
    assert result["separation"] == "routed"
    assert result["outline_nm"] == [0, 0, 82 * MM, 76 * MM]
    assert result["array_nm"] == [0, 7 * MM, 82 * MM, 69 * MM]
    cutouts = result["cutouts_nm"]
    # One vertical channel between the columns (3 pieces around 2 tabs) and three horizontal channels
    # (rail/board, board/board, board/rail), each 2 pieces per column.
    assert len(cutouts) == 3 + 3 * 2 * 2
    assert [40 * MM, 5 * MM, 42 * MM, 20_500_000] in cutouts
    for x1, y1, x2, y2 in cutouts:
        assert x2 > x1 and y2 > y1
    # Cutouts never overlap each other.
    for i, a in enumerate(cutouts):
        for b in cutouts[i + 1:]:
            assert a[2] <= b[0] or b[2] <= a[0] or a[3] <= b[1] or b[3] <= a[1]
    assert result["score_lines_nm"] == []


def test_rotation_swaps_the_board_size(tmp_path: Path) -> None:
    result = layout(tmp_path, {"columns": 1, "rows": 2, "rotation_deg": 90})
    assert result["outline_nm"] == [0, 0, 30 * MM, 80 * MM]
    assert result["board_size_nm"] == BOARD


@pytest.mark.parametrize(("panel", "code"), [
    ({"columns": 2, "rows": 1, "gap_nm": 2 * MM, "rails": {}, "rail_gap_nm": 0}, "PANEL_SEPARATION_MIXED"),
    ({"columns": 2, "rows": 1, "gap_nm": 500_000, "rails": {}}, "PANEL_GAP_TOO_SMALL"),
    ({"columns": 2, "rows": 1, "fiducials": {}}, "PANEL_RAILS_REQUIRED"),
    ({"columns": 2, "rows": 1, "rails": {"width_nm": 2 * MM}, "fiducials": {}}, "PANEL_RAIL_TOO_NARROW"),
    ({"columns": 2, "rows": 1, "rotation_deg": 45}, "PANEL_ROTATION_INVALID"),
    ({"columns": 0, "rows": 1}, "VALUE_OUT_OF_RANGE"),
    ({"columns": 2, "rows": 1, "spacing": 1}, "UNKNOWN_FIELD"),
    ({"columns": 2, "rows": 1, "rails": {"sides": ["middle"]}}, "PANEL_RAIL_SIDE_INVALID"),
    ({"columns": 30, "rows": 1}, "PANEL_TOO_LARGE"),
])
def test_invalid_panels_are_refused(tmp_path: Path, panel: dict, code: str) -> None:
    assert layout(tmp_path, panel)["error"] == code


# A connector that sticks 1.2 mm out of the board's left edge (like a USB-C receptacle), and a part well inside.
CONNECTOR = {"designator": "J1", "rect_nm": [-1_200_000, 10 * MM, 8 * MM, 19 * MM]}
INSIDE = {"designator": "U1", "rect_nm": [15 * MM, 10 * MM, 20 * MM, 15 * MM]}


def overhang(tmp_path: Path, panel: dict, parts: list[dict] = [CONNECTOR, INSIDE]) -> dict:
    return layout(tmp_path, panel, parts=parts)["part_overhang"]


def test_v_score_reports_a_part_over_the_neighbour_and_off_the_panel(tmp_path: Path) -> None:
    report = overhang(tmp_path, {"columns": 3, "rows": 2, "rails": {"width_nm": 5 * MM, "sides": ["bottom", "top"]}})
    assert report["overhangs"] == [
        {"designator": "J1", "side": "left", "overhang_nm": 1_200_000, "conflict": "neighbour_board", "boards": 4},
        {"designator": "J1", "side": "left", "overhang_nm": 1_200_000, "conflict": "panel_edge", "boards": 2},
    ]
    suggestion = report["suggestion"]
    assert suggestion["separation"] == "routed"
    # 1.2 mm rounded up to 0.5 mm; rails added on the side the part overhangs, existing rails kept.
    assert suggestion["gap_nm"] == 1_500_000 and suggestion["rail_gap_nm"] == 1_500_000
    assert suggestion["rails"] == {"sides": ["bottom", "top", "left"], "width_nm": 5 * MM}


def test_routed_with_enough_gap_and_a_rail_reports_nothing(tmp_path: Path) -> None:
    report = overhang(tmp_path, {"columns": 3, "rows": 2, "gap_nm": 2 * MM, "rails": {"sides": ["bottom", "top", "left"]}})
    assert report == {"overhangs": [], "suggestion": None}


def test_routed_reports_a_small_gap_and_a_missing_rail(tmp_path: Path) -> None:
    report = overhang(tmp_path, {"columns": 2, "rows": 2, "gap_nm": MM, "rails": {"sides": ["bottom", "top"]}})
    assert [(item["conflict"], item["boards"]) for item in report["overhangs"]] == [("neighbour_board", 2), ("panel_edge", 2)]
    assert report["suggestion"]["gap_nm"] == 1_500_000


def test_v_score_rail_on_the_overhanging_side_is_a_rail_conflict(tmp_path: Path) -> None:
    report = overhang(tmp_path, {"columns": 1, "rows": 1, "rails": {"sides": ["left", "right"]}})
    assert report["overhangs"] == [{"designator": "J1", "side": "left", "overhang_nm": 1_200_000, "conflict": "rail", "boards": 1}]


def test_rotation_moves_the_overhang_to_the_rotated_side(tmp_path: Path) -> None:
    # 90 degrees counter-clockwise: the board's left edge becomes the bottom edge.
    report = overhang(tmp_path, {"columns": 1, "rows": 2, "rotation_deg": 90}, [CONNECTOR])
    assert [(item["side"], item["conflict"], item["boards"]) for item in report["overhangs"]] == [
        ("bottom", "neighbour_board", 1), ("bottom", "panel_edge", 1)]
    assert report["suggestion"]["rails"] == {"sides": ["bottom"]}


def test_parts_inside_the_outline_report_nothing(tmp_path: Path) -> None:
    assert overhang(tmp_path, {"columns": 3, "rows": 2}, [INSIDE]) == {"overhangs": [], "suggestion": None}
