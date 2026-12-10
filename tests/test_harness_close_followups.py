"""HARNESS-CLOSE1: two delete/close paths left by HARNESS-STALE-PREVENT.
(a) The Draftsman rollback closes the drawing through Altium (discarding unsaved edits, no save prompt) right before it
    deletes the created file, so Altium never keeps a deleted drawing in its document list.
(b) A native create whose save is rejected or leaves no file closes the new document without saving instead of leaving
    it open; when the modified flag does not clear (a close would prompt), it stays open and the error says why."""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SCAFFOLD = (PLUGIN / "ProjectScaffoldActions.cs").read_text(encoding="utf-8")
DRAFTSMAN = (PLUGIN / "DraftsmanDrawingActions.cs").read_text(encoding="utf-8")


def _body(source: str, signature: str) -> str:
    body = source[source.index(signature):]
    return body[:body.index("\n    }\n")]


def test_close_discarding_clears_the_modified_flag_and_never_closes_a_still_modified_document():
    helper = _body(SCAFFOLD, "internal static string? CloseDiscarding(IClient client, IServerDocument document)")
    clear = helper.index("document.SetModified(false);")
    check = helper.index("if (document.GetModified())")
    close = helper.index("IClientHelper.CloseDocument(client, document);")
    assert clear < check < close
    kept = helper[check:close]
    assert "return " in kept  # a still-modified document is not closed (a close would raise the save prompt)
    assert "DoSafe" not in helper and "Save" not in helper.replace("save", "")  # never saves


def test_failed_native_save_closes_the_new_document_without_saving():
    create = _body(SCAFFOLD, "internal static void CreateNativeDocument(")
    for code in ("NATIVE_DOCUMENT_SAVE_REJECTED", "NATIVE_DOCUMENT_SAVE_MISSING"):
        assert f'throw SaveFailed(client, created, "{code}", kind, path);' in create
    assert 'new ApiException(422, "NATIVE_DOCUMENT_SAVE' not in create
    failed = _body(SCAFFOLD, "private static ApiException SaveFailed(")
    # the native file name is read before the close destroys the document object
    assert failed.index("created.GetFileName()") < failed.index("CloseDiscarding(client, created)")
    assert "catch (Exception" in failed  # a failing close never hides the save error
    for field in ("native_filename", "new_document_closed", "close_note"):
        assert field in failed
    assert "new ApiException(422, code, path," in failed


def test_draftsman_rollback_closes_discarding_before_it_deletes_the_created_drawing():
    remove = _body(DRAFTSMAN, "private static string RemoveCreated(IClient client, Input input, string? projectBefore, string? projectBackup)\n    {")
    close = remove.index("CloseDiscarding(client, input.Path);")
    assert close < remove.index("File.Delete(input.Path);")
    # the close comes after the project reload (backup_restore reloads the project) and right before the delete
    assert remove.index("_ = WorkspaceActions.ResolveProject(projectParams);") < close
    helper = _body(DRAFTSMAN, "private static void CloseDiscarding(IClient client, string path)")
    assert "ProjectScaffoldActions.CloseDiscarding(client, open)" in helper
    assert '"DRAFTSMAN_CLOSE_FAILED"' in helper
    assert helper.index("ProjectScaffoldActions.CloseDiscarding(client, open)") < helper.index("Close(client, path);")


def test_draftsman_rollback_first_close_discards_edits():
    rollback = DRAFTSMAN[DRAFTSMAN.index('var projectClose = "was-open";'):]
    rollback = rollback[:rollback.index("rollbackPath = RemoveCreated(")]
    assert "CloseDiscarding(client, input.Path);" in rollback
    assert "\n                Close(client, input.Path);" not in rollback
