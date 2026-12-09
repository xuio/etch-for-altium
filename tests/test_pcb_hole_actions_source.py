"""Source contracts for pcb.via_types / pcb.counterholes / pcb.holes.inspect (live-proven on AD26, 2026-12-09)."""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
HOLES = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbHoleActions.cs").read_text()


def test_point_selectors_use_board_origin_millimetres_like_copper_inspect():
    assert '"at"' not in HOLES and "x_nm, y_nm" not in HOLES
    assert HOLES.count('"at_mm"') == 3  # via assignment, counterhole target, AtMm reader
    at_mm = HOLES[HOLES.index("static long[]? AtMm("):]
    assert "RoomActions.BoardOriginNm(board)" in at_mm[:600]
    assert 'JsonFields.Numbers(spec, "at_mm", 2, 2, "POINT_INVALID")' in at_mm[:600]


def test_addresses_are_board_origin_millimetres():
    assert "static string BoardMm(PCB.IPCB_Board board, int x, int y)" in HOLES
    for name in ("ViaAddress", "PadAddress"):
        body = re.search(rf"static string {name}\(PCB\.IPCB_Board board, .*?;\n", HOLES, re.S).group(0)
        assert "BoardMm(board," in body and "CoordToNanometers" not in body


def test_counterhole_detail_is_snake_case():
    spec = re.search(r"sealed record HoleSpec\((.*?)\);", HOLES).group(1)
    names = re.findall(r'JsonPropertyName\("([a-z_]+)"\)', spec)
    assert names == ["type", "side", "diameter_nm", "depth_nm", "angle_degrees"]
    assert "diameterNm" not in json.dumps(names)


def test_counterhole_list_falls_back_to_the_factory_and_compares_within_storage_loss():
    assert "?? NewCounterholeList(context, pad, change.Target)" in HOLES
    factory = HOLES[HOLES.index("static RT_PCB.IPCB_CounterHoleParamsList NewCounterholeList("):]
    assert "is not RT_PCB.IPCB_CounterHoleFactory factory" in factory[:900]
    assert '"COUNTERHOLE_FACTORY_UNAVAILABLE"' in factory[:2000]
    assert "if (!SameHoles(current, desired))" in HOLES
    same = HOLES[HOLES.index("static bool SameHoles("):][:500]
    assert "<= 1000" in same and "<= 0.01" in same
