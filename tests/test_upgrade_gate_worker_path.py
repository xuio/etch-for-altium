"""Upgrade-gate fingerprint must hash the worker actually in use, also on plugin instances."""
from pathlib import Path

NATIVE = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"


def test_fingerprint_does_not_assume_instance_root_holds_worker():
    gate = (NATIVE / "UpgradeGateActions.cs").read_text()
    assert '"worker", "current"' not in gate
    assert 'Path.Combine(WorkerDirectory(), "Etch.Worker.dll")' in gate
    assert 'Path.Combine(WorkerDirectory(), "Etch.ProviderData.dll")' in gate
    assert "ReloadableWorkerHost.ActiveWorkerDirectory()" in gate


def test_active_worker_directory_prefers_loaded_shadow_copy():
    host = (NATIVE / "ReloadableWorkerHost.cs").read_text()
    body = host.split("internal static string ActiveWorkerDirectory()", 1)[1].split("}", 1)[0]
    assert "_active?.ShadowRoot ?? Path.GetDirectoryName(SourcePath())" in body


def test_require_current_reports_daily_problem_when_fingerprint_fails():
    gate = (NATIVE / "UpgradeGateActions.cs").read_text()
    body = gate.split("internal static void RequireCurrent(string action)", 1)[1].split("throw new ApiException(409", 1)[0]
    assert body.index("try") < body.index("Fingerprint()")
