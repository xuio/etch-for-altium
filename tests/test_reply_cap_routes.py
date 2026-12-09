"""One inline cap and one spill shape on every reply route: MCP replies, `etch call` / `etch host`, and every other
CLI verb's JSON output (`--json` or a pipe). `etch --inline` / ETCH_REPLY_INLINE=1 print in full."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import etch_cli, etch_ops, mcp_server

BIG = {"exit_code": 0, "status": "ok", "rows": [{"n": i, "pad": "x" * 40} for i in range(200)]}
SPILL_KEYS = {"result_file", "result_inline", "summary", "hint"}


@pytest.fixture
def small_cap(monkeypatch, tmp_path):
    monkeypatch.setattr(etch_ops, "reply_inline_max_bytes", lambda: 1024)
    monkeypatch.delenv("ETCH_REPLY_INLINE", raising=False)

    def reference(text: str) -> dict | None:
        if len(text.encode("utf-8")) <= 1024:
            return None
        path = tmp_path / "spill.json"
        path.write_text(text, encoding="utf-8")
        return {"local_path": str(path), "bytes": len(text.encode("utf-8")), "sha256": "0" * 64}
    monkeypatch.setattr(mcp_server, "_file_reference", reference)
    etch_cli._INLINE_RUN[0] = False
    yield
    etch_cli._INLINE_RUN[0] = False


def _spill_shape(reply: dict) -> None:
    assert SPILL_KEYS <= set(reply) and reply["result_inline"] is False
    assert reply["exit_code"] == 0 and reply["summary"]["rows"]["items"] == 200
    assert reply["summary"]["rows"]["first"][0] == {"n": 0, "pad": "x" * 40}
    assert "etch result" in reply["hint"] and "--inline" in reply["hint"]


def test_cli_verb_json_output_obeys_the_cap(small_cap, capsys) -> None:
    etch_cli._print(BIG)
    _spill_shape(json.loads(capsys.readouterr().out))


def test_mcp_reply_and_cli_print_the_same_spill_shape(small_cap, capsys) -> None:
    etch_cli._print(BIG)
    cli = json.loads(capsys.readouterr().out)
    mcp = json.loads(mcp_server._text_result(BIG)["content"][0]["text"])
    assert cli == mcp
    etch_cli._print_capped(BIG, inline=False)
    assert json.loads(capsys.readouterr().out) == mcp


def test_small_replies_print_unchanged(small_cap, capsys) -> None:
    etch_cli._print({"exit_code": 0, "rows": [1, 2]})
    assert json.loads(capsys.readouterr().out) == {"exit_code": 0, "rows": [1, 2]}


@pytest.mark.parametrize("how", ["flag", "env"])
def test_inline_prints_in_full(small_cap, capsys, monkeypatch, how) -> None:
    if how == "flag":
        etch_cli._INLINE_RUN[0] = True
    else:
        monkeypatch.setenv("ETCH_REPLY_INLINE", "1")
    etch_cli._print(BIG)
    assert json.loads(capsys.readouterr().out) == BIG


def test_global_inline_flag_is_accepted_and_reset_after_the_run(small_cap, capsys) -> None:
    etch_cli.main(["--inline", "search", "selection", "--json"])
    capsys.readouterr()
    assert etch_cli._INLINE_RUN[0] is False


def test_mcp_child_cli_runs_with_full_output(monkeypatch) -> None:
    seen: dict = {}

    class Done:
        returncode, stdout, stderr = 0, "{}", ""

    def fake_run(argv, **kwargs):
        seen.update(kwargs.get("env") or {})
        return Done()
    import subprocess
    monkeypatch.setattr(subprocess, "run", fake_run)
    mcp_server.run_cli(["search", "x"])
    assert seen.get("ETCH_REPLY_INLINE") == "1"


def test_file_result_spill_uses_the_shared_hint() -> None:
    hint = etch_ops.spill_hint(20 * 1024 * 1024)
    assert "over 16 MiB" in hint and "etch result" in hint
    assert "over 32 KiB" in etch_ops.spill_hint(40 * 1024)
