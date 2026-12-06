"""Remote use over HTTPS only: `etch setup --allow-remote` (host) and `etch setup --connect` (client). Fake values only."""
import argparse
import hashlib
import json
import os
import stat
import sys
from pathlib import Path

import pytest

from etch_for_altium import etch_platform, etch_remote, etch_setup

TOKEN = "t0k3n-fake-0000000000000000"
SECRET = "s3cr3t-fake-000000000000000"
DER = b"fake-der-certificate-bytes"
PIN = hashlib.sha256(DER).hexdigest()


def _line(**override):
    fields = {"url": "https://192.0.2.10:8766", "cert": PIN, "token": TOKEN, "hmac": SECRET, "instance": "default"} | override
    return etch_remote.format_line(fields["url"], fields["cert"], fields["token"], fields["hmac"], fields["instance"])


def test_connection_line_roundtrip_and_validation():
    parsed = etch_remote.parse_line(_line())
    assert parsed == {"url": "https://192.0.2.10:8766", "cert-sha256": PIN, "token": TOKEN, "hmac": SECRET, "instance": "default"}
    for bad in ("", "etch-connect/2 url=https://192.0.2.10:8766", _line(url="http://192.0.2.10:8766"),
                _line(url="https://127.0.0.1:8766"), _line(cert="abc"), _line(token="short"),
                _line() + " extra=1", _line() + f" token={TOKEN}", _line(url="https://u:pw@192.0.2.10:8766"),
                _line(url="https://192.0.2.10:8766#frag"), _line(url="https://192.0.2.10:70000"), _line(url="https://192.0.2.10")):
        with pytest.raises(etch_remote.RemoteSetupError) as error:
            etch_remote.parse_line(bad)
        assert TOKEN not in str(error.value) and SECRET not in str(error.value)


def test_allowed_clients_accept_addresses_and_cidr_but_not_any():
    assert etch_remote.parse_allowed(["192.0.2.20", "198.51.100.7/24", "192.0.2.20"]) == ["192.0.2.20", "198.51.100.0/24"]
    for bad in ([], ["0.0.0.0/0"], ["127.0.0.1"], ["not-an-ip"], ["::/0"], ["0.0.0.0/1"], ["10.0.0.0/7"],
                ["2001:db8::1"], ["fe80::1%12"], ["::ffff:192.0.2.20"]):
        with pytest.raises(etch_remote.RemoteSetupError):
            etch_remote.parse_allowed(bad)
    assert etch_remote.parse_allowed(["10.0.0.0/8"]) == ["10.0.0.0/8"]
    assert etch_remote.parse_allowed(["10.0.0.0/7"], allow_broad=True) == ["10.0.0.0/7"]
    with pytest.raises(etch_remote.RemoteSetupError):
        etch_remote.parse_allowed(["0.0.0.0/0"], allow_broad=True)


def test_firewall_rule_is_per_instance_and_default_keeps_existing_name():
    assert etch_remote.firewall_rule() == "etch Altium API (host-only)"
    assert etch_remote.firewall_rule("b2") == "etch Altium API (host-only) b2"


def test_local_mode_url_prefers_the_loopback_prefix_of_a_remote_enabled_host():
    from etch_for_altium import etch_platform
    assert etch_platform.listener_url(["http://127.0.0.1:8766/", "https://192.0.2.10:8766/"]) == "http://127.0.0.1:8766"
    assert etch_platform.listener_url(["https://192.0.2.10:8766/", "http://127.0.0.1:8766/"]) == "http://127.0.0.1:8766"
    assert etch_platform.listener_url(["https://192.0.2.10:8766/"]) == "https://192.0.2.10:8766"


def test_connect_reads_the_line_from_stdin(tmp_path, monkeypatch):
    import io
    seen = []
    monkeypatch.setattr(etch_remote, "connect", lambda line, **kw: seen.append(line) or {"status": "dry-run"})
    args = argparse.Namespace(dry_run=True, connect="-", allow_remote=None)
    etch_setup._remote(args, {}, log=print, step=print, doctor=None, script_runner=None, admin=None,
                       stdin=io.StringIO(_line() + "\n"))
    assert seen == [_line()]


def _env(tmp_path):
    return {"ETCH_CONFIG": str(tmp_path / "cfg" / "config.json")}


def test_connect_pins_certificate_and_stores_owner_only(tmp_path):
    logs, steps = [], []
    summary = etch_remote.connect(_line(), dry_run=False, log=logs.append, step=steps.append, env=_env(tmp_path),
                                  fetch=lambda host, port: DER)
    folder = tmp_path / "cfg"
    config = json.loads((folder / "config.json").read_text())
    assert config == {"url": "https://192.0.2.10:8766", "mode": "remote", "token_file": str(folder / "token"),
                      "hmac_secret_file": str(folder / "hmac-secret"), "ca_file": str(folder / "host-ca.pem")}
    assert (folder / "token").read_text().strip() == TOKEN and (folder / "hmac-secret").read_text().strip() == SECRET
    assert "BEGIN CERTIFICATE" in (folder / "host-ca.pem").read_text()
    if os.name != "nt":
        for name in ("token", "hmac-secret", "host-ca.pem", "config.json"):
            assert stat.S_IMODE((folder / name).stat().st_mode) == 0o600
    text = json.dumps(summary) + "\n".join(logs + steps)
    assert TOKEN not in text and SECRET not in text and summary["status"] == "connected"


def test_connect_refuses_pin_mismatch_and_dry_run_writes_nothing(tmp_path):
    with pytest.raises(etch_remote.RemoteSetupError, match="CERTIFICATE_PIN_MISMATCH"):
        etch_remote.connect(_line(), dry_run=False, log=print, step=print, env=_env(tmp_path), fetch=lambda h, p: b"other")
    summary = etch_remote.connect(_line(), dry_run=True, log=print, step=print, env=_env(tmp_path), fetch=lambda h, p: DER)
    assert summary["status"] == "dry-run" and not (tmp_path / "cfg").exists()


def test_connect_named_instance_writes_its_profile(tmp_path):
    etch_remote.connect(_line(instance="laneb"), dry_run=False, log=print, step=print, env=_env(tmp_path), fetch=lambda h, p: DER)
    assert json.loads((tmp_path / "cfg" / "instances" / "laneb" / "config.json").read_text())["url"] == "https://192.0.2.10:8766"


def _host(tmp_path, monkeypatch, receipt=True):
    server = tmp_path / "server.json"
    server.write_text(json.dumps({"prefixes": ["http://127.0.0.1:8766/"], "bearerToken": TOKEN, "hmacSecret": SECRET}))
    cert = tmp_path / "etch-host-only.cer"
    cert.write_bytes(DER)
    monkeypatch.setattr(etch_platform, "server_config_path", lambda *a, **k: server)
    monkeypatch.setattr(etch_platform, "LOCAL_CERTIFICATE", str(cert))
    receipt_path = tmp_path / "cert-receipt.json"
    if receipt:
        receipt_path.write_text(json.dumps({"listen_address": "192.0.2.10", "thumbprint": "AB" * 20,
                                            "not_after": "2099-01-01T00:00:00.0000000Z"}))
    return receipt_path


def _args(**values):
    return argparse.Namespace(**({"dry_run": False, "allow_remote": ["192.0.2.20"], "listen_address": None, "port": None} | values))


def test_allow_remote_configures_listener_and_prints_one_connection_line(tmp_path, monkeypatch):
    receipt = _host(tmp_path, monkeypatch)
    calls, logs = [], []
    summary = etch_remote.allow_remote(_args(allow_remote=["192.0.2.20", "198.51.100.0/24"]), instance_id="default",
                                       log=logs.append, step=lambda s: None, script_runner=lambda script, a: calls.append((script.name, a)) or {},
                                       admin=True, tool_root=tmp_path, probe=lambda target: "192.0.2.10", cert_receipt=str(receipt))
    # nothing bound yet ({} from Inspect): the recorded certificate is reused, no new one is made
    assert [(name, a[1] if a[0] == "-Action" else "") for name, a in calls] == [
        ("new-managed-api-certificate.ps1", "Inspect"), ("configure-managed-http-listener.ps1", "")]
    arguments = calls[1][1]
    assert arguments[arguments.index("-AllowedClientAddresses") + 1] == "192.0.2.20,198.51.100.0/24"
    assert arguments[arguments.index("-FirewallRule") + 1] == "etch Altium API (host-only)"
    assert arguments[arguments.index("-Mode") + 1] == "HostOnly" and arguments[arguments.index("-Port") + 1] == "8766"
    lines = [line for line in logs if TOKEN in line]
    assert len(lines) == 1 and SECRET in lines[0] and any("etch setup --connect -" in line for line in logs)
    parsed = etch_remote.parse_line(lines[0].strip())
    assert parsed["url"] == "https://192.0.2.10:8766" and parsed["cert-sha256"] == PIN
    assert TOKEN not in json.dumps(summary) and SECRET not in json.dumps(summary)


def test_allow_remote_dry_run_and_guards(tmp_path, monkeypatch):
    receipt = _host(tmp_path, monkeypatch, receipt=False)
    logs = []
    never = lambda *a: pytest.fail("dry run must not run scripts")
    summary = etch_remote.allow_remote(_args(dry_run=True), instance_id="default", log=logs.append, step=logs.append,
                                       script_runner=never, admin=False, tool_root=tmp_path,
                                       probe=lambda target: "192.0.2.10", cert_receipt=str(receipt))
    assert summary["status"] == "dry-run" and summary["certificate"] == "created"
    assert not any(TOKEN in line or SECRET in line for line in logs)
    with pytest.raises(etch_remote.RemoteSetupError, match="ADMIN_REQUIRED"):
        etch_remote.allow_remote(_args(), instance_id="default", log=print, step=print, script_runner=never, admin=False,
                                 tool_root=tmp_path, probe=lambda t: "192.0.2.10", cert_receipt=str(receipt))
    with pytest.raises(etch_remote.RemoteSetupError, match="LISTEN_ADDRESS_INVALID"):
        etch_remote.allow_remote(_args(listen_address="127.0.0.1"), instance_id="default", log=print, step=print,
                                 script_runner=never, admin=True, tool_root=tmp_path, cert_receipt=str(receipt))


def test_non_windows_setup_points_to_connect_flow_not_ssh(monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    logs = []
    result = etch_setup.setup(argparse.Namespace(dry_run=False, connect=None, allow_remote=None), log=logs.append)
    text = "\n".join(logs)
    assert result["status"] == "remote-only" and "--allow-remote" in text and "--connect" in text
    assert "ssh" not in text.lower()


def test_listener_script_and_plugin_accept_cidr_allowlist():
    root = Path(__file__).resolve().parents[1]
    script = (root / "windows/configure-managed-http-listener.ps1").read_text()
    assert "$_ -split ','" in script and "PSBoundParameters.ContainsKey('AllowedRoots')" in script
    assert '$prefixes=if($Mode -eq \'HostOnly\'){@($loopbackPrefix,$prefix)}' in script        # local use on the host keeps working
    assert "@(@('127.0.0.1','::1')+@($AllowedClientAddresses)" in script
    assert "HostOnly needs an IPv4 -ListenAddress" in script
    assert "-RemoteAddress $AllowedClientAddresses" in script                                   # firewall: clients only
    config = (root / "native/managed-plugin/src/Etch.Plugin/ServerConfig.cs").read_text()
    assert "internal static bool AllowedEntryMatches(string? value, IPAddress address)" in config


def test_rotate_credentials_passes_switch_and_requires_new_values(tmp_path, monkeypatch):
    receipt = _host(tmp_path, monkeypatch)
    server = tmp_path / "server.json"
    calls, logs = [], []

    def runner(script, arguments):
        calls.append(arguments)
        server.write_text(json.dumps({"prefixes": ["http://127.0.0.1:8766/"], "bearerToken": "n" * 64, "hmacSecret": "m" * 64}))
        return {}

    summary = etch_remote.allow_remote(_args(rotate_credentials=True), instance_id="default", log=logs.append,
                                       step=logs.append, script_runner=runner, admin=True, tool_root=tmp_path,
                                       probe=lambda target: "192.0.2.10", cert_receipt=str(receipt))
    assert calls[-1][-1] == "-RotateCredentials" and summary["credentials"] == "rotated"
    assert any("old etch-connect lines no longer work" in line for line in logs)
    assert any("n" * 64 in line for line in logs) and not any(TOKEN in line for line in logs)


def test_rotate_credentials_fails_when_values_did_not_change(tmp_path, monkeypatch):
    receipt = _host(tmp_path, monkeypatch)
    with pytest.raises(etch_remote.RemoteSetupError, match="ROTATE_FAILED"):
        etch_remote.allow_remote(_args(rotate_credentials=True), instance_id="default", log=print, step=print,
                                 script_runner=lambda script, a: {}, admin=True, tool_root=tmp_path,
                                 probe=lambda target: "192.0.2.10", cert_receipt=str(receipt))


def test_rotate_credentials_dry_run_runs_nothing_and_says_so(tmp_path, monkeypatch):
    receipt = _host(tmp_path, monkeypatch)
    logs = []
    summary = etch_remote.allow_remote(_args(dry_run=True, rotate_credentials=True), instance_id="default",
                                       log=logs.append, step=logs.append,
                                       script_runner=lambda *a: pytest.fail("dry run must not run scripts"), admin=False,
                                       tool_root=tmp_path, probe=lambda target: "192.0.2.10", cert_receipt=str(receipt))
    assert summary["status"] == "dry-run" and summary["credentials"] == "rotated"
    assert any("--connect" in line and "stops working" in line for line in logs)


def test_rotate_credentials_cli_parses_and_needs_allow_remote(monkeypatch):
    from etch_for_altium import etch_cli
    args = etch_cli.build_parser().parse_args(["setup", "--allow-remote", "192.0.2.20", "--rotate-credentials", "--dry-run"])
    assert args.rotate_credentials and args.dry_run
    with pytest.raises(etch_setup.SetupError) as info:
        etch_setup.setup(argparse.Namespace(dry_run=True, connect=None, allow_remote=None, rotate_credentials=True),
                         log=lambda line: None)
    assert info.value.code == "ROTATE_NEEDS_ALLOW_REMOTE"


# --------------------------------------------------------------------------- cert expiry, revoke, netsh


def test_certificate_is_renewed_near_expiry_or_without_a_recorded_expiry(tmp_path):
    from datetime import datetime, timezone
    cert = tmp_path / "c.cer"
    cert.write_bytes(DER)
    now = datetime(2026, 12, 4, tzinfo=timezone.utc)
    base = {"listen_address": "192.0.2.10", "thumbprint": "AB" * 20}
    assert etch_remote.certificate_reusable(base | {"not_after": "2027-06-01T00:00:00Z"}, "192.0.2.10", cert, now=now) == (True, "reused")
    reuse, state = etch_remote.certificate_reusable(base | {"not_after": "2026-12-20T00:00:00Z"}, "192.0.2.10", cert, now=now)
    assert not reuse and state == "renewed (expires 2026-12-20)"
    assert etch_remote.certificate_reusable(base, "192.0.2.10", cert, now=now)[0] is False
    assert etch_remote.certificate_reusable(base | {"not_after": "2099-01-01T00:00:00Z"}, "192.0.2.11", cert, now=now) == (False, "created")


def test_allow_remote_renews_an_expiring_certificate(tmp_path, monkeypatch):
    receipt = _host(tmp_path, monkeypatch)
    receipt.write_text(json.dumps({"listen_address": "192.0.2.10", "thumbprint": "AB" * 20, "not_after": "2000-01-01T00:00:00Z"}))
    calls = []
    summary = etch_remote.allow_remote(_args(dry_run=True), instance_id="default", log=print, step=calls.append,
                                       script_runner=lambda *a: pytest.fail("dry run"), admin=False, tool_root=tmp_path,
                                       probe=lambda target: "192.0.2.10", cert_receipt=str(receipt))
    assert summary["certificate"].startswith("renewed") and any(step.startswith("renew the host-only TLS certificate") for step in calls)


def _remote_host(tmp_path, monkeypatch, clients=("192.0.2.20", "198.51.100.0/24", "192.0.2.30")):
    receipt = _host(tmp_path, monkeypatch)
    server = tmp_path / "server.json"
    server.write_text(json.dumps({"prefixes": ["http://127.0.0.1:8766/", "https://192.0.2.10:8766/"], "bearerToken": TOKEN,
                                  "hmacSecret": SECRET, "requireSignedRequests": True,
                                  "allowedClientAddresses": ["127.0.0.1", "::1", *clients]}))
    return server, receipt


def _applied(server):
    import itertools
    from etch_for_altium.etch_host_config import config_fingerprint
    generation = itertools.count(2)
    return lambda url: {"config": {"status": "ok", "fingerprint": config_fingerprint(server.read_text()), "generation": next(generation)}}


def _revoke(tmp_path, receipt, runner, health=None, **values):
    args = argparse.Namespace(**({"dry_run": False, "revoke_remote": [], "all": False, "rotate_credentials": False} | values))
    logs = []
    summary = etch_remote.revoke_remote(args, instance_id="default", log=logs.append, step=logs.append, script_runner=runner,
                                        admin=True, tool_root=tmp_path, cert_receipt=str(receipt),
                                        health=health or _applied(tmp_path / "server.json"))
    return summary, logs


def test_revoke_one_client_keeps_the_others_and_the_credentials(tmp_path, monkeypatch):
    server, receipt = _remote_host(tmp_path, monkeypatch)
    calls = []

    def runner(script, arguments):
        calls.append((script.name, arguments))
        data = json.loads(server.read_text())
        data["allowedClientAddresses"] = ["127.0.0.1", "::1"] + arguments[arguments.index("-AllowedClientAddresses") + 1].split(",")
        server.write_text(json.dumps(data))
        return {}

    summary, logs = _revoke(tmp_path, receipt, runner, revoke_remote=["192.0.2.30"])
    assert summary["revoked"] == ["192.0.2.30"] and summary["remaining_clients"] == ["192.0.2.20", "198.51.100.0/24"]
    name, arguments = calls[0]
    assert name == "configure-managed-http-listener.ps1" and arguments[arguments.index("-Mode") + 1] == "HostOnly"
    assert arguments[arguments.index("-ListenAddress") + 1] == "192.0.2.10" and "-RotateCredentials" not in arguments
    assert arguments[arguments.index("-CertificateThumbprint") + 1] == "AB" * 20
    assert summary["credentials"] == "kept" and not any(TOKEN in line or SECRET in line for line in logs)
    assert summary["status"] == "revoked" and summary["plugin"]["applied"] is True
    assert any(line.startswith("warning: 192.0.2.30 still hold the token") and "--rotate-credentials" in line for line in logs)


def test_revoke_says_plainly_when_the_plugin_did_not_apply_it(tmp_path, monkeypatch):
    server, receipt = _remote_host(tmp_path, monkeypatch)

    def runner(script, arguments):
        data = json.loads(server.read_text())
        data["allowedClientAddresses"] = ["127.0.0.1", "::1", "192.0.2.20", "198.51.100.0/24"]
        server.write_text(json.dumps(data))
        return {}
    summary, logs = _revoke(tmp_path, receipt, runner, health=lambda url: None, revoke_remote=["192.0.2.30"])
    assert summary["status"] == "written-not-confirmed" and summary["plugin"]["applied"] is None
    assert any(line.startswith("NOT CONFIRMED: the plugin is not reachable") for line in logs)


def test_revoke_all_goes_back_to_loopback_and_rotates(tmp_path, monkeypatch):
    server, receipt = _remote_host(tmp_path, monkeypatch)
    calls = []

    def runner(script, arguments):
        calls.append(arguments)
        server.write_text(json.dumps({"prefixes": ["http://127.0.0.1:8766/"], "bearerToken": "n" * 64, "hmacSecret": "m" * 64,
                                      "allowedClientAddresses": ["127.0.0.1", "::1"]}))
        return {}

    summary, logs = _revoke(tmp_path, receipt, runner, all=True)
    arguments = calls[0]
    assert arguments[arguments.index("-Mode") + 1] == "Loopback" and arguments[arguments.index("-Port") + 1] == "8766"
    assert "-RotateCredentials" in arguments and "-RequireSignedRequests" in arguments
    assert summary["listener"] == "loopback only" and summary["credentials"] == "rotated"
    assert summary["revoked"] == ["192.0.2.20", "198.51.100.0/24", "192.0.2.30"]
    assert not any("n" * 64 in line for line in logs)                 # no client remains: no connection line


def test_revoke_plan_side_dry_run_and_refusals(tmp_path, monkeypatch):
    server, receipt = _remote_host(tmp_path, monkeypatch)
    never = lambda *a: pytest.fail("dry run must not run scripts")
    summary, logs = _revoke(tmp_path, receipt, never, revoke_remote=["192.0.2.20"], dry_run=True)
    assert summary["status"] == "dry-run" and summary["remaining_clients"] == ["198.51.100.0/24", "192.0.2.30"]
    summary, logs = _revoke(tmp_path, receipt, never, all=True, dry_run=True)
    assert summary["credentials"] == "rotated" and any("loopback" in line or "127.0.0.1" in line for line in logs)
    for values, code in (({"revoke_remote": ["203.0.113.9"]}, "REVOKE_NOT_FOUND"),
                         ({"revoke_remote": ["198.51.100.7"]}, "REVOKE_COVERED_BY_BLOCK"),
                         ({}, "REVOKE_TARGET_REQUIRED"),
                         ({"revoke_remote": ["192.0.2.20"], "all": True}, "SETUP_ARGS_CONFLICT")):
        with pytest.raises(etch_remote.RemoteSetupError, match=code):
            _revoke(tmp_path, receipt, never, dry_run=True, **values)
    with pytest.raises(etch_remote.RemoteSetupError, match="ADMIN_REQUIRED"):
        etch_remote.revoke_remote(argparse.Namespace(dry_run=False, revoke_remote=["192.0.2.20"], all=False), instance_id="default",
                                  log=print, step=print, script_runner=never, admin=False, tool_root=tmp_path, cert_receipt=str(receipt))


def test_revoke_cli_parses_and_routes_to_revoke(monkeypatch):
    from etch_for_altium import etch_cli
    parser = etch_cli.build_parser()
    args = parser.parse_args(["setup", "--revoke-remote", "--all", "--dry-run"])
    assert args.revoke_remote == [] and args.all and args.dry_run
    args = parser.parse_args(["setup", "--revoke-remote", "192.0.2.20", "192.0.2.30", "--rotate-credentials"])
    assert args.revoke_remote == ["192.0.2.20", "192.0.2.30"] and args.rotate_credentials
    seen = []
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)
    monkeypatch.setattr(etch_remote, "revoke_remote", lambda a, **kw: seen.append(a) or {"status": "dry-run"})
    result = etch_setup.setup(argparse.Namespace(dry_run=True, connect=None, allow_remote=None, revoke_remote=[], all=True,
                                                 rotate_credentials=False), log=lambda line: None)
    assert seen and result["revoke_remote"] == {"status": "dry-run"}
    with pytest.raises(etch_setup.SetupError, match="--all only goes with --revoke-remote"):
        etch_setup.setup(argparse.Namespace(dry_run=True, connect=None, allow_remote=None, revoke_remote=None, all=True),
                         log=lambda line: None)


def test_listener_script_fails_loudly_on_netsh_and_drops_stale_prefixes():
    script = (Path(__file__).resolve().parents[1] / "windows/configure-managed-http-listener.ps1").read_text()
    assert "netsh http add urlacl url=$item failed" in script and "if($LASTEXITCODE -ne 0)" in script
    assert "$previousPrefixes" in script and "netsh http delete sslcert ipport=" in script


def test_revoke_resolves_the_listener_script_from_a_wheel_layout(tmp_path, monkeypatch):
    """An installed wheel: no source checkout above the package, the script comes from etch_for_altium/_data."""
    from etch_for_altium import etch_resources
    server, receipt = _remote_host(tmp_path, monkeypatch)
    package = tmp_path / "site-packages" / "etch_for_altium"
    shipped = package / etch_resources.DATA_DIR / "windows" / "configure-managed-http-listener.ps1"
    shipped.parent.mkdir(parents=True)
    shipped.write_text("# shipped copy\n")
    monkeypatch.setattr(etch_resources, "TOOL_ROOT", tmp_path / "no-checkout")
    monkeypatch.setattr(etch_resources.resources, "files", lambda name: package)
    seen = []

    def runner(script, arguments):
        seen.append(script)
        data = json.loads(server.read_text())
        data["allowedClientAddresses"] = ["127.0.0.1", "::1", "192.0.2.20", "198.51.100.0/24"]
        server.write_text(json.dumps(data))
        return {}
    etch_remote.revoke_remote(argparse.Namespace(dry_run=False, revoke_remote=["192.0.2.30"], all=False, rotate_credentials=False),
                              instance_id="default", log=lambda line: None, step=lambda line: None, script_runner=runner,
                              admin=True, tool_root=None, cert_receipt=str(receipt), health=_applied(server))
    assert seen == [shipped]
    setup = (Path(__file__).resolve().parents[1] / "src/etch_for_altium/etch_setup.py").read_text()
    call = setup[setup.index("etch_remote.revoke_remote("):]
    assert "tool_root=None" in call[:300]                       # setup never hands revoke the checkout root



# --------------------------------------------------------------------------- the bound certificate wins over the receipt

BOUND = "9A" * 20
NEW = "9F" * 20


def _bound_facts(**override):
    return {"action": "inspect", "listen_address": "192.0.2.10", "port": 8766, "bound_thumbprint": BOUND, "found": True,
            "subject": "CN=192.0.2.10", "ip_addresses": ["192.0.2.10"], "has_private_key": True,
            "not_after": "2099-01-01T00:00:00.0000000Z"} | override


class FakeHost:
    """Scripted cert/listener scripts: records (script, action) and answers like the .ps1 files would."""

    def __init__(self, bound=None, listener_binds=True, listener_raises=False):
        self.bound, self.listener_binds, self.listener_raises = bound, listener_binds, listener_raises
        self.calls: list[tuple[str, str, list[str]]] = []

    def __call__(self, script, arguments):
        action = arguments[arguments.index("-Action") + 1] if "-Action" in arguments else ""
        self.calls.append((script.name, action, arguments))
        thumb = arguments[arguments.index("-Thumbprint") + 1] if "-Thumbprint" in arguments else ""
        if script.name == "new-managed-api-certificate.ps1":
            if action == "Inspect":
                return self.bound or {"action": "inspect", "bound_thumbprint": "", "found": False}
            if action == "Create":
                return {"status": "created", "thumbprint": NEW, "staged": True}
            if action in ("Reuse", "Promote"):
                return {"status": "reused" if action == "Reuse" else "created", "thumbprint": thumb}
            return {"action": "discard", "thumbprint": thumb, "removed": True}
        if self.listener_raises:
            if self.listener_binds:
                self.bound = _bound_facts(bound_thumbprint=NEW)
            raise etch_setup.SetupError("SCRIPT_FAILED", "firewall step failed", "")
        thumbprint = arguments[arguments.index("-CertificateThumbprint") + 1]
        return {"bound_thumbprint": thumbprint.upper() if self.listener_binds else BOUND}

    def actions(self):
        return [action or name for name, action, _ in self.calls]


def _run(tmp_path, monkeypatch, host, receipt=False):
    receipt_path = _host(tmp_path, monkeypatch, receipt=receipt)
    logs = []
    summary = etch_remote.allow_remote(_args(), instance_id="default", log=logs.append, step=logs.append, script_runner=host,
                                       admin=True, tool_root=tmp_path, probe=lambda target: "192.0.2.10",
                                       cert_receipt=str(receipt_path))
    return summary, logs


def test_missing_receipt_reuses_the_certificate_bound_to_the_listener(tmp_path, monkeypatch):
    host = FakeHost(bound=_bound_facts())
    summary, logs = _run(tmp_path, monkeypatch, host)
    assert host.actions() == ["Inspect", "Reuse", "configure-managed-http-listener.ps1"]      # no Create
    reuse = host.calls[1][2]
    assert reuse[reuse.index("-Thumbprint") + 1] == BOUND and reuse[reuse.index("-Port") + 1] == "8766"
    listener = host.calls[2][2]
    assert listener[listener.index("-CertificateThumbprint") + 1] == BOUND
    assert summary["certificate"] == "reused (bound to the listener)" and summary["status"] == "configured"


def test_receipt_naming_another_thumbprint_reuses_the_bound_one(tmp_path, monkeypatch):
    host = FakeHost(bound=_bound_facts())
    _run(tmp_path, monkeypatch, host, receipt=True)                     # receipt names AB..AB, http.sys binds 9A..9A
    assert host.actions() == ["Inspect", "Reuse", "configure-managed-http-listener.ps1"]


@pytest.mark.parametrize("override", [{"has_private_key": False}, {"found": False}, {"subject": "CN=192.0.2.99", "ip_addresses": []},
                                      {"not_after": "2026-12-20T00:00:00Z"}, {"bound_thumbprint": ""}])
def test_an_unusable_bound_certificate_is_not_reused(override):
    from datetime import datetime, timezone
    usable, why = etch_remote.bound_reusable(_bound_facts(**override), "192.0.2.10", now=datetime(2026, 12, 6, tzinfo=timezone.utc))
    assert not usable and why
    assert etch_remote.bound_reusable(_bound_facts(subject="CN=etch", ip_addresses=["192.0.2.10"]), "192.0.2.10")[0]


def test_new_certificate_is_staged_and_promoted_only_after_the_listener_bound_it(tmp_path, monkeypatch):
    host = FakeHost(bound=None)
    summary, _ = _run(tmp_path, monkeypatch, host)
    assert host.actions() == ["Inspect", "Create", "configure-managed-http-listener.ps1", "Promote"]
    assert "-Staged" in host.calls[1][2]
    promote = host.calls[3][2]
    assert promote[promote.index("-Thumbprint") + 1] == NEW and summary["certificate"] == "created"


def test_new_certificate_that_did_not_bind_is_removed_and_old_files_kept(tmp_path, monkeypatch):
    host = FakeHost(bound=_bound_facts(has_private_key=False), listener_binds=False)
    with pytest.raises(etch_remote.RemoteSetupError) as failure:
        _run(tmp_path, monkeypatch, host)
    assert failure.value.code == "CERTIFICATE_NOT_BOUND" and "unchanged" in str(failure.value)
    assert host.actions() == ["Inspect", "Create", "configure-managed-http-listener.ps1", "Inspect", "Discard"]
    assert "Promote" not in host.actions() and host.calls[-1][2][host.calls[-1][2].index("-Thumbprint") + 1] == NEW
    assert (tmp_path / "etch-host-only.cer").read_bytes() == DER                # the old public certificate stays


def test_listener_failure_after_binding_promotes_so_files_follow_the_binding(tmp_path, monkeypatch):
    host = FakeHost(bound=None, listener_binds=True, listener_raises=True)
    with pytest.raises(etch_remote.RemoteSetupError, match="already binds the new certificate"):
        _run(tmp_path, monkeypatch, host)
    assert host.actions() == ["Inspect", "Create", "configure-managed-http-listener.ps1", "Inspect", "Promote"]


def test_listener_failure_before_binding_discards_the_new_certificate(tmp_path, monkeypatch):
    host = FakeHost(bound=None, listener_binds=False, listener_raises=True)
    with pytest.raises(etch_remote.RemoteSetupError, match="CERTIFICATE_NOT_BOUND|removed"):
        _run(tmp_path, monkeypatch, host)
    assert host.actions()[-1] == "Discard"


def test_certificate_script_stages_verifies_and_never_removes_a_bound_certificate():
    script = (Path(__file__).resolve().parents[1] / "windows/new-managed-api-certificate.ps1").read_text()
    assert "[ValidateSet('Create','Inspect','Reuse','Promote','Discard')][string]$Action='Create'" in script
    assert "$stagedCertificatePath=$PublicCertificatePath+'.staged'" in script and "if($Staged){$certificateTarget=$stagedCertificatePath" in script
    assert "if($bound -eq $Thumbprint){throw \"Refusing to remove" in script
    assert "if($bound -ne $Thumbprint){throw \"Not promoting" in script and "if($bound -ne $Thumbprint){throw \"Refusing to reuse" in script
    after_block = script[script.index("# <<< etch-nofollow"):]
    assert "Move-Item" not in after_block and "File]::Replace" not in after_block
    listener = (Path(__file__).resolve().parents[1] / "windows/configure-managed-http-listener.ps1").read_text()
    assert "bound_thumbprint=$boundThumbprint" in listener and "throw \"HTTP.sys binds ${ListenAddress}:$Port to" in listener


def test_local_doctor_names_both_thumbprints_and_the_fix(tmp_path, monkeypatch):
    from etch_for_altium import etch_ops
    ca = tmp_path / "etch-host-only.cer"
    ca.write_bytes(b"cer-file-der")
    served = b"served-der"
    settings = argparse.Namespace(ca_file=str(ca), server_config="", local=True)
    monkeypatch.setattr(etch_ops, "local_server_facts", lambda s: {"allowed_clients": ["127.0.0.1", "192.0.2.20"]})
    detail, hint = etch_ops.local_tls_mismatch(settings, "192.0.2.10", 8766, fetch=lambda h, p: served)
    assert etch_remote.certificate_thumbprint(served) in detail and etch_remote.certificate_thumbprint(b"cer-file-der") in detail
    assert "etch setup --allow-remote 192.0.2.20" in hint and "127.0.0.1" not in hint
    assert etch_ops.local_tls_mismatch(settings, "192.0.2.10", 8766, fetch=lambda h, p: b"cer-file-der") is None
