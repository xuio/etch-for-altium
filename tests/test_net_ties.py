"""Net ties: the component type in the library IR, the design export, the net graph and the lints (no Altium)."""
from __future__ import annotations

from decimal import Decimal

import pytest

from etch_for_altium import etch_design, etch_islands, netgraph
from etch_for_altium.footprint_quality import IU_PER_MM, joined_pad_groups, lint_footprint_bundle, net_tie_findings
from etch_for_altium.library_form import FormError, canonical_component_kind, compact, expand
from etch_for_altium.library_state import content_hash
from etch_for_altium.symbol_lint import net_tie_symbol_findings


def mm(value: float) -> int:
    return int(IU_PER_MM * Decimal(str(value)))


def pad(designator, x, y=0.0, w=0.6, h=0.6, layer="TopLayer"):
    return {"kind": "pad", "designator": designator, "layer": layer, "x_internal": mm(x), "y_internal": mm(y),
            "x_size_internal": mm(w), "y_size_internal": mm(h), "rotation_deg": "0", "shape": "rectangular"}


def track(x1, y1, x2, y2, width=0.25, layer="TopLayer"):
    return {"kind": "track", "layer": layer, "x1_internal": mm(x1), "y1_internal": mm(y1), "x2_internal": mm(x2),
            "y2_internal": mm(y2), "width_internal": mm(width)}


def tie(joined=True):
    """Two 0.6 mm pads 1.2 mm apart, joined by a 0.25 mm track on the top layer."""
    return [pad("1", -0.6), pad("2", 0.6)] + ([track(-0.6, 0, 0.6, 0)] if joined else [])


def bundle(spec, kind="PcbLib", name="NETTIE"):
    resource = {"address": f"{kind.lower()}.x.{name.lower()}", "kind": "footprint" if kind == "PcbLib" else "symbol",
                "name": name, "spec": spec}
    return {"schema": "org.etch.library-bundle", "version": "1.0.0", "library_kind": kind, "resources": [resource]}


# --------------------------------------------------------------------------------------------------- library IR

@pytest.mark.parametrize("spelling,token", [
    ("Net Tie", "net_tie"), ("Net Tie (In BOM)", "net_tie_bom"), ("net_tie_bom", "net_tie_bom"),
    ("eComponentKind_NetTie_NoBOM", "net_tie"), ("Standard (No BOM)", "standard_no_bom"), ("JUMPER", "jumper"),
    ("standard", "standard")])
def test_component_kind_spellings(spelling, token):
    assert canonical_component_kind(spelling) == token


def test_unknown_component_kind_is_refused():
    with pytest.raises(FormError) as caught:
        canonical_component_kind("tie-ish")
    assert caught.value.code == "ENUM_INVALID"


def test_component_kind_round_trips_and_standard_keeps_the_hash():
    spec = {"description": "net tie", "primitives": tie()}
    plain = expand(bundle(dict(spec)))
    standard = expand(bundle({**spec, "component_kind": "Standard"}))
    assert "component_kind" not in standard["resources"][0]["spec"]          # the default is left out of the full form
    assert content_hash(standard) == content_hash(plain)                      # so existing libraries hash as before
    typed = expand(bundle({**spec, "component_kind": "Net Tie"}))
    assert typed["resources"][0]["spec"]["component_kind"] == "net_tie"
    assert content_hash(typed) != content_hash(plain)
    assert expand(compact(typed)) == typed and compact(typed)["resources"][0]["spec"]["component_kind"] == "net_tie"


# --------------------------------------------------------------------------------------------------- footprint lint

def test_joined_pad_groups():
    assert joined_pad_groups(tie()) == [["1", "2"]]
    assert joined_pad_groups(tie(joined=False)) == []
    # silkscreen or mechanical lines never join copper
    assert joined_pad_groups(tie(joined=False) + [track(-0.6, 0, 0.6, 0, layer="TopOverlay")]) == []
    # a track that stops short of pad 2 does not join it
    assert joined_pad_groups([pad("1", -0.6), pad("2", 0.6), track(-0.6, 0, 0.1, 0)]) == []


def test_net_tie_footprint_needs_the_component_kind():
    found = net_tie_findings("NETTIE", {"primitives": tie()})
    assert [(f["check"], f["severity"]) for f in found] == [("net_tie_component_kind", "error")]
    assert "1+2" in found[0]["reason"]
    assert net_tie_findings("NETTIE", {"primitives": tie(), "component_kind": "net_tie"}) == []
    assert net_tie_findings("NETTIE", {"primitives": tie(), "component_kind": "net_tie_bom"}) == []


def test_net_tie_kind_without_a_joint_and_a_named_tie_without_the_kind():
    assert [f["check"] for f in net_tie_findings("X", {"primitives": tie(False), "component_kind": "net_tie"})] == ["net_tie_joint"]
    named = net_tie_findings("NET_TIE_0R6", {"primitives": tie(False)})
    assert [(f["check"], f["severity"]) for f in named] == [("net_tie_component_kind", "error")]
    assert net_tie_findings("R0603", {"primitives": tie(False)}) == []


def test_partial_joint_is_a_warning():
    """A tab joined to one pin (SOT-223 style) is the same net on a board: only a warning."""
    sot = [pad("1", -2.3, -3.15), pad("2", 0, -3.15), pad("3", 2.3, -3.15), pad("4", 0, 3.15, w=3.3, h=2.0),
           track(0, -3.15, 0, 3.15, width=0.6)]
    found = net_tie_findings("SOT223", {"primitives": sot})
    assert [(f["check"], f["severity"]) for f in found] == [("net_tie_component_kind", "warning")]


def test_footprint_lint_bundle_reports_net_tie():
    report = lint_footprint_bundle(bundle({"description": "", "primitives": tie()}))
    rules = {(f["rule"], f["severity"]) for f in report["findings"]}
    assert ("net_tie_component_kind", "error") in rules
    clean = lint_footprint_bundle(bundle({"description": "", "primitives": tie(), "component_kind": "Net Tie"}))
    assert not any(f["rule"].startswith("net_tie") for f in clean["findings"])


# --------------------------------------------------------------------------------------------------- symbol lint

def symbol(prefix="NT?", pins=2, **spec):
    primitives = [{"kind": "designator", "value": prefix}] + [
        {"kind": "pin", "designator": str(n), "name": str(n)} for n in range(1, pins + 1)]
    return {"primitives": primitives, **spec}


def test_net_tie_symbol_needs_the_component_kind():
    assert [f["rule"] for f in net_tie_symbol_findings("NetTie", symbol())] == ["L-NET-TIE"]
    assert net_tie_symbol_findings("NetTie", symbol(component_kind="net_tie")) == []
    assert [f["rule"] for f in net_tie_symbol_findings("Link", symbol("R?", description="Net tie 0.3 mm"))] == ["L-NET-TIE"]
    assert net_tie_symbol_findings("R", symbol("R?")) == []
    assert "1 pin" in net_tie_symbol_findings("NT", symbol(pins=1, component_kind="net_tie"))[0]["message"]


# --------------------------------------------------------------------------------------------------- design export

def state(bom_kind=None, sch_kind=None, pcb_kind=None):
    parameters = {"Comment": "NetTie"}
    if bom_kind is not None:
        parameters["Component Kind"] = bom_kind
    sch = {"designator": "R9", "library_reference": "NetTie", "pin_count": 2}
    if sch_kind is not None:
        sch["component_kind"] = sch_kind
    room = {"designator": "R9", "x_nm": 0, "y_nm": 0, "rotation_deg": 0, "bottom_side": False, "locked": False}
    if pcb_kind is not None:
        room["component_kind"] = pcb_kind
    return {"scope_values": {
        "bom-variants": {"parts": [{"designator": "R9", "parameters": parameters}]},
        "schematic-connectivity": {"connectivity": {"parts": [sch], "nets": []}},
        "pcb-geometry-placement": {"rooms": {"components": [room]}}}}


def test_export_carries_non_standard_component_kinds_only():
    standard = etch_design.normalize(state("Standard", "standard", "standard"))["components"]["R9"]
    assert "component_kind" not in standard and "pcb_component_kind" not in standard
    typed = etch_design.normalize(state("Net Tie", None, "net_tie"))["components"]["R9"]
    assert typed["component_kind"] == "net_tie" and typed["pcb_component_kind"] == "net_tie"
    assert etch_design.normalize(state(None, "net_tie_bom"))["components"]["R9"]["component_kind"] == "net_tie_bom"
    assert "component_kind" not in etch_design.normalize(state("Something New"))["components"]["R9"]


# --------------------------------------------------------------------------------------------------- net graph

def part(**extra):
    return {"comment": "", "description": "", "library_reference": "", "footprint": "", "fitted": True,
            "parameters": {}, **extra}


def test_declared_kind_wins_over_the_prefix():
    kind, reason = netgraph.classify("R9", part(component_kind="net_tie"))
    assert kind == "net_tie" and "schematic component type Net Tie" in reason
    assert netgraph.classify("R9", part(pcb_component_kind="net_tie_bom"))[0] == "net_tie"
    assert netgraph.classify("JP1", part(component_kind="jumper"))[0] == "jumper"
    assert netgraph.classify("R9", part())[0] == "resistor"


def test_islands_merge_across_a_typed_net_tie():
    doc = {"schema": "org.etch.design-export",
           "components": {"U1": part(), "U2": part(), "R9": part(component_kind="net_tie")},
           "nets": {"GND": ["U1.1", "R9.1"], "AGND": ["R9.2", "U2.1"], "VCC": ["U1.2", "U2.2"]}}
    report = etch_islands.analyse(doc)
    assert report["parts"]["R9"]["kind"] == "net_tie"
    assert report["parts"]["R9"]["role"] == "merge"
    assert len(report["islands"]) == 1 and report["summary"] == []          # GND and AGND are one island
    del doc["components"]["R9"]["component_kind"]
    split = etch_islands.analyse(doc)                                         # R9 as a plain resistor (no value)
    assert split["parts"]["R9"]["kind"] == "resistor"


# --------------------------------------------------------------------------------------------------- public fixture

def test_net_tie_fixture_libraries_lint_as_intended():
    """fixtures/library-ir/net-tie: the typed net tie is clean; the untyped copy (the DRC control) is flagged."""
    import json
    from pathlib import Path
    from etch_for_altium.symbol_lint import lint_bundle
    root = Path(__file__).resolve().parents[1] / "fixtures" / "library-ir" / "net-tie"
    pcb = json.loads((root / "NetTieDemo.PcbLib.json").read_text())
    sch = json.loads((root / "NetTieDemo.SchLib.json").read_text())
    footprints = {(f["footprint"], f["rule"]) for f in lint_footprint_bundle(pcb)["findings"]}
    assert footprints == {("NETTIE_0R5_UNTYPED", "net_tie_component_kind")}
    assert expand(pcb)["resources"][0]["spec"]["component_kind"] == "net_tie"
    symbols = {(f["symbol"], f["rule"]) for f in lint_bundle(sch)["findings"]}
    assert symbols == {("NET_TIE_UNTYPED", "L-NET-TIE")}
    assert all(r["address"].endswith(r["name"].lower()) for r in pcb["resources"] + sch["resources"])
