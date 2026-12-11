"""IR-4B: Board.placement() / Board.rooms() compile to <board>.placement.json and <board>.rooms.json, offline."""
from __future__ import annotations

from pathlib import Path

import pytest

from etch_for_altium.design import DesignError, Place, Room
from etch_for_altium.design.compiler import _natural, compile_design, content_hash, load_design, split_documents
from etch_for_altium.etch_lengths import coord_to_nm, nm_to_coord
from etch_for_altium.room_edits import apply_room_plan, mint

ROOT = Path(__file__).resolve().parents[1]
BENCH1 = ROOT / "examples/test-boards/bench1"
HERE = Path(__file__).read_text(encoding="utf-8").splitlines()
MM = 1_000_000


def S(nm: int) -> int:
    """The nm value a pull reads back: Altium stores whole coordinates (1 coord = 2.54 nm)."""
    return coord_to_nm(nm_to_coord(nm))


def _board():
    return load_design(str(BENCH1 / "bench1.py"))


def _docs(board):
    return split_documents(compile_design(board, source_root=str(BENCH1)))


def _line(marker: str) -> int:
    hits = [i for i, text in enumerate(HERE, 1) if marker in text and "_line(" not in text]
    assert len(hits) == 1, marker
    return hits[0]


def _parts(board):
    ir = compile_design(board, source_root=str(BENCH1))
    return {row["designator"]: row for row in ir["parts"].values()}


def test_placement_emits_the_declared_placement_file_on_the_coordinate_lattice():
    board = _board()
    board.placement = lambda: [
        Place("U3", "20mm", "15mm", rotation="-90", side="bottom"),
        Place("C1", "10mm", "0.0001mm", rotation="450"),  # mark-c1
    ]
    ir = compile_design(board, source_root=str(BENCH1))
    docs = split_documents(ir)
    assert docs["Bench1.placement.json"] == {
        "schema": "org.etch.pcb-placement-plan", "status": "declared",
        "moves": [
            {"designator": "C1", "to": {"at_nm": [10 * MM, 99], "rotation_udeg": 90_000_000}, "side": "top"},
            {"designator": "U3", "to": {"at_nm": [20_000_001, 15 * MM], "rotation_udeg": 270_000_000}, "side": "bottom"},
        ]}
    assert S(20 * MM) == 20_000_001 and S(10 * MM) == 10 * MM and S(100) == 99
    assert [p["designator"] for p in ir["placement"]] == ["C1", "U3"]
    assert ir["source_map"]["placement.C1"].endswith(f"test_design_layout.py:{_line('# mark-c1')}")
    assert "Bench1.rooms.json" not in docs


def test_rooms_emit_the_room_plan_form_and_apply_room_plan_takes_it():
    board = _board()
    board.rooms = lambda: [
        Room("PWR", rect=("12mm", "2mm", "2mm", "10mm"), sheets=["POWER"]),
        Room("ESD", polygon=[("0mm", "0mm"), ("5mm", "0mm"), ("5mm", "5mm")], members=["U4", "U3"], side="bottom"),
    ]
    parts = _parts(_board())
    power = sorted((d for d, row in parts.items() if row["sheet"] == "POWER"), key=_natural)
    docs = _docs(board)
    plan = docs["Bench1.rooms.json"]
    assert plan["schema"] == "org.etch.pcb-room-plan" and plan["status"] == "planned"
    esd, pwr = plan["rooms"]
    assert pwr == {"action": "create", "name": "PWR", "component_class": "PWR",
                   "boundary_nm": [[S(2 * MM), S(2 * MM)], [S(12 * MM), S(2 * MM)], [S(12 * MM), S(10 * MM)], [S(2 * MM), S(10 * MM)]],
                   "shape_kind": "rectangle", "rectangle_nm": [S(2 * MM), S(2 * MM), S(12 * MM), S(10 * MM)],
                   "constraint_layer_id": 1, "constraint_layer_name": "eV6_TopLayer", "confinement_style": 0,
                   "lock_components": False, "enabled": True}
    assert esd["shape_kind"] == "polygon" and esd["rectangle_nm"] is None
    assert esd["boundary_nm"] == [[0, 0], [S(5 * MM), 0], [S(5 * MM), S(5 * MM)]]
    assert (esd["constraint_layer_id"], esd["constraint_layer_name"]) == (32, "eV6_BottomLayer")
    assert plan["component_classes"] == [{"action": "create", "name": "ESD", "members": ["U3", "U4"]},
                                         {"action": "create", "name": "PWR", "members": power}]
    assert "Bench1.placement.json" not in docs

    def row(address, kind, spec):
        return {"schema": "org.etch.pcb-resource", "version": "2.0.0", "address": address, "resource_type": kind,
                "ownership": "observe", "spec": spec,
                "altium": {"object_kind": "x", "round_trip_required": True, "properties": {}}}
    pulled = {"classes": [], "rooms": [],
              "components": [row(f"pcb/component/{d.lower()}", "component", {"designator": d}) for d in parts]}
    touched = apply_room_plan(pulled, plan)
    assert set(touched["rooms"]) == {mint("pcb/room/", "ESD"), mint("pcb/room/", "PWR")}
    assert len(touched["classes"]) == 2 and len(pulled["rooms"]) == 2


@pytest.mark.parametrize("case, code", [
    ("unknown", "PLACE_UNKNOWN_DESIGNATOR"),
    ("duplicate", "PLACE_DUPLICATE"),
    ("outside", "PLACE_OUTSIDE_OUTLINE"),
    ("member", "ROOM_MEMBER_UNKNOWN"),
    ("sheet", "ROOM_SHEET_UNKNOWN"),
    ("room_twice", "ROOM_DUPLICATE"),
])
def test_layout_refusals_carry_the_source_line(case, code):
    board = _board()
    if case == "unknown":
        board.placement = lambda: [Place("Z99", "1mm", "1mm")]  # mark-unknown
    elif case == "duplicate":
        board.placement = lambda: [Place("C1", "1mm", "1mm"), Place("C1", "2mm", "1mm")]  # mark-duplicate
    elif case == "outside":
        board.placement = lambda: [Place("C1", "41mm", "1mm")]  # mark-outside
    elif case == "member":
        board.rooms = lambda: [Room("A", rect=("0mm", "0mm", "1mm", "1mm"), members=["Z99"])]  # mark-member
    elif case == "sheet":
        board.rooms = lambda: [Room("A", rect=("0mm", "0mm", "1mm", "1mm"), sheets=["NOPE"])]  # mark-sheet
    else:
        board.rooms = lambda: [Room("A", rect=("0mm", "0mm", "1mm", "1mm"), members=["C1"]),
                               Room("A", rect=("1mm", "0mm", "2mm", "1mm"), members=["U3"])]  # mark-room_twice
    with pytest.raises(DesignError) as e:
        compile_design(board, source_root=str(BENCH1))
    found = [f for f in e.value.findings if f["code"] == code]
    assert found, str(e.value)
    assert found[0]["source"] == f"<ext>/test_design_layout.py:{_line(f'# mark-{case}')}"


def test_on_the_outline_edge_is_inside():
    board = _board()
    board.placement = lambda: [Place("C1", "40mm", "30mm")]
    assert _docs(board)["Bench1.placement.json"]["moves"][0]["to"]["at_nm"] == [S(40 * MM), S(30 * MM)]


@pytest.mark.parametrize("make, code", [
    (lambda: Place("C1", "1mm", "1mm", side="inner"), "PLACE_INVALID"),
    (lambda: Place("C1", 1.5, "1mm"), "FLOAT_QUANTITY"),
    (lambda: Room("A", members=["C1"]), "ROOM_INVALID"),
    (lambda: Room("A", rect=("0mm", "0mm", "1mm", "1mm")), "ROOM_INVALID"),
])
def test_bad_place_or_room_arguments_are_refused_at_the_call(make, code):
    with pytest.raises(DesignError) as e:
        make()
    assert e.value.code == code


def test_board_without_layout_hooks_emits_neither_file_and_keeps_its_hash():
    plain = compile_design(_board(), source_root=str(BENCH1))
    assert "placement" not in plain and "rooms" not in plain
    docs = split_documents(plain)
    assert not [n for n in docs if n.endswith((".placement.json", ".rooms.json"))]
    board = _board()
    board.placement = lambda: [Place("C1", "1mm", "1mm")]
    placed = compile_design(board, source_root=str(BENCH1))
    assert placed["content_hash"] != plain["content_hash"]
    rest = {k: v for k, v in placed.items() if k not in ("placement", "content_hash", "source_map")}
    assert content_hash(rest) == plain["content_hash"]


def _down(nm: int) -> int:
    return coord_to_nm(nm * 50 // 127)


def _up(nm: int) -> int:
    return coord_to_nm(-(-nm * 50 // 127))


def test_margin_room_wraps_the_member_pads_plus_margin_rounded_outward():
    # CAPC1608X90N: two 0.9 x 0.95 mm pads at x = +-0.775 mm -> pads span +-1.225 mm by +-0.475 mm
    board = _board()
    board.placement = lambda: [Place("C1", "10mm", "10mm"), Place("C10", "20mm", "10mm", rotation="90")]
    board.rooms = lambda: [Room("A", margin="0.5mm", members=["C1", "C10"])]
    warnings: list[str] = []
    room = compile_design(board, source_root=str(BENCH1), warnings=warnings)["rooms"][0]
    x1, y1, x2, y2 = _down(8_275_000), _down(8_275_000), _up(20_975_000), _up(11_725_000)
    assert x1 <= 8_275_000 and x2 >= 20_975_000  # snapped outward (floor/ceil coord), never inward
    assert room["shape_kind"] == "rectangle" and room["rectangle_nm"] == [x1, y1, x2, y2]
    assert room["boundary_nm"] == [[x1, y1], [x2, y1], [x2, y2], [x1, y2]]
    assert not [w for w in warnings if w.startswith("ROOM_TIGHTER_THAN_MEMBERS")]


def test_a_hand_rect_tighter_than_its_members_warns_and_still_compiles():
    board = _board()
    board.placement = lambda: [Place("C1", "10mm", "10mm"), Place("C10", "20mm", "10mm")]
    board.rooms = lambda: [Room("A", rect=("9mm", "9mm", "11mm", "11mm"), members=["C1"]),
                           Room("B", rect=("18mm", "8mm", "22mm", "12mm"), members=["C10"])]
    warnings: list[str] = []
    ir = compile_design(board, source_root=str(BENCH1), warnings=warnings)
    assert [r["name"] for r in ir["rooms"]] == ["A", "B"]
    tight = [w for w in warnings if w.startswith("ROOM_TIGHTER_THAN_MEMBERS")]
    assert len(tight) == 1 and "Room A" in tight[0] and "C1" in tight[0], warnings


@pytest.mark.parametrize("placed", [False, True])
def test_a_margin_room_member_without_geometry_is_refused(placed):
    board = _board()
    if placed:
        board.placement = lambda: [Place("C1", "10mm", "10mm")]
    board.rooms = lambda: [Room("A", margin="0.5mm", members=["C1", "C10"])]
    with pytest.raises(DesignError) as e:
        compile_design(board, source_root=str(BENCH1))
    found = [f for f in e.value.findings if f["code"] == "ROOM_MEMBER_GEOMETRY_UNKNOWN"]
    assert found and "C10" in found[0]["message"] and ("C1," in found[0]["message"]) is not placed, str(e.value)


@pytest.mark.parametrize("kwargs", [dict(rect=("0mm", "0mm", "1mm", "1mm"), margin="1mm"), dict(margin="-1mm")])
def test_margin_is_exclusive_and_not_negative(kwargs):
    with pytest.raises(DesignError) as e:
        Room("A", members=["C1"], **kwargs)
    assert e.value.code == "ROOM_INVALID"


def test_room_codes_are_registered():
    from etch_for_altium import etch_errors
    text = (ROOT / "docs" / "ERROR-CODES.md").read_text(encoding="utf-8")
    for code in ("ROOM_MEMBER_GEOMETRY_UNKNOWN", "ROOM_TIGHTER_THAN_MEMBERS"):
        assert etch_errors.CODES[code][0] is False and f"`{code}`" in text
