"""Input checks of `etch result` paging and JSON-object CLI flags give a clear error, not a parser traceback."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import etch_cli, etch_daily, etch_result_pages


@pytest.mark.parametrize("limit", ["abc", "5", True, False, 2.9, 3.0, [1]])
def test_result_page_limit_must_be_a_plain_int(tmp_path, limit) -> None:
    with pytest.raises(etch_daily.InputError) as error:
        etch_result_pages.page(str(tmp_path / "missing.json"), limit=limit)
    assert error.value.code == "ARGUMENT_INVALID"


@pytest.mark.parametrize("text", ["missing.json", "./sub/missing", "C:\\\\w\\\\missing.txt"])
def test_json_object_flag_names_a_missing_file(tmp_path, monkeypatch, text) -> None:
    monkeypatch.chdir(tmp_path)
    with pytest.raises(ValueError, match="file not found"):
        etch_cli._json_object(text, "--violation")


def test_json_object_flag_reads_inline_and_file(tmp_path) -> None:
    assert etch_cli._json_object('{"a": 1}', "--violation") == {"a": 1}
    path = tmp_path / "v.json"
    path.write_text(json.dumps({"b": 2}), encoding="utf-8")
    assert etch_cli._json_object(str(path), "--violation") == {"b": 2}
