"""DRYRUN-CLEAN1: `board apply --dry-run` on a host project left its SchDocs modified (close_project 409
UNSAVED_DOCUMENT_CHANGES, live par5 jobs a1c4cf20 / 589deb92 / ee6e2635). The cause is workspace.open_project:
it loads every SCH/PCB document of a project it opened and loading sets Altium's modified flag (no edit, no save).

open_project now records the documents open at job start, records each SCH/PCB document it brought up (disk hash
before its load, in-memory fingerprint right after it) and clears a load-only flag under the SCH-REFRESH-TITLE rule
(DocumentLifecycleCore.OpenedModifiedRefusal) without saving, after the load, after the compile and after idle.
A document that was already open, or changed on disk or in memory, stays modified."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
WORKSPACE = ROOT / "native/managed-plugin/src/Etch.Plugin/WorkspaceActions.cs"


def _open_project() -> str:
    cs = WORKSPACE.read_text()
    start = cs.index("internal static object OpenProject(IClient client, JsonElement parameters)")
    return cs[start:cs.index("/// <summary>Open (if needed), show and focus a document.", start)]


def test_open_project_records_the_documents_open_at_job_start_before_it_opens_the_project():
    body = _open_project()
    assert "WorkActions.OpenDocumentPaths(client)" in body
    assert body.index("WorkActions.OpenDocumentPaths(client)") < body.index("workspace.DM_OpenProject(path, true)")


def test_open_project_records_hash_before_and_fingerprint_after_its_own_document_load():
    body = _open_project()
    loop = body[body.index("for (var index = 0; index < opened.DM_LogicalDocumentCount(); index++)"):body.index('DocumentTransient("load-documents")')]
    assert loop.index("DocumentLifecycleCore.TryFileSha256(documentPath)") < loop.index("document.DM_LoadDocument()")
    assert loop.index("document.DM_LoadDocument()") < loop.index("OpenedModifiedDocuments.InMemoryFingerprint(documentPath)")
    # a document open at job start is never recorded (never cleared)
    assert "openAtJobStart.Contains(" in loop


def test_open_project_clears_with_the_lifecycle_rule_and_never_saves():
    body = _open_project()
    clear = body[body.index("void DocumentTransient(string stage)"):body.index('ProjectTransient("open");')]
    assert "DocumentLifecycleCore.OpenedModifiedRefusal(false, false," in clear
    assert "OpenedModifiedDocuments.InMemoryFingerprint(" in clear
    assert "SetModified(false)" in clear
    for save in ("DoFileSave", "DM_SaveDocument", "SaveDocument(", ".Save("):
        assert save not in clear


def test_open_project_clears_after_load_before_the_compile_guards_and_again_after_idle():
    body = _open_project()
    load = body.index('DocumentTransient("load-documents")')
    assert load < body.index("modifiedBeforeCompile = sheets.Where(")
    assert body.index("compiled = opened.DM_Compile();") < body.index('DocumentTransient("compile")')
    assert body.index("System.Windows.Forms.Application.DoEvents();") < body.index('DocumentTransient("idle")')


def test_open_project_reports_the_document_load_transient_evidence():
    body = _open_project()
    assert "document_load_transient = documentTransient" in body
    clear = body[body.index("void DocumentTransient(string stage)"):body.index('ProjectTransient("open");')]
    for key in ("stage", "action", "reason", "disk_sha256_at_load", "disk_sha256_now", "fingerprint_at_load", "fingerprint_now"):
        assert key in clear
