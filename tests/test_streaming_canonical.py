from __future__ import annotations

import json
import subprocess
import tempfile
import unittest
from pathlib import Path
from monorepo_files import require  # noqa: E402

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
PLANS = ROOT / "tests/fixtures/receipts/operator-plans"   # monorepo host receipts (export-excluded)

FIXTURE = {
    "schema": "org.etch.library-bundle",
    "version": "1.0.0",
    "content_hash": "sha256:should-be-ignored",
    "unique_id": "volatile-unique",
    "library_kind": "PcbLib",
    "resources": [
        {"address": "footprint:B", "spec": {"kind": "footprint", "name": "B"}},
        {"address": "footprint:A", "spec": {
            "kind": "footprint",
            "name": "A",
            "rotation_deg": "-90",
            "map_as_string": " (2:B) , (1:A) ",
            "primitives": [
                {"kind": "track", "x1_internal": 20, "y1_internal": 0, "x2_internal": 10, "y2_internal": 0, "width": 1},
                {"kind": "track", "x1_internal": 0, "y1_internal": 0, "x2_internal": 5, "y2_internal": 0, "width": 1},
                {"kind": "designator", "read_only_state": 0, "text": "U?"},
                {"kind": "parameter", "name": "Comment", "area_color": 0, "text": "1 kΩ"},
            ],
        }},
    ],
}


def run_cli(*args: str) -> dict:
    if not CLI.exists():
        raise unittest.SkipTest("etch.dll is not built")
    output = subprocess.check_output(["dotnet", str(CLI), *args], text=True)
    return json.loads(output)


class StreamingCanonicalTests(unittest.TestCase):
    def test_fixture_stream_matches_materializing_hash(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "fixture.json"
            path.write_text(json.dumps(FIXTURE), encoding="utf-8")
            result = run_cli("hash-document", "--input", str(path), "--compare-legacy", "true")
        self.assertEqual(result["status"], "hashed")
        self.assertTrue(result["hashes_match"])
        self.assertEqual(result["content_hash"], result["legacy_content_hash"])
        self.assertTrue(result["content_hash"].startswith("sha256:"))

    def test_json_null_fields_stream_match_legacy(self):
        payload = {
            "schema": "org.etch.library-plan-approvals",
            "version": "1.0.0",
            "plan_hash": "sha256:deadbeef",
            "approvals": [
                {"address": "a", "risk": "drill", "before_hash": None, "after_hash": "sha256:1"},
                {"address": "a", "risk": "plating", "before_hash": "sha256:0", "after_hash": None},
            ],
        }
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "nulls.json"
            path.write_text(json.dumps(payload), encoding="utf-8")
            result = run_cli("hash-document", "--input", str(path), "--compare-legacy", "true")
        self.assertTrue(result["hashes_match"])

    def test_non_text_value_name_kind_outside_primitives_hash(self):
        # A drawing profile is plain JSON: {"value": 2600} is data, not a parameter primitive.
        payload = {
            "schema": "org.etch.profile",
            "exceptions": [{"rule": "symbol.max_body_height", "value": 2600}],
            "labels": {"name": {"en": "Board"}, "kind": 3},
        }
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "profile.json"
            path.write_text(json.dumps(payload), encoding="utf-8")
            result = run_cli("hash-document", "--input", str(path), "--compare-legacy", "true")
        self.assertTrue(result["hashes_match"])
        self.assertRegex(result["content_hash"], r"^(sha256:)?[0-9a-f]{64}$")

    def test_parameter_primitive_still_requires_text_value(self):
        payload = {"kind": "parameter", "name": "Value", "value": 2600}
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "parameter.json"
            path.write_text(json.dumps(payload), encoding="utf-8")
            if not CLI.exists():
                raise unittest.SkipTest("etch.dll is not built")
            result = subprocess.run(["dotnet", str(CLI), "hash-document", "--input", str(path)], capture_output=True, text=True)
        self.assertNotEqual(result.returncode, 0)

    def test_small_operator_sidecars_match_legacy_hasher(self):
        plans = next(iter(sorted(require(PLANS).glob("*-15b64951"))), None)
        assert plans is not None
        names = sorted(path.name for pattern in ("*.plan.summary.json", "*.plan.approvals.superseded.json")
                       for path in plans.glob(pattern))
        assert len(names) == 4
        for name in names:
            path = plans / name
            with self.subTest(name):
                stored = json.loads(path.read_text(encoding="utf-8"))
                result = run_cli(
                    "hash-document",
                    "--input", str(path),
                    "--compare-legacy", "true",
                )
                self.assertTrue(result["hashes_match"], name)
                self.assertEqual(result["content_hash"], stored["content_hash"], name)

    def test_streaming_bundle_parts_match_materialized_hash(self):
        fields = {
            "schema": "org.etch.library-bundle",
            "version": "1.0.0",
            "library_kind": "SchLib",
            "library_name": "parts",
            "layer_profile": {"id": "x", "roles": {}},
            "assets": [],
            "generator_sources": [],
            "loss_report": {"complete": True, "blockers": []},
        }
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            assembled_tree = {**fields, "resources": []}
            resource_args: list[str] = []
            for name in ("B", "A"):
                resource = {
                    "address": f"schlib.symbol.{name.lower()}",
                    "kind": "symbol",
                    "name": name,
                    "ownership": "managed",
                    "spec": {"description": name, "primitives": [{"kind": "line", "x": 1}]},
                }
                path = root / f"{name}.json"
                path.write_text(json.dumps(resource), encoding="utf-8")
                resource_args.extend(["--resource", str(path)])
                assembled_tree["resources"].append(resource)
            fields_path = root / "fields.json"
            fields_path.write_text(json.dumps(fields), encoding="utf-8")
            tree_path = root / "tree.json"
            tree_path.write_text(json.dumps(assembled_tree), encoding="utf-8")
            expected = run_cli("hash-document", "--input", str(tree_path))["content_hash"]
            output = root / "assembled.json"
            result = run_cli("assemble-bundle", "--output", str(output), "--fields", str(fields_path), *resource_args)
            self.assertEqual(result["status"], "assembled")
            self.assertEqual(result["resource_count"], 2)
            self.assertEqual(result["content_hash"], expected)
            reread = run_cli("hash-document", "--input", str(output))
            self.assertEqual(reread["content_hash"], expected)


if __name__ == "__main__":
    unittest.main()
