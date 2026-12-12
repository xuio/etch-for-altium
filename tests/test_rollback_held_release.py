"""DIRTYFIX4B: the closed-case SCH rollback releases the SCH server's held sheet by a project cycle (ruling B).

DIRTYDIAG1 (par4 gen 11 on 3b0c4932): after a closed-case rollback the server keeps the rolled-back sheet in memory,
flagged modified; no action clears it while its project stays open (a force close after a reopen did not either), and
ISch_ServerInterface has no release. close_project does, and only when no reopen has bound the sheet again. So after the
discard passes and before the reopen probe, the open project holding the sheet is closed and reopened (unless another
member or the project file is modified: then nothing is closed and the rollback is not verified), the members that were
open are opened again, and one reopen probe proves the sheet clean. rollback_diag.held_release reports every outcome."""
from __future__ import annotations

import json
import subprocess

from providerdata_cli import ensure_cli
from test_prior_document_focus import STATE, WORKSPACE, _body


def _decide(*args: str) -> str:
    run = subprocess.run(["dotnet", str(ensure_cli()), "held-release-decision", *args], capture_output=True, text=True, check=True)
    return json.loads(run.stdout)["held_release"]


def test_decision_table():
    # documentOpen, projectFound, projectModified, members modified
    assert _decide("--doc-open", "true", "--project", "true", "--project-modified", "false") == "not-closed-case"
    assert _decide("--doc-open", "false", "--project", "false", "--project-modified", "false") == "no-project"
    assert _decide("--doc-open", "false", "--project", "true", "--project-modified", "false") == "cycle-project"
    assert _decide("--doc-open", "false", "--project", "true", "--project-modified", "false", "--member", "false", "--member", "false") == "cycle-project"
    assert _decide("--doc-open", "false", "--project", "true", "--project-modified", "false", "--member", "false", "--member", "true") == "skip-other-modified"
    assert _decide("--doc-open", "false", "--project", "true", "--project-modified", "true") == "skip-other-modified"
    # an open job document never cycles, whatever the project state
    assert _decide("--doc-open", "true", "--project", "true", "--project-modified", "true", "--member", "true") == "not-closed-case"


def _discard() -> str:
    return _body(WORKSPACE, "internal static bool DiscardHeldDocument(IClient client, string path, List<string>? trace, out bool? reopenModified, out object? heldRelease)")


def test_the_release_runs_after_the_discard_and_before_any_reopen():
    discard = _discard()
    release = discard.index("ReleaseHeldSheet(client, path, trace)")
    assert discard.index("ServerModuleDocumentWalk.At(client, path)") < release < discard.index("IClientHelper.OpenDocument(client, \"SCH\", path)")
    # a skip or a failed cycle stops before the probe, unverified; a cycle is probed once
    stop = discard[release:discard.index("LifecycleRecovery.ReopenProbe(")]
    assert "release.Failed" in stop and "return false;" in stop and "heldRelease = release.Diag" in stop
    assert "tries: release.Decision == \"cycle-project\" ? 1 : 3" in discard


def test_the_cycle_never_saves_and_reopens_like_open_project():
    body = _body(WORKSPACE, "private static (string Decision, bool Failed, object Diag) ReleaseHeldSheet(IClient client, string path, List<string>? trace)")
    assert "LifecycleRecovery.HeldReleaseDecision(false, holder is not null, projectModified," in body
    skip = body[body.index("if (decision == \"skip-other-modified\")"):body.index("workspace.DM_CloseProject(")]
    assert "skipped = \"other_modified\"" in skip and "DocumentLifecycleCore.ProjectCloseModified(" in skip and "LifecycleRecovery.HeldReleaseSkipHint" in skip
    close = body.index("workspace.DM_CloseProject(projectPath!)")
    reopen = body.index("workspace.DM_OpenProject(projectPath!, true)")
    assert close < reopen < body.index("ProjectLoadTransient.Clear(client, reopenedProject, projectPath!, false, projectHash,")
    assert "OpenShownDocument(client, member.Kind, member.Path, hideOthers: false)" in body
    assert "DocumentLifecycleCore.OpenedModifiedRefusal(" in body and "catch (Exception error)" in body
    for save in ("DoSafeFileSave", "DoFileSave", "DM_SaveProject"):
        assert save not in body, save


def test_rollback_diag_carries_held_release_for_every_outcome():
    reload = STATE[STATE.index("internal bool ReloadRestored("):]
    reload = reload[:reload.index("\n        }\n\n")]
    assert "HeldRelease = release" in reload and "HeldReleaseDecision(true," in reload
    diag = STATE[STATE.index("internal object RollbackDiag("):]
    diag = diag[:diag.index("\n        }\n")]
    assert diag.count("held_release = HeldRelease") == 2 and "new { action = \"not-run\" }" in diag


# DIRTYFIX5 (DIRTYFIXLIVE4 023a81ae/e8e98590: DM_CloseProject + DM_OpenProject in one job left the SCH server's sheet held
# and modified; the reopen probe bound it again). DIRTYFIX5B, order per DIRTYPROBE1 (a force close alone, project open,
# left it held; a force close FOLLOWED BY the project close cleared it): a sheet the SCH server returns for the path is
# force-closed as close_documents force_modified does, THEN the project is closed and the path looked up again; only a
# released sheet may verify.
def _sheet(*args: str) -> dict:
    run = subprocess.run(["dotnet", str(ensure_cli()), "held-sheet-release", *args], capture_output=True, text=True, check=True)
    return json.loads(run.stdout)


def test_held_sheet_release_table():
    assert _sheet("--held-before-close", "false", "--held-after-close", "false") == {"step": "project-close", "failed": None}
    assert _sheet("--held-before-close", "false", "--held-after-close", "true") == {"step": "project-close", "failed": "HELD_SHEET_STILL_HELD"}
    assert _sheet("--held-before-close", "true", "--held-after-close", "false") == {"step": "force-close", "failed": None}
    assert _sheet("--held-before-close", "true", "--held-after-close", "true") == {"step": "force-close", "failed": "HELD_SHEET_STILL_HELD"}
    assert _sheet("--held-before-close", "true", "--force-close-failure", "DOCUMENT_DISCARD_FAILED", "--held-after-close", "false") == {"step": "force-close", "failed": "HELD_SHEET_FORCE_CLOSE_FAILED"}


def _release() -> str:
    return _body(WORKSPACE, "private static (string Decision, bool Failed, object Diag) ReleaseHeldSheet(IClient client, string path, List<string>? trace)")


def test_the_held_sheet_is_force_closed_before_the_project_close_and_looked_up_before_the_reopen():
    body = _release()
    skip = body.index("skipped = \"other_modified\"")
    first = body.index("var heldBeforeClose = SchSheetHeld(path);")
    force = body.index("ForceModifiedClose(client, bound, path)")
    close = body.index("workspace.DM_CloseProject(projectPath!)")
    second = body.index("var heldAfterClose = SchSheetHeld(path);")
    outcome = body.index("LifecycleRecovery.HeldSheetRelease(heldBeforeClose, forceCloseFailure, heldAfterClose)")
    reopen = body.index("workspace.DM_OpenProject(projectPath!, true)")
    # DIRTYPROBE1 order: skip-other-modified first (nothing closed), force close, THEN project close, lookup, reopen
    assert skip < first < force < close < second < outcome < reopen
    assert body.count("workspace.DM_CloseProject(") == 1 and body.count("SchSheetHeld(path)") == 2
    # the force close runs only for a held sheet; the project is reopened whatever the sheet outcome
    assert "if (heldBeforeClose)" in body[first:force]
    assert "return" not in body[force:close] and "return" not in body[outcome:reopen]


def test_a_sheet_still_held_fails_the_release_so_the_rollback_is_never_verified():
    body = _release()
    assert "var failed = sheet.Failed ?? (stillModified.Count > 0 ? \"MEMBER_REOPENED_MODIFIED\" : null);" in body
    assert "return (decision, failed is not null, diag);" in body
    assert "sheet = sheetDiag" in body
    # a failed release stops DiscardHeldDocument before the probe, unverified
    discard = _discard()
    assert "|| release.Failed)\n            return false;" in discard


def test_the_sheet_lookup_is_the_sch_servers_and_read_only():
    body = _body(WORKSPACE, "private static bool SchSheetHeld(string path)")
    assert "SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) is null" in body
    assert "return true;" in body and "attempt == 2" in body   # unreadable or still there after 3 looks = held
    for write in ("DoSafeFileSave", "DoFileSave", "SetModified", "CloseDocument", "DoFileLoad"):
        assert write not in body, write


def test_set_sheet_and_pin_swap_rollbacks_carry_rollback_diag():
    from test_prior_document_focus import PLUGIN
    sheet = (PLUGIN / "SchematicDocumentActions.cs").read_text(encoding="utf-8")
    sheet = sheet[sheet.index("\"SHEET_FORMAT_ROLLED_BACK\""):]
    assert "rollback_diag = priorDoc.RollbackDiag(client)" in sheet[:sheet.index("});")]
    swap = (PLUGIN / "SchematicPinSwapGroupActions.cs").read_text(encoding="utf-8")
    swap = swap[swap.index("\"PIN_SWAP_GROUP_APPLY_ROLLED_BACK\""):]
    assert "rollback_diag = priorDoc.RollbackDiag(client)" in swap[:swap.index("});")]
