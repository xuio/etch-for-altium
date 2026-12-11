"""SCH-TOOLS2 (H168 item 1): Q1 ``pins``, G2 ``Sheet.wire``, G3 ``Sheet.attach`` of the design front end.

Evidence for the rotation math: no Altium pin-end readback exists for BENCH1 (connectivity inspect carries no
coordinates), so the check is the applied BENCH1 book: every pin of expected_netlist.json, placed with the book's
symbol at/rotation/mirror, must end on a contact point of that sheet (sheet-geometry.json, extracted from the same
book, sha 9832c337...). BENCH1 uses rotation 0/90/270 and no mirror; mirror and 180 rest on the hand-computed
cases below and on the native LDO table (SCH-LINT1B: Altium rotates counter-clockwise first, then flips X;
SHEET-DRAWING-PLAN-SPEC.md section d).
"""
from __future__ import annotations

import importlib.util
import json
from pathlib import Path

import pytest

from etch_for_altium.design import (DesignError, Length, Library, Sheet, Symbol, from_tcoord, length, pins,
                                    to_tcoord)

ROOT = Path(__file__).resolve().parents[1]
BENCH1 = ROOT / "examples" / "test-boards" / "bench1"
MIL = 25_400  # nm


def M(x: int, y: int) -> tuple[int, int]:
    """Hand-computed expectation in mil -> nm."""
    return (x * MIL, y * MIL)


def T(x: int, y: int) -> tuple[str, str]:
    """A typed sheet point in mil."""
    return (f"{x}mil", f"{y}mil")


def _symbol(extra: list[dict] | None = None) -> Symbol:
    """Pin 1 at (100, 0) mil, length 200, pointing right (end (300, 0)); pin 2 at (0, 100), length 100, pointing up
    (end (0, 200)); body rectangle (-100, -50)..(100, 50); designator at (0, 90)."""
    prims = [
        {"kind": "pin", "designator": "1", "name": "A", "at": ["100mil", "0mil"], "length": "200mil",
         "orientation": "0 Degrees"},
        {"kind": "pin", "designator": "2", "name": "B", "at": ["0mil", "100mil"], "length": "100mil",
         "orientation": "90 Degrees"},
        {"kind": "rectangle", "at": ["-100mil", "-50mil"], "corner": ["100mil", "50mil"]},
        {"kind": "designator", "at": ["0mil", "90mil"], "justification": "Bottom Center", "autoposition": True},
    ] + (extra or [])
    return Symbol(Library("T", "SchLib"), "TST", {"primitives": prims})


def _refused(exc: pytest.ExceptionInfo) -> list[str]:
    assert exc.value.code == "SCH_WIRE_REFUSED"
    return [f["code"] for f in exc.value.findings]


# ---------------------------------------------------------------- Q1

# (rot, mirror) -> (pin 1 end, pin 1 direction, pin 2 end, pin 2 direction), origin (1000, 1000) mil, by hand
HAND = {
    (0, False): (M(1300, 1000), 0, M(1000, 1200), 90),
    (90, False): (M(1000, 1300), 90, M(800, 1000), 180),
    (180, False): (M(700, 1000), 180, M(1000, 800), 270),
    (270, False): (M(1000, 700), 270, M(1200, 1000), 0),
    (0, True): (M(700, 1000), 180, M(1000, 1200), 90),
    (90, True): (M(1000, 1300), 90, M(1200, 1000), 0),
    (180, True): (M(1300, 1000), 0, M(1000, 800), 270),
    (270, True): (M(1000, 700), 270, M(800, 1000), 180),
}


@pytest.mark.parametrize("rot,mirror", sorted(HAND))
def test_pins_rotation_and_mirror_hand_cases(rot, mirror):
    placed = pins(_symbol(), T(1000, 1000), rot, mirror)
    e1, d1, e2, d2 = HAND[(rot, mirror)]
    assert (placed.pin(1).end, placed.pin(1).direction) == (e1, d1)
    assert (placed.pin("2").end, placed.pin("2").direction) == (e2, d2)
    assert placed.pin(1).name == "A" and placed.pin(2).name == "B"


def _ldo() -> Symbol:
    """The Bench1 LDO as Altium reads it back at rot 0: pins 1/3/2 at x 0 pointing left, 5/4 at x 900 pointing
    right, length 200 mil."""
    prims = [{"kind": "pin", "designator": d, "name": d, "at": [f"{x}mil", f"{y}mil"], "length": "200mil",
              "orientation": f"{o} Degrees"}
             for d, x, y, o in (("1", 0, -100, 180), ("3", 0, -300, 180), ("2", 0, -500, 180),
                                ("5", 900, -100, 0), ("4", 900, -300, 0))]
    return Symbol(Library("Bench1", "SchLib"), "LDO", {"primitives": prims})


# Native truth (SCH-LINT1B, par5 schematic.pin.terminal.hunt job 0ace7fa7, UB1..UB4M): (rot, mirror) ->
# electrical ends of pins 1, 3, 2, 5, 4 in mil from the part origin, then the direction of pins 1/3/2 and 5/4.
LDO_NATIVE = {
    (0, False): ([(-200, -100), (-200, -300), (-200, -500), (1100, -100), (1100, -300)], 180, 0),
    (90, False): ([(100, -200), (300, -200), (500, -200), (100, 1100), (300, 1100)], 270, 90),
    (180, False): ([(200, 100), (200, 300), (200, 500), (-1100, 100), (-1100, 300)], 0, 180),
    (270, False): ([(-100, 200), (-300, 200), (-500, 200), (-100, -1100), (-300, -1100)], 90, 270),
    (0, True): ([(200, -100), (200, -300), (200, -500), (-1100, -100), (-1100, -300)], 0, 180),
    (90, True): ([(-100, -200), (-300, -200), (-500, -200), (-100, 1100), (-300, 1100)], 270, 90),
    (180, True): ([(-200, 100), (-200, 300), (-200, 500), (1100, 100), (1100, 300)], 180, 0),
    (270, True): ([(100, 200), (300, 200), (500, 200), (100, -1100), (300, -1100)], 90, 270),
}


@pytest.mark.parametrize("rot,mirror", sorted(LDO_NATIVE))
def test_pins_match_altium_native_ldo_readback(rot, mirror):
    """Mirrored parts: Altium rotates first, then flips X (a mirrored rot 90 part is not etch's old rot 270)."""
    placed = pins(_ldo(), T(2000, 3000), rot, mirror)
    ends, d_left, d_right = LDO_NATIVE[(rot, mirror)]
    got = [placed.pin(d).end for d in ("1", "3", "2", "5", "4")]
    assert got == [M(2000 + x, 3000 + y) for x, y in ends]
    assert [placed.pin(d).direction for d in ("1", "3", "2", "5", "4")] == [d_left] * 3 + [d_right] * 2


def test_pins_body_box_and_text_anchor():
    p0 = pins(_symbol(), T(1000, 1000))
    assert p0.body == (*M(900, 950), *M(1100, 1050))
    assert p0.pin(1).base == M(1100, 1000)
    p90 = pins(_symbol(), T(1000, 1000), 90)
    assert p90.body == (*M(950, 900), *M(1050, 1100))
    assert p90.texts["designator"] == {"anchor": M(910, 1000), "justification": "Bottom Center", "autoposition": True}


def test_pins_refusals():
    with pytest.raises(DesignError) as e:
        pins(_symbol(), T(0, 0), 45)
    assert e.value.code == "SCH_ROTATION"
    with pytest.raises(DesignError) as e:
        pins(_symbol(), T(0, 0), 0, 1)
    assert e.value.code == "SCH_ROTATION"
    with pytest.raises(DesignError) as e:
        pins(_symbol(), T(0, 0)).pin(9)
    assert e.value.code == "SCH_PIN_UNKNOWN"
    with pytest.raises(DesignError) as e:
        pins(object(), T(0, 0))
    assert e.value.code == "SCH_NO_SYMBOL"
    with pytest.raises(DesignError) as e:
        pins(_symbol([{"kind": "arc", "at": ["0mil", "0mil"]}]), T(0, 0))
    assert e.value.code == "SCH_PRIMITIVE_UNKNOWN"


def _bench1_hits(ignore_rotation: bool = False) -> tuple[int, int]:
    spec = importlib.util.spec_from_file_location("bench1_library_schtools", BENCH1 / "bench1_library.py")
    lib = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(lib)
    syms = {v.name: v for v in vars(lib).values() if isinstance(v, Symbol)}
    geo = json.loads((BENCH1 / "sheet-geometry.json").read_text(encoding="utf-8"))
    nets = json.loads((BENCH1 / "expected_netlist.json").read_text(encoding="utf-8"))
    assert geo["book_sha256"] == nets["book_sha256"]
    placed = {}
    for page, sheet in geo["sheets"].items():
        for s in sheet["symbols"]:
            rot = 0 if ignore_rotation else s["rotation"]
            at = (Length(from_tcoord(s["at"][0])), Length(from_tcoord(s["at"][1])))
            placed[(page, s["designator"])] = pins(syms[s["lib_ref"]], at, rot, s["mirrored"])
    contacts = {page: {(from_tcoord(x), from_tcoord(y)) for x, y in sheet["contact_points"]}
                for page, sheet in geo["sheets"].items()}
    hits = total = 0
    for net in nets["expected_netlist"]:
        for member in net["members"]:
            page, rest = member.split(":", 1)[1].split("::")
            des, pin = rest.rsplit(".", 1)
            total += 1
            hits += placed[(page, des)].pin(pin).end in contacts[page]
    return hits, total


def test_bench1_every_netlist_pin_end_is_a_contact_point():
    hits, total = _bench1_hits()
    assert (hits, total) == (150, 150)
    # control: placing every symbol unrotated must miss (the check can fail). Limit: every rotated BENCH1 symbol
    # has a point-symmetric pin-end set, so 90 vs 270 (CCW vs CW) is not told apart here; the hand cases carry it.
    wrong, _ = _bench1_hits(ignore_rotation=True)
    assert wrong < total


# ---------------------------------------------------------------- typed lengths (H170)

def test_bare_numbers_and_floats_are_refused():
    for bad in (100, "100"):
        with pytest.raises(DesignError) as e:
            length(bad)
        assert e.value.code == "BARE_LENGTH"
    for bad, code in (("mil", "LENGTH_SYNTAX"), ("5 furlong", "LENGTH_UNIT_UNKNOWN"), ("1e3mm", "LENGTH_SYNTAX")):
        with pytest.raises(DesignError) as e:
            length(bad)
        assert e.value.code == code  # U1 codes (etch_lengths)
    with pytest.raises(DesignError) as e:
        length(1.5)
    assert e.value.code == "FLOAT_QUANTITY"
    with pytest.raises(DesignError) as e:
        Length(1.0)
    assert e.value.code == "FLOAT_QUANTITY"
    assert length("1.5 mm") == Length(1_500_000)  # U1 string form allows a space before the unit
    with pytest.raises(DesignError) as e:
        pins(_symbol(), (100, 100))
    assert e.value.code == "BARE_LENGTH"
    with pytest.raises(DesignError) as e:
        Sheet("S").wire((0, 0), T(100, 0))
    assert e.value.code == "BARE_LENGTH"
    with pytest.raises(DesignError) as e:
        length("0.5nm")
    assert e.value.code == "QUANTITY_PRECISION"
    assert length("2.54mm") == length("100mil") == Length(2_540_000)


def test_tcoord_is_exact_or_refused():
    assert to_tcoord(MIL) == 10_000 and from_tcoord(10_000) == MIL
    with pytest.raises(DesignError) as e:
        to_tcoord(1)
    assert e.value.code == "SCH_UNIT_UNREPRESENTABLE"


# ---------------------------------------------------------------- G2

def _sheet_with_a() -> Sheet:
    s = Sheet("S")
    s.wire(T(0, 0), T(1000, 0))
    return s


@pytest.mark.parametrize("args,code", [
    ((T(0, 0), T(100, 100)), "SCH_WIRE_NOT_ORTHOGONAL"),
    ((T(0, 0), T(0, 0)), "SCH_WIRE_ZERO_SEGMENT"),
    ((T(0, 0), T(50, 0)), "SCH_OFF_GRID"),
])
def test_wire_geometry_refusals(args, code):
    with pytest.raises(DesignError) as e:
        Sheet("S").wire(*args)
    assert code in _refused(e)


def test_wire_refuses_through_a_contact_overlap_and_corner_on_wire():
    s = _sheet_with_a()
    with pytest.raises(DesignError) as e:
        s.wire(T(0, -500), T(0, 500))
    assert _refused(e) == ["SCH_WIRE_THROUGH_POINT"]
    with pytest.raises(DesignError) as e:
        s.wire(T(500, 0), T(1500, 0))
    assert "SCH_WIRE_OVERLAP" in _refused(e)
    with pytest.raises(DesignError) as e:
        s.wire(T(300, -500), T(300, 500), via=[T(300, 0)])
    assert "SCH_VERTEX_ON_WIRE" in _refused(e)
    with pytest.raises(DesignError) as e:
        s.wire(T(2000, 0), T(2000, 500), via=[T(2000, 0)])
    assert "SCH_WIRE_ZERO_SEGMENT" in _refused(e)
    assert s.wires == [[M(0, 0), M(1000, 0)]] and s.junctions == []


def test_wire_through_a_pin_end_is_refused():
    s = Sheet("S")
    p = s.place(_symbol(), T(1000, 1000))
    assert p.pin(1).end == M(1300, 1000)
    with pytest.raises(DesignError) as e:
        s.wire(T(1300, 500), T(1300, 1500))
    assert _refused(e) == ["SCH_WIRE_THROUGH_POINT"]


def test_t_join_inserts_the_vertex_and_one_junction_x_join_refused_and_rolled_back():
    s = _sheet_with_a()
    s.wire(T(500, 0), T(500, 500))
    assert s.wires[0] == [M(0, 0), M(500, 0), M(1000, 0)]
    assert s.junctions == [M(500, 0)]
    before = ([list(w) for w in s.wires], list(s.junctions))
    with pytest.raises(DesignError) as e:
        s.wire(T(500, 0), T(500, -500))
    assert _refused(e) == ["SCH_X_JOIN"]
    assert ([list(w) for w in s.wires], list(s.junctions)) == before


def test_continuation_at_a_wire_end_gets_no_junction():
    s = _sheet_with_a()
    s.wire(T(1000, 0), T(1000, 500))
    assert s.junctions == [] and len(s.wires) == 2


def test_wire_ends_at_pin_ends():
    s = Sheet("S")
    a = s.place(_symbol(), T(1000, 1000))
    assert s.wire(a.pin(1), a.pin(2), via=[T(1300, 1200)]) == [M(1300, 1000), M(1300, 1200), M(1000, 1200)]


def test_place_refusals():
    s = Sheet("S")
    sym = _symbol()
    with pytest.raises(DesignError) as e:
        s.place(sym, T(1050, 1000))
    assert e.value.code == "SCH_OFF_GRID"
    s.place(sym, T(1000, 1000))
    with pytest.raises(DesignError) as e:
        s.place(sym, T(2000, 1000))
    assert e.value.code == "SCH_PLACE_TWICE"


# ---------------------------------------------------------------- G3

def _placed() -> tuple[Sheet, object]:
    s = Sheet("S")
    return s, s.place(_symbol(), T(1000, 1000))


def test_attach_power_stub_and_style():
    s, p = _placed()
    item = s.attach("power", p.pin(1), net="3V3")
    assert item == {"kind": "power_port", "net": "3V3", "style": "bar", "at": M(1500, 1000), "rotation": 0}
    assert s.wires == [[M(1300, 1000), M(1500, 1000)]]
    assert s.attach("power", p.pin(2), net="GND")["style"] == "power_gnd"


def test_attach_port_side_is_the_stub_direction():
    # ASSUMED from one book sample (BENCH1 port PT USB_D_N: the wire ends at the port 'at', side = run direction)
    s, p = _placed()
    item = s.attach("port", p.pin(1), net="USB_D_N", stub="300mil")
    assert (item["at"], item["side"], item["width"]) == (M(1600, 1000), "right", 800 * MIL)



def test_attach_refuses_a_label_and_a_port_of_one_name_on_one_sheet():
    # SHEET-PORT3: Altium does not join a port and a same-name net label on one sheet
    s, p = _placed()
    s.attach("port", p.pin(1), net="USB_D_N")
    with pytest.raises(DesignError) as e:
        s.attach("label", p.pin(2), net="USB_D_N", side="right")
    assert e.value.code == "SCH_PORT_LABEL_SAME_NAME" and "wire" in str(e.value)
    s, p = _placed()
    s.attach("label", p.pin(2), net="USB_D_N", side="right")
    with pytest.raises(DesignError) as e:
        s.attach("port", p.pin(1), net="USB_D_N")
    assert e.value.code == "SCH_PORT_LABEL_SAME_NAME"

@pytest.mark.parametrize("rot", [0, 180])  # pin 2 points up (0) or down (180)
def test_attach_port_on_a_vertical_pin_needs_left_or_right(rot):
    # SHEET-PORT1: the plan core accepts only left/right port sides (SheetDrawingPlanCore.cs); never emit up/down
    s = Sheet("MCU")
    p = s.place(_symbol(), T(1000, 1000), rot=rot)
    for side in (None, "up", "down"):
        if side == ("down" if rot == 0 else "up"):
            continue  # back into the body: its own refusal
        with pytest.raises(DesignError) as e:
            s.attach("port", p.pin(2), net="USB_D_P", side=side)
        msg = str(e.value)
        assert e.value.code == "SCH_ATTACH", side
        assert all(w in msg for w in ("MCU", "USB_D_P", "TST", "pin 2", "side='left'", "side='right'")), msg
    assert s.items == [] and s.wires == []
    item = s.attach("port", p.pin(2), net="USB_D_P", side="right")
    assert item["side"] == "right" and item["kind"] == "port"
    assert s.objects()[-1]["side"] == "right"


def test_attach_enum_values_match_the_plan_core():
    # SHEET-PORT1 audit: io_type and power style are refused at attach, not after compile
    s, p = _placed()
    for kind, kw in (("port", {"io": "inout"}), ("power", {"style": "triangle"})):
        with pytest.raises(DesignError) as e:
            s.attach(kind, p.pin(1), net="X", **kw)
        assert e.value.code == "SCH_ATTACH" and repr(next(iter(kw.values()))) in str(e.value), kind
    assert s.items == [] and s.wires == []
    for io in ("input", "output", "bidirectional", "unspecified"):
        s2, p2 = _placed()
        assert s2.attach("port", p2.pin(1), net="X", io=io)["io_type"] == io
    for st in ("bar", "arrow", "wave", "power_gnd", "signal_gnd", "earth", "circle"):
        s2, p2 = _placed()
        assert s2.attach("power", p2.pin(1), net="X", style=st)["style"] == st


def test_attach_label_sits_on_an_inner_wire_vertex():
    s, p = _placed()
    item = s.attach("label", p.pin(1), net="SDA")  # default stub: 70 mil x 3 + 200 = 410 -> 500 mil
    assert item["at"] == M(1400, 1000) and item["rotation"] == 0
    assert item["wire"] == [M(1300, 1000), M(1400, 1000), M(1800, 1000)]
    # ASSUMED: label rotation 90 on a vertical stub (BENCH1 book labels carry no rotation field)
    s, p = _placed()
    item = s.attach("label", p.pin(1), net="SDA", side="up")
    assert item["wire"] == [M(1300, 1000), M(1500, 1000), M(1500, 1100), M(1500, 1500)]
    assert (item["at"], item["rotation"]) == (M(1500, 1100), 90)


def test_attach_no_erc_and_refusals():
    s, p = _placed()
    assert s.attach("no_erc", p.pin(2)) == {"kind": "no_erc", "at": M(1000, 1200)}
    for kw, kind, pin in (({}, "no_erc", "2"), ({"net": "X"}, "no_erc", "1"), ({"net": "X", "side": "left"},
                          "label", "1"), ({"net": "X", "stub": "100mil"}, "label", "1"), ({}, "power", "1"),
                          ({"net": "X"}, "wire", "1"), ({"net": "X", "side": "north"}, "power", "1")):
        with pytest.raises(DesignError) as e:
            s.attach(kind, p.pin(pin), **kw)
        assert e.value.code == "SCH_ATTACH", (kind, kw)
    with pytest.raises(DesignError) as e:
        s.attach("power", T(0, 0), net="X")
    assert e.value.code == "SCH_NOT_PLACED"


def test_objects_are_book_form_in_tcoord():
    s, p = _placed()
    s.wire(T(0, 0), T(1000, 0))
    s.wire(T(500, 0), T(500, 500))
    s.attach("label", p.pin(1), net="SDA")
    objs = s.objects()
    kinds = [o["kind"] for o in objs]
    assert kinds == ["symbol", "wire", "wire", "wire", "junction", "net_label"]
    assert objs[0] == {"kind": "symbol", "id": "TST", "lib_ref": "TST", "at": {"x": 10_000_000, "y": 10_000_000},
                       "rotation": 0}
    assert objs[4] == {"kind": "junction", "at": {"x": 5_000_000, "y": 0}}
    assert objs[5] == {"kind": "net_label", "id": "L1", "net": "SDA", "at": {"x": 14_000_000, "y": 10_000_000}}
