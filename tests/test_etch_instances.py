import io
import json
from pathlib import Path
from unittest.mock import patch

import pytest

from etch_for_altium import etch_daily
from etch_for_altium.etch_instances import instance_context, selected_instance, validate_instance
from etch_for_altium.managed_bridge import ManagedBridge, ManagedBridgeError


@pytest.mark.parametrize("value", ["../x", "a/b", "a\\b", "bad id", "UPPER", "a" * 33, " x", "é"])
def test_instance_rejects_paths_and_unbounded_identifiers(value):
    with pytest.raises(ValueError):
        validate_instance(value)


def test_context_is_scoped_and_restored():
    assert selected_instance() is None
    with instance_context("secondary"):
        assert selected_instance() == "secondary"
        with instance_context("default"):
            assert selected_instance() == "default"
        assert selected_instance() == "secondary"
    assert selected_instance() is None


def test_named_profile_never_inherits_default(tmp_path):
    base = tmp_path / "config.json"
    base.write_text(json.dumps({"url": "https://default:8766", "token_file": "default-token"}))
    env = {"ETCH_CONFIG": str(base)}
    with pytest.raises(ValueError, match="never falling back"):
        etch_daily.load_settings(env, instance="secondary")
    profile = tmp_path / "instances/secondary/config.json"
    profile.parent.mkdir(parents=True)
    profile.write_text(json.dumps({"url": "https://default:8766/instances/secondary"}))
    settings = etch_daily.load_settings(env, instance="secondary")
    assert settings.url.endswith("/instances/secondary")
    assert settings.token_file is None
    assert settings.instance_id == "secondary"
    assert settings.host_work_root == r"C:\Etch\instances\secondary\work"
    assert settings.state_dir.parts[-2:] == ("instances", "secondary")
    assert etch_daily.load_settings(env).url == "https://default:8766"


class Response(io.BytesIO):
    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()


def test_wrong_or_old_endpoint_is_rejected_before_named_mutation():
    for payload in ({"status": "ok", "instance_id": "default"}, {"status": "ok"}):
        with patch("etch_for_altium.managed_bridge.urlopen", return_value=Response(json.dumps(payload).encode())) as request:
            bridge = ManagedBridge("https://host/instances/secondary", "x" * 32, instance_id="secondary")
            with pytest.raises(ManagedBridgeError, match="no mutation submitted"):
                bridge.submit("project.save", {})
            assert request.call_count == 1
            assert request.call_args.args[0].get_method() == "GET"


def test_named_post_carries_selector_after_matching_health():
    responses = [Response(b'{"instance_id":"secondary","status":"ok"}'), Response(b'{"id":"j","status":"queued"}')]
    with patch("etch_for_altium.managed_bridge.urlopen", side_effect=responses) as request:
        assert ManagedBridge("https://host/instances/secondary", "x" * 32, instance_id="secondary").submit("system.ping", {})["id"] == "j"
        assert request.call_count == 2
        assert request.call_args.args[0].headers["X-etch-instance"] == "secondary"


def test_host_lease_precedes_markers_cleanup_and_selected_paths():
    root = Path(__file__).parents[1] / "native/managed-plugin/src/Etch.Plugin"
    module = (root / "AutomationModule.cs").read_text()
    assert module.index("InstanceConfiguration.AcquireLease(ServerConfig.Root)") < module.index("WriteLoadMarker();") < module.index("ReloadableWorkerHost.Initialize")
    assert 'AtomicDiagnosticFile.Write(ServerConfig.Root, $"{name}.txt", content);' in module  # diagnostics stay per instance
    config = (root / "InstanceConfiguration.cs").read_text()
    assert "FileShare.Read" in config
    assert 'Path.Combine(baseRoot, "instances", id)' in config
    http = (root / "ManagedHttpHost.cs").read_text()
    assert http.index('"INSTANCE_MISMATCH"') < http.index('path == "/v1/jobs"')
    assert "RequestSignatureCore.RoutePath(absolutePath, routeBase)" in http          # S8-H10: shared with the signer
    core = (root.parent / "Etch.ProviderData/RequestSignatureCore.cs").read_text()
    assert "absolutePath[routeBase.Length..]" in core


def test_shared_document_ownership_and_instance_writer_are_separate():
    root = Path(__file__).parents[1] / "native/managed-plugin/src/Etch.Plugin"
    recovery = (root / "JobRecovery.cs").read_text()
    assert 'Path.Combine(InstanceConfiguration.BaseRoot, "instance-resource-locks")' in recovery
    assert "FileAccess.ReadWrite, FileShare.None" in recovery
    assert "_resourceHandles.Clear();" in recovery
    assert 'Path.Combine(ServerConfig.Root, "document-locks")' in recovery
    dispatcher = (root / "MainThreadDispatcher.cs").read_text()
    assert 'NativeWriter." + ServerConfig.InstanceId' in dispatcher


@pytest.mark.parametrize("argv", [["--instance", "secondary", "doctor"], ["doctor", "--instance", "secondary"]])
def test_cli_selector_is_scoped_before_or_after_verb(argv, monkeypatch):
    from etch_for_altium import etch_cli
    captured = []
    monkeypatch.setattr(etch_cli, "_main", lambda args: captured.append(selected_instance()) or 0)
    assert etch_cli.main(argv) == 0
    assert captured == ["secondary"]
    assert selected_instance() is None


def test_named_artifact_upload_is_identity_checked(tmp_path):
    source = tmp_path / "small.json"
    source.write_text("{}")
    responses = [Response(b'{"instance_id":"secondary"}'), Response(b'{"status":"uploaded"}')]
    with patch("etch_for_altium.managed_bridge.urlopen", side_effect=responses) as request:
        bridge = ManagedBridge("https://host/instances/secondary", "x" * 32, instance_id="secondary")
        assert bridge.upload_artifact(source, r"C:\scratch\small.json")["status"] == "uploaded"
        assert request.call_args.args[0].headers["X-etch-instance"] == "secondary"


def test_named_standalone_host_scripts_do_not_use_shared_defaults():
    windows = Path(__file__).parents[1] / "windows"
    reload = (windows / "etch-dev-reload.ps1").read_text()
    assert 'incoming-instances\\$InstanceId' in reload
    assert reload.index("if (-not $WorkRoot)") < reload.index("Remove-Item -LiteralPath $stage")
    invoke = (windows / "invoke-managed-action.ps1").read_text()
    assert "ContainsKey('ConfigPath')" in invoke
    assert invoke.index("$health.instance_id -ne $InstanceId") < invoke.index("-Method Post")
    watchdog = (windows / "run-managed-altium-watchdog.ps1").read_text()
    assert "$env:ETCH_ALTIUM_INSTANCE=$InstanceId" in watchdog
    assert "ContainsKey('StateRoot')" in watchdog
    assert "$readyProbe.process_id-eq$process.Id" in watchdog
