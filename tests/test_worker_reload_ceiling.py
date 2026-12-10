"""Worker reload ceiling and the dev auto-recycle (source checks; the live proof runs on a dev host)."""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin"
WINDOWS = ROOT / "windows"


def _read(path: Path) -> str:
    return path.read_text(encoding="utf-8")


def test_hard_limit_and_default_budget():
    config = _read(PLUGIN / "ServerConfig.cs")
    assert "internal const int MaxWorkerReloadBudget = 32;" in config
    assert "int WorkerReloadBudget = 16," in config
    assert "config.WorkerReloadBudget > MaxWorkerReloadBudget" in config
    assert "is < 1 or > 8" not in config and "hard limit is eight" not in config
    host = _read(PLUGIN / "ReloadableWorkerHost.cs")
    assert "private const int MaxRetainedContexts = ServerConfig.MaxWorkerReloadBudget;" in host


def test_reload_refuses_over_the_memory_ceiling_with_retained_generations():
    host = _read(PLUGIN / "ReloadableWorkerHost.cs")
    reload = host[host.index("internal static object Reload("):host.index("private static WorkerGeneration LoadCandidate(")]
    assert 'reason = "reload-budget"' in reload and 'reason = "memory-ceiling"' in reload
    assert "retained > 0 && ceiling is long limit && privateMemory > limit" in reload
    # Both refusals come before the candidate is loaded.
    assert reload.index('reason = "memory-ceiling"') < reload.index("candidate = LoadCandidate(")


def test_deploy_auto_recycles_only_dev_installs_through_the_watchdog():
    deploy = _read(WINDOWS / "deploy-managed-worker.ps1")
    recycle = deploy[deploy.index("function Invoke-EtchWorkerRecycle"):]
    # Dev installs only: the first statement refuses unless developmentWorkerReload is true.
    first = recycle.split("\n")[1]
    assert "$serverConfig.developmentWorkerReload-ne$true" in first and "throw" in first
    # A live watchdog must exist; the request is the watchdog's own planned-recycle marker, written without following links.
    assert "Join-Path $watchdogRoot 'state.json'" in recycle and "Get-Process -Id ([int]$watchdog.process_id)" in recycle
    assert "Write-EtchFileNoFollow (Join-Path $watchdogRoot 'recycle-after-job.requested') ([byte[]]@()) -KeepExisting" in recycle
    assert "Stop-Process" not in recycle
    # Success means a new X2 with the staged worker hash loaded; the receipt says so.
    assert "$after.process_id-ne$before.process_id -and $after.worker.ready -and $after.worker.sha256-eq$hash" in recycle
    assert "schema='org.etch.worker-auto-recycle'" in recycle and "Write-EtchTextNoFollow $EvidencePath $json" in recycle
    # Same watchdog folders as run-managed-altium-watchdog.ps1 / InstanceConfiguration.WatchdogRoot.
    assert "$watchdogRoot=if($InstanceId-ne'default'){Join-Path $configRoot 'watchdog'}else{'C:\\Etch\\evidence\\managed-watchdog'}" in deploy
    # Triggers: health says restart_required, or the reload is refused for the budget; -NoAutoRecycle opts out.
    assert "if(-not $NoAutoRecycle -and $health.worker.restart_required-eq$true)" in deploy
    assert "-not $NoAutoRecycle -and (Test-EtchBudgetExhausted $response)" in deploy
    assert "WORKER_RELOAD_BUDGET_EXHAUSTED" in deploy and "'WORKER_RESTART_REQUIRED'" in deploy


def test_staged_worker_precedes_the_recycle():
    deploy = _read(WINDOWS / "deploy-managed-worker.ps1")
    # X2 loads worker\current at start, so the build must be staged before any recycle request.
    assert deploy.index("$null=Write-EtchFileNoFollow $destination $bytes") < deploy.index("$health=Get-EtchWorkerHealth")
    assert deploy.index("if($StageOnly)") < deploy.index("$health=Get-EtchWorkerHealth")


def test_dev_reload_reports_the_recycle():
    reload = _read(WINDOWS / "etch-dev-reload.ps1")
    assert "$autoRecycled = ($deployed -join \"`n\") -match '\"schema\":\\s*\"org\\.etch\\.worker-auto-recycle\"'" in reload
    assert "status = $(if ($autoRecycled) { 'recycled' } else { 'reloaded' }); auto_recycled = [bool]$autoRecycled" in reload


def test_watchdog_planned_recycle_closes_altium_before_any_force_kill():
    watchdog = _read(WINDOWS / "run-managed-altium-watchdog.ps1")
    assert "[int]$GracefulExitSeconds=30" in watchdog
    loop = watchdog[watchdog.index("if(Test-Path -LiteralPath $recyclePath){"):watchdog.index("if(-not $process.HasExited){$process.WaitForExit()}")]
    # WM_CLOSE first, so Altium writes its LastWorkspace state on exit and a project closed before the recycle
    # stays closed; a force-kill keeps the old state, which the next X2 reopens. Force only after the bounded wait.
    close = loop.index("$closeSent=$process.CloseMainWindow()")
    wait = loop.index("$graceful=$closeSent -and $process.WaitForExit($GracefulExitSeconds*1000)")
    force = loop.index("if(-not $graceful){Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue}")
    assert close < wait < force
    assert loop.count("Stop-Process") == 1
    assert "Write-Event 'planned-recycle-stop' @{altium_process_id=$process.Id;close_sent=$closeSent;graceful=$graceful" in loop


def test_watchdog_planned_recycle_is_not_an_unexpected_exit():
    watchdog = _read(WINDOWS / "run-managed-altium-watchdog.ps1")
    planned = watchdog.index("Write-Event 'planned-recycle' @{")
    assert planned < watchdog.index("Write-Event 'unexpected-exit'")
    assert "$_.kind-eq'unexpected-exit'" in watchdog   # only unexpected exits count against the restart budget
