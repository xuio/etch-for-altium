"""FP3-SWAP-WRITEBACK2: a PCB-origin swap must write its pin nets back to the schematic, and the plan runs the
apply's fixture-health checks.

FP3-CHAIN-LIVE3 (journal 4fee00e4, typed-pad-net, schematic_update_method "pin"): the PCB pads swapped, Update
Schematics left the SchDoc unchanged and the apply refused NETLIST_MISMATCH without recording the sync counts.
FP3-CHAIN-LIVE2: the apply refused SWAP_FIXTURE_HEALTH_FAILED after a plan with 0 blockers. SwapWritebackCore is
pure; the SwapWritebackCoreTests tool runs the exact source."""
from __future__ import annotations

import json
import os
import shutil
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


@pytest.fixture(scope="module")
def core_results():
    if not shutil.which("dotnet"):
        pytest.skip("SwapWritebackCore tests require dotnet")
    project = ROOT / "native/managed-plugin/tools/SwapWritebackCoreTests/SwapWritebackCoreTests.csproj"
    result = subprocess.run(
        ["dotnet", "run", "--project", str(project), "--configuration", "Release", "--verbosity", "quiet",
         "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
        capture_output=True, text=True, timeout=300, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
    )
    assert result.returncode == 0, result.stdout + result.stderr
    return json.loads(result.stdout.strip().splitlines()[-1])


@pytest.mark.parametrize("case", [
    "live3_zero_sync_actions_refuses", "live3_actions_but_empty_compiled_delta_refuses", "converged_pair_route_passes",
    "pcb_origin_partial_delta_left_to_netlist_mismatch", "schematic_origin_zero_actions_passes", "no_swap_passes",
    "journal_records_counts_and_direction", "journal_caps_differences", "health_all_passed", "health_one_failed",
    "plan_blocker_two_ended", "plan_blocker_codes_per_check", "plan_skips_apply_established_and_link_checks",
    "plan_unknown_check_falls_back",
])
def test_swap_writeback_core_case(core_results, case: str) -> None:
    assert case in core_results["passed"], core_results["failed"]


def _swap() -> str:
    return (PLUGIN / "AnnotationSwapActions.cs").read_text(encoding="utf-8")


def test_apply_journals_the_schematic_writeback_and_refuses_an_empty_one() -> None:
    swap = _swap()
    sync = swap.index("nativeSyncActionCount = syncApply.ActionCount;")
    after = swap[sync:swap.index('phase = "links";', sync)]
    assert 'journal["schematic_writeback"] = SwapWritebackCore.WritebackJournal(' in after
    assert "SwapWritebackCore.WritebackEmpty(" in after
    assert '"SWAP_SCHEMATIC_WRITEBACK_EMPTY"' in after
    # the empty-writeback refusal comes before the generic NETLIST_MISMATCH
    assert after.index('"SWAP_SCHEMATIC_WRITEBACK_EMPTY"') < after.index('"NETLIST_MISMATCH"')


def test_plan_runs_fixture_health_as_blockers() -> None:
    swap = _swap()
    plan = swap[swap.index("private static JsonObject BuildPlan("):]
    plan = plan[:plan.index('plan["content_hash"] = ProviderDocuments.QualifiedHash(plan);')]
    assert "SwapFixtureHealth(context, operations, updateMethod, plan, planBlockers)" in plan
    health = swap[swap.index("private static JsonObject SwapFixtureHealth("):]
    health = health[:health.index("\n    }\n")]
    assert "SwapWritebackCore.PlanBlockers(" in health and "SwapWritebackCore.HealthPassed(" in health


def test_core_is_compiled_and_code_registered() -> None:
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert 'Include="..\\Etch.Plugin\\SwapWritebackCore.cs"' in worker
    from etch_for_altium import etch_errors
    assert "SWAP_SCHEMATIC_WRITEBACK_EMPTY" in etch_errors.CODES
