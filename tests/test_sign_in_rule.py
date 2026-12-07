"""Owner rule 2026-12-06: etch never triggers, uses or completes an Altium 365 / account sign-in.

A sign-in window is cancelled/closed without typing and the job fails fast with ALTIUM_SIGN_IN_REQUIRED;
the client never dismisses-and-retries around it."""
import re
from pathlib import Path

import pytest

from etch_for_altium.managed_bridge import SIGN_IN_CODE, ManagedBridge, ManagedBridgeError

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
