"""The inline reply cap of `etch call` / `etch host` behaves as the CHANGELOG states, including the exit codes."""
from __future__ import annotations

import json
from pathlib import Path

from etch_for_altium import etch_cli, etch_ops, mcp_server

ROOT = Path(__file__).resolve().parents[1]


def _released_sections() -> list[str]:
    # Every released section ("## <version>", whitespace-normalised); "## Unreleased" collects newer work and is skipped.
    # A statement passes when any released section holds it, so the test stays true across later releases.
    text = (ROOT / "CHANGELOG.md").read_text(encoding="utf-8")
    parts = text.split("\n## ")[1:]
    return [" ".join(part.split()) for part in parts if not part.startswith("Unreleased")]


def _released(phrase: str) -> bool:
    return any(phrase in section for section in _released_sections())


def test_changelog_names_the_cap_migration_and_exit_codes() -> None:
    assert not _released("the default output is unchanged.")     # contradicted the 32 KiB cap
    assert _released("the default output is unchanged up to the inline reply cap")
    assert _released("`etch call X | jq .result`") and _released("add `--inline` or read `result_file`")
    assert _released("`RESULT_TOO_LARGE` and the exit code is 1")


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
    assert _released("`change_count` now counts only the bodies written (before, every requested body)")
