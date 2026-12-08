"""Execute the plugin's own Altium-free cores through the PluginCoreTests table (same pattern as
test_activebom_plan: dotnet runs the linked source). IPC: a failed or canceled native batch run removes its own output
so a retry can reuse the output directory (links are removed, never followed; undeletable entries are reported).
BOM: bom.validate reads etch's own bom.export JSON as well as CSV."""
import json
import os
from pathlib import Path
import shutil
import subprocess

import pytest

ROOT = Path(__file__).resolve().parents[1]


@pytest.fixture(scope="module")
def core_cases():
    if not shutil.which("dotnet"):
        pytest.skip("the plugin core table requires dotnet")
    project = ROOT / "native/managed-plugin/tools/PluginCoreTests/PluginCoreTests.csproj"
    result = subprocess.run(
        ["dotnet", "run", "--project", str(project), "--configuration", "Release", "--verbosity", "quiet",
         "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
        capture_output=True, text=True, timeout=180, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
    )
    assert result.returncode == 0, result.stdout + result.stderr
    return set(json.loads(result.stdout.strip().splitlines()[-1])["passed"])


@pytest.mark.parametrize("case", [
    "ipc_failed_run_output_removed", "ipc_retry_precondition_satisfied_after_cleanup", "ipc_missing_directory_is_noop",
    "ipc_link_removed_not_followed", "ipc_undeletable_entry_reported", "ipc_sample_entries_sorted_and_limited",
    "bom_export_json_has_default_columns", "bom_export_json_rows_carry_values", "bom_json_detected_without_extension",
    "bom_pascal_case_json_maps_to_snake_case", "bom_foreign_json_refused", "bom_invalid_json_refused", "bom_csv_unchanged",
    "bom_csv_unterminated_quote_refused",
])
def test_plugin_core_case_passed(core_cases, case):
    assert case in core_cases


def test_ipc_batch_cleans_failed_run_before_releasing_lease():
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/IpcFootprintActions.cs").read_text(encoding="utf-8")
    finally_block = source.split("ended.Status is \"failed\" or \"canceled\"", 1)[1].split("TrimSessions();", 1)[0]
    assert "IpcOutputCleanup.CleanFailedRun(request.OutputDirectory)" in finally_block
    assert finally_block.index("CleanFailedRun") < finally_block.index("lease.Dispose()")
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert "IpcOutputCleanup.cs" in worker


def test_bom_validate_reads_through_table_reader():
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/BomValidationActions.cs").read_text(encoding="utf-8")
    assert "BomTableReader.Read(bomPath)" in source and "ReadCsv(" not in source
    assert "BomTableReader.cs" in (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
