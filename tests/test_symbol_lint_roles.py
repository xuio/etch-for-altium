"""Symbol lint pin roles: a Power pin's role comes from its electrical type plus a ground token anywhere in the
name, so interface-prefixed rails (DDR_CH0_VDDQ, PLL_AVSS, VSSR, ...) are judged as supplies and grounds."""
import pytest

from etch_for_altium.symbol_lint import _role, lint_bundle
from etch_for_altium.symbol_style import Group, Part, Pin, boxed, to_bundle_resource

POWER, PASSIVE, INPUT, OUTPUT = 7, 4, 0, 2


def pin(name: str, electrical: int = POWER) -> dict:
    return {"kind": "pin", "name": name, "electrical": electrical}


@pytest.mark.parametrize("name", ["DDR_CH0_VDDQ", "HDMI_RX_AVDD0V75", "VDD_CPU_BIG0", "VCC", "VIN", "3V3", "BST", "VEE",
                                  "VREF+", "PLDO1", "NLDO2", "VCC11"])
def test_power_pins_without_a_ground_token_are_supplies(name):
    assert _role(pin(name)) == "supply"


@pytest.mark.parametrize("name", ["PLL_AVSS", "VSSQ", "VSSR", "VSSA", "VSS", "GND", "AGND", "PGND1", "GNDA", "DDR_GND",
                                  "CASE_GND1", "USB_AVSS33", "0V", "RTN", "EP", "DAP", "SHIELD", "CHASSIS"])
def test_power_pins_with_a_ground_token_are_grounds(name):
    assert _role(pin(name)) == "ground"


@pytest.mark.parametrize("name", ["VOUT", "OUT", "VOUT-", "LX", "SW", "OUT2"])
def test_power_output_rails_are_judged_with_the_outputs(name):
    assert _role(pin(name)) == "signal"


@pytest.mark.parametrize(("name", "electrical", "role"), [
    ("GND", PASSIVE, "ground"), ("AGND", PASSIVE, "ground"), ("VSS_1", PASSIVE, "ground"), ("EP", PASSIVE, "ground"),
    ("VCC", PASSIVE, "signal"), ("DDR_CH0_VDDQ", INPUT, "signal"), ("PLL_AVSS", PASSIVE, "signal"),
    ("VOUT", OUTPUT, "signal"), ("BSTEN", INPUT, "signal"),
])
def test_other_pin_types_keep_the_name_rules(name, electrical, role):
    assert _role(pin(name, electrical)) == role


def _power_unit() -> dict:
    part = Part("PWR", [Group("vddq", [Pin("1", "DDR_CH0_VDDQ", "supply")]),
                        Group("avdd", [Pin("2", "HDMI_RX_AVDD0V75", "supply")]),
                        Group("avss", [Pin("3", "PLL_AVSS", "ground")]),
                        Group("vssr", [Pin("4", "VSSR", "ground")])], kind="power")
    return to_bundle_resource(boxed("U-DDR", "U", [part]))


def _place(resource: dict) -> list[str]:
    report = lint_bundle({"library_kind": "SchLib", "resources": [resource]})
    return [f["message"] for f in report["findings"] if f["rule"] in ("L-PLACE", "L-GROUP")]


def test_power_unit_with_interface_prefixed_rails_is_judged_as_a_power_unit():
    # Supplies left, grounds right: the power-unit rule. Before, DDR_CH0_VDDQ, HDMI_RX_AVDD0V75 and PLL_AVSS read
    # as signals and VSSR as a supply, so the unit was judged as a signal unit.
    assert _place(_power_unit()) == []


def test_a_ground_rail_drawn_on_the_supply_edge_of_a_power_unit_is_still_found():
    resource = _power_unit()
    pins = {p["name"]: p for p in resource["spec"]["primitives"] if p.get("kind") == "pin"}
    pins["PLL_AVSS"]["orientation"] = pins["DDR_CH0_VDDQ"]["orientation"]
    assert "power unit: ground PLL_AVSS goes right" in _place(resource)


# Bootstrap pins (symbol.pin_semantics.bootstrap_pins): a supply by rule, so they belong on the left edge.
@pytest.mark.parametrize(("name", "electrical"), [("BST", POWER), ("BST", INPUT), ("BST2", PASSIVE), ("CBST", PASSIVE),
                                                  ("BST_A", INPUT), ("BTST", POWER), ("BOOT", PASSIVE), ("BOOT1", POWER),
                                                  ("CBOOT", PASSIVE)])
def test_bootstrap_pins_are_supplies(name, electrical):
    assert _role(pin(name, electrical)) == "supply"


@pytest.mark.parametrize(("name", "electrical"), [("BOOT0", INPUT), ("BOOT1", 1), ("BOOTSEL", INPUT), ("BSTEN", INPUT)])
def test_boot_mode_straps_stay_signals(name, electrical):
    # An MCU BOOT0/BOOT1 strap is an input, not a bootstrap capacitor pin.
    assert _role(pin(name, electrical)) == "signal"


def _profile(tmp_path, extra: dict):
    import json

    from etch_for_altium import drawing_profile as dp
    path = tmp_path / "house.json"
    path.write_text(json.dumps({"schema": dp.SCHEMA, "version": "1.1.0", "name": "house", "extends": "etch-default", **extra}))
    return dp.load(str(path))


def test_a_house_profile_can_give_bootstrap_pins_another_role(tmp_path):
    from etch_for_altium.symbol_style import rules
    house = _profile(tmp_path, {"symbol": {"pin_semantics": {"bootstrap_pins": {"role": "signal"}}}})
    assert _role(pin("BST"), rules(house)) == "signal"


def _bootstrap_converter(bst_side: str) -> dict:
    # Altium libraries often type BST as Passive and draw it with HO/SW; the rule makes it a supply on the left.
    left = [Group("vin", [Pin("1", "VIN", "supply")])] + ([Group("bst", [Pin("5", "BST", "supply")])] if bst_side == "left" else [])
    right = [Group("bst", [Pin("5", "BST", "output")])] if bst_side == "right" else []
    part = Part("A", left + [Group("en", [Pin("2", "EN", "input")])] + right
                + [Group("sw", [Pin("3", "SW", "output")]), Group("gnd", [Pin("4", "GND", "ground")])])
    resource = to_bundle_resource(boxed("U-BUCK", "U", [part]))
    for item in resource["spec"]["primitives"]:
        if item.get("kind") == "pin" and item["name"] == "BST":
            item["electrical"] = PASSIVE
    return resource


def test_a_bootstrap_pin_drawn_with_the_switch_node_is_found():
    assert "supply BST belongs on the left edge" in _place(_bootstrap_converter("right"))
    assert "supply BST belongs on the left edge" not in _place(_bootstrap_converter("left"))


# Regulator channel groups (part_data.regulator_channel_groups): the source channel grouping is kept.
def _regulator(name: str) -> dict:
    part = Part("LDO", [Group("pldo1", [Pin("1", "VCC11", "supply"), Pin("2", "PLDO1", "supply")]),
                        Group("pldo23", [Pin("3", "PLDO2", "supply"), Pin("4", "PLDO3", "supply")]),
                        Group("nldo", [Pin("5", "VCC13", "supply"), Pin("6", "NLDO1", "supply")])], kind="power")
    return to_bundle_resource(boxed(name, "U", [part]))


def _groups(resource: dict, profile=None) -> list[str]:
    report = lint_bundle({"library_kind": "SchLib", "resources": [resource]}, profile)
    return [f["message"] for f in report["findings"] if f["rule"] == "L-GROUP"]


@pytest.mark.parametrize("value", ["preserve source BUCK/PLDO/NLDO groups across both edges", ["PLDO", "NLDO"],
                                   {"channels": ["pldo", "nldo"], "reason": "source grouping"}])
def test_regulator_channel_groups_keep_the_source_channel_grouping(tmp_path, value):
    house = _profile(tmp_path, {"part_data": {"regulator_channel_groups": {"RK806": value}}})
    assert _groups(_regulator("U-RK806-1"), house) == []


def test_without_the_part_entry_the_channel_rows_are_still_separate_rails(tmp_path):
    house = _profile(tmp_path, {"part_data": {"regulator_channel_groups": {"RK806": "BUCK/PLDO/NLDO"}}})
    found = _groups(_regulator("U-OTHER-1"), house)
    assert "VCC11 and PLDO1 are different groups or rails on adjacent rows; leave one empty row" in found
    assert "PLDO2 and PLDO3 are different groups or rails on adjacent rows; leave one empty row" in found
    assert _groups(_regulator("U-RK806-1")) == found       # etch-default names no regulator


def test_regulator_channel_groups_do_not_excuse_a_signal_next_to_a_channel(tmp_path):
    house = _profile(tmp_path, {"part_data": {"regulator_channel_groups": {"RK806": ["PLDO"]}}})
    part = Part("MIX", [Group("g", [Pin("1", "PLDO1", "supply"), Pin("2", "EN", "input")])])
    assert any("PLDO1 and EN" in m for m in _groups(to_bundle_resource(boxed("U-RK806-1", "U", [part])), house))
