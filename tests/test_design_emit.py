"""DESIGN-EMIT1: compile writes <board>.book.json (Board.sheets()) and <board>.board.json (header), offline."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from etch_for_altium import etch_board
from etch_for_altium.design import DesignError, Sheet
from etch_for_altium.design.compiler import compile_design, load_design, split_documents
from etch_for_altium.design.core import Part
from etch_for_altium.design.header import compare_applied

ROOT = Path(__file__).resolve().parents[1]
BENCH1 = ROOT / "examples/test-boards/bench1"
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"


def _board():
    return load_design(str(BENCH1 / "bench1.py"))


def _first_part(module) -> Part:
    for child in module.children.values():
        if isinstance(child, Part):
            return child
    raise AssertionError("no part")


def _module(board, address):
    stack = [board]
    while stack:
        m = stack.pop()
        if getattr(m, "address", None) == address:
            return m
        stack.extend(c for c in getattr(m, "children", {}).values() if not isinstance(c, Part))
    raise AssertionError(f"no module {address}")


def _sheets(board, names=None):
    """TOP with the two child blocks, one placed part per child sheet."""
    ir = compile_design(board, source_root=str(BENCH1))
    hier = {h["sheet"]: h for h in ir["hierarchy"]}
    root = next(n for n, h in hier.items() if not h["address"])
    mods = {h["sheet"]: h["address"] for h in ir["hierarchy"] if h["address"]}

    def make():
        out = []
        for name in names or sorted(hier):
            s = Sheet(name, grid="10mil")
            if name == root:
                for i, child in enumerate(sorted(mods)):
                    s.sheet_symbol(child, ("8000mil", f"{2000 + 1000 * i}mil"), ("1600mil", "600mil"))
            elif name in mods:
                s.place(_first_part(_module(board, mods[name])), ("2000mil", "3000mil"))
            out.append(s)
        return out
    return root, make


def test_board_with_sheets_emits_a_book_the_plan_validator_accepts(tmp_path):
    board = _board()
    root, make = _sheets(board)
    board.sheets = make
    docs = split_documents(compile_design(board, source_root=str(BENCH1)))
    book = docs[f"{board.name or type(board).__name__}.book.json"]
    assert book["schema"] == "org.etch.sheet-drawing-plan" and book["version"] == "0.3.0"
    assert book["project"]["page_key"] == root and book["apply_order"][-1] == root
    assert {c["page_key"] for c in book["children"]} == set(book["apply_order"][:-1])
    syms = [o for c in book["children"] for o in c["objects"] if o["kind"] == "symbol"]
    assert syms and all(o["designator"] and o["id"] != o["designator"] for o in syms)
    blocks = [o for o in book["objects"] if o["kind"] == "sheet_symbol"]
    assert {b["child_sheet"] for b in blocks} == {c["id"] for c in book["children"]}
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "book.json"
    path.write_text(json.dumps(book), encoding="utf-8")
    run = subprocess.run(["dotnet", str(CLI), "validate-sheet-plan", "--plan", str(path)],
                         check=False, text=True, capture_output=True)
    report = json.loads(run.stdout)
    codes = sorted({v["code"] for v in report.get("violations", [])})
    assert "SCHEMA" not in " ".join(codes), codes
    assert not [c for c in codes if c.startswith(("BOOK_", "JSON_", "PLAN_SCHEMA"))], codes


def test_port_on_a_vertical_pin_is_refused_at_attach_and_side_right_passes_the_plan_validator(tmp_path):
    # SHEET-PORT1 (BENCH1R-1F Flag 1): a port on an up/down pin needs side='left'|'right'; the book then validates
    board = _board()
    root, make = _sheets(board)
    sheets = make()
    i, name = next((i, x.name) for i, x in enumerate(sheets) if x.name != root)
    part = _first_part(_module(board, _child_address(board, name)))
    for rot in (0, 90):  # turn the part when its pins are all horizontal
        s = Sheet(name, grid="10mil")
        placed = s.place(part, ("2000mil", "3000mil"), rot=rot)
        vertical = sorted((pe for pe in placed.pins.values() if pe.direction in (90, 270)), key=lambda pe: -pe.end[0])
        if vertical:
            break
    sheets[i] = s
    pe = vertical[0]
    with pytest.raises(DesignError) as e:
        s.attach("port", pe, net="USB_D_P")
    assert e.value.code == "SCH_ATTACH" and "side='right'" in str(e.value)
    assert s.attach("port", pe, net="USB_D_P", side="right")["side"] == "right"
    board.sheets = lambda: sheets
    docs = split_documents(compile_design(board, source_root=str(BENCH1)))
    book = docs[f"{board.name or type(board).__name__}.book.json"]
    ports = [o for c in book["children"] for o in c["objects"] if o["kind"] == "port"]
    assert [o["side"] for o in ports] == ["right"]
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "book.json"
    path.write_text(json.dumps(book), encoding="utf-8")
    run = subprocess.run(["dotnet", str(CLI), "validate-sheet-plan", "--plan", str(path)],
                         check=False, text=True, capture_output=True)
    report = json.loads(run.stdout)
    assert not [v for v in report.get("violations", []) if v["code"] == "SCHEMA"], report.get("violations")


def _child_address(board, sheet):
    ir = compile_design(board, source_root=str(BENCH1))
    return next(h["address"] for h in ir["hierarchy"] if h["sheet"] == sheet)


@pytest.mark.parametrize("case", ["unknown", "missing", "duplicate"])
def test_sheet_set_must_match_the_hierarchy(case):
    board = _board()
    root, make = _sheets(board)
    names = sorted({h["sheet"] for h in compile_design(_board(), source_root=str(BENCH1))["hierarchy"]})
    pick = {"unknown": names + ["NOPE"], "missing": [n for n in names if n != root],
            "duplicate": names + [names[0]]}[case]
    _, bad = _sheets(board, pick)
    board.sheets = bad
    with pytest.raises(DesignError) as exc:
        compile_design(board, source_root=str(BENCH1))
    assert exc.value.code == {"unknown": "SHEET_UNKNOWN", "missing": "SHEET_MISSING",
                              "duplicate": "SHEET_DUPLICATE"}[case]
    assert "sheets() at test_design_emit.py:" in str(exc.value) or "sheets() at <ext>/test_design_emit.py:" in str(exc.value)


def test_board_without_sheets_emits_no_book():
    docs = split_documents(compile_design(_board(), source_root=str(BENCH1)))
    assert not [n for n in docs if n.endswith(".book.json")]


def test_board_json_loads_in_board_apply_and_round_trips_the_bench1_header():
    ir = compile_design(_board(), source_root=str(BENCH1))
    name = ir["board"]
    setup = split_documents(ir)[f"{name}.board.json"]
    assert setup["schema"] == etch_board.SCHEMA and setup["pcb"] == f"{name}.PcbDoc"
    etch_board.expand(setup)  # the `etch board apply` reader accepts it offline
    applied = _renumbered(json.loads((BENCH1 / "applied-header.json").read_text(encoding="utf-8")))
    mine = {L["name"]: L for L in setup.get("stackup", [])}  # role/plane_net/V7 placeholder stay Altium's
    def ir_form(row: dict) -> dict:  # writer form (float constant) -> the IR form compare_applied reads
        d = row.get("dielectric")
        if d is None:
            return row
        return dict(row, dielectric={"material": d["material"], "height_nm": d["height_nm"],
                                     "dielectric_constant_ppm": round(d["dielectric_constant"] * 1_000_000)})
    stack = [dict(L, **{k: v for k, v in ir_form(mine.get(L["name"], {})).items() if v is not None})
             for L in applied["stackup"]]
    view = dict(applied, stackup=stack, net_classes=[
        {"name": c["name"], "nets": c["members"]} for c in setup["classes"]], rules=[
        {"name": r["name"], "rule_kind": r["kind"], "priority": r["priority"], "enabled": r["enabled"],
         "scope1": r["scope1"], "scope2": r["scope2"], "constraints": r["properties"]} for r in setup["rules"]])
    today = {item: status for item, status, _ in compare_applied(ir["header"], applied)["rows"]}
    emitted = {item: status for item, status, _ in compare_applied(ir["header"], view)["rows"]}
    assert set(today) == set(emitted)
    carried = [i for i in today if i.startswith(("rules", "stackup", "net_classes"))]
    # SCOPE-EMIT1: the file carries the scope with units (the writer refuses bare numbers); compare normalizes to mil (B21 equal)
    assert carried and all(emitted[i] == today[i] or (today[i] == "differs (B21)" and emitted[i] == "equal")
                           for i in carried), {i: (today[i], emitted[i]) for i in carried}
    scopes = {r["name"]: r["scope1"] for r in setup["rules"]}
    assert scopes["Width_U1_GND"] == "InNet('GND') And InRegion(25.4mm, 10.4mm, 33.6mm, 18.6mm)"


def test_mcad_json_carries_outline_and_holes_in_the_mcad_import_form():
    from etch_for_altium import etch_mcad
    ir = compile_design(_board(), source_root=str(BENCH1))
    ex = split_documents(ir)[f"{ir['board']}.mcad.json"]
    native = etch_mcad.to_native(ex, [0, 0])
    verts = ir["header"]["outline"]["vertices_nm"]
    assert [s["vertex_nm"] for s in native["outline"]] == verts
    assert all(s["kind"] == "line" for s in native["outline"])
    assert native["holes"] == [{"id": f"H{i + 1}", "at_nm": h["at_nm"], "hole_nm": h["diameter_nm"],
                                "pad_nm": h["diameter_nm"], "plated": h["plated"]}
                               for i, h in enumerate(ir["header"]["holes"])]


def test_pairs_json_is_the_diff_pairs_apply_input():
    ir = compile_design(_board(), source_root=str(BENCH1))
    pairs = split_documents(ir)[f"{ir['board']}.pairs.json"]
    assert pairs == {"pairs": [{"name": "USB_D", "positive_net": "USB_D_P", "negative_net": "USB_D_N", "present": True}]}


def test_planes_json_is_the_planes_apply_input():
    ir = compile_design(_board(), source_root=str(BENCH1))
    planes = split_documents(ir)[f"{ir['board']}.planes.json"]
    assert planes == {"internal_planes": [{"layer": "GND1", "net_name": "GND"}, {"layer": "GND2", "net_name": "GND"}]}


def test_object_ids_are_unique_across_the_book_so_altium_keeps_them(tmp_path):
    # SHEET-PWR1 (BENCH1R-1G Flag 1): Altium keeps object UniqueIds unique across a project, so a page that
    # reuses another page's P1/W1 gets fresh ids on save and its power ports + stub wires fail readback.
    board = _board()
    root, make = _sheets(board)
    sheets = make()
    for s in sheets:
        if s.name == root:
            continue
        placed = next(iter(s.symbols.values()))
        pe = next(iter(placed.pins.values()))
        s.attach("power", pe, net="GND")
    board.sheets = lambda: sheets
    docs = split_documents(compile_design(board, source_root=str(BENCH1)))
    book = docs[f"{board.name or type(board).__name__}.book.json"]
    pages = [book] + book["children"]
    per_page = [[o["id"] for o in p["objects"] if o["kind"] in ("power_port", "wire")] for p in pages[1:]]
    assert all(any(i.startswith("P") for i in ids) and any(i.startswith("W") for i in ids) for ids in per_page)
    ids = [o["id"].lower() for p in pages for o in p["objects"] if "id" in o]
    assert len(ids) == len(set(ids)), sorted(i for i in set(ids) if ids.count(i) > 1)
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "book.json"
    path.write_text(json.dumps(book), encoding="utf-8")
    run = subprocess.run(["dotnet", str(CLI), "validate-sheet-plan", "--plan", str(path)],
                         check=False, text=True, capture_output=True)
    assert "DUPLICATE_ID" not in {v["code"] for v in json.loads(run.stdout).get("violations", [])}


def test_plan_validator_refuses_an_object_id_another_page_already_uses(tmp_path):
    # SHEET-PWR1: the offline book check must catch a book-wide id repeat (BENCH1R-1G passed it with 84 repeats)
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    book = json.loads((ROOT / "fixtures/sheet-book-bench1-final.json").read_text(encoding="utf-8"))
    taken = next(o["id"] for o in book["objects"] if o["kind"] == "power_port")
    child = next(o for c in book["children"] for o in c["objects"] if o["kind"] == "power_port")
    child["id"] = taken
    path = tmp_path / "book.json"
    path.write_text(json.dumps(book), encoding="utf-8")
    run = subprocess.run(["dotnet", str(CLI), "validate-sheet-plan", "--plan", str(path)],
                         check=False, text=True, capture_output=True)
    hits = [v for v in json.loads(run.stdout).get("violations", []) if v["code"] == "DUPLICATE_ID"]
    assert hits and taken in json.dumps(hits), json.loads(run.stdout).get("violations")


@pytest.mark.parametrize("bad, word", [({"side": "top"}, "side='left'"), ({"side": "bottom"}, "side='left'"),
                                       ({"side": None}, "side='left'"), ({"io_type": "in"}, "io_type='input'"),
                                       ({"io_type": None}, "io_type='input'")])
def test_sheet_symbol_entry_side_and_io_type_are_refused_at_the_helper(bad, word):
    # SHEET-PORT2 (SHEET-PORT1 Flag 2): top/bottom failed only live (409 SHEET_ENTRY_SIDE_NOT_PROMOTED) and an
    # unknown io_type silently became 0 in Altium; the helper refuses both before anything is emitted.
    entry = {"id": "E1", "name": "SDA", "side": "left", "offset": "100mil", "io_type": "bidirectional"}
    entry.update({k: v for k, v in bad.items() if v is not None})
    for k in [k for k, v in bad.items() if v is None]:
        entry.pop(k)
    s = Sheet("TOP", grid="10mil")
    with pytest.raises(DesignError) as e:
        s.sheet_symbol("MCU", ("8000mil", "2000mil"), ("1600mil", "600mil"), entries=[entry])
    assert e.value.code == "SCH_SHEET_ENTRY" and word in str(e.value), str(e.value)
    assert s.sheet_symbols == []


def test_sheet_symbol_entry_left_right_with_plan_core_io_types_pass():
    s = Sheet("TOP", grid="10mil")
    rows = [{"id": f"E{i}", "name": f"N{i}", "side": side, "offset": "100mil", "io_type": io}
            for i, (side, io) in enumerate([("left", "input"), ("right", "output"), ("left", "bidirectional"),
                                            ("right", "unspecified")])]
    s.sheet_symbol("MCU", ("8000mil", "2000mil"), ("1600mil", "600mil"), entries=rows)
    assert [e["side"] for e in s.sheet_symbols[0]["entries"]] == ["left", "right", "left", "right"]


def test_compile_refuses_a_generated_id_that_equals_a_part_key_case_insensitively():
    # SHEET-PWR1 Flag 4: book-wide counters make P1/W1/L1/PT1 unique among themselves, but a user part key "p1"
    # still collides with a generated P1 (Altium compares ids case-insensitively; validator DUPLICATE_ID).
    from etch_for_altium.design.compiler import _sheet_book
    board = _board()
    root, make = _sheets(board)
    ir = compile_design(board, source_root=str(BENCH1))
    sheets = make()
    for s in sheets:
        if s.name == root:
            continue
        key = next(iter(s.symbols))
        s.attach("power", next(iter(s.symbols[key].pins.values())), net="GND")
        if "p1" not in ir["parts"]:
            ir["parts"]["p1"] = ir["parts"].pop(key)
            s.symbols["p1"] = s.symbols.pop(key)
            s._parts["p1"] = s._parts.pop(key)
    with pytest.raises(DesignError) as e:
        _sheet_book(ir, sheets, "")
    assert e.value.code == "SHEET_ID_COLLISION" and "p1" in str(e.value) and "P1" in str(e.value), str(e.value)


def _renumbered(applied: dict) -> dict:
    """The BENCH1 readback numbered Width 4/3/2 next to other board width rules (LIVEB26_W); the source now numbers
    its 3 Width rules 3/2/1 (BOARD-PLAN-CHECK1: etch board apply removes the other rules of the kind)."""
    for r in applied["rules"]:
        if r["name"] in ("Width", "WidthPower", "Width_U1_GND"):
            r["priority"] -= 1
    return applied
