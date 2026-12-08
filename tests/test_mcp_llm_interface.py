"""Compact MCP replies and next-step hints: DRC rows capped, ranked search, short describe, shaped job replies."""
import json
from unittest.mock import Mock

from etch_for_altium import etch_daily, etch_mcp_catalog, etch_ops, mcp_server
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


def test_check_on_a_host_project_infers_the_pcbdoc_with_the_project_stem(monkeypatch):
    seen = {}
    monkeypatch.setattr(etch_ops, "require_resolvable", lambda path: None)

    def fake(bridge, stager, path, *, drc, pcbs=None):
        seen["pcbs"] = pcbs
        return {"project": "B.PrjPcb", "compiled": True, "errors": 0, "warnings": 0, "passed": True, "messages": [],
                "drc": []}
    monkeypatch.setattr(etch_ops, "check", fake)
    server, _ = daily_server(Mock(name="daily"))
    value = call(server, "etch_check", {"project": "C:\\w\\B.PrjPcb", "drc": True})["value"]
    assert seen["pcbs"] == ["C:\\w\\B.PcbDoc"] and value["pcb_inferred"].startswith("B.PcbDoc")


def test_check_lists_a_repeated_compile_message_once():
    bridge = Mock()
    text = "SPI_MISO contains IO Pin and Output Pin objects (Pin U1-16, Pin U2-6)."
    bridge.call.return_value = {"success": True, "messages": [{"message_class": "[Warning]", "document": "M.SchDoc",
                                                                "text": text}],
                                "violations": [{"error_level": 2, "descriptor": "Nets with possible connection problems",
                                                "detail": text}], "violation_count": 1}
    stager = Mock()
    import etch_for_altium.etch_ops as ops
    ops_native = ops._native_project
    try:
        ops._native_project = lambda stager, project: ("C:\\w\\P.PrjPcb", "C:\\w", None)
        summary = ops.check(bridge, stager, "C:\\w\\P.PrjPcb", drc=False)
    finally:
        ops._native_project = ops_native
    assert [item["text"] for item in summary["messages"]] == [text]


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
    assert short["example"]["tool"] == "etch_exec"          # its required rules_file writes a file
    full = call(server, "etch_describe", {"name": "pcb.rules.export", "verbose": True})["value"]
    assert {"note", "guarantees", "errors"} <= set(full)
    recipe = call(server, "etch_describe", {"name": "symbol.placement.apply"})["value"]["recipe"]
    assert recipe["params"]["placement"]["objects"][0]["kind"] == "component" and "keywords" not in recipe
    direct = call(server, "etch_describe", {"name": "etch_pull"})["value"]
    assert direct["kind"] == "direct-tool" and "library" in direct["params"]


def test_undeclared_argument_refusal_lists_the_accepted_arguments():
    value = call(McpServer(Mock()), "etch_pull", {"library": "x.SchLib", "output": "y"})["value"]
    assert value["error"]["code"] == "UNDECLARED" and "accepted: bundle, library, overwrite_host" in value["error"]["message"]


def test_job_replies_are_compact_with_hints_and_field_selection():
    job = {"instance_id": "par", "process_id": 1, "id": "j", "action": "pcb.rules.apply", "status": "succeeded",
           "startedUtc": "t", "timingsMs": {"a": 1}, "warnings": [], "error": None,
           "result": {"groups": [1], "table": ["x"], "next": "n"}}
    shaped = mcp_server._shape_job(job, {"verbose": False, "fields": ["groups"], "name": "pcb.groups.derive"})
    assert shaped == {"id": "j", "action": "pcb.rules.apply", "status": "succeeded", "result": {"groups": [1]},
                      "fields_omitted": ["next", "table"]}
    assert mcp_server._shape_job(job, {"verbose": True, "fields": [], "name": "x"}) == job
    stale = {"status": 500, "error": {"code": "NATIVE_STATE_STALE", "message": "p", "details": {"actual": "abc"}}}
    assert "expected_sha256=abc" in mcp_server._shape_job(stale, {"verbose": False, "fields": [], "name": "x"})["hint"]
    ext = {"error": {"code": "RULES_FILE_EXTENSION_INVALID", "message": "r.json"}}
    assert mcp_server._shape_job(ext, {"name": "pcb.rules.export"})["hint"] == "rules_file must end in .RUL"


def test_verb_replies_summarise_long_file_lists_and_drop_queued_job_lines():
    files = [{"file": f"/o/Fab/b{index}.GTL", "bytes": 10} for index in range(30)]
    value = mcp_server._compact_verb({"outputs": [{"medium": "Fab", "files": files}], "log": [
        "job 0123456789abcdef0123456789abcdef outjob.run queued", "Fab: 30 file(s) -> /o/Fab"], "exit_code": 0})
    summary = value["outputs"][0]["files"]
    assert summary["count"] == 30 and summary["dir"] == "/o/Fab" and summary["bytes"] == 300 and len(summary["first"]) == 4
    assert value["log"] == ["Fab: 30 file(s) -> /o/Fab"]
    assert mcp_server._compact_verb({"files": files[:3]})["files"] == files[:3]


def test_a_refused_design_file_write_names_the_users_command():
    server = McpServer(Mock())
    value = call(server, "etch_exec", {"name": "new", "params": {"path": "/tmp/x/New.SchLib"}})["value"]
    assert value["error"]["code"] == "DESIGN_FILE" and value["command"].startswith("etch new ")
