"""design.check report assembly: embedded native results must be IR v2 hashable.

Regression: on a board with DRC violations, design.check failed at report assembly with
"IR v2 forbids floating-point or out-of-range JSON numbers: 115.847" because the embedded
pcb.drc result carries violation primitive bounds_mm (and reflected double getters).
DesignMerkle.IrNumbers carries such numbers as their exact JSON literal strings.
"""
from __future__ import annotations

import json
from pathlib import Path
import subprocess
import tempfile
import unittest

from etch_for_altium import design_merkle

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
SOURCE = ROOT / "native/managed-plugin/src/Etch.Plugin/DesignCheckActions.cs"

DRC_RESULT = {
    "status": "succeeded",
    "drc_passed": False,
    "violation_count": 2,
    "violations": [{
        "object_id": 16,
        "primitive1": {"bounds_mm": [115.847, 20.0, 117.5, -0.00325], "object_id": 4, "unique_id": "ABCD"},
        "getters": {"ActualValue": 0.127, "Count": 3, "Big": 9223372036854775807, "Flag": True, "Name": None},
    }],
    "collision": {"rows": [{"points_nm": [[1.5, 2.0, 0]], "aabb_gap_lower_bound_mm": 0.0}]},
}


def run_cli(value: object) -> dict:
    if not CLI.exists():
        raise unittest.SkipTest("etch.dll is not built")
    with tempfile.TemporaryDirectory() as tmp:
        spec = Path(tmp) / "spec.json"
        spec.write_text(json.dumps(value), encoding="utf-8")
        return json.loads(subprocess.check_output(["dotnet", str(CLI), "ir-numbers", "--spec", str(spec)], text=True))


class DesignCheckIrNumbersTest(unittest.TestCase):
    def test_raw_drc_result_is_rejected_by_ir_v2(self) -> None:
        with self.assertRaises(Exception):
            design_merkle.qualified_hash(DRC_RESULT)

    def test_projection_stringifies_floats_and_keeps_integers(self) -> None:
        result = run_cli(DRC_RESULT)
        value = result["value"]
        violation = value["violations"][0]
        self.assertEqual(violation["primitive1"]["bounds_mm"], ["115.847", "20.0", "117.5", "-0.00325"])
        self.assertEqual(violation["getters"], {"ActualValue": "0.127", "Count": 3, "Big": 9223372036854775807,
                                                "Flag": True, "Name": None})
        self.assertEqual(value["violation_count"], 2)
        self.assertEqual(value["collision"]["rows"][0]["points_nm"], [["1.5", "2.0", 0]])
        self.assertEqual(value["collision"]["rows"][0]["aabb_gap_lower_bound_mm"], "0.0")
        # The projection is IR v2 hashable and the Python verifier computes the same hash.
        self.assertEqual(result["content_hash"], design_merkle.qualified_hash(value))

    def test_out_of_range_integer_becomes_string(self) -> None:
        self.assertEqual(run_cli({"n": 18446744073709551616})["value"], {"n": "18446744073709551616"})

    def test_design_check_projects_every_embedded_native_result(self) -> None:
        source = SOURCE.read_text(encoding="utf-8")
        for field, variable in (("project_snapshot", "snapshot"), ("eco_sync", "eco"), ("pcb_drc", "drc"),
                                ("child_pcb_bundles", "bundleRows"), ("mba_sync", "mbaSync"),
                                ("mba_validation", "mbaValidation"), ("messages", "messages")):
            self.assertIn(f'["{field}"] = DesignMerkle.IrNumbers({variable}),', source)


if __name__ == "__main__":
    unittest.main()
