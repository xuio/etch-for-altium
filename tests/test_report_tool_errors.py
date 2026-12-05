"""The offline report tools (etch_digest, etch_query) refuse a bad input with the usual product envelope
{"error": {code, message}}: a missing file is PATH_NOT_FOUND, a malformed index or report INVALID_REPORT. They used to
fail as JSON-RPC errors (-32603 with raw "[Errno 2] ..." text, -32602)."""
from __future__ import annotations

import json

import pytest

from test_mcp_server import call, daily_server


@pytest.fixture
def server():
    return daily_server(object())[0]


def _refusal(result):
    assert result.get("isError"), result
    error = result["value"]["error"]
    assert "Errno" not in error["message"] and error["code"] not in error["message"]
    return error


@pytest.mark.parametrize("tool", ["etch_digest", "etch_query"])
def test_a_missing_report_file_is_path_not_found(server, tool, tmp_path):
    index = tmp_path / "index.json"
    index.write_text(json.dumps({"sheets": []}), encoding="utf-8")
    arguments = {"index_path": str(index), "report_path": str(tmp_path / "missing-report.json")}
    if tool == "etch_query":
        arguments["kind"] = "summary"
    error = _refusal(call(server, tool, arguments))                     # old: JSON-RPC -32603 "[Errno 2] ..."
    assert error["code"] == "PATH_NOT_FOUND" and "missing-report.json" in error["message"]


@pytest.mark.parametrize("index_text", ["{not json", json.dumps({"schema": "something-else"}),
                                        json.dumps({"sheets": [{"name": "no bundle path"}]})])
def test_a_malformed_index_is_invalid_report(server, tmp_path, index_text):
    index, report = tmp_path / "index.json", tmp_path / "report.json"
    index.write_text(index_text, encoding="utf-8")
    report.write_text(json.dumps({}), encoding="utf-8")
    error = _refusal(call(server, "etch_digest", {"index_path": str(index), "report_path": str(report)}))  # old: -32602
    assert error["code"] == "INVALID_REPORT"


def test_a_missing_design_report_is_path_not_found(server, tmp_path):
    error = _refusal(call(server, "etch_digest", {"design": True, "report_path": str(tmp_path / "design.json")}))
    assert error["code"] == "PATH_NOT_FOUND"
