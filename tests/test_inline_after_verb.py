"""BATCH-FIX1: `--inline` after the verb on `etch pull` and `etch job` prints a reply over the 32 KiB cap in full, and
both verbs apply the one size rule (compact UTF-8 JSON over etch_ops.reply_inline_max_bytes() spills)."""
from __future__ import annotations

import hashlib
import json
from unittest.mock import patch

import pytest

from etch_for_altium import etch_cli, etch_ops, mcp_server

BIG = {"status": "succeeded", "rows": [{"n": i, "pad": "x" * 40} for i in range(200)]}
PULL = ["pull", "C:/w/B.PcbDoc", "--bundle", "C:/w/b"]


class _Bridge:
    def __init__(self, value: dict) -> None:
        self.value = value

    def call(self, action: str, params: dict | None = None, **_kw) -> dict:
        return self.value

    def get_job(self, job_id: str) -> dict:
        return self.value

    def wait_job(self, job_id: str) -> dict:
        return self.value


@pytest.fixture
def small_cap(monkeypatch, tmp_path):
    monkeypatch.setattr(etch_ops, "reply_inline_max_bytes", lambda: 1024)
    monkeypatch.delenv("ETCH_REPLY_INLINE", raising=False)

    def reference(text: str) -> dict | None:
        data = text.encode("utf-8")
        if len(data) <= 1024:
            return None
        return {"local_path": str(tmp_path / "spill.json"), "bytes": len(data), "sha256": hashlib.sha256(data).hexdigest()}
    monkeypatch.setattr(mcp_server, "_file_reference", reference)
    etch_cli._INLINE_RUN[0] = False
    yield
    etch_cli._INLINE_RUN[0] = False


@pytest.mark.parametrize("argv", [[*PULL, "--inline"], ["--inline", *PULL], ["job", "j1", "--inline"],
                                  ["job", "j1", "--wait", "--inline"], ["--inline", "job", "j1"]])
def test_inline_parses_before_and_after_the_verb(argv) -> None:
    assert etch_cli.build_parser().parse_args(argv).reply_inline is True


@pytest.mark.parametrize("argv", [PULL, ["job", "j1"]])
def test_without_inline_the_flag_stays_off(argv) -> None:
    assert etch_cli.build_parser().parse_args(argv).reply_inline is False


@pytest.mark.parametrize("argv", [PULL, ["job", "j1"], ["job", "j1", "--wait"]])
def test_over_cap_reply_is_readable_in_full_with_inline_after_the_verb(small_cap, capsys, argv) -> None:
    with patch.object(etch_cli, "_bridge", return_value=_Bridge(BIG)):
        assert etch_cli.main([*argv]) == 0
        spilled = json.loads(capsys.readouterr().out)
        assert spilled["result_inline"] is False and "rows" not in spilled
        assert etch_cli.main([*argv, "--inline"]) == 0
        full = json.loads(capsys.readouterr().out)
    assert full["rows"] == BIG["rows"]          # pull adds its next-step keys around the reply
    # The printed reply is the spilled one: its compact UTF-8 bytes have the result file's size and sha256.
    data = json.dumps(full, separators=(",", ":"), default=str, ensure_ascii=False).encode("utf-8")
    assert len(data) == spilled["result_file"]["bytes"]
    assert hashlib.sha256(data).hexdigest() == spilled["result_file"]["sha256"]
    assert etch_cli._INLINE_RUN[0] is False


def test_pull_and_job_apply_the_same_size_rule(small_cap, capsys) -> None:
    # Just over the cap in compact bytes spills on both verbs; the indented print of a reply under it does not count.
    for size in (900, 1100):
        value = {"status": "succeeded", "blob": "y" * size}
        shapes = []
        for argv in (PULL, ["job", "j1"]):
            with patch.object(etch_cli, "_bridge", return_value=_Bridge(value)):
                etch_cli.main(list(argv))
            shapes.append("result_file" in json.loads(capsys.readouterr().out))
        compact = len(json.dumps(value, separators=(",", ":")).encode("utf-8"))
        assert shapes == [compact > 1024] * 2


def test_spill_hint_names_inline_after_the_verb() -> None:
    assert "--inline" in etch_ops.spill_hint(40_000)
