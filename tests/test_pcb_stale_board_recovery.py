"""QFAULT3: stale-board recovery (QFAULTDIAG1 try c: only close_project + open_project revived the board) and the
view_restored report (true when the focus is back on view_before, null only when there was no view)."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _read(name: str) -> str:
    return (POC / name).read_text(encoding="utf-8")


def _between(source: str, start: str, end: str) -> str:
    return source[source.index(start):source.index(end, source.index(start))]


def _lookup() -> str:
    return _read("PcbBoardLookup.cs")


def test_stale_board_signature_is_validate_or_expression_probe_with_e_unexpected() -> None:
    lookup = _lookup()
    assert "StaleBoardHresult = unchecked((int)0x8000FFFF)" in lookup
    assert 'StaleBoardSteps = ["validate", "expression_probe"]' in lookup
    check = _between(lookup, "internal static bool IsStaleBoardFault(", ";\n")
    assert "Array.IndexOf(StaleBoardSteps, step) >= 0" in check and "&&" in check
    fault = _between(lookup, "internal static Exception Fault(", ";\n")
    # Only a recoverable attempt (the first) turns into a StaleBoardFault; everything else is the plain refusal.
    assert "recoverable && IsStaleBoardFault(step, error)" in fault
    assert "new StaleBoardFault(" in fault and "NativeFailed(action, step, path, error, context)" in fault


def test_recovery_only_for_an_unmodified_document_with_an_owning_project() -> None:
    lookup = _lookup()
    reason = _between(lookup, "internal static string? RecoverySkipReason(", ";\n")
    assert reason.index('"document_modified"') < reason.index('"no_owning_project"')
    reopen = _between(lookup, "internal static Recovery ProjectReopen(", "internal static ApiException RetryFailed(")
    skip = reopen.index("RecoverySkipReason(modified, project)")
    refuse = reopen.index("throw fault.Refusal(new { recovered = false, recovery = (string?)null, recovery_skipped = skip")
    close = reopen.index("WorkspaceActions.CloseProject(client, parameters)")
    open_ = reopen.index("WorkspaceActions.OpenProject(client, parameters)")
    assert reopen.index("DocumentModified(client, fault.Path)") < skip < refuse < close < open_
    # Close refuses itself on any modified project document (UNSAVED_DOCUMENT_CHANGES): reported, never forced.
    assert "recovery_failed = RecoveryFailure(stage, error)" in reopen
    assert "Save" not in reopen and "SetModified" not in reopen
    assert "return new Recovery(RecoveryKind, project!" in reopen
    assert 'RecoveryKind = "project_reopen"' in lookup
    # An unreadable flag counts as modified: never reopen on doubt.
    modified = _between(lookup, "internal static bool DocumentModified(", "internal static string? OwningLoadedProject(")
    assert "return true; }" in modified


def _recovering_entry(source: str, start: str, attempt: str) -> str:
    entry = _between(source, start, "\n    }\n")
    first = entry.index(f"{attempt}recoverable: true, recovery: null)")
    catch = entry.index("StaleBoardFault fault)")
    reopen = entry.index("ProjectReopen(client, fault)")
    retry = entry.index(f"{attempt}recoverable: false, recovery)")
    failed = entry.index("RetryFailed(fault, recovery, retry)")
    assert first < catch < reopen < retry < failed
    # Exactly one recovery and one retry per job.
    assert entry.count("ProjectReopen(") == 1 and entry.count("recoverable: false") == 1
    return entry


def test_pcb_query_recovers_once_and_retries_the_whole_attempt() -> None:
    query = _read("QueryActions.cs")
    _recovering_entry(query, "internal static object Pcb(IClient client",
                      "PcbAttempt(client, path, expression, limit, viewBefore, ")
    attempt = _between(query, "private static object PcbAttempt(", "internal static object Sch(IClient client")
    assert 'step = "validate"' in attempt
    assert 'throw PcbBoardLookup.Fault("pcb.query", step, path, error, Context(), recoverable)' in attempt
    for field in ("recovered = recovery is not null", "recovery = recovery?.Kind", "recovery_project = recovery?.Project"):
        assert field in attempt


def test_scope_focus_recovers_once_at_expression_probe() -> None:
    lookup = _lookup()
    _recovering_entry(lookup, "internal static ScopeFocus Begin(", "BeginOnce(client, path, action, viewBefore, ")
    once = _between(lookup, "private static ScopeFocus BeginOnce(", "public void Dispose()")
    assert 'step = "expression_probe"' in once
    assert "throw Fault(action, step, path, error, new { view_before = viewBefore, view_now = ViewNow(client), modified = DocumentModified(client, path) }, recoverable)" in once
    assert "return new ScopeFocus(client, path, viewBefore, board, recovery)" in once
    assert "internal bool Recovered => Recovery is not null;" in lookup


def test_retry_failure_keeps_the_original_refusal() -> None:
    lookup = _lookup()
    failed = _between(lookup, "internal static ApiException RetryFailed(", ";\n")
    assert "fault.Refusal(" in failed and 'RecoveryFailure("retry", retry)' in failed
    refusal = _between(lookup, "internal ApiException Refusal(", ";\n")
    assert "NativeFailed(Action, Step, Path, _error, _context, recovery)" in refusal
    native = _between(lookup, "internal static ApiException NativeFailed(", "}, error);")
    assert '"ALTIUM_OPERATION_FAILED"' in native and re.search(r"\n\s+recovery\n", native)


def test_view_restored_compares_view_before_with_view_now() -> None:
    lookup = _lookup()
    back = _between(lookup, "internal static bool? ViewBack(", ";\n")
    assert "viewBefore is null ? null : SamePath(viewNow, viewBefore)" in back
    restore = _between(lookup, "internal static bool? Restore(", "\n        }\n")  # QFAULT4B: shared with pcb.query
    assert "return ViewBack(viewBefore, ViewNow(client));" in restore
    assert "if (viewBefore is null)\n                return null;" in restore
    attempt = _between(_read("QueryActions.cs"), "private static object PcbAttempt(", "internal static object Sch(IClient client")
    view = _between(attempt, "void RestoreView()", "object Context()")
    assert "viewRestored = PcbBoardLookup.ScopeFocus.Restore(client, viewBefore, path);" in view  # QFAULT4B
    assert "viewRestored = WorkspaceActions.RestoreCurrentView" not in view
    context = _between(attempt, "object Context()", "try\n")
    for field in ("view_before = viewBefore", "view_now = PcbBoardLookup.ViewNow(client)", "modified = PcbBoardLookup.DocumentModified(client, path)"):
        assert field in context


def test_write_path_replies_carry_the_recovery() -> None:
    expected = {"PcbRuleActions.cs": 2, "DesignPcbStateActions.cs": 1, "McadActions.cs": 1}
    for name, count in expected.items():
        source = _read(name)
        assert source.count("recovered = focus?.Recovered ?? false,") == count, name
        assert source.count("recovery = focus?.Recovery?.Kind,") == count, name
        assert source.index("PcbBoardLookup.ScopeFocus.Begin(") < source.index("recovered = focus?.Recovered"), name
