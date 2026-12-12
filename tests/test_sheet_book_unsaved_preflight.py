"""BOOKFIX2: a sheet book apply never discards the operator's unsaved edits.

BOOKLIVE3 (code reading): book apply had no unsaved-page preflight; a page writer's 409 UNSAVED_DOCUMENT_CHANGES
triggered the book rollback, which marked every page unmodified and closed it, so the operator's unsaved edit was
discarded while rollback_verified stayed true.
(1) Preflight: before the first write (snapshot, folders, scaffold, pages), any target page or the PrjPcb that is
open + modified refuses the whole apply with 409 UNSAVED_DOCUMENT_CHANGES naming every such document.
(2) Backstop: the rollback never clears or closes a page that was modified before the job; it stays open + modified,
is not reloaded from disk, and rollback_verified is false when that state was not kept."""
from pathlib import Path

SRC = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
BOOK = (SRC / "SheetDrawingBookActions.cs").read_text()
APPLY = BOOK[BOOK.index("internal static object Apply("):BOOK.index("internal static HashSet<string> AllowedWarningKinds(")]
TRY = APPLY[:APPLY.index("        catch (Exception error)")]
ROLLBACK = APPLY[APPLY.index("        catch (Exception error)"):]
PREFLIGHT = "var unsaved = UnsavedTargets(client, pagePaths.Values, projectPath);"


def _body(text: str, signature: str) -> str:
    body = text[text.index(signature):]
    return body[:body.index("\n    }\n")]


def test_preflight_runs_before_anything_is_written():
    preflight = TRY.index(PREFLIGHT)
    for first_write in ("var createdDirectories = MissingDirectories(", "SnapshotCandidateDirectory(destination)",
                        "        try\n", "ScaffoldDesired(", "AddChildSheets(", "LeaseDocumentPaths("):
        assert preflight < TRY.index(first_write), first_write


def test_preflight_refuses_409_unsaved_naming_every_document():
    block = TRY[TRY.index(PREFLIGHT):TRY.index("var createdDirectories")]
    assert "if (unsaved.Count > 0)" in block
    assert 'throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES",' in block
    assert "string.Join(\", \", unsaved)" in block
    assert "documents = unsaved" in block


def test_unsaved_targets_checks_pages_and_project_without_opening_anything():
    body = _body(BOOK, "internal static List<string> UnsavedTargets(")
    assert "GetDocumentByPath(client, path)?.GetModified() == true" in body
    assert "ProjectModified(client, projectPath)" in body
    project = _body(BOOK, "private static bool ProjectModified(")
    assert "PriorProjectState.Find(projectPath)" in project
    assert "DM_ServerDocument(" in project and "GetModified()" in project
    for opener in ("OpenDocument(", "ResolveProject(", "DM_OpenProject(", "SetModified("):
        assert opener not in body and opener not in project, opener


def test_prior_project_lookup_never_opens_the_project():
    record = _body(BOOK, "private sealed record PriorProjectState(")
    find = record[record.index("internal static IProject? Find("):record.index("internal void Reopen(")]
    assert "DM_OpenProject" not in find and "ResolveProject" not in find
    assert "internal static bool IsOpen(string path) => Find(path) is not null;" in record


def test_prior_modified_pages_captured_before_try():
    capture = TRY.index("var priorModified = ")
    assert TRY.index(PREFLIGHT) < capture < TRY.index("        try\n")


def test_rollback_never_clears_or_closes_a_page_modified_before_the_job():
    close_loop = ROLLBACK[:ROLLBACK.index("WorkspaceActions.CloseProject(")]
    guard = close_loop.index("if (priorModified.Contains(path))")
    assert guard < close_loop.index("open.SetModified(false);")
    assert "continue;" in close_loop[guard:close_loop.index("open.SetModified(false);")]


def test_rollback_keeps_project_open_when_an_operator_page_is_modified():
    close = ROLLBACK[ROLLBACK.index("WorkspaceActions.CloseProject(") - 200:ROLLBACK.index("WorkspaceActions.CloseProject(")]
    assert "if (priorModified.Count == 0)" in close
    assert 'journal["modified_kept"]' in ROLLBACK


def test_rollback_does_not_reload_a_kept_page_and_verifies_it_stayed_modified():
    settle = ROLLBACK[ROLLBACK.index("foreach (var priorDoc in priorDocs)"):ROLLBACK.index("var projectOpenAfter")]
    keep = settle.index("if (priorModified.Contains(priorDoc.Path))")
    assert keep < settle.index("priorDoc.ReloadRestored(client)")
    kept = settle[keep:settle.index("priorDoc.ReloadRestored(client)")]
    assert "GetModified() == true" in kept
    assert "rollbackVerified &= " in kept
    assert "continue;" in kept
