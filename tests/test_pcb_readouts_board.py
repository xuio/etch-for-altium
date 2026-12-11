"""pcb.readouts.inspect, board section (H243 RO-BOARD): Altium's Board Information totals, hole counts, minimum drill and
polygon area. The row building is SDK-free (ReadoutsBoardCore) and runs here through the ReadoutsBoardTests table
(dotnet runs the linked source, pattern of test_primitive_census); the plugin side (PcbReadoutBoardNative) is checked
for one try/catch per native read, read-only use and its Worker link."""
from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
from pathlib import Path

import pytest
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
NATIVE = SRC / "Etch.Plugin/PcbReadoutBoardNative.cs"
CORE = SRC / "Etch.ProviderData/ReadoutsBoardCore.cs"
PROJECT = ROOT / "native/managed-plugin/tools/ReadoutsBoardTests/ReadoutsBoardTests.csproj"


@pytest.fixture(scope="module")
def board_cases():
    if not shutil.which("dotnet"):
        pytest.skip("the board readout table requires dotnet")
    with tool_lock(PROJECT):
        result = subprocess.run(
            ["dotnet", "run", "--project", str(PROJECT), "--configuration", "Release", "--verbosity", "quiet",
             "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
            capture_output=True, text=True, timeout=180, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
        )
    assert result.returncode == 0, result.stdout + result.stderr
    return set(json.loads(result.stdout.strip().splitlines()[-1])["passed"])


@pytest.mark.parametrize("case", [
    "totals_pass_through", "native_zero_count_is_a_reading", "failed_count_null_with_reason", "missing_count_not_read",
    "negative_count_null", "histogram_counts_reasons", "hole_counts", "diameter_nm_mm", "absent_kind_diameter_null",
    "min_drill_from_mechanical", "min_drill_from_laser", "zero_diameter_with_holes_null", "provider_error_nulls_all_holes",
    "provider_error_min_drill_null", "provider_error_totals_kept", "provider_error_histogram", "hole_field_error_local",
    "polygon_area_mm2", "polygon_zero_area_null", "polygon_negative_null", "polygon_non_finite_null", "polygon_failed_read",
    "polygon_missing_read", "polygon_count_and_histogram", "envelope", "sources_named", "empty_spec_no_zero",
])
def test_board_table_case_passed(board_cases, case):
    assert case in board_cases


def _native() -> str:
    assert NATIVE.exists(), "PcbReadoutBoardNative.cs (the plugin's native board reads) is missing"
    return NATIVE.read_text(encoding="utf-8")


def test_native_reads_cover_every_core_field():
    text = _native()
    core = CORE.read_text(encoding="utf-8")
    for field in re.findall(r'"(\w+_count)"', core.split("TotalFields", 1)[1].split(";", 1)[0]):
        assert f'"{field}"' in text, field
    for member in ("GetPlatedThroughHoleCount", "GetNonPlatedThroughHoleCount", "GetMechanicalDrillHoleCount",
                   "GetLaserDrillHoleCount", "GetMinPlatedThroughHoleDiameter", "GetMinNonPlatedThroughHoleDiameter",
                   "GetMinMechanicalDrillHoleDiameter", "GetMinLaserDrillHoleDiameter", "GetIsLaserDrillPresent",
                   "GetIsMechanicalDrillPresent", "GetIsPlatedThroughHolePresent", "GetIsNonPlatedThroughHolePresent",
                   "GetState_AreaSize"):
        assert member in text, member
    for kind in ("ePadObject", "eViaObject", "eComponentObject", "eNetObject", "eConnectionObject", "ePolyObject"):
        assert f'"{kind}"' in text, kind


def test_each_native_read_has_its_own_try_catch_and_no_write():
    text = _native()
    # every field read goes through the one Read helper, which catches and records <field>_error
    assert "_error\"] = " in text and "catch (Exception error)" in text
    assert text.count("Read(raw, ") >= 17
    for write in ("SetState_", "SaveDocument", "BeginModify", "EndModify", "PreProcess(", "PostProcess(", "RemovePCBObject", "AddPCBObject"):
        assert write not in text, write


def test_native_file_is_linked_into_the_worker():
    worker = (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert r'<Compile Include="..\Etch.Plugin\PcbReadoutBoardNative.cs" Link="PcbReadoutBoardNative.cs" />' in worker


# --- RO-BOARD3: the board group is wired into pcb.readouts.inspect ---------------------------------------------------
ACTION = SRC / "Etch.Plugin/PcbReadoutActions.cs"


def test_inspect_adds_the_board_group_after_the_connectivity_refresh():
    source = ACTION.read_text(encoding="utf-8")
    call = 'result["board"] = ReadoutsBoardCore.Build(PcbReadoutBoardNative.ReadRaw(board));'
    assert call in source
    # the unrouted connection count reads the ratsnest, so the refresh runs first and covers every net on the board
    assert source.index("ConnectivityActions.RefreshConnectivity(") < source.index(call)
    assert "RefreshConnectivity(document, board, all.Values.ToArray(), path)" in source
    assert "ReadoutsBoardCore" in source.split('result["authority"] =', 1)[1].split("\n", 1)[0] or \
        "Board Information" in source.split('result["authority"] =', 1)[1].split("\n", 1)[0]


def test_board_group_is_registered_and_documented():
    catalog = (SRC / "Etch.Plugin/CapabilityCatalog.cs").read_text(encoding="utf-8")
    line = next(l for l in catalog.splitlines() if '"pcb.readouts.inspect"' in l)
    assert "board group" in line and "units confirmed live" in line and "pending" not in line
    api = (ROOT / "docs/MANAGED-API.md").read_text(encoding="utf-8")
    assert "`org.etch.pcb-readouts-board`" in api
    actions = json.loads((ROOT / "generated/actions.json").read_text(encoding="utf-8"))
    rows = actions["actions"] if isinstance(actions, dict) else actions
    entry = next(a for a in rows if a["action"] == "pcb.readouts.inspect")
    assert "board group" in json.dumps(entry)
    assert "RO-BOARD" in (ROOT / "CHANGELOG.md").read_text(encoding="utf-8").split("### Added", 1)[1].split("###", 1)[0]
