"""BATCH-FIX14 F7: project.documents.compare (and every CompileLeased caller) must not
refuse a candidate sheet that this call's own project open / source load put into the
registry. Only a sheet open at invocation counts as user-open; Altium's load-time
modified flag on the call's own load is a refresh (READONLY-FIX2 job e02e406c)."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
WORKSPACE = ROOT / "native/managed-plugin/src/Etch.Plugin/WorkspaceActions.cs"


def _capture_body() -> str:
    text = WORKSPACE.read_text(encoding="utf-8")
    start = text.index("CompileSourceGuard CaptureCompileSource(")
    return text[start:text.index("private static object VerifyCompileTransient(", start)]


def test_unsaved_refusal_keys_on_open_at_invocation():
    body = _capture_body()
    refusal = body[:body.index('"UNSAVED_DOCUMENT_CHANGES"')]
    assert "AutomationModule.WasDocumentOpenAtInvocation(path)" in refusal
    assert "if (openBeforeCompile && document.GetModified())" not in body


def test_own_load_modified_flag_is_recorded_not_refused():
    body = _capture_body()
    # The load-time flag still travels into the guard (modified_after_load) and the
    # transient check (disk hash + primitive census) still runs before it is cleared.
    assert "var modified = document.GetModified();" in body
    assert "return new(path, hash, NativeCompilePrimitives(client, path), openBeforeCompile, modified);" in body


def test_compile_candidates_still_exclude_invocation_open_sheets():
    text = WORKSPACE.read_text(encoding="utf-8")
    assert "if (IsCandidateSchDoc(sourcePath) && !AutomationModule.WasDocumentOpenAtInvocation(sourcePath))" in text
