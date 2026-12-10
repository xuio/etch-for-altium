"""Release installs are safe and tidy (hot reload off, configurable policy roots, no test-only
approval switch in public builds, job error log retention) without breaking the dev host."""
import re
from pathlib import Path

import pytest

from etch_for_altium import etch_ops

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "native/managed-plugin/src/Etch.Plugin"
WINDOWS = ROOT / "windows"


# --------------------------------------------------------------------------- 1. hot reload off in release

def test_worker_reload_key_defaults_off_and_gates_the_unlimited_override():
    config = (NATIVE / "ServerConfig.cs").read_text()
    host = (NATIVE / "ReloadableWorkerHost.cs").read_text()
    assert "bool DevelopmentWorkerReload = false" in config
    assert "internal static bool ReloadEnabled => ServerConfig.LastGood(null!)?.DevelopmentWorkerReload ?? false;" in host
    assert "ServerConfig.LastGood(null!) is { DevelopmentWorkerReload: true, DevelopmentUnlimitedWorkerReloads: true }" in host
    # The first load at plugin start does not go through Reload(); a reload with no active worker is recovery.
    initialize = host[host.index("internal static void Initialize("):host.index("internal static bool HasExclusiveOperation")]
    assert "LoadCandidate(SourcePath(), null)" in initialize and "ReloadEnabled" not in initialize
    reload = host[host.index("internal static object Reload("):]
    assert reload.index('"WORKER_RELOAD_DISABLED"') < reload.index("LoadCandidate(")
    assert "if (_active is not null && !ReloadEnabled)" in reload
    assert "reinstalling" in reload and "developmentWorkerReload=true" in reload
    assert "reload_enabled = reloadEnabled" in host and "bool reload_enabled, WorkerBuild? build = null);" in host
    lifecycle = (NATIVE / "DocumentLifecycle.cs").read_text()
    assert lifecycle.count('{ "reload_enabled", ReloadableWorkerHost.ReloadEnabled }') == 2
    assert "reload_enabled = ReloadableWorkerHost.ReloadEnabled" in lifecycle


@pytest.mark.parametrize("worker,expected", [
    ({"ready": True, "generation": 1, "reload_enabled": False, "reload_budget": 8, "retained_context_count": 0},
     ("ok", "worker", "generation 1 (hot reload off: release install)", "")),
    ({"ready": True, "generation": 3, "reload_enabled": True, "reload_budget": 8, "retained_context_count": 2},
     ("ok", "worker", "generation 3, 6 hot reloads left", "")),
    ({"ready": True, "generation": 3, "reload_budget": 8, "retained_context_count": 2},        # older plugin
     ("ok", "worker", "generation 3, 6 hot reloads left", "")),
    ({"ready": True, "generation": 9, "reload_enabled": True, "reload_budget": 8, "retained_context_count": 8,
      "restart_required": True}, ("warn", "worker", "generation 9, 0 hot reload(s) left", "restart Altium soon")),
    ({"ready": False}, ("fail", "worker", "action worker not loaded", "restart Altium; if it stays unloaded, re-run `etch setup` on the host")),
])
def test_doctor_worker_row(worker, expected):
    assert etch_ops.worker_check(worker) == expected
    if worker.get("reload_enabled") is False:
        assert "reloads left" not in etch_ops.worker_check(worker)[2]


def test_dev_reload_refuses_early_when_the_target_reports_reload_off(monkeypatch):
    monkeypatch.setattr(etch_ops, "_run", lambda command: pytest.fail(f"deployed anyway: {command}"))
    with pytest.raises(RuntimeError, match="hot reload off.*etch dev install"):
        etch_ops.dev_deploy("reload", target="host", health={"worker": {"ready": True, "reload_enabled": False}})
    assert etch_ops.dev_reload_refusal({"worker": {"reload_enabled": True}}) is None
    assert etch_ops.dev_reload_refusal({"worker": {}}) is None           # older plugin: the host decides
    assert etch_ops.dev_reload_refusal(None) is None                      # unreachable: the host script decides


def test_dev_install_enables_reload_through_the_key_helper_before_altium_starts():
    dev = (WINDOWS / "etch-dev-install-host.ps1").read_text()
    call = dev.index("set-server-json-keys.ps1")
    assert dev.index("install-plugin.ps1") < call < dev.index("Start-ScheduledTask -TaskName $launchTask")
    assert "@keysTarget -Json '{\"developmentWorkerReload\":true}' -Apply" in dev and "$keysTarget = @{ AllInstances = $true }" in dev


def test_dev_install_applies_site_keys_and_always_restarts_altium():
    dev = (WINDOWS / "etch-dev-install-host.ps1").read_text()
    keys_block = dev[dev.index("$siteConfigs = $null"):dev.index("Start-ScheduledTask -TaskName $launchTask")]
    assert keys_block.startswith("$siteConfigs = $null\ntry {") and "} catch {" in keys_block
    assert "@keysTarget -JsonFile $siteKeys -Apply" in keys_block and "etch-dev-server-keys.json" in dev
    assert "site_server_keys = ($siteConfigs -join ',')" in dev
    text = (WINDOWS / "set-server-json-keys.ps1").read_text()
    assert "catch [System.IO.IOException]" in text and "[IO.File]::Delete($temporary)" in text


def test_dev_archive_stages_site_server_keys(tmp_path, monkeypatch):
    import tarfile
    keys = tmp_path / "keys.json"
    keys.write_text('{"protectedPathFragments": ["\\\\x"]}')
    monkeypatch.setenv("ETCH_DEV_SERVER_KEYS", str(keys))
    monkeypatch.setattr(etch_ops, "re_overlay_root", lambda: None)
    monkeypatch.setattr(etch_ops, "DEV_SOURCES", ())
    monkeypatch.setattr(etch_ops, "_build_identity", lambda: {"commit": "0" * 40, "dirty": False})
    archive = tmp_path / "a.tar.gz"
    etch_ops._dev_archive(archive)
    with tarfile.open(archive) as tar:
        assert sorted(tar.getnames()) == ["etch-build-identity.json", "etch-dev-server-keys.json"]
    monkeypatch.setenv("ETCH_DEV_SERVER_KEYS", str(tmp_path / "absent.json"))
    with pytest.raises(RuntimeError, match="dev_server_keys file not found"):
        etch_ops._dev_archive(tmp_path / "b.tar.gz")


def test_server_json_key_helper_is_dry_run_by_default_keeps_keys_and_hides_secrets():
    text = (WINDOWS / "set-server-json-keys.ps1").read_text()
    assert "[switch]$Apply" in text and "elseif ($Apply) { 'written' } else { 'planned' }" in text
    assert "Remove-TypeData System.Array" in text and "function Convert-Node" in text and "return , $out" in text
    assert "-Encoding UTF8" in text and "[Text.UTF8Encoding]::new($false)" in text and "-Depth 32" in text
    assert "catch { throw \"not valid JSON: $What\" }" in text                # parser text never echoed
    assert "token|secret|hmac|password|assertion" in text and "<redacted>" in text
    assert "instances" in text and "Etch\\Plugin" in text
    assert not re.search(r"Remove-Item|\$config\s*=\s*\[ordered\]|\$config\s*=\s*@\{", text, re.I)  # never rebuilds the object
    assert "$config.PSObject.Properties.Remove($existing.Name)" in text       # recased key replaced, others kept


def test_setup_never_sets_development_keys_and_upgrade_gate_does_not_reload():
    setup = (ROOT / "src/etch_for_altium/etch_setup.py").read_text()
    assert "developmentWorkerReload" not in setup and "DevelopmentWorkerReload" not in setup
    upgrade = (ROOT / "src/etch_for_altium/etch_upgrade.py").read_text()
    gate = (NATIVE / "UpgradeGateActions.cs").read_text()
    assert "system.worker.reload" not in upgrade and "ReloadableWorkerHost.Reload(" not in gate
    docs = (ROOT / "docs/STANDALONE.md").read_text()
    assert "`developmentWorkerReload`" in docs and "WORKER_RELOAD_DISABLED" in docs


# --------------------------------------------------------------------------- 2. configurable candidate roots

def test_policy_code_carries_no_private_paths():
    sources = "\n".join(path.read_text() for folder in ("Etch.Plugin", "Etch.Worker", "Etch.ProviderData")
                        for path in (NATIVE.parent / folder).rglob("*.cs") if "/obj/" not in str(path) and "/bin/" not in str(path))
    for private in ("codex-research", "\\\\hardware\\\\altium", "hardware\\altium\\bal" "dower", "D:\\\\CAD", "D:\\CAD"):
        assert private not in sources, private


def test_candidate_roots_and_protected_fragments_are_validated_server_json_keys():
    config = (NATIVE / "ServerConfig.cs").read_text()
    assert "string[]? GovernedCandidateRoots = null" in config and "string[]? ProtectedPathFragments = null" in config
    assert "GovernedCandidateRoots must be plain folder names" in config
    assert "ProtectedPathFragments must be non-empty path fragments" in config
    for name in ("SchematicActions.cs", "LibraryRuleCheckActions.cs", "NativeProcessPolicy.cs"):
        assert "IsProtectedPath(normalized)" in (NATIVE / name).read_text(), name
    docs = (ROOT / "docs/STANDALONE.md").read_text()
    assert "`governedCandidateRoots`" in docs and "`protectedPathFragments`" in docs


# --------------------------------------------------------------------------- 3. test-only approvals: monorepo builds only

def test_test_host_approvals_compile_only_in_monorepo_builds():
    src = NATIVE.parent
    targets = (src / "EtchReOverlay.targets").read_text()
    assert "$(DefineConstants);ETCH_TEST_HOST_APPROVALS" in targets
    assert "<DefineConstants Condition=\"'$(EtchTestHostApprovals)' == 'true'\">" in targets
    overlay_props = ROOT.parent / "etch-overlay.props"   # monorepo only; a public tree has no overlay
    assert not overlay_props.is_file() or ("<EtchTestHostApprovals Condition=\"'$(EtchReleaseBuild)' != 'true'\">true</EtchTestHostApprovals>"
                                           in overlay_props.read_text())   # the release profile drops it
    plugin = (src / "Etch.Plugin/Etch.Plugin.csproj").read_text()
    channel_item = "<Compile Include=\"$(EtchReOverlayDir)plugin\\TestHostApproval.cs\" Link=\"TestHostApproval.cs\" Condition=\"'$(EtchTestHostApprovals)' == 'true'\" />"
    assert channel_item in plugin
    assert "<Compile Remove=\"TestHostApprovalPublic.cs\" Condition=\"'$(EtchTestHostApprovals)' == 'true'\" />" in plugin
    worker = (src / "Etch.Worker/Etch.Worker.csproj").read_text()
    assert channel_item in worker
    assert "Link=\"TestHostApprovalPublic.cs\" Condition=\"'$(EtchTestHostApprovals)' != 'true'\"" in worker
    assert not (NATIVE / "TestHostApproval.cs").exists()   # the channel lives in the private overlay
    stub = (NATIVE / "TestHostApprovalPublic.cs").read_text()
    for private in ("plugin/TestHostApproval.cs", "provider-data/TestHostApprovalCore.Minting.cs"):
        channel = ROOT.parent / "etch-re-overlay" / private
        if channel.is_file():
            assert channel.read_text().startswith("#if ETCH_TEST_HOST_APPROVALS\n") and channel.read_text().rstrip().endswith("#endif")
    core = (src / "Etch.ProviderData/TestHostApprovalCore.cs").read_text()
    assert "CreateApproval(" not in core and "RequirePermitted(" not in core and "HostInstances =" not in core
    assert stub.startswith("#if !ETCH_TEST_HOST_APPROVALS\n") and "reason=not-in-this-build" in stub
    assert "CreateApproval" not in stub and "TestOnlyHostApprovals" not in stub and "RequirePermitted" not in stub
    config = (NATIVE / "ServerConfig.cs").read_text()
    assert "#if !ETCH_TEST_HOST_APPROVALS\n        if (config.TestOnlyHostApprovals)\n            NoteIgnoredTestHostApprovals();" in config
    assert "Interlocked.Exchange(ref _testHostApprovalsNoted, 1)" in config


# --------------------------------------------------------------------------- 4. job error log retention

def test_job_error_logs_go_to_logs_jobs_with_bounded_retention():
    log = (NATIVE / "JobErrorLog.cs").read_text()
    assert 'Path.Combine(ServerConfig.Root, "logs", "jobs")' in log
    assert "internal const int Keep = 200;" in log and "internal const int PruneEvery = 50;" in log
    assert "TimeSpan.FromDays(30)" in log and '"job-*error.txt"' in log
    assert "SearchOption.TopDirectoryOnly" in log and "FileAttributes.ReparsePoint" in log
    assert "Interlocked.Increment(ref _writes) % PruneEvery == 0" in log
    assert "index < Keep && nowUtc - file.LastWriteTimeUtc <= MaxAge" in log
    assert "throw" not in log.split("internal static void Write(")[1]               # write + prune never throw
    dispatcher = (NATIVE / "MainThreadDispatcher.cs").read_text()
    assert 'JobErrorLog.Write(job.Id, "error", ex.ToString());' in dispatcher
    assert 'JobErrorLog.Write(job.Id, "lifecycle-error", lifecycleError.ToString());' in dispatcher
    assert 'WriteDiagnostic($"job-{job.Id}' not in dispatcher
    module = (NATIVE / "AutomationModule.cs").read_text()
    assert module.index("JobErrorLog.Prune();") < module.index("ReloadableWorkerHost.Initialize(client, _uiDispatcher);")
    assert 'WriteDiagnostic("loaded"' in module                                       # status files stay put


def test_additional_work_roots_are_validated_and_anchor_canaries_and_candidates():
    config = (NATIVE / "ServerConfig.cs").read_text()
    paths = (ROOT / "native/managed-plugin/src/Etch.ProviderData/EtchPaths.cs").read_text()
    host = (ROOT / "native/managed-plugin/src/Etch.ProviderData/TestHostApprovalCore.cs").read_text()
    assert "string[]? AdditionalWorkRoots = null" in config
    # invalid or out-of-root entries are ignored, never granted (tests/test_additional_work_roots.py)
    assert "if (!IsValidWorkRoot(root))" in paths and "outside this instance's allowedRoots" in paths
    assert config.index("EtchPaths.SetAdditionalWorkRoots(config.AdditionalWorkRoots)") > config.index("EtchPaths.PartitionWorkRoots(")
    assert "WorkRoots.Any(root => path.StartsWith(root + " in paths and "Volatile.Write(ref workRoots" in paths
    assert "EtchPaths.WorkRoots.Select(work => work + " in host
    assert "AltiumAutomation" not in paths + config + host                    # monorepo roots live in host keys only


def test_dev_install_health_check_gets_the_target_url_in_both_modes(monkeypatch, tmp_path):
    import types
    from etch_for_altium import etch_platform
    commands = []
    monkeypatch.setattr(etch_ops, "_dev_archive", lambda archive: archive.write_bytes(b""))
    monkeypatch.setattr(etch_ops, "_run", lambda command: commands.append(command) or 'ETCH_STAGING=D:\\Home\\op\\.etch-dev-staging\\ab\n{"status": "installed"}')
    monkeypatch.setattr(etch_ops, "_settings_url", lambda: None)
    etch_ops.dev_deploy("install", target="admin@10.0.0.5", health={})
    assert "-BaseUri https://10.0.0.5:8766" in commands[-2][-1]          # no settings: derived from the ssh host
    monkeypatch.setattr(etch_ops, "_settings_url", lambda: "https://host.example:9000")
    etch_ops.dev_deploy("install", target="admin@10.0.0.5", health={})
    assert "-BaseUri https://host.example:9000" in commands[-2][-1]
    seen = {}
    monkeypatch.setattr(etch_ops, "HOST_INCOMING", str(tmp_path / "incoming"))
    monkeypatch.setattr(etch_ops, "DEV_SOURCES", ())
    monkeypatch.setattr(etch_ops.shutil, "copyfile", lambda *a: None)
    monkeypatch.setattr(etch_ops, "_settings_url", lambda: "http://127.0.0.1:8766")
    monkeypatch.setattr(etch_platform, "run_powershell", lambda script, *, file, arguments, timeout=None:
                        seen.setdefault("args", arguments) and types.SimpleNamespace(returncode=0, stdout='{"status": "installed"}', stderr=""))
    etch_ops._dev_deploy_local("etch-dev-install-host.ps1", str(tmp_path / "incoming"), "default")
    assert seen["args"][-2:] == ["-BaseUri", "http://127.0.0.1:8766"]
    assert "[string]$BaseUri = 'http://127.0.0.1:8766'" in (WINDOWS / "etch-dev-install-host.ps1").read_text()
