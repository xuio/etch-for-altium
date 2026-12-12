"""DIRTYFIX6 (ruling 08:52/08:57): the closed-case SCH rollback defers the held-sheet release to the next job.

DIRTYFIX4B/5/5C released the SCH server's held sheet inside the rollback job (project cycles, force closes); all failed
live (DIRTYFIXLIVE6 39fe33bd: 3 cycles + 2 force closes, still modified). The hold only ends after the rollback job ends:
close_documents force_modified c8a7d4a1 then close_project 7b8d2a74 -> 0 modified, hash unchanged. So the rollback now
checks the sheet ONCE (no project cycle, no force close); clean -> close and the reopen probe; still modified -> a
pending-release ledger entry (full path, restored sha256, job id, project), never verified. The next job's lifecycle
preflight (force close -> project close -> reopen) or workspace.close_project (force close, then its own close)
consumes an entry only on the same path AND unchanged on-disk sha256; anything else refuses and keeps it. close_project
removes the entry only after its project close succeeded (a refused or failed close keeps it)."""

from __future__ import annotations

import json
import subprocess

from providerdata_cli import ensure_cli
from test_prior_document_focus import PLUGIN, STATE, WORKSPACE, _body


def _cli(*args: str) -> dict:
    run = subprocess.run(["dotnet", str(ensure_cli()), *args], capture_output=True, text=True, check=True)
    return json.loads(run.stdout)


def _decide(*args: str) -> str:
    return _cli("held-release-decision", *args)["held_release"]


def test_decision_table():
    # documentOpen, projectFound, projectModified, members modified
    assert _decide("--doc-open", "true", "--project", "true", "--project-modified", "false") == "not-closed-case"
    assert _decide("--doc-open", "false", "--project", "false", "--project-modified", "false") == "no-project"
    assert _decide("--doc-open", "false", "--project", "true", "--project-modified", "false") == "check-sheet"
    assert _decide("--doc-open", "false", "--project", "true", "--project-modified", "false", "--member", "false", "--member", "false") == "check-sheet"
    assert _decide("--doc-open", "false", "--project", "true", "--project-modified", "false", "--member", "false", "--member", "true") == "skip-other-modified"
    assert _decide("--doc-open", "false", "--project", "true", "--project-modified", "true") == "skip-other-modified"
    assert _decide("--doc-open", "true", "--project", "true", "--project-modified", "true", "--member", "true") == "not-closed-case"


def test_held_sheet_single_check_table():
    assert _cli("held-sheet-release", "--check", "false") == {"step": "single-check", "failed": None, "pending": False}
    assert _cli("held-sheet-release", "--check", "true") == {"step": "single-check", "failed": "HELD_SHEET_STILL_MODIFIED", "pending": True}
    assert _cli("held-sheet-release") == {"step": "single-check", "failed": "HELD_SHEET_NOT_CHECKED", "pending": False}


SHA = "ab" * 32
SHEET = "/w/p/Sheet1.SchDoc"


def _ledger(*args: str) -> dict:
    return _cli("held-release-ledger", *args)


def test_ledger_match_table():
    entry = ("--entry", f"{SHEET}|{SHA}|job-1|/w/p/P.PrjPcb")
    out = _ledger(*entry, "--consume", f"{SHEET}|{SHA.upper()}")
    assert out["matches"] == [{"path": SHEET, "match": "consume", "removed": True}] and out["remaining"] == []
    out = _ledger(*entry, "--consume", f"{SHEET}|{'cd' * 32}")
    assert out["matches"][0]["match"] == "hash-mismatch" and not out["matches"][0]["removed"] and len(out["remaining"]) == 1
    out = _ledger(*entry, "--consume", f"{SHEET}|")   # unreadable file: no sha
    assert out["matches"][0]["match"] == "hash-mismatch" and len(out["remaining"]) == 1
    out = _ledger(*entry, "--consume", f"/w/p/Other.SchDoc|{SHA}")
    assert out["matches"][0]["match"] == "path-mismatch" and len(out["remaining"]) == 1
    assert _ledger("--consume", f"{SHEET}|{SHA}")["matches"][0]["match"] == "no-entry"
    # a newer entry for the same path replaces the older one
    out = _ledger(*entry, "--entry", f"{SHEET}|{'cd' * 32}|job-2|")
    assert out["remaining"] == [{"path": SHEET, "sha256": "cd" * 32, "job": "job-2", "project": None}]


def test_a_failed_project_close_keeps_the_entry():
    out = _ledger("--entry", f"{SHEET}|{SHA}|job-1|/w/p/P.PrjPcb", "--consume", f"{SHEET}|{SHA}", "--close-fails", "true")
    assert out["matches"] == [{"path": SHEET, "match": "consume", "removed": False}] and len(out["remaining"]) == 1


def _discard() -> str:
    return _body(WORKSPACE, "internal static bool DiscardHeldDocument(IClient client, string path, List<string>? trace, out bool? reopenModified, out object? heldRelease)")


def _release() -> str:
    return _body(WORKSPACE, "private static (string Decision, bool Failed, object Diag) ReleaseHeldSheet(IClient client, string path, List<string>? trace)")


def _consume() -> str:
    return _body(WORKSPACE, "internal static (List<string> Completed, List<object> Results, List<string> Deferred) ConsumeHeldReleases(IClient client, IEnumerable<string> modifiedPaths, bool reopenProject)")


def test_the_release_runs_after_the_discard_and_before_any_reopen():
    discard = _discard()
    release = discard.index("ReleaseHeldSheet(client, path, trace)")
    assert discard.index("ServerModuleDocumentWalk.At(client, path)") < release < discard.index("IClientHelper.OpenDocument(client, \"SCH\", path)")
    stop = discard[release:discard.index("LifecycleRecovery.ReopenProbe(")]
    assert "release.Failed" in stop and "return false;" in stop and "heldRelease = release.Diag" in stop
    assert "tries: release.Decision == \"check-sheet\" ? 1 : 3" in discard


def test_the_rollback_checks_once_with_no_cycle_and_writes_the_ledger_when_still_modified():
    body = _release()
    for cycle in ("DM_CloseProject(", "DM_OpenProject(", "ForceModifiedClose(", "CycleProject", "for (; ; )", "SetModified"):
        assert cycle not in body, cycle
    for save in ("DoSafeFileSave", "DoFileSave", "DM_SaveProject"):
        assert save not in body, save
    skip = body.index("if (decision == \"skip-other-modified\")")
    check = body.index("bool? modified = sheetDocument?.GetModified();")
    record = body.index("HeldReleaseLedger.Shared.Record(pending = new HeldReleaseEntry(full, restoredSha.ToLowerInvariant(), HeldReleaseLedger.CurrentJobId() ?? \"unknown\", projectPath));")
    assert skip < check < record
    assert "if (modified == true && DocumentLifecycleCore.TryFileSha256(path) is { } restoredSha)" in body
    assert "var failed = LifecycleRecovery.HeldSheetCheck(modified);" in body and "return (decision, failed is not null, diag);" in body
    assert "step = \"single-check\"" in body and "LifecycleRecovery.HeldReleasePendingHint" in body
    assert body.count("SchSheetHeld(path)") == 1   # lookup diag only


def test_consume_order_force_close_then_project_close_then_reopen():
    body = _consume()
    match = body.index("LifecycleRecovery.HeldReleaseMatch(HeldReleaseLedger.Shared.Entries, path, DocumentLifecycleCore.TryFileSha256(path)?.ToLowerInvariant())")
    other = body.index("results.Add(Refused(\"other-modified\"")
    force = body.index("ForceModifiedClose(client, sheet, path)")
    close = body.index("workspace.DM_CloseProject(projectPath);")
    reopen = body.index("workspace.DM_OpenProject(projectPath, true)")
    remove = body.index("HeldReleaseLedger.Shared.Remove(path);")
    assert match < other < force < close < reopen < remove
    assert "if (match is \"no-entry\" or \"path-mismatch\")\n                continue;" in body
    assert "if (match != \"consume\")\n            {\n                results.Add(Refused(match));" in body
    assert "results.Add(Refused(\"still-modified\", steps));" in body and "results.Add(Refused(\"error\", error.Message));" in body
    for save in ("DoSafeFileSave", "DoFileSave", "DM_SaveProject"):
        assert save not in body, save


def test_close_project_removes_the_entry_only_after_its_close_succeeded():
    body = _consume()
    assert "if (reopenProject)\n                    HeldReleaseLedger.Shared.Remove(path);\n                else\n                    deferred.Add(path);" in body
    assert "if (deferred.Any(item => LifecycleRecovery.SamePath(item, stale.SheetPath)))\n                continue;" in body
    close = _body(WORKSPACE, "internal static object CloseProject(")
    consume = close.index("ConsumeHeldReleases(client, memberStates.Where(member => member.Modified).Select(member => member.Path), reopenProject: false)")
    refuse = close.index("\"UNSAVED_DOCUMENT_CHANGES\"")
    closing = close.index("workspace.DM_CloseProject(path);")
    failed = close.index("\"PROJECT_CLOSE_FAILED\"")
    remove = close.index("foreach (var released in heldRelease.Deferred)\n            HeldReleaseLedger.Shared.Remove(released);")
    assert consume < refuse < closing < failed < remove
    assert "held_release_completed = heldRelease.Completed.ToArray()" in close[remove:]


def test_lifecycle_preflight_consumes_with_reopen():
    lifecycle = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
    assert "WorkspaceActions.ConsumeHeldReleases(client, initial.Values.Where(value => value.Modified).Select(value => value.Path), reopenProject: true)" in lifecycle
    assert "Etch.ProviderData.HeldReleaseLedger.CurrentJobId = () => CurrentJobId;" in lifecycle
    assert "held_release_completed = heldRelease.Completed.ToArray()" in lifecycle


def test_rollback_diag_carries_held_release_for_every_outcome():
    reload = STATE[STATE.index("internal bool ReloadRestored("):]
    reload = reload[:reload.index("\n        }\n\n")]
    assert "HeldRelease = release" in reload and "HeldReleaseDecision(true," in reload
    diag = STATE[STATE.index("internal object RollbackDiag("):]
    diag = diag[:diag.index("\n        }\n")]
    assert diag.count("held_release = HeldRelease") == 2 and "new { action = \"not-run\" }" in diag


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
