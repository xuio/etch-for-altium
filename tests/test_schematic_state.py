from __future__ import annotations

import io
import json
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from tempfile import TemporaryDirectory

from etch_for_altium.etch_cli import main
from etch_for_altium.library_state import content_hash
from etch_for_altium.schematic_state import (
    BUNDLE_SCHEMA,
    CHECK_SCHEMA,
    INDEX_SCHEMA,
    identity_key,
    new_since,
    plan_observe,
    verify_document,
    verify_report,
)


def _bundle(resources: list[dict], *, complete: bool = True) -> dict:
    document = {
        "schema": BUNDLE_SCHEMA,
        "version": "1.0.0",
        "sheet_name": "sheet-01",
        "native_sha256": "abc",
        "coordinate_system": {"linear_unit": "pm"},
        "resources": resources,
        "loss_report": {
            "schema": "org.etch.schematic-loss-report",
            "version": "1.0.0",
            "complete": complete,
            "blockers": [],
        },
    }
    document["content_hash"] = content_hash(document)
    return document


class SchematicStateTests(unittest.TestCase):
    def test_verify_and_observe_plan_are_host_side_noops(self):
        bundle = _bundle([
            {
                "address": "schematic/sheet-01/wire/w1",
                "name": "w1",
                "kind": "wire",
                "ownership": "observe",
                "spec": {"kind": "wire", "vertices": [{"X": 0, "Y": 0}, {"X": 1, "Y": 0}]},
            },
            {
                "address": "schematic/sheet-01/pin/p1",
                "name": "p1",
                "kind": "pin",
                "ownership": "observe",
                "spec": {"kind": "pin", "name": "1"},
            },
        ])
        verified = verify_document(bundle)
        self.assertEqual(verified["status"], "verified")
        self.assertFalse(verified["altium_required"])
        plan = plan_observe(bundle, bundle)
        self.assertEqual(plan["summary"]["change_count"], 0)
        self.assertEqual(plan["summary"]["blocker_count"], 0)
        self.assertTrue(all(row["action"] == "preserve" for row in plan["operations"]))
        second = plan_observe(bundle, bundle)
        self.assertEqual(second["content_hash"], plan["content_hash"])

    def test_etch_verify_and_plan_do_not_open_altium(self):
        bundle = _bundle([{
            "address": "schematic/sheet-01/label/l1",
            "name": "l1",
            "kind": "label",
            "ownership": "observe",
            "spec": {"kind": "label", "text": "N1"},
        }])
        with TemporaryDirectory() as folder:
            path = Path(folder) / "sheet.observed.json"
            path.write_text(json.dumps(bundle), encoding="utf-8")
            stdout = io.StringIO()
            with redirect_stdout(stdout):
                code = main(["release", "verify", str(path)])
            self.assertEqual(code, 0)
            self.assertEqual(json.loads(stdout.getvalue())["status"], "verified")
            stdout = io.StringIO()
            with redirect_stdout(stdout):
                code = main(["release", "plan", str(path.with_suffix(".SchDoc")), "--desired", str(path)])
            self.assertEqual(code, 0)
            planned = json.loads(stdout.getvalue())
            self.assertEqual(planned["summary"]["change_count"], 0)

    def test_host_check_verify_and_new_since_are_identity_queries(self):
        bundle = _bundle([{
            "address": "schematic/sheet-01/component/u1",
            "name": "u1",
            "kind": "component",
            "ownership": "observe",
            "spec": {"kind": "component", "unique_id": "U1ID", "designator": "U1"},
        }])
        index = {
            "schema": INDEX_SCHEMA,
            "version": "1.0.0",
            "project_name": "validation",
            "native_sha256": "abc",
            "sheets": [{"name": "sheet-01", "path": "sheet-01.SchDoc", "bundle_path": "sheet-01.observed.json",
                        "bundle_hash": bundle["content_hash"], "native_sha256": "abc", "complete": True, "resource_count": 1}],
        }
        index["content_hash"] = content_hash(index)
        row = {
            "identity": {
                "sheet_bundle_hash": bundle["content_hash"],
                "ir_address": "schematic/sheet-01/component/u1",
                "native_unique_id": "U1ID",
                "callback": {"process": "Sch:Jump", "parameters": {"PrimaryId": "U1"}},
            },
            "status": "addressed",
            "severity": "warning",
            "requires_attention": False,
            "text": "floating net",
        }
        report = {
            "schema": CHECK_SCHEMA,
            "version": "1.0.0",
            "project_native_sha256": "abc",
            "index_hash": index["content_hash"],
            "bundle_hashes": [bundle["content_hash"]],
            "native_message_count": 1,
            "addressed": 1,
            "unresolved": 0,
            "rows": [row],
        }
        report["content_hash"] = content_hash(report)
        verified = verify_report(report, index)
        self.assertEqual(verified["status"], "verified")
        self.assertFalse(verified["altium_required"])
        self.assertEqual(new_since(report, report), [])
        later = json.loads(json.dumps(report))
        later["rows"] = [row, {
            **row,
            "identity": {**row["identity"], "ir_address": "schematic/sheet-01/net-label/n2", "native_unique_id": "N2ID"},
            "text": "new warning",
        }]
        later["native_message_count"] = 2
        later["content_hash"] = content_hash(later)
        added = new_since(later, report)
        self.assertEqual(len(added), 1)
        self.assertEqual(added[0]["identity"]["native_unique_id"], "N2ID")
        self.assertNotEqual(identity_key(row), identity_key(added[0]))
        with TemporaryDirectory() as folder:
            report_path = Path(folder) / "check.json"
            index_path = Path(folder) / "index.json"
            report_path.write_text(json.dumps(report), encoding="utf-8")
            index_path.write_text(json.dumps(index), encoding="utf-8")
            stdout = io.StringIO()
            with redirect_stdout(stdout):
                code = main(["evidence", "check", "--verify", "--report", str(report_path), "--index", str(index_path),
                             "--previous", str(report_path)])
            self.assertEqual(code, 0)
            payload = json.loads(stdout.getvalue())
            self.assertEqual(payload["new_since_count"], 0)
            self.assertFalse(payload["altium_required"])

    def test_duplicate_net_name_is_addressed_to_offending_ports(self):
        from etch_for_altium.schematic_state import duplicate_net_name_findings, merge_duplicate_net_name_findings
        bundle = _bundle([{
            "address": "schematic/childa/port/staging",
            "name": "STAGING",
            "kind": "port",
            "ownership": "observe",
            "spec": {"kind": "port", "name": "STAGING", "unique_id": "LOG-span-childa-port"},
        }])
        bundle["sheet_name"] = "ChildA"
        connectivity = {"nets": [
            {"name": "STAGING", "full_name": "STAGING", "pin_count": 1, "port_count": 0},
            {"name": "STAGING", "full_name": "STAGING", "pin_count": 0, "port_count": 1},
        ]}
        findings = duplicate_net_name_findings([bundle], connectivity)
        self.assertTrue(findings)
        self.assertEqual(findings[0]["code"], "duplicate-net-name")
        self.assertEqual(findings[0]["status"], "addressed")
        self.assertEqual(findings[0]["identity"]["ir_address"], "schematic/childa/port/staging")
        report = {
            "schema": CHECK_SCHEMA,
            "version": "1.0.0",
            "project_native_sha256": "abc",
            "index_hash": "abc",
            "bundle_hashes": [bundle["content_hash"]],
            "native_message_count": 0,
            "addressed": 0,
            "unresolved": 0,
            "rows": [],
        }
        merged = merge_duplicate_net_name_findings(report, [bundle], {"connectivity": connectivity})
        self.assertEqual(merged["addressed"], 1)
        again = merge_duplicate_net_name_findings(merged, [bundle], {"connectivity": connectivity})
        self.assertEqual(again["addressed"], 1)
