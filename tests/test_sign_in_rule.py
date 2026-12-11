"""Owner rule 2026-12-06 + OWNER H238 (2026-12-11): etch never triggers, uses or completes an Altium 365 / account sign-in.

A sign-in window is clicked away (exact Cancel or WM_CLOSE, never typing, never Sign in/OK/Yes), the job continues
and the incident is recorded as the finding ALTIUM_SIGN_IN_DISMISSED; only a window that does not close stops the job
with ALTIUM_SIGN_IN_REQUIRED."""
import re
from pathlib import Path

import pytest

from etch_for_altium.managed_bridge import SIGN_IN_CODE, SIGN_IN_DISMISSED_CODE, ManagedBridge, ManagedBridgeError

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
IDENTITY = (PLUGIN / "DialogStructuralIdentity.cs").read_text(encoding="utf-8")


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
    cancel = _method(action, "private async Task CancelDenied(")
    assert "DialogStructuralIdentity.DeniedCode(fingerprint.ClassName, fingerprint.Title)" in cancel
    for typing in TYPING:
        assert typing not in cancel, typing
    assert '"Cancel"' in cancel and "WmClose" in cancel


def test_the_shared_deny_lists_agree():
    shared = r"\blog[\s_-]*in\b|\blogin\b|\ba365\b"
    assert shared in (ROOT / "windows/dismiss-altium-dialog.ps1").read_text(encoding="utf-8")
    assert shared in (PLUGIN / "DialogRecovery.cs").read_text(encoding="utf-8")


TYPING = ("WM_CHAR", "WmChar", "WM_SETTEXT", "WmSetText", "SendKeys", "SendInput", "keybd_event", "WM_KEYDOWN", "WmKeyDown")
LIFECYCLE = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")


def _method(text: str, signature: str) -> str:
    body = text[text.index(signature):]
    return body[:body.index("\n    }\n") if signature.startswith("private static") else body.index("\n        }\n")]


def test_h238_monitor_dismisses_sign_in_and_lets_the_job_continue():
    monitor = (PLUGIN / "DialogPolicyMonitor.cs").read_text(encoding="utf-8")
    gate = ("if (DialogStructuralIdentity.SignIn(fingerprint.ClassName, fingerprint.Title) && "
            "DismissSignIn(window, fingerprint, fingerprintHash, observedUtc))\n                    return;")
    assert monitor.count(gate) == 2
    # Both raw deny sites try the dismissal before the hard-stop Block.
    for site in [m.start() for m in re.finditer(re.escape(gate), monitor)]:
        assert monitor.index("Block(deniedCode", site) - site < 900
    dismiss = _method(monitor, "private static bool DismissSignIn(")
    assert "PostMessage(window, WmClose" in dismiss and "NoteSignInDismissed()" in dismiss
    assert "DialogStructuralIdentity.SignInDismissedCode" in dismiss and '"dismissed-sign-in"' in dismiss
    assert "Block(" not in dismiss and "_hardStop" not in dismiss and "EnterDialogHardStop" not in dismiss
    for press in TYPING + ("BmClick", "BM_CLICK", "Invoke(", "SendMessage"):
        assert press not in dismiss, press


def test_h238_action_policy_closes_sign_in_without_failing_the_action():
    action = (PLUGIN / "ActionDialogPolicy.cs").read_text(encoding="utf-8")
    cancel = _method(action, "private async Task CancelDenied(")
    branch = cancel[cancel.index("if (DialogStructuralIdentity.SignIn(fingerprint.ClassName, fingerprint.Title))"):]
    branch = branch[:branch.index("return;")]
    assert "NoteSignInDismissed()" in branch and '"sign-in-dismissed"' in branch and "Failure" not in branch
    # The only press anywhere in the method is the exact "Cancel" button; never Sign in, OK, Yes or Login.
    assert cancel.count("BmClick") == 1 and 'value.Text.Equals("Cancel", StringComparison.OrdinalIgnoreCase)' in cancel
    for label in ('"Sign in"', '"Sign In"', '"OK"', '"Ok"', '"Yes"', '"Login"', '"Log in"'):
        assert label not in cancel, label
    # A sign-in window that stays open still fails the action with the sign-in code.
    assert cancel.index("Failure ??= new ApiException(403, DialogStructuralIdentity.DeniedCode(") > cancel.index("return;")


def test_h238_lifecycle_records_the_finding_without_failing_the_job():
    assert "DialogPolicyMonitor.SignInDismissedSequence - _signInDismissedBefore" in LIFECYCLE
    assert '{ "code", DialogStructuralIdentity.SignInDismissedCode }' in LIFECYCLE
    failed = LIFECYCLE[LIFECYCLE.index("var failed = actionOutcome"):]
    assert "DialogStructuralIdentity.SignInDismissedCode));" in failed[:400]
    assert f'SignInDismissedCode = "{SIGN_IN_DISMISSED_CODE}"' in IDENTITY


def _latched(code):
    return ManagedBridgeError(503, {"error": {"code": "DIALOG_OPERATOR_ATTENTION", "details": {
        "blocking_incident": {"code": code, "dialog_title": "Sign in", "dialog_class": "TConnectToEnterpriseForm"}}}})


def test_h238_bridge_clicks_a_latched_sign_in_away_and_continues_with_a_finding(monkeypatch):
    handled, calls = [], []
    bridge = ManagedBridge("http://host", "t", dialog_handler=lambda force: handled.append(force))

    def request(self, method, path, payload=None, **_):
        calls.append(path)
        if len(calls) == 1:
            raise _latched(SIGN_IN_CODE)
        return {"job_id": "j1", "status": "queued"}

    monkeypatch.setattr(ManagedBridge, "_request", request)
    job = bridge.submit("multiboard.erc.check", {})
    assert handled == [True] and len(calls) == 2 and job["job_id"] == "j1"
    assert [f["code"] for f in job["client_findings"]] == [SIGN_IN_DISMISSED_CODE]
    assert "never signs in" in job["client_findings"][0]["message"]


def test_h238_bridge_stops_when_the_sign_in_window_does_not_close(monkeypatch):
    handled = []
    bridge = ManagedBridge("http://host", "t", dialog_handler=lambda force: handled.append(force))

    def request(self, method, path, payload=None, **_):
        raise _latched(SIGN_IN_CODE)

    monkeypatch.setattr(ManagedBridge, "_request", request)
    with pytest.raises(ManagedBridgeError) as raised:
        bridge.submit("pcb.inspect", {})
    assert raised.value.payload["error"]["code"] == SIGN_IN_CODE and handled == [True]
    assert "did not close" in raised.value.payload["error"]["message"]
