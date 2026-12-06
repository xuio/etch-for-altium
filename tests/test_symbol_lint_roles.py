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
    ("VOUT", OUTPUT, "signal"), ("BST", INPUT, "signal"),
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
