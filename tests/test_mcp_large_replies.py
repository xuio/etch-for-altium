"""Every MCP reply over 16 MiB (the bound of etch_call's file results) comes back as a reference to a local file
(path, bytes, sha256, short summary), not inline: etch_export of a large board, etch_exec_read of a verb or a native
action whose result was spilled to a file. Small replies are unchanged."""
from __future__ import annotations

import hashlib
import json
from pathlib import Path
from unittest.mock import Mock

import pytest

from etch_for_altium import etch_ops, mcp_server
from test_mcp_server import call, daily_server

DOCUMENT = {"schema": "org.etch.design", "version": "1", "content_sha256": "ab" * 32,
            "components": [{"designator": f"R{index}", "comment": "10k"} for index in range(40)],
            "nets": [{"name": f"N{index}"} for index in range(30)]}


@pytest.fixture
def state(tmp_path, monkeypatch):
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "none.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    monkeypatch.setattr(etch_ops, "INLINE_RESULT_MAX_BYTES", 1000)
    monkeypatch.setattr(etch_ops, "REPLY_INLINE_MAX_BYTES", 1000)
    monkeypatch.setattr(etch_ops, "require_resolvable", lambda project: None)
    monkeypatch.setattr(etch_ops, "export", lambda bridge, stager, project, **_: DOCUMENT)
    return tmp_path / "state"


def _reference(result):
    value = result["value"]
    assert value["result_inline"] is False and "components" not in value
    local = Path(value["result_file"]["local_path"])
    data = local.read_bytes()
    assert value["result_file"]["bytes"] == len(data) and value["result_file"]["sha256"] == hashlib.sha256(data).hexdigest()
    assert len(result["content"][0]["text"]) < 1000
    return value, json.loads(data)


def test_etch_export_over_the_bound_returns_the_file_reference(state):
    server, _ = daily_server(Mock(name="daily"))
    result = call(server, "etch_export", {"project": "C:/w/Board.PrjPcb"})
    assert not result.get("isError"), result["value"]
    value, full = _reference(result)
    assert full["components"] == DOCUMENT["components"] and full["exit_code"] == 0
    assert value["exit_code"] == 0 and value["summary"]["components"]["items"] == 40
    assert value["summary"]["components"]["first"] == DOCUMENT["components"][:3]      # the first rows, not only a count
    assert Path(value["result_file"]["local_path"]).is_relative_to(state / "results")


def test_small_replies_stay_inline(state, monkeypatch):
    monkeypatch.setenv("ETCH_REPLY_INLINE_MAX_BYTES", str(16 * 1024 * 1024))     # the cap is one setting away
    server, _ = daily_server(Mock(name="daily"))
    value = call(server, "etch_export", {"project": "C:/w/Board.PrjPcb"})["value"]
    assert value["components"] == DOCUMENT["components"] and "result_file" not in value


def test_etch_exec_read_of_a_verb_over_the_bound_returns_the_file_reference(state, monkeypatch):
    monkeypatch.setattr(mcp_server, "run_cli", lambda argv, **_: (0, json.dumps({**DOCUMENT, "exit_code": 0}), ""))
    server, _ = daily_server(Mock(name="daily"))
    result = call(server, "etch_exec_read", {"name": "doctor", "params": {}})
    assert not result.get("isError"), result["value"]
    assert _reference(result)[1]["nets"] == DOCUMENT["nets"]


def test_etch_exec_read_of_a_spilled_action_result_returns_the_file_reference(state):
    daily = Mock(name="daily")
    daily.job_warnings = []
    daily.call_job.return_value = {"id": "j1", "status": "succeeded", "result": DOCUMENT,
                                   "result_file": {"path": "C:\\Etch\\work\\_results\\job-j1\\result.json"}}
    server, _ = daily_server(daily)
    result = call(server, "etch_exec_read", {"name": "pcb.connectivity.inspect", "params": {"path": "C:/w/B.PcbDoc"}})
    assert not result.get("isError"), result["value"]
    value, full = _reference(result)
    assert full["result"] == DOCUMENT and value["status"] == "succeeded" and value["id"] == "j1"


def test_an_over_size_reply_that_cannot_be_written_fails_closed(state, tmp_path, monkeypatch):
    blocked = tmp_path / "blocked"
    blocked.write_text("a file, not a folder", encoding="utf-8")
    monkeypatch.setenv("ETCH_STATE_DIR", str(blocked))
    server, _ = daily_server(Mock(name="daily"))
    result = call(server, "etch_export", {"project": "C:/w/Board.PrjPcb"})
    assert result.get("isError") and result["value"]["error"]["code"] == "RESULT_TOO_LARGE"
    assert "components" not in result["content"][0]["text"]


def test_default_cap_is_32_kib_and_cli_host_output_obeys_it(state, monkeypatch, capsys):
    """OUTCAP: MCP replies and `etch call` / `etch host` output share capped_reply: over 32 KiB a summary + path."""
    from etch_for_altium import etch_cli
    monkeypatch.setattr(etch_ops, "REPLY_INLINE_MAX_BYTES", 32 * 1024)          # the shipped default
    monkeypatch.delenv("ETCH_REPLY_INLINE_MAX_BYTES", raising=False)
    assert etch_ops.reply_inline_max_bytes() == 32 * 1024
    small, failed = mcp_server.capped_reply({"rows": ["x" * 100] * 10})
    assert not failed and "result_file" not in json.loads(small)
    bridge = Mock()
    bridge.wait_idle.return_value = {"exit_code": 0, "rows": [{"n": index, "pad": "y" * 80} for index in range(500)]}
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: bridge)
    assert etch_cli.main(["host", "wait-idle"]) == 0
    value = json.loads(capsys.readouterr().out)
    assert value["result_inline"] is False and value["exit_code"] == 0 and value["summary"]["rows"]["items"] == 500
    full = json.loads(Path(value["result_file"]["local_path"]).read_text(encoding="utf-8"))
    assert full == bridge.wait_idle.return_value
    assert etch_cli.main(["host", "wait-idle", "--inline"]) == 0
    assert json.loads(capsys.readouterr().out) == bridge.wait_idle.return_value
