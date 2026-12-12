"""RECEIPTFIX1: (1) the copper apply receipt names each blocked net with its reason and codes; (2) a relative
--out of every CLI command resolves against the caller's directory (ETCH_CALLER_CWD), not the process cwd."""
from __future__ import annotations

from pathlib import Path

import pytest

from etch_for_altium import copper_apply, copper_ir, etch_cli
from test_batcha_r2r5 import _blocked_setup


def test_receipt_lists_blocked_nets_with_reason_and_codes(tmp_path):
    bridge, desired, last, plan = _blocked_setup()
    receipt = copper_apply.apply(bridge, "C:/canary/b.PcbDoc", plan, plan["plan_hash"], desired, last_applied=last,
                                 state_path=str(tmp_path / "state.json"), work_dir=str(tmp_path / "w"))
    c = copper_ir.address("C")
    assert receipt["blocked_nets"] == [{"address": c, "reason": "route_refused", "codes": ["ROUTE_VERIFY_SHORT"]}]
    assert c in receipt["unchanged_nets"]  # the copper is unchanged; the list stays backwards compatible


def test_receipt_without_blocked_nets_has_an_empty_list(tmp_path):
    from test_copper_apply import BOARD, DESIRED, FakeBridge, resources
    last = resources(BOARD)
    plan = copper_ir.plan(resources(DESIRED), resources(BOARD), last)
    receipt = copper_apply.apply(FakeBridge(BOARD), "C:/canary/b.PcbDoc", plan, plan["plan_hash"], resources(DESIRED),
                                 last_applied=last, work_dir=str(tmp_path / "w"))
    assert receipt["blocked_nets"] == []


def test_blocked_text_names_each_net():
    lines = copper_apply.blocked_text({"blocked_nets": [{"address": "net:C", "reason": "route_refused",
                                                         "codes": ["ROUTE_VERIFY_SHORT"]}]})
    assert lines == ["blocked net:C (route_refused: ROUTE_VERIFY_SHORT); its copper and state are unchanged"]
    assert copper_apply.blocked_text({"blocked_nets": []}) == []


@pytest.fixture
def caller(monkeypatch, tmp_path):
    runner, home = tmp_path / "runner", tmp_path / "caller"
    runner.mkdir(); home.mkdir()
    monkeypatch.chdir(runner)
    monkeypatch.setenv("ETCH_CALLER_CWD", str(home))
    return runner, home


@pytest.mark.parametrize("argv", [
    ["pcb", "route", "context", "C:/b.PcbDoc", "--out", "ctx.json"],
    ["pcb", "stitch", "plan", "C:/b.PcbDoc", "--out", "ctx.json"],
    ["export", "C:/b.PcbDoc", "--out", "ctx.json"],
])
def test_parsed_relative_out_uses_the_caller_cwd(caller, argv):
    _, home = caller
    args = etch_cli._caller_out(_parse(argv))
    assert Path(args.out) == home / "ctx.json"


def _parse(argv):
    parser = etch_cli._main(argv, parser_only=True)
    args, _ = parser.parse_known_args(argv)
    return args


def test_absolute_and_host_out_are_kept(caller, tmp_path):
    from types import SimpleNamespace
    absolute = tmp_path / "x.json"
    assert etch_cli._caller_out(SimpleNamespace(out=str(absolute))).out == str(absolute)
    assert etch_cli._caller_out(SimpleNamespace(out="C:/work/x.json")).out == "C:/work/x.json"
    assert etch_cli._caller_out(SimpleNamespace(out=None)).out is None
    kept = etch_cli._caller_out(SimpleNamespace(out=Path("d")))
    assert isinstance(kept.out, Path) and kept.out == caller[1] / "d"


def test_api_stubs_writes_into_the_caller_cwd(caller):
    runner, home = caller
    assert etch_cli.main(["api", "stubs", "--out", "stubs"]) == 0
    assert (home / "stubs" / "etch_api").is_dir() and not (runner / "stubs").exists()
