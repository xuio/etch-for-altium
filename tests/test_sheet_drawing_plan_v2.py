"""Provider-free 0.2.0 book-plan validation tests; runnable with unittest."""

from __future__ import annotations

import copy
import json
from pathlib import Path
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
FIXTURE = ROOT / "fixtures/sheet-drawing-plan-v2-minimal.json"
VISUAL_FIXTURE = ROOT / "fixtures/sheet-drawing-plan-v2-visual-candidate.json"


def validate(plan: dict) -> tuple[int, dict]:
    with tempfile.TemporaryDirectory() as directory:
        path = Path(directory) / "plan.json"
        path.write_text(json.dumps(plan), encoding="utf-8")
        result = subprocess.run(
            ["dotnet", str(CLI), "validate-sheet-plan", "--plan", str(path)],
            check=False, text=True, capture_output=True,
        )
        return result.returncode, json.loads(result.stdout)


def plan_book(desired: dict, prior: dict | None = None) -> dict:
    with tempfile.TemporaryDirectory() as directory:
        desired_path = Path(directory) / "desired.json"
        desired_path.write_text(json.dumps(desired), encoding="utf-8")
        command = ["dotnet", str(CLI), "plan-sheet-book", "--desired", str(desired_path)]
        if prior is not None:
            prior_path = Path(directory) / "prior.json"
            prior_path.write_text(json.dumps(prior), encoding="utf-8")
            command.extend(["--prior", str(prior_path)])
        result = subprocess.run(command, check=False, text=True, capture_output=True)
        if result.returncode != 0:
            raise AssertionError(result.stdout + "\n" + result.stderr)
        return json.loads(result.stdout)


def verify_compiled(plan: dict, compiled: dict) -> tuple[int, dict]:
    with tempfile.TemporaryDirectory() as directory:
        plan_path = Path(directory) / "plan.json"
        compiled_path = Path(directory) / "compiled.json"
        plan_path.write_text(json.dumps(plan), encoding="utf-8")
        compiled_path.write_text(json.dumps(compiled), encoding="utf-8")
        result = subprocess.run(
            ["dotnet", str(CLI), "verify-sheet-book-netlist", "--plan", str(plan_path), "--compiled", str(compiled_path)],
            check=False, text=True, capture_output=True,
        )
        return result.returncode, json.loads(result.stdout)


class SheetDrawingPlanV2Tests(unittest.TestCase):
    def setUp(self) -> None:
        self.plan = json.loads(FIXTURE.read_text(encoding="utf-8"))

    def codes(self, plan: dict) -> set[str]:
        code, report = validate(plan)
        self.assertEqual(code, 3, report)
        return {row["code"] for row in report["violations"]}

    def test_full_hierarchy_bus_harness_fixture(self) -> None:
        code, report = validate(self.plan)
        self.assertEqual(code, 0, report)
        self.assertEqual(report["status"], "valid")
        self.assertEqual(report["provisional_count"], 1)
        self.assertFalse(report["native_apply_promoted"])

    def test_visual_candidate_has_deliberate_page_margins_and_lanes(self) -> None:
        plan = json.loads(VISUAL_FIXTURE.read_text(encoding="utf-8"))
        code, report = validate(plan)
        self.assertEqual(code, 0, report)
        self.assertEqual(report["violation_count"], 0)
        # This is a provider-free spacing guard, not a substitute for Altium's
        # native page render. Keep each symbol/connector off the border and
        # separate the two signal lanes by at least 600 mil.
        page_width, page_height = 165_000_000, 117_000_000
        margin = 15_000_000
        blocks = [obj for obj in plan["objects"] if obj["kind"] == "sheet_symbol"]
        self.assertEqual(len(blocks), 1)
        block = blocks[0]
        self.assertGreaterEqual(block["at"]["x"], margin)
        self.assertGreaterEqual(block["at"]["y"], margin)
        self.assertLessEqual(block["at"]["x"] + block["size"]["w"], page_width - margin)
        self.assertLessEqual(block["at"]["y"] + block["size"]["h"], page_height - margin)
        top_objects = {obj["id"]: obj for obj in plan["objects"]}
        self.assertEqual(block["at"], {"x": 45_000_000, "y": 35_000_000})
        # Plan sheet_symbol.at is bottom-left; native sheet-symbol readback
        # reports top-left. Using the readback Y as plan Y moves every sheet
        # entry by the full symbol height and silently severs the bus.
        entries = {entry["id"]: entry for entry in block["entries"]}
        data_hotspot = {
            "x": block["at"]["x"],
            "y": block["at"]["y"] + block["size"]["h"] - entries["DATA"]["offset"],
        }
        ctrl_hotspot = {
            "x": block["at"]["x"] + block["size"]["w"],
            "y": block["at"]["y"] + block["size"]["h"] - entries["CTRL"]["offset"],
        }
        self.assertEqual(top_objects["TOP-DATA-BUS"]["vertices"][0], data_hotspot)
        self.assertEqual(top_objects["TOP-CTRL-HARNESS"]["vertices"][0], ctrl_hotspot)
        self.assertEqual(top_objects["TOP-DATA-BUS"]["vertices"][-1], {"x": 30_000_000, "y": 39_000_000})
        self.assertEqual(top_objects["TOP-CTRL-HARNESS"]["vertices"][0], {"x": 73_000_000, "y": 42_000_000})
        self.assertEqual(top_objects["TOP-CTRL-HARNESS"]["vertices"][-1], top_objects["TOP-CTRL-PORT"]["at"])
        self.assertEqual(top_objects["TOP-TP-DATA0"]["designator"], "TP5")
        self.assertEqual(top_objects["TOP-TP-DATA1"]["designator"], "TP6")
        child = plan["children"][0]
        parts = {obj["id"]: obj for obj in child["objects"] if obj["kind"] == "symbol"}
        self.assertEqual(set(parts), {"R-DATA0", "R-DATA1", "TP-DATA0", "TP-DATA1", "TP-READY", "TP-CLK"})
        self.assertGreaterEqual(parts["R-DATA0"]["at"]["y"] - parts["R-DATA1"]["at"]["y"], 6_000_000)
        objects = {obj["id"]: obj for obj in child["objects"]}
        # Altium's native compile emits "multiple names" when a local label
        # duplicates a typed CTRL harness entry on READY or CLK.
        self.assertNotIn("READY-LABEL", objects)
        self.assertNotIn("CLK-LABEL", objects)
        connector = objects["CTRL-CONNECTOR"]
        self.assertGreaterEqual(connector["at"]["x"] - parts["R-DATA0"]["at"]["x"], 20_000_000)
        self.assertEqual(objects["DATA0-WIRE"]["vertices"][-1]["x"], parts["R-DATA0"]["at"]["x"])
        self.assertEqual(objects["DATA1-WIRE"]["vertices"][-1]["x"], parts["R-DATA1"]["at"]["x"])
        for lane, signal in (("0", "READY"), ("1", "CLK")):
            self.assertIn(parts[f"TP-DATA{lane}"]["at"], objects[f"DATA{lane}-WIRE"]["vertices"])
            self.assertIn(parts[f"TP-{signal}"]["at"], objects[f"{signal}-WIRE"]["vertices"])
        for lane, signal in (("0", "READY"), ("1", "CLK")):
            resistor = parts[f"R-DATA{lane}"]
            wire = objects[f"{signal}-WIRE"]["vertices"]
            entry = next(item for item in connector["entries"] if item["name"] == signal)
            self.assertEqual(wire[0], {"x": resistor["at"]["x"] + 4_000_000, "y": resistor["at"]["y"]})
            self.assertEqual(wire[-1], {"x": connector["at"]["x"], "y": connector["at"]["y"] - entry["offset"]})
        harness = objects["CTRL-HARNESS"]["vertices"]
        self.assertEqual(harness[0]["x"], connector["at"]["x"] + connector["size"]["w"])
        self.assertEqual(harness[-1], objects["CTRL-PORT"]["at"])
        for obj in child["objects"]:
            points = ([obj["at"]] if "at" in obj else []) + obj.get("vertices", [])
            for point in points:
                self.assertGreaterEqual(point["x"], margin)
                self.assertGreaterEqual(point["y"], margin)
                self.assertLessEqual(point["x"], page_width - margin)
                self.assertLessEqual(point["y"], page_height - margin)

    def test_harness_typed_port_and_entry_reject_non_unspecified_io(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["objects"][0]["entries"][1]["io_type"] = "output"
        plan["children"][0]["objects"][1]["io_type"] = "output"
        self.assertIn("HARNESS_IO_UNSPECIFIED_REQUIRED", self.codes(plan))

    def test_bus_member_may_not_disappear(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["expected_netlist"].pop()
        self.assertIn("BUS_EXPANSION_MISMATCH", self.codes(plan))

    def test_sheet_entry_must_match_child_port_and_harness(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["objects"][0]["entries"][1]["harness_type"] = "OTHER"
        self.assertIn("SHEET_ENTRY_PORT_MISMATCH", self.codes(plan))

    def test_bus_entry_must_touch_wire(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["children"][0]["objects"][6]["wire_at"] = {"x": 3000000, "y": 2000000}
        self.assertIn("BUS_ENTRY_UNCONNECTED", self.codes(plan))

    def test_provisional_must_reference_live_object(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["children"][0]["provisional"][0]["object_ids"] = ["MISSING"]
        self.assertIn("PROVISIONAL_OBJECT_UNRESOLVED", self.codes(plan))

    def test_apply_order_is_exact(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["apply_order"] = ["TOP", "TOP"]
        self.assertIn("APPLY_ORDER", self.codes(plan))

    def test_unbound_qualified_pin_is_rejected(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["expected_netlist"][0]["members"] = ["sheet:ABSENT::U1.A1"]
        self.assertIn("NET_MEMBER", self.codes(plan))

    def test_duplicate_child_ports_fail_without_validator_crash(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["children"][0]["objects"].append(copy.deepcopy(plan["children"][0]["objects"][0]))
        self.assertIn("SAME_SHEET_PORT_REUSE", self.codes(plan))

    def test_wrong_typed_apply_order_fails_without_validator_crash(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["apply_order"] = [123, "DIGITAL"]
        self.assertIn("APPLY_ORDER", self.codes(plan))

    def test_wrong_typed_harness_entry_fails_without_validator_crash(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["harness_definitions"][0]["entries"][0] = 123
        self.assertIn("HARNESS_DEFINITION_INVALID", self.codes(plan))

    def test_harness_connector_entries_match_definition(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["children"][0]["objects"][8]["entries"].pop()
        self.assertIn("HARNESS_ENTRY_MISMATCH", self.codes(plan))

    def test_harness_connector_needs_explicit_body_size(self) -> None:
        plan = copy.deepcopy(self.plan)
        del plan["children"][0]["objects"][8]["size"]
        self.assertIn("SCHEMA", self.codes(plan))

    def test_harness_entry_must_fit_connector_body(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["children"][0]["objects"][8]["entries"][1]["offset"] = 3000000
        self.assertIn("HARNESS_ENTRY_GEOMETRY", self.codes(plan))

    def test_connector_name_cannot_disagree_with_native_type(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["children"][0]["objects"][8]["name"] = "OTHER"
        self.assertIn("HARNESS_CONNECTOR_NAME_MISMATCH", self.codes(plan))

    def test_harness_connector_anchor_is_not_mistaken_for_native_tip(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["children"][0]["objects"][8]["at"]["x"] = 6000000
        code, report = validate(plan)
        self.assertEqual(code, 0, report)

    def test_empty_provisional_references_are_not_a_marker(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["children"][0]["provisional"][0]["object_ids"] = []
        self.assertIn("PROVISIONAL_INVALID", self.codes(plan))

    def test_book_first_plan_and_unchanged_second_plan(self) -> None:
        first = plan_book(self.plan)
        self.assertFalse(first["summary"]["empty"])
        self.assertEqual(len(first["documents"]), 2)
        self.assertEqual(first["summary"]["create"], 12)
        second = plan_book(self.plan, self.plan)
        self.assertTrue(second["summary"]["empty"])
        self.assertEqual(second["summary"]["change_count"], 0)
        self.assertEqual(first["desired_book_state"], second["desired_book_state"])
        self.assertEqual(set(second["page_state_hashes"]), {"TOP", "DIGITAL"})
        self.assertTrue(second["project_state_hash"].startswith("sha256:"))

    def test_book_single_edit_has_no_unrelated_object_churn(self) -> None:
        prior = copy.deepcopy(self.plan)
        desired = copy.deepcopy(prior)
        desired["children"][0]["objects"][3]["at"]["y"] = 2000000
        changed = plan_book(desired, prior)
        self.assertEqual(changed["summary"]["update"], 1)
        self.assertEqual(changed["summary"]["create"], 0)
        self.assertEqual(changed["summary"]["delete"], 0)
        self.assertEqual(changed["summary"]["change_count"], 1)
        edits = [row for row in changed["operations"] if row["action"] != "no-op"]
        self.assertEqual([(row["page_key"], row["address"]) for row in edits], [("DIGITAL", "DATA-LABEL")])
        prior_plan = plan_book(prior)
        self.assertEqual(changed["project_state_hash"], prior_plan["project_state_hash"])
        self.assertEqual(changed["page_state_hashes"]["TOP"], prior_plan["page_state_hashes"]["TOP"])
        self.assertNotEqual(changed["page_state_hashes"]["DIGITAL"], prior_plan["page_state_hashes"]["DIGITAL"])

    def test_book_add_child_has_only_new_page_and_parent_block_operations(self) -> None:
        prior = copy.deepcopy(self.plan)
        desired = copy.deepcopy(prior)
        desired["children"].append({
            "id": "analog", "page_key": "ANALOG", "doc_name": "Analog.SchDoc",
            "sheet": {"format": "A3", "orientation": "landscape"},
            "objects": [], "provisional": [],
        })
        desired["objects"].append({
            "kind": "sheet_symbol", "id": "ANALOG", "at": {"x": 5000000, "y": 0},
            "size": {"w": 4000000, "h": 4000000}, "designator": "ANALOG",
            "file_name": "Analog.SchDoc", "child_sheet": "analog", "entries": [],
        })
        desired["apply_order"] = ["DIGITAL", "ANALOG", "TOP"]
        desired["bindings"]["prior_children"]["analog"] = "new"
        result = plan_book(desired, prior)
        changed = [row for row in result["operations"] if row["action"] != "no-op"]
        self.assertEqual({(row["page_key"], row["address"], row["action"]) for row in changed},
                         {("TOP", "ANALOG", "create")})
        self.assertTrue(next(row for row in result["documents"] if row["page_key"] == "ANALOG")["created"])
        self.assertFalse(next(row for row in result["documents"] if row["page_key"] == "DIGITAL")["created"])

    def test_compiled_hierarchy_pin_net_match(self) -> None:
        compiled = {"nets": [
            {"name": "DATA0", "pins": [{"designator": "U1", "logical_designator": "U1", "pin": "A1", "part_unique_id": r"\DIGITAL\FPGA", "sheet": None}]},
            {"name": "DATA1", "pins": [{"designator": "U1", "logical_designator": "U1", "pin": "A2", "part_unique_id": r"\DIGITAL\FPGA", "sheet": None}]},
        ]}
        code, report = verify_compiled(self.plan, compiled)
        self.assertEqual(code, 0, report)
        self.assertTrue(report["match"])
        compiled["nets"][1]["name"] = "WRONG"
        code, report = verify_compiled(self.plan, compiled)
        self.assertEqual(code, 3, report)
        self.assertEqual(report["missing_or_wrong"][0]["member"], "sheet:DIGITAL::U1.A2")

    def test_compiled_unknown_hierarchy_path_fails_closed(self) -> None:
        compiled = {"nets": [{"name": "DATA0", "pins": [{"designator": "U1", "pin": "A1", "part_unique_id": r"\UNKNOWN\FPGA"}]}]}
        code, report = verify_compiled(self.plan, compiled)
        self.assertEqual(code, 3, report)
        self.assertEqual(report["unresolved_native_identity"][0]["reason"], "HIERARCHY_PATH_UNRESOLVED")

    def test_duplicate_designators_on_sibling_sheets_stay_distinct(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["objects"].append({
            "kind": "sheet_symbol", "id": "ANALOG-SYM", "at": {"x": 5000000, "y": 0},
            "size": {"w": 2000000, "h": 2000000}, "designator": "ANALOG",
            "file_name": "Analog.SchDoc", "child_sheet": "analog", "entries": [],
        })
        plan["children"].append({
            "id": "analog", "page_key": "ANALOG", "doc_name": "Analog.SchDoc",
            "sheet": {"format": "A3", "orientation": "landscape"},
            "objects": [{"kind": "symbol", "id": "ADC", "lib_ref": "U-MPF100T-1FCG484E", "designator": "U1", "at": {"x": 0, "y": 0}, "rotation": 0}],
        })
        plan["apply_order"] = ["DIGITAL", "ANALOG", "TOP"]
        plan["bindings"]["prior_children"]["analog"] = "new"
        plan["expected_netlist"].append({"net": "ADC_IN", "members": ["sheet:ANALOG::U1.A1"], "scope": "project"})
        code, validation = validate(plan)
        self.assertEqual(code, 0, validation)
        compiled = {"nets": [
            {"name": "DATA0", "pins": [{"designator": "U1", "pin": "A1", "part_unique_id": r"\DIGITAL\FPGA"}]},
            {"name": "DATA1", "pins": [{"designator": "U1", "pin": "A2", "part_unique_id": r"\DIGITAL\FPGA"}]},
            {"name": "ADC_IN", "pins": [{"designator": "U1", "pin": "A1", "part_unique_id": r"\ANALOG-SYM\ADC"}]},
        ]}
        code, report = verify_compiled(plan, compiled)
        self.assertEqual(code, 0, report)
        self.assertEqual(report["actual_member_count"], 3)

    def test_nested_hierarchy_uses_full_native_sheet_symbol_path(self) -> None:
        plan = copy.deepcopy(self.plan)
        plan["children"].append({
            "id": "leaf", "page_key": "LEAF", "doc_name": "Leaf.SchDoc",
            "sheet": {"format": "A3", "orientation": "landscape"},
            "objects": [{"kind": "symbol", "id": "AMP", "lib_ref": "U-MPF100T-1FCG484E",
                         "designator": "U2", "at": {"x": 0, "y": 0}, "rotation": 0}],
        })
        plan["children"][0]["objects"].append({
            "kind": "sheet_symbol", "id": "LEAF-SYM", "at": {"x": 10000000, "y": 0},
            "size": {"w": 2000000, "h": 2000000}, "designator": "LEAF",
            "file_name": "Leaf.SchDoc", "child_sheet": "leaf", "entries": [],
        })
        plan["apply_order"] = ["LEAF", "DIGITAL", "TOP"]
        plan["bindings"]["prior_children"]["leaf"] = "new"
        plan["expected_netlist"].append({"net": "LEAF_SIG", "members": ["sheet:LEAF::U2.A1"], "scope": "project"})
        code, validation = validate(plan)
        self.assertEqual(code, 0, validation)
        compiled = {"nets": [
            {"name": "DATA0", "pins": [{"designator": "U1", "pin": "A1", "part_unique_id": r"\DIGITAL\FPGA"}]},
            {"name": "DATA1", "pins": [{"designator": "U1", "pin": "A2", "part_unique_id": r"\DIGITAL\FPGA"}]},
            {"name": "LEAF_SIG", "pins": [{"designator": "U2", "pin": "A1", "part_unique_id": r"\DIGITAL\LEAF-SYM\AMP"}]},
        ]}
        code, report = verify_compiled(plan, compiled)
        self.assertEqual(code, 0, report)
        compiled["nets"][2]["pins"][0]["part_unique_id"] = r"\LEAF-SYM\AMP"
        code, report = verify_compiled(plan, compiled)
        self.assertEqual(code, 3, report)
        self.assertEqual(report["unresolved_native_identity"][0]["reason"], "HIERARCHY_PATH_UNRESOLVED")

    def test_same_pin_listed_twice_under_one_net_is_one_membership(self) -> None:
        # Altium can list an unconnected child-sheet pin twice under the same net name.
        pin = {"designator": "U1", "pin": "A1", "part_unique_id": r"\DIGITAL\FPGA"}
        compiled = {"nets": [
            {"name": "DATA0", "pins": [pin, dict(pin)]},
            {"name": "DATA1", "pins": [{"designator": "U1", "pin": "A2", "part_unique_id": r"\DIGITAL\FPGA"}]},
        ]}
        code, report = verify_compiled(self.plan, compiled)
        self.assertEqual(code, 0, report)
        compiled["nets"].append({"name": "OTHER", "pins": [dict(pin), {"designator": "R9", "pin": "1", "part_unique_id": r"\DIGITAL\R9"}]})
        code, report = verify_compiled(self.plan, compiled)
        self.assertEqual(code, 3, report)
        self.assertIn("COMPILED_PIN_DUPLICATE", {row["reason"] for row in report["unresolved_native_identity"]})

    def test_unlisted_one_pin_auto_nets_are_reported_not_mismatched(self) -> None:
        compiled = {"nets": [
            {"name": "DATA0", "pins": [{"designator": "U1", "pin": "A1", "part_unique_id": r"\DIGITAL\FPGA"}]},
            {"name": "DATA1", "pins": [{"designator": "U1", "pin": "A2", "part_unique_id": r"\DIGITAL\FPGA"}]},
            {"name": "NetU1_A3", "pins": [{"designator": "U1", "pin": "A3", "part_unique_id": r"\DIGITAL\FPGA"}]},
        ]}
        code, report = verify_compiled(self.plan, compiled)
        self.assertEqual(code, 0, report)
        self.assertEqual(report["unlisted_single_pin_nets"], [{"member": "sheet:DIGITAL::U1.A3", "net": "NetU1_A3"}])
        # A listed pin that compiles alone on an auto net is still a mismatch.
        compiled["nets"][1]["name"] = "NetU1_A2"
        code, report = verify_compiled(self.plan, compiled)
        self.assertEqual(code, 3, report)
        self.assertEqual(report["missing_or_wrong"][0]["member"], "sheet:DIGITAL::U1.A2")

    def test_multi_part_pin_may_be_listed_without_the_part_suffix(self) -> None:
        compiled = {"nets": [
            {"name": "DATA0", "pins": [{"designator": "U1", "pin": "A1", "part_unique_id": r"\DIGITAL\FPGA"}]},
            {"name": "DATA1", "pins": [{"designator": "U1B", "logical_designator": "U1B", "pin": "A2", "part_unique_id": r"\DIGITAL\FPGA"}]},
        ]}
        code, report = verify_compiled(self.plan, compiled)   # the plan lists U1.A2
        self.assertEqual(code, 0, report)
        plan = copy.deepcopy(self.plan)
        next(net for net in plan["expected_netlist"] if net["net"] == "DATA1")["members"].append("sheet:DIGITAL::U1B.A2")
        code, report = verify_compiled(plan, compiled)   # both forms listed: the bare one stays unmatched
        self.assertEqual(code, 3, report)
        self.assertEqual([row["member"] for row in report["missing_or_wrong"]], ["sheet:DIGITAL::U1.A2"])


if __name__ == "__main__":
    unittest.main()
