"""BOOKFIX1: a rolled-back sheet book apply gives the operator's workspace back and cleans up after itself.

(1) BOOKLIVE2 flag 1: the project was open before apply (pages shown inside it); the rollback closed it and
reopened the pages as free documents. The project's open state is captured before apply, the project is reopened
BEFORE the pages are settled (so they reopen inside it), and rollback_verified is false when it is not restored.
(2) BOOKLIVE1 flag 1 / BOOKLIVE2 flag 2: after a VERIFIED rollback the `.etch-book-backups/<id>` snapshot and every
folder apply created (now empty) are removed; a failed rollback keeps everything and names the backup path."""
from pathlib import Path

SRC = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
BOOK = (SRC / "SheetDrawingBookActions.cs").read_text()
APPLY = BOOK[BOOK.index("internal static object Apply("):BOOK.index("internal static HashSet<string> AllowedWarningKinds(")]
TRY = APPLY[:APPLY.index("        catch (Exception error)")]
ROLLBACK = APPLY[APPLY.index("        catch (Exception error)"):]


def _body(text: str, signature: str) -> str:
    body = text[text.index(signature):]
    return body[:body.index("\n    }\n")]


def test_project_open_state_is_captured_before_apply_mutates_anything():
    capture = TRY.index("var priorProject = PriorProjectState.Capture(projectPath);")
    assert capture < TRY.index("try\n")
    assert TRY.index("var priorDocs =") < capture


def test_prior_project_state_reopens_shown_and_verifies_by_open_state():
    record = _body(BOOK, "private sealed record PriorProjectState(")
    assert "DM_OpenProject(Path, true)" in record
    assert "ProjectLoadTransient.Clear(" in record
    assert "internal bool RollbackVerified() => IsOpen(Path) == WasOpen;" in record
    assert "if (!WasOpen || IsOpen(Path))" in record


def test_rollback_reopens_project_before_pages_settle():
    reopen = ROLLBACK.index("priorProject.Reopen(client);")
    assert ROLLBACK.index("WorkspaceActions.CloseProject(") < reopen
    assert reopen < ROLLBACK.index("priorDoc.Settle(client);")


def test_project_state_is_part_of_rollback_verified():
    verified = ROLLBACK[ROLLBACK.index("var rollbackVerified = true;"):ROLLBACK.index("journal[\"rollback_verified\"] =")]
    assert "rollbackVerified &= priorProject.RollbackVerified();" in verified
    assert "[\"was_open\"] = priorProject.WasOpen" in ROLLBACK and "[\"open_after\"]" in ROLLBACK


def test_created_folders_are_recorded_before_apply_creates_them():
    created = TRY.index("var createdDirectories = MissingDirectories(destination);")
    assert created < TRY.index("var snapshot =")
    helper = _body(BOOK, "private static List<string> MissingDirectories(")
    assert "Directory.Exists(" in helper and "Path.GetDirectoryName(" in helper
    assert TRY.index("var backupsExisted =") < TRY.index("var snapshot =")


def test_cleanup_runs_only_after_a_verified_rollback():
    tail = ROLLBACK[ROLLBACK.index("journal[\"rollback_verified\"] ="):]
    gate = tail.index("if (journal[\"rollback_verified\"]!.GetValue<bool>())")
    assert gate < tail.index("CleanupAfterVerifiedRollback(")
    assert tail.index("CleanupAfterVerifiedRollback(") < tail.index("throw new ApiException(")
    assert "journal[\"backup_kept\"] = snapshot?.Root;" in tail


def test_cleanup_removes_snapshot_and_only_empty_created_folders():
    helper = _body(BOOK, "private static JsonObject CleanupAfterVerifiedRollback(")
    assert "Directory.Delete(snapshotRoot, recursive: true);" in helper
    # A folder apply created is removed only when empty (never recursively), deepest first.
    assert "Directory.EnumerateFileSystemEntries(" in helper and ".Any()" in helper
    assert "Directory.Delete(directory, recursive: false);" in helper
    assert "!backupsExisted" in helper
    assert "cleanup_errors" in helper


def test_failed_rollback_names_the_backup_in_the_reply_message():
    message = ROLLBACK[ROLLBACK.index("throw new ApiException(rollbackErrors.Count == 0"):]
    assert "backup kept at " in message
