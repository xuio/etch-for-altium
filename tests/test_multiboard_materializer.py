from __future__ import annotations

from copy import deepcopy
import json
from pathlib import Path
import tempfile
import unittest

from etch_for_altium.multiboard_materializer import materialize, write_materialization
from etch_for_altium.schematic_ir import validate_schematic


FIXTURE = Path(__file__).parents[1] / "fixtures" / "multiboard-ir" / "two-board-harness.json"


class MultiBoardMaterializerTests(unittest.TestCase):
    def document(self): return json.loads(FIXTURE.read_text())

    def test_materializes_board_overlays_assembly_and_physical_harness(self):
        result = materialize(self.document())
        self.assertEqual(set(result["board_overlays"]), {"board.main", "board.front"})
        self.assertTrue(validate_schematic(result["assembly"])["valid"])
        types = {item["type"] for item in result["assembly"]["resources"]}
        self.assertTrue({"sheet-symbol", "sheet-entry", "harness-connector",
                         "harness-entry", "harness", "wire"}.issubset(types))
        for overlay in result["board_overlays"].values():
            self.assertTrue(validate_schematic(overlay)["valid"])
            self.assertTrue({"component", "pin", "port"}.issubset(
                {item["type"] for item in overlay["resources"]}))

    def test_manual_geometry_and_observed_annotations_survive_rematerialization(self):
        first = materialize(self.document())["assembly"]; prior = deepcopy(first)
        sheet = next(item for item in prior["resources"] if item["type"] == "sheet-symbol")
        sheet["properties"]["at_nm"] = [123, 456]
        prior["resources"].append({"address": "text.manual-note", "type": "text",
            "properties": {"stable_id": "manual:note", "text": "Keep", "at_nm": [0, 0],
                           "style": {}}, "ownership": {"mode": "observe"},
            "lifecycle": {"prevent_destroy": True, "ignore_changes": []}})
        prior.pop("content_hash", None)
        second = materialize(self.document(), prior_assembly=prior)["assembly"]
        restored = next(item for item in second["resources"] if item["address"] == sheet["address"])
        self.assertEqual(restored["properties"]["at_nm"], [123, 456])
        self.assertIn("text.manual-note", {item["address"] for item in second["resources"]})

    def test_artifacts_include_machine_and_human_harness_pinmaps(self):
        with tempfile.TemporaryDirectory() as temporary:
            result = write_materialization(document=self.document(), artifact_root=Path(temporary))
            self.assertEqual(result["harness_rows"], 2)
            self.assertIn("AUDIO_P", (Path(temporary) / "harness-pinmap.csv").read_text())

    def test_invalid_prior_assembly_is_rejected(self):
        with tempfile.TemporaryDirectory() as temporary:
            with self.assertRaisesRegex(ValueError, "invalid prior assembly"):
                write_materialization(document=self.document(), artifact_root=Path(temporary),
                                      prior_assembly={"resources": []})


if __name__ == "__main__": unittest.main()
