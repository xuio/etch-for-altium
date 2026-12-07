"""Dialog errors and receipts carry structure only; a local loopback listener that is not registered yet is named."""
import json
from pathlib import Path
from types import SimpleNamespace

from etch_for_altium import dialog_privacy, etch_ops, etch_platform, managed_bridge
from etch_for_altium.managed_bridge import ManagedBridgeError

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SECRET = "Zebrafish-Orchard-7Q"   # a fake private folder/project name


def _old_host_unknown_dialog_error() -> dict:
    """The shape an unknown dialog error had before: the window's whole capture in details.fingerprint."""
    capture = {
        "className": "#32770", "title": "Export Rules to File", "controlId": None, "style": 0, "extendedStyle": 0,
        "automationStatus": "ok",
        "automationElements": [
            {"path": "0", "controlType": "ControlType.TreeItem", "className": "", "name": SECRET, "automationId": "", "frameworkId": "Win32"},
            {"path": "1", "controlType": "ControlType.ListItem", "className": "", "name": SECRET + " (pinned)", "automationId": "", "frameworkId": "DirectUI"},
        ],
        "controls": [
            {"path": "0", "className": "ToolbarWindow32", "text": f"Address: C:\\Users\\cad\\{SECRET}", "controlId": 1001},
            {"path": "1", "className": "Edit", "text": SECRET + ".RUL", "controlId": 1148},
            {"path": "2", "className": "Button", "text": "&Save", "controlId": 1},
            {"path": "3", "className": "Button", "text": "Cancel", "controlId": 2},
        ],
    }
    return {"error": {"code": "ACTION_DIALOG_UNKNOWN", "message": "Export Rules to File",
                      "details": {"fingerprint_sha256": "sha256:00", "fingerprint": capture,
                                  "native_text": {"status": "ok", "elements": [{"name": SECRET}], "authority": "x"}}}}


def test_scrub_keeps_structure_and_never_the_window_text():
    payload = _old_host_unknown_dialog_error()
    scrubbed = dialog_privacy.scrub(payload)
    text = json.dumps(scrubbed)
    assert SECRET not in text and "Users" not in text
    summary = scrubbed["error"]["details"]["fingerprint"]
    assert summary["dialog_class"] == "#32770" and summary["dialog_title"] == "Export Rules to File"
    assert summary["buttons"] == ["&Save", "Cancel"] and summary["control_count"] == 4
    assert summary["automation_element_count"] == 2
    assert scrubbed["error"]["details"]["native_text"]["element_count"] == 1
    assert scrubbed["error"]["details"]["fingerprint_sha256"] == "sha256:00"
    assert SECRET in json.dumps(payload)   # the input is not modified


def test_bridge_error_and_finished_job_are_scrubbed():
    error = ManagedBridgeError(422, _old_host_unknown_dialog_error())
    assert SECRET not in json.dumps(error.payload)
    bridge = SimpleNamespace(on_poll=None, poll_initial_s=0.0, _wait_deadline_s=lambda: None,
                             _wait_job=lambda *args: {"id": "j", "state": "failed", **_old_host_unknown_dialog_error()})
    job = managed_bridge.ManagedBridge.wait_job(bridge, "j")
    assert job["state"] == "failed" and SECRET not in json.dumps(job)
    assert job["error"]["details"]["fingerprint"]["buttons"] == ["&Save", "Cancel"]


def test_public_text_matches_the_host_rules():
    keep = ["Select Design Rules", "Import/Export", "Altium Designer (26.12)", "Export Rules...", "&Save"]
    assert [dialog_privacy.public_text(value) for value in keep] == keep
    assert dialog_privacy.public_text(SECRET + ".PrjPcb - Altium") == "<redacted> - Altium"
    assert dialog_privacy.public_text("\\\\server\\share\\" + SECRET) == "<redacted>"
    assert dialog_privacy.public_text("open /home/" + SECRET + " now") == "open <redacted> now"
    assert SECRET not in dialog_privacy.public_text(f"D:\\{SECRET} folder")


def test_host_sources_report_structure_only():
    policy = (PLUGIN / "ActionDialogPolicy.cs").read_text(encoding="utf-8")
    monitor = (PLUGIN / "DialogPolicyMonitor.cs").read_text(encoding="utf-8")
    cam = (PLUGIN / "CamBitmapDialogDriver.cs").read_text(encoding="utf-8")
    prompt = (PLUGIN / "NativeSavePrompt.cs").read_text(encoding="utf-8")
    # The unknown-dialog error: public identity, never the capture.
    assert "new { fingerprint_sha256 = hash, fingerprint }" not in policy
    assert "DialogPrivacy.PublicIdentity(JsonSerializer.SerializeToElement(fingerprint, JsonOptions.Default), hash)" in policy
    assert "[System.Text.Json.Serialization.JsonIgnore]\n        public object? ContentFingerprint" in policy
    # Incident receipts: identity + a hash of the native text, never the capture or the text.
    receipt = monitor[monitor.index("private static DialogIncidentSummary WriteIncident("):]
    receipt = receipt[:receipt.index("AtomicWrite(path")]
    assert "identity = DialogPrivacy.PublicIdentity(" in receipt and "\n                fingerprint,\n" not in receipt
    assert "native_text = nativeText\n" not in receipt and "element_count = nativeText.Elements.Length" in receipt
    delegation = monitor[monitor.index("private static void RecordActionDelegation("):]
    assert "CaptureNativeTextEvidence" not in delegation[:delegation.index("WriteHealth();")]
    assert "PublicControlText(Class(child), Text(child))" in cam
    assert "listed = rows.Select" not in prompt and "listed_other_count" in prompt
    dispatcher = (PLUGIN / "MainThreadDispatcher.cs").read_text(encoding="utf-8")
    assert "popupVisible ? DialogPrivacy.PublicText(popupTitle) : null" in dispatcher
    # Both caption readers (WM_GETTEXT and the InternalGetWindowText fallback) feed captures that leave the
    # process only through DialogPrivacy.
    assert "InternalGetWindowText" in policy and "InternalGetWindowText" in monitor


def test_delegation_is_acknowledged_on_the_first_matching_capture():
    policy = (PLUGIN / "ActionDialogPolicy.cs").read_text(encoding="utf-8")
    monitor = (PLUGIN / "DialogPolicyMonitor.cs").read_text(encoding="utf-8")
    wait = policy[policy.index("internal DelegationWait WaitForDelegation("):]
    wait = wait[:wait.index("internal sealed class Driver")]
    # One non-matching capture during a repaint no longer fails the episode; it re-checks until the deadline,
    # and a failure names its outcome (never acknowledged, or acknowledged but never matching).
    assert 'if (StructureMatches(allowed, current) && Match(window, current, allowed) is not null) return Result("acknowledged");' in wait
    assert "rechecks++;" in wait and '"acknowledged-not-matching"' in wait
    assert "return StructureMatches(allowed, current) && Match(window, current, allowed) is not null;" not in wait
    assert "outcome = delegation.Outcome" in policy
    handle = monitor[monitor.index("private static void Handle(IntPtr window)"):]
    loop = handle[:handle.index("} while (DateTimeOffset.UtcNow < stabilizationDeadline);")]
    assert "TryDelegateExpectedActionDialog(window, fingerprint, fingerprintHash, out var earlyEvidence)" in loop
    assert loop.index("earlyEvidence") < loop.index("registry.Policies.Where")
    assert loop.index("Denied(fingerprint.ClassName, fingerprint.Title)") < loop.index("earlyEvidence")


def _server(tmp_path, prefixes):
    path = tmp_path / "server.json"
    path.write_text(json.dumps({"prefixes": prefixes, "bearerToken": "t"}), encoding="utf-8")
    return path


def test_unregistered_loopback_hint(tmp_path):
    both = _server(tmp_path, ["http://127.0.0.1:8766/", "https://192.0.2.10:8766/"])
    hint = etch_platform.unregistered_loopback_hint("http://127.0.0.1:8766", both)
    assert hint and "Restart Altium to register the loopback prefix" in hint
    assert "ETCH_MODE=local and ETCH_URL=https://192.0.2.10:8766" in hint
    only_loopback = _server(tmp_path, ["http://127.0.0.1:8766/"])
    assert etch_platform.unregistered_loopback_hint("http://127.0.0.1:8766", only_loopback) is None
    assert etch_platform.unregistered_loopback_hint("https://192.0.2.10:8766", both) is None
    assert etch_platform.unregistered_loopback_hint("http://127.0.0.1:9999", both) is None
    assert etch_platform.unregistered_loopback_hint("http://127.0.0.1:8766", tmp_path / "missing.json") is None
    assert etch_platform.https_listener_url(["http://+:8766/", "https://192.0.2.10:8766/"]) == "https://192.0.2.10:8766"


def test_doctor_names_the_unregistered_loopback_prefix(tmp_path, monkeypatch):
    server = _server(tmp_path, ["http://127.0.0.1:8766/", "https://192.0.2.10:8766/"])
    settings = SimpleNamespace(url="http://127.0.0.1:8766", ca_file=None, local=True, server_config=str(server))
    fake = SimpleNamespace(base_url=settings.url, token="t", instance_id=None, ca_file=None)

    def refuse(*args, **kwargs):
        raise ManagedBridgeError(503, {"error": {"code": "HTTP_ERROR", "message": "HTTP Error 503: Service Unavailable"}})
    monkeypatch.setattr(managed_bridge, "server_proof_needed", lambda url, ca: True)
    monkeypatch.setattr(managed_bridge, "_check_server_proof", refuse)
    rows = []
    assert etch_ops.server_proof_row(lambda: fake, settings, lambda *row: rows.append(row)) is False
    assert rows[0][0:2] == ("fail", "listener") and "Restart Altium" in rows[0][3]
    # A refused loopback port fails the network step before the proof: doctor names the prefix there too.
    source = (ROOT / "src/etch_for_altium/etch_ops.py").read_text(encoding="utf-8")
    network = source[source.index("socket.create_connection((url.hostname, port), timeout=3)"):]
    assert network.index('add("fail", "listener"') < network.index('add("fail", "network"')
    rows.clear()
    remote = SimpleNamespace(url="http://127.0.0.1:8766", ca_file=None, local=False, server_config=None)
    etch_ops.server_proof_row(lambda: fake, remote, lambda *row: rows.append(row))
    assert rows[0][1] == "server proof"
