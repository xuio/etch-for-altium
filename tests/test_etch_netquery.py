"""etch ask / summary / erc-config: declarative questions over the compiled design export.

The demo tests turn the example questions of a published assistant guide for schematic questions into queries on the
public demo project (examples/demo-usb-ldo); the small fixtures cover multi-driver nets, unconnected pins, diff
pairs, classes and variants."""
from __future__ import annotations

import pytest

from etch_for_altium import etch_design, etch_netquery as q
from netquery_demo import demo_export


@pytest.fixture(scope="module")
def demo() -> dict:
    return demo_export()


def names(result: dict, key: str = "name") -> list:
    return [row[key] for row in result["rows"]]


# -- example questions, asked of the demo project ---------------------------------------------------------------------
def test_one_page_overview_sheets_counts_and_rails(demo):
    """"Give me a one-page overview of this project: sheets, component counts, power rails.\""""
    result = q.summary(demo)
    assert [row["name"] for row in result["sheets"]] == ["Power.SchDoc", "Sensor.SchDoc"]
    assert result["sheets"][0]["children"] == ["Sensor.SchDoc"] and result["sheets"][1]["parents"] == ["Power.SchDoc"]
    assert result["counts"] == {"components": 15, "fitted": 15, "nets": 11, "pins": 46, "single_pin_nets": 2,
                                "cross_sheet_nets": 5, "multi_driver_nets": 3}
    assert {kind: row["count"] for kind, row in result["part_kinds"].items()} == {
        "resistor": 6, "capacitor": 3, "connector": 3, "ic": 2, "led": 1}
    assert result["part_kinds"]["resistor"]["reasons"] == {"prefix R, keyword resistor": 6}
    assert result["power_rails"] == ["+3V3", "GND", "VBUS"]
    assert result["compile"] == {"compiled": True, "needs_compile": False, "violation_count": 0, "stale": False}
    assert result["pin_types_reported"] is True and result["hierarchy_reported"] is True
    assert q.format_summary(result)[0].startswith("project EtchDemoUsbLdo.PrjPcb: 15 parts")


def test_power_nets_with_more_than_ten_consumers(demo):
    """"Which power nets have more than ten consumers?\""""
    result = q.query(demo, "rails", where=["pin_count>10"])
    assert names(result) == ["GND"]
    assert names(q.query(demo, "rails", where=["pin_count>=10"])) == ["+3V3", "GND"]


def test_what_is_connected_to_a_pin_with_values(demo):
    """"What is connected to the RESET pin of U1? Include component values." (the demo LDO's EN pin)"""
    pin = q.query(demo, "pins", where=["designator=U1", "name=EN"], select=["pin", "net", "type"])
    assert pin["rows"] == [{"pin": "U1-3", "net": "VBUS", "type": "Input"}]
    net = q.query(demo, "nets", where=["name=VBUS"], select=["name", "pins"])["rows"][0]
    assert [(row["pin"], row.get("value"), row.get("type")) for row in net["pins"]] == [
        ("C1-2", "10uF 10V", "Passive"), ("U1-1", "AP2112K-3.3", "Power"), ("U1-3", "AP2112K-3.3", "Input"),
        ("X1-1", "USB-C receptacle", "Power")]


def test_trace_a_signal_and_list_every_pin_with_its_direction(demo):
    """"Trace SPI1_CLK from U3 and list every pin on it with its direction." (the demo's SCL from U2)"""
    result = q.query(demo, "pins", where=["net=SCL"], select=["pin", "name", "type", "kind", "value", "sheet"])
    assert result["rows"] == [
        {"pin": "R5-1", "name": "1", "type": "Passive", "kind": "resistor", "value": "4.7k", "sheet": "Sensor.SchDoc"},
        {"pin": "U2-2", "name": "SCL", "type": "Input", "kind": "ic", "value": "LM75B", "sheet": "Sensor.SchDoc"},
        {"pin": "X3-3", "name": "SCL", "type": "Passive", "kind": "connector", "value": "Header 1x6", "sheet": "Power.SchDoc"}]


def test_can_the_part_start_rails_enable_and_crystal(demo):
    """"Can this CPU start? Check the reset pin level, power rails, crystal and BOOT configuration.\""""
    enable = q.query(demo, "pins", where=["designator=U1", "name=EN"], select=["net"])["rows"][0]["net"]
    assert q.query(demo, "nets", where=[f"name={enable}"], select=["role"])["rows"] == [{"role": "supply"}]
    assert q.query(demo, "parts", where=["kind=crystal"])["count"] == 0
    supply = q.query(demo, "pins", where=["designator=U1|U2", "type=Power"], select=["pin", "net"])
    assert {row["net"] for row in supply["rows"]} == {"VBUS", "GND", "+3V3"}


def test_resistors_in_the_led_string_with_values(demo):
    """"For each resistor in the LED strings, calculate the current ..." (the parts and values it needs)"""
    result = q.query(demo, "parts", where=["kind=resistor", "nets=LED_A"], select=["designator", "value", "nets"])
    assert result["rows"] == [{"designator": "R3", "value": "1k", "nets": ["+3V3", "LED_A"]}]
    led = q.query(demo, "parts", where=["nets=LED_A", "kind=led"], select=["designator", "nets"])
    assert led["rows"] == [{"designator": "LED1", "nets": ["GND", "LED_A"]}]


def test_replacement_needs_footprint_and_pin_mapping(demo):
    """"Suggest a replacement for U1 ... Note any footprint or pin-mapping differences." (the facts it starts from)"""
    row = q.query(demo, "parts", where=["designator=U1"], select=["mpn", "comment", "footprint", "pin_count", "nets"])["rows"][0]
    assert row == {"mpn": "", "comment": "AP2112K-3.3", "footprint": "SOT95P280X145-5N", "pin_count": 5,
                   "nets": ["+3V3", "GND", "NetU1_4", "VBUS"]}


def test_part_inventory_one_row_per_library_part_by_pin_count(demo):
    """A part inventory comes back one row per library part, narrowed by pin count (large ICs)."""
    result = q.query(demo, "parts", group_by="library_reference")
    assert result["rows"][0] == {"library_reference": "RES", "count": 6, "members": ["R1", "R2", "R3", "R4", "R5", "R6"]}
    big = q.query(demo, "parts", where=["pin_count>=8"], group_by="library_reference")
    assert big["rows"] == [{"library_reference": "TEMP_SENSOR_I2C", "count": 1, "members": ["U2"]}]


def test_unconnected_and_single_pin_nets(demo):
    assert names(q.query(demo, "single-pin-nets")) == ["NetU1_4", "NetX3_6"]
    assert names(q.query(demo, "unconnected-pins"), "pin") == ["U1-4", "X3-6"]
    assert q.query(demo, "unconnected-pins", where=["designator=U1"], select=["pin", "name"])["rows"] == [{"pin": "U1-4", "name": "NC"}]
    row = q.query(demo, "parts", where=["designator=U1"], select=["unconnected_pins", "connected_pins"])["rows"][0]
    assert row == {"unconnected_pins": ["U1-4"], "connected_pins": 4}
    assert names(q.query(demo, "parts", where=["unconnected_pins>0"]), "designator") == ["U1", "X3"]


def test_drivers_cross_sheet_and_hierarchy(demo):
    multi = q.query(demo, "multi-driver")
    assert names(multi) == ["+3V3", "GND", "VBUS"]
    assert multi["rows"][2] == {"name": "VBUS", "role": "supply", "drivers": 2, "driver_pins": ["U1-1", "X1-1"]}
    assert names(q.query(demo, "multi-driver", where=["role=signal"])) == []
    assert names(q.query(demo, "cross-sheet")) == ["+3V3", "ALERT", "GND", "SCL", "SDA"]
    sheets = q.query(demo, "hierarchy")["rows"]
    assert sheets[1] == {"name": "Sensor.SchDoc", "parents": ["Power.SchDoc"], "children": [], "part_count": 5, "net_count": 5,
                         "cross_sheet_nets": ["+3V3", "ALERT", "GND", "SCL", "SDA"]}


def test_parts_by_parameter_footprint_and_glob(demo):
    assert names(q.query(demo, "parts", where=["footprint~CAPC*"]), "designator") == ["C1", "C2", "C3"]
    assert names(q.query(demo, "parts", where=["value=4.7k|10k"]), "designator") == ["R4", "R5", "R6"]
    assert names(q.query(demo, "parts", where=["sheet=Sensor.SchDoc", "kind!=resistor"]), "designator") == ["C3", "U2"]


def test_truncation_carries_a_refine_hint(demo):
    result = q.query(demo, "pins", limit=5)
    assert result["count"] == 46 and result["returned"] == 5 and result["truncated"] is True
    assert "41 more rows: refine with where filters" in result["hint"]
    assert "refine" in q.format_text(result)[-1]


def test_errors_name_the_choices(demo):
    with pytest.raises(q.QueryError, match="unknown source"):
        q.query(demo, "wires")
    with pytest.raises(q.QueryError, match="unknown field 'colour'"):
        q.query(demo, "nets", where=["colour=red"])
    with pytest.raises(q.QueryError, match="cannot read the filter"):
        q.query(demo, "nets", where=["just text"])
    with pytest.raises(q.QueryError, match="no reported variations"):
        q.query(demo, "parts", variant="Lite")


# -- targeted fixtures --------------------------------------------------------------------------------------------
def fixture() -> dict:
    """Two outputs fight on BUS_EN, a diff pair, a class each, a Lite variant that drops R2 and swaps U1."""
    def part(comment, lib, types, sheet="Main.SchDoc", **extra):
        return {"comment": comment, "description": "", "library_reference": lib, "footprint": "", "fitted": True,
                "parameters": extra.pop("parameters", {}), "sheet": sheet, "pin_types": types, **extra}
    return {
        "schema": etch_design.SCHEMA, "version": etch_design.VERSION,
        "project": {"name": "Fix.PrjPcb", "variants": ["Full", "Lite"], "documents": ["Main.SchDoc"],
                    "variant_variations": {"Lite": {"R2": {"kind": "not_fitted"}, "U1": {"kind": "alternate", "alternate_part": "MCU-LITE"}},
                                           "Full": {}}},
        "components": {
            "U1": part("MCU", "MCU", {"1": "Output", "2": "IO", "3": "IO", "4": "Power"},
                       parameters={"Manufacturer Part Number": "MCU-100", "Tolerance": ""}),
            "U2": part("BUF", "BUF", {"1": "Output", "2": "OpenCollector", "3": "Input"}, parameters={"Manufacturer Part Number": "BUF-7"}),
            "R1": part("10k", "RES", {"1": "Passive", "2": "Passive"}),
            "R2": part("10k", "RES", {"1": "Passive", "2": "Passive"}),
        },
        "nets": {"BUS_EN": ["U1-1", "U2-1"], "USB_P": ["U1-2", "R1-1"], "USB_N": ["U1-3", "R2-1"], "IRQ": ["U2-2", "R2-2"],
                 "+3V3": ["U1-4", "R1-2", "U2-3"]},
        "classes": {"schematic_net_classes": [{"name": "USB", "members": ["USB_P", "USB_N"]}],
                    "schematic_component_classes": [{"name": "Logic", "members": ["U1", "U2"]}],
                    "schematic_differential_pairs": [{"positive_net": "USB_P", "negative_net": "USB_N"}], "pcb": []},
        "board": {"differential_pairs": [{"name": "USB", "positive_net": "USB_P", "negative_net": "USB_N"}]},
    }


def test_multi_driver_signal_net_and_open_collector():
    result = q.query(fixture(), "multi-driver", where=["role=signal"])
    assert result["rows"] == [{"name": "BUS_EN", "role": "signal", "drivers": 2, "driver_pins": ["U1-1", "U2-1"]}]
    assert names(q.query(fixture(), "pins", where=["type=OpenCollector"]), "pin") == ["U2-2"]


def test_diff_pairs_and_classes():
    pairs = q.query(fixture(), "diff-pairs")["rows"]
    assert pairs == [{"name": "USB", "positive_net": "USB_P", "negative_net": "USB_N", "source": "schematic"}]
    assert q.query(fixture(), "nets", where=["diff_pair=USB"], select=["name", "classes"])["rows"] == [
        {"name": "USB_N", "classes": ["USB"]}, {"name": "USB_P", "classes": ["USB"]}]
    classes = q.query(fixture(), "classes")["rows"]
    assert classes == [{"name": "USB", "kind": "net", "source": "schematic", "member_count": 2, "members": ["USB_N", "USB_P"]},
                       {"name": "Logic", "kind": "component", "source": "schematic", "member_count": 2, "members": ["U1", "U2"]}]
    assert names(q.query(fixture(), "parts", where=["classes=Logic", "param.Manufacturer Part Number~BUF*"]), "designator") == ["U2"]


def test_variant_effect_drops_not_fitted_pins_and_swaps_alternates():
    base = q.query(fixture(), "nets", where=["name=IRQ|USB_N"], select=["name", "pin_count"])
    assert base["rows"] == [{"name": "IRQ", "pin_count": 2}, {"name": "USB_N", "pin_count": 2}]
    lite = q.query(fixture(), "nets", where=["name=IRQ|USB_N"], select=["name", "pin_count"], variant="lite")
    assert lite["variant"] == "Lite" and lite["rows"] == [{"name": "IRQ", "pin_count": 1}, {"name": "USB_N", "pin_count": 1}]
    parts = q.query(fixture(), "parts", where=["designator=R2|U1"], select=["designator", "fitted", "variation", "mpn"], variant="Lite")
    assert parts["rows"] == [{"designator": "R2", "fitted": False, "variation": "not_fitted", "mpn": ""},
                             {"designator": "U1", "fitted": True, "variation": "alternate", "mpn": "MCU-LITE"}]
    variants = q.query(fixture(), "variants")["rows"]
    assert variants == [{"name": "Full", "not_fitted": [], "alternates": {}, "nets_left_open": []},
                        {"name": "Lite", "not_fitted": ["R2"], "alternates": {"U1": "MCU-LITE"}, "nets_left_open": ["IRQ", "USB_N"]}]
    assert q.summary(fixture())["variants"] == ["Full", "Lite"]


def test_export_without_pin_types_says_so():
    document = fixture()
    for entry in document["components"].values():
        entry.pop("pin_types")
    result = q.query(document, "nets", where=["drivers>=2"])
    assert result["count"] == 0 and "no pin electrical types" in result["notes"][0]


# -- export normalize: the new readback fields -------------------------------------------------------------------------
def test_normalize_carries_pin_types_pairs_variations_hierarchy_and_compile_state():
    state = {"project_path": "C:/w/Demo.PrjPcb", "scope_values": {
        "project": {"compiled": True, "needs_compile": True, "violation_count": 3,
                    "documents": [{"path": "C:/w/Top.SchDoc", "child_documents": ["Child.SchDoc"]},
                                  {"path": "C:/w/Child.SchDoc", "child_documents": []}, {"path": "C:/w/Demo.PcbDoc"}],
                    "variants": {"variants": [{"name": "Lite", "variations": [
                        {"designator": "R2", "kind": "eVariation_NotFitted", "alternate_part": ""},
                        {"designator": "U1", "kind": "eVariation_Alternate", "alternate_part": "MCU-LITE"}]}, {"name": "Old"}]}},
        "schematic-connectivity": {"connectivity": {
            "nets": [{"name": "EN", "pins": [{"designator": "U1", "pin": "1", "pin_name": "EN", "electrical": "eElectricInput"},
                                             {"designator": "U2", "pin": "3", "electrical": "eElectricOpenCollector"}]}],
            "parts": [{"designator": "U1"}, {"designator": "U2"}],
            "differential_pairs": [{"positive_net": "D_P", "negative_net": "D_N"}]}}}}
    document = etch_design.normalize(state)
    assert document["version"] == "1.6.0"
    assert document["components"]["U1"]["pin_types"] == {"1": "Input"}
    assert document["components"]["U2"]["pin_types"] == {"3": "OpenCollector"}
    assert document["classes"]["schematic_differential_pairs"] == [{"positive_net": "D_P", "negative_net": "D_N"}]
    assert document["project"]["variant_variations"] == {
        "Lite": {"R2": {"kind": "not_fitted"}, "U1": {"kind": "alternate", "alternate_part": "MCU-LITE"}}}
    assert document["project"]["sheet_hierarchy"] == {"Child.SchDoc": [], "Top.SchDoc": ["Child.SchDoc"]}
    assert document["project"]["compile"] == {"compiled": True, "needs_compile": True, "violation_count": 3}
    assert q.summary(document)["compile"]["stale"] is True


def test_normalize_of_an_older_readback_adds_no_new_keys():
    document = etch_design.normalize({"scope_values": {"schematic-connectivity": {"connectivity": {
        "nets": [{"name": "N", "pins": [{"designator": "R1", "pin": "1"}]}], "parts": [{"designator": "R1"}]}}}})
    assert "pin_types" not in document["components"]["R1"]
    assert not {"variant_variations", "sheet_hierarchy", "compile"} & set(document["project"])
    assert "schematic_differential_pairs" not in document["classes"]


@pytest.mark.parametrize("raw, name", [("eElectricIO", "IO"), ("Open Collector", "OpenCollector"), ("eElectricHiZ", "HiZ"),
                                       ("Power", "Power"), ("eElectricOpenEmitter", "OpenEmitter"), ("weird", "weird")])
def test_pin_type_names(raw, name):
    assert etch_design.pin_type(raw) == name


# -- ERC configuration -------------------------------------------------------------------------------------------------
def options_readback() -> dict:
    return {"schema": "org.etch.project-options", "project_path": "C:/w/Demo.PrjPcb", "native_sha256": "sha256:ab",
            "erc_severity": [{"kind": "eError_DuplicateDesignator", "kind_value": 0, "level": "eErrorLevel_Fatal", "level_value": 3},
                             {"kind": "eError_FloatingNetLabel", "kind_value": 1, "level": "eErrorLevel_Warning", "level_value": 1},
                             {"kind": "eError_UnconnectedPin", "kind_value": 2, "level": "eErrorLevel_NoReport", "level_value": 0}],
            "connection_matrix": [{"source": src, "target": dst, "level": level}
                                  for src, dst, level in (("eConnInput", "eConnInput", "eErrorLevel_NoReport"),
                                                          ("eConnInput", "eConnOutput", "eErrorLevel_NoReport"),
                                                          ("eConnOutput", "eConnInput", "eErrorLevel_NoReport"),
                                                          ("eConnOutput", "eConnOutput", "eErrorLevel_Error"))]}


def test_erc_config_lists_levels_disabled_rules_and_reporting_matrix_cells():
    """"Which rules are enabled at which severity, which are disabled, and which matrix cells report a problem?\""""
    result = q.erc_config(options_readback())
    assert result["severity"] == [{"violation": "DuplicateDesignator", "level": "fatal"},
                                  {"violation": "FloatingNetLabel", "level": "warning"},
                                  {"violation": "UnconnectedPin", "level": "no_report"}]
    assert result["severity_counts"] == {"fatal": 1, "no_report": 1, "warning": 1}
    assert result["disabled"] == ["UnconnectedPin"]
    assert result["connection_matrix"]["axes"] == ["Input", "Output"]
    assert result["connection_matrix"]["levels"]["Output"]["Output"] == "error"
    assert result["reporting_cells"] == ["Output->Output:error"]
    assert q.format_erc(result)[1] == "  DuplicateDesignator: fatal"
    summary = q.summary(demo_export(), erc=result)
    assert summary["erc"] == {"severity_counts": {"fatal": 1, "no_report": 1, "warning": 1}, "disabled": ["UnconnectedPin"],
                              "connection_matrix_counts": {"error": 1, "no_report": 3}}


def test_erc_config_refuses_other_documents():
    with pytest.raises(q.QueryError, match="project options readback"):
        q.erc_config({"schema": "org.etch.design-export"})
