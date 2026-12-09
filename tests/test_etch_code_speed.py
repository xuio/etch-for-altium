"""Code mode speedups: one pre-started, never-used runner (one use per runner kept), Pyodide memory snapshot without
user state, parallel independent reads (etch_api.gather). Fake CPython runner unless the real runtime is present."""
import os
import shutil
import time

import pytest

from unittest.mock import Mock

from etch_for_altium import etch_code, mcp_server
from test_etch_code import EFFECTS, FAKE, SURFACE, FakeHost

PID = "import os\nresult = os.getpid()"
REAL = bool(os.environ.get("ETCH_PYODIDE_DIR") and (os.environ.get("ETCH_DENO") or shutil.which("deno")))


def run(script, pool=None, command=FAKE, host=None, **kw):
    host = host or FakeHost()
    return etch_code.run_script(script, call_host=host, surface_map=SURFACE, effects=EFFECTS, command=command,
                                pool=pool, **kw), host


def alive(pid):
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    return True


def test_prewarm_hands_each_runner_to_exactly_one_run():
    pool = etch_code.RunnerPool()
    try:
        out1, _ = run(PID, pool)
        warm = pool.waiting_pid()
        assert out1["ok"] and out1["runner"] == "cold" and warm not in (None, out1["result"])
        out2, _ = run(PID, pool)
        assert out2["ok"] and out2["runner"] == "warm" and out2["result"] == warm
        assert pool.waiting_pid() not in (None, out1["result"], out2["result"])   # a NEW one waits, never a used one
        assert not alive(out1["result"]) and not alive(out2["result"])            # used runners are gone
        out3, _ = run("result = globals().get('LEAK', 'absent')\nLEAK = 1", pool)
        out4, _ = run("result = globals().get('LEAK', 'absent')", pool)
        assert out3["result"] == out4["result"] == "absent" and out4["runner"] == "warm"
    finally:
        pool.close()
    assert pool.waiting_pid() is None


def test_failed_run_never_returns_its_runner_to_the_pool():
    pool = etch_code.RunnerPool()
    try:
        out1, _ = run(PID, pool)
        out2, _ = run("import time\ntime.sleep(5)", pool, timeout_s=0.5)
        assert out2["error"]["code"] == "CODE_TIMEOUT"
        out3, _ = run(PID, pool)
        assert out3["ok"] and out3["result"] not in (out1["result"],) and alive(out3["result"]) is False
    finally:
        pool.close()


def test_dead_or_foreign_warm_runner_is_not_used():
    pool = etch_code.RunnerPool()
    try:
        run(PID, pool)
        os.kill(pool.waiting_pid(), 9)
        time.sleep(0.2)
        out, _ = run(PID, pool)
        assert out["ok"] and out["runner"] == "cold"
        other = FAKE + ["--other"]
        out, _ = run(PID, pool, command=other)            # a runner started for another command is never taken
        assert out["ok"] and out["runner"] == "cold"
    finally:
        pool.close()


def test_without_a_pool_every_run_is_cold():
    out, _ = run(PID)
    assert out["ok"] and out["runner"] == "cold"


def test_mcp_server_keeps_one_warm_runner_after_the_first_code_call(monkeypatch):
    monkeypatch.setattr(etch_code, "runtime_command", lambda env=None: FAKE)
    server = mcp_server.McpServer(Mock(), profile="hybrid+code")
    runners = []
    for _ in range(3):
        reply = server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                               "params": {"name": "etch_code", "arguments": {"script": PID}}})
        out = __import__("json").loads(reply["result"]["content"][0]["text"])
        runners.append((out["runner"], out["result"]))
    server._code_pool.close()
    assert [kind for kind, _pid in runners] == ["cold", "warm", "warm"] and len({pid for _k, pid in runners}) == 3
