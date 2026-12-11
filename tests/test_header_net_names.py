"""BATCH-FIX2 bug 1: compile_design checks every net the header names (rule scopes, net classes, diff pairs, plane
nets) against the compiled netlist; an unknown net is a DesignError whose finding carries the source line."""
from __future__ import annotations

from pathlib import Path

import pytest

from etch_for_altium.design import Board, DesignError, DiffPair, NetClass, Net, Part, Rule, compile_design


class Chip(Part):
    pins = (("1", "VCC"), ("2", "GND"))


def _board(**items):
    class B(Board):
        name = "T"
        unit = "mm"

        def build(self):
            c = self.add("u", Chip())
            c.connect(Net("VCC", allow_single=True), Net("GND", allow_single=True))
    for k, v in items.items():
        setattr(B, k, v)
    return B()


def _error(board) -> DesignError:
    with pytest.raises(DesignError) as e:
        compile_design(board)
    assert e.value.code == "HEADER_NET_UNKNOWN"
    return e.value


def test_rule_scope_naming_an_unknown_net_is_an_error_with_its_source_line():
    rule = Rule("W", "width", scope1="InNet('VCC') Or InNet('NOPE')", min="0.2mm", preferred="0.2mm", max="1mm")
    err = _error(_board(rules=[rule]))
    assert [f["code"] for f in err.findings] == ["HEADER_NET_UNKNOWN"]
    assert "NOPE" in err.findings[0]["message"] and "rule W" in err.findings[0]["message"]
    assert err.findings[0]["source"] == f"{rule.site[0]}:{rule.site[1]}"
    assert Path(rule.site[0]).name == Path(__file__).name


def test_net_class_and_diff_pair_with_unknown_nets_are_errors():
    err = _error(_board(net_classes=[NetClass("PWR", "VCC", "VBUS")], diff_pairs=[DiffPair("D", "DP", "GND")]))
    messages = " ".join(f["message"] for f in err.findings)
    assert "VBUS" in messages and "DP" in messages and "'VCC'" not in messages
    assert all(f.get("source", "").startswith(__file__) for f in err.findings)


def test_header_with_known_nets_compiles():
    rule = Rule("W", "width", scope1="InNet('VCC') Or InNet('GND')", min="0.2mm", preferred="0.2mm", max="1mm")
    ir = compile_design(_board(rules=[rule], net_classes=[NetClass("PWR", "VCC", "GND")]))
    assert [c["name"] for c in ir["header"]["net_classes"]] == ["PWR"]
