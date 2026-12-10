"""Default designator prefixes by part class (etch-default 1.2.0): connectors X, LEDs LED, crystals and oscillators
Y, mounting holes BH, transformers T, test electrodes TE, ferrite beads FB. The lint warns; a project profile may
choose another prefix; etch never renames an existing part."""
import json
from pathlib import Path

import pytest

from etch_for_altium import drawing_profile as dp
from etch_for_altium.library_form import expand
from etch_for_altium.netgraph import classify
from etch_for_altium.symbol_lint import lint_bundle, lint_symbol
from etch_for_altium.symbol_style import Group, Part, Pin, boxed, glyph, rules, to_bundle_resource


def _profile(tmp_path: Path, prefixes: dict) -> dp.DrawingProfile:
    path = tmp_path / "house.json"
    path.write_text(json.dumps({"schema": dp.SCHEMA, "version": "1.2.0", "name": "house", "extends": "etch-default",
                                "symbol": {"designator_prefixes": prefixes}}))
    return dp.load(path)


def _header(prefix: str, profile=None) -> dict:
    built = boxed("HDR_1X2", prefix, [Part("H", [Group("s", [Pin("1", "3V3", "supply")]),
                                                 Group("g", [Pin("2", "GND", "ground")])])],
                  kind="connector", edge="left", connector_class="pin-header", profile=profile)
    return {"library_kind": "SchLib", "resources": [to_bundle_resource(built, profile)]}


def _prefix_warnings(report: dict) -> list[str]:
    return [f["message"] for f in report["findings"] if f["rule"] == "L-PREFIX"]


def test_default_profile_version_and_prefixes():
    profile = dp.load("etch-default")
    assert profile.data["version"] == "1.4.0"
    assert profile.get("symbol.designator_prefixes.connector_prefixes") == ["X"]
    approved = profile.get("symbol.designator_prefixes.approved")
    assert {"X", "LED", "Y", "BH", "T", "TE", "FB"} <= set(approved) and "J" not in approved and "QZ" not in approved


def test_connector_x_passes_and_j_warns_under_the_default_profile():
    assert _prefix_warnings(lint_bundle(_header("X"))) == []
    report = lint_bundle(_header("J"))
    assert report["errors"] == 0  # a J library still draws as a connector; etch does not rename it
    assert _prefix_warnings(report) == ["connector prefix J is not X (symbol.designator_prefixes.connector_prefixes)"]


def test_a_project_profile_may_keep_j(tmp_path):
    house = _profile(tmp_path, {"connector_prefixes": ["J"]})
    report = lint_bundle(_header("J", house), profile=house)
    assert report["errors"] == 0 and _prefix_warnings(report) == []
    assert rules(house).prefix_class("J") == "connector"


@pytest.mark.parametrize("part_class,good,bad", [
    ("led", "LED", "D"), ("crystal", "Y", "QZ"), ("oscillator", "Y", "QZ"), ("mounting-hole", "BH", "MH"),
    ("transformer", "T", "TR"), ("test-electrode", "TE", "TP"), ("ferrite-bead", "FB", "L"), ("connector", "X", "CN")])
def test_each_class_maps_to_its_default_prefix(part_class, good, bad):
    r = rules()
    assert r.prefix_finding(part_class, good) is None
    message = r.prefix_finding(part_class, bad)
    assert message and f"prefix {bad} is not {good}" in message
    assert "symbol.designator_prefixes." in message


def test_lint_takes_the_class_from_the_caller_or_an_unambiguous_prefix():
    led = expand({"library_kind": "SchLib", "resources": [to_bundle_resource(glyph("led", "LED", "D"))]})
    prims = led["resources"][0]["spec"]["primitives"]
    assert not [f for f in lint_symbol("LED", prims) if f["rule"] == "L-PREFIX"]  # D alone may be a diode
    warned = [f for f in lint_symbol("LED", prims, part_class="led") if f["rule"] == "L-PREFIX"]
    assert [f["severity"] for f in warned] == ["warning"]
    assert "by_class.led" in warned[0]["message"]
    assert rules().prefix_class("QZ") == "crystal" and rules().prefix_class("D") is None


def test_a_project_profile_may_override_a_class_prefix(tmp_path):
    house = _profile(tmp_path, {"by_class": {"led": "D"}})
    assert rules(house).prefix_finding("led", "D") is None
    assert rules(house).prefix_finding("led", "LED")


def test_component_ir_warns_on_a_category_prefix_mismatch():
    from etch_for_altium.library_ir import validate_component
    root = Path(__file__).resolve().parents[1] / "fixtures" / "library-ir" / "components"
    document = json.loads((root / "x-connector-golden.json").read_text())
    assert not [i for i in validate_component(document)["issues"] if i["code"] == "designator-prefix"]
    issues = [i for i in validate_component(dict(document, designator_prefix="J"))["issues"]
              if i["code"] == "designator-prefix"]
    assert [i["severity"] for i in issues] == ["warning"]


@pytest.mark.parametrize("designator,kind", [("BH1", "mechanical"), ("TE1", "test_point"), ("QZ1", "crystal"),
                                             ("X1", "connector"), ("LED1", "led"), ("T1", "transformer")])
def test_netgraph_reads_the_new_prefixes(designator, kind):
    assert classify(designator, {})[0] == kind
