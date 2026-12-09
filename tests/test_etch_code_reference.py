"""CODEREF1: the generated in-sandbox reference (signature + doc per action) and local discovery (search/help)."""
import ast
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
    assert plan_sig == "(*, ref: 'str', **extra: 'Any') -> 'dict[str, Any]'"
    assert loose_sig == "(**params: 'Any') -> 'dict[str, Any]'"
    assert calls == []


def test_test_only_params_are_left_out_like_the_stub():
    out, _ = run("import inspect\nresult = list(inspect.signature(etch_api.board.board_thing_plan).parameters)")
    assert out["result"] == ["ref", "extra"]


def test_default_run_ships_the_catalogue_reference(monkeypatch):
    """Production callers pass no surface: the run message then carries the full generated reference."""
    sent = {}
    real = etch_code._run_message

    def spy(**kw):
        msg = real(**kw)
        sent.update(msg)
        return msg
    monkeypatch.setattr(etch_code, "_run_message", spy)
    out = etch_code.run_script("result = sum(1 for m in vars(etch_api).values() if hasattr(m, '__path__') is False "
                               "and isinstance(m, type(etch_api)) for f in vars(m).values() "
                               "if callable(f) and hasattr(f, '__signature__'))",
                               call_host=lambda n, p: {}, command=FAKE)
    assert out["ok"], out.get("error")
    assert set(sent["reference"]) == set(etch_code.surface()[1]) and out["result"] == len(sent["reference"])
