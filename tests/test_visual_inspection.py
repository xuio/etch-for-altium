import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from PIL import Image, ImageDraw

from etch_for_altium.visual_inspection import (
    build_agent_review_queue, build_review_bundle, compare_review_bundles, create_tiles,
    diagnostic_focus_targets, record_change_review, record_review,
    verify_change_review, verify_review_receipt,
)


class VisualInspectionTests(unittest.TestCase):
    def _image(self, path: Path, offset: int = 0) -> None:
        image = Image.new("RGB", (400, 240), "white")
        ImageDraw.Draw(image).rectangle((80 + offset, 60, 320 + offset, 180), outline="black", width=5)
        image.save(path)

    def _bundle(self, root: Path, offset: int = 0) -> Path:
        root.mkdir(parents=True)
        capture = root / "native.png"
        self._image(capture, offset)
        native = {"source": {"path": r"C:\x.PcbLib", "sha256": "a" * 64},
                  "render": {"selected_unique_ids": ["ABC"]}}
        native_artifact = root / "native-manifest.json"
        native_artifact.write_text(json.dumps(native))
        semantic = {"inspection_complete": True, "components": [{
            "name": "U-DEMO", "primitives": [
                {"common": {"unique_id": "P1"}, "specific": {
                    "kind": "pin", "name": "VCC", "designator": "1", "length_mil": 200}}
            ]}]}
        build_review_bundle(native, semantic, [capture], root, make_tiles=True,
                            native_manifest_artifact=native_artifact)
        return root / "visual-review-bundle.json"

    def test_native_mapping_error_falls_back_to_target_scoped(self):
        with TemporaryDirectory() as temporary:
            root = Path(temporary)
            capture = root / "native.png"
            self._image(capture)
            native = {"source": {"path": r"C:\\x.PcbDoc", "sha256": "a" * 64},
                      "render": {"selected_unique_ids": ["ABC"],
                                 "pixel_mapping": {"error": "PIXEL_MAPPING_NOT_AFFINE", "message": "x"}}}
            semantic = {"inspection_complete": True, "components": []}
            build_review_bundle(native, semantic, [capture], root, make_tiles=False)
            bundle = json.loads((root / "visual-review-bundle.json").read_text())
            mapping = bundle["captures"][0]["pixel_mapping"]
            self.assertEqual(mapping["mode"], "target-scoped")
            self.assertEqual(mapping["native_unique_ids"], ["ABC"])
            self.assertEqual(mapping["native_mapping_error"]["error"], "PIXEL_MAPPING_NOT_AFFINE")

    def test_tiles_are_lossless_derived_evidence(self):
        with TemporaryDirectory() as temporary:
            root = Path(temporary)
            source = root / "source.png"
            self._image(source)
            tiles = create_tiles(source, root / "tiles")
            self.assertEqual(len(tiles), 4)
            self.assertTrue(all(item["derived_from"] == source.name for item in tiles))
            self.assertTrue(all(Path(item["path"]).exists() for item in tiles))

    def test_review_receipt_is_hash_bound_and_waivers_need_reasons(self):
        with TemporaryDirectory() as temporary:
            root = Path(temporary)
            bundle = self._bundle(root / "bundle")
            receipt = root / "receipt.json"
            record_review(bundle, receipt, reviewer="agent:test", decision="pass")
            verified = verify_review_receipt(bundle, receipt)
            self.assertTrue(verified["valid"])
            self.assertTrue(verified["production_passed"])
            data = json.loads(bundle.read_text())
            data["review"] = {"status": "changed"}
            bundle.write_text(json.dumps(data))
            self.assertFalse(verify_review_receipt(bundle, receipt)["valid"])
            with self.assertRaises(ValueError):
                record_review(bundle, receipt, reviewer="agent:test", decision="pass",
                              waivers=[{"finding_code": "x"}])

    def test_before_after_comparison_detects_changed_native_capture(self):
        with TemporaryDirectory() as temporary:
            root = Path(temporary)
            before = self._bundle(root / "before", 0)
            after = self._bundle(root / "after", 15)
            comparison = compare_review_bundles(before, after)
            self.assertEqual(comparison["changed_capture_count"], 1)

    def test_diagnostics_cross_probe_only_exact_native_identities(self):
        targets = diagnostic_focus_targets({"diagnostics": [
            {"id": "D1", "document_path": r"C:\x.PcbDoc", "unique_id": "ABC", "message": "clearance"},
            {"id": "D2", "document_path": r"C:\x.PcbDoc", "message": "no object identity"},
        ]})
        self.assertEqual([item["diagnostic_id"] for item in targets], ["D1"])
        self.assertEqual(targets[0]["selected_unique_ids"], ["ABC"])

    def test_native_resolver_candidates_feed_review_queue_and_waivers_are_reasoned(self):
        diagnostics = {"diagnostics": [{"diagnostic_id": "D1", "severity": "error",
            "text": "Duplicate", "document_path": r"C:\x.SchDoc", "resolution_status": "ambiguous",
            "candidates": [{"unique_id": "A"}, {"unique_id": "B"}]}]}
        targets = diagnostic_focus_targets(diagnostics)
        self.assertEqual(targets[0]["selected_unique_ids"], ["A", "B"])
        with TemporaryDirectory() as temporary:
            root = Path(temporary)
            queue = build_agent_review_queue(diagnostics=diagnostics, output=root,
                waivers=[{"diagnostic_id": "D1", "reason": "reviewed duplicate fixture",
                          "reviewer": "agent:test"}], semantic_diff={"changed": False})
            self.assertEqual(queue["summary"]["waived"], 1)
            self.assertTrue(queue["production_passed"])
            self.assertEqual(queue["version"], "2.0.0")
            self.assertTrue((root / "agent-review-queue.json").exists())
            with self.assertRaises(ValueError):
                build_agent_review_queue(diagnostics=diagnostics, output=root,
                    waivers=[{"diagnostic_id": "D1", "reason": "", "reviewer": "agent:test"}])

    def test_review_queue_accepts_design_bom_eco_and_multiboard_evidence(self):
        with TemporaryDirectory() as temporary:
            queue = build_agent_review_queue(diagnostics={"diagnostics": []},
                output=Path(temporary),
                design_state_diff={"changes": [{"kind": "changed", "path": "/rules"}]},
                bom_diff={"changes": [{"kind": "changed", "designator": "R1"}]},
                eco_description={"differences": [{"difference_id": "eco-1", "kind": "AddNet"}]},
                multiboard_validation={"findings": [{"collision_id": "collision-1",
                                                     "disposition": "unwaived"}]})
            self.assertEqual(queue["summary"]["total"], 4)
            self.assertFalse(queue["production_passed"])
            self.assertEqual({item["family"] for item in queue["items"]},
                             {"design_state_diff", "bom_diff", "eco_description",
                              "multiboard_validation"})

    def test_change_receipt_binds_before_after_and_comparison(self):
        with TemporaryDirectory() as temporary:
            root = Path(temporary); before = self._bundle(root / "before", 0); after = self._bundle(root / "after", 15)
            comparison = root / "comparison.json"
            comparison.write_text(json.dumps(compare_review_bundles(before, after)))
            receipt = root / "change-receipt.json"
            record_change_review(before, after, comparison, receipt,
                                 reviewer="agent:test", decision="pass")
            self.assertTrue(verify_change_review(before, after, comparison, receipt)["production_passed"])
            comparison.write_text("{}")
            self.assertFalse(verify_change_review(before, after, comparison, receipt)["valid"])


if __name__ == "__main__":
    unittest.main()
