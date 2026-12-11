"""DESIGN-EMIT2D: the MCP twins take the design-emit CLI flags with the same meaning (passed through to etch_ops)."""

from __future__ import annotations

from pathlib import Path

import pytest

from etch_for_altium import etch_mcp_capabilities as caps
from etch_for_altium import etch_ops, mcp_server


def _tool(name: str) -> dict:
    return next(tool for tool in mcp_server.TOOLS if tool["name"] == name)


@pytest.fixture
def captured(monkeypatch):
    seen: dict = {}

    def fake(name):
        def run(*args, **kwargs):
            seen[name] = kwargs
            return {"blockers": [], "applied": [], "pages": {}}
        return run

    monkeypatch.setattr(mcp_server, "_stager", lambda bridge, log, **kw: object())
    monkeypatch.setattr(etch_ops, "sheets", fake("sheets"))
    monkeypatch.setattr(etch_ops, "project_complete", fake("project_complete"))
    return seen


SHEETS = {"project": "p.PrjPcb", "book": "book.json", "library": "lib.SchLib", "library_hashes": "lib.json",
          "mode": "apply"}


def test_etch_sheets_links_passes_through(captured):
    mcp_server._daily_sheets(None, {**SHEETS, "links": "board.links.json"}, lambda line: None)
    assert captured["sheets"]["links"] == "board.links.json"


def test_etch_sheets_footprint_library_passes_through(captured):
    mcp_server._daily_sheets(None, {**SHEETS, "links": "b.links.json", "footprint_library": ["a.PcbLib", "b.PcbLib"]},
                             lambda line: None)
    assert captured["sheets"]["footprint_libraries"] == ["a.PcbLib", "b.PcbLib"]


def test_etch_sheets_without_the_new_params_keeps_the_old_call(captured):
    mcp_server._daily_sheets(None, dict(SHEETS), lambda line: None)
    assert captured["sheets"]["links"] is None and captured["sheets"]["footprint_libraries"] == []


def test_etch_project_complete_prjpcb_passes_through(captured):
    mcp_server._daily_project_complete(None, {"board": "b.board.json", "prjpcb": "p.PrjPcb"}, lambda line: None)
    assert captured["project_complete"]["prjpcb"] == "p.PrjPcb"


def test_etch_project_complete_footprint_library_passes_through(captured):
    mcp_server._daily_project_complete(None, {"board": "b.board.json", "prjpcb": "p.PrjPcb",
                                              "footprint_library": ["a.PcbLib"]}, lambda line: None)
    assert captured["project_complete"]["footprint_libraries"] == ["a.PcbLib"]


def test_etch_project_complete_emitted_setup_without_prjpcb_is_refused_like_the_cli(tmp_path, monkeypatch):
    monkeypatch.setattr(mcp_server, "_stager", lambda bridge, log, **kw: object())
    board = tmp_path / "b.board.json"
    board.write_text('{"schema": "%s"}' % etch_ops.BOARD_SETUP_SCHEMA, encoding="utf-8")
    with pytest.raises(ValueError, match="--prjpcb"):
        mcp_server._daily_project_complete(None, {"board": str(board)}, lambda line: None)


@pytest.mark.parametrize("tool, params", [("etch_sheets", ("links", "footprint_library")),
                                          ("etch_project_complete", ("prjpcb", "footprint_library"))])
def test_new_params_are_in_the_schema_and_confined_as_input_paths(tool, params):
    schema = _tool(tool)["inputSchema"]["properties"]
    for param in params:
        assert param in schema, (tool, param)
        assert caps.TOOLS[tool]["params"][param] == "input-path", (tool, param)


@pytest.mark.parametrize("verb", ["sheets plan", "sheets apply", "sheets keep", "sheets restore"])
def test_sheets_verbs_declare_links_and_footprint_library(verb):
    assert {"links", "footprint_library"} <= set(caps.VERBS[verb]["params"])


@pytest.mark.parametrize("verb", ["project pull", "project complete"])
def test_project_verbs_declare_prjpcb_and_footprint_library(verb):
    assert {"prjpcb", "footprint_library"} <= set(caps.VERBS[verb]["params"])


def test_links_make_sheets_apply_reach_the_person_only_accept():
    for kind, name in (("verb", "sheets apply"), ("tool", "etch_sheets")):
        rows = (caps.VERBS if kind == "verb" else caps.TOOLS)[name]["reaches"]
        assert ["schematic.sheet_book.accept", "if:links"] in rows, name
