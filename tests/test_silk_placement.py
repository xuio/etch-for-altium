"""Designator placement (pcb.silkscreen.plan/apply `auto`): the SDK-free SilkPlacementCore through ProviderDataCli
silk-place / silk-check on synthetic boards, plus source/catalogue assertions for the native wiring."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

from tests.providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbBoardFinishActions.cs").read_text(encoding="utf-8")
MM = 1_000_000
BOARD = [[0, 0], [40 * MM, 0], [40 * MM, 30 * MM], [0, 30 * MM]]


def run(tmp_path: Path, verb: str, document: dict) -> subprocess.CompletedProcess:
    path = tmp_path / f"{verb}.json"
    path.write_text(json.dumps(document), encoding="utf-8")
    return subprocess.run(["dotnet", str(ensure_cli()), verb, "--input", str(path)], text=True, capture_output=True)


def place(tmp_path: Path, document: dict) -> dict:
    result = run(tmp_path, "silk-place", document)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def part(designator, x, y, w=2 * MM, h=1 * MM, side="top", text=(1_400_000, 1_000_000)):
    return {"designator": designator, "side": side, "extent_nm": [x - w // 2, y - h // 2, x + w // 2, y + h // 2],
            "text_nm": list(text)}


def pads(designator, x, y, side="top"):
    return [{"side": side, "kind": "mask", "box_nm": [x + dx - 400_000, y - 400_000, x + dx + 400_000, y + 400_000],
             "owner": designator, "what": f"pad {designator}-{n}"} for n, dx in ((1, -700_000), (2, 700_000))]


def extents(*parts):
    return [{"side": p["side"], "kind": "extent", "box_nm": p["extent_nm"], "owner": p["designator"],
             "what": "component " + p["designator"]} for p in parts]


def test_lone_part_goes_above_its_extent(tmp_path):
    r1 = part("R1", 20 * MM, 15 * MM)
    out = place(tmp_path, {"outline_nm": BOARD, "components": [r1], "obstacles": pads("R1", 20 * MM, 15 * MM) + extents(r1)})
    [row] = out["placements"]
    assert row["position"] == "top" and row["rotation_deg"] == 0
    # extent top 15.5 mm + the largest gap (0.15 mm silk to silk) + 10 um margin + half the 1.0 mm text height
    assert row["centre_nm"] == [20 * MM, 16_160_000]
    assert out["unplaceable"] == [] and out["check"] == []


def test_blocked_top_falls_to_the_next_position_in_order(tmp_path):
    r1 = part("R1", 20 * MM, 15 * MM)
    blocker = {"side": "top", "kind": "silk", "box_nm": [18 * MM, 15_700_000, 22 * MM, 16_000_000], "what": "track"}
    out = place(tmp_path, {"outline_nm": BOARD, "components": [r1], "obstacles": [blocker] + extents(r1)})
    [row] = out["placements"]
    assert row["position"] == "bottom"


def test_board_edge_blocks_and_rotation_is_the_later_preference(tmp_path):
    # a vertical part on the left board edge: above/below blocked by neighbours, left blocked by the edge
    j1 = part("J1", 1 * MM, 15 * MM, w=1 * MM, h=6 * MM)
    top = {"side": "top", "kind": "extent", "box_nm": [0, 18_200_000, 10 * MM, 20 * MM], "owner": "X", "what": "component X"}
    bottom = {"side": "top", "kind": "extent", "box_nm": [0, 10 * MM, 10 * MM, 11_800_000], "owner": "Y", "what": "component Y"}
    right_silk = {"side": "top", "kind": "silk", "box_nm": [1_600_000, 12 * MM, 3_200_000, 18 * MM], "what": "outline"}
    out = place(tmp_path, {"outline_nm": BOARD, "components": [j1],
                           "obstacles": [top, bottom, right_silk] + extents(j1),
                           "settings": {"positions": ["top", "bottom", "left", "right"], "inside_body_fallback": False}})
    assert out["placements"] == []
    [miss] = out["unplaceable"]
    reasons = {(t["position"], t["rotation_deg"]): t["blocked_by"] for t in miss["tried"]}
    assert reasons[("left", 0)] == "Silk Outside Board Outline"
    assert reasons[("top", 0)].startswith("over component X")
    assert reasons[("right", 90)].startswith("Silk To Silk Clearance")


def test_dense_part_falls_back_inside_its_body(tmp_path):
    u1 = part("U1", 20 * MM, 15 * MM, w=6 * MM, h=6 * MM)
    ring = [{"side": "top", "kind": "extent", "box_nm": box, "owner": "N", "what": "component N"} for box in
            ([10 * MM, 18 * MM, 30 * MM, 25 * MM], [10 * MM, 5 * MM, 30 * MM, 12 * MM],
             [10 * MM, 12 * MM, 17 * MM, 18 * MM], [23 * MM, 12 * MM, 30 * MM, 18 * MM])]
    out = place(tmp_path, {"outline_nm": BOARD, "components": [u1], "obstacles": ring + extents(u1)})
    [row] = out["placements"]
    assert row["position"] == "body" and row["centre_nm"] == [20 * MM, 15 * MM]


def test_designators_never_overlap_each_other_and_order_is_deterministic(tmp_path):
    parts = [part(f"R{i}", 10 * MM + i * 2_500_000, 15 * MM) for i in range(1, 6)]
    obstacles = [o for p in parts for o in pads(p["designator"], (p["extent_nm"][0] + p["extent_nm"][2]) // 2, 15 * MM)]
    doc = {"outline_nm": BOARD, "components": parts, "obstacles": obstacles + extents(*parts)}
    first, second = place(tmp_path, doc), place(tmp_path, dict(doc, components=list(reversed(parts))))
    assert first == second
    assert len(first["placements"]) == 5 and first["check"] == []
    boxes = [row["box_nm"] for row in first["placements"]]
    for i, a in enumerate(boxes):
        for b in boxes[i + 1:]:
            gap = max(b[0] - a[2], a[0] - b[2], b[1] - a[3], a[1] - b[3])
            assert gap >= 150_000


def test_bottom_side_obstacles_do_not_block_top_text(tmp_path):
    r1 = part("R1", 20 * MM, 15 * MM)
    under = {"side": "bottom", "kind": "silk", "box_nm": [18 * MM, 15_600_000, 22 * MM, 17 * MM], "what": "bottom text"}
    out = place(tmp_path, {"outline_nm": BOARD, "components": [r1], "obstacles": [under] + extents(r1)})
    assert out["placements"][0]["position"] == "top"


def test_check_reports_altium_rule_names(tmp_path):
    doc = {"outline_nm": BOARD, "settings": {},
           "obstacles": [{"side": "top", "kind": "mask", "box_nm": [0, 0, MM, MM], "what": "pad R1-1"},
                         {"side": "top", "kind": "silk", "box_nm": [5 * MM, 5 * MM, 6 * MM, 6 * MM], "what": "track"}],
           "texts": [{"designator": "R1", "side": "top", "box_nm": [500_000, 500_000, 2 * MM, 2 * MM]},
                     {"designator": "R2", "side": "top", "box_nm": [5_500_000, 6_050_000, 7 * MM, 7 * MM]},
                     {"designator": "R3", "side": "top", "box_nm": [6_500_000, 6_500_000, 8 * MM, 8 * MM]},
                     {"designator": "R4", "side": "top", "box_nm": [39 * MM, 10 * MM, 41 * MM, 11 * MM]}]}
    result = run(tmp_path, "silk-check", doc)
    assert result.returncode == 0, result.stderr
    rows = {(row["rule"], row["designator"], row["against"]) for row in json.loads(result.stdout)}
    assert rows == {("Silk To Solder Mask Clearance", "R1", "pad R1-1"),
                    ("Silk To Silk Clearance", "R2", "track"), ("Silk To Silk Clearance", "R2", "designator R3"),
                    ("Silk Outside Board Outline", "R4", "board outline")}


def test_invalid_settings_are_refused(tmp_path):
    result = run(tmp_path, "silk-place", {"components": [], "settings": {"positions": ["above"]}})
    assert result.returncode == 2 and "SILK_AUTO_POSITIONS_INVALID" in result.stderr
    result = run(tmp_path, "silk-place", {"components": [], "settings": {"text_height_nm": 10}})
    assert result.returncode == 2 and "SILK_AUTO_VALUE_OUT_OF_RANGE" in result.stderr


def test_native_wiring_uses_the_core_and_reads_back():
    assert "SilkPlacementCore.Place(" in PLUGIN and "SilkPlacementCore.Check(" in PLUGIN
    assert '"auto"' in PLUGIN and "SILKSCREEN_AUTO_READBACK" in PLUGIN


def test_profile_constants_become_the_auto_object(tmp_path):
    from etch_for_altium import drawing_profile as dp
    auto = dp.designator_auto(dp.load("etch-default"))
    assert auto["text_height_nm"] == 1_000_000 and auto["stroke_width_nm"] == 150_000
    assert auto["rotations_deg"] == [0, 90] and auto["positions"][0] == "top" and auto["use_board_rules"] is True
    # the core accepts the profile object once use_board_rules (a native-side switch) is removed
    settings = {key: value for key, value in auto.items() if key != "use_board_rules"}
    out = place(tmp_path, {"outline_nm": BOARD, "components": [part("R1", 20 * MM, 15 * MM)], "settings": settings})
    assert out["settings"]["text_height_nm"] == 1_000_000 and len(out["placements"]) == 1
