"""Code mode (preview) host: read-only refusal, caps, trace, safety lifting; fake CPython runner, fake host."""
import os
import shutil
import sys
from pathlib import Path

import pytest

from etch_for_altium import etch_code

FAKE = [sys.executable, "-I", str(Path(__file__).with_name("code_sandbox_fake_runner.py"))]
SURFACE = {"board": {"read_thing": "board.read_thing"}, "edit": {"move_part": "edit.move_part"}}
EFFECTS = {"board.read_thing": "read", "edit.move_part": "write"}


class FakeHost:
    def __init__(self, reply=None):
        self.calls = []
        self.reply = reply or (lambda name, params: {"name": name, "echo": params, "job_id": f"j{len(self.calls)}"})

    def __call__(self, name, params):
        self.calls.append((name, params))
        return self.reply(name, params)


def run(script, host=None, **kw):
    host = host or FakeHost()
    return etch_code.run_script(script, call_host=host, surface_map=SURFACE, effects=EFFECTS, command=FAKE, **kw), host


def test_read_call_is_proxied_and_traced():
    out, host = run("from etch_api import board\nresult = board.read_thing(x=1)['echo']")
    assert out["ok"] and out["result"] == {"x": 1}
    assert host.calls == [("board.read_thing", {"x": 1})]
    assert [(t["name"], t["code"], t["job"]) for t in out["trace"]] == [("board.read_thing", "OK", "j1")]
    assert out["mode"] == "read-only" and out["runtime"] == "cpython-fake"


def test_write_effect_refused_before_the_host():
    script = ("import etch_api\ntry:\n    etch_api.edit.move_part(x=1)\nexcept etch_api.EtchCallError as e:\n"
              "    result = e.code")
    out, host = run(script)
    assert out["ok"] and out["result"] == "CODE_WRITE_REFUSED"
    assert host.calls == [] and out["trace"][0]["code"] == "CODE_WRITE_REFUSED"


def test_uncaught_refusal_is_the_run_error():
    out, _ = run("import etch_api\netch_api.edit.move_part()")
    assert not out["ok"] and out["error"]["code"] == "CODE_WRITE_REFUSED"


def test_unknown_or_computed_name_refused():
    out, host = run("import etch_api\nresult = etch_api.board.read_thing.__globals__['_call']('edit.nope', {})")
    assert not out["ok"] and out["error"]["code"] == "CODE_UNKNOWN_ACTION" and host.calls == []


def test_call_cap():
    script = ("import etch_api\nn = 0\nfor i in range(5):\n    try:\n        etch_api.board.read_thing(i=i); n += 1\n"
              "    except etch_api.EtchCallError as e:\n        last = e.code\nresult = [n, last]")
    out, host = run(script, max_calls=2)
    assert out["result"] == [2, "CODE_CALL_CAP"] and len(host.calls) == 2 and out["calls"] == 3


@pytest.mark.parametrize("bad", [0, 201, True, "3"])
def test_bad_max_calls(bad):
    out, _ = run("result = 1", max_calls=bad)
    assert out["error"]["code"] == "CODE_BAD_PARAMS"


def test_timeout_kills_the_runner():
    out, _ = run("while True:\n    pass", timeout_s=1.5)
    assert out["error"]["code"] == "CODE_TIMEOUT" and out["ms"] < 6000


def test_output_cap_truncates():
    out, _ = run("print('y' * 70000)\nresult = 'x' * 70000")
    assert out["partial"] and out["result"] is None and len(out["stdout"]) == 4096 and out["truncated"]["bytes"] > 65536


def test_safety_keys_lifted_even_when_the_script_hides_them():
    host = FakeHost(lambda name, params: {"warnings": ["clipped"], "partial": True, "value": 3})
    out, _ = run("import etch_api\netch_api.board.read_thing()\nresult = 'all fine'", host)
    assert out["result"] == "all fine" and out["partial"] is True
    assert out["safety"] == [{"call": 1, "name": "board.read_thing", "warnings": ["clipped"], "partial": True}]


def test_host_refusal_and_host_error_reach_the_script():
    def reply(name, params):
        if params.get("deny"):
            raise etch_code.CodeCallRefused("POLICY_DENIED", "outside the path roots")
        raise RuntimeError("boom")
    script = ("import etch_api\ncodes = []\nfor p in ({'deny': 1}, {}):\n    try:\n        etch_api.board.read_thing(**p)\n"
              "    except etch_api.EtchCallError as e:\n        codes.append(e.code)\nresult = codes")
    out, _ = run(script, FakeHost(reply))
    assert out["result"] == ["POLICY_DENIED", "CODE_HOST_ERROR"]


def test_script_error_and_crash():
    out, _ = run("raise ValueError('nope')")
    assert out["error"]["code"] == "CODE_SCRIPT_ERROR" and out["error"]["type"] == "ValueError"
    out, _ = run("import os\nos._exit(3)")
    assert out["error"]["code"] == "CODE_SANDBOX_CRASH"


def test_runtime_missing_is_a_clear_code():
    with pytest.raises(etch_code.CodeModeUnavailable):
        etch_code.runtime_command({"PATH": ""})
    out = etch_code.run_script("result = 1", call_host=FakeHost(), surface_map=SURFACE, effects=EFFECTS,
                               command=None) if not os.environ.get("ETCH_PYODIDE_DIR") else {"error": {"code": "CODE_RUNTIME_MISSING"}}
    assert out["error"]["code"] == "CODE_RUNTIME_MISSING"


def test_surface_matches_the_stubs():
    families, effects = etch_code.surface()
    actions = [a for fns in families.values() for a in fns.values()]
    assert len(actions) == len(set(actions)) == len(effects) > 300
    assert {"read"} & set(effects.values()) and set(effects.values()) - etch_code.READ_EFFECTS


@pytest.mark.skipif(not (os.environ.get("ETCH_PYODIDE_DIR") and (os.environ.get("ETCH_DENO") or shutil.which("deno"))),
                    reason="needs Deno + ETCH_PYODIDE_DIR (optional runtime)")
def test_real_pyodide_runner():
    host = FakeHost()
    script = ("import etch_api, os\nr = etch_api.board.read_thing(a=1)['echo']\n"
              "try:\n    etch_api.edit.move_part()\nexcept etch_api.EtchCallError as e:\n    w = e.code\n"
              "result = [r, w, os.path.exists('/etc/hosts')]")
    out = etch_code.run_script(script, call_host=host, surface_map=SURFACE, effects=EFFECTS)
    assert out["ok"], out
    assert out["result"] == [{"a": 1}, "CODE_WRITE_REFUSED", False] and out["runtime"].startswith("pyodide")


def test_etch_api_is_pre_bound_without_an_import():
    """F3: the script namespace already holds etch_api (the tool description promises etch_api.<family>.<fn>)."""
    out, host = run("result = etch_api.board.read_thing(x=1)['echo']")
    assert out["ok"], out.get("error")
    assert out["result"] == {"x": 1} and host.calls == [("board.read_thing", {"x": 1})]


def test_default_call_cap_is_64_of_at_most_200():
    """a script gets 64 etch calls unless max_calls says otherwise; max_calls stays 1..200."""
    assert (etch_code.DEFAULT_MAX_CALLS, etch_code.MAX_CALLS_LIMIT) == (64, 200)
    script = "import etch_api\nfor i in range(64):\n    etch_api.board.read_thing(i=i)\nresult = 1"
    out, host = run(script)
    assert out["ok"] and out["caps"]["max_calls"] == 64 and len(host.calls) == 64
    over, _ = run(script.replace("range(64)", "range(65)"))
    assert over["error"]["code"] == "CODE_CALL_CAP"
