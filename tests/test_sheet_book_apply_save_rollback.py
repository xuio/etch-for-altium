"""Sheet book apply: a page that Altium did not save (read-only file, modal save error) rolls back every
written sheet, the project file and the book state; the state is written only after all pages saved.
(The worker cannot see the host's dialog-incident counter; a modal save error surfaces as a failed save.)"""
import re
from pathlib import Path

SRC = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
BOOK = (SRC / "SheetDrawingBookActions.cs").read_text()
APPLY = BOOK[BOOK.index("internal static object Apply("):BOOK.index("internal static HashSet<string> AllowedWarningKinds(")]
TRY = APPLY[:APPLY.index("        catch (Exception error)")]
ROLLBACK = APPLY[APPLY.index("        catch (Exception error)"):]
SCH_SAVE_FILES = ("SchematicActions.cs", "SchematicDocumentActions.cs", "ReusableBlockActions.cs")


def _body(text: str, signature: str) -> str:
    body = text[text.index(signature):]
    return body[:body.index("\n    }\n")]


def test_schdoc_save_sites_never_ignore_the_save_result():
    for name in SCH_SAVE_FILES:
        text = (SRC / name).read_text()
        assert not re.search(r"^\s*document\.DoSafeFileSave\(\"\"\);", text, re.M), name
        assert "SchDocSave.Commit(" in text, name


def test_schdoc_save_helper_checks_result_and_modified_flag():
    helper = _body((SRC / "SchematicActions.cs").read_text(), "internal static class SchDocSave")
    assert "!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave(\"\"))" in helper and "document.GetModified()" in helper
    assert "SCHDOC_SAVE_FAILED" in helper


def test_each_written_page_is_verified_saved_before_the_next_page():
    loop = TRY[TRY.index("foreach (var page in book[\"native_pages\"]"):]
    loop = loop[:loop.index("journal[\"pages\"]!.AsArray().Add(pageReceipt);")]
    assert loop.index("pageReceipt[\"after_sha256\"] = HashFile(path);") < loop.index("VerifyPageSaved(client, key, path, pageReceipt);")
    helper = _body(BOOK, "private static void VerifyPageSaved(")
    assert "BOOK_PAGE_NOT_SAVED" in helper and "GetModified()" in helper
    assert "before_sha256" in helper and "after_sha256" in helper


def test_state_is_written_only_after_every_page_is_saved_on_disk():
    state = TRY[TRY.index("journal[\"phase\"] = \"state\";"):TRY.index("ProviderDocuments.Write(statePath, state);")]
    assert "VerifyPageSaved(client, pair.Key, pair.Value, null);" in state
    assert state.index("VerifyPageSaved(") < state.index("documents[pair.Key] = HashFile(pair.Value);")


def test_rollback_discards_unsaved_in_memory_edits_before_closing():
    close = ROLLBACK[:ROLLBACK.index("WorkspaceActions.CloseProject(")]
    assert close.index("open.SetModified(false);") < close.index("IClientHelper.CloseDocument(client, open);")
    assert "journal[\"phase\"] = \"rolled-back\";" in ROLLBACK and "[\"code\"] = (error as ApiException)?.Code" in ROLLBACK
