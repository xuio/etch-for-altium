"""Owner rule 2026-12-06 + OWNER H240 (2026-12-11): etch never triggers, uses or completes an Altium 365 / account sign-in.

A sign-in window is closed by WM_CLOSE without any input (the only button etch may ever press on it is the exact
Cancel), the incident is recorded and the job FAILS with ALTIUM_SIGN_IN_REQUIRED and the hint to sign in to Altium
yourself and retry. No advisory pass, no resubmit."""
import re
from pathlib import Path

import pytest

from etch_for_altium.managed_bridge import SIGN_IN_CODE, SIGN_IN_MESSAGE, ManagedBridge, ManagedBridgeError

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
IDENTITY = (PLUGIN / "DialogStructuralIdentity.cs").read_text(encoding="utf-8")
MONITOR = (PLUGIN / "DialogPolicyMonitor.cs").read_text(encoding="utf-8")
ACTION = (PLUGIN / "ActionDialogPolicy.cs").read_text(encoding="utf-8")
LIFECYCLE = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
BRIDGE = (ROOT / "src/etch_for_altium/managed_bridge.py").read_text(encoding="utf-8")
TYPING = ("WM_CHAR", "WmChar", "WM_SETTEXT", "WmSetText", "SendKeys", "SendInput", "keybd_event")


def _csharp_regex(method: str, constant: str) -> re.Pattern:
    # The method matches its pattern constant through DialogTextMatch.Deny (linear, bounded, fails closed).
    body = IDENTITY[IDENTITY.index(f"internal static bool {method}(string className, string title)"):]
    assert f"DialogTextMatch.Deny(className + \"\\n\" + title, {constant})" in body[:300]
    declaration = IDENTITY[IDENTITY.index(f"internal const string {constant} = "):]
    return re.compile(re.search(r'@"([^"]+)"', declaration).group(1), re.IGNORECASE)


SIGN_IN = _csharp_regex("SignIn", "SignInPattern")
DENIED = _csharp_regex("Denied", "DeniedPattern")
SIGN_IN_WINDOWS = ["Sign In", "Altium 365 Sign In", "Sign in to Altium 365", "Log In", "Login", "Account",
                   "Altium Account", "Enterprise Login", "Workspace Sign In", "Connect to A365"]
OTHER_WINDOWS = ["Board Shape", "Confirm", "Design Information", "Catalog Information", "Plugin Manager",
                 "Engineering Change Order", "Information"]


@pytest.mark.parametrize("title", SIGN_IN_WINDOWS)
def test_sign_in_windows_are_recognised_and_denied(title):
    assert SIGN_IN.search("TForm\n" + title) and DENIED.search("TForm\n" + title)


@pytest.mark.parametrize("title", OTHER_WINDOWS)
def test_ordinary_windows_are_not_sign_in(title):
    assert not SIGN_IN.search("TForm\n" + title)


def test_licence_windows_keep_the_licence_code():
    assert DENIED.search("TForm\nLicense Management") and not SIGN_IN.search("TForm\nLicense Management")
    assert '"ACTION_DIALOG_SIGNIN_LICENSE_DENIED"' in IDENTITY[IDENTITY.index("internal static string DeniedCode("):]
    assert f'SignInCode = "{SIGN_IN_CODE}"' in IDENTITY


def test_every_deny_site_uses_the_sign_in_code_and_never_types():
    monitor = (PLUGIN / "DialogPolicyMonitor.cs").read_text(encoding="utf-8")
    assert monitor.count("DialogStructuralIdentity.DeniedCode(fingerprint.ClassName, fingerprint.Title)") == 2
    assert 'Block("ACTION_DIALOG_SIGNIN_LICENSE_DENIED"' not in monitor
    action = (PLUGIN / "ActionDialogPolicy.cs").read_text(encoding="utf-8")
    assert 'new ApiException(403, "ACTION_DIALOG_SIGNIN_LICENSE_DENIED"' not in action
    cancel = action[action.index("CancelDenied("):]
    cancel = cancel[cancel.index("{"):cancel.index("return Task.CompletedTask;")]
    assert "DialogStructuralIdentity.DeniedCode(fingerprint.ClassName, fingerprint.Title)" in cancel
    for typing in ("WM_CHAR", "WmChar", "WM_SETTEXT", "WmSetText", "SendKeys", "SendInput", "keybd_event"):
        assert typing not in cancel, typing
    assert '"Cancel"' in cancel and "WmClose" in cancel


def test_the_shared_deny_lists_agree():
    shared = r"\blog[\s_-]*in\b|\blogin\b|\ba365\b"
    assert shared in (ROOT / "windows/dismiss-altium-dialog.ps1").read_text(encoding="utf-8")
    assert shared in (PLUGIN / "DialogRecovery.cs").read_text(encoding="utf-8")


def test_a_sign_in_stop_fails_fast_without_dismiss_and_retry(monkeypatch):
    handled = []
    bridge = ManagedBridge("http://host", "t", dialog_handler=lambda force: handled.append(force))

    def request(self, method, path, payload=None, **_):
        raise ManagedBridgeError(503, {"error": {"code": "DIALOG_OPERATOR_ATTENTION", "details": {
            "blocking_incident": {"code": SIGN_IN_CODE, "dialog_title": "Sign In"}}}})

    monkeypatch.setattr(ManagedBridge, "_request", request)
    with pytest.raises(ManagedBridgeError) as raised:
        bridge.submit("pcb.inspect", {})
    assert raised.value.payload["error"]["code"] == SIGN_IN_CODE and handled == []
    assert "never signs in" in raised.value.payload["error"]["message"]


def _block(text: str, start: str, end: str) -> str:
    body = text[text.index(start):]
    return body[:body.index(end)]


def test_the_message_tells_the_user_to_sign_in_and_retry():
    hint = "Sign in to Altium yourself, then retry"
    assert hint in IDENTITY[IDENTITY.index("internal const string SignInMessage = "):][:400]
    assert "Sign in to Altium yourself, then retry" in SIGN_IN_MESSAGE.replace('"', "")


def test_monitor_deny_sites_close_by_wm_close_only_and_record_the_incident():
    # Both raw deny sites: WM_CLOSE (no button, no typing), an incident receipt, then the blocking stop.
    sites = [m.start() for m in re.finditer(r"// Raw hard deny precedes|outcome == DialogDeclaredSettle.Outcome.Denied\)", MONITOR)]
    assert len(sites) == 2
    for start in sites:
        block = MONITOR[start:MONITOR.index("return;", MONITOR.index("Block(deniedCode", start))]
        assert "PostMessage(window, WmClose" in block and '"blocked-sign-in"' in block and "WriteIncident(" in block
        assert "Block(deniedCode, denied" in block and "BmClick" not in block
        for typing in TYPING:
            assert typing not in block, typing


def test_no_advisory_pass_and_no_dismissed_finding():
    for text in (IDENTITY, MONITOR, ACTION, LIFECYCLE, BRIDGE):
        assert "SIGN_IN_DISMISSED" not in text and "SignInDismissed" not in text and "sign-in-dismissed" not in text
    assert "SignInCloseWait" not in MONITOR and "DismissSignIn(" not in MONITOR


def test_cancel_denied_records_the_incident_and_fails():
    cancel = _block(ACTION, "private Task CancelDenied(", "return Task.CompletedTask;")
    assert '"denied-cancelled"' in cancel and "Failure ??= new ApiException(403, DialogStructuralIdentity.DeniedCode(" in cancel
    assert cancel.count("BmClick") == 1 and 'Text.Equals("Cancel"' in cancel


def test_after_child_parent_turning_into_sign_in_fails_clearly():
    # Edge case (4): the parent of an after-child chain becomes a sign-in window.
    chain = _block(ACTION, "private async Task<string?> PressAfterChild(", "followUp = NamedControl(")
    denied = chain[chain.index('if (Denied(content.ClassName + "\\n" + content.Title))'):]
    assert '"denied-closed"' in denied and '"WM_CLOSE"' in denied
    assert denied.index('"denied-closed"') < denied.index("Abandon(window, new ApiException(403, DialogStructuralIdentity.DeniedCode(content.ClassName")
    assert "DialogStructuralIdentity.DeniedMessage(content.ClassName" in denied and "return null;" in denied
    assert "BmClick" not in denied and "Activate(" not in denied
    for typing in TYPING:
        assert typing not in denied, typing
    abandon = _block(ACTION, "private void Abandon(nint window, ApiException failure)", "private async Task Handle(")
    assert "PostMessage(window, WmClose" in abandon and "BmClick" not in abandon and "Failure ??= failure" in abandon


def test_a_sign_in_stop_is_never_resubmitted(monkeypatch):
    calls = []
    bridge = ManagedBridge("http://host", "t", dialog_handler=lambda force: None)

    def request(self, method, path, payload=None, **_):
        calls.append((method, path))
        raise ManagedBridgeError(503, {"error": {"code": "DIALOG_OPERATOR_ATTENTION", "details": {
            "blocking_incident": {"code": SIGN_IN_CODE, "dialog_title": "Sign In"}}}})

    monkeypatch.setattr(ManagedBridge, "_request", request)
    with pytest.raises(ManagedBridgeError) as raised:
        bridge.submit("pcb.inspect", {})
    assert raised.value.payload["error"]["code"] == SIGN_IN_CODE
    assert [path for _, path in calls].count("/v1/jobs") == 1
    assert "client_findings" not in BRIDGE
