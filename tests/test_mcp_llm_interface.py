"""Compact MCP replies and next-step hints: DRC rows capped, ranked search, short describe, shaped job replies."""
import json
from unittest.mock import Mock

import pytest

from etch_for_altium import etch_daily, etch_errors, etch_mcp_catalog, etch_ops, mcp_server
from etch_for_altium.managed_bridge import ManagedBridgeError
from etch_for_altium.mcp_server import McpServer
from test_etch_daily_cli import env  # noqa: F401  (fixture)
from test_mcp_server import call, daily_server


def _drc_rows(count):
    return [{"rule": "Clearance", "message": f"m{index}", "objects": []} for index in range(count)]


def test_check_caps_drc_rows_by_default_and_full_returns_every_row(env, monkeypatch, tmp_path):
    project = tmp_path / "board.PrjPcb"
    project.write_text("[Design]")
    monkeypatch.setattr(etch_ops, "check", lambda *a, **k: {
        "project": "board.PrjPcb", "compiled": True, "errors": 0, "warnings": 2, "passed": False, "messages": [],
        "drc": [{"pcb": "a.PcbDoc", "passed": False, "violations": 90, "by_rule": {"Clearance": 90}, "rows": _drc_rows(90)}]})
    server, _ = daily_server(Mock(name="daily"))
    value = call(server, "etch_check", {"project": str(project), "drc": True})["value"]
    board = value["drc"][0]
    assert len(board["rows"]) == 20 and board["rows_truncated"] == 70 and "full=true" in board["rows_hint"]
    assert board["by_rule"] == {"Clearance": 90} and value["warnings"] == 2
    full = call(server, "etch_check", {"project": str(project), "drc": True, "full": True})["value"]["drc"][0]
    assert len(full["rows"]) == 90 and "rows_truncated" not in full
    assert len(call(server, "etch_check", {"project": str(project), "drc": True, "limit": 5})["value"]["drc"][0]["rows"]) == 5


def _host_bridge(documents, drc_error=None):
    bridge = Mock()

    def call_action(action, params, **kwargs):
        if action == "project.compile_diagnostics":
            return {"success": True, "messages": [], "violations": [], "violation_count": 0}
        if action == "project.inspect":
            return {"projects": [{"path": "C:\\w\\B.PrjPcb", "documents": [{"path": path} for path in documents]}]}
        if action == "pcb.drc":
            if drc_error:
                raise ManagedBridgeError(404, {"error": {"code": drc_error, "message": params["path"]}})
            return {"drc_passed": True, "violations": []}
        raise AssertionError(action)
    bridge.call.side_effect = call_action
    return bridge


def _host_check(bridge, monkeypatch):
    monkeypatch.setattr(etch_ops, "_native_project", lambda stager, project: ("C:\\w\\B.PrjPcb", "C:\\w", None))
    return etch_ops.check(bridge, Mock(), "C:\\w\\B.PrjPcb", drc=True)


def test_check_on_a_host_project_uses_the_pcbdoc_the_project_lists(monkeypatch):
    summary = _host_check(_host_bridge(["C:\\w\\Main.SchDoc", "C:\\w\\Board.PcbDoc"]), monkeypatch)
    assert summary["pcb_inferred"] == ["Board.PcbDoc"] and summary["drc"][0]["pcb"] == "Board.PcbDoc"


def test_check_on_a_host_project_refuses_to_guess_between_several_pcbdocs(monkeypatch):
    with pytest.raises(etch_daily.InputError, match="lists 2 PcbDocs"):
        _host_check(_host_bridge(["C:\\w\\A.PcbDoc", "C:\\w\\B.PcbDoc"]), monkeypatch)


def test_a_missing_listed_pcbdoc_fails_with_pcb_inferred_in_the_reply(monkeypatch):
    with pytest.raises(etch_daily.InputError) as caught:
        _host_check(_host_bridge(["C:\\w\\Gone.PcbDoc"], drc_error="FILE_NOT_FOUND"), monkeypatch)
    assert caught.value.code == "FILE_NOT_FOUND" and caught.value.pcb_inferred == ["Gone.PcbDoc"]
    assert mcp_server._daily_error(caught.value, None)["pcb_inferred"] == ["Gone.PcbDoc"]


def test_check_lists_a_repeated_compile_message_once_at_the_higher_severity(monkeypatch):
    bridge = Mock()
    text = "SPI_MISO contains IO Pin and Output Pin objects (Pin U1-16, Pin U2-6)."
    bridge.call.return_value = {"success": True, "messages": [{"message_class": "[Warning]", "document": "M.SchDoc",
                                                                "text": text}],
                                "violations": [{"error_level": 2, "descriptor": "Nets with possible connection problems",
                                                "detail": text}], "violation_count": 1}
    monkeypatch.setattr(etch_ops, "_native_project", lambda stager, project: ("C:\\w\\P.PrjPcb", "C:\\w", None))
    summary = etch_ops.check(bridge, Mock(), "C:\\w\\P.PrjPcb", drc=False)
    assert summary["messages"] == [{"severity": "error", "document": "M.SchDoc", "text": text}]
    assert summary["errors"] == 1


def test_job_replies_are_compact_with_markers_hints_and_field_selection():
    job = {"instance_id": "par", "process_id": 1, "id": "j", "action": "pcb.rules.apply", "status": "succeeded",
           "startedUtc": "t", "timingsMs": {"a": 1}, "warnings": [], "error": None, "coalesced_with": "k",
           "result": {"groups": [1], "table": ["x"], "next": "n"}}
    shaped = mcp_server._shape_job(dict(job), {"verbose": False, "fields": ["groups"], "name": "pcb.groups.derive"})
    assert shaped == {"id": "j", "action": "pcb.rules.apply", "status": "succeeded", "coalesced_with": "k",
                      "result": {"groups": [1]}, "fields_omitted": ["next", "table"],
                      "omitted": ["instance_id", "process_id", "startedUtc", "timingsMs"], "more": "verbose=true"}
    assert mcp_server._shape_job(dict(job), {"verbose": True, "fields": [], "name": "x"}) == job
    stale = {"status": 500, "error": {"code": "NATIVE_STATE_STALE", "message": "p", "details": {"actual": "abc123"}}}
    hint = mcp_server._shape_job(stale, {"verbose": False, "fields": [], "name": "x"})["hint"]
    assert "abc123" not in hint and "expected_sha256" in hint and "re-plan" in hint
    other = etch_errors.hint({"code": "THING_STALE", "details": {"actual": "zz99"}}, name="x")
    assert "zz99" not in other and "the expected hash" in other
    ext = {"error": {"code": "RULES_FILE_EXTENSION_INVALID", "message": "r.json"}}
    assert mcp_server._shape_job(ext, {"name": "pcb.rules.export"})["hint"] == "rules_file must end in .RUL"


def test_fields_never_drop_partial_success_approval_or_proof_keys():
    flat = {"status": "blocked", "reason": "electrical-risk approval required", "command": "etch apply a b",
            "user_step": "ask the user", "risks": [1], "risk_policy": "blocking", "partial": True,
            "failed_scopes": ["x"], "backup": "b.bak", "plan_hash": "sha256:1", "changes": [1], "exit_code": 3}
    kept = mcp_server._select_fields(flat, ["changes"])
    assert set(flat) <= set(kept) and kept["fields_omitted"] == []
    nested = {"status": "succeeded", "result": {"receipt": {}, "backup_path": "p", "output_sha256": "s",
                                                "partial": True, "moves": [1], "table": [2]}}
    inner = mcp_server._select_fields(nested, ["moves"])["result"]
    assert set(inner) == {"receipt", "backup_path", "output_sha256", "partial", "moves"}


def test_a_blocked_apply_keeps_its_approval_prompt_whatever_fields_ask_for(monkeypatch):
    reply = json.dumps({"status": "blocked", "reason": "electrical-risk approval required", "risks": [{"r": 1}],
                        "changes": [], "plan": {}, "exit_code": 3})
    monkeypatch.setattr(mcp_server, "run_cli", lambda argv, **kwargs: (3, reply, ""))
    monkeypatch.setattr(etch_mcp_catalog, "authorize", lambda call, **kwargs: etch_mcp_catalog.Allowed(call.params))
    value = call(McpServer(Mock()), "etch_exec", {"name": "apply", "params": {"path": "/w/L.SchLib", "desired": "/w/d.json"},
                                                  "fields": ["changes"]})["value"]
    assert value["command"] and value["user_step"] and value["reason"] and value["risks"]


def test_verbose_keeps_progress_lines_and_raw_tools_say_shaping_is_ignored():
    assert mcp_server._cli_result(0, "{}", "etch: progress a running 0:00\n")["log"] == ["progress a running 0:00"]
    assert "log" not in mcp_server._compact_verb(mcp_server._cli_result(0, "{}", "etch: progress a running\n"))
    bridge = Mock()
    bridge.health.return_value = {"ok": True}
    value = call(McpServer(bridge), "etch_exec", {"name": "etch_health", "params": {}, "verbose": True})["value"]
    assert "raw host tools" in value["ignored"]


def test_a_file_list_that_cannot_be_summarised_is_returned_unchanged():
    files = [{"file": "/abs/a.GTL" if index % 2 else f"rel/b{index}.GTL", "bytes": 1} for index in range(12)]
    assert mcp_server._compact_files(files) == files


def test_plan_path_echo_is_allowed_only_for_the_same_file():
    plan = {"plan_hash": "sha256:1", "moves": []}
    same = etch_mcp_catalog.authorize(etch_mcp_catalog.Call("action", "pcb.groups.apply", {
        "path": "C:\\Etch\\w\\B.PcbDoc", "expected_sha256": "1", "plan": {**plan, "path": "c:\\etch\\W\\x\\..\\B.PcbDoc"}}))
    assert isinstance(same, etch_mcp_catalog.Allowed)
    other = etch_mcp_catalog.authorize(etch_mcp_catalog.Call("action", "pcb.groups.apply", {
        "path": "C:\\Etch\\w\\B.PcbDoc", "expected_sha256": "1", "plan": {**plan, "path": "C:\\Etch\\w\\Other.PcbDoc"}}))
    assert isinstance(other, etch_mcp_catalog.Refusal) and other.code == "DESIGN_FILE"


def test_search_ranks_name_hits_widens_with_synonyms_and_falls_back_to_partial_matches():
    server = McpServer(Mock())
    names = [row["name"] for row in call(server, "etch_search", {"query": "gerber"})["value"]["results"]]
    assert "outputs" in names[:3]
    assert call(server, "etch_search", {"query": "place part sheet"})["value"]["results"][0]["name"] == "symbol.placement.apply"
    assert call(server, "etch_search", {"query": "net graph"})["value"]["results"][0]["name"] == "view"
    partial = call(server, "etch_search", {"query": "islands zzzunknownword"})["value"]
    assert partial["match"] == "partial" and partial["results"][0]["name"] == "islands"
    none = call(server, "etch_search", {"query": "zzzunknownword"})["value"]
    assert none["count"] == 0 and none["hint"]
    assert len(call(server, "etch_search", {"query": "pcb"})["value"]["results"]) == 12


def test_describe_is_compact_by_default_verbose_adds_notes_and_examples_pick_the_right_tool():
    server = McpServer(Mock())
    short = call(server, "etch_describe", {"name": "pcb.rules.export"})["value"]
    assert not {"note", "source", "guarantees", "errors"} & set(short)
    assert set(short["omitted"]) >= {"source", "guarantees"} and short["more"] == "verbose=true"
    assert short["example"]["tool"] == "etch_exec"          # its required rules_file writes a file
    full = call(server, "etch_describe", {"name": "pcb.rules.export", "verbose": True})["value"]
    assert {"guarantees", "errors"} <= set(full) and "note" not in full     # the shared note is in INSTRUCTIONS
    recipe = call(server, "etch_describe", {"name": "symbol.placement.apply"})["value"]["recipe"]
    assert recipe["params"]["placement"]["objects"][0]["kind"] == "component" and "keywords" not in recipe
    direct = call(server, "etch_describe", {"name": "etch_pull"})["value"]
    assert direct["kind"] == "direct-tool" and "library" in direct["params"]


def test_undeclared_argument_refusal_lists_the_accepted_arguments():
    value = call(McpServer(Mock()), "etch_pull", {"library": "x.SchLib", "output": "y"})["value"]
    assert value["error"]["code"] == "UNDECLARED" and "accepted: bundle, library, only, overwrite_host, select" in value["error"]["message"]


def test_verb_replies_summarise_long_file_lists_and_keep_job_lines():
    files = [{"file": f"/o/Fab/b{index}.GTL", "bytes": 10} for index in range(30)]
    value = mcp_server._compact_verb({"outputs": [{"medium": "Fab", "files": files}], "log": [
        "job 0123456789abcdef0123456789abcdef outjob.run queued", "Fab: 30 file(s) -> /o/Fab"], "exit_code": 0})
    summary = value["outputs"][0]["files"]
    assert summary["count"] == 30 and summary["dir"] == "/o/Fab" and summary["bytes"] == 300 and len(summary["first"]) == 4
    assert value["log"] == ["job 0123456789abcdef0123456789abcdef outjob.run queued", "Fab: 30 file(s) -> /o/Fab"]
    assert mcp_server._compact_verb({"files": files[:3]})["files"] == files[:3]


def test_a_refused_design_file_write_names_the_users_command():
    server = McpServer(Mock())
    value = call(server, "etch_exec", {"name": "new", "params": {"path": "/tmp/x/New.SchLib"}})["value"]
    assert value["error"]["code"] == "DESIGN_FILE" and value["command"].startswith("etch new ")
