"""Execute the plugin's own Altium-free multi-board system plan core (MultiBoardSystemPlan.cs) through the
MultiBoardSystemPlanTests table (dotnet runs the linked source): request parsing and refusals, the diff of a declarative
system (modules bound to child projects, connections between module entries) against an MbsDoc readback (an applied
state re-plans empty, conflicts instead of rebinding), connector checks for new modules, the plan hash and the
post-apply readback check."""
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
        pytest.skip("the multi-board system plan table requires dotnet")
    project = ROOT / "native/managed-plugin/tools/MultiBoardSystemPlanTests/MultiBoardSystemPlanTests.csproj"
    with tool_lock(project):
        result = subprocess.run(
            ["dotnet", "run", "--project", str(project), "--configuration", "Release", "--verbosity", "quiet",
             "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
            capture_output=True, text=True, timeout=180, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
        )
    assert result.returncode == 0, result.stdout + result.stderr
    return set(json.loads(result.stdout.strip().splitlines()[-1])["passed"])


@pytest.mark.parametrize("case", [
    "fresh_document_plans_every_object",
    "connection_kind_defaults_to_wire",
    "modules_first_then_connections_in_request_order",
    "applied_state_replans_empty",
    "connection_direction_does_not_matter",
    "existing_module_bound_elsewhere_is_a_conflict",
    "existing_module_other_title_is_a_conflict",
    "existing_connection_other_kind_is_a_conflict",
    "entry_not_a_connector_of_new_module",
    "child_without_connectors_names_the_rule",
    "entry_missing_on_existing_module",
    "endpoint_on_unknown_module",
    "connections_only_request_on_existing_modules",
    "unlisted_objects_are_left_alone",
    "relative_child_path_resolves_against_the_mbsdoc",
    "hash_deterministic_and_bound",
    "readback_clean_after_apply",
    "readback_missing_connection",
    "readback_module_without_entries",
    "module_of_child_without_connectors_may_have_no_entries",
    "readback_extra_object_is_a_mismatch",
    "readback_lost_module_is_a_mismatch",
    "new_module_of_child_without_connectors_warns",
    "kept_module_other_board_warns",
    "existing_module_entries_changed_is_a_mismatch",
    "hash_binds_child_connectors_and_pending_import",
    "overlap_with_unlisted_existing_module_warns",
    "missing_connection_kind_name_is_reported",
    "import_selection_takes_only_new_differences",
    "refusals",
    "preflight_child_paths_only_prjpcb_document_sections",
    "preflight_child_path_resolves_against_the_prjmbd",
    "preflight_child_missing_refuses_naming_the_paths",
    "preflight_complete_project_passes",
    "preflight_offline_project_not_gated_and_not_read",
    "preflight_linked_fields_detected",
    "preflight_linked_nil_singleton_refuses",
    "preflight_linked_offline_state_refuses",
    "preflight_linked_connected_signed_out_refuses",
    "preflight_linked_signed_in_passes",
    "preflight_linked_no_reader_or_unverified_refuses",
    "preflight_sign_in_refusal_is_a_preflight_with_the_hint",
    "preflight_run_child_missing_before_any_state_read",
    "preflight_run_linked_child_refuses_without_reader",
    "preflight_run_offline_complete_passes_without_read",
    "preflight_owning_projects_match_listed_documents_only",
])
def test_multiboard_system_plan_case_passed(plan_cases, case):
    assert case in plan_cases
