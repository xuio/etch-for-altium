"""BATCH-FIX3 fix B (BENCH1R-1D Flag 2): a SchLib symbol carries at most one current footprint model.

Altium keeps one current PCBLIB model per component; the bundle form defaults ``is_current`` to True, so a
symbol with two footprint implementations and no ``is_current: False`` would apply as two current models and
read back drifted. ``etch design compile`` refuses it with SYMBOL_CURRENT_MODEL_MULTIPLE and the source line."""
from __future__ import annotations

from pathlib import Path

import pytest

from etch_for_altium.design import DesignError, Footprint, Part, Symbol, compile_design
from test_design_library import PCB, SCH, _board, _pad, _pin

FP_A = Footprint(PCB, "FPA", {"primitives": [_pad("1"), _pad("2")]})
FP_B = Footprint(PCB, "FPB", {"primitives": [_pad("1"), _pad("2")]})


def _part(implementations):
    sym = Symbol(SCH, "CM", {"implementations": implementations, "primitives": [_pin("1", "A"), _pin("2", "B")]})

    class CM(Part):
        symbol, footprint, prefix = sym, FP_A, "C"
        pins = (("1", "A"), ("2", "B"))
    return sym, CM


def _impl(name, **extra):
    return {"model_name": name, "map_as_string": "(1:1),(2:2)", **extra}


def test_two_current_footprint_models_are_refused_with_symbol_models_and_source_line():
    sym, cm = _part([_impl("FPA"), _impl("FPB")])
    with pytest.raises(DesignError) as e:
        compile_design(_board(cm))
    found = [f for f in e.value.findings if f["code"] == "SYMBOL_CURRENT_MODEL_MULTIPLE"]
    assert len(found) == 1, e.value.findings
    assert "CM" in found[0]["message"] and "FPA" in found[0]["message"] and "FPB" in found[0]["message"]
    assert found[0]["source"] == f"{Path(sym.site[0]).name}:{sym.site[1]}"
    assert found[0]["models"] == ["FPA", "FPB"]


def test_one_current_model_plus_non_current_or_non_footprint_models_compiles():
    _sym, cm = _part([_impl("FPA"), _impl("FPB", is_current=False),
                      {"model_name": "SIM1", "model_type": "SIM", "is_current": True}])
    ir = compile_design(_board(cm))
    assert {link["footprint"] for link in ir["links"].values()} == {"FPA"}


def test_explicit_is_current_true_twice_is_refused():
    _sym, cm = _part([_impl("FPA", is_current=True), _impl("FPB", model_type="pcblib", is_current=True)])
    with pytest.raises(DesignError) as e:
        compile_design(_board(cm))
    assert "SYMBOL_CURRENT_MODEL_MULTIPLE" in [f["code"] for f in e.value.findings]
