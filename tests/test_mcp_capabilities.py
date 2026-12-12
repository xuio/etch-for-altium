"""The MCP guard is a capability model. Every native action, client verb and MCP tool declares an effect, a
role per param and its restricted user step (etch_mcp_capabilities); authorize() is the only guard. These tests
fail when a name or a param has no declaration, and pin the three access modes over the whole catalogue."""

import json
import os
from pathlib import Path

import pytest

from etch_for_altium import etch_actions, etch_mcp_catalog, etch_mcp_config, mcp_server
from etch_for_altium import etch_mcp_capabilities as caps
from etch_for_altium.etch_mcp_catalog import Allowed, Call, Refusal, authorize
from test_mcp_server import Recorder, call

ROOT = Path(__file__).parents[1]
#: Today's person-only list (restricted mode), exactly as HUMAN_ONLY held it before the capability model.
PERSON_ONLY = {"system.script.apply", "model apply", "reuse apply", "reuse pcb-apply", "device-sheet apply", "library.model_transform.apply", "release approve", "plan.approve", "etch_approve", "release reject",
               "plan.reject", "etch_reject", "convergence apply", "project.convergence.apply",
               "etch_convergence_apply", "release batch apply", "library.release.publish", "etch_apply_release",
               "library.converge", "etch_converge", "work.remove", "work.backups.run",
               # Sealed approvals are person-only in restricted mode too
               "system.upgrade_gate.accept_canary", "schematic.sheet_book.accept",
               # A manual Altium qualification approves writes on the user's word
               "upgrade qualify",
               # Host-changing actions run only where the owner turned them on (server.json ownerApprovedActions)
               "system.fault_canary", "system.upgrade_gate.run", "altium.settings.apply",
               # Wrappers that always run a person-only action inherit its step
               "sheets keep", "project complete", "etch_project_complete", "upgrade check",
               # Selftest runs a no-op library.converge on its fixture library
               "selftest", "etch_selftest",
               # Starting, stopping or clearing the plugin profiler (reading it is etch_profile)
               "etch_profile_control"}


def _all_tools():
    seen = {}
    for tool in mcp_server.PROFILES["all"] + mcp_server.HYBRID_TOOLS + mcp_server.META_TOOLS + mcp_server.CODE_TOOLS:
        seen.setdefault(tool["name"], set()).update((tool.get("inputSchema") or {}).get("properties") or {})
    return seen


def _check_decl(where, decl):
    assert decl["effect"] in caps.EFFECTS, f"{where}: effect {decl['effect']!r}; valid: {caps.EFFECTS}"
    for key, spec in decl["params"].items():
        role = etch_mcp_catalog._role(spec)
        assert role in caps.ROLES, f"{where}.{key}: role {role!r}; valid roles: {sorted(caps.ROLES)}"
        if role == "embedded-paths":
            assert spec["pointers"] and all(pointer[0].startswith("/") for pointer in spec["pointers"]), (where, key)
    if decl.get("restricted"):
        assert decl["restricted"] in etch_mcp_catalog.STEPS, where
    if decl.get("artifact"):
        assert decl["effect"] == "write-artifact" and decl["params"][decl["artifact"]] == "output-path", where


# --------------------------------------------------------------------------- completeness

def test_every_action_verb_and_tool_and_every_param_has_a_declaration():
    hints = json.loads((ROOT / "generated/action-params.json").read_text())["actions"]
    catalogue = {row["action"]: row for row in etch_actions.catalogue()}
    _FIX_A = ("edit ACTIONS in src/etch_for_altium/etch_mcp_capabilities.py (effect from EFFECTS, one role per "
              "param from ROLES), then run scripts/generate_api_surface.py")
    assert set(caps.ACTIONS) == set(catalogue), f"actions without a declaration or stale: " \
        f"{sorted(set(caps.ACTIONS) ^ set(catalogue))}; {_FIX_A}"
    for name, decl in caps.ACTIONS.items():
        _check_decl(name, decl)
        assert set(decl["params"]) == set((hints[name].get("params") or {})), \
            f"{name}: params differ from generated/action-params.json " \
            f"{sorted(set(decl['params']) ^ set(hints[name].get('params') or {}))}; {_FIX_A}"
        row = catalogue[name]      # generated/actions.json carries the declaration (plugin, docs, runtime)
        assert (row["effect"], row["params"], row.get("restricted")) == \
            (decl["effect"], decl["params"], decl.get("restricted")), \
            f"{name}: generated/actions.json is stale; run scripts/generate_api_surface.py"
    for name, decl in caps.VERBS.items():
        _check_decl(name, decl)
        dests = {action.dest for action in etch_mcp_catalog._arguments(name)[0]}
        assert set(decl["params"]) == dests, f"verb {name}: params differ from the etch parser " \
            f"{sorted(set(decl['params']) ^ dests)}; edit VERBS in etch_mcp_capabilities.py (roles: ROLES)"
    tools = _all_tools()
    assert set(caps.TOOLS) == set(tools), f"tools differ: {sorted(set(caps.TOOLS) ^ set(tools))}; edit TOOLS in " \
        "etch_mcp_capabilities.py to match the tool lists in mcp_server.py"
    for name, keys in tools.items():
        _check_decl(name, caps.TOOLS[name])
        assert set(caps.TOOLS[name]["params"]) == keys, f"tool {name}: params differ from its inputSchema " \
            f"{sorted(set(caps.TOOLS[name]['params']) ^ keys)}; edit TOOLS in etch_mcp_capabilities.py (roles: ROLES)"


def test_an_undeclared_action_tool_or_param_is_refused_in_every_mode(monkeypatch):
    for mode in etch_mcp_catalog.ACCESS_MODES:
        for call_ in (Call("action", "no.such.action", {}), Call("tool", "etch_new_tool", {}),
                      Call("verb", "no-such-verb", {}), Call("action", "pcb.query", {"new_key": 1}),
                      Call("tool", "etch_find", {"document": "a.PcbDoc", "expression": "x", "new_key": 1}),
                      Call("action", "pcb.query", {"limit": 1, "options": {"x": 1}})):
            decision = authorize(call_, mode)
            assert isinstance(decision, Refusal) and decision.code == "UNDECLARED", (mode, call_)
    # A tool's options are walked by role: an option key no declaration knows is refused too.
    decision = authorize(Call("tool", "etch_plan", {"path": "a.PcbLib", "desired_bundle_path": "d.json",
                                                    "options": {"made_up": 1}}), "full")
    assert isinstance(decision, Refusal) and decision.code == "UNDECLARED"


def test_the_generator_refuses_an_action_without_a_declaration(monkeypatch):
    import importlib.util
    spec = importlib.util.spec_from_file_location("generate_api_surface", ROOT / "scripts/generate_api_surface.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    declared = dict(module.capabilities())
    declared.pop("pcb.query")
    monkeypatch.setattr(module, "capabilities", lambda: declared)
    with pytest.raises(ValueError, match="pcb.query has no capability declaration"):
        module.actions(ROOT / "native/managed-plugin/src/Etch.Plugin/CapabilityCatalog.cs")


# --------------------------------------------------------------------------- the three modes over the catalogue

def _names():
    yield from (("action", name) for name in caps.ACTIONS)
    yield from (("verb", name) for name in caps.VERBS)
    yield from (("tool", name) for name in caps.TOOLS)


def test_read_only_refuses_every_non_read_name_and_restricted_exactly_the_person_only_list(monkeypatch, tmp_path):
    monkeypatch.setattr(etch_mcp_catalog, "artifact_root", lambda: str(tmp_path))
    refused_restricted = set()
    for kind, name in _names():
        decl = etch_mcp_catalog.declaration(kind, name)
        read_only = authorize(Call(kind, name, {}), "read-only")
        native_writer = kind == "action" and decl["effect"] == "write-artifact"   # writes on the host
        reaches_writer = bool(decl.get("reaches")) and isinstance(read_only, Refusal) and \
            "which writes on the Altium host" in read_only.message           # runs a host writer
        forwarded = etch_mcp_catalog.declaration("action", str(decl["forwards"])) if decl.get("forwards") else None
        forward_writer = forwarded is not None and forwarded["effect"] != "read"   # forwards a host writer
        if decl["effect"] in ("read", "write-artifact") and not native_writer and not reaches_writer \
                and not forward_writer:
            assert not (isinstance(read_only, Refusal) and read_only.code == "READ_ONLY"), (kind, name)
        else:   # maturity is checked first: an unpromoted write says NOT_PROMOTED
            expected = "NOT_PROMOTED" if not str(decl.get("maturity", "available")).startswith("available") \
                else "READ_ONLY"
            assert isinstance(read_only, Refusal) and read_only.code == expected, (kind, name)
        restricted = authorize(Call(kind, name, {}), "restricted")
        if isinstance(restricted, Refusal) and restricted.code == "USER_STEP":
            refused_restricted.add(name)
        full = authorize(Call(kind, name, {}), "full")
        assert not (isinstance(full, Refusal) and full.code in ("USER_STEP", "READ_ONLY")), (kind, name)
    # `settings set` is a user step unless dry_run (a conditional reach of altium.settings.apply), so it is refused with
    # empty params but is not person-only.
    assert refused_restricted - {"settings set"} == PERSON_ONLY == set(etch_mcp_catalog.HUMAN_ONLY)
    # Conditional user steps: the restricted-flag params.
    for kind, name, flag in (("tool", "etch_upload_artifact", "overwrite"), ("tool", "etch_clean", "force"),
                             ("verb", "clean", "force"), ("tool", "etch_stage_library_bundle", "overwrite")):
        decision = authorize(Call(kind, name, {flag: True}), "restricted")
        assert isinstance(decision, Refusal) and decision.code == "USER_STEP", name


def test_effect_counts_and_old_mutating_flag_differences_are_the_reviewed_ones():
    differ = {name for name, row in ((row["action"], row) for row in etch_actions.catalogue())
              if (row["effect"] == "read") == row["mutating"]}
    assert differ == {"plan.approve", "plan.reject", "system.upgrade_gate.accept_canary", "system.upgrade_gate.run",
                      "design.show", "workspace.open_project", "workspace.close_document", "workspace.close_documents",
                      "workspace.project_group.import", "workspace.show_document", "system.worker.reload", "system.fault_canary",
                      # They write a report, bundle or captures on the host by default
                      "schematic.refresh", "schematic.project.refresh", "schematic.check", "pcb.drc",
                      "library.report",
                      # They refresh <lib>.assets\.provider-cache beside the library
                      "library.state.plan", "library.state.review"}
    # pcb.eco.preview/describe are read again (default report in etch's work root, not the config root)


# --------------------------------------------------------------------------- mode setting

def test_the_env_only_tightens_and_read_only_is_the_strictest(monkeypatch):
    for config, env, expected in (("full", "", "full"), ("full", "read-only", "read-only"),
                                  ("restricted", "read-only", "read-only"), ("read-only", "full", "read-only"),
                                  ("read-only", "restricted", "read-only"), ("restricted", "full", "restricted"),
                                  ("full", "bogus", "restricted"), ("read-only", "", "read-only")):
        monkeypatch.setattr(etch_mcp_catalog, "_config_access", lambda env=None, value=config: value)
        assert etch_mcp_catalog.access_mode({"ETCH_MCP_ACCESS": env}) == expected, (config, env)


def test_mcp_access_read_only_install_flag_and_doctor_row(monkeypatch, tmp_path):
    config = tmp_path / "cfg" / "config.json"
    config.parent.mkdir()
    config.write_text(json.dumps({"url": "https://host"}))
    monkeypatch.setenv("ETCH_CONFIG", str(config))
    monkeypatch.setattr(etch_mcp_catalog, "_config_access", etch_mcp_catalog.read_config_access)
    assert etch_mcp_config.set_access("read-only", log=lambda _line: None)["mcp_access"] == "read-only"
    assert json.loads(config.read_text())["mcp_access"] == "read-only"
    status, name, detail, _hint = etch_mcp_config.access_check()
    assert name == "mcp access" and detail.startswith("read-only") and "artifacts:" in detail
    entry = etch_mcp_config.server_entry(env={}, read_only=True, restricted=True, src=tmp_path)
    assert entry["env"]["ETCH_MCP_ACCESS"] == "read-only"
    from etch_for_altium.etch_cli import build_parser
    args = build_parser().parse_args(["mcp", "config", "--read-only", "--json"])
    assert args.read_only is True
    assert build_parser().parse_args(["mcp", "access", "read-only"]).mode == "read-only"


# --------------------------------------------------------------------------- read-only behaviour on the server

@pytest.fixture
def read_only(monkeypatch, tmp_path):
    monkeypatch.setenv("ETCH_MCP_ACCESS", "read-only")
    artifacts = tmp_path / "artifacts"
    monkeypatch.setattr(etch_mcp_catalog, "artifact_root", lambda: os.path.realpath(artifacts))
    project = tmp_path / "project"
    project.mkdir()
    monkeypatch.chdir(project)
    monkeypatch.setattr("etch_for_altium.etch_daily.local_allowed_roots", lambda: [])
    monkeypatch.setenv("ETCH_MCP_ROOTS", "")
    return artifacts


def _code(result):
    value = result["value"]
    error = value.get("error") if isinstance(value, dict) else None
    return error.get("code") if isinstance(error, dict) else None


@pytest.mark.parametrize("profile", ["hybrid", "all"])
def test_read_only_hides_write_tools_and_refuses_them(monkeypatch, read_only, profile):
    recorder = Recorder(monkeypatch, profile=profile)
    listed = {tool["name"] for tool in recorder.server.handle(
        {"jsonrpc": "2.0", "id": 1, "method": "tools/list"})["result"]["tools"]}
    assert listed and all(caps.TOOLS[name]["effect"] in ("read", "write-artifact") for name in listed)
    assert "etch_exec" not in listed and "etch_apply" not in listed and "etch_exec_read" in listed
    for tool, arguments in (("etch_apply", {"library": "a.PcbLib", "desired": "d.json"}),
                            ("etch_exec", {"name": "islands", "params": {}})):
        result = call(recorder.server, tool, arguments)
        assert _code(result) == "READ_ONLY", tool
    if profile == "all":
        for tool, arguments in (("etch_upload_artifact", {"source": "x.json", "native_path": "C:/Etch/x.json"}),
                                ("etch_approve", {"plan_path": "p.json"}), ("etch_clean", {"yes": True})):
            assert _code(call(recorder.server, tool, arguments)) == "READ_ONLY", tool
    assert not recorder.ran()


def test_read_only_refuses_nested_writes_and_outputs_outside_the_artifact_folder(monkeypatch, read_only):
    recorder = Recorder(monkeypatch, profile="all")
    nested = {"change_set": {"operations": [{"action": "library.apply", "params": {}}]}}
    for tool, arguments in (("etch_exec_read", {"name": "change_set.plan", "params": nested}),
                            ("etch_exec_read", {"name": "library.inspect", "params": {"path": "C:/w/a.PcbLib",
                                                                                      "artifact_path": "C:/w/i.json"}}),
                            ("etch_exec_read", {"name": "status", "params": {"output": "o.json"}}),
                            ("etch_status", {"input_path": "r.json", "output_path": "o.json"}),
                            ("etch_exec_read", {"name": "snapshot", "params": {"prune": True}})):
        result = call(recorder.server, tool, arguments)
        assert result.get("isError"), (tool, arguments)
    assert "READ_ONLY" in json.dumps(call(recorder.server, "etch_exec_read",
                                          {"name": "change_set.plan", "params": nested})["value"])
    assert not any(kind == "cli" for kind, _ in recorder.runs)


def test_read_only_renders_into_the_artifact_folder_only(monkeypatch, read_only):
    seen = []
    monkeypatch.setitem(mcp_server.DAILY_ROUTES, "etch_render",
                        (lambda arguments: True, lambda bridge, arguments, log: seen.append(arguments) or {}))
    recorder = Recorder(monkeypatch)
    result = call(recorder.server, "etch_render", {"library": "a.PcbLib"})
    assert not result.get("isError"), result["value"]
    assert seen and str(seen[0]["output_directory"]).startswith(os.path.realpath(read_only))
    inside = os.path.join(os.path.realpath(read_only), "mine")
    assert not call(recorder.server, "etch_render", {"library": "a.PcbLib", "output_directory": inside}).get("isError")
    result = call(recorder.server, "etch_render", {"library": "a.PcbLib", "output_directory": "renders"})
    assert _code(result) == "READ_ONLY" and len(seen) == 2


def test_read_only_still_reads(monkeypatch, read_only):
    recorder = Recorder(monkeypatch, profile="all")
    for tool, arguments in (("etch_exec_read", {"name": "islands", "params": {"project": "a.PrjPcb"}}),
                            ("etch_exec_read", {"name": "pcb.query", "params": {"path": "C:/w/a.PcbDoc"}}),
                            ("etch_search", {"query": "render"}), ("etch_describe", {"name": "islands"})):
        result = call(recorder.server, tool, arguments)
        assert _code(result) not in ("READ_ONLY", "NOT_READ_ONLY", "REFUSED"), (tool, result["value"])
    assert recorder.runs


def test_library_report_is_a_host_artifact_writer_refused_in_read_only(monkeypatch, tmp_path):
    # library.report writes (and with overwrite replaces) report files on the Altium host, so it is not a read.
    monkeypatch.setattr(etch_mcp_catalog, "artifact_root", lambda: str(tmp_path))
    declaration = etch_mcp_catalog.declaration
    assert declaration("action", "library.report")["effect"] == "write-artifact"
    # As if its canary were promoted: maturity is checked before the access mode.
    monkeypatch.setattr(etch_mcp_catalog, "declaration", lambda kind, name: {**declaration(kind, name), "maturity": "available"}
                        if name == "library.report" else declaration(kind, name))
    assert isinstance(authorize(Call("action", "library.report", {"path": "C:/w/a.SchLib"}), "full"), Allowed)
    for params in ({}, {"path": "C:/w/a.SchLib", "mode": "probe"}, {"path": "C:/w/a.SchLib", "overwrite": True}):
        refusal = authorize(Call("action", "library.report", params), "read-only")
        assert isinstance(refusal, Refusal) and refusal.code == "READ_ONLY", params
    surface = json.loads((Path(__file__).resolve().parents[1] / "generated/actions.json").read_text(encoding="utf-8"))
    rows = surface if isinstance(surface, list) else surface.get("actions", [])
    assert [row["effect"] for row in rows if row.get("action") == "library.report"] == ["write-artifact"]
