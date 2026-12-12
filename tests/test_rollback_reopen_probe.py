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
    discard = _body(WORKSPACE, "internal static bool DiscardHeldDocument(IClient client, string path, List<string>? trace, out bool? reopenModified)")
    probe = discard.index("IClientHelper.OpenDocument(client, \"SCH\", path)")
    assert discard.index("ServerModuleDocumentWalk.At(client, path)") < probe
    after = discard[probe:]
    assert "reopenModified = reopened.GetModified()" in after
    assert after.index("reopened.DoFileLoad()") < after.rindex("ProjectScaffoldActions.CloseDiscarding(client, reopened)")
    assert "DoSafeFileSave" not in discard and "DoFileSave" not in discard


def test_rollback_verified_requires_a_clean_reopen_for_a_closed_schdoc():
    reload = STATE[STATE.index("internal bool ReloadRestored("):]
    reload = reload[:reload.index("\n        }\n")]
    assert "WorkspaceActions.DiscardHeldDocument(client, Path, Trace, out var reopen)" in reload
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
