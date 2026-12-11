"""Execute the plugin's own Altium-free census paging (PrimitiveCensus.cs) through the PrimitiveCensusTests
table (same pattern as test_render_layer_resolver: dotnet runs the linked source).

A sheet with more primitives than one schematic.inspect page (5000) must still give a complete census
for compile-transient cleanup and write readback; a census that is not one consistent pass is refused."""
import json
import os
from pathlib import Path
import shutil
import subprocess

import pytest
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


@pytest.fixture(scope="module")
def census_cases():
    if not shutil.which("dotnet"):
        pytest.skip("the census paging table requires dotnet")
    project = ROOT / "native/managed-plugin/tools/PrimitiveCensusTests/PrimitiveCensusTests.csproj"
    with tool_lock(project):
        result = subprocess.run(
            ["dotnet", "run", "--project", str(project), "--configuration", "Release", "--verbosity", "quiet",
             "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
            capture_output=True, text=True, timeout=120, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
        )
    assert result.returncode == 0, result.stdout + result.stderr
    return set(json.loads(result.stdout.strip().splitlines()[-1])["passed"])


@pytest.mark.parametrize("case", [
    "large_sheet_complete", "large_sheet_two_pages", "large_sheet_in_order", "exact_page_one_call",
    "small_sheet_one_call", "empty_sheet_complete", "small_pages",
    "total_changed_between_pages", "file_changed_between_pages", "page_unavailable", "short_page_is_not_complete",
    "missing_total", "missing_rows", "offset_mismatch", "overcount", "page_overflow", "too_many_pages", "rows_are_copies",
])
def test_census_table_case_passed(census_cases, case):
    assert case in census_cases


def test_compile_cleanup_and_readback_use_the_paged_census():
    workspace = (PLUGIN / "WorkspaceActions.cs").read_text(encoding="utf-8")
    schematic = (PLUGIN / "SchematicActions.cs").read_text(encoding="utf-8")
    census = workspace[workspace.index("JsonArray NativeCompilePrimitives("):workspace.index("CompileSourceGuard CaptureCompileSource(")]
    assert "SchematicActions.InspectAllPrimitives(client, path)" in census
    assert "COMPILE_TRANSIENT_INSPECTION_INCOMPLETE" in census and "census.Complete" in census   # refusal kept
    assert "page_limit = 5000" not in census and "total > 5000" not in census
    assert "page_limit = 5000" not in schematic and "InspectAllPrimitives(client, request.Path)" in schematic
