"""The `etch` argument parser is built once per process (a build costs ~30 ms; describe parity makes ~1100 calls)."""
from __future__ import annotations

from etch_for_altium import etch_cli, etch_cli_ux as ux


def _count_root_builds(monkeypatch) -> list[int]:
    builds = [0]

    class CountingParser(ux.EtchParser):
        def __init__(self, *args, **kwargs):
            if kwargs.get("prog") == "etch":
                builds[0] += 1
            super().__init__(*args, **kwargs)

    monkeypatch.setattr(ux, "EtchParser", CountingParser)
    monkeypatch.setattr(etch_cli, "_PARSER_CACHE", [None], raising=False)
    return builds


def test_parser_is_built_once_per_process(monkeypatch, capsys):
    builds = _count_root_builds(monkeypatch)
    replies = []
    for _ in range(3):
        assert etch_cli.main(["describe", "altium.selection.get", "--stub"]) == 0
        replies.append(capsys.readouterr().out)
    etch_cli.build_parser().parse_args(["status"])
    assert builds[0] == 1
    assert replies[0] and replies.count(replies[0]) == 3      # the shared parser gives the same reply every time


def test_parser_rebuilds_when_a_default_variable_changes(monkeypatch):
    builds = _count_root_builds(monkeypatch)
    monkeypatch.delenv("ETCH_TIMEOUT", raising=False)
    assert etch_cli.build_parser().parse_args(["status"]).timeout == 30.0
    monkeypatch.setenv("ETCH_TIMEOUT", "7")
    assert etch_cli.build_parser().parse_args(["status"]).timeout == 7.0
    assert builds[0] == 2


def test_help_command_block_does_not_leak_into_the_shared_parser(monkeypatch, capsys):
    _count_root_builds(monkeypatch)
    plain = etch_cli.build_parser().format_help()
    try:
        etch_cli.main(["--help-all"])
    except SystemExit:
        pass
    assert "Lab and internal" in capsys.readouterr().out
    assert etch_cli.build_parser().format_help() == plain
