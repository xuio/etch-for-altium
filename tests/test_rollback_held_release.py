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
    assert close < reopen < body.index("ProjectLoadTransient.Clear(client, project, projectPath!, false, projectHash,")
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
# and modified; the reopen probe bound it again). DIRTYFIX5C (DIRTYFIXLIVE5 f91219ae: GetSchDocumentByPath saw nothing
# after the client close, so the DIRTYFIX5B force close gated on it never ran): the release is driven by the reopened
# sheet's modified flag, DIRTYPROBE1 candidate 1 order (force close, THEN project close + reopen), at most 2 force
# cycles; the lookup is a diag field only; only a final clean check may verify.
def _sheet(*args: str) -> dict:
    run = subprocess.run(["dotnet", str(ensure_cli()), "held-sheet-release", *args], capture_output=True, text=True, check=True)
    return json.loads(run.stdout)


def _checks(*values: str) -> list[str]:
    return [arg for value in values for arg in ("--check", value)]


def test_held_sheet_release_table():
    assert _sheet(*_checks("false")) == {"step": "project-cycle", "failed": None, "force_cycle": False}
    assert _sheet(*_checks("true")) == {"step": "project-cycle", "failed": "HELD_SHEET_STILL_MODIFIED", "force_cycle": True}
    assert _sheet(*_checks("true", "false")) == {"step": "force-cycle-1", "failed": None, "force_cycle": False}
    assert _sheet(*_checks("true", "true")) == {"step": "force-cycle-1", "failed": "HELD_SHEET_STILL_MODIFIED", "force_cycle": True}
    assert _sheet(*_checks("true", "true", "false")) == {"step": "force-cycle-2", "failed": None, "force_cycle": False}
    # at most 2 force cycles: still modified after the second = failed, no third cycle
    assert _sheet(*_checks("true", "true", "true")) == {"step": "force-cycle-2", "failed": "HELD_SHEET_STILL_MODIFIED", "force_cycle": False}
    assert _sheet(*_checks("true"), "--force-close-failure", "DOCUMENT_DISCARD_FAILED") == {"step": "force-cycle-1", "failed": "HELD_SHEET_FORCE_CLOSE_FAILED", "force_cycle": False}
    assert _sheet() == {"step": "project-cycle", "failed": "HELD_SHEET_NOT_CHECKED", "force_cycle": False}


def _release() -> str:
    return _body(WORKSPACE, "private static (string Decision, bool Failed, object Diag) ReleaseHeldSheet(IClient client, string path, List<string>? trace)")


def test_the_release_is_driven_by_the_reopened_sheet_in_dirtyprobe1_order():
    body = _release()
    skip = body.index("skipped = \"other_modified\"")
    cycle = body[body.index("string? CycleProject(string label)"):body.index("object Lookup() =>")]
    close = cycle.index("workspace.DM_CloseProject(projectPath!)")
    assert close < cycle.index("workspace.DM_OpenProject(projectPath!, true)") < cycle.index("foreach (var member in members)")
    assert body.count("workspace.DM_CloseProject(") == 1 and body.count("workspace.DM_OpenProject(") == 1
    first = body.index("if (CycleProject(\"cycle 0:\") is { } cycleFailure)")
    loop = body[first:body.index("var sheet = LifecycleRecovery.HeldSheetRelease(checks, forceCloseFailure);")]
    opened = loop.index("IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, \"SCH\", path)")
    check = loop.index("var modified = sheetDocument.GetModified();")
    decide = loop.index("LifecycleRecovery.HeldSheetForceCycle(checks, forceCloseFailure)")
    force = loop.index("ForceModifiedClose(client, sheetDocument, path)")
    again = loop.index("CycleProject($\"cycle {checks.Count}:\")")
    # skip-other-modified first (nothing closed); project cycle; open + check; force close THEN project cycle; loop re-checks
    assert skip < first and opened < check < decide < force < again and "for (; ; )" in loop
    # raw flag: no load-transient clearing on the sheet itself
    assert "SetModified" not in loop and "OpenedModifiedRefusal" not in loop


def test_the_lookup_is_diag_only():
    body = _release()
    assert body.count("SchSheetHeld(path)") == 2
    assert "var lookupBeforeClose = SchSheetHeld(path);" in body and "lookupAfterClose ??= SchSheetHeld(path);" in body
    for gate in ("if (lookupBeforeClose", "if (lookupAfterClose", "lookupBeforeClose ? ", "lookupAfterClose ? ", "lookupBeforeClose)", "lookupAfterClose)"):
        assert gate not in body, gate
    assert "path_form = string.Equals(path, full, StringComparison.Ordinal) ? \"full\" : \"as-given\"" in body
    assert "lookup = Lookup()" in body


def test_a_sheet_still_modified_fails_the_release_so_the_rollback_is_never_verified():
    body = _release()
    assert "var failed = sheet.Failed ?? (stillModified.Count > 0 ? \"MEMBER_REOPENED_MODIFIED\" : null);" in body
    assert "return (decision, failed is not null, diag);" in body
    assert "sheet = sheetDiag" in body and "hint = sheet.Failed is null ? null : LifecycleRecovery.HeldSheetStillModifiedHint" in body
    from test_prior_document_focus import PLUGIN
    lifecycle = (PLUGIN.parent / "Etch.ProviderData" / "LifecycleRecovery.cs").read_text(encoding="utf-8")
    assert "public const int HeldSheetMaxForceCycles = 2;" in lifecycle
    assert "workspace.close_documents force_modified" in lifecycle and "then workspace.close_project" in lifecycle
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
