"""DIRTYFIX2: the CLOSED case of an SCH rollback, and an honest rollback_verified.

DIRTYFIXLIVE1 (par4 gen 8 on 601a4251, ops f8ab61385): with the SchDoc closed before the job, union, schematic.apply,
snippet and reusable-block rollbacks restored the bytes but the project still held a modified MCU.SchDoc (lifecycle probe
MODIFIED_JOB_DOCUMENT_NOT_CLOSED, close_project UNSAVED_DOCUMENT_CHANGES), while the replies said rollback_verified=true:
the check only asked the client, which no longer listed the closed document. close_documents force_modified (reload
from the file, clear the flag, close) did clear those held documents. The decision is a pure core (CLI), the wiring is
pinned in the source; the in-memory effect is live-only (DIRTYFIXLIVE2)."""
from __future__ import annotations

import json
import subprocess

from providerdata_cli import ensure_cli
from test_prior_document_focus import PLUGIN, RULES, STATE, WORKSPACE, _body

LIFECYCLE = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")


def _verified(reloaded: bool, was_open: bool, client: str, held: list[bool]) -> bool:
    args = ["dotnet", str(ensure_cli()), "rollback-verified", "--reloaded", str(reloaded).lower(),
            "--was-open", str(was_open).lower(), "--client", client]
    for value in held:
        args += ["--held", str(value).lower()]
    run = subprocess.run(args, capture_output=True, text=True, check=True)
    return json.loads(run.stdout)["rollback_verified"]


def test_a_project_held_document_that_stays_modified_is_never_verified():
    # The DIRTYFIXLIVE1 closed case: client lists nothing, the server module still holds a modified copy.
    assert _verified(reloaded=True, was_open=False, client="absent", held=[True]) is False
    assert _verified(reloaded=True, was_open=False, client="absent", held=[False, True]) is False
    assert _verified(reloaded=True, was_open=False, client="absent", held=[]) is True
    assert _verified(reloaded=True, was_open=False, client="absent", held=[False]) is True


def test_a_reload_return_code_alone_proves_nothing_and_open_state_must_match():
    assert _verified(reloaded=False, was_open=False, client="absent", held=[]) is False
    # closed before -> still open after = JOB_DOCUMENT_REMAINED_OPEN
    assert _verified(reloaded=True, was_open=False, client="clean", held=[False]) is False
    # open before -> open again and clean
    assert _verified(reloaded=True, was_open=True, client="clean", held=[False]) is True
    assert _verified(reloaded=True, was_open=True, client="modified", held=[True]) is False
    assert _verified(reloaded=True, was_open=True, client="absent", held=[]) is False


def test_the_rollback_check_walks_the_same_server_module_list_as_the_lifecycle_probe():
    native = _body(LIFECYCLE, "private static Dictionary<string, NativeDocumentState> NativeDocuments(")
    assert "ServerModuleDocuments(client)" in native
    # DIRTYFIX2B: the walk lives in WorkspaceActions.cs (linked by Etch.Worker too); the probe forwards to it
    forward = _body(LIFECYCLE, "internal static IEnumerable<(IServerDocument Document, string Server)> ServerModuleDocuments(")
    assert "ServerModuleDocumentWalk.All(client)" in forward
    forward_at = _body(LIFECYCLE, "internal static List<IServerDocument> ServerDocumentsAt(")
    assert "ServerModuleDocumentWalk.At(client, path)" in forward_at
    at = _body(WORKSPACE, "internal static List<IServerDocument> At(")
    assert "All(client)" in at and "Path.GetFullPath(" in at
    verified = STATE[STATE.index("internal bool RollbackVerified("):]
    verified = verified[:verified.index("\n        }\n")]
    assert "ServerModuleDocumentWalk.At(client, Path)" in verified
    assert "LifecycleRecovery.RollbackVerified(" in verified and "WasOpen" in verified
    assert "catch" in verified  # cannot prove -> false


def test_closed_case_discards_the_held_document_like_force_modified():
    reload = STATE[STATE.index("internal bool ReloadRestored("):]
    reload = reload[:reload.index("\n        }\n")]
    assert reload.index("WorkspaceActions.ReloadFromDisk(client, Kind, Path)") < reload.index("if (WasOpen)")
    assert reload.index("if (WasOpen)") < reload.index("WorkspaceActions.DiscardHeldDocument(client, Path, Trace, out var reopen, out var release)")
    discard = _body(WORKSPACE, "internal static bool DiscardHeldDocument(IClient client, string path, List<string>? trace, out bool? reopenModified, out object? heldRelease)")
    assert "ServerModuleDocumentWalk.At(client, path)" in discard
    load = discard.index("document.DoFileLoad()")
    assert discard.index("document.SetModified(false)") < load < discard.index("ProjectScaffoldActions.CloseDiscarding(client, document)")
    assert "DoSafeFileSave" not in discard and "DoFileSave" not in discard
    # DIRTYFIX4: true only from the reopen probe's verdict plus a clean held walk (never a bare success).
    assert discard.rstrip().endswith("return verified && !ServerModuleDocumentWalk.At(client, path).Any(held => held.GetModified());\n    }")


def test_schematic_apply_rollback_reply_carries_rollback_verified_and_reloaded():
    body = _body((PLUGIN / "SchematicActions.cs").read_text(encoding="utf-8"), "internal static object Apply(")
    rollback = body[body.rindex("catch (Exception applyError)"):]
    reload = rollback.index("reloaded = priorDoc.ReloadRestored(client)")
    settle = rollback.index("priorDoc.Settle(client)")
    assert reload < settle < rollback.index("verified = priorDoc.RollbackVerified(client, reloaded)")
    reply = rollback[rollback.index("\"SCHEMATIC_APPLY_ROLLED_BACK\""):]
    reply = reply[:reply.index("});")]
    assert "rollback_verified = verified" in reply and "reloaded" in reply


def test_the_shared_walk_is_compiled_by_the_worker():
    # DIRTYFIX2B: Etch.Worker links PcbRuleActions.cs + WorkspaceActions.cs but not DocumentLifecycle.cs
    worker = (PLUGIN.parent / "Etch.Worker" / "Etch.Worker.csproj").read_text(encoding="utf-8")
    assert "Etch.Plugin\\WorkspaceActions.cs" in worker and "Etch.Plugin\\DocumentLifecycle.cs" not in worker
    assert "internal static class ServerModuleDocumentWalk" in WORKSPACE
    for text in (STATE, WORKSPACE):
        assert "DocumentLifecycleSession.ServerDocumentsAt(" not in text
        assert "DocumentLifecycleSession.ServerModuleDocuments(" not in text
