from __future__ import annotations

import io
import json
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from tempfile import TemporaryDirectory

from etch_for_altium.etch_cli import main
from etch_for_altium.library_state import content_hash
from etch_for_altium.schematic_state import CHECK_SCHEMA, INDEX_SCHEMA
from etch_for_altium.schematic_surfaces import (
    DEFAULT_DIGEST_BUDGET,
    DigestBudgetError,
    digest,
    query,
    render_debug_skeleton,
)
from tests.test_schematic_state import _bundle


def _index(bundle: dict, bundle_path: str = "sheet-01.observed.json") -> dict:
    document = {
        "schema": INDEX_SCHEMA,
        "version": "1.0.0",
        "project_name": "validation",
        "native_sha256": "abc",
        "sheets": [{
            "name": bundle["sheet_name"],
            "path": "sheet-01.SchDoc",
            "bundle_path": bundle_path,
            "bundle_hash": bundle["content_hash"],
            "native_sha256": "abc",
            "complete": True,
            "resource_count": len(bundle["resources"]),
            "capture_hash": "sha256:" + "a" * 64,
            "capture_format": "png",
        }],
    }
    document["content_hash"] = content_hash(document)
    return document


def _contract(index: dict) -> dict:
    document = {
        "schema": "org.etch.compiled-contract",
        "version": "1.0.0",
        "project_native_sha256": "abc",
        "index_hash": index["content_hash"],
        "connectivity": {
            "nets": [{
                "name": "VCC",
                "full_name": "VCC",
                "port_count": 2,
                "sheet_entry_count": 1,
                "pins": [
                    {"designator": "U1", "pin": "1", "pin_name": "POS", "sheet": "sheet-01"},
                    {"designator": "U1", "pin": "2", "pin_name": "NEG", "sheet": "sheet-01"},
                ],
            }],
        },
        "authority": "test",
    }
    document["content_hash"] = content_hash(document)
    return document


def _report(index: dict, bundles: list[dict], contract: dict) -> dict:
    document = {
        "schema": CHECK_SCHEMA,
        "version": "1.0.0",
        "project_native_sha256": "abc",
        "index_hash": index["content_hash"],
        "bundle_hashes": [bundle["content_hash"] for bundle in bundles],
        "compiled_contract_hash": contract["content_hash"],
        "native_message_count": 0,
        "addressed": 0,
        "unresolved": 0,
        "ambiguous": 0,
        "requires_attention": False,
        "rows": [],
    }
    document["content_hash"] = content_hash(document)
    return document


class SchematicSurfaceTests(unittest.TestCase):
    def setUp(self) -> None:
        self.bundle = _bundle([
            {
                "address": "schematic/sheet-01/component/u1",
                "name": "u1",
                "kind": "component",
                "ownership": "observe",
                "spec": {"kind": "component", "unique_id": "U1ID", "designator": "U1",
                         "x_internal": 100000, "y_internal": 200000, "color": 255},
            },
            {
                "address": "schematic/sheet-01/wire/w1",
                "name": "w1",
                "kind": "wire",
                "ownership": "observe",
                "spec": {"kind": "wire", "vertices": [{"X": 0, "Y": 0}, {"X": 100000, "Y": 0}], "color": 255},
            },
            {
                "address": "schematic/sheet-01/port/p1",
                "name": "p1",
                "kind": "port",
                "ownership": "observe",
                "spec": {"kind": "port", "name": "AUDIO_IN", "x_internal": 0, "y_internal": 0},
            },
            {
                "address": "schematic/sheet-01/pin/pos",
                "name": "pos",
                "kind": "pin",
                "ownership": "observe",
                "spec": {"kind": "pin", "designator": "1", "name": "POS"},
            },
            {
                "address": "schematic/sheet-01/pin/other",
                "name": "other",
                "kind": "pin",
                "ownership": "observe",
                "spec": {"kind": "pin", "designator": "1", "name": "1"},
            },
        ])
        self.index = _index(self.bundle)
        self.contract = _contract(self.index)
        self.report = _report(self.index, [self.bundle], self.contract)

    def test_debug_skeleton_is_not_a_shipping_surface(self):
        first = render_debug_skeleton(self.bundle)
        second = render_debug_skeleton(self.bundle)
        self.assertEqual(first, second)
        self.assertTrue(first.startswith("<svg "))
        self.assertIn('data-kind="wire"', first)
        self.assertIn("AUDIO_IN", first)
        digest_value = digest(self.index, [self.bundle], self.report, self.contract)
        self.assertNotIn("svg_hashes", digest_value)
        self.assertIn("capture_hashes", digest_value)

    def test_default_digest_is_tiered_and_always_fits(self):
        extras = []
        for index in range(400):
            extras.append({
                "address": f"schematic/sheet-01/component/u{index}",
                "name": f"u{index}",
                "kind": "component",
                "ownership": "observe",
                "spec": {"kind": "component", "designator": f"U{index}", "unique_id": f"UID{index}"},
            })
        fat = json.loads(json.dumps(self.bundle))
        fat["resources"].extend(extras)
        fat.pop("content_hash")
        fat["content_hash"] = content_hash(fat)
        index = _index(fat)
        contract = _contract(index)
        report = _report(index, [fat], contract)
        with TemporaryDirectory() as folder:
            value = digest(index, [fat], report, contract, artifact_dir=folder)
        self.assertLessEqual(len(json.dumps(value, separators=(",", ":")).encode("utf-8")), DEFAULT_DIGEST_BUDGET)
        self.assertEqual(value["version"], "2.0.0")
        self.assertGreaterEqual(value["counts"]["designators"], 400)
        self.assertNotIn("designators", value)
        self.assertEqual(value["spilled"][0]["name"], "designators")
        self.assertEqual(value["sheets"][0]["capture_hash"], "sha256:" + "a" * 64)
        self.assertEqual(value["capture_hashes"]["sheet-01"], "sha256:" + "a" * 64)
        with self.assertRaises(DigestBudgetError):
            digest(index, [fat], report, contract, budget_bytes=80)

    def test_queries_fail_closed_on_ambiguous_designators(self):
        nets = query("net-of", index=self.index, bundles=[self.bundle], report=self.report,
                     contract=self.contract, name="VCC")
        self.assertEqual(nets["answer"]["net"], "VCC")
        pins = query("pins-of", index=self.index, bundles=[self.bundle], report=self.report,
                     contract=self.contract, name="U1")
        self.assertEqual(len(pins["answer"]["compiled_pins"]), 2)
        self.assertEqual(pins["answer"]["mirror_join"], "compiled pin number+name uniqueness; owner UniqueID absent")
        self.assertEqual([row["name"] for row in pins["answer"]["mirror_pins"]], ["POS"])
        self.assertEqual(pins["answer"]["unresolved_mirror_pins"],
                         [{"pin": "2", "name": "NEG", "matches": 0}])
        owned = json.loads(json.dumps(self.bundle))
        for resource in owned["resources"]:
            if resource["kind"] == "pin" and (resource.get("spec") or {}).get("name") == "POS":
                resource["spec"]["owner_unique_id"] = "U1ID"
            if resource["kind"] == "pin" and (resource.get("spec") or {}).get("name") == "1":
                resource["spec"]["owner_unique_id"] = "OTHER"
        owned.pop("content_hash")
        owned["content_hash"] = content_hash(owned)
        answered = query("pins-of", index=self.index, bundles=[owned], report=self.report,
                         contract=self.contract, name="U1")
        self.assertEqual(answered["answer"]["mirror_join"], "owner UniqueID")
        self.assertEqual([row["name"] for row in answered["answer"]["mirror_pins"]], ["POS"])
        ports = query("inter-sheet", index=self.index, bundles=[self.bundle], report=self.report,
                      contract=self.contract)
        self.assertEqual(ports["answer"]["compiled_sheet_entries"][0]["net"], "VCC")
        other = json.loads(json.dumps(self.bundle))
        other["resources"].append({
            "address": "schematic/sheet-01/component/u1b",
            "name": "u1b",
            "kind": "component",
            "ownership": "observe",
            "spec": {"kind": "component", "designator": "U1"},
        })
        other.pop("content_hash")
        other["content_hash"] = content_hash(other)
        with self.assertRaises(ValueError) as raised:
            query("pins-of", index=self.index, bundles=[other], report=self.report,
                  contract=self.contract, name="U1")
        self.assertIn("ambiguous designator", str(raised.exception))

    def test_net_of_prefers_flattened_when_local_row_shares_the_name(self):
        contract = json.loads(json.dumps(self.contract))
        contract["connectivity"]["nets"] = [
            {"name": "AUDIO_L", "full_name": "AUDIO_L", "local": True, "port_count": 0, "pins": []},
            {"name": "AUDIO_L", "full_name": "AUDIO_L", "local": False, "port_count": 1, "pins": [{"designator": "P1"}]},
            {"name": "AUDIO_L", "full_name": "AUDIO_L", "local": False, "port_count": 0, "pins": []},
        ]
        contract.pop("content_hash")
        contract["content_hash"] = content_hash(contract)
        report = _report(self.index, [self.bundle], contract)
        answer = query("net-of", index=self.index, bundles=[self.bundle], report=report,
                       contract=contract, name="AUDIO_L")
        self.assertEqual(answer["answer"]["net"], "AUDIO_L")
        self.assertEqual(answer["answer"]["pins"], [{"designator": "P1"}])

    def test_cli_surfaces_do_not_open_altium(self):
        with TemporaryDirectory() as folder:
            root = Path(folder)
            bundle_path = root / "sheet-01.observed.json"
            index_path = root / "index.json"
            report_path = root / "check.json"
            contract_path = root / "contract.json"
            svg_path = root / "sheet-01.svg"
            bundle_path.write_text(json.dumps(self.bundle), encoding="utf-8")
            index = _index(self.bundle, str(bundle_path))
            contract = _contract(index)
            report = _report(index, [self.bundle], contract)
            index_path.write_text(json.dumps(index), encoding="utf-8")
            report_path.write_text(json.dumps(report), encoding="utf-8")
            contract_path.write_text(json.dumps(contract), encoding="utf-8")
            stderr = io.StringIO()
            with redirect_stderr(stderr):
                self.assertEqual(2, main(["svg", "--bundle", str(bundle_path), "--output", str(svg_path)]))
            self.assertIn("debug-skeleton", stderr.getvalue())
            stdout = io.StringIO()
            with redirect_stdout(stdout):
                self.assertEqual(0, main(["svg", "--debug-skeleton", "--bundle", str(bundle_path), "--output", str(svg_path)]))
            payload = json.loads(stdout.getvalue())
            self.assertEqual(payload["status"], "debug-skeleton")
            self.assertFalse(payload["shipping"])
            self.assertEqual(svg_path.read_text(encoding="utf-8"), render_debug_skeleton(self.bundle))
            stdout = io.StringIO()
            with redirect_stdout(stdout):
                self.assertEqual(0, main(["query", "--index", str(index_path), "--report", str(report_path),
                                          "--contract", str(contract_path), "--kind", "net-of", "--name", "U1"]))
            self.assertEqual(json.loads(stdout.getvalue())["answer"]["designator"], "U1")
            stderr = io.StringIO()
            with redirect_stderr(stderr):
                self.assertEqual(2, main(["digest", "--index", str(index_path), "--report", str(report_path),
                                          "--contract", str(contract_path), "--budget", "80"]))
            self.assertIn("DIGEST_BUDGET_EXCEEDED", stderr.getvalue())


if __name__ == "__main__":
    unittest.main()
