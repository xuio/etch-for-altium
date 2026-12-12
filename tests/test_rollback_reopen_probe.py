"""DIRTYFIX3: the closed-case SCH rollback proves itself with the next job's own observation (a reopen).

DIRTYFIXLIVE2 (par4 gen 9 on 3c139b35): union/snippet/block/schematic.apply closed-case rollbacks replied
rollback_verified=true, yet the next job's open of the SchDoc found it modified (MODIFIED_JOB_DOCUMENT_NOT_CLOSED +
JOB_DOCUMENT_REMAINED_OPEN) and close_project refused UNSAVED_DOCUMENT_CHANGES. The edit and readback run on the SCH
server's own sheet (ISch_ServerInterfaceHelper.GetSchDocumentByPath), which neither the client lookup nor the
server-module walk lists after the client close, while a later client open binds to it again. So the closed case is
verified only when a reopen at the path shows a clean document (then closed clean); a modified reopen is reloaded from
the restored file, cleared and closed again (the force_modified steps that cleared it live), up to 3 tries."""
from __future__ import annotations

import json
import subprocess

from providerdata_cli import ensure_cli
from test_prior_document_focus import PLUGIN, STATE, WORKSPACE, _body


def _verified(reloaded: bool, was_open: bool, client: str, held: list[bool], reopen: str | None) -> bool:
    args = ["dotnet", str(ensure_cli()), "rollback-verified", "--reloaded", str(reloaded).lower(),
            "--was-open", str(was_open).lower(), "--client", client]
    for value in held:
        args += ["--held", str(value).lower()]
    if reopen is not None:
        args += ["--reopen", reopen]
    run = subprocess.run(args, capture_output=True, text=True, check=True)
    return json.loads(run.stdout)["rollback_verified"]


def test_a_modified_or_missing_reopen_is_never_verified_in_the_closed_case():
    # DIRTYFIXLIVE2: client absent, no held copy modified, but the reopen comes back modified
    assert _verified(True, False, "absent", [], "modified") is False
    assert _verified(True, False, "absent", [False], "modified") is False
    assert _verified(True, False, "absent", [], "none") is False
    assert _verified(True, False, "absent", [False], "clean") is True
    # the earlier checks still hold with a clean reopen
    assert _verified(True, False, "absent", [True], "clean") is False
    assert _verified(True, False, "clean", [], "clean") is False
    assert _verified(False, False, "absent", [], "clean") is False


def test_the_open_case_ignores_the_reopen_probe():
    assert _verified(True, True, "clean", [False], "none") is True
    assert _verified(True, True, "modified", [True], "clean") is False


def test_discard_reopens_the_path_and_proves_it_clean():
    discard = _body(WORKSPACE, "internal static bool DiscardHeldDocument(IClient client, string path, List<string>? trace, out bool? reopenModified, out object? heldRelease)")
    probe = discard.index("IClientHelper.OpenDocument(client, \"SCH\", path)")
    assert discard.index("ServerModuleDocumentWalk.At(client, path)") < probe
    after = discard[probe:]
    # DIRTYFIX4: the flag of the reopened sheet drives LifecycleRecovery.ReopenProbe; a modified one is force-closed.
    assert "return reopened?.GetModified()" in after and "out reopenModified" in after
    assert after.index("ForceModifiedClose(client,") < after.rindex("ProjectScaffoldActions.CloseDiscarding(client, reopened!)")
    assert "DoSafeFileSave" not in discard and "DoFileSave" not in discard


def test_rollback_verified_requires_a_clean_reopen_for_a_closed_schdoc():
    reload = STATE[STATE.index("internal bool ReloadRestored("):]
    reload = reload[:reload.index("\n        }\n")]
    assert "WorkspaceActions.DiscardHeldDocument(client, Path, Trace, out var reopen, out var release)" in reload
    assert "ReopenModified = reopen" in reload
    verified = STATE[STATE.index("internal bool RollbackVerified("):]
    verified = verified[:verified.index("\n        }\n")]
    assert "ReopenModified" in verified and "LifecycleRecovery.RollbackVerified(" in verified


def test_every_sch_rollback_reply_carries_rollback_diag_after_the_verdict():
    for name, code in (("SchematicUnionActions.cs", "SCH_UNION_APPLY_ROLLED_BACK"), ("SnippetActions.cs", "SNIPPET_PLACE_ROLLED_BACK"),
                       ("ReusableBlockActions.cs", "SCHEMATIC_BLOCK_APPLY_ROLLED_BACK"), ("SchematicActions.cs", "SCHEMATIC_APPLY_ROLLED_BACK")):
        text = (PLUGIN / name).read_text(encoding="utf-8")
        reply = text[text.index(f"\"{code}\""):]
        reply = reply[:reply.index("});")]
        assert "rollback_diag = priorDoc.RollbackDiag(client)" in reply, name
    diag = STATE[STATE.index("internal object RollbackDiag("):]
    diag = diag[:diag.index("\n        }\n")]
    for field in ("module", "key", "modified", "open", "reopen_modified", "trace"):
        assert f"{field} =" in diag or f"\"{field}\"" in diag, field
    assert "ServerModuleDocumentWalk.All(client)" in diag and "catch" in diag


# DIRTYFIX4 (DIRTYFIXLIVE3, par4 gen 11 on 3b0c4932: closed case of all 4 SCH methods still dirty; rollback_diag
# "reopen 0/1/2: modified=true", clear/reload/clear/close does nothing; a close_documents force_modified close AFTER
# the probe reopened the sheet did clear it). The reopen probe now runs that same force_modified routine on the
# reopened document and reopens once more to verify; verified only on a clean final reopen.

def _probe(*args: str) -> dict:
    run = subprocess.run(["dotnet", str(ensure_cli()), "reopen-probe", *args], capture_output=True, text=True, check=True)
    return json.loads(run.stdout)


def test_a_sheet_modified_until_a_force_close_is_force_closed_then_verified_by_a_clean_reopen():
    # The live pattern: every reopen is modified until the force_modified close runs on the reopened document.
    result = _probe("--initial", "modified", "--force-clears", "true")
    assert result["verified"] is True and result["reopen_modified"] is False
    assert result["force_closes"] == 1 and result["reopens"] == 2
    assert result["trace"] == ["reopen 0: modified=true", "force close 0: ok", "reopen 1: modified=false"]


def test_a_force_close_that_does_not_clear_is_never_verified_and_leaves_nothing_open():
    result = _probe("--initial", "modified", "--force-clears", "false")
    assert result["verified"] is False and result["reopen_modified"] is True
    assert result["reopens"] == 3 and result["force_closes"] == 3
    assert result["trace"][-1] == "force close 2: ok"


def test_a_failed_force_close_or_open_stops_unverified():
    failed = _probe("--initial", "modified", "--force-clears", "true", "--force-note", "SCHDOC_RELOAD_FAILED")
    assert failed["verified"] is False and failed["trace"] == ["reopen 0: modified=true", "force close 0: SCHDOC_RELOAD_FAILED"]
    unopened = _probe("--initial", "modified", "--open-fails", "true")
    assert unopened["verified"] is False and unopened["reopen_modified"] is None and unopened["trace"] == ["reopen 0: open failed"]


def test_a_clean_first_reopen_needs_no_force_close():
    result = _probe("--initial", "clean", "--force-clears", "true")
    assert result["verified"] is True and result["force_closes"] == 0 and result["trace"] == ["reopen 0: modified=false"]


def test_discard_uses_the_close_documents_force_modified_routine_on_the_reopened_sheet():
    discard = _body(WORKSPACE, "internal static bool DiscardHeldDocument(IClient client, string path, List<string>? trace, out bool? reopenModified, out object? heldRelease)")
    assert "LifecycleRecovery.ReopenProbe(" in discard
    assert "ForceModifiedClose(client," in discard
    close = WORKSPACE[WORKSPACE.index("JsonFields.Only(parameters, \"workspace.close_documents params\""):]
    close = close[:close.index("return new")]
    assert "ForceModifiedClose(client, document, path)" in close
    routine = _body(WORKSPACE, "internal static ForceCloseFailure? ForceModifiedClose(IClient client, IServerDocument document, string path)")
    assert "ReloadFromDisk(client, \"SCH\", path)" in routine and "ProjectScaffoldActions.CloseDiscarding(client, document)" in routine
    assert "DoSafeFileSave" not in discard + routine and "DoFileSave" not in discard + routine
