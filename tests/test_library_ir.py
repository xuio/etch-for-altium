import json
from pathlib import Path
import unittest

from etch_for_altium.library_ir import (canonical_document, content_hash, load,
                                           semantic_diff, validate)
from etch_for_altium.release_manifest import plan_release


ROOT = Path(__file__).resolve().parents[1]
BUNDLE = ROOT / "fixtures"
LIBRARY = BUNDLE / "library-ir"


class LibraryIrTests(unittest.TestCase):
    def test_all_golden_symbols_components_and_release_validate(self):
        paths = sorted((LIBRARY / "symbols").glob("*.json"))
        paths += sorted((LIBRARY / "components").glob("*.json"))
        paths.append(LIBRARY / "release.json")
        self.assertEqual(len(paths), 15)
        for path in paths:
            with self.subTest(path=path.name):
                report = validate(load(path), root=BUNDLE)
                self.assertTrue(report["valid"], report["issues"])

    def test_canonical_hash_preserves_nested_reference_hashes_and_sorts_ids(self):
        document = load(LIBRARY / "symbols" / "u-ddr-golden.json")
        reordered = {key: document[key] for key in reversed(document)}
        reordered["pins"] = list(reversed(document["pins"]))
        self.assertEqual(content_hash(document), content_hash(reordered))
        component = canonical_document(load(LIBRARY / "components" / "r-golden.json"))
        self.assertTrue(component["symbol"]["content_hash"].startswith("sha256:"))

    def test_style_rules_fail_closed(self):
        source = load(LIBRARY / "symbols" / "u-qfn-golden.json")
        cases = {
            "uppercase-pin-name": lambda value: value["pins"][1].update(name="lower"),
            "body-style": lambda value: value["graphics"][0].update(line_width="large"),
            "dap-position": lambda value: next(pin for pin in value["pins"] if pin["name"] == "DAP").update(side="right"),
            "symbol-suffix": lambda value: value.update(name="BAD-Symbol-1"),
            "dense-pin-exception": lambda value: value["pins"][0].update(length_mil=300),
        }
        for code, mutation in cases.items():
            value = json.loads(json.dumps(source)); value.pop("content_hash", None); mutation(value)
            result = validate(value)
            self.assertIn(code, {item["code"] for item in result["issues"]}, code)
            self.assertFalse(result["valid"], code)

    def test_interface_and_ddr_rules_are_machine_checked(self):
        source = load(LIBRARY / "symbols" / "u-ddr-golden.json")
        split = json.loads(json.dumps(source)); split.pop("content_hash", None)
        split["pins"][0]["part_id"] = 2
        self.assertIn("interface-atomicity", {item["code"] for item in validate(split)["issues"]})
        order = json.loads(json.dumps(source)); order.pop("content_hash", None)
        target = next(pin for pin in order["pins"] if pin["name"] == "DQ0")
        target["at_mil"][1] = 700
        codes = {item["code"] for item in validate(order)["issues"]}
        self.assertIn("ddr-order", codes)

    def test_component_sourcing_and_hashes_gate(self):
        component = load(LIBRARY / "components" / "r-golden.json")
        component.pop("content_hash", None); component["sourcing"][0]["status"] = "unknown"
        self.assertIn("jlc-sourcing", {item["code"] for item in validate(component, root=BUNDLE)["issues"]})

    def test_semantic_diff_uses_pin_identity(self):
        before = load(LIBRARY / "symbols" / "u-converter-golden.json")
        after = json.loads(json.dumps(before)); after.pop("content_hash", None)
        next(pin for pin in after["pins"] if pin["id"] == "fb")["at_mil"][1] -= 100
        result = semantic_diff(before, after)
        self.assertTrue(result["changed"])
        self.assertEqual(result["collections"]["pins"]["changed"][0]["id"], "fb")

    def test_release_plan_is_deterministic_and_blocks_direct_writer(self):
        result = plan_release(LIBRARY / "release.json", BUNDLE)
        self.assertEqual(len(result["components"]), 7)
        self.assertFalse(result["direct_native_writer_allowed"])
        self.assertEqual(result["outputs"]["intlib"], "golden.IntLib")


if __name__ == "__main__": unittest.main()
