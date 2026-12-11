"""PINSWAP25: the swap's native-normalize Update Schematics runs with PinSwapBy_Pin on, transactionally.

SwapOptionScope.WithPinSwapByPin reads both project pin-swap options, sets PinSwapBy_Pin, runs the sync, restores
both in a finally block and reads them back; a restore that does not read back refuses
(NATIVE_SWAP_OPTION_RESTORE_FAILED). The SwapOptionScopeTests tool runs the exact source against an in-memory store."""
from __future__ import annotations

import json
import os
import shutil
import subprocess
from pathlib import Path

import pytest
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


@pytest.fixture(scope="module")
def scope_results():
    if not shutil.which("dotnet"):
        pytest.skip("SwapOptionScope tests require dotnet")
    project = ROOT / "native/managed-plugin/tools/SwapOptionScopeTests/SwapOptionScopeTests.csproj"
    with tool_lock(project):
        result = subprocess.run(
            ["dotnet", "run", "--project", str(project), "--configuration", "Release", "--verbosity", "quiet",
             "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
            capture_output=True, text=True, timeout=300, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
        )
    assert result.returncode == 0, result.stdout + result.stderr
    return json.loads(result.stdout.strip().splitlines()[-1])


@pytest.mark.parametrize("case", [
    "by_pin_on_inside_sync_only", "restored_on_success_with_writes_in_order", "restored_on_thrown_sync_and_error_kept",
    "restore_mismatch_refuses", "restore_mismatch_after_thrown_sync_keeps_sync_error", "restore_write_throw_refuses",
    "set_not_read_back_refuses_before_sync", "already_on_still_restores",
])
def test_swap_option_scope_case(scope_results, case: str) -> None:
    assert case in scope_results["passed"], scope_results["failed"]


def test_swap_schematic_sync_runs_inside_the_option_scope() -> None:
    swap = (PLUGIN / "AnnotationSwapActions.cs").read_text(encoding="utf-8")
    assert "NormalizingSchematicSync(afterContext.Project, () => PcbEcoActions.ApplyCompiledAllToSchematic(" in swap
    helper = swap[swap.index("private static T NormalizingSchematicSync<T>("):]
    helper = helper[:helper.index("\n    }\n")]
    assert "SwapOptionScope.WithPinSwapByPin(" in helper
    assert "DM_SetPinSwapBy_Pin(" in helper and "DM_SetPinSwapBy_Netlabel(" in helper
    assert '"NATIVE_SWAP_OPTION_RESTORE_FAILED"' in helper and '"NATIVE_SWAP_OPTION_SET_FAILED"' in helper
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert 'Include="..\\Etch.Plugin\\SwapOptionScope.cs"' in worker
