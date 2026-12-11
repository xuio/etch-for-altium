"""IR-2: Part binds Symbol + Footprint objects; the compiler emits library bundles + link data (splitter)."""
from __future__ import annotations

import json
from pathlib import Path

import pytest

from etch_for_altium.design import (Board, DesignError, Footprint, Library, Part, Symbol, canonical_bytes,
                                    compile_design, compile_file, split_documents)
from etch_for_altium.library_state import content_hash

ROOT = Path(__file__).resolve().parents[1]
BENCH1 = ROOT / "examples" / "test-boards" / "bench1"

SCH = Library("TLib", "SchLib")
PCB = Library("TFp", "PcbLib")


# every document `etch design compile` splits Bench1 into (libraries, links, board setup, mcad, pairs, planes)
BENCH1_DOCS = ["Bench1.board.json", "Bench1.desired.json", "Bench1.links.json", "Bench1.mcad.json",
               "Bench1.pairs.json", "Bench1.planes.json", "Bench1Footprints.desired.json"]


def _pin(des, name):
    return {"kind": "pin", "designator": des, "name": name, "at": ["0mil", "0mil"], "length": "100mil"}


def _pad(des):
    return {"kind": "pad", "designator": des, "layer": "Top Layer", "x": "0mm", "y": "0mm"}


SYM = Symbol(SCH, "R2", {"description": "r", "implementations": [{"model_name": "FP2", "map_as_string": "(1:1),(2:2)"}],
                         "primitives": [_pin("1", "A"), _pin("2", "B")]})
FP = Footprint(PCB, "FP2", {"description": "f", "primitives": [
    _pad("1"), _pad("2"), {"kind": "component-body", "layer": "Mechanical 13", "model_sha256": "a" * 64}]})


class R2(Part):
    symbol, footprint, prefix = SYM, FP, "R"
    pins = (("1", "A"), ("2", "B"))


def _board(*parts):
    class B(Board):
        name = "T"

        def build(self):
            a, b = self.add("a", parts[0]()), self.add("b", parts[-1]())
            a[1].nc()
            b[2].nc()
            from etch_for_altium.design import Net
            Net("N").connect(a[2], b[1])
    return B()


def _codes(exc: DesignError) -> list[str]:
    return [f["code"] for f in exc.findings]


def test_bench1_bundles_equal_bench1_library_ir():
    """BENCH1 parts built from Part objects emit the BENCH1 library IR (canonical: library_state.content_hash,
    resources keyed by address). The reference SchLib wrote library_kind 'schlib'; the IR emits the schema's
    'SchLib' (loaders compare case-insensitively), the only difference."""
    ir = compile_file(str(BENCH1 / "bench1.py"))
    docs = split_documents(ir)
    assert sorted(docs) == BENCH1_DOCS
    for name in ("Bench1.desired.json", "Bench1Footprints.desired.json"):
        ref = json.loads((BENCH1 / "library-ir" / name).read_text(encoding="utf-8"))
        if ref["library_kind"] == "schlib":
            ref["library_kind"] = "SchLib"
        assert content_hash(docs[name]) == content_hash(ref), name
        by_addr = {r["address"]: r for r in ref["resources"]}
        assert {r["address"]: r for r in docs[name]["resources"]} == by_addr, name
    pcb = docs["Bench1Footprints.desired.json"]
    ref = json.loads((BENCH1 / "library-ir" / "Bench1Footprints.desired.json").read_text(encoding="utf-8"))
    assert pcb["assets"] == ref["assets"] and pcb["layer_profile"] == ref["layer_profile"]


def test_bench1_links_are_keyed_by_instance_path():
    ir = compile_file(str(BENCH1 / "bench1.py"))
    links = split_documents(ir)["Bench1.links.json"]
    assert links["schema"] == "org.etch.design-links" and links["ir_content_hash"] == ir["content_hash"]
    comps = links["components"]
    assert len(comps) == len(ir["parts"]) == 37 and set(comps) == set(ir["parts"])
    for addr, link in comps.items():
        part = ir["parts"][addr]
        assert (link["symbol"], link["footprint"], link["designator"]) == (part["symbol"], part["footprint"],
                                                                           part["designator"])
        assert (link["schlib"], link["pcblib"]) == ("Bench1", "Bench1Footprints")


def test_split_bundle_assets_and_sorted_resources():
    ir = compile_design(_board(R2))
    docs = split_documents(ir)
    pcb = docs["TFp.desired.json"]
    assert pcb["library_kind"] == "PcbLib" and [r["name"] for r in pcb["resources"]] == ["FP2"]
    assert pcb["assets"] == [{"kind": "step", "path": "a" * 64 + ".step", "sha256": "a" * 64}]
    assert "assets" not in docs["TLib.desired.json"]
    assert docs["T.links.json"]["components"]["a"] == {"designator": "R1", "symbol": "R2", "schlib": "TLib",
                                                       "footprint": "FP2", "pcblib": "TFp"}
    assert ir["parts"]["a"]["library"] == "TLib"


def test_ir_without_library_objects_has_no_split_documents():
    class S(Part):
        symbol, footprint, prefix = "RES", "R0603", "R"
        pins = (("1", "A"), ("2", "B"))
    ir = compile_design(_board(S))
    assert "libraries" not in ir and split_documents(ir) == {}


def test_symbol_pins_must_match_part_pins():
    class Bad(Part):
        symbol, footprint, prefix = SYM, FP, "R"
        pins = (("1", "A"), ("2", "C"))
    with pytest.raises(DesignError) as e:
        compile_design(_board(Bad))
    assert "SYMBOL_PINS_MISMATCH" in _codes(e.value)


def test_footprint_must_be_bound_and_pads_complete():
    other = Footprint(PCB, "FP3", {"description": "f", "primitives": [_pad("1"), _pad("2")]})
    short = Symbol(SCH, "R3", {"implementations": [{"model_name": "FP4", "map_as_string": "(1:1),(2:9)"}],
                               "primitives": [_pin("1", "A"), _pin("2", "B")]})
    fp4 = Footprint(PCB, "FP4", {"primitives": [_pad("1"), _pad("2")]})

    class Unbound(Part):
        symbol, footprint, prefix = SYM, other, "R"
        pins = (("1", "A"), ("2", "B"))

    class NoPad(Part):
        symbol, footprint, prefix = short, fp4, "R"
        pins = (("1", "A"), ("2", "B"))
    with pytest.raises(DesignError) as e:
        compile_design(_board(Unbound, NoPad))
    codes = _codes(e.value)
    assert "FOOTPRINT_MODEL_UNBOUND" in codes and "PAD_MAP_INCOMPLETE" in codes
    assert any("['2']" in f["message"] for f in e.value.findings if f["code"] == "PAD_MAP_INCOMPLETE")


def test_binding_incomplete_and_resource_conflict():
    clash = Symbol(SCH, "R2", {"description": "other", "implementations": SYM.spec["implementations"],
                               "primitives": SYM.spec["primitives"]})

    class Half(Part):
        symbol, footprint, prefix = SYM, "FP2", "R"
        pins = (("1", "A"), ("2", "B"))

    class Clash(Part):
        symbol, footprint, prefix = clash, FP, "R"
        pins = (("1", "A"), ("2", "B"))
    with pytest.raises(DesignError) as e:
        compile_design(_board(Half, Clash))
    assert "LIBRARY_BINDING_INCOMPLETE" in _codes(e.value)
    with pytest.raises(DesignError) as e:
        compile_design(_board(R2, Clash))
    assert "LIBRARY_RESOURCE_CONFLICT" in _codes(e.value)


def test_library_declarations_reject_bad_kind_and_floats():
    with pytest.raises(DesignError):
        Library("X", "schlib")
    with pytest.raises(DesignError):
        Symbol(PCB, "S", {})
    with pytest.raises(DesignError) as e:
        Footprint(PCB, "F", {"primitives": [{"kind": "pad", "x": 0.5}]})
    assert e.value.code == "FLOAT_QUANTITY"


def test_cli_writes_split_documents_and_checks_them(tmp_path, capsys):
    from etch_for_altium import etch_cli
    out = tmp_path / "ir" / "bench1.ir.json"
    src = str(BENCH1 / "bench1.py")
    assert etch_cli.main(["design", "compile", src, "-o", str(out), "--json"]) == 0
    summary = json.loads(capsys.readouterr().out)
    assert summary["documents"] == BENCH1_DOCS
    docs = split_documents(compile_file(src))
    for name, doc in docs.items():
        assert (out.parent / name).read_bytes() == canonical_bytes(doc) + b"\n"
    assert etch_cli.main(["design", "compile", src, "-o", str(out), "--check", "--json"]) == 0
    capsys.readouterr()
    (out.parent / "Bench1.links.json").write_bytes(b"{}\n")
    assert etch_cli.main(["design", "compile", src, "-o", str(out), "--check", "--json"]) == 1
    assert "DESIGN_IR_STALE" in capsys.readouterr().err


def test_bench1_library_source_is_linted_as_a_sibling():
    from etch_for_altium.design.compiler import _local_imports
    assert _local_imports(str(BENCH1 / "bench1.py")) == ["bench1_library", "bench1_parts"]
