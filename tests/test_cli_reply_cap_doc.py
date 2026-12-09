"""The inline reply cap of `etch call` / `etch host` behaves as the CHANGELOG states, including the exit codes."""
from __future__ import annotations

import json
from pathlib import Path

from etch_for_altium import etch_cli, etch_ops, mcp_server

ROOT = Path(__file__).resolve().parents[1]


def _unreleased() -> str:
    # Newest section: "## Unreleased" during development, "## <version>" once the release bump renames it.
    text = (ROOT / "CHANGELOG.md").read_text(encoding="utf-8")
    start = text.index("\n## ") + 1
    end = text.index("\n## ", start + 3)
    if text[start:].startswith("## Unreleased"):
        # The release that introduced these notes stays checked while newer work collects under Unreleased.
        end = text.index("\n## ", end + 4)
    return text[start:end]


def test_changelog_names_the_cap_migration_and_exit_codes() -> None:
    notes = " ".join(_unreleased().split())
    assert "the default output is unchanged." not in notes          # contradicted the 32 KiB cap
    assert "the default output is unchanged up to the inline reply cap" in notes
    assert "`etch call X | jq .result`" in notes and "add `--inline` or read `result_file`" in notes
    assert "`RESULT_TOO_LARGE` and the exit code is 1" in notes


def test_over_cap_prints_a_summary_with_exit_0_and_a_failed_write_exits_1(monkeypatch, tmp_path, capsys) -> None:
    monkeypatch.setattr(etch_ops, "reply_inline_max_bytes", lambda: 1024)
    big = {"status": "ok", "result": {"rows": ["x" * 64] * 200}}
    monkeypatch.setattr(mcp_server, "_file_reference", lambda text: {"path": str(tmp_path / "r.json"), "bytes": len(text)})
    assert etch_cli._print_capped(big, inline=False) == 0
    printed = json.loads(capsys.readouterr().out)
    assert "result" not in printed or printed.get("result_inline") is False
    assert etch_cli._print_capped(big, inline=True) == 0
    assert json.loads(capsys.readouterr().out)["result"] == big["result"]

    def refuse(text: str) -> dict:
        raise OSError("disk full")
    monkeypatch.setattr(mcp_server, "_file_reference", refuse)
    assert etch_cli._print_capped(big, inline=False) == 1
    assert json.loads(capsys.readouterr().out)["error"]["code"] == "RESULT_TOO_LARGE"


def test_changelog_states_the_model_transform_change_count() -> None:
    notes = " ".join(_unreleased().split())
    assert "`change_count` now counts only the bodies written (before, every requested body)" in notes
