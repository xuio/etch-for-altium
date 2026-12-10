"""DIALOG-REFUSE-HANDOFF1: a window the running action's own dialog session closed (undeclared, refused)
fails that job with ACTION_DIALOG_UNKNOWN but does not latch the instance; a window no session handled
still latches DIALOG_POLICY_UNKNOWN; sign-in/account windows are still cancelled and latched first."""

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _monitor() -> str:
    return (PLUGIN / "DialogPolicyMonitor.cs").read_text(encoding="utf-8")


def _policy() -> str:
    return (PLUGIN / "ActionDialogPolicy.cs").read_text(encoding="utf-8")


def _section(source: str, start: str, end: str) -> str:
    begin = source.index(start)
    return source[begin:source.index(end, begin + len(start))]


def test_driver_writes_refusal_receipt_only_for_a_window_it_closed():
    policy = _policy()
    unknown = _section(policy, "if (allowed is null)", "if (!Usable(NamedControl(")
    assert "if (closed) WriteRefusalReceipt(window, fingerprint, hash);" in unknown
    # The job still fails with the window's public title + class (no change to the reply).
    assert unknown.index("WriteRefusalReceipt(") < unknown.index('"ACTION_DIALOG_UNKNOWN"')
    receipt = _section(policy, "private void WriteRefusalReceipt(", "\n        }\n")
    for field in ('schema = "org.etch.action-dialog-refusal"', 'version = "1.0.0"', "session_id = Path.GetFileNameWithoutExtension(ExpectationPath)",
                  "process_id = Environment.ProcessId", "process_started_utc = ProcessStartedUtc", "window_handle = window.ToInt64()",
                  "class_name = fingerprint.ClassName", "closed = true", "closed_utc = DateTimeOffset.UtcNow"):
        assert field in receipt
    assert 'ExpectationPath + ".refused-" + window.ToInt64().ToString() + ".json"' in receipt
    # The monitor consumes the receipt; the driver never deletes it on dispose (it may outlive the job by a pass).
    dispose = _section(policy, "public void Dispose()", "\n    }\n")
    assert ".refused-" not in dispose
    # Denied windows are cancelled through CancelDenied, never reported as refused.
    assert "WriteRefusalReceipt(" not in _section(policy, "private Task CancelDenied(", "\n        }\n")


def test_monitor_hands_an_undeclared_window_to_an_armed_session_instead_of_latching():
    monitor = _monitor()
    handle = _section(monitor, "private static void Handle(IntPtr window)", "private static void RecordActionDelegation(")
    unknown = handle[handle.index("if (policy is null)"):]
    handoff = unknown.index("var armedSessions = ArmedSessionPaths();")
    # Text deny-list and safe-ack rules still run first; an idle (operator) dialog is still never latched.
    assert unknown.index('"DIALOG_OPERATOR_IDLE"') < unknown.index('"DIALOG_TEXT_DENYLIST"') < unknown.index('"DIALOG_TEXT_SAFE_ACK_APPLIED"') < handoff
    parked = unknown[handoff:unknown.index('WriteIncident("blocked-unknown", "DIALOG_POLICY_UNKNOWN"')]
    assert "if (armedSessions.Length > 0)" in parked
    assert "RefusalHandoffs[window] = new(observedUtc, null, armedSessions, fingerprint, fingerprintHash, unownedText, settleNote);" in parked
    assert "Block(" not in parked and "PostMessage" not in parked and "Invoke" not in parked
    # No armed session (no allow-list declared, e.g. the render toggle): latched at once, as before.
    assert 'Block("DIALOG_POLICY_UNKNOWN", receipt, fingerprint,' in unknown[handoff:]
    armed = _section(monitor, "private static string[] ArmedSessionPaths()", "\n    }\n")
    assert "ArmedExpectation(document.RootElement, running)" in armed
    assert '".delegated-"' in armed and '".refused-"' in armed


def test_sign_in_and_account_windows_are_still_cancelled_and_latched_before_any_handoff():
    monitor = _monitor()
    handle = _section(monitor, "private static void Handle(IntPtr window)", "private static void RecordActionDelegation(")
    assert handle.index("DialogStructuralIdentity.Denied(fingerprint.ClassName, fingerprint.Title)") < handle.index("ArmedSessionPaths()")
    reconsider = _section(monitor, "private static void ReconsiderRefusalHandoffs()", "\n    }\n\n")
    # A parked window that turns into a denied one goes back to Handle, whose raw deny path cancels and latches.
    denied = reconsider.index("DialogStructuralIdentity.Denied(ClassName(window), WindowText(window))")
    assert denied < reconsider.index("TryRefusalReceipt(")
    assert "Seen.TryRemove(window, out _);" in reconsider[denied:reconsider.index("TryRefusalReceipt(")]


def test_reconsider_releases_a_refused_window_without_latch_and_latches_an_unhandled_one():
    monitor = _monitor()
    loop = _section(monitor, "private static void MonitorLoop()", "private static void Handle(IntPtr window)")
    assert loop.index("ReconsiderRefusalHandoffs();") < loop.index("FindBlockingDialog()")
    reconsider = _section(monitor, "private static void ReconsiderRefusalHandoffs()", "\n    }\n\n")
    refused = reconsider[reconsider.index("TryRefusalReceipt("):reconsider.index("var expired =")]
    assert 'WriteIncident("refused-by-action", "DIALOG_POLICY_ACTION_REFUSED"' in refused
    assert "Block(" not in refused and "_hardStop" not in refused
    assert "if (!open && TryRefusalReceipt(window, handoff))" in reconsider
    unhandled = reconsider[reconsider.index("var expired ="):]
    for condition in ("now - handoff.FirstSeenUtc > RefusalHandoffTimeout", "now - gone > RefusalReceiptGrace", "open && !handoff.SessionPaths.Any(File.Exists)"):
        assert condition in unhandled
    assert 'WriteIncident("blocked-unknown", "DIALOG_POLICY_UNKNOWN"' in unhandled
    assert 'Block("DIALOG_POLICY_UNKNOWN", receipt, handoff.Fingerprint,' in unhandled
    assert "TimeSpan RefusalHandoffTimeout = TimeSpan.FromSeconds(25)" in monitor


def test_refusal_receipt_is_bound_to_session_process_window_and_episode():
    receipt = _section(_monitor(), "private static bool TryRefusalReceipt(", "\n    }\n")
    for check in ('"org.etch.action-dialog-refusal"', 'GetProperty("process_id").GetInt32() == Environment.ProcessId',
                  'GetProperty("process_started_utc").GetDateTimeOffset() == ProcessStartedUtc',
                  'GetProperty("session_id").GetString() == Path.GetFileNameWithoutExtension(session)',
                  'GetProperty("window_handle").GetInt64() == window.ToInt64()',
                  'GetProperty("class_name").GetString() == handoff.Fingerprint.ClassName',
                  'GetProperty("closed_utc").GetDateTimeOffset() >= handoff.FirstSeenUtc',
                  "File.Delete(candidate)"):
        assert check in receipt
