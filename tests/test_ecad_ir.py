import json
from pathlib import Path
import tempfile
import unittest

from etch_for_altium.ecad_ir import (_shape_bbox, canonical_document, content_hash, dump, load,
                                       migrate, semantic_diff, to_pad_transaction, to_transaction,
                                       validate)


ROOT = Path(__file__).resolve().parents[1]
FIXTURES = ROOT / "fixtures" / "footprint-ir"


class EcadIrTests(unittest.TestCase):
    def test_all_golden_footprints_validate(self):
        expected = {"chip-0201.json": 2, "qfn68-ep.json": 69, "wlcsp20.json": 20,
                    "fcbga1088.json": 1088, "radial-cap.json": 2,
                    "usb-c-24.json": 28, "df40-100.json": 100}
        for name, pads in expected.items():
            with self.subTest(name=name):
                result = validate(load(FIXTURES / name), asset_root=FIXTURES)
                self.assertTrue(result["valid"], result["issues"])
                self.assertEqual(result["pad_count"], pads)

    def test_canonical_hash_is_independent_of_key_and_collection_order(self):
        document = load(FIXTURES / "chip-0201.json")
        reordered = {key: document[key] for key in reversed(document)}
        reordered["primitives"] = list(reversed(reordered["primitives"]))
        self.assertEqual(content_hash(document), content_hash(reordered))
        self.assertEqual(canonical_document(document), canonical_document(reordered))

    def test_tampered_hash_and_missing_asset_fail_closed(self):
        document = load(FIXTURES / "chip-0201.json")
        document["content_hash"] = "sha256:" + "0" * 64
        with tempfile.TemporaryDirectory() as td:
            result = validate(document, asset_root=td)
        codes = {item["code"] for item in result["issues"]}
        self.assertIn("content-hash", codes)
        self.assertIn("asset-missing", codes)
        self.assertFalse(result["valid"])

    def test_semantic_diff_reports_primitive_identity(self):
        before = load(FIXTURES / "chip-0201.json")
        after = json.loads(json.dumps(before)); after.pop("content_hash", None)
        changed = next(item for item in after["primitives"] if item["id"] == "pad-1")
        changed["at_nm"][0] += 10_000
        result = semantic_diff(before, after)
        self.assertTrue(result["changed"])
        self.assertEqual(result["collections"]["primitives"]["changed"][0]["id"], "pad-1")

    def test_migration_and_atomic_dump(self):
        source = load(FIXTURES / "chip-0201.json")
        source["version"] = "0.0.1"; source["units"] = "nanometer"
        source["primitives"][0]["rotation_deg"] = 90
        source["primitives"][0].pop("rotation_udeg", None)
        migrated, changes = migrate(source)
        self.assertIn("units nanometer -> nm", changes)
        self.assertEqual(migrated["primitives"][0]["rotation_udeg"], 90_000_000)
        with tempfile.TemporaryDirectory() as td:
            target = Path(td) / "canonical.json"; dump(target, migrated)
            self.assertTrue(validate(load(target))["valid"])

    def test_migration_from_0_1_preserves_geometry_and_drops_stale_hash(self):
        source = load(FIXTURES / "chip-0201.json")
        source["version"] = "0.1.0"
        migrated, changes = migrate(source)
        self.assertEqual(migrated["version"], "0.2.0")
        self.assertNotIn("content_hash", migrated)
        self.assertIn("version 0.1.0 -> 0.2.0 (native-property envelope and fill support)", changes)
        self.assertTrue(validate(migrated)["valid"])

    def test_transaction_projection_preserves_pad_geometry(self):
        spec = to_pad_transaction(load(FIXTURES / "chip-0201.json"))
        footprint = spec["footprints"][0]
        self.assertEqual(spec["unit"], "nm")
        self.assertEqual(footprint["name"], "C-0201-IR-GOLDEN")
        self.assertEqual([pad["designator"] for pad in footprint["pads"]], ["1", "2"])
        self.assertTrue(all(pad["shape"] == "rectangular" for pad in footprint["pads"]))

    def test_pad_rotation_is_exact_in_ir_projection_and_semantic_diff(self):
        document = load(FIXTURES / "chip-0201.json")
        document.pop("content_hash", None)
        next(item for item in document["primitives"] if item["id"] == "pad-1")[
            "rotation_udeg"] = 12_345_678
        projected = next(item for item in to_pad_transaction(document)["footprints"][0]["pads"]
                         if item["designator"] == "1")
        self.assertEqual(projected["rotation_udeg"], 12_345_678)
        result = semantic_diff(load(FIXTURES / "chip-0201.json"), document)
        self.assertTrue(result["changed"])
        self.assertEqual(result["collections"]["primitives"]["changed"][0]["id"], "pad-1")

    def test_arbitrary_pad_rotation_expands_validation_bounds(self):
        shape = {"kind": "rect", "size_nm": [300_000, 100_000]}
        self.assertEqual(_shape_bbox(shape, [0, 0], 0),
                         (-150_000, -50_000, 150_000, 50_000))
        self.assertEqual(_shape_bbox(shape, [0, 0], 90_000_000),
                         (-50_000, -150_000, 50_000, 150_000))
        rotated = _shape_bbox(shape, [0, 0], 45_000_000)
        self.assertGreater(rotated[3], 141_000)
        self.assertLess(rotated[1], -141_000)

    def test_altium_property_envelope_is_hashed_and_writer_fails_closed(self):
        document = load(FIXTURES / "chip-0201.json")
        document.pop("content_hash", None)
        document["primitives"][0]["altium"] = {
            "object_kind": "IPCB_Pad", "minimum_version": "26",
            "round_trip_required": True,
            "properties": {"JumperID": 0, "Tenting": {"top": True, "bottom": False}},
        }
        self.assertTrue(validate(document)["valid"])
        self.assertNotEqual(content_hash(document), content_hash(load(FIXTURES / "chip-0201.json")))
        with self.assertRaisesRegex(ValueError, "no verified generic property setter"):
            to_transaction(document)

    def test_altium_property_envelope_rejects_floating_point(self):
        document = load(FIXTURES / "chip-0201.json")
        document.pop("content_hash", None)
        document["primitives"][0]["altium"] = {
            "object_kind": "IPCB_Pad", "properties": {"Opacity": 0.5}}
        result = validate(document)
        self.assertFalse(result["valid"])
        self.assertIn("altium-property-value", {item["code"] for item in result["issues"]})

    def test_fill_and_region_holes_are_first_class_primitives(self):
        document = load(FIXTURES / "chip-0201.json")
        document.pop("content_hash", None)
        document["primitives"].extend([
            {"id": "assembly-fill", "type": "fill", "corner1_nm": [-100_000, -100_000],
             "corner2_nm": [100_000, 100_000], "rotation_udeg": 45_000_000,
             "layer": "assembly.top"},
            {"id": "paste-window", "type": "region",
             "vertices_nm": [[-200_000, -200_000], [200_000, -200_000],
                              [200_000, 200_000], [-200_000, 200_000]],
             "holes_nm": [[[-50_000, -50_000], [50_000, -50_000], [0, 50_000]]],
             "layer": "paste.top"},
        ])
        self.assertTrue(validate(document)["valid"])


if __name__ == "__main__":
    unittest.main()
