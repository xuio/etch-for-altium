"""Pages over a spilled result: MCP (etch_exec_read name=result) and the CLI (`etch result`) share one shape."""
from __future__ import annotations

import json
from unittest.mock import Mock

import pytest

from etch_for_altium import etch_cli, etch_ops, etch_result_pages
from test_mcp_server import call, daily_server

BIG = {"schema": "org.etch.design", "version": "1", "content_sha256": "ab" * 32,
       "components": [{"designator": f"R{index}", "comment": "10k"} for index in range(200)],
       "nets": [{"name": f"N{index}"} for index in range(30)]}


@pytest.fixture
def spilled(tmp_path, monkeypatch):
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "none.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    monkeypatch.setattr(etch_ops, "REPLY_INLINE_MAX_BYTES", 4096)
    monkeypatch.setattr(etch_ops, "require_resolvable", lambda project: None)
    monkeypatch.setattr(etch_ops, "export", lambda bridge, stager, project, **_: BIG)
    server, _ = daily_server(Mock(name="daily"))
    value = call(server, "etch_export", {"project": "C:/w/Board.PrjPcb"})["value"]
    assert value["result_inline"] is False and "etch_exec_read name=result" in value["hint"]
    return server, value["result_file"]["local_path"]


def _mcp_page(server, params):
    result = call(server, "etch_exec_read", {"name": "result", "params": params})
    assert not result.get("isError"), result["value"]
    return result["value"]


def test_mcp_pages_through_every_row_inline_and_the_cli_page_is_the_same(spilled, capsys):
    server, path = spilled
    rows, cursor, pages = [], None, 0
    while True:
        value = _mcp_page(server, {"path": path, "key": "components", "limit": 30, **({"cursor": cursor} if cursor else {})})
        assert "result_file" in value and value.get("result_inline") is not False      # every page fits inline
        assert value["total"] == 200 and value["offset"] == len(rows) and value["count"] == len(value["rows"])
        rows += value["rows"]
        pages += 1
        cursor = value["next_cursor"]
        if cursor is None:
            break
    assert rows == BIG["components"] and pages == 7
    first = _mcp_page(server, {"path": path, "key": "components", "limit": 30})
    assert etch_cli.main(["result", path, "--key", "components", "--limit", "30"]) == 0
    assert json.loads(capsys.readouterr().out) == {key: item for key, item in first.items() if key != "exit_code"}


def test_default_key_is_the_longest_list_and_pages_stop_at_half_the_cap(spilled):
    _, path = spilled
    value = etch_result_pages.page(path, limit=1000)
    assert value["key"] == "components" and 0 < value["count"] < 200
    assert len(json.dumps(value["rows"], separators=(",", ":"))) <= 4096 // 2 + 64


def test_paths_outside_the_results_folder_and_stale_cursors_are_refused(spilled, tmp_path, capsys):
    _, path = spilled
    outside = tmp_path / "other.json"
    outside.write_text(json.dumps({"rows": [1, 2]}), encoding="utf-8")
    assert etch_cli.main(["result", str(outside)]) == 2
    assert "PATH_NOT_ALLOWED" in capsys.readouterr().err
    cursor = etch_result_pages.page(path, key="nets", limit=5)["next_cursor"]
    with open(path, "a", encoding="utf-8") as handle:
        handle.write(" ")
    with pytest.raises(ValueError, match="changed since this cursor"):
        etch_result_pages.page(path, key="nets", cursor=cursor)
    with pytest.raises(ValueError, match="not a list"):
        etch_result_pages.page(path, key="schema")


def test_mcp_confines_the_path_to_the_results_folder_alone(spilled, tmp_path, monkeypatch):
    """The results folder is the verb's own read-only root: anything else (even inside the MCP roots, or a link
    in the results folder that points out) is PATH_NOT_ALLOWED, and it is never added to the general MCP roots."""
    from etch_for_altium import etch_mcp_catalog
    server, path = spilled
    monkeypatch.chdir(tmp_path)                                   # the working folder is an MCP root
    outside = tmp_path / "other.json"
    outside.write_text(json.dumps({"rows": [1, 2]}), encoding="utf-8")
    link = etch_result_pages.results_root() / "link.json"
    link.symlink_to(outside)
    for target in (str(outside), str(link), "~/.ssh/id_rsa"):
        result = call(server, "etch_exec_read", {"name": "result", "params": {"path": target}})
        assert result.get("isError") and "PATH_NOT_ALLOWED" in json.dumps(result["value"]), (target, result)
    assert str(etch_result_pages.results_root()) not in etch_mcp_catalog.path_roots()
    assert etch_mcp_catalog.caps.VERBS["result"]["params"]["path"] == "input-path"
