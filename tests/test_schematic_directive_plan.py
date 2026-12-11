"""Execute the plugin's own Altium-free schematic directive rules (SchematicDirectivePlan.cs) through the
SchematicDirectivePlanTests table (dotnet runs the linked source): re-plan states (a converged apply re-plans as
all noop), text alignment and No ERC symbol names, the differential pair marker and No ERC suppression rules."""
import json
import os
from pathlib import Path
import shutil
import subprocess

import pytest

from dotnet_lock import project_lock

ROOT = Path(__file__).resolve().parents[1]


@pytest.fixture(scope="module")
def plan_cases():
    if not shutil.which("dotnet"):
        pytest.skip("the schematic directive table requires dotnet")
    project = ROOT / "native/managed-plugin/tools/SchematicDirectivePlanTests/SchematicDirectivePlanTests.csproj"
    with project_lock(project):  # xdist workers each run this module fixture; one dotnet build at a time (F12)
        result = subprocess.run(
            ["dotnet", "run", "--project", str(project), "--configuration", "Release", "--verbosity", "quiet",
             "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
            capture_output=True, text=True, timeout=180, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
        )
    assert result.returncode == 0, result.stdout + result.stderr
    return set(json.loads(result.stdout.strip().splitlines()[-1])["passed"])


@pytest.mark.parametrize("case", [
    "operation_state_table", "unknown_action_refused", "converged_only_when_all_noop", "port_cross_ref_process_parameters", "sheet_set_digest_order_and_case_free",
    "port_cross_ref_readback_table", "port_cross_ref_persisted_table", "port_cross_ref_restore_project_table", "changed_port_count_table",
    "alignment_round_trip", "alignment_native_names", "alignment_unknown_refused",
    "diff_pair_adds_marker", "diff_pair_keeps_rule_parameters", "diff_pair_false_refused",
    "no_erc_suppress_all", "no_erc_subset", "no_erc_all_with_subset_refused", "no_erc_empty_subset_refused",
    "no_erc_symbol_round_trip", "no_erc_symbol_unknown_refused", "rotation_quarter_turns",
    "compare_gate_clean", "compare_gate_unsaved_refused", "compare_gate_stale_refused",
    "omitted_field_non_default_is_pending", "omitted_field_default_is_noop", "apply_writes_what_compare_expects",
    "requested_field_wins", "note_fill_not_written", "unwritten_field_not_compared",
    "no_erc_whitespace_subset_is_empty", "no_erc_kinds_without_suppress_all_conflict",
    "sheet_order_project_keeps_project_order", "sheet_order_name_sorts_file_names_case_free", "sheet_order_explicit_table",
    "sheet_order_explicit_mismatch_refused", "sheet_order_unknown_or_conflict_refused", "sheet_parameters_numbering",
    "sheet_parameters_without_numbering", "sheet_parameters_conflicts_refused", "sheet_parameter_state_table", "template_state_table",
    "sync_equal_is_unchanged", "sync_both_adds_port_and_entry", "sync_one_direction_lists_the_other", "sync_io_mismatch_needs_a_winner",
    "sync_rename_keep_entry_then_noop", "sync_rename_keep_port_then_noop", "sync_rename_conflicts", "sync_new_entries_grow_the_symbol",
    "sync_full_sheet_refused_per_port", "sync_invalid_direction_and_io_from",
    "port_width_without_auto_size_is_fixed", "port_fixed_size_defaults_native_height", "port_auto_size_default_and_floor_seed",
    "port_auto_size_wide_seed_refused", "port_dimension_positive",
    "device_sheet_expected_mode", "device_sheet_read_as_hierarchical_differs", "readback_mode_from_symbol_type",
    "keeploc_update_without_at_keeps_place", "keeploc_named_fields_win", "keeploc_text_offset_round_trips",
    "keeploc_placed_matches_schmirror_live", "keeploc_text_offset_and_flags_kept", "keeploc_named_text_offset_wins",
    "keeploc_autoposition_text_follows_altium_on_new_transform", "keeploc_library_named_only_when_given",
    "keeploc_library_path_and_reference_together", "keeploc_explicit_offset_turns_autoposition_off",
    "keeploc_transform_plan_reaches_every_state", "keeploc_transform_plan_unmirrors_a_mirrored_part_first",
    "keeploc_transform_plan_unchanged_is_empty", "keeploc_transform_plan_set_only_mirror_fails_closed",
])
def test_schematic_directive_plan_case_passed(plan_cases, case):
    assert case in plan_cases
