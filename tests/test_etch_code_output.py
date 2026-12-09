"""Code mode output budget and safe writes: cut-off message, etch_api.summarize, fields=, no plan/apply in gather."""
import sys
from pathlib import Path

from etch_for_altium import etch_code

FAKE = [sys.executable, "-I", str(Path(__file__).with_name("code_sandbox_fake_runner.py"))]
SURFACE = {"board": {"read_thing": "board.read_thing", "big_read": "board.big_read", "thing_plan": "board.thing_plan",
                     "thing_apply": "board.thing_apply"}}
EFFECTS = {"board.read_thing": "read", "board.big_read": "read", "board.thing_plan": "read",
           "board.thing_apply": "write"}
REFERENCE = {"board.big_read": {"family": "board", "name": "big_read", "effect": "read", "kind": "read",
                                "params": [], "open": True, "fields": ["layers", "path", "rules"]}}


class FakeHost:
    def __init__(self):
        self.calls = []

    def __call__(self, name, params):
        self.calls.append((name, dict(params)))
        return {"path": "a.PcbDoc", "layers": [1, 2], "rules": ["r"] * 3, "partial": True, "echo": params}


def run(script, **kw):
    host = FakeHost()
    out = etch_code.run_script(script, call_host=host, surface_map=SURFACE, effects=EFFECTS, reference=REFERENCE,
                               command=FAKE, **kw)
    return out, host


def test_cut_off_message_says_bytes_cut_calls_and_what_to_do():
    out, _ = run("etch_api.board.read_thing()\netch_api.board.read_thing()\nresult = 'x' * 70000")
    cut = out["truncated"]
    assert out["ok"] and out["partial"]
    assert cut["cut_bytes"] > 0 and cut["bytes"] - cut["cut_bytes"] <= etch_code.OUTPUT_CAP_BYTES
    assert cut["calls"] == 2
    assert "filter in code" in cut["message"] and "summarize" in cut["message"] and "2 etch calls" in cut["message"]


def test_timeout_message_counts_calls_and_says_what_to_do():
    out, _ = run("etch_api.board.read_thing()\nwhile True:\n    pass", timeout_s=2.0)
    err = out["error"]
    assert err["code"] == "CODE_TIMEOUT" and err["calls"] == 1
    assert "1 etch call" in err["message"] and "filter in code" in err["message"]


def test_summarize_gives_a_short_shape():
    out, _ = run("big = {'parts': [{'ref': f'R{i}', 'x': i} for i in range(500)], 'name': 'n' * 300, 'n': 3}\n"
                 "result = etch_api.summarize(big)")
    text = out["result"]
    assert isinstance(text, str) and len(text) < 400
    assert "parts" in text and "list[500]" in text and "ref" in text and "name" in text


def test_summarize_caps_depth_and_length():
    out, _ = run("x = [[[[[1]]]]] * 1000\nresult = etch_api.summarize({str(i): x for i in range(200)})")
    assert len(out["result"]) <= 1200


def test_fields_keeps_only_the_named_keys_and_is_not_sent_to_the_host():
    out, host = run("result = etch_api.board.big_read(fields=['path', 'layers'])")
    assert out["ok"], out["error"]
    assert out["result"] == {"path": "a.PcbDoc", "layers": [1, 2]}
    assert host.calls == [("board.big_read", {})]
    assert out["safety"][0]["partial"] is True   # safety keys are lifted from the full reply


def test_unknown_field_names_the_valid_fields_and_skips_the_host():
    out, host = run("result = etch_api.board.big_read(fields=['path', 'nope'])")
    assert out["error"]["code"] == "UNKNOWN_FIELD"
    assert "nope" in out["error"]["message"] and "layers, path, rules" in out["error"]["message"]
    assert host.calls == []


def test_fields_must_be_a_list_of_names():
    out, host = run("result = etch_api.board.big_read(fields='path')")
    assert out["error"]["code"] == "CODE_BAD_PARAMS" and host.calls == []


def test_fields_on_other_actions_goes_to_the_host_unchanged():
    out, host = run("result = etch_api.board.read_thing(fields=['path'])")
    assert host.calls == [("board.read_thing", {"fields": ["path"]})]


def test_reference_lists_fields_for_the_big_reads_from_the_recorded_replies():
    from etch_for_altium.etch_schemas import RESULTS
    ref = etch_code.reference()
    assert set(etch_code.FIELDS_ACTIONS) <= set(ref) and len(etch_code.FIELDS_ACTIONS) <= 3
    for action in etch_code.FIELDS_ACTIONS:
        assert ref[action]["fields"] == sorted(RESULTS[action]["properties"])
    assert all("fields" not in entry for action, entry in ref.items() if action not in etch_code.FIELDS_ACTIONS)


def test_plan_in_gather_is_refused_reads_still_run():
    out, host = run("a, b = etch_api.gather(etch_api.board.read_thing.defer(), etch_api.board.thing_plan.defer(),"
                    " return_exceptions=True)\nresult = [type(a).__name__, b.code, str(b)]")
    assert out["ok"], out["error"]
    assert out["result"][0] == "dict" and out["result"][1] == "CODE_GATHER_WRITE"
    assert "one at a time" in out["result"][2]
    assert [name for name, _ in host.calls] == ["board.read_thing"]


def test_apply_in_gather_stays_refused_as_a_write():
    out, host = run("etch_api.gather(etch_api.board.thing_apply.defer())")
    assert out["error"]["code"] == "CODE_WRITE_REFUSED" and "read-only" in out["error"]["message"] and host.calls == []


def test_sequential_plan_keeps_working_and_apply_stays_refused():
    out, host = run("p = etch_api.board.thing_plan()\nresult = p['path']\netch_api.board.thing_apply()")
    assert out["result"] == "a.PcbDoc" and out["error"]["code"] == "CODE_WRITE_REFUSED"
    assert [name for name, _ in host.calls] == ["board.thing_plan"]


def test_help_marks_plan_as_not_in_gather():
    ref = {"board.thing_plan": {"family": "board", "name": "thing_plan", "effect": "read", "kind": "plan",
                                "params": [], "open": True}}
    out = etch_code.run_script("result = etch_api.help('board.thing_plan')", call_host=FakeHost(),
                               surface_map=SURFACE, effects=EFFECTS, reference=ref, command=FAKE)
    assert "not in gather" in out["result"]
