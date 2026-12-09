"""`etch setup --add-root/--remove-root` and the plugin-config ACL. Fake paths only."""
import argparse
import json
from pathlib import Path

import pytest

from etch_for_altium import etch_host_config, etch_platform, etch_setup

ENV = {"PROGRAMDATA": r"C:\ProgramData", "SystemRoot": r"C:\Windows"}


def test_root_validation_matches_how_the_plugin_uses_roots():
    assert etch_host_config.normalize_root(r"D:\Work\\", env=ENV, check_disk=False) == r"D:\Work"
    assert etch_host_config.normalize_root("d:/work/sub/../proj", env=ENV, check_disk=False) == r"d:\work\proj"
    for bad, code in ((r"Work", "ROOT_INVALID"), (r"\\server\share", "ROOT_INVALID"), (r"D:\a:stream", "ROOT_INVALID"),
                      (r"D:\a*", "ROOT_INVALID"), ("D:\\", "ROOT_TOO_BROAD"), ("D:", "ROOT_INVALID"),
                      (r"C:\ProgramData\Etch\Plugin\instances", "ROOT_PROTECTED"), (r"C:\ProgramData", "ROOT_PROTECTED"),
                      (r"C:\Windows\Temp", "ROOT_PROTECTED"), (r"c:\programdata\etch", "ROOT_PROTECTED"),
                      ("C:\\ProgramData.", "ROOT_INVALID"), ("C:\\ProgramData \\x", "ROOT_INVALID"),
                      (r"C:\PROGRA~3", "ROOT_INVALID"), (r"D:\Work\LONGFO~1\x", "ROOT_INVALID"),
                      (" D:\\Work", "whitespace"), ("D:\\Work ", "whitespace"), (r"D:\Work\CON", "reserved"),
                      (r"D:\nul.txt\x", "reserved"), (r"D:\COM1 .log", "reserved"), (r"D:\lpt9", "reserved")):
        with pytest.raises(etch_host_config.HostConfigError, match=code):
            etch_host_config.normalize_root(bad, env=ENV, check_disk=False)


def _server(tmp_path, monkeypatch, **extra):
    server = tmp_path / "server.json"
    server.write_text(json.dumps({"prefixes": ["http://127.0.0.1:8766/"], "bearerToken": "t" * 64, "allowedRoots": [r"C:\Etch"]} | extra))
    monkeypatch.setattr(etch_platform, "server_config_path", lambda *a, **k: server)
    return server


def test_add_and_remove_root_rewrite_only_allowed_roots(tmp_path, monkeypatch):
    server = _server(tmp_path, monkeypatch, hmacSecret="s" * 64)
    logs = []
    summary = etch_host_config.change_roots([r"D:\Work", r"d:\work"], [], instance_id="default", dry_run=False,
                                            log=logs.append, step=logs.append, env=ENV, check_disk=False,
                                            health=lambda url: None)
    data = json.loads(server.read_text())
    assert summary["added"] == [r"D:\Work"] and data["allowedRoots"] == [r"C:\Etch", r"D:\Work"]
    assert summary["status"] == "written" and summary["plugin"]["applied"] is None      # no plugin reachable here
    assert data["bearerToken"] == "t" * 64 and data["hmacSecret"] == "s" * 64       # everything else kept
    assert not any("t" * 64 in line or "s" * 64 in line for line in logs)
    assert not list(tmp_path.glob("*.etch-tmp"))
    summary = etch_host_config.change_roots([], [r"d:\WORK\\"], instance_id="default", dry_run=False,
                                            log=logs.append, step=logs.append, env=ENV, check_disk=False,
                                            health=lambda url: None)
    assert summary["removed"] == [r"D:\Work"] and json.loads(server.read_text())["allowedRoots"] == [r"C:\Etch"]


def test_root_changes_dry_run_and_refusals(tmp_path, monkeypatch):
    server = _server(tmp_path, monkeypatch, additionalWorkRoots=[r"C:\Etch\more"])
    before = server.read_text()
    summary = etch_host_config.change_roots([r"E:\Boards"], [], instance_id="default", dry_run=True,
                                            log=print, step=print, env=ENV, check_disk=False)
    assert summary["status"] == "dry-run" and server.read_text() == before
    for add, remove, code in (([], [r"C:\Etch"], "ROOT_LAST"), ([], [r"Z:\nope"], "ROOT_NOT_ALLOWED"),
                              ([r"E:\Boards"], [r"C:\Etch"], "ROOT_IN_USE")):
        with pytest.raises(etch_host_config.HostConfigError, match=code):
            etch_host_config.change_roots(add, remove, instance_id="default", dry_run=True, log=print, step=print,
                                          env=ENV, check_disk=False)


def test_setup_cli_routes_root_verbs(tmp_path, monkeypatch):
    from etch_for_altium import etch_cli
    args = etch_cli.build_parser().parse_args(["setup", "--add-root", r"D:\Work", "--remove-root", r"E:\Old", "--dry-run"])
    assert args.add_root == [r"D:\Work"] and args.remove_root == [r"E:\Old"]
    _server(tmp_path, monkeypatch)
    monkeypatch.setattr(etch_host_config, "normalize_root", lambda raw, **kw: raw)
    result = etch_setup.setup(argparse.Namespace(dry_run=True, add_root=[r"D:\Work"], remove_root=None, connect=None,
                                                 allow_remote=None, revoke_remote=None, plugin_zip=None), log=lambda line: None)
    assert result["status"] == "dry-run" and result["roots"]["added"] == [r"D:\Work"]
    with pytest.raises(etch_setup.SetupError, match="SETUP_ARGS_CONFLICT|run alone"):
        etch_setup.setup(argparse.Namespace(dry_run=True, add_root=[r"D:\Work"], remove_root=None, connect=None,
                                            allow_remote=["192.0.2.20"], revoke_remote=None, plugin_zip=None), log=lambda line: None)


def test_install_script_restricts_the_plugin_config_tree():
    script = (Path(__file__).resolve().parents[1] / "windows/install-plugin.ps1").read_text()
    assert "/inheritance:r" in script and "*S-1-5-18:(OI)(CI)(F)" in script and "*S-1-5-32-544:(OI)(CI)(F)" in script
    assert '"*$($allowed[2]):(OI)(CI)(M)"' in script and "'/reset','/T'" in script
    assert "$allowed=@('S-1-5-18','S-1-5-32-544',(Get-EtchSid $RuntimeUser))" in script     # allowlist, not a blocklist
    assert "@($Root,'/remove')" in script                                                   # stale explicit ACEs go
    assert "$Allowed -notcontains (Get-AceSid $_)" in script and "-not $acl.AreAccessRulesProtected" in script
    assert "throw '-DryRun only goes with -ProtectConfigOnly" in script
    assert "[switch]$ProtectConfigOnly" in script and "[switch]$DryRun" in script
    assert "Protect-EtchConfigAcl -Root $runtimeRoot -RuntimeUser $RuntimeUser" in script
    assert "/grant \"${RuntimeUser}:(OI)(CI)(M)\" /T" not in script   # the old additive-only grant is gone
    # The root is re-owned alone (no /T), the children only after the second owner check.
    assert "@($Root,'/setowner','*S-1-5-32-544','/Q')" in script and "-not $_.owner_ok" in script
    assert "@((Join-Path $Root '*'),'/setowner','*S-1-5-32-544','/T','/L','/Q')" in script
    assert "'/C'" not in script and "Failed processing [1-9]" in script            # no skipped files
    # Every server.json in the tree, through the link-refusing walk (no -Recurse); only "not found" is skipped there.
    assert "(Get-EtchTreeEntries $Root)|Where-Object{-not $_.PSIsContainer -and $_.Name -eq 'server.json'}" in script
    assert "-Force -ErrorAction SilentlyContinue)" not in script
    listener = (Path(__file__).resolve().parents[1] / "windows/configure-managed-http-listener.ps1").read_text()
    assert listener.index("netsh http add urlacl url=$item") < listener.index("netsh http delete urlacl url=$item")
    assert "netsh http update sslcert" in listener and "delete sslcert ipport=\"${ListenAddress}" not in listener
    assert listener.index("New-NetFirewallRule -DisplayName $staging") < listener.index("Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue|Remove")
    assert listener.index("Set-NetFirewallRule -NewDisplayName $FirewallRule") < listener.index("foreach($stale in")
    assert "function Test-EtchAllowedRoot" in listener and "Refused -AllowedRoots" in listener
    # named instances keep their /instances/<id>/ path; the shared TLS binding survives while another URL ACL uses it
    assert '"/instances/$(Split-Path -Leaf $instanceDir)/"' in listener and '$prefix="${scheme}://${ListenAddress}:$Port$routePath"' in listener
    assert '$loopbackPrefix="http://127.0.0.1:$Port$routePath"' in listener and "$sharing.Count -eq 0" in listener
    config = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/ServerConfig.cs").read_text()
    assert "WriteReplacing(path, JsonSerializer.Serialize(generated" in config and "File.Move(temporary, path, overwrite: true)" in config


def test_artifact_routes_follow_server_json_edits_without_restart():
    host = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/ManagedHttpHost.cs").read_text()
    config = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/ServerConfig.cs").read_text()
    assert "private ServerConfig Config => ServerConfig.Current(_startup);" in host
    assert "Config.RequireAllowedPath(supplied)" in host and "_startup.RouteBasePath" in host
    assert "internal static ServerConfig Current(ServerConfig fallback)" in config
    assert "private static readonly ConfigFileCache<ServerConfig> Cache" in config and "Cache.Refresh()" in config


def test_plugin_mirrors_the_root_rules(tmp_path):
    from providerdata_cli import run_json
    guards = [r"C:\ProgramData\Etch\Plugin", r"C:\ProgramData", r"C:\Windows"]
    cases = [(r"C:\Etch", None), (r"D:\Work\..\Boards", None), (r"\\fileserver\cad\boards", None), (r"\\Mac\Home\cad", None),
             (r"\\fileserver\d$\cad", "administrative share"), (r"\\fileserver\ADMIN$\x", "administrative share"),
             (r"\\127.0.0.1\share\x", "local"), (r"\\0x7f000001\share\x", "local"), (r"\\[::1]\share\x", "':'"),
             (r"\\2130706433\share\x", "local"), (r"\\localhost.\share\x", "local"), (r"\\.\share\x", "device"),
             (r"D:\Work\CON", "reserved"), (r"D:\aux.txt", "reserved"), (r"D:\x\COM9", "reserved"),
             (" D:\\Work", "whitespace"), ("D:\\Work\t", "whitespace"),
             ("C:\\ProgramData.", "dot or space"), (r"C:\PROGRA~3\Etch", "short name"), (r"C:\ProgramData\Etch", "protected"),
             (r"C:\Etch\..\ProgramData", "protected"), (r"C:\Windows", "protected"), ("D:\\", "whole drive"),
             (r"\\?\C:\ProgramData", "device path"), (r"\\localhost\c$\ProgramData", "share"), (r"C:\a:ads", "':'"),
             (r"Work", "absolute")]
    results = run_json("allowed-root-check", [{"root": root, "protected": guards} for root, _ in cases])
    for (root, expected), problem in zip(cases, results):
        if expected is None:
            assert problem is None, (root, problem)
        else:
            assert problem and expected in problem, (root, problem)


def test_plugin_applied_reads_health_config_fingerprint(tmp_path):
    server = tmp_path / "server.json"
    server.write_text(json.dumps({"prefixes": ["http://127.0.0.1:8766/"], "bearerToken": "t" * 64}))
    fingerprint = etch_host_config.config_fingerprint(server.read_text())
    seen = []
    ok = etch_host_config.plugin_applied(server, health=lambda url: seen.append(url) or {"config": {"status": "ok", "fingerprint": fingerprint, "generation": 3}})
    assert ok["applied"] is True and seen == ["http://127.0.0.1:8766"]
    old = etch_host_config.plugin_applied(server, health=lambda url: {"config": {"status": "ok", "fingerprint": "0" * 64}}, wait_s=0)
    assert old["applied"] is False and "another configuration" in old["detail"]
    # a credential-only change keeps the fingerprint: confirmed only once the generation moved past the pre-write one
    same = etch_host_config.plugin_applied(server, health=lambda url: {"config": {"status": "ok", "fingerprint": fingerprint, "generation": 3}},
                                           wait_s=0, before_generation=3)
    assert same["applied"] is False
    moved = etch_host_config.plugin_applied(server, health=lambda url: {"config": {"status": "ok", "fingerprint": fingerprint, "generation": 4}},
                                            before_generation=3)
    assert moved["applied"] is True
    assert etch_host_config.plugin_generation(server, health=lambda url: {"config": {"generation": 7}}) == 7
    bad = etch_host_config.plugin_applied(server, health=lambda url: {"config": {"status": "invalid", "fingerprint": None,
                                                                                    "error_code": "CONFIG_INVALID", "error": "x"}})
    assert bad["applied"] is False and "refuses authenticated requests" in bad["detail"]
    assert etch_host_config.plugin_applied(server, health=lambda url: {"status": "ok"})["applied"] is None   # older build
    assert etch_host_config.plugin_applied(server, health=lambda url: None)["applied"] is None


def test_config_fingerprint_matches_the_plugin_and_excludes_secrets():
    from providerdata_cli import run_json
    base = {"prefixes": ["https://192.0.2.10:8766/"], "allowedRoots": [r"C:\Etch"], "maxQueueDepth": 128, "requireSignedRequests": True}
    texts = [json.dumps(base | {"bearerToken": "a" * 64, "hmacSecret": "b" * 64}), json.dumps(base | {"bearerToken": "c" * 64}),
             json.dumps(base | {"allowedRoots": [r"C:\Etch", r"D:\Work"]})]
    plugin = run_json("config-fingerprint", texts)
    assert plugin == [etch_host_config.config_fingerprint(text) for text in texts]
    assert plugin[0] == plugin[1] != plugin[2]                      # secrets never move (or leak into) the fingerprint
    assert "a" * 64 not in json.dumps(plugin)


def test_config_cache_retries_transient_reads_and_keeps_parse_errors_sticky():
    from providerdata_cli import run_json
    good, bad = '{"valid":true}', '{"valid":false}'
    steps = [
        {"exists": True, "write": 1, "length": 14, "text": good},                       # 0 seeded config unchanged
        {"exists": True, "write": 2, "length": 15, "text": bad},                        # 1 validation error
        {"exists": True, "write": 2, "length": 15, "text": good},                       # 2 same stat: sticky, not re-read
        {"exists": True, "write": 3, "length": 14, "text": good, "read_errors": 5},     # 3 locked: transient
        {"exists": True, "write": 3, "length": 14, "text": good},                       # 4 next call re-reads: applied
        {"exists": True, "write": 4, "length": 14, "text": good, "read_errors": 2},     # 5 retried within the call
        {"exists": False},                                                              # 6 missing: sticky
        {"exists": False},
        {"exists": True, "write": 5, "length": 9, "text": "{not json"},                 # 8 invalid JSON
    ]
    out = run_json("config-cache-check", {"seed": good, "steps": steps})
    codes = [step["error_code"] for step in out]
    assert codes == [None, "CONFIG_INVALID", "CONFIG_INVALID", "CONFIG_UNREADABLE", None, None, "CONFIG_MISSING", "CONFIG_MISSING", "CONFIG_INVALID_JSON"]
    assert out[1]["generation"] == out[2]["generation"] and out[3]["generation"] == out[2]["generation"]  # transient: not a new state
    assert out[4]["generation"] > out[3]["generation"] and out[4]["fingerprint"] == out[0]["fingerprint"]
    assert all("private" not in (step["error"] or "") and "\\" not in (step["error"] or "") for step in out)  # no paths on /v1/health
    assert out[1]["error"].startswith("server.json failed validation")


def test_existing_bad_roots_block_writes_until_removed(tmp_path, monkeypatch):
    server = _server(tmp_path, monkeypatch, allowedRoots=[r"C:\Etch", "C:\\ProgramData\\Etch", r"D:\Gone"])
    with pytest.raises(etch_host_config.HostConfigError, match="ROOT_EXISTING_INVALID") as error:
        etch_host_config.change_roots([r"D:\Work"], [], instance_id="default", dry_run=False, log=lambda line: None,
                                      step=lambda line: None, env=ENV, check_disk=False, health=lambda url: None)
    assert r"C:\ProgramData\Etch" in str(error.value) and "--remove-root" in error.value.hint
    logs = []
    summary = etch_host_config.change_roots([r"D:\Work"], [r"C:\ProgramData\Etch"], instance_id="default", dry_run=False,
                                            log=logs.append, step=logs.append, env=ENV, check_disk=False, health=lambda url: None)
    assert json.loads(server.read_text())["allowedRoots"] == [r"C:\Etch", r"D:\Gone", r"D:\Work"] and summary["status"] == "written"
    refused, missing = etch_host_config.root_problems([r"C:\Etch", r"C:\Windows", "D:\\x "], env=ENV, check_disk=False)
    assert len(refused) == 2 and missing == []
    monkeypatch.setattr(etch_host_config, "root_problems", lambda roots, **kw: ([r"C:\Windows (protected)"], []))
    status, name, detail, hint = etch_host_config.allowed_roots_check([r"C:\Windows"])
    assert status == "fail" and name == "roots" and "rejects every request" in detail and "--remove-root" in hint


def test_unconfirmed_setup_writes_exit_3(tmp_path, monkeypatch):
    from etch_for_altium import etch_cli
    _server(tmp_path, monkeypatch)
    monkeypatch.setattr(etch_host_config, "normalize_root", lambda raw, **kw: raw)
    monkeypatch.setattr(etch_host_config, "_default_health", lambda url: None)
    assert etch_cli.main(["setup", "--add-root", r"D:\Work", "--json"]) == etch_setup.UNCONFIRMED_EXIT == 3
    assert etch_cli.main(["setup", "--add-root", r"E:\Work", "--dry-run", "--json"]) == 0


def test_config_write_is_unique_retried_and_cleaned_up(tmp_path, monkeypatch):
    target = tmp_path / "server.json"
    target.write_text("{}")
    calls = []

    def busy(source, destination):
        calls.append(source)
        raise PermissionError(32, "sharing violation")
    monkeypatch.setattr(etch_host_config.os, "replace", busy)
    monkeypatch.setattr(etch_host_config.time, "sleep", lambda s: None)
    with pytest.raises(etch_host_config.HostConfigError, match="CONFIG_WRITE_FAILED"):
        etch_host_config._write_replacing(target, {"a": 1})
    assert len(calls) == 5 and len(set(calls)) == 1 and ".etch-tmp" in str(calls[0])
    assert target.read_text() == "{}" and not list(tmp_path.glob("*.etch-tmp"))


def test_plugin_config_reload_fails_closed_and_reports_on_health():
    root = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
    config = (root / "ServerConfig.cs").read_text()
    host = (root / "ManagedHttpHost.cs").read_text()
    cache = (root.parent / "Etch.ProviderData/ConfigFileCache.cs").read_text()
    assert 'throw new ApiException(503, "CONFIG_INVALID"' in config and "LastGood = config;" in cache
    assert "never regenerates it" in config and "ServerConfig.StartupConfig()" in host   # startup seeds; no regeneration later
    assert config.index("EtchPaths.SetAdditionalWorkRoots(config.AdditionalWorkRoots);") > config.index("NoteIgnoredTestHostApprovals();\n#endif")
    assert host.count("config = ServerConfig.HealthSummary()") == 2 and "!ServerConfig.IsInvalid" in host
    assert "ServerConfig.LastGood(_startup)" in host
    # live proof 2026-12-04: health went 500 because the worker budget re-parsed server.json via Load()
    worker = (root / "ReloadableWorkerHost.cs").read_text()
    assert "ServerConfig.LastGood(null!)?.WorkerReloadBudget" in worker and "ServerConfig.Load()" not in worker
    for name in ("IdleRecycle.cs", "AltiumNotifications.cs", "DialogPolicyMonitor.cs"):
        assert "ServerConfig.Load()" not in (root / name).read_text(), name      # all part of /v1/health
    lifecycle = (root / "DocumentLifecycle.cs").read_text()
    health = next(line for line in lifecycle.splitlines() if "internal static object HealthSummary()" in line)
    assert "ServerConfig.Load()" not in health
    assert "if (_live)\n            return Current(null!)" in config and config.count("_live = true;") == 2
