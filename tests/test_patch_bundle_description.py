"""ProviderDataCli patch-bundle-description (public command): restamps the bundle hash."""
from __future__ import annotations

import json
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"


def run_cli(*args: str) -> dict:
    if not CLI.exists():
        raise unittest.SkipTest("etch.dll is not built")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), *args], text=True))


class PatchBundleDescriptionTests(unittest.TestCase):
    def test_patch_bundle_description_restamps(self):
        if not CLI.exists():
            raise unittest.SkipTest("etch.dll is not built")
        payload = {
            "schema": "org.etch.library-bundle",
            "version": "1.0.0",
            "library_kind": "SchLib",
            "resources": [
                {
                    "address": "schlib.symbol.demo",
                    "kind": "symbol",
                    "name": "DEMO",
                    "ownership": "managed",
                    "spec": {"description": "original", "part_count": 1},
                }
            ],
        }
        with tempfile.TemporaryDirectory() as tmp:
            source = Path(tmp) / "in.json"
            output = Path(tmp) / "out.json"
            source.write_text(json.dumps(payload), encoding="utf-8")
            result = run_cli(
                "patch-bundle-description",
                "--input",
                str(source),
                "--output",
                str(output),
                "--name",
                "DEMO",
                "--suffix",
                " [p2-author]",
            )
            self.assertEqual(result["status"], "patched")
            self.assertEqual(result["previous_description"], "original")
            self.assertEqual(result["description"], "original [p2-author]")
            self.assertFalse(result["production_library_mutated"])
            document = json.loads(output.read_text(encoding="utf-8"))
            self.assertEqual(document["resources"][0]["spec"]["description"], "original [p2-author]")
            self.assertTrue(str(document["content_hash"]).startswith("sha256:"))
