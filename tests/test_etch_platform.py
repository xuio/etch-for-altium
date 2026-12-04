"""OS-agnostic client plumbing and local mode (etch_platform): every OS path runs on the Linux CI by
monkeypatching ``etch_platform.is_windows`` (and fake msvcrt/registry modules), never ``os.name``."""

import io
import json
import ntpath
import sys
import tarfile
import types
from pathlib import Path

import pytest

from etch_for_altium import etch_daily, etch_dialogs, etch_ops, etch_platform, etch_snapshot


def _server_json(root: Path, *, prefix="http://127.0.0.1:8766/", roots=None, instance=None) -> Path:
    folder = root / "Etch" / "Plugin"
    if instance:
        folder = folder / "instances" / instance
    folder.mkdir(parents=True, exist_ok=True)
    path = folder / "server.json"
    path.write_text(json.dumps({"prefixes": [prefix], "bearerToken": "t" * 40, "hmacSecret": "h" * 40,
                                "requireSignedRequests": True, "allowedRoots": roots or [str(root / "work")],
                                "allowedClientAddresses": ["127.0.0.1"]}))
    return path


@pytest.fixture
def windows(monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)
    monkeypatch.setattr(etch_snapshot, "is_windows", lambda: True)


@pytest.fixture
def local_env(tmp_path, monkeypatch, windows):
    """A Windows machine with the plugin installed: ProgramData + empty etch config, no ETCH_MODE."""
    for name in ("ETCH_MODE", "ETCH_HOST_SSH", "ETCH_URL", "ETCH_TOKEN_FILE", "ETCH_CA_FILE", "ETCH_INSTANCE",
                 "ETCH_SERVER_CONFIG", "ETCH_TOKEN", "ETCH_HMAC_SECRET_FILE", "ETCH_SITE_FILE"):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setenv("ETCH_STANDALONE", "1")
    monkeypatch.setenv("PROGRAMDATA", str(tmp_path / "pd"))
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "cfg" / "config.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    server = _server_json(tmp_path / "pd", roots=[str(tmp_path / "work")])
    return types.SimpleNamespace(root=tmp_path, server=server)


# --------------------------------------------------------------------------- mode

@pytest.mark.parametrize("windows_os, plugin, ssh, expected", [
    (False, False, None, "remote"),            # macOS / Linux client
    (False, True, None, "remote"),
    (True, True, None, "local"),               # Windows with the plugin installed
    (True, False, None, "remote"),             # Windows client of a separate host
    (True, True, "u@host", "local"),            # a developer ssh target never selects the mode
])
def test_default_mode_per_os(monkeypatch, windows_os, plugin, ssh, expected):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: windows_os)
    env = {"ETCH_HOST_SSH": ssh} if ssh else {}
    mode, reason = etch_platform.resolve_mode(env, {}, {}, plugin_present=plugin)
    assert mode == expected and reason.startswith("default")


def test_explicit_mode_wins_and_is_validated(monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    assert etch_platform.resolve_mode({"ETCH_MODE": "LOCAL"}, {"mode": "remote"}) == ("local", "ETCH_MODE")
    assert etch_platform.resolve_mode({}, {"mode": "local", "host_ssh": "x@y"})[0] == "local"
    with pytest.raises(ValueError, match="remote, local"):
        etch_platform.resolve_mode({"ETCH_MODE": "tunnel"})


def test_config_dir_keeps_dot_config_and_uses_appdata_on_fresh_windows(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_platform.Path, "home", classmethod(lambda cls: tmp_path / "home"))
    env = {"APPDATA": str(tmp_path / "Roaming"), "LOCALAPPDATA": str(tmp_path / "Local")}
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    assert etch_platform.config_dir(env) == tmp_path / "home" / ".config" / "etch"
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)
    assert etch_platform.config_file(env) == tmp_path / "Roaming" / "etch" / "config.json"
    assert etch_platform.cache_dir(env) == tmp_path / "Local" / "etch" / "cache"
    (tmp_path / "home" / ".config" / "etch").mkdir(parents=True)       # a bare folder never moves the config
    assert etch_platform.config_dir(env) == tmp_path / "Roaming" / "etch"
    (tmp_path / "home" / ".config" / "etch" / "config.json").write_text("{}")   # existing users keep ~/.config/etch
    assert etch_platform.config_dir(env) == tmp_path / "home" / ".config" / "etch"
    assert etch_platform.cache_dir(env) == tmp_path / "home" / ".cache" / "etch"
    assert etch_platform.config_file({**env, "ETCH_CONFIG": str(tmp_path / "x.json")}) == tmp_path / "x.json"


def test_listener_url_and_facts_never_expose_secrets(tmp_path):
    assert etch_platform.listener_url(["http://+:8766/"]) == "http://127.0.0.1:8766"
    assert etch_platform.listener_url(["https://10.0.0.7:8766/instances/inst4/"]) == "https://10.0.0.7:8766/instances/inst4"
    assert etch_platform.listener_url([]) is None
    facts = etch_platform.listener_facts(_server_json(tmp_path))
    assert facts["url"] == "http://127.0.0.1:8766" and facts["has_token"] and facts["signed"]
    assert "t" * 40 not in json.dumps(facts) and "h" * 40 not in json.dumps(facts)


# --------------------------------------------------------------------------- settings + paths in local mode

def test_local_settings_come_from_the_plugin_server_json(local_env):
    settings = etch_daily.load_settings()
    assert settings.local and settings.mode_reason.startswith("default: Windows")
    assert settings.url == "http://127.0.0.1:8766"
    assert settings.server_config == str(local_env.server)
    assert settings.token_file is None and settings.ca_file is None


def test_named_instance_local_profile(local_env):
    server = _server_json(local_env.root / "pd", prefix="https://10.0.0.5:8766/instances/inst4/", instance="inst4")
    profile = local_env.root / "cfg" / "instances" / "inst4" / "config.json"
    profile.parent.mkdir(parents=True)
    profile.write_text(json.dumps({"mode": "local"}))
    settings = etch_daily.load_settings(instance="inst4")
    assert settings.server_config == str(server) and settings.url == "https://10.0.0.5:8766/instances/inst4"


def test_remote_mode_unchanged_on_a_mac(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    monkeypatch.delenv("ETCH_MODE", raising=False)
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "config.json"))
    (tmp_path / "config.json").write_text(json.dumps({"url": "https://host:8766", "host_ssh": "u@host"}))
    settings = etch_daily.load_settings()
    assert settings.mode == "remote" and settings.server_config is None and settings.url == "https://host:8766"
    local = tmp_path / "a.PcbLib"
    local.write_bytes(b"x")
    assert etch_daily.is_local_file(str(local))
    assert not etch_daily.is_local_file(r"C:\Etch\work\a.PcbLib")


def test_local_mode_passes_allowed_paths_through_and_stages_the_rest(local_env, tmp_path):
    inside = local_env.root / "work" / "p" / "a.PcbLib"
    inside.parent.mkdir(parents=True)
    inside.write_bytes(b"x")
    outside = tmp_path / "elsewhere" / "b.PcbLib"
    outside.parent.mkdir()
    outside.write_bytes(b"x")
    settings = etch_daily.load_settings()
    assert etch_daily.is_local_mode() and etch_daily.is_local_file(str(inside)) and etch_daily.is_local_file(str(outside))
    assert etch_daily.in_place(str(inside)) and not etch_daily.in_place(str(outside))
    assert ntpath.normcase(etch_daily.slot_path(settings, inside)) == ntpath.normcase(str(inside))   # its own host path
    assert etch_daily.slot_path(settings, outside).startswith(settings.host_work_root)   # outside: staged


def test_windows_remote_client_stages_existing_files(tmp_path, monkeypatch, windows):
    monkeypatch.setenv("ETCH_MODE", "remote")
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "config.json"))
    local = tmp_path / "a.PcbLib"
    local.write_bytes(b"x")
    assert etch_daily.is_local_file(str(local))
    assert not etch_daily.is_local_file(str(tmp_path / "missing.PcbLib"))


def test_localize_args_makes_relative_paths_absolute(local_env, monkeypatch):
    (local_env.root / "work").mkdir(exist_ok=True)
    (local_env.root / "work" / "x.PrjPcb").write_text("")
    monkeypatch.chdir(local_env.root / "work")
    args = types.SimpleNamespace(project="x.PrjPcb", inputs=["x.PrjPcb", "missing"], expression="--keep")
    etch_daily.localize_args(args)
    assert Path(args.project).is_absolute() and args.inputs[1] == "missing" and args.expression == "--keep"


def test_local_configured_bridge_authenticates_from_server_json(local_env, monkeypatch):
    monkeypatch.setenv("ETCH_AUTO_DISMISS_DIALOGS", "0")
    args = types.SimpleNamespace(url="http://127.0.0.1:8766", url_explicit=False, token_file=None, config=None,
                                 timeout=5, command="call", snapshot_handle=None)
    bridge = etch_daily.configured_bridge(args)
    assert args.config == str(local_env.server) and bridge.token == "t" * 40 and bridge.hmac_secret == "h" * 40
    assert bridge.base_url == "http://127.0.0.1:8766"


def test_local_hints_name_the_plugin_not_a_tunnel(local_env):
    assert "tunnel" not in etch_daily.connection_hint("http://127.0.0.1:8766")
    error = etch_daily.ManagedBridgeError(403, {"error": {"code": "PATH_NOT_ALLOWED"}})
    assert "allowedRoots" in etch_daily.error_hint(error)


# --------------------------------------------------------------------------- processes and host-side verbs

def test_require_tool_gives_an_os_specific_hint(monkeypatch, windows):
    monkeypatch.setattr(etch_platform.shutil, "which", lambda name: None)
    with pytest.raises(RuntimeError, match="Optional features"):
        etch_platform.require_tool("ssh", "deploy")


def test_run_powershell_refuses_off_windows(monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    with pytest.raises(RuntimeError, match="not Windows"):
        etch_platform.run_powershell("Get-Date")


def test_run_powershell_argv(monkeypatch, windows):
    seen = {}
    monkeypatch.setattr(etch_platform.shutil, "which", lambda name: r"C:\Windows\powershell.exe" if name == "powershell" else None)
    monkeypatch.setattr(etch_platform.subprocess, "run",
                        lambda argv, **kw: seen.setdefault("argv", argv) and types.SimpleNamespace(returncode=0, stdout=b"", stderr=b""))
    etch_platform.run_powershell(r"C:\x y\s.ps1", file=True, arguments=["-A", "1"])
    assert seen["argv"] == [r"C:\Windows\powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                            "-File", r"C:\x y\s.ps1", "-A", "1"]


def test_dev_deploy_local_runs_the_host_script_without_ssh(local_env, monkeypatch, tmp_path):
    calls = []
    monkeypatch.setattr(etch_ops, "HOST_INCOMING", str(tmp_path / "incoming"))
    monkeypatch.setattr(etch_ops, "_run", lambda command: pytest.fail(f"ssh/scp used: {command}"))

    def fake(script, *, file, arguments, timeout=None):
        calls.append((script, arguments))
        assert tarfile.is_tarfile(arguments[1])
        return types.SimpleNamespace(returncode=0, stdout='log\n{"reloaded": true}', stderr="")
    monkeypatch.setattr(etch_platform, "run_powershell", fake)
    result = etch_ops.dev_deploy("reload", instance_id="default", health={})
    assert result["reloaded"] is True and calls[0][0].endswith("etch-dev-reload.ps1")
    assert str(tmp_path / "incoming") not in calls[0][0]        # elevated inputs never staged in the shared folder
    assert not Path(calls[0][0]).exists()                        # private staging folder removed afterwards


def test_dialog_helpers_run_locally_in_local_mode(local_env, monkeypatch, tmp_path):
    monkeypatch.setattr(etch_dialogs.subprocess, "run", lambda *a, **k: pytest.fail("ssh/scp used"))
    monkeypatch.setattr(etch_platform, "run_powershell",
                        lambda command, timeout=None: types.SimpleNamespace(stdout=f" ran {command} \n"))
    assert etch_dialogs._ssh("Get-Date") == "ran Get-Date"
    source = tmp_path / "a.txt"
    source.write_text("x")
    assert etch_dialogs._scp(str(source), f"local@localhost:{tmp_path / 'b.txt'}")
    assert (tmp_path / "b.txt").read_text() == "x"


def test_remote_dialog_helpers_need_an_ssh_client(monkeypatch, tmp_path):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    monkeypatch.setenv("ETCH_MODE", "remote")
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "c.json"))
    monkeypatch.setenv("ETCH_HOST_SSH", "u@host")
    monkeypatch.setattr(etch_platform.shutil, "which", lambda name: None)
    with pytest.raises(RuntimeError, match="ssh"):
        etch_dialogs._ssh("Get-Date")


# --------------------------------------------------------------------------- doctor rows

def test_doctor_reports_mode_and_plugin_in_local_mode(local_env):
    rows = []
    etch_ops.platform_rows(etch_daily.load_settings(), lambda *a: rows.append(a))
    assert rows[0][1] == "mode" and "local" in rows[0][2]
    assert rows[1][:2] == ("ok", "plugin") and "allowed roots" in rows[1][2]


def test_doctor_local_mode_off_windows_fails_clearly(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    monkeypatch.setenv("ETCH_MODE", "local")
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "c.json"))
    rows = []
    etch_ops.platform_rows(etch_daily.load_settings(), lambda *a: rows.append(a))
    assert rows[-1][:2] == ("fail", "platform")


def test_doctor_remote_warns_without_ssh(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    monkeypatch.delenv("ETCH_MODE", raising=False)
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "c.json"))
    monkeypatch.setenv("ETCH_HOST_SSH", "dev@host.invalid")   # the row shows only with a developer ssh target
    monkeypatch.setattr(etch_platform.shutil, "which", lambda name: None)
    rows = []
    etch_ops.platform_rows(etch_daily.load_settings(), lambda *a: rows.append(a))
    assert rows[0][1] == "mode" and rows[-1][:2] == ("warn", "ssh")


# --------------------------------------------------------------------------- locks, TLS, console

def test_posix_lock_is_exclusive(tmp_path, monkeypatch):
    if sys.platform == "win32":
        pytest.skip("POSIX branch")
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    path = tmp_path / "l"
    path.write_bytes(b"")
    with open(path, "r+b") as first, open(path, "r+b") as second:
        etch_platform.lock_file(first)
        with pytest.raises(OSError):
            etch_platform.lock_file(second, blocking=False)
        etch_platform.unlock_file(first)
        etch_platform.lock_file(second, blocking=False)


def test_windows_lock_uses_msvcrt(tmp_path, monkeypatch, windows):
    owners = {}                                 # per file: the handle (fd) holding the byte-0 lock

    def locking(fd, mode, size):
        import os as _os
        key = _os.fstat(fd).st_ino
        if mode == fake.LK_UNLCK:
            if owners.get(key) != fd:
                raise OSError("not the lock owner")
            del owners[key]
        elif key in owners:
            raise OSError("locked")
        else:
            owners[key] = fd
    fake = types.SimpleNamespace(LK_NBLCK=2, LK_UNLCK=0, locking=locking)
    monkeypatch.setitem(sys.modules, "msvcrt", fake)
    path = tmp_path / "l"
    path.write_bytes(b"")
    with open(path, "r+b") as first, open(path, "r+b") as second:
        etch_platform.lock_file(first)
        with pytest.raises(OSError):
            etch_platform.lock_file(second, blocking=False)
        etch_platform.unlock_file(first)
        etch_platform.lock_file(second, blocking=False)


def test_snapshot_locks_go_through_the_platform_lock(tmp_path, monkeypatch):
    calls = []
    monkeypatch.setattr(etch_snapshot, "lock_file", lambda handle, blocking=True: calls.append(("lock", blocking)))
    monkeypatch.setattr(etch_snapshot, "unlock_file", lambda handle: calls.append(("unlock",)))
    with etch_snapshot._lock(tmp_path / "snap"):
        pass
    assert calls == [("lock", True), ("unlock",)]


def test_ssl_context_accepts_pem_and_der(tmp_path, monkeypatch):
    seen = []
    monkeypatch.setattr("ssl.create_default_context", lambda **kw: seen.append(kw) or "ctx")
    (tmp_path / "ca.pem").write_bytes(b"-----BEGIN CERTIFICATE-----\nx\n-----END CERTIFICATE-----\n")
    (tmp_path / "ca.cer").write_bytes(b"\x30\x82\x01\x00der")
    etch_platform.ssl_context(tmp_path / "ca.pem")
    etch_platform.ssl_context(tmp_path / "ca.cer")
    assert "cafile" in seen[0] and seen[1] == {"cadata": b"\x30\x82\x01\x00der"}


def test_configure_stdio_on_windows(windows):
    class Stream:
        def __init__(self, tty):
            self.tty, self.calls = tty, []

        def isatty(self):
            return self.tty

        def reconfigure(self, **kw):
            self.calls.append(kw)
    console, pipe, protocol = Stream(True), Stream(False), Stream(False)
    etch_platform.configure_stdio((console, pipe))
    etch_platform.configure_stdio((protocol,), protocol=True)
    assert console.calls == [{"errors": "replace"}]
    assert pipe.calls == [{"encoding": "utf-8", "errors": "replace"}]
    assert protocol.calls == [{"encoding": "utf-8", "errors": "replace", "newline": "\n"}]


def test_configure_stdio_is_a_no_op_elsewhere(monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    etch_platform.configure_stdio((io.StringIO(),))



# --------------------------------------------------------------------------- review fixes

def test_local_mode_release_guard_blocks_canonical_libraries(local_env, monkeypatch):
    repo = local_env.root / "work" / "repo"
    (repo / ".git").mkdir(parents=True)
    library = repo / "lib" / "canonical.PcbLib"
    library.parent.mkdir()
    library.write_bytes(b"x")
    profile = local_env.root / "cfg" / "config.json"
    profile.parent.mkdir(parents=True, exist_ok=True)
    profile.write_text(json.dumps({"release_paths": ["lib"]}))
    assert etch_daily.in_place(str(library))         # local mode passes it through untouched...
    with pytest.raises(ValueError, match="canonical library"):   # ...and the guard still applies
        etch_ops.apply_library(types.SimpleNamespace(), str(library), str(library.with_suffix(".json")), log=lambda line: None)


def test_powershell_output_decodes_oem_bytes(monkeypatch, windows):
    monkeypatch.setattr(etch_platform, "oem_codepage", lambda: "cp850")
    monkeypatch.setattr(etch_platform.subprocess, "run", lambda argv, **kw: types.SimpleNamespace(
        returncode=0, stdout="C:\\Users\\Jürgen\n".encode("cp850"), stderr="ü".encode("utf-8")))
    done = etch_platform.run_powershell("Get-Location")
    assert done.stdout == "C:\\Users\\Jürgen\n" and done.stderr == "ü"
    assert done.args[-1].startswith("[Console]::OutputEncoding")
    assert etch_platform.decode_output(b"\xff\xfe broken") and etch_platform.decode_output(None) == ""


def test_last_json_reads_stdout_only():
    assert etch_platform.last_json('log { not json\n{\n  "a": {\n    "b": 1\n  }\n}\n') == {"a": {"b": 1}}
    with pytest.raises(ValueError):
        etch_platform.last_json("no result")


def test_dev_deploy_local_without_json_is_not_success(local_env, monkeypatch, tmp_path):
    monkeypatch.setattr(etch_ops, "HOST_INCOMING", str(tmp_path / "incoming"))
    monkeypatch.setattr(etch_platform, "run_powershell", lambda script, **kw: types.SimpleNamespace(
        returncode=0, stdout="built\n", stderr='{"status": "reloaded"}'))
    with pytest.raises(RuntimeError, match="no JSON"):
        etch_ops.dev_deploy("reload", instance_id="default", health={})


@pytest.mark.parametrize("path, roots, inside", [
    (r"Z:\Projects\Board\a.PcbLib", [r"z:\projects"], True),          # mapped/subst drive stays lexical
    (r"Z:\PROJECTS\b.PcbLib", [r"Z:\Projects\\"], True),               # case-insensitive, trailing slash
    (r"Z:\ProjectsOld\c.PcbLib", [r"Z:\Projects"], False),             # prefix of a name is not inside
    (r"\\server\share\d.PcbLib", [r"Z:\Projects"], False),
])
def test_allowed_roots_match_windows_paths(path, roots, inside, windows):
    assert etch_daily.under_roots(path, roots) is inside


def test_local_token_and_secret_come_from_one_source(local_env):
    folder = local_env.root / "cfg"
    folder.mkdir(parents=True, exist_ok=True)
    (folder / "token").write_text("stale")                 # leftover default file must not split the pair
    settings = etch_daily.load_settings()
    assert settings.token_file is None and settings.hmac_secret_file is None


def test_non_loopback_url_keeps_remote_default(monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)
    assert etch_platform.resolve_mode({}, {"url": "https://10.0.0.5:8766"}, plugin_present=True)[0] == "remote"
    assert etch_platform.resolve_mode({}, {"url": "http://127.0.0.1:8766"}, plugin_present=True)[0] == "local"


def test_resolve_mode_checks_the_selected_instance(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)
    _server_json(tmp_path, instance="inst4")
    env = {"PROGRAMDATA": str(tmp_path)}
    assert etch_platform.resolve_mode(env, {}, instance_id="inst4")[0] == "local"
    assert etch_platform.resolve_mode(env, {}, instance_id="default")[0] == "remote"


def test_local_staging_refuses_non_altium_files_and_reports_staging(local_env, tmp_path, capsys):
    stager = types.SimpleNamespace(settings=etch_daily.load_settings(), bridge=None, uploaded_bytes=0)
    notes = tmp_path / "notes.txt"
    notes.write_text("x")
    with pytest.raises(ValueError, match="not an Altium design file"):
        etch_daily.Stager._upload(stager, notes, r"C:\Etch\work\notes.txt", None)
    library = tmp_path / "a.PcbLib"
    library.write_bytes(b"x")
    stager.bridge = types.SimpleNamespace(upload_artifact=lambda *a, **k: None)
    etch_daily.Stager._upload(stager, library, r"C:\Etch\work\a.PcbLib", None)
    assert "staged" in capsys.readouterr().err


def test_write_back_in_place_is_a_hash_check(local_env, monkeypatch):
    target = local_env.root / "work" / "a.PcbLib"
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_bytes(b"converged")
    digest = etch_daily.sha256_file(target)
    monkeypatch.setattr(etch_platform, "same_path", lambda local, native: True)
    manifest = types.SimpleNamespace(set=lambda *a: None)
    stager = types.SimpleNamespace(manifest=manifest, bridge=None)
    staged = etch_daily.StagedFile(target, str(target), "old", True)
    assert etch_daily.Stager.write_back(stager, staged, digest)["in_place"] is True
    with pytest.raises(etch_daily.SlotConflict):
        etch_daily.Stager.write_back(stager, staged, "0" * 64)


def test_s8d1_doctor_fails_remote_clients_without_signing(local_env):
    server = Path(etch_daily.load_settings().server_config)
    data = json.loads(server.read_text())
    rows = []
    etch_ops.platform_rows(etch_daily.load_settings(), lambda *a: rows.append(a))
    assert not [row for row in rows if row[1] == "signing"]
    server.write_text(json.dumps(data | {"requireSignedRequests": False, "allowedClientAddresses": ["127.0.0.1", "192.0.2.10"]}))
    rows = []
    etch_ops.platform_rows(etch_daily.load_settings(), lambda *a: rows.append(a))
    assert rows[-1][:2] == ("fail", "signing") and "192.0.2.10" in rows[-1][2]
    assert etch_ops.remote_clients_without_signing({"signed": False, "allowed_clients": ["::1", "127.0.0.0/8", "junk"]}) == ["junk"]


def test_s8d1_doctor_fails_https_client_without_signing_secret(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    for name in ("ETCH_MODE", "ETCH_HOST_SSH", "ETCH_HMAC_SECRET_FILE", "ETCH_HMAC_SECRET", "ETCH_SITE_FILE"):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "c.json"))
    monkeypatch.setenv("ETCH_URL", "https://192.0.2.10:8766")
    rows = []
    etch_ops.platform_rows(etch_daily.load_settings(), lambda *a: rows.append(a))
    assert ("fail", "signing") in [row[:2] for row in rows]
    secret = tmp_path / "hmac"
    secret.write_text("h" * 40)
    monkeypatch.setenv("ETCH_HMAC_SECRET_FILE", str(secret))
    rows = []
    etch_ops.platform_rows(etch_daily.load_settings(), lambda *a: rows.append(a))
    assert ("fail", "signing") not in [row[:2] for row in rows]
