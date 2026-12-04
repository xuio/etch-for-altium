from __future__ import annotations

from copy import deepcopy
import json
from pathlib import Path
import unittest
import tempfile
import shutil

from etch_for_altium.desired_state import plan
from etch_for_altium.multiboard_ir import (CAPABILITIES, RESOURCE_TYPES,
    canonical_multiboard, connectivity_contract, validate_bundle, validate_multiboard,
    verify_connectivity)


FIXTURE = Path(__file__).parents[1] / "fixtures" / "multiboard-ir" / "two-board-harness.json"


class MultiBoardIrTests(unittest.TestCase):
    def document(self): return json.loads(FIXTURE.read_text())

    def test_fixture_models_two_boards_connectors_harness_and_direct_port(self):
        document = self.document(); result = validate_multiboard(document)
        self.assertTrue(result["valid"], result["errors"])
        self.assertEqual((result["board_count"], result["connector_count"], result["harness_count"]), (2, 2, 1))
        canonical = canonical_multiboard(document)
        self.assertTrue(canonical["content_hash"].startswith("sha256:"))
        self.assertTrue({"board-module", "connector-pin", "harness-contact", "conductor"}.issubset(RESOURCE_TYPES))
        bundled = validate_bundle(document, FIXTURE.parent)
        self.assertTrue(bundled["valid"], bundled["errors"])
        self.assertEqual(len(bundled["contracts"]), 2)

    def test_child_contract_hash_and_endpoint_are_gated(self):
        document = self.document()
        board = next(item for item in document["resources"] if item["address"] == "board.main")
        board["properties"]["connectivity_contract_sha256"] = "sha256:" + "f" * 64
        pin = next(item for item in document["resources"] if item["address"] == "connector.main.j10.pin.1")
        pin["properties"]["schematic_endpoint"] = "component.J10.pin.999"
        codes = {item["code"] for item in validate_bundle(document, FIXTURE.parent)["errors"]}
        self.assertIn("contract-hash", codes)
        self.assertIn("unknown-child-schematic-endpoint", codes)

    def test_missing_or_changed_child_project_is_gated(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary); shutil.copytree(FIXTURE.parent, root, dirs_exist_ok=True)
            document = self.document(); board = next(item for item in document["resources"]
                                                      if item["address"] == "board.main")
            project = root / board["properties"]["project_ref"]
            project.unlink()
            codes = {item["code"] for item in validate_bundle(document, root)["errors"]}
            self.assertIn("missing-project", codes)

    def test_child_contract_internal_content_hash_is_gated(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary); shutil.copytree(FIXTURE.parent / "boards", root / "boards")
            document = self.document()
            main_path = root / "boards" / "main.connectivity.json"
            contract = json.loads(main_path.read_text()); contract["nets"][0]["names"] = ["TAMPERED"]
            main_path.write_text(json.dumps(contract))
            import hashlib
            board = next(item for item in document["resources"] if item["address"] == "board.main")
            board["properties"]["connectivity_contract_sha256"] = "sha256:" + hashlib.sha256(main_path.read_bytes()).hexdigest()
            codes = {item["code"] for item in validate_bundle(document, root)["errors"]}
            self.assertIn("child-contract-content-hash", codes)

    def test_contract_traces_through_mating_contacts_and_conductors(self):
        contract = connectivity_contract(self.document())
        self.assertEqual(len(contract["circuits"]), 3)
        self.assertEqual(len(contract["mates"]), 2)
        audio = [item for item in contract["circuits"] if "AUDIO_P" in item["names"]][0]
        self.assertEqual(audio["board_endpoints"], ["connector.front.j1.pin.1", "connector.main.j10.pin.1"])
        self.assertEqual(len(audio["members"]), 5)
        self.assertEqual(contract["mates"][0]["pin_map"][0]["contact"], "1")
        self.assertTrue(verify_connectivity(self.document(), contract)["passed"])

    def test_changed_pin_mapping_fails_contract(self):
        document = self.document(); contract = connectivity_contract(document)
        contact = next(item for item in document["resources"]
                       if item["address"] == "harness.audio.end.front.contact.1")
        contact["properties"]["mate_pin"] = "connector.front.j1.pin.2"
        self.assertFalse(validate_multiboard(document)["valid"])
        # A valid but swapped complete mapping also changes the reviewed contract.
        other = next(item for item in document["resources"]
                     if item["address"] == "harness.audio.end.front.contact.2")
        other["properties"]["mate_pin"] = "connector.front.j1.pin.1"
        pin1 = next(item for item in document["resources"] if item["address"] == "connector.front.j1.pin.1")
        pin2 = next(item for item in document["resources"] if item["address"] == "connector.front.j1.pin.2")
        pin1["properties"]["signal"], pin2["properties"]["signal"] = \
            pin2["properties"]["signal"], pin1["properties"]["signal"]
        self.assertTrue(validate_multiboard(document)["valid"])
        self.assertFalse(verify_connectivity(document, contract)["passed"])

    def test_incompatible_mate_and_contact_fanout_fail(self):
        document = self.document()
        end = next(item for item in document["resources"] if item["type"] == "harness-end")
        end["properties"]["gender"] = "male"
        conductor = next(item for item in document["resources"] if item["address"] == "harness.audio.conductor.p")
        duplicate = deepcopy(conductor); duplicate["address"] = "harness.audio.conductor.p2"
        duplicate["properties"]["stable_id"] = "conductor:audio:p2"
        document["resources"].append(duplicate)
        codes = {item["code"] for item in validate_multiboard(document)["errors"]}
        self.assertIn("incompatible-mate-gender", codes)
        self.assertIn("contact-conductor-count", codes)

    def test_conductors_and_bundles_cannot_cross_harness_ownership(self):
        document = self.document()
        second = deepcopy(next(item for item in document["resources"]
                               if item["address"] == "harness.audio"))
        second["address"] = "harness.spare"
        second["properties"] = {"stable_id": "harness:spare", "designator": "W2",
                                "part_number": "HAR-SPARE-001"}
        document["resources"].append(second)
        conductor = next(item for item in document["resources"]
                         if item["address"] == "harness.audio.conductor.p")
        conductor["parent"] = "harness.spare"
        codes = {item["code"] for item in validate_multiboard(document)["errors"]}
        self.assertIn("cross-harness-endpoint", codes)
        self.assertIn("cross-harness-members", codes)

    def test_mutation_is_planned_but_native_apply_is_capability_blocked(self):
        observed = canonical_multiboard(self.document()); desired = deepcopy(observed)
        desired["resources"] = [item for item in desired["resources"] if item["address"] != "harness.audio.bundle"]
        desired.pop("content_hash", None); desired = canonical_multiboard(desired)
        result = plan(desired, observed, capabilities=CAPABILITIES)
        bundle = next(item for item in result["operations"] if item["address"] == "harness.audio.bundle")
        self.assertEqual(bundle["action"], "preserve")
        new = deepcopy(desired["resources"][0]); new["address"] = "assembly.spare"
        new["properties"] = {"stable_id": "assy:spare", "name": "Spare"}
        desired["resources"].append(new); desired.pop("content_hash", None)
        desired = canonical_multiboard(desired)
        blocked = plan(desired, observed, capabilities=CAPABILITIES)
        create = next(item for item in blocked["operations"] if item["address"] == "assembly.spare")
        self.assertEqual((create["action"], create["intended_action"]), ("blocked", "create"))


if __name__ == "__main__": unittest.main()
