"""PINSWAP26: the "pin" schematic update method accepts a changed schematic pin only when it is exactly a declared swap.

PinSwapSheetCheck.Evaluate (pure) runs against in-memory pin facts in the PinSwapSheetCheckTests tool; the sheet
readback refuses every other pin change (ANNOTATION_SWAP_UNINTENDED_SHEET_CHANGE)."""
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
def check_results():
    if not shutil.which("dotnet"):
        pytest.skip("PinSwapSheetCheck tests require dotnet")
    project = ROOT / "native/managed-plugin/tools/PinSwapSheetCheckTests/PinSwapSheetCheckTests.csproj"
    with tool_lock(project):
        result = subprocess.run(
            ["dotnet", "run", "--project", str(project), "--configuration", "Release", "--verbosity", "quiet",
             "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
            capture_output=True, text=True, timeout=300, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
        )
    assert result.returncode == 0, result.stdout + result.stderr
    return json.loads(result.stdout.strip().splitlines()[-1])


@pytest.mark.parametrize("case", [
    "relabel_in_place_is_the_swap", "moved_objects_is_the_swap", "number_only_relabel_refused", "undeclared_pin_refused",
    "other_component_refused", "swap_plus_geometry_change_refused", "electrical_not_exchanged_refused", "wrong_part_refused",
    "removed_pin_refused",
])
def test_pin_swap_sheet_check_case(check_results, case: str) -> None:
    assert case in check_results["passed"], check_results["failed"]


def test_pin_update_method_is_wired() -> None:
    swap = (PLUGIN / "AnnotationSwapActions.cs").read_text(encoding="utf-8")
    assert 'updateMethod is not ("net-label" or "pin")' in swap and '"SCHEMATIC_UPDATE_METHOD_ROUTE_MISMATCH"' in swap
    assert 'updateMethod == "pin" ? DeclaredPinPairs(operations) : null' in swap
    sheet = (PLUGIN / "AnnotationSwapSheetState.cs").read_text(encoding="utf-8")
    assert 'SwapSheetKinds = ["net-label", "wire", "junction"]' in sheet and "!DeclaredSwapPin(change)" in sheet
    assert 'row["pin_before"]' in sheet and '"pin_swap_check"' in sheet
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert 'Include="..\\Etch.Plugin\\PinSwapSheetCheck.cs"' in worker
