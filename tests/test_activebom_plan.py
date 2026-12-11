"""Execute the plugin's own Altium-free ActiveBOM plan core (ActiveBomPlan.cs) through the ActiveBomPlanTests table
(same pattern as test_render_layer_resolver: dotnet runs the linked source): desired-state parsing, the diff against a
native readback (second plan empty), determinism and hash binding of the plan, and the native option-string formats."""
import json
import os
from pathlib import Path
import shutil
import subprocess

import pytest
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]


@pytest.fixture(scope="module")
def plan_cases():
    if not shutil.which("dotnet"):
        pytest.skip("the ActiveBOM plan table requires dotnet")
    project = ROOT / "native/managed-plugin/tools/ActiveBomPlanTests/ActiveBomPlanTests.csproj"
    with tool_lock(project):
        result = subprocess.run(
            ["dotnet", "run", "--project", str(project), "--configuration", "Release", "--verbosity", "quiet",
             "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
            capture_output=True, text=True, timeout=180, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
        )
    assert result.returncode == 0, result.stdout + result.stderr
    return set(json.loads(result.stdout.strip().splitlines()[-1])["passed"])


@pytest.mark.parametrize("case", [
    "diff_fresh_document", "diff_converged_is_empty", "mismatches_converged_is_empty", "mismatches_detect_value",
    "diff_one_value_changed", "null_clears_and_equals_empty", "unchanged_columns_not_rewritten",
    "line_key_order_case_space_insensitive", "designators_from_native_text", "hash_deterministic_across_input_order",
    "hash_bound_to_bom_bytes", "hash_bound_to_desired", "column_order_is_a_change", "non_custom_column_refused",
    "missing_line_refused", "partial_group_is_not_a_line", "unresolved_catalog_item_refused",
    "duplicate_line_refused", "invalid_column_names_refused", "duplicate_column_refused", "unknown_field_refused",
    "desired_required", "non_string_value_refused", "custom_columns_option_keeps_native_entries",
    "entries_parse_names", "visible_with_appends_missing", "pairs_parse_native_text",
])
def test_activebom_plan_case_passed(plan_cases, case):
    assert case in plan_cases
