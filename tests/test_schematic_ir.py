from __future__ import annotations

from copy import deepcopy
import json
from pathlib import Path
import unittest

from etch_for_altium.schematic_ir import (SCHEMATIC_RESOURCE_TYPES,
    canonical_schematic, connectivity_contract, validate_schematic, verify_connectivity)


FIXTURE = Path(__file__).parents[1] / "fixtures" / "schematic-ir" / "complete.json"


class SchematicIrTests(unittest.TestCase):
    def test_complete_fixture_covers_connectivity_hierarchy_and_graphics(self):
        document = json.loads(FIXTURE.read_text())
        result = validate_schematic(document)
        self.assertTrue(result["valid"], result["errors"])
        self.assertTrue({"component", "wire", "sheet-symbol", "bus", "harness",
                         "text", "image", "compile-mask"}.issubset(result["resource_types"]))
        canonical = canonical_schematic(document)
        self.assertTrue(canonical["content_hash"].startswith("sha256:"))

    def test_wire_vertices_are_first_class_and_manual_resources_can_be_observed(self):
        document = json.loads(FIXTURE.read_text())
        wire = next(item for item in document["resources"] if item["type"] == "wire")
        self.assertEqual(wire["properties"]["vertices_nm"], [[0, 0], [2_540_000, 0], [2_540_000, 2_540_000]])
        self.assertEqual(wire["ownership"]["mode"], "managed")
        wire["properties"]["vertices_nm"] = [[0, 0]]
        self.assertFalse(validate_schematic(document)["valid"])

    def test_every_declared_resource_family_is_known_and_stable_ids_are_required(self):
        self.assertGreaterEqual(len(SCHEMATIC_RESOURCE_TYPES), 40)
        document = json.loads(FIXTURE.read_text()); del document["resources"][0]["properties"]["stable_id"]
        self.assertFalse(validate_schematic(document)["valid"])

    def test_connectivity_contract_is_stable_and_detects_routing_change(self):
        document = json.loads(FIXTURE.read_text())
        contract = connectivity_contract(document)
        self.assertEqual(len(contract["nets"]), 3)
        self.assertTrue(verify_connectivity(document, contract)["passed"])
        label = next(item for item in document["resources"] if item["type"] == "net-label")
        label["properties"]["connects"] = []
        wire = next(item for item in document["resources"] if item["type"] == "wire")
        wire["properties"]["connects"].remove("label.vin")
        self.assertFalse(verify_connectivity(document, contract)["passed"])


if __name__ == "__main__": unittest.main()
