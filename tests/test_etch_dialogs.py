from pathlib import Path

import pytest

from etch_for_altium import etch_dialogs
from etch_for_altium.managed_bridge import ManagedBridge, ManagedBridgeError


class FakeBridge:
    def __init__(self, states):
        self.states = list(states)

    def _request(self, method, path, payload=None, **_):
        return self.states.pop(0) if len(self.states) > 1 else self.states[0]


def test_watch_dismisses_latched_dialog_once_per_incident(tmp_path, monkeypatch):
    incident = {"dialogTitle": "Error", "dialogClass": "TMessageForm", "receiptPath": "r1"}
    calls = []
    monkeypatch.setattr(etch_dialogs, "dismiss", lambda bridge, found, state_dir: calls.append(found) or
                        {"title": "Error", "class": "TMessageForm", "results": ["found=1"], "screenshots": [], "cleared": True})
    watch = etch_dialogs.DialogWatch(tmp_path, log=lambda line: None, interval_s=0, dismiss=True)
    watch.bridge = FakeBridge([{"status": "operator-attention", "last_incident": incident}])
    assert watch(False)["cleared"] is True
    watch(True)
    assert watch(True) is None                      # a dialog we cannot close is not retried forever
    assert len(calls) == 2


def test_watch_only_reports_by_default_and_dismisses_only_when_opted_in(tmp_path, monkeypatch):
    # Fail fast: a latched dialog was not admitted in its context, so etch reports it and never closes it on its own.
    incident = {"dialogTitle": "Error", "dialogClass": "TShowException", "receiptPath": "r2", "classification": "blocked-context"}
    calls, lines = [], []
    monkeypatch.setattr(etch_dialogs, "dismiss", lambda bridge, found, state_dir: calls.append(found) or {})
    monkeypatch.delenv("ETCH_AUTO_DISMISS_DIALOGS", raising=False)
    assert etch_dialogs.enabled() and not etch_dialogs.auto_dismiss()
    watch = etch_dialogs.DialogWatch(tmp_path, log=lines.append, interval_s=0)
    watch.bridge = FakeBridge([{"status": "operator-attention", "last_incident": incident}])
    assert watch(True) is None and watch(True) is None
    assert calls == [] and len(lines) == 1 and "does not close it" in lines[0] and "etch dialog dismiss" in lines[0]
    monkeypatch.setenv("ETCH_AUTO_DISMISS_DIALOGS", "1")
    assert etch_dialogs.auto_dismiss() and etch_dialogs.DialogWatch(tmp_path).dismiss
    monkeypatch.setenv("ETCH_AUTO_DISMISS_DIALOGS", "0")
    assert not etch_dialogs.enabled()
    # `etch dialog dismiss` is the explicit operator request and still closes.
    ops = (Path(etch_dialogs.__file__).parent / "etch_ops.py").read_text(encoding="utf-8")
    assert "DialogWatch(etch_daily.load_settings().state_dir, log=lambda line: None, dismiss=True)" in ops


def test_watch_is_quiet_when_ready_and_throttled(tmp_path):
    watch = etch_dialogs.DialogWatch(tmp_path, log=lambda line: None, interval_s=60)
    watch.bridge = FakeBridge([{"status": "ready"}])
    assert watch(False) is None
    watch.bridge = FakeBridge([{"status": "operator-attention", "last_incident": {"receiptPath": "x"}}])
    assert watch(False) is None                     # within the interval: no second check


@pytest.mark.parametrize("title,kind", [("Sign in", "TMessageForm"), ("License", "TMessageForm"), ("Account", "Form"), ("Altium 365", "Form"), ("Options", "TEnterpriseSignInForm"), ("", "TMessageForm"), ("Altium", "TDocumentForm")])
def test_recovery_deny_and_invalid_target_precede_any_bridge_or_remote_access(tmp_path, title, kind):
    class NeverBridge:
        def _request(self, *_args, **_kwargs):
            pytest.fail("denied target must not access the bridge")
    with pytest.raises(ValueError, match="DIALOG_RECOVERY_TARGET_INVALID_OR_DENIED"):
        etch_dialogs.dismiss(NeverBridge(), {"dialogTitle": title, "dialogClass": kind}, tmp_path)


def test_legacy_recovery_requires_instance_process_before_remote_work(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_dialogs, "_ssh", lambda *_: pytest.fail("must not reach SSH"))
    with pytest.raises(ValueError, match="DIALOG_RECOVERY_PROCESS_ID_REQUIRED"):
        etch_dialogs._dismiss_legacy(FakeBridge([{}]), {"title": "Error", "class": "TMessageForm"}, {}, tmp_path)


class ApiBridge:
    """Records requests; answers the dismiss route, the latch clear and the guard health."""

    def __init__(self, reply=None, error=None):
        self.calls, self.reply, self.error = [], reply, error

    def _request(self, method, path, payload=None, **kwargs):
        self.calls.append((method, path, payload, kwargs))
        if path == etch_dialogs.API_ROUTE:
            if self.error:
                raise self.error
            return self.reply
        return {"status": "ready"}


def _no_remote_shell(monkeypatch):
    import subprocess
    def refuse(*args, **_kwargs):
        pytest.fail(f"no ssh/scp/local shell expected: {args}")
    monkeypatch.setattr(subprocess, "run", refuse)
    monkeypatch.setattr(etch_dialogs, "_ssh", refuse)
    monkeypatch.setattr(etch_dialogs, "_scp", refuse)
    monkeypatch.setattr(etch_dialogs.time, "sleep", lambda *_: None)


@pytest.mark.parametrize("local", [False, True])
def test_dismiss_uses_signed_plugin_action_and_never_ssh(tmp_path, monkeypatch, local):
    import base64
    _no_remote_shell(monkeypatch)
    monkeypatch.setattr(etch_dialogs, "_local", lambda: local)
    monkeypatch.setenv("ETCH_HOST_SSH", "dev@example.invalid")   # even a configured dev target is not used
    png = base64.b64encode(b"\x89PNG fake").decode()
    bridge = ApiBridge({"result": "found=1 closed=True input=0", "process_id": 4242,
                        "screenshots": {"screen_png_base64": png, "dialog_png_base64": None}})
    result = etch_dialogs.dismiss(bridge, {"dialogTitle": "Error", "dialogClass": "TMessageForm"}, tmp_path)
    method, path, payload, kwargs = bridge.calls[0]
    assert (method, path) == ("POST", "/v1/dialog-policy/dismiss")
    assert payload == {"action": "system.dialog.dismiss", "params": {"title": "Error", "class": "TMessageForm", "timeout_s": 30}}
    assert kwargs["sign_action"] == "system.dialog.dismiss" and kwargs["sign_params"] == payload["params"]
    assert set(payload["params"]) == {"title", "class", "timeout_s"}       # no command, path or process id
    assert result["via"] == "api" and result["cleared"] is True and result["process_id"] == 4242
    assert len(result["screenshots"]) == 1 and Path(result["screenshots"][0]).read_bytes() == b"\x89PNG fake"
    assert ("POST", "/v1/dialog-policy/clear") in [(c[0], c[1]) for c in bridge.calls]


def test_dismiss_api_error_is_raised_in_remote_mode_without_ssh_fallback(tmp_path, monkeypatch):
    _no_remote_shell(monkeypatch)
    monkeypatch.setattr(etch_dialogs, "_local", lambda: False)
    monkeypatch.delenv("ETCH_HOST_SSH", raising=False)
    monkeypatch.setattr(etch_dialogs, "_ssh_target", lambda: (_ for _ in ()).throw(ValueError("none")))
    missing = ManagedBridgeError(404, {"error": {"code": "ROUTE_NOT_FOUND", "message": "old plugin"}})
    with pytest.raises(ManagedBridgeError):
        etch_dialogs.dismiss(ApiBridge(error=missing), {"dialogTitle": "Error", "dialogClass": "TMessageForm"}, tmp_path)
    refused = ManagedBridgeError(409, {"error": {"code": "DIALOG_RECOVERY_TARGET_NOT_LATCHED", "message": "x"}})
    with pytest.raises(ManagedBridgeError):
        etch_dialogs.dismiss(ApiBridge(error=refused), {"dialogTitle": "Error", "dialogClass": "TMessageForm"}, tmp_path)


def test_dismiss_falls_back_to_legacy_only_for_old_plugin_in_local_mode(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_dialogs, "_local", lambda: True)
    seen = []
    monkeypatch.setattr(etch_dialogs, "_dismiss_legacy", lambda *args: seen.append(args) or {"via": "legacy"})
    missing = ManagedBridgeError(404, {"error": {"code": "ROUTE_NOT_FOUND", "message": "old plugin"}})
    assert etch_dialogs.dismiss(ApiBridge(error=missing), {"dialogTitle": "Error", "dialogClass": "TMessageForm"}, tmp_path)["via"] == "legacy"
    assert len(seen) == 1


def test_plugin_dismiss_action_validates_structured_params_and_ships_script():
    root = Path(__file__).resolve().parents[1]
    source = (root / "native/managed-plugin/src/Etch.Plugin/DialogRecovery.cs").read_text()
    host = (root / "native/managed-plugin/src/Etch.Plugin/ManagedHttpHost.cs").read_text()
    assert 'internal const string Action = "system.dialog.dismiss";' in source
    assert 'JsonFields.Only(parameters, Action, "title", "class", "timeout_s", "screenshots");' in source
    assert "Environment.ProcessId" in source and "process_id = Environment.ProcessId" in source
    assert "DIALOG_RECOVERY_TARGET_NOT_LATCHED" in source and "DIALOG_RECOVERY_TARGET_DENIED" in source
    assert "DialogPolicyMonitor.LatchedIncident" in source and "DIALOG_RECOVERY_NOT_LATCHED" in source
    assert "LastIncident" not in source.replace("LatchedIncident", "")                     # never idle/delegated incidents
    monitor = (root / "native/managed-plugin/src/Etch.Plugin/DialogPolicyMonitor.cs").read_text()
    assert "HardStop && _blockingIncident is not null" in monitor
    block = monitor[monitor.index("private static void Block("):]
    assert "_blockingIncident = receipt ??" in block[:block.index("WriteHealth();")]
    assert 'found = result.StartsWith("found=1"' in source and "refused=plugin-stopping" in source
    assert "Kill(entireProcessTree: true)" in source and "MaxTimeoutSeconds = 60" in source
    assert 'Environment.SystemDirectory, "WindowsPowerShell"' in source       # no PATH lookup
    assert "ArgumentList.Add" in source and "UseShellExecute = false" in source
    route = host[host.index('"/v1/dialog-policy/dismiss" && context.Request.HttpMethod == "POST"'):]
    route = route[:route.index("return;")]
    assert "ValidateSignedRequest(context.Request, request)" in route and "DialogRecovery.Action" in route
    assert host.index("Authenticate(context.Request);") < host.index('"/v1/dialog-policy/dismiss" && context')
    install = (root / "windows/install-plugin.ps1").read_text()
    assert "'windows\\dismiss-altium-dialog.ps1'" in install and "'dismiss-altium-dialog.ps1')" in install
    from etch_for_altium import etch_setup
    assert "windows/dismiss-altium-dialog.ps1" in [name for _source, name in etch_setup.package_layout(root)]
    script = (root / "windows/dismiss-altium-dialog.ps1").read_text()
    assert "param([string]$WorkDir = '')" in script


def test_recovery_script_has_only_exact_owned_close_and_no_guessed_control_input():
    body = (Path(__file__).resolve().parents[1] / "windows/dismiss-altium-dialog.ps1").read_text()
    assert '$altiumPid = [int]$target.process_id' in body
    assert '$found.Count -gt 1' in body
    assert '$p -ne $altiumPid' in body
    assert '[W]::PostMessage($h, 0x0010' in body
    for forbidden in ('EnumChildWindows', '0x00F5', '0x0201', '0x0202', '0x0100', '0x0101', 'GetGUIThreadInfo', 'Select-Object -First 1'):
        assert forbidden not in body
    assert 'button_calls=0 mouse_calls=0 keyboard_calls=0' in body
    adapter = Path(etch_dialogs.__file__).read_text()
    assert 'bridge._request("GET", "/v1/health")' in adapter
    assert 'bridge._request("GET", "/v1/ready")' not in adapter


def test_submit_retries_once_after_dialog_handler(monkeypatch):
    handled = []
    bridge = ManagedBridge("http://host", "t", dialog_handler=lambda force: handled.append(force))
    replies = [ManagedBridgeError(503, {"error": {"code": "DIALOG_OPERATOR_ATTENTION"}}), {"id": "job1"}]

    def request(self, method, path, payload=None, **_):
        reply = replies.pop(0)
        if isinstance(reply, Exception):
            raise reply
        return reply

    monkeypatch.setattr(ManagedBridge, "_request", request)
    assert bridge.submit("pcb.inspect", {}) == {"id": "job1"}
    assert handled == [True]


def test_submit_other_errors_are_not_retried(monkeypatch):
    bridge = ManagedBridge("http://host", "t", dialog_handler=lambda force: None)

    def request(self, method, path, payload=None, **_):
        raise ManagedBridgeError(409, {"error": {"code": "NATIVE_STATE_STALE"}})

    monkeypatch.setattr(ManagedBridge, "_request", request)
    with pytest.raises(ManagedBridgeError):
        bridge.submit("pcb.inspect", {})


def test_job_warnings_are_reported_once(monkeypatch):
    seen = []
    bridge = ManagedBridge("http://host", "t", on_warning=seen.append)
    text = "Altium version not confirmed by the behavioral canary"
    monkeypatch.setattr(ManagedBridge, "get_job", lambda self, job_id, **_: {"id": job_id, "status": "succeeded", "warnings": [text]})
    bridge.wait_job("a")
    bridge.wait_job("b")
    assert seen == [text] and bridge.job_warnings == [text]


WPF_RAW_CLASS = "HwndWrapper[DefaultDomain;;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f]"


def test_wpf_dialog_raw_class_reaches_the_plugin_unchanged():
    # DISMISS-WPF-CLASS: the CLI forwards the raw GetClassName value the plugin latched; it neither drops nor canonicalizes it.
    target = etch_dialogs._target({"dialogTitle": "Error", "dialogClass": WPF_RAW_CLASS})
    assert target == {"title": "Error", "class": WPF_RAW_CLASS}
    with pytest.raises(ValueError, match="DIALOG_RECOVERY_TARGET_INVALID_OR_DENIED"):
        etch_dialogs._target({"dialogTitle": "Sign in", "dialogClass": WPF_RAW_CLASS})


def test_plugin_recovery_class_check_allows_only_the_strict_wpf_shape():
    root = Path(__file__).resolve().parents[1]
    source = (root / "native/managed-plugin/src/Etch.Plugin/DialogRecovery.cs").read_text()
    identity = (root / "native/managed-plugin/src/Etch.Plugin/DialogStructuralIdentity.cs").read_text()
    validate = source[source.index("internal static Target Validate("):source.index("internal static async Task<object> RunAsync(")]
    shape = validate.index("DialogStructuralIdentity.IsRecoveryWindowClass(windowClass)")
    denied = validate.index('windowClass is "TDocumentForm" or "TApplication" || Denied.IsMatch(windowClass + "\\n" + title)')
    assert shape < denied                                                     # shape first, main-window/account deny unchanged
    assert "ClassPattern" not in source                                       # no second, looser class pattern
    assert r'^HwndWrapper\[[A-Za-z0-9_.-]{1,64};;[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\]\z' in identity
    assert r'^[A-Za-z0-9_.:#$@-]{1,128}\z' in identity                        # \z: .NET $ would accept a trailing newline


def _untitled_lists():
    import re
    root = Path(__file__).resolve().parents[1]
    cs = (root / "native/managed-plugin/src/Etch.Plugin/DialogRecovery.cs").read_text()
    ps = (root / "windows/dismiss-altium-dialog.ps1").read_text()
    cs_list = re.search(r"UntitledClasses = new\(StringComparer\.Ordinal\) \{([^}]*)\}", cs).group(1)
    ps_list = re.search(r"\$untitled = @\(([^)]*)\)", ps).group(1)
    return (set(etch_dialogs.UNTITLED_RECOVERY_CLASSES), set(re.findall(r'"([^"]+)"', cs_list)),
            set(re.findall(r"'([^']+)'", ps_list)), cs, ps)


def test_untitled_dialog_of_a_registered_class_is_a_valid_recovery_target():
    # Incident e8748067 (par2, 2026-12-10): Altium's hint popup TGoldenHintForm has an empty title.
    target = etch_dialogs._target({"dialogTitle": "", "dialogClass": "TGoldenHintForm"})
    assert target == {"title": "", "class": "TGoldenHintForm"}
    assert etch_dialogs._target({"dialogTitle": None, "dialogClass": "TGoldenHintForm"})["title"] == ""


@pytest.mark.parametrize("title,kind", [("", "TUnknownForm"), ("", "TMessageForm"), (" ", "TGoldenHintForm"),
                                        ("", "tgoldenhintform"), ("", ""), ("", "TDocumentForm")])
def test_untitled_dialog_of_an_unregistered_class_is_still_refused(tmp_path, title, kind):
    class NeverBridge:
        def _request(self, *_args, **_kwargs):
            pytest.fail("refused target must not access the bridge")
    with pytest.raises(ValueError, match="DIALOG_RECOVERY_TARGET_INVALID_OR_DENIED"):
        etch_dialogs.dismiss(NeverBridge(), {"dialogTitle": title, "dialogClass": kind}, tmp_path)


def test_untitled_class_list_is_identical_in_adapter_plugin_and_script():
    py, cs, ps, cs_source, ps_source = _untitled_lists()
    assert py == cs == ps == {"TGoldenHintForm"}
    assert not any(etch_dialogs.DENIED_DIALOG.search(kind) for kind in py)
    # The plugin accepts an empty title only for a listed class and passes no other new authority to the helper.
    assert "title.Length == 0 ? !UntitledClasses.Contains(windowClass)" in cs_source
    assert "($Title -eq '' -and $Class -cnotin $untitled)" in ps_source
