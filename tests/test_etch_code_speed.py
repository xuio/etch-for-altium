"""Code mode speedups: one pre-started, never-used runner (one use per runner kept), Pyodide memory snapshot without
user state, parallel independent reads (etch_api.gather). Fake CPython runner unless the real runtime is present."""
import os
import shutil
import time
from pathlib import Path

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


def _dist(tmp_path):
    dist = tmp_path / "dist"
    dist.mkdir()
    for name in ("pyodide.mjs", "pyodide.asm.js", "pyodide.asm.wasm", "python_stdlib.zip"):
        (dist / name).write_bytes(name.encode())
    return dist


def test_runtime_command_starts_from_a_snapshot_made_once(tmp_path, monkeypatch):
    made = []

    def fake_make(deno, dist, target):
        made.append(target)
        target.write_bytes(b"snap")
        return None
    monkeypatch.setattr(etch_code, "_make_snapshot", fake_make)
    monkeypatch.setattr(etch_code, "snapshot_dir", lambda: tmp_path / "snaps")
    env = {"ETCH_DENO": "/bin/echo", "ETCH_PYODIDE_DIR": str(_dist(tmp_path))}
    cmd = etch_code.runtime_command(env)
    cmd2 = etch_code.runtime_command(env)
    assert cmd == cmd2 and len(made) == 1
    snap = cmd[cmd.index("--snapshot") + 1]
    assert snap.endswith(".snap") and made[0].name.startswith(Path(snap).name) and Path(snap).read_bytes() == b"snap"
    assert any(arg.startswith("--allow-read=") and arg.endswith("," + snap) for arg in cmd)
    assert not any(arg.startswith("--allow-write") for arg in cmd)
    assert etch_code.snapshot_status(env)["state"] == "ready"
    assert "--snapshot" not in etch_code.runtime_command({**env, "ETCH_CODE_SNAPSHOT": "0"})


def test_snapshot_failure_falls_back_to_a_plain_start_with_a_reason(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_code, "_make_snapshot", lambda deno, dist, target: "runtime has no makeMemorySnapshot")
    monkeypatch.setattr(etch_code, "snapshot_dir", lambda: tmp_path / "snaps")
    env = {"ETCH_DENO": "/bin/echo", "ETCH_PYODIDE_DIR": str(_dist(tmp_path))}
    assert "--snapshot" not in etch_code.runtime_command(env)
    status = etch_code.snapshot_status(env)
    assert status["state"] == "failed" and "makeMemorySnapshot" in status["reason"]


@pytest.mark.skipif(not REAL, reason="needs Deno + ETCH_PYODIDE_DIR (optional runtime)")
def test_real_snapshot_runs_leak_nothing_between_runs(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_code, "snapshot_dir", lambda: tmp_path / "snaps")
    cmd = etch_code.runtime_command()
    snap = cmd[cmd.index("--snapshot") + 1]
    before = open(snap, "rb").read()
    pool = etch_code.RunnerPool()
    try:
        first, _ = run("import builtins, sys\nbuiltins.LEAK = 1\nsys.modules['leakmod'] = sys\nLEAK2 = 2\n"
                       "result = etch_api.board.read_thing(a=1)['echo']", pool, command=cmd)
        second, _ = run("import builtins, sys\nresult = [hasattr(builtins, 'LEAK'), 'leakmod' in sys.modules, "
                        "'LEAK2' in globals()]", pool, command=cmd)
    finally:
        pool.close()
    assert first["ok"] and first["result"] == {"a": 1} and "snapshot" in first["runtime"], first
    assert second["ok"] and second["result"] == [False, False, False] and second["runner"] == "warm", second
    assert open(snap, "rb").read() == before


class SlowHost(FakeHost):
    """Recorded-latency host: `serial` s under one lock (Altium's main thread), `free` s outside it (HTTP, completion
    lane, client shaping)."""

    def __init__(self, serial=0.0, free=0.3):
        super().__init__()
        import threading
        self.lock, self.count, self.serial, self.free = threading.Lock(), threading.Lock(), serial, free
        self.active = self.peak = 0

    def __call__(self, name, params):
        with self.count:
            self.active += 1
            self.peak = max(self.peak, self.active)
        with self.lock:
            time.sleep(self.serial)
        time.sleep(self.free)
        with self.count:
            self.active -= 1
            return super().__call__(name, params)


GATHER = ("a, b, c = etch_api.gather(etch_api.board.read_thing.defer(i=1), etch_api.board.read_thing.defer(i=2),\n"
          "                         etch_api.board.read_thing.defer(i=3))\nresult = [a['echo'], b['echo'], c['echo']]")


def test_gather_runs_independent_reads_in_parallel_in_order():
    host = SlowHost(free=0.4)
    t = time.monotonic()
    out, _ = run(GATHER, host=host)
    wall = time.monotonic() - t
    assert out["ok"], out["error"]
    assert out["result"] == [{"i": 1}, {"i": 2}, {"i": 3}] and out["calls"] == 3
    assert [entry["i"] for entry in out["trace"]] == [1, 2, 3] and host.peak == 3 and wall < 1.0


def test_gather_refuses_writes_and_counts_every_call_against_the_cap():
    script = ("r = etch_api.gather(etch_api.board.read_thing.defer(i=1), etch_api.edit.move_part.defer(),\n"
              "                    etch_api.board.read_thing.defer(i=3), return_exceptions=True)\n"
              "result = [x.code if isinstance(x, etch_api.EtchCallError) else x['echo'] for x in r]")
    out, host = run(script, max_calls=2)
    assert out["ok"], out["error"]
    assert out["result"] == [{"i": 1}, "CODE_WRITE_REFUSED", "CODE_CALL_CAP"] and host.calls == [("board.read_thing", {"i": 1})]
    out, _ = run("etch_api.gather(etch_api.edit.move_part.defer())")
    assert out["error"]["code"] == "CODE_WRITE_REFUSED"


def test_gather_concurrency_is_capped():
    host = SlowHost(free=0.2)
    defers = ", ".join(f"etch_api.board.read_thing.defer(i={i})" for i in range(10))
    out, _ = run(f"result = len(etch_api.gather({defers}))", host=host)
    assert out["ok"] and out["result"] == 10 and host.peak == etch_code.GATHER_PARALLEL


def test_mcp_gather_returns_full_replies_from_worker_threads(monkeypatch):
    monkeypatch.setattr(etch_code, "runtime_command", lambda env=None: FAKE)
    server = mcp_server.McpServer(Mock(), profile="hybrid+code")
    seen = []

    def fake_exec(arguments, *, read_only):
        seen.append((arguments["name"], read_only, mcp_server._CODE_HOST_CALL.get(False)))
        return mcp_server._text_result({"value": arguments["params"]})
    monkeypatch.setattr(server, "_exec", fake_exec)
    action = next(a for a, e in sorted(etch_code.surface()[1].items()) if e == "read")
    fam, fn = next((f, n) for f, fns in etch_code.surface()[0].items() for n, a in fns.items() if a == action)
    script = (f"r = etch_api.gather(*[etch_api.{fam}.{fn}.defer() for _ in range(3)])\n"
              "result = [sorted(x) for x in r]")
    reply = server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                           "params": {"name": "etch_code", "arguments": {"script": script}}})
    server._code_pool.close()
    out = __import__("json").loads(reply["result"]["content"][0]["text"])
    assert out["ok"], out["error"]
    assert out["calls"] == 3 and len(seen) == 3 and all(ro and inside for _n, ro, inside in seen)


def test_reference_ships_once_per_runner_and_a_warm_run_ships_only_the_script(tmp_path):
    """The generated reference (~300 KB) goes to each runner once, when it starts (before it is handed out); the run
    line of a warm run carries the script only."""
    log = tmp_path / "lines.log"
    cmd = FAKE + ["--log", str(log)]
    ref = etch_code.reference()
    surface_map, effects = etch_code.surface()
    pool = etch_code.RunnerPool()
    try:
        for _ in range(2):
            out = etch_code.run_script("result = len(etch_api.help.__doc__ or '') >= 0", call_host=lambda n, p: {},
                                       surface_map=surface_map, effects=effects, reference=ref, command=cmd, pool=pool)
            assert out["ok"], out.get("error")
        assert out["runner"] == "warm"
    finally:
        pool.close()
    rows = [line.split() for line in log.read_text().splitlines()]   # "<pid> <op> <bytes>" per received line
    runs = [int(b) for _pid, op, b in rows if op == "run"]
    assert len(runs) == 2 and max(runs) < 1024, rows
    big = [(pid, op) for pid, op, b in rows if int(b) > 100_000]
    assert big and all(op == "setup" for _pid, op in big) and len({pid for pid, _ in big}) == len(big), rows
