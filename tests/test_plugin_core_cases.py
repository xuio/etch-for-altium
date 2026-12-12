"""Execute the plugin's own Altium-free cores through the PluginCoreTests table (same pattern as
test_activebom_plan: dotnet runs the linked source). IPC: the batch takes the exclusive lease before the empty-folder
check; a failed or canceled run removes only what it produced since it started (expected PcbLibs, *.htm* reports,
STEP Models), keeps and lists everything else, and leaves links and their targets untouched. Cases that cannot run on
this host (no symlink rights) are reported as skipped. BOM: bom.validate reads etch's own bom.export JSON as well as
CSV and refuses a grouped export clearly."""
import json
import os
from pathlib import Path
import shutil
import subprocess

import pytest

from dotnet_lock import project_lock

ROOT = Path(__file__).resolve().parents[1]


@pytest.fixture(scope="module")
def core_cases():
    if not shutil.which("dotnet"):
        pytest.skip("the plugin core table requires dotnet")
    project = ROOT / "native/managed-plugin/tools/PluginCoreTests/PluginCoreTests.csproj"
    with project_lock(project):
        result = subprocess.run(
            ["dotnet", "run", "--project", str(project), "--configuration", "Release", "--verbosity", "quiet",
             "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
            capture_output=True, text=True, timeout=180, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
        )
    assert result.returncode == 0, result.stdout + result.stderr
    report = json.loads(result.stdout.strip().splitlines()[-1])
    skipped = {entry.split(": ", 1)[0]: entry for entry in report["skipped"]}
    return set(report["passed"]), skipped


@pytest.mark.parametrize("case", [
    "compare_guard_hashes_all_project_files", "compare_guard_restores_rewritten_structure",
    "compare_guard_removes_created_side_file", "compare_guard_other_changed_file_fails",
    "compare_guard_two_projects_sidecars_by_stem",
    "compare_closes_only_projects_it_opened", "compare_opened_by_action_distinct_same_project",
    "ipc_begin_run_takes_lease_before_empty_check", "ipc_begin_run_empty_directory_keeps_lease",
    "ipc_begin_run_probe_only_skips_empty_check", "ipc_failed_run_output_removed",
    "ipc_retry_precondition_satisfied_after_cleanup", "ipc_foreign_entries_kept_and_listed",
    "ipc_entries_older_than_run_kept", "ipc_missing_directory_is_noop", "ipc_links_kept_not_followed",
    "ipc_undeletable_entry_reported", "ipc_sample_entries_sorted_and_limited",
    "ipc_wait_for_quiet_waits_for_late_writes", "ipc_wait_for_quiet_waits_while_busy",
    "ipc_wait_for_quiet_gives_up_at_limit", "ipc_own_assets_folder_removed_foreign_assets_kept",
    "bom_grouped_export_refused_clearly", "bom_empty_ungrouped_export_still_empty",
    "bom_export_json_has_default_columns", "bom_export_json_rows_carry_values", "bom_json_detected_without_extension",
    "bom_pascal_case_json_maps_to_snake_case", "bom_foreign_json_refused", "bom_invalid_json_refused", "bom_csv_unchanged",
    "bom_csv_unterminated_quote_refused", "bom_export_hash_equals_diff_before_hash", "bom_file_hash_covers_bom_bytes",
    "bom_csv_export_hash_is_file_bytes",
    "cmplib_create_publishes_after_readback", "cmplib_create_existing_target_refused_untouched",
    "cmplib_create_readback_mismatch_deletes_temp", "cmplib_create_late_target_kept_not_replaced",
    "cmplib_create_save_false_deletes_temp", "cmplib_create_save_throw_deletes_temp",
    "cmplib_create_save_true_without_file_fails", "cmplib_create_load_failed_deletes_temp",
    "cmplib_create_missing_out_dir_refused", "cmplib_create_if_absent_only_true", "cmplib_create_name_must_be_plain_cmplib",
    "cmplib_create_components_validated", "cmplib_create_readback_compare_rules",
    "reopen_keeps_operator_project_documents_in_order", "reopen_leaves_job_opened_documents_closed",
    "reopen_skips_foreign_and_excluded_documents", "reopen_lists_documents_still_closed",
    "reopen_never_lists_the_project_file",
    "schdoc_content_hash_equal_across_volatile_ids", "schdoc_content_hash_sees_real_changes",
    "schdoc_content_hash_not_cfb_is_null",
    "route_removal_duplicates_take_one_native_each", "route_removal_kept_overlap_survives",
    "route_removal_overlapping_pair_both_removed", "route_removal_merged_member_takes_its_pieces",
    "route_removal_missing_member_is_empty",
    "held_mismatch_drop_on_close_same_project", "held_mismatch_drop_on_close_member_sheet",
    "held_mismatch_kept_on_close_other_project", "held_mismatch_drop_on_write_saved_clean",
    "held_mismatch_kept_on_write_any_condition_missing",
    "harness_type_label_default_sits_above_top_left_with_autoposition", "harness_type_label_default_gap_is_100_mil",
    "harness_type_label_explicit_ir_location_wins", "harness_type_label_update_keeps_offset_and_autoposition",
    "harness_type_label_update_repairs_factory_origin_label",
    "project_lookup_free_documents_is_not_a_project", "project_lookup_project_files_accepted",
    "project_lookup_misnamed_project_field_named",
    "backups_dry_run_lists_older_keeps_all_files", "backups_delete_keeps_newest_per_document",
    "backups_keep_two_and_other_entries_listed", "backups_referenced_by_journal_receipt_or_protect_are_kept",
    "backups_unreferenced_still_deleted_beside_referenced", "backups_refusals_keep_zero_inside_backups_missing",
    "backups_no_folder_is_noop", "backups_link_root_refused_link_file_kept",
    "enum_canonical_exact_and_case_insensitive", "enum_canonical_unknown_lists_valid_values",
    "enum_canonical_case_only_clash_refused",
])
def test_plugin_core_case_passed(core_cases, case):
    passed, skipped = core_cases
    if case in skipped:
        pytest.skip(skipped[case])
    assert case in passed


def test_ipc_batch_cleans_failed_run_before_releasing_lease():
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/IpcFootprintActions.cs").read_text(encoding="utf-8")
    finally_block = source.split("ended.Status is \"failed\" or \"canceled\"", 1)[1].split("TrimSessions();", 1)[0]
    assert "IpcOutputCleanup.CleanFailedRun(request.OutputDirectory, ownedLibraries, runStart.StartedUtc)" in finally_block
    assert finally_block.index("CleanFailedRun") < finally_block.index("lease.Dispose()")
    # Altium keeps writing after its dialog closed: settle first, publish the terminal status only after cleanup.
    assert finally_block.index("IpcOutputCleanup.WaitForQuiet(") < finally_block.index("CleanFailedRun")
    assert finally_block.index("CleanFailedRun") < finally_block.index("Sessions[sessionId] = ended;") < finally_block.index("lease.Dispose()")
    run_block = source.split("var observation = driver.Run();", 1)[1].split("finally", 1)[0]
    assert "Sessions[sessionId] =" not in run_block
    # The empty check happens inside BeginRun, after the lease (behaviour covered by the core cases above); the
    # handler throws the refusal itself so the error stays in the action's catalogued errors.
    assert source.index("IpcOutputCleanup.BeginRun(") < source.index('"IPC_OUTPUT_DIRECTORY_NOT_EMPTY"') < source.index("runStart.Lease!")
    assert "IpcOutputCleanup.BeginRun(request.OutputDirectory, request.ProbeOnly, () => AutomationModule.BeginExclusiveOperation(\"ipc-native-batch\"))" in source
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert "IpcOutputCleanup.cs" in worker


def test_bom_validate_reads_through_table_reader():
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/BomValidationActions.cs").read_text(encoding="utf-8")
    assert "BomTableReader.Read(bomPath)" in source and "ReadCsv(" not in source
    assert "BomTableReader.cs" in (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")


def test_bom_file_hashes_are_file_bytes_everywhere():
    """bom.export sha256 and bom.diff before_sha256/after_sha256 hash the file bytes through one helper; the canonical
    content hash has its own name."""
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/BomActions.cs").read_text(encoding="utf-8")
    diff = source.split("internal static object Diff(", 1)[1].split("internal static", 1)[0]
    assert "before_sha256 = beforeFileSha256," in diff and "after_sha256 = afterFileSha256," in diff
    assert "before_content_sha256 = CanonicalJson.Hash(before)," in diff
    assert "BomFileHash.LoadJson(path)" in source and "private static string Hash(string path) => BomFileHash.Sha256(path);" in source
    assert "sha256 = Hash(output)," in source and "SHA256.HashData" not in source
    assert "BomFileHash.cs" in (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
