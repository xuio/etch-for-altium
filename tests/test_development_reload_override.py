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
    # PS-MEM-PEAK9/11: peak over C = min(K, max(cfg, B + H)) fails the report; end over cfg is the advisory
    # memory_restart_required; end over K arms the sticky refusal the next preflight enforces.
    assert "DocumentLifecycleCore.MemoryBudgetExceeded(_peakPrivateMemory, memoryCeiling)" in lifecycle
    assert "DocumentLifecycleCore.MemoryRestartRequired(endPrivateMemory, _budget.MemoryCeilingBytes)" in lifecycle
    assert "DocumentLifecycleCore.MemoryRestartArmed(endPrivateMemory, _budget.HardCapBytes)" in lifecycle
    assert "Interlocked.Exchange(ref _memoryRestartPending, 1)" in lifecycle
    assert "if (DocumentLifecycleSession.MemoryRestartPending)" in lifecycle
    assert '"MEMORY_RESTART_REQUIRED"' in lifecycle
    core = (NATIVE.parent / "Etch.ProviderData/DocumentLifecycleCore.cs").read_text()
    assert "MemoryBudgetExceeded(long peakPrivateMemory, long ceiling) => peakPrivateMemory > ceiling;" in core
    assert "MemoryRestartRequired(long endPrivateMemory, long configured) => endPrivateMemory > configured;" in core
    assert "MemoryRestartArmed(long endPrivateMemory, long hardCap) => endPrivateMemory > hardCap;" in core
    assert "ReloadCeilingDisabled" not in core
    assert "LifecycleMaximumOpenDocuments" in lifecycle
