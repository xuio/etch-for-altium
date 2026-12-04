"""C5 port: pin-swap plan lock blocker, native SwapPin normalization, Altium save-prompt chains and the
non-persisting swap trial."""
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
SWAP = (POC / "AnnotationSwapActions.cs").read_text()
PROMPT = (POC / "NativeSavePrompt.cs").read_text()


def _profiles():
    profiles = json.loads((ROOT / "config/dialog-structural-identities.json").read_text())["profiles"]
    return {alias: profile for profile in profiles for alias in profile["aliases"]}


def test_plan_blocks_a_locked_pad_of_the_swapped_component():
    assert SWAP.count('{ "locked", !pad.GetState_Moveable() }') == 2
    plan = SWAP[SWAP.index("private static JsonObject BuildPlan("):SWAP.index("private static void ValidateDifferentialPairSwap(")]
    assert 'owner["locked"]?.GetValue<bool>() != false' in plan
    assert '"PCB_SWAP_PAD_LOCKED"' in plan


def test_apply_and_plan_accept_native_swap_pin_normalization():
    swaps = SWAP[SWAP.index("private static JsonArray ApplySwaps("):SWAP.index("private static SwapExecution SwapExecutionRoute(")]
    assert "RT.TModificationKind.eModification_SwapPin or RT.TModificationKind.eModification_ChangePinName or RT.TModificationKind.eModification_ChangeSubPartID" in swaps
    preflight = swaps[swaps.index("NativeNormalizationPreflight("):]
    assert "ExecuteChanges" not in preflight and '{ "executed", false }' in preflight
    assert '{ "native_normalization_preflight", nativeNormalization }' in SWAP


def test_save_prompt_declares_only_audited_profiles_and_never_confirm_save_as():
    aliases = _profiles()
    assert aliases['sha256:16cf7a2931fd12d56d2527d654161b81f853f6a85ff3108753bdfdf4b853df5f']["normalized_title"] == "Unsaved Changes"
    for count, alias in ((2, "sha256:1578148bf2ea730f02d926b0e8f4ee12fc5ac173ccd4a60bf4e4d8cc8a946e42"), (4, "sha256:00cbe5b2af8c3d6d3237a9dc5c3ff5dc4bac920ff9b7ef2dbbf63ff60ce2b532")):
        assert alias in PROMPT
        assert aliases[alias]["normalized_title"] == f"Confirm Save Locally for ({count}) Modified Documents"
    assert "research-" not in PROMPT and "Confirm Save As" not in PROMPT.replace("Confirm Save As is never answered here", "")
    assert '"SAVE_PROMPT_COUNT_UNSUPPORTED"' in PROMPT
    # Every press: one declared UI Automation Invoke route.
    assert "ButtonMessage" not in PROMPT and "ExactControlMouse" not in PROMPT and "MenuItemMouse" not in PROMPT


def test_multi_document_ok_only_after_exact_rows_and_choices():
    many = PROMPT[PROMPT.index("private static JsonObject CloseMany("):PROMPT.index("private static ActionDialogPolicy.Event[] Drive(")]
    assert 'Then: new("Button", "OK", ActionDialogPolicy.ControlActivation.UiaInvoke' in many
    assert '"SAVE_PROMPT_CHOICE_MISMATCH"' in many and '"SAVE_PROMPT_TITLE_MISMATCH"' in many
    assert 'save ? "sddSaveLocally" : "sddDiscardChanges"' in many
    assert '"ObjectKind=Project"' in many
    rows = PROMPT[PROMPT.index("private static Row[] Rows("):]
    assert '"SAVE_PROMPT_DOCUMENT_SET_MISMATCH"' in rows and "ExactSet(expected" in rows
    assert ".Select(" in rows and "SetValue" not in rows and "SelectionItemPattern" not in rows  # read-only rows


def test_single_document_route_checks_exact_path_before_its_one_control():
    one = PROMPT[PROMPT.index("private static JsonObject CloseOne("):PROMPT.index("private static JsonObject CloseMany(")]
    assert 'save ? "Save" : DontSave' in one and 'RequireSingle(window, path)' in one and '"ObjectKind=Document"' in one
    assert "ForegroundLease.ShowDocument(client, document);" in one


def test_trial_never_persists_and_rolls_back_bytes():
    trial = SWAP[SWAP.index("internal static object Trial("):SWAP.index("private static void CloseProject(string path)")]
    for forbidden in ("DoSafeFileSave", "DoFileSave", "SaveModified(", "DM_SaveSingleDocument", "ApprovalAttributionActions"):
        assert forbidden not in trial, forbidden
    assert "NativeSavePrompt.Close(client, \"design.annotation_swap.trial\", initial.Project, modified, false)" in trial
    assert trial.index("ExecuteChanges(true)") < trial.index('"NETLIST_MISMATCH"') < trial.index("NativeSavePrompt.Close(") < trial.index('"SWAP_TRIAL_COLD_NETLIST_MISMATCH"')
    assert "Rollback(client, backups);" in trial and '"SWAP_TRIAL_ROLLED_BACK"' in trial
    # Live finding (test machine, 2026-10-05): without a message pump the executed change set was
    # intermittently invisible to the in-memory compile; bounded, receipted settle.
    settle = trial[trial.index('phase = "in-memory-compile";'):trial.index('"NETLIST_MISMATCH"')]
    assert "attempt <= 3" in settle
    assert settle.index("Application.DoEvents()") < settle.index("DM_ResetLastCompileTimeForAllDocuments()") < settle.index("DM_Compile()")


def test_apply_commit_through_prompt_is_opt_in():
    assert 'var saveRoute = JsonFields.String(parameters, "save_route") ?? "safe-file-save";' in SWAP
    assert 'NativeSavePrompt.Close(client, "design.annotation_swap.apply", initial.Project, modifiedRoster, true)' in SWAP


def test_rollback_closes_documents_before_the_project():
    # Live root cause (test machine 2026-10-05, primary job bd3a06cb): IWorkspace.DM_CloseProject over
    # still-open ECO-modified documents left the executed change live for that path; a same-path
    # re-plan derived the reversed delta although every byte was restored.
    rollback = SWAP[SWAP.index("private static void Rollback(IClient client, BackupEntry[] backups)"):SWAP.index("private static JsonArray VerifyRestored(")]
    assert rollback.index("SetModified(false)") < rollback.index("Close(client, path)") < rollback.index("WorkspaceActions.CloseProject(") < rollback.index("File.Copy(")


def test_trial_proves_in_memory_state_with_a_same_path_cold_replan():
    trial = SWAP[SWAP.index("internal static object Trial("):SWAP.index("private static void CloseProject(string path)")]
    assert '"discard-prompt"' in trial and 'Fault(fault, "discard-prompt");' in trial
    assert trial.index('Fault(fault, "discard-prompt");') < trial.index("NativeSavePrompt.Close(")
    # Success and rollback both run the oracle; ROLLED_BACK is never claimed on bytes alone.
    assert trial.count("ColdReplan(client, projectPath, pcbPath, operations, expectedDelta, updateMethod, expected, beforeNet)") == 2
    assert '"SWAP_TRIAL_COLD_PLAN_MISMATCH"' in trial
    catch = trial[trial.index("catch (Exception error)"):]
    assert catch.index("ColdReplan(") < catch.index('"in-memory-oracle"') < catch.index('"SWAP_TRIAL_ROLLED_BACK"')
    assert '"SWAP_TRIAL_ROLLBACK_FAILED"' in catch
    oracle = SWAP[SWAP.index("private static JsonObject ColdReplan("):SWAP.index("private static string ProjectLogsPath(")]
    assert "BuildPlan(client, cold, operations, expectedDelta, updateMethod)" in oracle and '"plan_hash_equal"' in oracle and '"netlist_equal"' in oracle


def test_apply_rollback_runs_the_same_oracle():
    apply = SWAP[SWAP.index("internal static object Apply("):SWAP.index("internal static object Trial(")]
    catch = apply[apply.rindex("catch (Exception error)"):]
    assert catch.index("Rollback(client, backups);") < catch.index("ColdReplan(") < catch.index('"in-memory-oracle"')


def test_unpersisted_eco_logs_move_into_the_transaction_backup_never_deleted():
    start = SWAP.index("private static JsonObject MoveAsideProjectLogs(")
    logs = SWAP[start:SWAP.index("\n    }\n", start)]
    assert '"Project Logs for "' in SWAP and "Directory.Move(folder, target)" in logs and "File.Move(file, destination)" in logs
    assert "Directory.Delete" not in logs and "File.Delete" not in logs
    assert SWAP.count("MoveAsideProjectLogs(projectPath, logsBefore, backups)") == 3
