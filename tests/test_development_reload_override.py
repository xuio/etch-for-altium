from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "native/managed-plugin/src/Etch.Plugin"


def test_reload_override_is_default_off_and_explicitly_observable() -> None:
    config = (NATIVE / "ServerConfig.cs").read_text()
    host = (NATIVE / "ReloadableWorkerHost.cs").read_text()
    assert "bool DevelopmentUnlimitedWorkerReloads = false" in config
    assert "ServerConfig.LastGood(null!) is { DevelopmentWorkerReload: true, DevelopmentUnlimitedWorkerReloads: true }" in host
    assert "reload_ceiling_disabled = ceilingDisabled" in host
    assert "!ReloadCeilingDisabled && retained >= budget" in host


def test_reload_override_does_not_remove_memory_or_document_budgets() -> None:
    lifecycle = (NATIVE / "DocumentLifecycle.cs").read_text()
    assert "reload_ceiling_disabled = ReloadableWorkerHost.ReloadCeilingDisabled" in lifecycle
    assert "memory > budget.MemoryCeilingBytes" in lifecycle
    assert "_peakPrivateMemory > _budget.MemoryCeilingBytes" in lifecycle
    assert "LifecycleMaximumOpenDocuments" in lifecycle
