"""UX-1: friction the benchmark lanes hit (CHECKPOINT-LIVE, BUILD5E, SYM-FIX1C), one test per item."""
from __future__ import annotations

import pytest

from etch_for_altium import copper_ir, etch_cli, etch_daily, etch_errors, mcp_server
from etch_for_altium.desired_state import plan

from test_desired_state import graph, resource

# A VM path cut by a POSIX `echo` at "\ckptlive" (backslash-c = stop output) arrives as this.
CUT = "C:\\Etch\\instances\\par5\\work"


def test_full_board_path_with_backslash_c_is_a_pcb_pull():
    assert etch_cli._pull_kind("C:\\Etch\\instances\\par5\\work\\ckptlive\\proj\\Bench1\\Bench1.PcbDoc") == "pcb"


@pytest.mark.parametrize("refuse", [lambda p: etch_cli._pull_kind(p),
                                    lambda p: mcp_server._etch_pull(None, {"path": p})])
def test_unsupported_pull_path_names_the_full_path_suffixes_and_echo_hint(refuse):
    with pytest.raises(etch_daily.InputError) as exc:
        refuse(CUT)
    message = str(exc.value)
    assert exc.value.code == "PATH_TYPE_UNSUPPORTED" and f'"{CUT}"' in message
    assert ".PcbDoc" in message and "backslash-c" in message and "printf" in message
    with pytest.raises(etch_daily.InputError) as exc:
        refuse("C:\\w\\B.Foo")                                    # a suffix, just not a pullable one: no echo hint
    assert ".PcbDoc" in str(exc.value) and "backslash-c" not in str(exc.value)
    assert "printf" in etch_errors.hint({"code": "PATH_TYPE_UNSUPPORTED"})


def test_pull_of_a_net_without_copper_hints_plan_treats_it_as_add():
    raw = {"copper_routes": [{"net": "GND", "segments": []}], "copper_missing": ["LED_G"]}
    value = copper_ir.pull_reply(dict(raw), ['pcb.copper.net["GND"]', 'pcb.copper.net["LED_G"]'])
    assert value["copper"]["missing"] == ['pcb.copper.net["LED_G"]']
    assert "plan-copper" in value["copper"]["missing_hint"] and "add" in value["copper"]["missing_hint"]
    clean = copper_ir.pull_reply({"copper_routes": [{"net": "GND", "segments": []}]}, ['pcb.copper.net["GND"]'])
    assert "missing_hint" not in clean["copper"]


def test_plan_of_an_edited_observe_resource_says_set_ownership_managed():
    observed = graph([resource("text.a", "x", ownership="observe")])
    edited = plan(graph([resource("text.a", "y", ownership="observe")]), observed)["operations"][0]
    assert edited["action"] == "preserve" and '"ownership": "managed"' in edited["reason"]
    same = plan(graph([resource("text.a", "x", ownership="observe")]), observed)["operations"][0]
    assert same["reason"] == "ownership mode observe"                # nothing to apply: no hint


def test_inspection_parameter_renamed_hint_names_page_limit():
    assert "page_limit" in etch_errors.hint({"code": "INSPECTION_PARAMETER_RENAMED"})
