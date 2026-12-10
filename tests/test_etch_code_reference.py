"""CODEREF1: the generated in-sandbox reference (signature + doc per action) and local discovery (search/help)."""
import ast
import json
import sys
from pathlib import Path

from etch_for_altium import etch_code, etch_stubs

FAKE = [sys.executable, "-I", str(Path(__file__).with_name("code_sandbox_fake_runner.py"))]
ROWS = [
    {"action": "board.read_thing", "family": "board", "effect": "read", "description": "Read one thing. Long tail.",
     "params": {}},
    {"action": "board.thing.plan", "family": "board", "effect": "read", "description": "Plan a thing change.",
     "params": {"secret": "test-only"}},
    {"action": "board.thing.apply", "family": "board", "effect": "write-design", "description": "Apply a thing plan.",
     "params": {}},
    {"action": "edit.move_part", "family": "edit", "effect": "write-design", "description": "Move a part.", "params": {}},
    {"action": "edit.loose", "family": "edit", "effect": "read", "description": "No hints at all.", "params": {}},
]
HINTS = {
    "board.read_thing": {"params": {"x": {"type": "integer", "required": True},
                                    "mode": {"type": "string", "enum": ["fast", "full"], "default": "fast"},
                                    "page": {"type": "integer", "default": 0}}},
    "board.thing.plan": {"params": {"ref": {"type": "string", "required": True}, "secret": {"type": "string"}},
                         "closed": False},
    "board.thing.apply": {"params": {"plan_id": {"type": "string", "required": True}}},
    "edit.loose": {"derived": "x"},
    "edit.move_part": {"params": {"x": {"type": "number", "required": True}}},
}


def _fixture():
    surface_map, effects = etch_code.surface(ROWS, frozenset())
    return surface_map, effects, etch_code.reference(ROWS, HINTS, frozenset())


def run(script, **kw):
    surface_map, effects, ref = _fixture()
    calls = []

    def host(name, params):
        calls.append((name, params))
        return {"echo": params}
    out = etch_code.run_script(script, call_host=host, surface_map=surface_map, effects=effects, reference=ref,
                               command=FAKE, **kw)
    return out, calls


def test_every_catalogue_action_has_exactly_one_generated_reference():
    families, effects = etch_code.surface()
    ref = etch_code.reference()
    assert set(ref) == set(effects) and len(ref) > 300          # none missing, none extra
    for action, entry in ref.items():
        assert entry["family"] in families and families[entry["family"]][entry["name"]] == action
        assert entry["kind"] in {"read", "plan", "apply", "write"} and entry["summary"]
        assert isinstance(entry["params"], list)


def test_reference_params_are_the_stub_params():
    """Same generator as `etch describe --stub`: the keyword names (and their order) match the stub's def."""
    ref = etch_code.reference()
    checked = 0
    for action in sorted(ref)[::7]:
        tree = ast.parse(etch_stubs.stub(action) + "    ...\n")
        fn = tree.body[0]
        stub_names = [a.arg for a in fn.args.kwonlyargs] + ([fn.args.kwarg.arg] if fn.args.kwarg else [])
        ours = [p[0] for p in ref[action]["params"]] + (["**"] if ref[action]["open"] else [])
        assert [n for n in ours if n != "**"] == [n for n in stub_names if n not in ("extra", "params")], action
        checked += 1
    assert checked > 40


def test_kinds_are_derived_from_effect_and_name():
    ref = _fixture()[2]
    assert {a: e["kind"] for a, e in ref.items()} == {
        "board.read_thing": "read", "board.thing.plan": "plan", "board.thing.apply": "apply",
        "edit.move_part": "write", "edit.loose": "read"}


def test_functions_carry_generated_signature_and_doc_in_the_sandbox():
    script = ("import inspect\nf = etch_api.board.board_read_thing\ns = inspect.signature(f)\n"
              "result = [str(s), f.__doc__, str(inspect.signature(etch_api.board.board_thing_plan)),"
              " str(inspect.signature(etch_api.edit.edit_loose))]")
    out, calls = run(script)
    assert out["ok"], out.get("error")
    sig, doc, plan_sig, loose_sig = out["result"]
    assert sig == "(*, x: 'int', mode: 'Literal[\"fast\", \"full\"]' = 'fast', page: 'int' = 0) -> 'dict[str, Any]'"
    assert "board.read_thing" in doc and "Read one thing. Long tail." in doc and "kind=read" in doc
    assert f"\nReturns: {etch_code.NO_RESULT_SCHEMA}\n" in doc                # no recorded reply in the fixture
    assert plan_sig == "(*, ref: 'str', **extra: 'Any') -> 'dict[str, Any]'"
    assert loose_sig == "(**params: 'Any') -> 'dict[str, Any]'"
    assert calls == []


def test_test_only_params_are_left_out_like_the_stub():
    out, _ = run("import inspect\nresult = list(inspect.signature(etch_api.board.board_thing_plan).parameters)")
    assert out["result"] == ["ref", "extra"]


def test_default_run_ships_the_catalogue_reference(monkeypatch):
    """Production callers pass no surface: the setup message then carries the full generated reference."""
    sent = {}
    real = etch_code._setup_line

    def spy(**kw):
        line = real(**kw)
        sent.update(json.loads(line))
        return line
    monkeypatch.setattr(etch_code, "_setup_line", spy)
    out = etch_code.run_script("result = sum(1 for m in vars(etch_api).values() if hasattr(m, '__path__') is False "
                               "and isinstance(m, type(etch_api)) for f in vars(m).values() "
                               "if callable(f) and hasattr(f, '__signature__'))",
                               call_host=lambda n, p: {}, command=FAKE)
    assert out["ok"], out.get("error")
    assert set(sent["reference"]) == set(etch_code.surface()[1]) and out["result"] == len(sent["reference"])


def test_search_is_local_ranked_and_bounded():
    script = ("result = [etch_api.search('thing'), etch_api.search('plan thing'), etch_api.search('thing', family='edit'),"
              " etch_api.search('', limit=2), len(etch_api.search('', limit=10**6)), etch_api.search('zzzz')]")
    out, calls = run(script, max_calls=1)
    assert out["ok"], out.get("error")
    every, plan, none_in_edit, first_two, capped, nothing = out["result"]
    assert calls == [] and out["calls"] == 0                       # pure local lookup, no host call
    assert {r["name"] for r in every} == {"board.board_read_thing", "board.board_thing_plan", "board.board_thing_apply"}
    assert plan[0] == {"name": "board.board_thing_plan", "summary": "Plan a thing change.", "kind": "plan"}
    assert none_in_edit == [] and len(first_two) == 2 and capped <= etch_code.SEARCH_LIMIT_MAX and nothing == []
    assert all(set(r) == {"name", "summary", "kind"} for r in every)


def test_search_and_help_do_not_count_against_the_call_cap():
    out, calls = run("etch_api.search('thing'); etch_api.help('board.board_read_thing')\n"
                     "result = etch_api.board.board_read_thing(x=1)", max_calls=1)
    assert out["ok"], out.get("error")
    assert out["result"] == {"echo": {"x": 1}} and len(calls) == 1


def test_help_gives_the_full_generated_doc_by_any_name():
    script = ("h = etch_api.help\nresult = [h('board.board_read_thing'), h('board.read_thing'),"
              " h(etch_api.board.board_read_thing), h('edit.move_part'), h('nope.thing')]")
    out, _ = run(script)
    assert out["ok"], out.get("error")
    by_path, by_action, by_fn, write, unknown = out["result"]
    assert by_path == by_action == by_fn
    assert "board.board_read_thing(*, x: 'int'" in by_path and "Read one thing. Long tail." in by_path
    assert "callable here" in by_path and "refused in code mode" in write and "\nReturns: " in by_path
    assert unknown.startswith("unknown etch action 'nope.thing'") and "etch_api.search" in unknown
    assert all(len(text) <= etch_code.HELP_CHARS_MAX for text in out["result"])


def test_search_detail_levels_and_argument_names():
    script = ("s = etch_api.search\nresult = [s('thing', detail='name'), s('plan_id'), s('thing plan', detail='full'),"
              " len(s('')), len(s('', limit=50))]")
    out, _ = run(script)
    assert out["ok"], out.get("error")
    names, by_arg, full, default_n, fifty = out["result"]
    assert all(set(r) == {"name", "kind"} for r in names) and len(names) == 3
    assert [r["name"] for r in by_arg] == ["board.board_thing_apply"]          # matched on a parameter name
    assert set(full[0]) == {"name", "summary", "kind", "signature", "returns"} and full[0]["name"] == "board.board_thing_plan"
    assert default_n == etch_code.SEARCH_LIMIT_DEFAULT == 5 and fifty == 5   # 5 actions in the fixture


def test_return_format_comes_from_the_result_schemas():
    from etch_for_altium import etch_schemas
    ref = etch_code.reference()
    with_schema = [a for a in etch_schemas.RESULTS if a in ref]
    assert with_schema and all(ref[a]["returns"][:1] in "{[" for a in with_schema)
    assert "paging" in ref["pcb.query"]["returns"]
    assert all(e["returns"] == etch_code.NO_RESULT_SCHEMA for a, e in ref.items() if a not in etch_schemas.RESULTS)


def test_unknown_function_suggests_the_closest_names():
    out, _ = run("etch_api.board.board_read_thng(x=1)")
    assert out["error"]["type"] == "AttributeError"
    assert "board_read_thing" in out["error"]["message"] and "etch_api.search" in out["error"]["message"]



def test_closest_names_are_stub_paths_never_wire_names():
    # the wire name board.read_thing is not callable as etch_api.board.read_thing: the hint names the stub path
    out, _ = run("etch_api.board.read_thing()")
    named = out["error"]["message"].split("closest: ", 1)[1].split(". Use", 1)[0].split(", ")
    assert named[0] == "board.board_read_thing" and "board.read_thing" not in named
    out, _ = run("result = etch_api.help('board.read_thng')")
    assert "board.board_read_thing" in out["result"] and "'board.read_thing'" not in out["result"].split("closest")[1]

def test_bad_arguments_get_the_expected_signature():
    from etch_for_altium.etch_code import CodeCallRefused
    surface_map, effects, ref = _fixture()

    def host(name, params):
        raise CodeCallRefused("UNKNOWN_FIELD", "unknown field 'xx'")
    out = etch_code.run_script("etch_api.board.board_read_thing(xx=1)", call_host=host, surface_map=surface_map,
                               effects=effects, reference=ref, command=FAKE)
    msg = out["error"]["message"]
    assert out["error"]["code"] == "UNKNOWN_FIELD" and "unknown field 'xx'" in msg
    assert "expected board.board_read_thing(*, x: 'int'" in msg and "did you mean: x" in msg


@__import__("pytest").mark.skipif(
    not (__import__("os").environ.get("ETCH_PYODIDE_DIR") and (__import__("os").environ.get("ETCH_DENO")
                                                                or __import__("shutil").which("deno"))),
    reason="needs Deno + ETCH_PYODIDE_DIR (optional runtime)")
def test_real_pyodide_full_catalogue_search_and_help():
    script = ("import inspect\nhits = etch_api.search('selection')\nf = etch_api.workspace.altium_selection_get\n"
              "result = [hits[0]['name'], str(inspect.signature(f)), etch_api.help(f)[:200]]")
    out = etch_code.run_script(script, call_host=lambda n, p: {}, max_calls=1)
    assert out["ok"], out.get("error")
    assert out["result"][0] == "workspace.altium_selection_get" and "page_size: 'int' = 200" in out["result"][1]
    assert out["calls"] == 0 and "kind=read" in out["result"][2]


DISCOVER = (
    "picked = []\n"
    "for words in ('current selection', 'pcb query expression', 'outjob inspect'):\n"
    "    hit = etch_api.search(words, detail='full', limit=1)[0]\n"
    "    assert hit['kind'] in ('read', 'plan'), hit\n"
    "    family, fn = hit['name'].split('.', 1)\n"
    "    doc = etch_api.help(hit['name'])\n"
    "    picked.append(getattr(getattr(etch_api, family), fn).__etch_action__)\n"
    "replies = etch_api.gather(*[getattr(getattr(etch_api, h.split('.')[0]), h.split('.', 1)[1]).defer()\n"
    "                            for h in [r['name'] for w in ('current selection', 'pcb query expression',\n"
    "                                                          'outjob inspect') for r in etch_api.search(w, limit=1)]])\n"
    "result = {'picked': picked, 'replies': len(replies)}\n")


def test_offline_proof_a_script_finds_and_calls_three_unnamed_actions(monkeypatch):
    """CODEREF1 item 4: ONE etch_code tool call discovers 3 actions by words only (search/help, no extra tool call
    such as etch_search/etch_describe) and calls exactly those 3 on the host."""
    import json
    from unittest.mock import Mock
    from etch_for_altium import mcp_server
    monkeypatch.setattr(etch_code, "runtime_command", lambda env=None: FAKE)
    server = mcp_server.McpServer(Mock(), profile="hybrid+code")
    seen = []

    def fake_exec(arguments, *, read_only):
        seen.append((arguments["name"], read_only))
        return mcp_server._text_result({"value": 1})
    monkeypatch.setattr(server, "_exec", fake_exec)
    assert not any(name in DISCOVER for name in ("altium.selection.get", "pcb.query", "outjob.inspect"))
    reply = server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                           "params": {"name": "etch_code", "arguments": {"script": DISCOVER}}})
    out = json.loads(reply["result"]["content"][0]["text"])
    assert out["ok"], out.get("error")
    assert out["result"]["picked"] == ["altium.selection.get", "pcb.query", "outjob.inspect"]
    assert sorted(seen) == sorted((a, True) for a in out["result"]["picked"]) and out["calls"] == 3
