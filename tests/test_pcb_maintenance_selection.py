"""pcb.maintenance.run: selection handling that cannot touch freed or replaced primitives.

Regression: the action kept a reference to every board primitive to restore the selection in a
`finally` that ran after the save/close/reopen, i.e. on the primitives of a board Altium had
already freed (and on primitives the operation replaced). repour-all, which never needs a
selection, also walked and rewrote the selection of every object on the board.
"""
from __future__ import annotations

import json
from pathlib import Path
import re
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
SOURCE = ROOT / "native/managed-plugin/src/Etch.Plugin/PcbAdvancedActions.cs"


def run_cli(spec: dict) -> dict:
    if not CLI.exists():
        raise unittest.SkipTest("etch.dll is not built")
    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp) / "spec.json"
        path.write_text(json.dumps(spec), encoding="utf-8")
        return json.loads(subprocess.check_output(["dotnet", str(CLI), "maintenance-selection", "--spec", str(path)], text=True))


def maintain_body() -> str:
    source = SOURCE.read_text(encoding="utf-8")
    start = source.index("internal static object Maintain(")
    return source[start:source.index("internal static object Inspect(", start)]


class MaintenanceSelectionTest(unittest.TestCase):
    def test_repour_all_needs_no_selection(self) -> None:
        self.assertEqual(run_cli({"operation": "repour-all", "requested": [], "found": []}), {"needed": False, "missing": []})

    def test_gloss_reports_missing_ids_once_in_request_order(self) -> None:
        result = run_cli({"operation": "gloss-selected", "requested": ["C", "A", "C", "B"], "found": ["A"]})
        self.assertEqual(result, {"needed": True, "missing": ["C", "B"]})

    def test_no_primitive_references_survive_the_operation(self) -> None:
        body = maintain_body()
        # No list of primitive references, and no selection restore in a finally block.
        self.assertNotIn("List<(PCB.IPCB_Primitive", body)
        self.assertIsNone(re.search(r"finally\s*\{[^}]*SetState_Selected", body))
        # The selection walk is skipped for repour-all, and the restore runs before the save/close/reopen.
        self.assertIn("MaintenanceSelection.Needed(operation)", body)
        restore = body.index('JobProgress.Phase("Restoring the selection")')
        self.assertLess(restore, body.index("DoSafeFileSave"))
        self.assertLess(body.index("DoSafeFileSave"), body.index("Close(client, path);"))


if __name__ == "__main__":
    unittest.main()
