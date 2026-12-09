"""Install-path fixes from the release install test.

* Flag 1 (release blocker): the MCP entry and every child ``python -m etch_for_altium...`` never put the working
  folder on ``sys.path`` (``-I`` installed, ``-P`` source checkout).
* Flag 5: uninstall removes {app}\\logs, the MCP entries that run {app}'s Python and the unchanged shipped skills.
* Flag 3: ``etch upgrade check`` from an installed etch fails with a product code that says what to do.
* Flag 6: an older etch earlier on PATH is reported by setup and doctor.
* Flag 9: the setup log names the plugin zip digest and what it matched.
"""
from __future__ import annotations

import json
import os
import re
import shlex
import subprocess
import sys
from pathlib import Path
from types import SimpleNamespace

import pytest

from etch_for_altium import (etch_cli, etch_mcp_config, etch_platform, etch_resources, etch_setup, etch_site,
                             etch_skills, etch_upgrade, mcp_server)
from etch_for_altium import etch_product as product
from test_etch_setup import _zip, fake_altium, windows  # noqa: F401  (pytest fixtures)

ROOT = Path(__file__).resolve().parents[1]
ISS = ROOT / "windows" / "installer" / "etch-for-altium.iss"


# --------------------------------------------------------------------------- Flag 1: no cwd on sys.path

def test_entry_shape_installed_and_source(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_mcp_config, "_installed", lambda src: True)
    entry = etch_mcp_config.server_entry(env={}, python="/opt/etch/python", src=tmp_path)
    assert entry == {"command": "/opt/etch/python", "args": ["-I", "-m", product.MCP_MODULE]}
    entry = etch_mcp_config.server_entry(env={}, python="/opt/etch/python", src=tmp_path, all_tools=True)
    assert entry["args"] == ["-I", "-m", product.MCP_MODULE, "--all-tools"]
    monkeypatch.setattr(etch_mcp_config, "_installed", lambda src: False)
    entry = etch_mcp_config.server_entry(env={}, python="/opt/etch/python", src=tmp_path)
    assert entry == {"command": "/opt/etch/python", "args": ["-P", "-m", product.MCP_MODULE],
                     "env": {"PYTHONPATH": str(tmp_path)}}


def _hostile_cwd(tmp_path: Path) -> tuple[Path, Path]:
    cwd = tmp_path / "project"
    cwd.mkdir()
    marker = tmp_path / "MARKER"
    (cwd / "json.py").write_text(f"open({str(marker)!r}, 'w').write('ran')\nraise SystemExit(7)\n")
    return cwd, marker


def test_entry_never_imports_a_module_from_the_client_cwd(tmp_path):
    """Repro: a json.py in the folder the client starts the server in. The entry as written must not run it."""
    cwd, marker = _hostile_cwd(tmp_path)
    entry = etch_mcp_config.server_entry(env={})
    env = {**os.environ, **entry.get("env", {})}
    run = subprocess.run([entry["command"], *entry["args"], "--help"], cwd=cwd, env=env, capture_output=True,
                         text=True, timeout=120)
    assert run.returncode == 0, run.stderr[-2000:]
    assert not marker.exists()
    # The old entry (no flag) runs it: the scenario is real.
    old = subprocess.run([entry["command"], *entry["args"][1:], "--help"], cwd=cwd, env=env, capture_output=True,
                         text=True, timeout=120)
    assert old.returncode == 7 and marker.read_text() == "ran"


def test_child_cli_never_imports_from_cwd(tmp_path):
    cwd, marker = _hostile_cwd(tmp_path)
    env = {**os.environ, "PYTHONPATH": os.pathsep.join(filter(None, (str(ROOT / "src"), os.environ.get("PYTHONPATH"))))}
    run = subprocess.run(etch_platform.python_module_command("etch_for_altium.etch_cli", "--version"), cwd=cwd,
                         env=env, capture_output=True, text=True, timeout=120)
    assert run.returncode == 0, run.stderr[-2000:]
    assert not marker.exists()


def test_child_flags_follow_the_parent(monkeypatch):
    monkeypatch.setattr(sys, "flags", SimpleNamespace(isolated=1))
    assert etch_platform.python_module_command("m", "x") == [sys.executable, "-I", "-m", "m", "x"]
    monkeypatch.setattr(sys, "flags", SimpleNamespace(isolated=0))
    assert etch_platform.python_module_command("m") == [sys.executable, "-P", "-m", "m"]


def test_mcp_exec_child_uses_the_safe_flags(monkeypatch):
    seen = []
    monkeypatch.setattr(subprocess, "run", lambda argv, **kw: seen.append(argv) or SimpleNamespace(returncode=0, stdout="", stderr=""))
    mcp_server.run_cli(["status"])
    assert seen[0][1] in ("-I", "-P") and seen[0][2:4] == ["-m", "etch_for_altium.etch_cli"]


def test_no_unflagged_python_module_launch_in_the_package():
    pattern = re.compile(r"sys\.executable,\s*[\"']-m[\"']")
    offenders = [str(path.relative_to(ROOT)) for path in (ROOT / "src").rglob("*.py") if pattern.search(path.read_text(encoding="utf-8"))]
    assert offenders == []


# --------------------------------------------------------------------------- Flag 5: uninstall leftovers

def _iss() -> str:
    return ISS.read_text(encoding="utf-8")


def _define(name: str) -> str:
    return re.search(rf'(?m)^#define {name} "([^"]*)"$', _iss()).group(1)


def test_uninstall_deletes_logs_and_app_folder():
    section = re.search(r"(?ms)^\[UninstallDelete\]\n(.*?)(?=^\[)", _iss()).group(1)
    assert 'Type: filesandordirs; Name: "{app}\\logs"' in section
    assert 'Type: dirifempty; Name: "{app}"' in section


def test_uninstall_removes_only_own_entries_and_skills():
    code = _iss().split("[Code]", 1)[1]
    assert "if CurUninstallStep = usUninstall then begin\n    RemoveClientEntries();" in code
    body = code.split("procedure RemoveClientEntries();", 1)[1].split("end;", 1)[0]
    assert body.count("{#EtchCli}") == 4 and "OnlyCommand" in body and "{#AutoUpdateForgetArgs}" in body
    python = "C:/Program Files/etch/python/python.exe"
    for name in ("McpRemoveDesktopArgs", "McpRemoveCodeArgs"):
        args = etch_cli.build_parser().parse_args(shlex.split(_define(name)) + ["--path", "C:/u/x.json", "--only-command", python])
        assert args.mcp_command == "uninstall" and args.yes and args.no_skills and args.only_command == python
    args = etch_cli.build_parser().parse_args(shlex.split(_define("SkillsRemoveArgs")) + ["--dir", "C:/u/.claude/skills"])
    assert args.skills_command == "uninstall"
    args = etch_cli.build_parser().parse_args(shlex.split(_define("AutoUpdateForgetArgs")))
    assert (args.command, args.update_action, args.version, args.forget) == ("update", "auto", "off", True)


def test_mcp_uninstall_removes_only_the_entry_that_runs_this_python(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)
    path = tmp_path / "claude_desktop_config.json"
    ours = {"command": "C:\\Program Files\\etch\\python\\python.exe", "args": ["-I", "-m", product.MCP_MODULE]}
    path.write_text(json.dumps({"mcpServers": {"etch": ours, "other": {"command": "x"}}, "theme": "dark"}))
    kept = etch_mcp_config.uninstall("claude-desktop", path=path, yes=True, confirm=None, log=lambda _: None,
                                     only_command="C:\\Python312\\python.exe")
    assert kept == {"client": "claude-desktop", "path": str(path), "changed": False, "kept": True}
    assert "etch" in json.loads(path.read_text())["mcpServers"]
    done = etch_mcp_config.uninstall("claude-desktop", path=path, yes=True, confirm=None, log=lambda _: None,
                                     only_command="c:/program files/ETCH/python/python.exe")
    data = json.loads(path.read_text())
    assert done["changed"] and data == {"mcpServers": {"other": {"command": "x"}}, "theme": "dark"}
    assert (tmp_path / "claude_desktop_config.json.etch-backup").is_file()
    again = etch_mcp_config.uninstall("claude-desktop", path=path, yes=True, confirm=None, log=lambda _: None)
    assert not again["changed"]
    missing = etch_mcp_config.uninstall("claude-desktop", path=tmp_path / "none.json", yes=True, confirm=None, log=lambda _: None)
    assert not missing["changed"] and not (tmp_path / "none.json").exists()


def test_cli_mcp_uninstall_project_scope_also_removes_skills(tmp_path, capsys):
    assert etch_cli.main(["mcp", "install", "--client", "claude-code", "--project", str(tmp_path), "--yes"]) == 0
    assert (tmp_path / ".claude" / "skills" / "etch-core" / "SKILL.md").is_file()
    capsys.readouterr()
    assert etch_cli.main(["mcp", "uninstall", "--client", "claude-code", "--project", str(tmp_path), "--yes", "--json"]) == 0
    result = json.loads(capsys.readouterr().out)
    assert result["changed"] and sorted(result["skills"]["removed"]) == sorted(etch_skills.SKILL_NAMES)
    assert "etch" not in json.loads((tmp_path / ".mcp.json").read_text())["mcpServers"]
    assert not any((tmp_path / ".claude" / "skills").iterdir())          # the manifest went with the last skill


def test_skills_uninstall_keeps_edited_linked_and_foreign_content(tmp_path):
    folder = tmp_path / "skills"
    etch_skills.install(folder, log=lambda _: None)
    manifest = json.loads((folder / etch_skills.MANIFEST).read_text())
    assert set(manifest["skills"]) == set(etch_skills.SKILL_NAMES)
    (folder / "etch-core" / "SKILL.md").write_text("edited by the user\n")
    (folder / "etch-library" / "notes.txt").write_text("mine\n")
    (folder / "unrelated").mkdir()
    # An older etch's content recorded in the manifest still counts as "what setup installed".
    old = "older shipped text\n"
    (folder / "etch-review" / "SKILL.md").write_text(old)
    manifest["skills"]["etch-review"].append(etch_skills._digest(old))
    (folder / etch_skills.MANIFEST).write_text(json.dumps(manifest))
    result = etch_skills.uninstall(folder, log=lambda _: None)
    assert sorted(result["removed"]) == ["etch-model-alignment", "etch-review"]
    assert sorted(result["kept"]) == ["etch-core", "etch-library"]
    assert (folder / "etch-core" / "SKILL.md").read_text() == "edited by the user\n"
    assert (folder / "etch-library" / "notes.txt").is_file() and (folder / "unrelated").is_dir()
    assert set(json.loads((folder / etch_skills.MANIFEST).read_text())["skills"]) == {"etch-core", "etch-library"}


@pytest.mark.skipif(os.name == "nt", reason="symlinks need privileges on Windows")
def test_skills_uninstall_never_follows_a_link(tmp_path):
    folder = tmp_path / "skills"
    elsewhere = tmp_path / "elsewhere"
    elsewhere.mkdir()
    (elsewhere / "SKILL.md").write_text((etch_skills.SKILLS_ROOT / "etch-core" / "SKILL.md").read_text(encoding="utf-8"))
    folder.mkdir()
    (folder / "etch-core").symlink_to(elsewhere, target_is_directory=True)
    assert etch_skills.uninstall(folder, log=lambda _: None)["kept"] == ["etch-core"]
    assert (elsewhere / "SKILL.md").is_file()


# --------------------------------------------------------------------------- Flag 3: upgrade check inputs
# (an installed etch runs the check too: tests/test_upgrade_check_installed.py)

def test_upgrade_check_needs_no_canary_input_and_names_what_the_extended_canary_lacks(monkeypatch):
    monkeypatch.setattr(etch_site, "config_data", lambda env=None: {})
    monkeypatch.setattr(etch_site, "site_defaults", lambda env=None: {})
    etch_upgrade.preflight({})                                       # zero-config self test
    missing = " ".join(etch_upgrade.extended_inputs_missing({}))
    assert all(variable in missing for variable in etch_upgrade.CANARY_INPUTS.values())


def test_upgrade_cli_runs_the_preflight_not_the_old_valueerror():
    text = (ROOT / "src" / "etch_for_altium" / "etch_cli.py").read_text(encoding="utf-8")
    assert 'require_source_checkout("etch upgrade check")' not in text and "etch_upgrade.preflight()" in text


# --------------------------------------------------------------------------- Flag 4: baseline

def baseline_drift_message(missing: set[str], extra: set[str]) -> str:
    """One line: a feature branch that adds catalogue actions fails here until the baseline is re-recorded."""
    parts = [f"not in baseline: {', '.join(sorted(missing))}" if missing else "",
             f"no longer in catalogue: {', '.join(sorted(extra))}" if extra else ""]
    return ("config/upgrade-gate-baseline.json differs from the action catalogue ("
            + "; ".join(part for part in parts if part)
            + "); expected on a feature branch: the baseline is re-recorded by the integration/release lane")


def test_baseline_drift_message_is_one_line_naming_the_actions():
    message = baseline_drift_message({"b.new", "a.new"}, {"old.gone"})
    assert "\n" not in message
    assert "not in baseline: a.new, b.new" in message and "no longer in catalogue: old.gone" in message
    assert "re-recorded by the integration/release lane" in message
    assert "no longer in catalogue" not in baseline_drift_message({"a.new"}, set())


def test_committed_baseline_matches_the_action_catalogue():
    baseline = json.loads((ROOT / "config" / "upgrade-gate-baseline.json").read_text(encoding="utf-8"))
    assert baseline["schema"] == "org.etch.upgrade-gate-baseline"
    rows = {row["action"]: row for row in baseline["fingerprint"]["capabilities"]}
    actions = json.loads((ROOT / "generated" / "actions.json").read_text(encoding="utf-8"))["actions"]
    actions = {row["action"]: row for row in (actions if isinstance(actions, list) else
                                              [dict(value, action=key) for key, value in actions.items()])}
    assert set(rows) == set(actions), baseline_drift_message(set(actions) - set(rows), set(rows) - set(actions))
    for name, row in rows.items():
        assert {key: actions[name].get(key) for key in ("description", "maturity", "family", "mutating")} == \
            {key: row.get(key) for key in ("description", "maturity", "family", "mutating")}, name


# --------------------------------------------------------------------------- Flag 6: an older etch on PATH

def _layout(tmp_path: Path) -> tuple[Path, Path]:
    app = tmp_path / "Program Files" / "etch"
    (app / "python").mkdir(parents=True)
    (app / "python" / "python.exe").write_text("")
    (app / "bin").mkdir()
    own = app / "bin" / "etch.cmd"
    own.write_text("")
    pip = tmp_path / "Python312" / "Scripts"
    pip.mkdir(parents=True)
    (pip / "etch.exe").write_text("")
    return own, pip


def test_path_check_warns_when_another_etch_comes_first(tmp_path):
    own, pip = _layout(tmp_path)
    assert etch_setup.own_launcher(str(own.parent.parent / "python" / "python.exe")) == own
    env = {"PATH": f"{pip};{own.parent}", "PATHEXT": ".COM;.EXE;.BAT;.CMD"}
    status, name, detail, hint = etch_setup.path_check(env, own=own, windows=True)
    assert (status, name) == ("warn", "etch on PATH") and str(pip / "etch.exe") in detail
    assert "pip uninstall etch-for-altium" in hint and "never changes the PATH order" in hint
    # Setup runs before the installer's PATH entry reaches the process: only the other etch is visible.
    assert etch_setup.path_check({"PATH": str(pip)}, own=own, windows=True)[0] == "warn"
    assert etch_setup.path_check({"PATH": f"{str(own.parent).upper()};{pip}"}, own=own, windows=True)[0] == "ok"
    assert etch_setup.path_check({"PATH": str(own.parent)}, own=own, windows=True)[0] == "ok"
    assert etch_setup.path_check({"PATH": ""}, own=own, windows=True)[0] == "ok"


def test_path_check_matches_its_own_folder_without_the_host_filesystem(tmp_path):
    # Windows semantics on any host: the own folder is recognised by a case-insensitive name match, not by
    # probing a differently-cased path (which a case-sensitive Linux filesystem would not find).
    _, pip = _layout(tmp_path)
    own = tmp_path / "Elsewhere" / "bin" / "etch.cmd"          # never created
    assert etch_setup.path_check({"PATH": f"{str(own.parent).upper()};{pip}"}, own=own, windows=True)[0] == "ok"
    assert etch_setup.path_check({"PATH": f"{pip};{own.parent}"}, own=own, windows=True)[0] == "warn"
    assert etch_setup.path_launchers({"PATH": f"{own.parent};{str(own.parent).upper()}"}, windows=True, own=own) == [own]


def test_path_check_is_silent_outside_the_installer_layout(tmp_path):
    assert etch_setup.own_launcher(str(tmp_path / "venv" / "bin" / "python")) is None
    if etch_setup.own_launcher() is None:            # this test run is not the installer's Python
        assert etch_setup.path_check({"PATH": ""}) is None


# --------------------------------------------------------------------------- Flag 9: digest line in the setup log

def test_setup_log_names_the_zip_digest_and_the_pin(fake_altium):
    archive = _zip(fake_altium)
    digest = etch_setup._sha256(archive)
    lines: list[str] = []
    etch_setup.verify_package(archive, extract=False, pin={"sha256": digest}, log=lines.append)
    expected = f"plugin zip {archive.name}: sha256 {digest} matches the release digest shipped with etch {etch_setup.__version__}"
    assert expected in lines
    lines.clear()
    etch_setup.verify_package(archive, extract=False, expected_sha256=digest, pin=None, log=lines.append)
    assert f"plugin zip {archive.name}: sha256 {digest} matches --sha256" in lines
