"""Fixes from the second security confirmation (findings 1, 2, 5, 7, 8) and the MCP quality review
(items 1-6). Each security test is the review's attack and fails on the code before the fix."""

import json
import os
import re

import pytest

from etch_for_altium import etch_mcp_catalog, library_release, mcp_server, schematic_state
from etch_for_altium import etch_mcp_capabilities as caps
from etch_for_altium.etch_mcp_catalog import ACCESS_MODES, Allowed, Call, Refusal, authorize
from test_mcp_server import Recorder, call


@pytest.fixture
def roots(monkeypatch, tmp_path):
    artifacts = tmp_path / "artifacts"
    artifacts.mkdir()
    monkeypatch.setattr(etch_mcp_catalog, "artifact_root", lambda: os.path.realpath(artifacts))
    project = tmp_path / "project"
    project.mkdir()
    monkeypatch.chdir(project)
    monkeypatch.setattr("etch_for_altium.etch_daily.local_allowed_roots", lambda: [])
    monkeypatch.setenv("ETCH_MCP_ROOTS", "")
    outside = tmp_path / "outside"
    outside.mkdir()
    return project, outside, artifacts


def _refused(decision, *codes):
    return isinstance(decision, Refusal) and (not codes or decision.code in codes)


def _json(path, value):
    path.write_text(json.dumps(value))
    return str(path)


# --------------------------------------------------------------------------- finding 1: read-only is read-only

@pytest.mark.parametrize("kind,name,params", [
    ("action", "library.refresh", {"path": "C:/Etch/work/a.PcbLib", "publication_registry_path": "C:/Etch/work/x.json"}),
    ("action", "library.refresh", {"path": "C:/Etch/work/a.PcbLib", "recycle_after": True}),
    ("action", "project.options.plan", {"project_path": "C:/Etch/work/p.PrjPcb", "desired_path": "C:/Etch/work/d.json",
                                        "plan_path": "C:/Etch/work/x.json"}),
    ("action", "project.convergence.plan", {"request_path": "C:/w/r.json", "plan_path": "C:/w/x.json"}),
    ("action", "design.variant.delete_plan", {"plan_path": "C:/w/x.json"}),
    ("action", "library.schema.plan", {"plan_path": "C:/w/x.json"}),
    ("action", "schema.migration.preview", {"plan_path": "C:/w/x.json"}),
    ("action", "design.pcb.pull", {"snapshot_path": "C:/w/s.json"}),
    ("action", "library.import", {"state_path": "C:/w/s.json"}),
    ("action", "schematic.check", {"path": "C:/w/p.PrjPcb", "index_path": "C:/w/i.json"}),
    ("action", "schematic.check", {"path": "C:/w/p.PrjPcb", "close_project_after": True}),
    ("action", "schematic.project.refresh", {"path": "C:/w/p.PrjPcb"}),
    ("action", "schematic.refresh", {"path": "C:/w/a.SchDoc"}),
    ("action", "pcb.drc", {"path": "C:/w/a.PcbDoc"}),
    ("action", "outjob.run", {}),
    ("verb", "model preview", {"library": "L.PcbLib", "footprint": "F"}),
    ("tool", "etch_render", {"library": "a.PcbLib", "overwrite_host": True}),
    ("tool", "etch_render", {"document": "C:\\Etch\\work\\p.PrjPcb"}),
    ("verb", "render", {"path": "C:\\Etch\\work\\p.PrjPcb"}),
    ("tool", "etch_convergence_plan", {"request_path": "r.json", "plan_path": "C:/w/x.json"}),
    ("tool", "etch_import", {"path": "a.PcbLib", "desired_bundle_path": "d.json", "state_path": "C:/w/s.json"}),
])
def test_read_only_refuses_every_host_write_gemini_named(roots, kind, name, params):
    decision = authorize(Call(kind, name, params), "read-only")
    assert _refused(decision, "READ_ONLY"), decision
    assert not _refused(authorize(Call(kind, name, params), "full"), "READ_ONLY")


def test_read_only_sweep_every_read_entry_and_every_output_param(roots):
    """Every read/write-artifact entry, every param that writes (output roles) or has a side effect (write and
    restricted flags): set to a target outside etch's artifact folder, read-only allows none of them."""
    _, outside, _ = roots
    checked = 0
    for kind, table in (("action", caps.ACTIONS), ("verb", caps.VERBS), ("tool", caps.TOOLS)):
        for name, decl in table.items():
            if decl["effect"] not in ("read", "write-artifact"):
                continue
            for key, spec in decl["params"].items():
                role = etch_mcp_catalog._role(spec)
                if role in ("output-path", "host-output-path"):
                    value = str(outside / "x.json")
                elif role in ("write-flag", "restricted-flag"):
                    value = True
                else:
                    continue
                assert _refused(authorize(Call(kind, name, {key: value}), "read-only")), (kind, name, key)
                checked += 1
    assert checked > 150


def test_native_actions_that_write_on_the_host_by_default_are_not_read():
    # Checked against the plugin handlers: these write a report, bundle, index or captures when no path is given.
    for name in ("schematic.refresh", "schematic.project.refresh", "schematic.check", "pcb.drc"):
        assert caps.ACTIONS[name]["effect"] == "write-host", name
    assert caps.VERBS["model preview"]["effect"] == "write-host"     # writes a preview copy and receipt on the host


def test_read_only_still_renders_a_local_document_into_the_artifact_folder(roots):
    decision = authorize(Call("tool", "etch_render", {"document": "a.PcbDoc"}), "read-only")
    assert isinstance(decision, Allowed) and decision.params["output_directory"].startswith(roots[2].as_posix()[:4])


# --------------------------------------------------------------------------- finding 2: embedded paths, options_file

def test_paths_inside_json_inputs_are_confined_in_every_mode(roots):
    project, outside, _ = roots
    secret = str(outside / "id_rsa")
    board = _json(project / "board.json", {"project": secret})
    index = _json(project / "idx.json", {"sheets": [{"bundle_path": secret}]})
    cases = [
        ("tool", "etch_status", {"input_path": _json(project / "a.json", {"resources": [{"id": "a", "native_path": secret}]})}),
        ("tool", "etch_status", {"input_path": _json(project / "b.json", {"caches": [{"id": "c", "status_path": secret}]})}),
        ("verb", "drift", {"input": _json(project / "c.json", {"sync": [{"id": "s", "artifact_path": secret}]})}),
        ("verb", "project complete", {"project": board}),
        ("verb", "digest", {"index": index, "report": "r.json"}),
        ("tool", "etch_query", {"index_path": index, "report_path": "r.json", "kind": "summary"}),
        ("tool", "etch_design_review_queue", {"render_result_paths": [
            _json(project / "rr.json", {"captures": [{"path": secret}]})], "report_path": "r.json"}),
        ("tool", "etch_check", {"design": True, "verify": True, "verify_native": True,
                                "report_path": _json(project / "rep.json", {"project_path": secret})}),
        ("verb", "model apply", {"plan": _json(project / "plan.json", [{"receipt": secret, "id": "x"}]),
                                 "library": "L.PcbLib"}),
    ]
    for mode in ACCESS_MODES:
        for kind, name, params in cases:
            decision = authorize(Call(kind, name, params), mode)
            assert _refused(decision), (mode, name)
            if mode == "full":
                assert decision.code == "PATH_OUTSIDE_ROOTS", (name, decision)
    # Pointers that do not apply stay quiet: verify_native unset, a host receipt (guarded by the plugin).
    unchecked = _json(project / "rep2.json", {"project_path": secret})
    assert isinstance(authorize(Call("tool", "etch_check", {"design": True, "verify": True, "report_path": unchecked}),
                                "full"), Allowed)
    host = _json(project / "plan2.json", [{"receipt": "C:\\Etch\\model\\r.json", "id": "x"}])
    assert isinstance(authorize(Call("verb", "model apply", {"plan": host, "library": "L.PcbLib"}), "full"), Allowed)


def test_options_file_is_confined_before_it_is_read(roots, monkeypatch):
    _, outside, _ = roots
    secret = outside / "config.json"
    secret.write_text(json.dumps({"a": 1, "b": 2}))
    reads = []
    real = etch_mcp_catalog._load_json
    monkeypatch.setattr(etch_mcp_catalog, "_load_json", lambda path: reads.append(path) or real(path))
    for mode in ACCESS_MODES:
        decision = authorize(Call("verb", "evidence check", {"options_file": str(secret)}), mode)
        assert _refused(decision, "PATH_OUTSIDE_ROOTS"), (mode, decision)
        assert "option key" not in decision.message
    assert not reads


# --------------------------------------------------------------------------- finding 5: change_set rows

def test_design_state_change_set_rows_are_authorized_like_calls(roots):
    row = {"operations": [{"action": "pcb.query", "params": {"bogus": 1}}]}
    for name in ("design.state.plan", "design.state.apply"):
        assert caps.ACTIONS[name]["params"]["change_set"] == "nested-actions"
        assert _refused(authorize(Call("action", name, {"change_set": row}), "full"), "UNDECLARED"), name
    approve = {"operations": [{"action": "plan.approve", "params": {}}]}
    assert _refused(authorize(Call("action", "design.state.plan", {"change_set": approve}), "restricted"), "USER_STEP")
    deep = {"operations": [{"action": "design.state.apply", "params": {"change_set": {"operations": [
        {"action": "bulk.execute", "params": {"operations": [{"action": "pcb.query", "params": {}}]}}]}}}]}
    decision = authorize(Call("action", "bulk.execute", deep), "full")
    assert _refused(decision, "INVALID") and "two levels" in decision.message


# --------------------------------------------------------------------------- finding 8: restricted gaps

def test_restricted_stops_host_overwrites_and_sealed_approvals(roots):
    overwrite = (("tool", "etch_render", {"library": "a.PcbLib", "overwrite_host": True}),
                 ("verb", "render", {"path": "a.PcbLib", "overwrite_host": True}),
                 ("verb", "pull", {"path": "a.PcbLib", "overwrite_host": True}))
    for kind, name, params in overwrite + (("action", "system.upgrade_gate.accept_canary", {}),
                                           ("action", "schematic.sheet_book.accept", {})):
        assert _refused(authorize(Call(kind, name, params), "restricted"), "USER_STEP"), name
    for kind, name, params in overwrite:      # full mode keeps today's capability
        assert not _refused(authorize(Call(kind, name, params), "full"), "USER_STEP", "READ_ONLY"), name
        assert not _refused(authorize(Call(kind, name, {**params, "overwrite_host": False}), "restricted"),
                            "USER_STEP"), name


# --------------------------------------------------------------------------- quality 1 and 2

def test_fault_injection_params_are_test_only_in_every_mode():
    for mode in ACCESS_MODES:
        decision = authorize(Call("action", "project.options.apply", {"fault_after": "after-write"}), mode)
        assert _refused(decision, "TEST_ONLY", "READ_ONLY"), mode
    assert _refused(authorize(Call("action", "project.options.apply", {"fault_after": "x"}), "full"), "TEST_ONLY")


_PATH_ROLES = {"input-path", "output-path", "design-doc", "host-path", "host-output-path", "path-or-value",
               "embedded-paths", "options"}
#: Names that end like a path but are not one (none today; add with a reason).
_NOT_PATHS: set[tuple[str, str]] = set()


def test_param_roles_are_plausible_for_their_names():
    """A contributor who declares `foo_path` as `value` skips confinement and the design-file guard; a `fault_*`
    param declared `value` lets an agent inject faults. Fix: give the param a path role (see ROLES in
    etch_mcp_capabilities.py) or `test-only`, then run scripts/generate_api_surface.py."""
    wrong = []
    for table in (caps.ACTIONS, caps.VERBS, caps.TOOLS):
        for name, decl in table.items():
            for key, spec in decl["params"].items():
                role = etch_mcp_catalog._role(spec)
                if re.search(r"(_path|_paths|_directory|_dir|_file)$", key) and role not in _PATH_ROLES \
                        and (name, key) not in _NOT_PATHS:
                    wrong.append(f"{name}.{key}={role} (needs a path role)")
                if re.match(r"(fault_|test_)", key) and role != "test-only":
                    wrong.append(f"{name}.{key}={role} (needs test-only)")
    assert not wrong, wrong


# --------------------------------------------------------------------------- quality 4: one refusal shape

@pytest.fixture
def restricted_env(monkeypatch):
    monkeypatch.setenv("ETCH_MCP_ACCESS", "restricted")


@pytest.mark.usefixtures("restricted_env")
@pytest.mark.parametrize("tool,arguments,code", [
    ("etch_exec", {"name": "plan.approve", "params": {}}, "USER_STEP"),
    ("etch_exec_read", {"name": "plan.approve", "params": {}}, "USER_STEP"),
    ("etch_submit", {"action": "plan.approve", "params": {}}, "USER_STEP"),
    ("etch_call", {"action": "plan.approve", "params": {}}, "USER_STEP"),
    ("etch_exec", {"name": "etch_submit", "params": {"action": "plan.approve"}}, "USER_STEP"),
    ("etch_exec", {"name": "pcb.query", "params": {"bogus": 1}}, "UNDECLARED"),
    ("etch_submit", {"action": "pcb.query", "params": {"bogus": 1}}, "UNDECLARED"),
    ("etch_exec", {"name": "no.such.action"}, "UNDECLARED"),
    ("etch_exec", {"name": "project.options.apply", "params": {"fault_after": "x"}}, "TEST_ONLY"),
])
def test_one_refusal_shape_on_every_route(monkeypatch, tool, arguments, code):
    recorder = Recorder(monkeypatch, profile="all")
    result = call(recorder.server, tool, arguments)
    error = result["value"]["error"]
    assert result["isError"] and error["code"] == code, error
    assert not error["message"].startswith(code) and f"{code}:" not in error["message"], error
    assert result["value"]["exit_code"] == (3 if code == "USER_STEP" else 2)
    assert not recorder.ran()


# --------------------------------------------------------------------------- quality 5: derived hints

def test_every_profile_lists_the_hints_its_declarations_give():
    for profile, tools in mcp_server.PROFILES.items():
        for tool in tools:
            assert tool["annotations"] == mcp_server._annotated(tool)["annotations"], (profile, tool["name"])
    hybrid = {tool["name"]: tool["annotations"] for tool in mcp_server.PROFILES["hybrid"]}
    for name in ("etch_status", "etch_check"):      # they can write a report: never a read-only hint
        assert not hybrid[name].get("readOnlyHint"), name


# --------------------------------------------------------------------------- finding 7 (Python): no echoes

def test_file_errors_name_codes_and_positions_never_file_content():
    with pytest.raises(ValueError) as caught:
        pytest.importorskip("etch_lab.si_pi_dataset")._check_registry_fields({"schema": 1, "version": 1, "models": [], "content_hash": "x",
                                              "secret_key_name": 1})
    assert "IBIS_REGISTRY_INVALID" in str(caught.value) and "secret_key_name" not in str(caught.value)
    with pytest.raises(ValueError) as caught:
        library_release.compile_manifest({"release_id": "r1", "libraries": [{"id": "secret-id"}]},
                                         bundle_loader=lambda _path: {})
    assert "secret-id" not in str(caught.value) and "entry 0" in str(caught.value)
    report = library_release.validate_manifest({"libraries": [], "bindings": [{"library": "secret-lib"}]})
    assert not any("secret-lib" in error for error in report["errors"])
    for document in ({"schema": "secret-schema"}, {"schema": schematic_state.INDEX_SCHEMA, "version": "secret-v"}):
        with pytest.raises(ValueError) as caught:
            schematic_state.verify_document(document)
        assert "secret" not in str(caught.value), document
