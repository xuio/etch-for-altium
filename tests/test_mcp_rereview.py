"""Security re-review fixes, MCP side: library convergence never auto-approves risk rows (F2 bypass),
MCP never writes over or deletes design files (N4), cwd is not a blanket root and protected folders always lose (N5),
every path param is confined and rules errors do not quote the file (N6). Each test is the re-review's attack."""

import json
import os
from pathlib import Path

import pytest

from etch_for_altium import etch_islands, etch_mcp_catalog, mcp_server
from test_mcp_server import Recorder, call


def _code(result):
    value = result["value"]
    error = value.get("error") if isinstance(value, dict) else None
    return error.get("code") if isinstance(error, dict) else None


# --------------------------------------------------------------------------- F2 bypass: library convergence

@pytest.mark.usefixtures("restricted_mcp")
@pytest.mark.parametrize("profile", ["hybrid", "all"])
def test_raw_converge_is_a_user_step_on_every_route(monkeypatch, profile):
    recorder = Recorder(monkeypatch, profile=profile)
    recorder.raw.get_job.return_value = {"id": "j", "action": "library.converge", "params": {}}
    converge = {"path": "C:/Etch/w/lib.PcbLib", "desired_bundle_path": "C:/Etch/w/d.json",
                "approve_electrical_risks": True}
    routes = [("etch_exec", {"name": "library.converge", "params": converge}),
              ("etch_exec", {"name": "etch_converge", "params": {"path": "lib.PcbLib", "desired_bundle_path": "d.json"}}),
              ("etch_exec", {"name": "etch_submit", "params": {"action": "library.converge", "params": converge}}),
              ("etch_exec", {"name": "etch_replay", "params": {"job_id": "j", "idempotency_key": "k"}}),
              ("etch_exec_read", {"name": "library.converge", "params": converge})]
    if profile == "all":
        routes += [("etch_converge", {"path": "lib.PcbLib", "desired_bundle_path": "d.json"}),
                   ("etch_submit", {"action": "library.converge", "params": converge}),
                   ("etch_call", {"action": "library.converge", "params": converge}),
                   ("etch_replay", {"job_id": "j", "idempotency_key": "k"})]
    for tool, arguments in routes:
        result = call(recorder.server, tool, arguments)
        assert result["isError"] and "USER_STEP" in json.dumps(result["value"]), (tool, arguments)
    assert not recorder.ran()
    direct = call(recorder.server, "etch_exec", {"name": "library.converge", "params": {}})["value"]
    assert direct["command"].startswith("etch apply ")


@pytest.mark.usefixtures("restricted_mcp")
def test_the_apply_verb_runs_with_require_risk_approval_and_names_the_user_command(monkeypatch):
    recorder = Recorder(monkeypatch)
    blocked = {"status": "blocked", "reason": "electrical-risk approval required", "exit_code": 3}
    monkeypatch.setattr(mcp_server, "run_cli", lambda argv: (recorder.runs.append(("cli", argv)),
                                                             (3, json.dumps(blocked), ""))[1])
    result = call(recorder.server, "etch_exec", {"name": "apply", "params": {"path": "lib.PcbLib", "desired": "d.json"}})
    argv = recorder.runs[0][1]
    assert "--require-risk-approval" in argv
    assert result["value"]["command"] == "etch apply lib.PcbLib d.json"
    assert "etch apply lib.PcbLib d.json" in result["value"]["user_step"]


@pytest.mark.usefixtures("restricted_mcp")
def test_apply_options_file_that_approves_risks_is_refused(monkeypatch, tmp_path):
    monkeypatch.chdir(tmp_path)
    recorder = Recorder(monkeypatch)
    (tmp_path / "opts.json").write_text(json.dumps({"approve_electrical_risks": True}))
    result = call(recorder.server, "etch_exec", {"name": "apply", "params": {
        "path": "lib.PcbLib", "desired": "d.json", "options_file": "opts.json"}})
    assert _code(result) == "USER_STEP" and not recorder.ran()


# --------------------------------------------------------------------------- N4: design files

def test_outputs_never_name_a_design_file_on_any_route(monkeypatch, tmp_path):
    monkeypatch.chdir(tmp_path)
    board = tmp_path / "Main.PcbDoc"
    board.write_bytes(b"board")
    recorder = Recorder(monkeypatch, profile="all")
    review = {"plan_path": "C:/Etch/p/plan.json", "review_path": "C:/Etch/proj/Main.PcbDoc"}
    routes = [("etch_exec", {"name": "plan.review", "params": review}),
              ("etch_exec", {"name": "plan.review", "params": {**review, "review_path": "C:/Etch/proj/main.pcbdoc. "}}),
              ("etch_exec", {"name": "plan.review", "params": {**review, "review_path": "C:/Etch/proj/Main.PcbDoc:x"}}),
              ("etch_exec", {"name": "etch_submit", "params": {"action": "plan.review", "params": review}}),
              ("etch_submit", {"action": "plan.review", "params": review}),
              ("etch_call", {"action": "plan.review", "params": review}),
              ("etch_review_plan", review),
              ("etch_exec", {"name": "release review-plan", "params": {"plan": "plan.json", "review": str(board)}}),
              ("etch_exec", {"name": "export", "params": {"project": "p.PrjPcb", "out": "Main.PcbDoc"}}),
              ("etch_download_artifact", {"job_id": "j", "artifact_id": "a", "destination": str(board)}),
              ("etch_upload_artifact", {"source": "x.json", "native_path": "C:/Etch/proj/New.SchDoc"})]
    routes += [("etch_exec", {"name": "plan.review", "params": {**review, "review_path": f"C:/Etch/x/a{suffix}"}})
               for suffix in (".SchDoc", ".SCHLIB", ".PcbLib", ".IntLib", ".PrjPcb", ".PrjMbd", ".OutJob", ".LibPkg",
                              ".DbLib")]
    for tool, arguments in routes:
        result = call(recorder.server, tool, arguments)
        assert result["isError"] and "DESIGN_FILE" in json.dumps(result["value"]), (tool, arguments)
    assert not recorder.ran() and board.read_bytes() == b"board"


@pytest.mark.usefixtures("restricted_mcp")
def test_work_remove_is_a_user_step_and_removing_actions_refuse_design_files(monkeypatch):
    recorder = Recorder(monkeypatch, profile="all")
    for tool, arguments in (("etch_exec", {"name": "work.remove", "params": {"paths": ["C:/Etch/work/slot"]}}),
                            ("etch_call", {"action": "work.remove", "params": {"paths": ["C:/Etch/work/slot"]}}),
                            ("etch_exec", {"name": "clean", "params": {"yes": True, "force": True}}),
                            ("etch_clean", {"yes": True, "force": True})):
        result = call(recorder.server, tool, arguments)
        assert result["isError"] and "USER_STEP" in json.dumps(result["value"]), (tool, arguments)
        assert "etch clean" in json.dumps(result["value"])
    assert not recorder.ran()
    # Keyed by extension and the declared effect, not by tool name: any destructive name naming a design file is
    # refused ("destructive" is declared per action; the completeness test makes every new action declare one).
    destructive = [name for name, decl in etch_mcp_catalog.caps.ACTIONS.items() if decl["effect"] == "destructive"]
    assert "work.remove" in destructive and "design.variant.delete" in destructive
    with pytest.raises(etch_mcp_catalog.PolicyRefusal) as caught:
        etch_mcp_catalog._design_guard("x", "destructive", {"paths": "design-doc"}, {"paths": ["C:/Etch/w/Lib.PcbLib"]})
    assert caught.value.code == "DESIGN_FILE"
    etch_mcp_catalog._design_guard("x", "write-design", {"paths": "design-doc"},
                                   {"paths": ["C:/Etch/w/Lib.PcbLib"]})   # not destructive, not an output: fine


# --------------------------------------------------------------------------- N5: cwd and protected folders

@pytest.fixture
def protected(tmp_path, monkeypatch):
    """A fake ProgramData and client config so the protected folders exist under pytest temp."""
    program_data = tmp_path / "ProgramData"
    plugin = program_data / "Etch" / "Plugin"
    (plugin / "instances" / "b").mkdir(parents=True)
    (plugin / "server.json").write_text('{"token": "secret"}')
    (plugin / "approval-decision.key").write_bytes(b"k" * 32)
    monkeypatch.setenv("PROGRAMDATA", str(program_data))
    monkeypatch.setattr("etch_for_altium.etch_daily.local_allowed_roots", lambda: [])
    return plugin


@pytest.mark.parametrize("where", ["filesystem root", "home", "parent of config"])
def test_cwd_is_no_root_when_it_is_too_broad(monkeypatch, tmp_path, protected, where):
    cwd = {"filesystem root": Path(os.path.abspath(os.sep)), "home": Path.home(),
           "parent of config": protected.parent.parent}[where]
    monkeypatch.chdir(cwd)
    monkeypatch.setenv("ETCH_MCP_ROOTS", "")
    assert etch_mcp_catalog.cwd_root_problem(str(cwd))
    assert os.path.realpath(str(cwd)) not in etch_mcp_catalog.path_roots()
    recorder = Recorder(monkeypatch, profile="all")
    target = str(protected / "server.json")
    result = call(recorder.server, "etch_upload_artifact", {"source": target, "native_path": "C:/Etch/x.json"})
    assert result["isError"] and "PATH_OUTSIDE_ROOTS" in json.dumps(result["value"])
    ssh = str(Path.home() / ".ssh" / "id_rsa")
    assert etch_mcp_catalog.path_problem(ssh, etch_mcp_catalog.path_roots())
    assert not recorder.ran()


def test_a_project_folder_still_counts_as_a_root(monkeypatch, tmp_path, protected):
    project = tmp_path / "project"
    project.mkdir()
    monkeypatch.chdir(project)
    monkeypatch.setenv("ETCH_MCP_ROOTS", "")
    assert etch_mcp_catalog.cwd_root_problem(str(project)) is None
    assert etch_mcp_catalog.path_problem("a.json", etch_mcp_catalog.path_roots()) is None


def test_protected_files_lose_even_inside_the_roots(monkeypatch, tmp_path, protected):
    """server.json and approval-decision.key are refused through every MCP tool even when ETCH_MCP_ROOTS (or the
    allowedRoots) covers them; explicit ETCH_CONFIG / ETCH_SERVER_CONFIG files too."""
    monkeypatch.chdir(tmp_path)
    monkeypatch.setenv("ETCH_MCP_ROOTS", str(tmp_path))
    monkeypatch.setattr("etch_for_altium.etch_daily.local_allowed_roots", lambda: [str(tmp_path)])
    config = tmp_path / "cfg" / "etch-config.json"
    config.parent.mkdir()
    config.write_text("{}")
    (config.parent / "token").write_text("t")
    other = tmp_path / "srv" / "server.json"
    other.parent.mkdir()
    other.write_text("{}")
    monkeypatch.setenv("ETCH_CONFIG", str(config))
    monkeypatch.setenv("ETCH_SERVER_CONFIG", str(other))
    recorder = Recorder(monkeypatch, profile="all")
    secrets = [protected / "server.json", protected / "approval-decision.key", protected / "instances" / "b" / "x",
               config, config.parent / "token", other, other.parent / "approval-decision.key"]
    for secret in secrets:
        for tool, arguments in (
                ("etch_upload_artifact", {"source": str(secret), "native_path": "C:/Etch/x.json"}),
                ("etch_exec", {"name": "etch_upload_artifact", "params": {"source": str(secret), "native_path": "x"}}),
                ("etch_exec_read", {"name": "drift", "params": {"input": str(secret)}}),
                ("etch_exec_read", {"name": "islands", "params": {"snapshot": "ab12", "rules": str(secret)}}),
                ("etch_release", {"draft": str(secret), "output": "o.json"})):
            result = call(recorder.server, tool, arguments)
            assert result["isError"] and "protected folder" in json.dumps(result["value"]), (tool, secret)
    assert not recorder.ran()
    assert etch_mcp_catalog.path_problem(str(tmp_path / "cfg" / "notes.json"), etch_mcp_catalog.path_roots()) is None


# --------------------------------------------------------------------------- N6: rules path and leaky errors

def test_islands_rules_path_is_confined(monkeypatch, tmp_path):
    project = tmp_path / "project"
    project.mkdir()
    (tmp_path / "outside.json").write_text('{"api_token": "0123abcdef"}')
    monkeypatch.chdir(project)
    monkeypatch.setenv("ETCH_MCP_ROOTS", "")
    monkeypatch.setattr("etch_for_altium.etch_daily.local_allowed_roots", lambda: [])
    recorder = Recorder(monkeypatch, profile="all")
    for tool, arguments in (("etch_exec_read", {"name": "islands", "params": {"snapshot": "ab", "rules": "../outside.json"}}),
                            ("etch_exec_read", {"name": "pcb clearance", "params": {
                                "rules": "../outside.json", "target_nets": "A"}}),
                            ("etch_islands", {"snapshot": "ab", "rules_path": "../outside.json"})):
        result = call(recorder.server, tool, arguments)
        assert result["isError"] and "PATH_OUTSIDE_ROOTS" in json.dumps(result["value"]), tool
        assert "0123abcdef" not in json.dumps(result["value"]) and "api_token" not in json.dumps(result["value"])
    assert not recorder.ran()


def test_every_path_like_param_is_confined():
    """Lists every verb and tool param whose name or type suggests a file: each must be declared with a path role
    (roles are declared in etch_mcp_capabilities; authorize confines every local path role)."""
    hints = ("path", "file", "dir", "folder", "rules", "yaml", "book", "config", "manifest", "bundle")
    not_paths = {"verify_bundles": "a flag", "directive_ref": "free text quoting the user",
                 "maximum_files": "a file count (evidence budget)",
                 "backups": "clean --backups: a host path (the plugin's allowedRoots guard it), declared as its own "
                            "user step (clean)"}
    path_roles = {"input-path", "output-path", "design-doc", "path-or-value", "embedded-paths", "options"}
    missed = []
    for name in etch_mcp_catalog.VERBS:
        parser, _, _ = etch_mcp_catalog.verb_parser(name)
        declared = etch_mcp_catalog.caps.VERBS[name]["params"]
        for action in parser._actions:
            text = f"{action.dest} {action.metavar or ''}".lower()
            suggests = action.type is Path or any(hint in text for hint in hints)
            if suggests and action.dest in declared and action.dest not in not_paths \
                    and etch_mcp_catalog._role(declared[action.dest]) not in path_roles:
                missed.append(f"{name}: {action.dest}")
    for tool in mcp_server.PROFILES["all"]:
        declared = etch_mcp_catalog.caps.TOOLS[tool["name"]]["params"]
        for key in ((tool.get("inputSchema") or {}).get("properties") or {}):
            if any(hint in key.lower() for hint in hints) and not key.startswith("native_") and key not in not_paths \
                    and etch_mcp_catalog._role(declared[key]) not in path_roles:
                missed.append(f"{tool['name']}: {key}")
    assert not missed, missed


def test_rules_errors_do_not_quote_the_file(tmp_path):
    secret = tmp_path / "secret.yaml"
    for text in ('{"api_token": "0123abcdef"}', "api_token: 0123abcdef\n", "aws:key: bridge\n",
                 "api_token: [0123abcdef\n", '{"parts": {"api_token": "0123abcdef"}}'):
        secret.write_text(text)
        with pytest.raises(etch_islands.IslandsError) as raised:
            etch_islands.load_rules(secret)
        assert "0123abcdef" not in str(raised.value) and "api_token" not in str(raised.value), text
        assert "aws" not in str(raised.value).replace(str(secret), "")
    secret.write_text("U1: connector\nlib:RES*: bridge\n")
    assert etch_islands.load_rules(secret) == [("U1", "connector"), ("lib:RES*", "bridge")]


# --------------------------------------------------------------------------- follow-up: etch mcp install --root

def _desktop(tmp_path, monkeypatch):
    monkeypatch.setenv("APPDATA", str(tmp_path / "appdata"))
    monkeypatch.setenv("XDG_CONFIG_HOME", str(tmp_path / "xdg"))
    monkeypatch.setattr("etch_for_altium.etch_daily.local_allowed_roots", lambda: [])
    path = tmp_path / "desktop.json"
    return path


def _entry_roots(path):
    return json.loads(path.read_text())["mcpServers"]["etch"]["env"]["ETCH_MCP_ROOTS"].split(os.pathsep)


def test_mcp_install_writes_and_merges_roots(monkeypatch, tmp_path, capsys):
    from etch_for_altium import etch_cli
    path = _desktop(tmp_path, monkeypatch)
    one, two = tmp_path / "one", tmp_path / "two"
    one.mkdir()
    two.mkdir()
    monkeypatch.chdir(tmp_path / "one")
    base = ["mcp", "install", "--client", "claude-desktop", "--path", str(path), "--yes", "--no-skills"]
    assert etch_cli.main([*base, "--root", str(two)]) == 0
    assert _entry_roots(path) == [os.path.realpath(two)]
    assert etch_cli.main([*base, "--root", str(one), "--root", str(two)]) == 0     # merged, no duplicate
    assert _entry_roots(path) == [os.path.realpath(two), os.path.realpath(one)]
    assert etch_cli.main(base) == 0                                                   # default: cwd, already there
    assert _entry_roots(path) == [os.path.realpath(two), os.path.realpath(one)]
    assert etch_cli.main([*base, "--root", str(Path.home())]) == 2                    # home is never a root
    capsys.readouterr()


def test_mcp_install_defaults_to_an_acceptable_cwd_and_explains_otherwise(monkeypatch, tmp_path, capsys):
    from etch_for_altium import etch_cli
    path = _desktop(tmp_path, monkeypatch)
    project = tmp_path / "project"
    project.mkdir()
    monkeypatch.chdir(project)
    base = ["mcp", "install", "--client", "claude-desktop", "--path", str(path), "--yes", "--no-skills"]
    assert etch_cli.main(base) == 0
    assert _entry_roots(path) == [os.path.realpath(project)]
    other = tmp_path / "other.json"
    monkeypatch.chdir(Path.home())
    capsys.readouterr()
    assert etch_cli.main(["mcp", "install", "--client", "claude-desktop", "--path", str(other), "--yes",
                          "--no-skills"]) == 0
    entry = json.loads(other.read_text())["mcpServers"]["etch"]
    assert "ETCH_MCP_ROOTS" not in entry.get("env", {})
    out = capsys.readouterr().out
    assert sum("--root" in line and "no MCP root written" in line for line in out.splitlines()) == 1


def test_refused_paths_name_the_fix(monkeypatch, tmp_path):
    project = tmp_path / "project"
    project.mkdir()
    monkeypatch.chdir(project)
    monkeypatch.setenv("ETCH_MCP_ROOTS", "")
    monkeypatch.setattr("etch_for_altium.etch_daily.local_allowed_roots", lambda: [])
    with pytest.raises(etch_mcp_catalog.PolicyRefusal, match=r"etch mcp install --root <dir>.*ETCH_MCP_ROOTS"):
        etch_mcp_catalog.confine_paths({"path": str(tmp_path / "elsewhere.json")})


def test_doctor_row_lists_the_mcp_roots(monkeypatch, tmp_path):
    from etch_for_altium import etch_mcp_config
    project = tmp_path / "project"
    project.mkdir()
    monkeypatch.chdir(project)
    monkeypatch.setenv("ETCH_MCP_ROOTS", "")
    monkeypatch.setattr("etch_for_altium.etch_daily.local_allowed_roots", lambda: [])
    monkeypatch.setattr(etch_mcp_config, "desktop_config_path", lambda env=None: tmp_path / "none.json")
    status, name, detail, hint = etch_mcp_config.roots_check()
    assert (status, name) == ("ok", "mcp roots") and os.path.realpath(project) in detail
    assert "Claude Desktop entry: none" in detail and "--root" in hint
