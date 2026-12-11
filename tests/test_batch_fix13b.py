"""BATCH-FIX13B F15: schematic.sheet_plan.pull returns a plan bound to the sheet it was pulled from
(bindings.prior_sheet_state = the sidecar's sheet_state_hash), so pull -> plan is a no-op plan instead of a
PLAN_STALE "prior_sheet_state=new but native/state already exists"."""
import json
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
SHEET = (ROOT / "native/managed-plugin/src/Etch.Plugin/SheetDrawingPlanActions.cs").read_text(encoding="utf-8")


def _plan() -> dict:
    return {
        "schema": "org.etch.sheet-drawing-plan",
        "version": "0.1.1",
        "project": {"project_ref": "TEST", "page_key": "TEST-1", "doc_name": "Test.SchDoc"},
        "sheet": {"format": "A4", "orientation": "landscape", "title_block": {}},
        "objects": [],
        "expected_netlist": [{"net": "A", "members": ["R1.1"], "scope": "local"}],
        "bindings": {"schlib_content_hash": "sha256:" + "1" * 64, "prior_sheet_state": "new"},
    }


def _pull(tmp_path: Path, plan: dict, *extra: str) -> subprocess.CompletedProcess:
    assert CLI.exists(), f"Build ProviderDataCli first: {CLI}"
    source = tmp_path / "source.json"
    source.write_text(json.dumps(plan), encoding="utf-8")
    return subprocess.run(["dotnet", str(CLI), "pull-sheet-plan", "--plan", str(source),
                           "--output", str(tmp_path / "pulled.json"), *extra],
                          text=True, capture_output=True, check=False)


def test_f15_pulled_plan_binds_prior_to_the_current_state(tmp_path):
    completed = _pull(tmp_path, _plan())
    assert completed.returncode == 0, completed.stderr
    reply = json.loads(completed.stdout)
    pulled = json.loads((tmp_path / "pulled.json").read_text(encoding="utf-8"))
    state = reply["sheet_state_hash"]
    assert state.startswith("sha256:") and len(state) == 71
    assert pulled["bindings"]["prior_sheet_state"] == state
    assert pulled["bindings"]["schlib_content_hash"] == "sha256:" + "1" * 64
    source = _plan()
    for key in ("project", "sheet", "objects", "expected_netlist"):
        assert pulled[key] == source[key]
    # Re-pulling the pulled plan keeps the same state hash: bindings are outside the sheet state, so plan is a no-op.
    again = _pull(tmp_path, pulled)
    assert again.returncode == 0, again.stderr
    assert json.loads(again.stdout)["sheet_state_hash"] == state


def test_f15_pull_refuses_a_state_hash_that_is_not_the_plans(tmp_path):
    completed = _pull(tmp_path, _plan(), "--sheet-state-hash", "sha256:" + "c" * 64)
    assert completed.returncode != 0
    assert not (tmp_path / "pulled.json").exists()


def test_f15_plugin_pull_writes_the_rebound_plan():
    start = SHEET.index("internal static object Pull(")
    body = SHEET[start:SHEET.index("\n    }\n", start)]
    assert "SheetDrawingPlanCore.PulledPlan(" in body
    assert "AtomicWriteBytes(output, bytes)" not in body
    assert "prior_sheet_state =" in body and "pulled_plan_sha256 =" in body
