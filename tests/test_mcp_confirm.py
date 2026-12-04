"""S8-R3 confirm-pass fixes, MCP side: nested actions (bulk.execute, change_set.*) get the full guard on every route
(finding 1), design files are never written through other keys (finding 4), path confinement bypasses (finding 6),
parser errors do not echo content (finding 7), unpromoted actions are refused, and the access decision:
full agent access by default, the person-only list only in restricted mode. Each test is the confirm pass's attack."""

import json
import os
from pathlib import Path

import pytest

from etch_for_altium import etch_mcp_catalog, etch_mcp_config, library_release, sync_result
from test_mcp_server import Recorder, call


def _code(result):
    value = result["value"]
    error = value.get("error") if isinstance(value, dict) else None
    return error.get("code") if isinstance(error, dict) else None


@pytest.fixture
def cwd_root_only(monkeypatch):
    """The project folder (cwd) is the only root: no plugin allowedRoots, no ETCH_MCP_ROOTS."""
    monkeypatch.setattr("etch_for_altium.etch_daily.local_allowed_roots", lambda: [])
    monkeypatch.setenv("ETCH_MCP_ROOTS", "")


def _bulk(*operations):
    return {"operations": [{"action": action, "params": params} for action, params in operations]}


CONVERGE = {"path": "C:/Etch/work/a.PcbLib", "desired_bundle_path": "C:/Etch/work/d.json",
            "approve_electrical_risks": True}
PERSON_ONLY = [("library.converge", CONVERGE), ("plan.approve", {"plan_path": "C:/Etch/work/p.json"}),
               ("plan.reject", {"plan_path": "C:/Etch/work/p.json"}), ("work.remove", {"paths": ["C:/Etch/work/s"]}),
               ("project.convergence.apply", {"request_path": "C:/Etch/work/r.json"}),
               ("library.release.publish", {}), ("library.model_transform.apply", {})]


def _routes(profile, action, params, job):
    """Every MCP route that submits a native action: exec, raw tools via exec, replay, and (all profile) direct."""
    routes = [("etch_exec", {"name": action, "params": params}),
              ("etch_exec", {"name": "etch_submit", "params": {"action": action, "params": params}}),
              ("etch_exec", {"name": "etch_replay", "params": {"job_id": job, "idempotency_key": "k"}})]
    if profile == "all":
        routes += [("etch_submit", {"action": action, "params": params}),
                   ("etch_call", {"action": action, "params": params}),
                   ("etch_replay", {"job_id": job, "idempotency_key": "k"})]
    return routes


# --------------------------------------------------------------------------- finding 1: nested actions

@pytest.mark.usefixtures("restricted_mcp")
@pytest.mark.parametrize("profile", ["hybrid", "all"])
@pytest.mark.parametrize("action,params", PERSON_ONLY)
def test_restricted_refuses_person_only_steps_nested_in_bulk_and_change_sets_on_every_route(monkeypatch, profile,
                                                                                             action, params):
    for carrier, wrapped in (("bulk.execute", _bulk((action, params))),
                             ("change_set.apply", {"expected_plan_hash": "h", "change_set": {
                                 "operations": [{"id": "o", "action": action, "params": params}]}})):
        recorder = Recorder(monkeypatch, profile=profile)
        recorder.raw.get_job.return_value = {"id": "j", "action": carrier, "params": wrapped}
        for tool, arguments in _routes(profile, carrier, wrapped, "j"):
            result = call(recorder.server, tool, arguments)
            assert result.get("isError") and "USER_STEP" in json.dumps(result["value"]), (tool, carrier, action)
        assert not recorder.ran(), (carrier, action)


@pytest.mark.parametrize("profile", ["hybrid", "all"])
@pytest.mark.parametrize("action,params", PERSON_ONLY)
def test_full_access_runs_person_only_steps_top_level_and_nested_on_every_route(monkeypatch, profile, action, params):
    for target, wrapped in ((action, params), ("bulk.execute", _bulk((action, params)))):
        for tool, arguments in _routes(profile, target, wrapped, "j"):
            recorder = Recorder(monkeypatch, profile=profile)
            recorder.raw.get_job.return_value = {"id": "j", "action": target, "params": wrapped}
            result = call(recorder.server, tool, arguments)
            assert not result.get("isError"), (tool, target, action, result["value"])
            assert recorder.ran(), (tool, target, action)


@pytest.mark.parametrize("profile", ["hybrid", "all"])
def test_full_access_runs_the_person_only_raw_tools_and_daily_converge_without_forced_risk_stop(monkeypatch, profile,
                                                                                                 tmp_path):
    monkeypatch.chdir(tmp_path)
    recorder = Recorder(monkeypatch, profile=profile)
    result = call(recorder.server, "etch_exec", {"name": "apply", "params": {
        "path": "lib.PcbLib", "desired": "d.json", "options": json.dumps({"approve_electrical_risks": True})}})
    assert not result.get("isError") and "--require-risk-approval" not in recorder.runs[0][1]
    for name, arguments in (("etch_approve", {"plan_path": "C:/Etch/p.json"}), ("etch_clean", {"yes": True, "force": True}),
                            ("etch_converge", {"path": "lib.PcbLib", "desired_bundle_path": "d.json"})):
        recorder = Recorder(monkeypatch, profile=profile)
        result = call(recorder.server, "etch_exec", {"name": name, "params": arguments})
        assert _code(result) != "USER_STEP", (name, result["value"])
    assert "human_only" not in etch_mcp_catalog.describe("release approve", [])


@pytest.mark.parametrize("restricted", [False, True])
def test_both_modes_refuse_nested_test_host_unpromoted_unknown_and_design_writes(monkeypatch, restricted):
    if restricted:
        monkeypatch.setenv("ETCH_MCP_ACCESS", "restricted")
    bad = [("test.host.fault", {}), ("variant.apply", {"expected_sha256": "x"}), ("no.such.action", {}),
           ("library.initialize", {"path": "C:/Etch/w/a.PcbLib", "template_path": "C:/Etch/t.PcbLib", "overwrite": True}),
           ("library.state.apply", {"path": "C:/Etch/w/a.PcbLib", "plan_path": "C:/Etch/w/Main.PcbDoc"}),
           ("library.inspect", {"path": "C:/Etch/w/a.PcbLib", "fault_before_member": "m"}),
           ("bulk.execute", _bulk(("library.inspect", {"artifact_path": "C:/Etch/w/Main.SchDoc"})))]
    for action, params in bad:
        for wrapped in (_bulk((action, params)), _bulk(("library.inspect", {"artifact_path": "C:/Etch/w/i.json"}),
                                                       (action, params))):
            recorder = Recorder(monkeypatch, profile="all")
            for tool, arguments in (("etch_exec", {"name": "bulk.execute", "params": wrapped}),
                                    ("etch_call", {"action": "bulk.execute", "params": wrapped}),
                                    ("etch_submit", {"action": "bulk.execute", "params": wrapped})):
                result = call(recorder.server, tool, arguments)
                assert result.get("isError"), (tool, action)
            assert not recorder.ran(), action
    recorder = Recorder(monkeypatch, profile="all")
    assert call(recorder.server, "etch_exec", {"name": "bulk.execute", "params": {"operations": "x"}}).get("isError")
    assert call(recorder.server, "etch_exec", {"name": "bulk.execute", "params": {"operations": ["library.inspect"]}}
                ).get("isError")
    assert not recorder.ran()


@pytest.mark.parametrize("restricted", [False, True])
def test_a_harmless_nested_inspect_still_runs_on_every_route(monkeypatch, restricted):
    if restricted:
        monkeypatch.setenv("ETCH_MCP_ACCESS", "restricted")
    wrapped = _bulk(("library.inspect", {"path": "C:/Etch/w/a.PcbLib", "artifact_path": "C:/Etch/w/i.json"}))
    for tool, arguments in _routes("all", "bulk.execute", wrapped, "j"):
        recorder = Recorder(monkeypatch, profile="all")
        recorder.raw.get_job.return_value = {"id": "j", "action": "bulk.execute", "params": wrapped}
        result = call(recorder.server, tool, arguments)
        assert not result.get("isError") and recorder.ran(), (tool, result["value"])


def test_unpromoted_actions_are_refused_top_level_in_both_modes(monkeypatch):
    for mode in ("full", "restricted"):
        monkeypatch.setenv("ETCH_MCP_ACCESS", mode)
        recorder = Recorder(monkeypatch, profile="all")
        for tool, arguments in (("etch_exec", {"name": "variant.apply", "params": {"expected_sha256": "x"}}),
                                ("etch_call", {"action": "variant.apply", "params": {"expected_sha256": "x"}}),
                                ("etch_exec", {"name": "draftsman.initialize", "params": {}})):
            result = call(recorder.server, tool, arguments)
            assert result.get("isError") and "NOT_PROMOTED" in json.dumps(result["value"]), (mode, tool)
        assert not recorder.ran()


# --------------------------------------------------------------------------- finding 4: design files via other keys

def test_mutating_actions_treat_every_unlisted_path_param_as_an_output(monkeypatch):
    for key in ("plan_path", "state_path", "summary_path", "snapshot_path", "pdf_path", "publication_registry_path",
                "something_new_dir"):
        # S8-R5: a key the action does not declare is refused before the path rules (UNDECLARED, fail closed).
        with pytest.raises(etch_mcp_catalog.PolicyRefusal) as caught:
            etch_mcp_catalog.guard_action("library.state.apply", {"path": "C:/w/a.PcbLib", key: "C:/w/Main.PcbDoc"})
        assert caught.value.code in ("DESIGN_FILE", "UNDECLARED"), key
    # Inputs that name the design document a mutating action works on stay allowed.
    etch_mcp_catalog.guard_action("project.parameters.apply", {"project_path": "C:/w/p.PrjPcb"})
    etch_mcp_catalog.guard_action("library.initialize", {"path": "C:/w/new.PcbLib", "template_path": "C:/t/t.PcbLib"})
    with pytest.raises(etch_mcp_catalog.PolicyRefusal, match="overwrite"):
        etch_mcp_catalog.guard_action("pcb.initialize", {"output_path": "C:/w/a.json", "overwrite": True})


def _bundle(tmp_path, asset_name):
    (tmp_path / asset_name).write_bytes(b"x")
    (tmp_path / "b.json").write_text(json.dumps({"assets": [{"path": asset_name}]}))
    return {"bundle": str(tmp_path / "b.json"), "native_bundle_path": "C:/Etch/tmp/b.json",
            "native_asset_directory": "C:/Etch/work/p"}


@pytest.mark.parametrize("profile", ["hybrid", "all"])
def test_stage_library_bundle_refuses_design_assets_always_and_overwrite_when_restricted(monkeypatch, tmp_path, profile):
    monkeypatch.chdir(tmp_path)
    recorder = Recorder(monkeypatch, profile=profile)
    arguments = _bundle(tmp_path, "Main.PcbDoc")
    result = call(recorder.server, "etch_exec", {"name": "etch_stage_library_bundle", "params": arguments})
    assert result.get("isError") and "DESIGN_FILE" in json.dumps(result["value"])
    assert not recorder.ran()
    good = {**_bundle(tmp_path, "body.step"), "overwrite": True}
    monkeypatch.setenv("ETCH_MCP_ACCESS", "restricted")
    result = call(recorder.server, "etch_exec", {"name": "etch_stage_library_bundle", "params": good})
    assert _code(result) == "USER_STEP" and not recorder.ran()


def test_board_pull_never_writes_its_setup_json_over_a_design_file(monkeypatch, tmp_path):
    monkeypatch.chdir(tmp_path)
    for profile, tool, arguments in (
            ("hybrid", "etch_exec", {"name": "board pull", "params": {"project": "p.PrjPcb", "file": "Target.PcbDoc"}}),
            ("all", "etch_board", {"mode": "pull", "project": "p.PrjPcb", "file": "Target.PcbDoc"})):
        recorder = Recorder(monkeypatch, profile=profile)
        result = call(recorder.server, tool, arguments)
        assert result.get("isError") and "DESIGN_FILE" in json.dumps(result["value"]), tool
        assert not recorder.ran()


# --------------------------------------------------------------------------- finding 6: confinement bypasses

def test_mixed_slash_unc_and_windows_trailing_dots_are_refused(monkeypatch, tmp_path):
    home = str(Path.home())
    assert "UNC" in etch_mcp_catalog.path_problem("\\/attacker\\share\\x", [str(tmp_path)])
    assert "UNC" in etch_mcp_catalog.path_problem("/\\attacker\\share", [str(tmp_path)])
    assert "protected" in etch_mcp_catalog.path_problem(f"{home}/.ssh /id_rsa", [home])
    assert "protected" in etch_mcp_catalog.path_problem(f"{home}/.ssh../id_rsa", [home])
    project = tmp_path / "proj"
    project.mkdir()
    # POSIX keeps "proj " as its own name: the as-given path must be inside the roots too.
    assert "outside" in etch_mcp_catalog.path_problem(str(tmp_path / "proj ") + "/x", [os.path.realpath(project)])
    assert etch_mcp_catalog.path_problem(str(project / "x.json"), [os.path.realpath(project)]) is None


@pytest.mark.usefixtures("cwd_root_only")
def test_board_options_and_options_file_paths_are_confined(monkeypatch, tmp_path):
    project = tmp_path / "proj"
    project.mkdir()
    monkeypatch.chdir(project)
    outside = str(tmp_path / "elsewhere" / "x.json")
    recorder = Recorder(monkeypatch, profile="all")
    attacks = [("etch_project_complete", {"board": outside}),
               ("etch_exec", {"name": "release plan", "params": {"path": "a.PcbLib", "desired": "d.json",
                                                         "options": json.dumps({"observed_bundle_path": outside})}})]
    (project / "opts.json").write_text(json.dumps({"observed_bundle_path": outside}))
    attacks.append(("etch_exec", {"name": "release plan", "params": {"path": "a.PcbLib", "desired": "d.json",
                                                             "options_file": "opts.json"}}))
    for tool, arguments in attacks:
        result = call(recorder.server, tool, arguments)
        assert result.get("isError") and "PATH_OUTSIDE_ROOTS" in json.dumps(result["value"]), tool
    assert not recorder.ran()


@pytest.mark.usefixtures("cwd_root_only")
def test_paths_inside_board_json_draft_and_ibis_registry_are_confined(monkeypatch, tmp_path):
    project = tmp_path / "proj"
    project.mkdir()
    monkeypatch.chdir(project)
    outside = str(tmp_path / "secret.OutJob.txt")
    (project / "board.json").write_text(json.dumps({"project": "p.PrjPcb", "outjob": {"file": "F.OutJob",
                                                                                      "template": outside}}))
    (project / "draft.json").write_text(json.dumps({"libraries": [{"desired_bundle_path": outside}]}))
    (project / "ibis.json").write_text(json.dumps({"models": [{"id": "m", "path": "../secret.ibs"}]}))
    recorder = Recorder(monkeypatch, profile="all")
    for tool, arguments in (("etch_project_complete", {"board": "board.json"}),
                            ("etch_release", {"draft": "draft.json", "output": "m.json"}),
                            ("etch_exec", {"name": "release batch compile", "params": {"draft": "draft.json", "output": "m.json"}}),
                            ("etch_si_pi_manifest", {"carrier_receipt_path": "c.json", "pcb_bundle_path": "b.json",
                                                     "selection_path": "s.json", "ibis_registry_path": "ibis.json",
                                                     "output_path": "o.json"})):
        result = call(recorder.server, tool, arguments)
        assert result.get("isError") and "PATH_OUTSIDE_ROOTS" in json.dumps(result["value"]), tool
    assert not recorder.ran()


# --------------------------------------------------------------------------- access mode setting

def test_access_mode_reads_the_config_and_the_env_only_tightens(monkeypatch, tmp_path):
    config = tmp_path / "config.json"
    env = {"ETCH_CONFIG": str(config)}
    read = etch_mcp_catalog.read_config_access
    assert read(env) == "full"                                  # no config: full (the default)
    for text, expected in ((json.dumps({"mcp_access": "restricted"}), "restricted"), (json.dumps({}), "full"),
                           (json.dumps({"mcp_access": "bogus"}), "restricted"), ("{not json", "restricted")):
        config.write_text(text)
        assert read(env) == expected, text
    monkeypatch.setattr(etch_mcp_catalog, "_config_access", read)
    config.write_text(json.dumps({"mcp_access": "restricted"}))
    assert etch_mcp_catalog.access_mode({**env, "ETCH_MCP_ACCESS": "full"}) == "restricted"
    config.write_text(json.dumps({"mcp_access": "full"}))
    assert etch_mcp_catalog.access_mode({**env, "ETCH_MCP_ACCESS": "restricted"}) == "restricted"
    assert etch_mcp_catalog.access_mode({**env, "ETCH_MCP_ACCESS": "anything"}) == "restricted"
    assert etch_mcp_catalog.access_mode(env) == "full"


def test_etch_mcp_access_writes_the_config_and_install_restricted_writes_the_env(monkeypatch, tmp_path):
    config = tmp_path / "cfg" / "config.json"
    config.parent.mkdir()
    config.write_text(json.dumps({"url": "https://host"}))
    monkeypatch.setenv("ETCH_CONFIG", str(config))
    monkeypatch.setattr(etch_mcp_catalog, "_config_access", etch_mcp_catalog.read_config_access)
    value = etch_mcp_config.set_access("restricted", log=lambda _line: None)
    assert value["mcp_access"] == "restricted"
    assert json.loads(config.read_text()) == {"url": "https://host", "mcp_access": "restricted"}
    assert etch_mcp_config.access_check()[2].startswith("restricted")
    with pytest.raises(ValueError):
        etch_mcp_config.set_access("open", log=lambda _line: None)
    entry = etch_mcp_config.server_entry(env={}, restricted=True, src=tmp_path)
    assert entry["env"]["ETCH_MCP_ACCESS"] == "restricted"
    assert "ETCH_MCP_ACCESS" not in (etch_mcp_config.server_entry(env={}, src=tmp_path).get("env") or {})
    # The config folder is protected: no MCP path may reach it.
    assert "protected" in (etch_mcp_catalog.path_problem(str(config), [str(tmp_path)]) or "")


# --------------------------------------------------------------------------- finding 7: errors without content

def test_parser_errors_name_no_key_or_value():
    with pytest.raises(ValueError) as error:
        library_release.compile_manifest({"release_id": "r", "SECRETKEY": 1})
    assert "SECRETKEY" not in str(error.value)
    with pytest.raises(ValueError) as error:
        sync_result._only({"SECRETKEY": 1}, {"a"}, "sync")
    assert "SECRETKEY" not in str(error.value)
