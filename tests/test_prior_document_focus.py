"""RULESFOCUS1: a job that closes and re-shows an operator document leaves the operator's focus as it found it.

RULESIMP2LIVE R5: the PcbDoc was open in the background and TOP.SchDoc focused; after pcb.rules.import the focused
document was None (PriorDocumentState.Settle restored only the board's own open/shown state). PriorDocumentState now
captures the focused document at job start and Settle focuses it again through ForegroundLease when the job changed it.
Shapes: R5 (background board, other document focused) -> refocus; R4 (board focused, shown again) -> no extra call;
cold job (nothing focused) -> no focus call."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
RULES = (PLUGIN / "PcbRuleActions.cs").read_text(encoding="utf-8")
WORKSPACE = (PLUGIN / "WorkspaceActions.cs").read_text(encoding="utf-8")


def _body(text: str, signature: str) -> str:
    start = text.index(signature)
    depth, index = 0, text.index("{", start)
    for position in range(index, len(text)):
        depth += {"{": 1, "}": -1}.get(text[position], 0)
        if depth == 0:
            return text[start:position + 1]
    raise AssertionError(signature)


STATE = _body(RULES, "internal sealed record PriorDocumentState(")


def test_capture_records_the_operators_focused_document():
    assert "internal sealed record PriorDocumentState(string Path, bool WasOpen, bool WasShown, string? FocusedPath)" in RULES
    capture = _body(STATE, "internal static PriorDocumentState Capture(")
    assert "WorkspaceActions.FocusedDocumentPath()" in capture
    helper = WORKSPACE[WORKSPACE.index("internal static string? FocusedDocumentPath()"):]
    helper = helper[:helper.index(";") + 1]
    assert "IWorkspaceHelper.DM_FocusedDocument(" in helper and "DM_FullPath()" in helper  # same source as inspect


def test_settle_restores_focus_after_every_branch():
    settle = _body(STATE, "internal void Settle(")
    assert "return;" not in settle  # no branch skips the focus restore (before: each branch returned early)
    for branch in ("Close(client, Path);", "OpenShownDocument(client, \"PCB\", Path, hideOthers: false);", "throw new IOException("):
        assert settle.index(branch) < settle.index("RestoreFocus(client);")


def test_restore_focus_cold_and_unchanged_make_no_call_and_r5_shows_through_the_lease():
    restore = _body(STATE, "private void RestoreFocus(")
    show = restore.index("ForegroundLease.ShowDocument(client, focused);")
    cold = restore.index("if (string.IsNullOrWhiteSpace(FocusedPath))")
    unchanged = restore.index("string.Equals(WorkspaceActions.FocusedDocumentPath(), FocusedPath, StringComparison.OrdinalIgnoreCase)")
    assert cold < unchanged < show
    assert restore[cold:unchanged].count("return;") == 1 and restore[unchanged:show].count("return;") == 1
    assert "IClientHelper.GetDocumentByPath(client, FocusedPath) is { } focused" in restore  # only a still-open document
    assert "IClientHelper.ShowDocument(" not in restore and "WorkspaceActions.ShowDocument(" not in restore
    assert restore.count("ShowDocument(") == 1


def test_every_settle_path_uses_the_shared_capture():
    for name in ("PcbRuleImportActions.cs", "McadActions.cs", "EnclosureActions.cs"):
        source = (PLUGIN / name).read_text(encoding="utf-8")
        assert "PcbRuleActions.PriorDocumentState.Capture(client, " in source and "prior.Settle(client);" in source, name
