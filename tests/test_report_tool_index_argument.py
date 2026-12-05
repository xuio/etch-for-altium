"""etch_digest and etch_query read a schematic report against its pulled sheet index, which the report names only
by hash. Without index_path (and without design: true) they refuse with ARGUMENT_REQUIRED naming index_path, before
reading anything, and their descriptions say so; design reports still need only report_path."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import mcp_server
from test_mcp_server import call, daily_server


@pytest.fixture
def server():
    return daily_server(object())[0]


@pytest.mark.parametrize("tool", ["etch_digest", "etch_query"])
@pytest.mark.parametrize("report", ["missing-report.json", "report.json"])
def test_a_schematic_report_without_index_path_names_the_argument(server, tool, report, tmp_path):
    (tmp_path / "report.json").write_text(json.dumps({"schema": "x"}), encoding="utf-8")
    arguments = {"report_path": str(tmp_path / report)}
    if tool == "etch_query":
        arguments["kind"] = "net-of"
    result = call(server, tool, arguments)
    assert result.get("isError"), result
    error = result["value"]["error"]
    assert error["code"] == "ARGUMENT_REQUIRED" and "index_path" in error["message"]   # old: INVALID_REPORT


@pytest.mark.parametrize("tool", ["etch_digest", "etch_query"])
def test_the_tool_description_says_when_index_path_is_needed(tool):
    entry = next(row for row in mcp_server.TOOLS if row["name"] == tool)
    assert "index_path" in entry["description"] and "design" in entry["description"]
    assert "required unless design" in entry["inputSchema"]["properties"]["index_path"]["description"]
