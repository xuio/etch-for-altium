"""etch_code REPL sessions (H130-H132): state kept per session, cleared on write / fingerprint change / idle /
eviction / too large; isolation between sessions. The CodeSessions rules run without a runtime; the sandbox
persistence tests need Deno + ETCH_PYODIDE_DIR (optional runtime)."""
import json
import os
import shutil
import sys
from pathlib import Path
from unittest.mock import Mock

import pytest

sys.path.insert(0, str(Path(__file__).parent))
from test_etch_code import EFFECTS, SURFACE, FakeHost  # noqa: E402

from etch_for_altium import etch_code, managed_bridge, mcp_server  # noqa: E402

STATE = {"defs": ["import math"], "vars": "AAAA"}


class Clock:
    def __init__(self):
        self.t = 1000.0

    def __call__(self):
        return self.t


def kept(sessions, name, fp="f1", state=STATE):
    got, cleared = sessions.begin(name, fp)
    sessions.end(name, state, fp)
    return got, cleared


def test_state_persists_and_sessions_are_isolated():
    s = etch_code.CodeSessions(Clock())
    assert kept(s, "a") == (None, None)
    assert s.begin("a", "f1") == (STATE, None)
    assert s.begin("b", "f1") == (None, None)       # another session sees nothing of a
    assert s.info("a")["runs"] == 1 and s.names() == ["a", "b"]


def test_write_clears_every_session_and_says_so():
    s = etch_code.CodeSessions(Clock())
    kept(s, "a")
    kept(s, "b")
    assert s.clear_all("write") == 2
    assert s.begin("a", "f1") == (None, "write") and s.begin("b", "f1") == (None, "write")


def test_write_during_a_run_drops_the_new_state():
    s = etch_code.CodeSessions(Clock())
    s.begin("a", "f1")
    s.clear_all("write")                              # nothing kept yet: no pending reason
    kept(s, "a")
    s.begin("a", "f1")
    s.clear_all("write")
    assert s.end("a", STATE, "f1") == "write" and s.begin("a", "f1") == (None, None)


def test_fingerprint_change_clears():
    s = etch_code.CodeSessions(Clock())
    kept(s, "a", fp="f1")
    assert s.begin("a", "f2") == (None, "fingerprint")
    kept(s, "a", fp="f1")
    assert s.begin("a", None) == (None, "fingerprint")   # unreadable fingerprint with a kept state


def test_idle_expiry_on_a_fake_clock():
    clock = Clock()
    s = etch_code.CodeSessions(clock)
    kept(s, "a")
    clock.t += etch_code.SESSION_IDLE_S - 1
    assert s.begin("a", "f1") == (STATE, None)
    s.end("a", STATE, "f1")
    clock.t += etch_code.SESSION_IDLE_S + 1
    assert s.begin("a", "f1") == (None, "idle")


def test_ninth_session_evicts_the_least_recently_used():
    clock = Clock()
    s = etch_code.CodeSessions(clock)
    for i in range(8):
        clock.t += 1
        kept(s, f"s{i}")
    clock.t += 1
    s.begin("s0", "f1")                                # s0 used again: s1 is now the oldest
    clock.t += 1
    kept(s, "s8")
    assert len(s.names()) == 8 and "s1" not in s.names() and "s0" in s.names()
    assert s.begin("s1", "f1") == (None, "evicted")


def test_state_over_the_cap_is_not_kept():
    s = etch_code.CodeSessions(Clock(), cap_bytes=100)
    s.begin("a", "f1")
    assert s.end("a", {"defs": [], "vars": "x" * 200}, "f1") == "too_large"
    assert s.begin("a", "f1") == (None, None) and s.info("a")["bytes"] == 0


def test_workspace_fingerprint_ignores_volatile_keys():
    one = etch_code.workspace_fingerprint({"projects": [{"name": "P", "documents": 3}], "job_id": "j1",
                                           "elapsed_ms": 12})
    two = etch_code.workspace_fingerprint({"projects": [{"name": "P", "documents": 3}], "job_id": "j2",
                                           "elapsed_ms": 40})
    assert one == two != etch_code.workspace_fingerprint({"projects": [{"name": "P", "documents": 4}]})


def test_bridge_before_submit_sees_every_job(monkeypatch):
    bridge = managed_bridge.ManagedBridge("http://127.0.0.1:1", "t")
    seen = []
    mcp_server._watch_writes(bridge, lambda action, params: seen.append((action, params)))
    monkeypatch.setattr(managed_bridge.ManagedBridge, "_request", lambda *a, **k: {"id": "j1", "status": "queued"})
    bridge.submit("workspace.inspect", {"x": 1})
    assert seen == [("workspace.inspect", {"x": 1})]


def test_mcp_server_clears_sessions_on_a_non_read_job_only():
    bridge = Mock()
    server = mcp_server.McpServer(bridge, profile="hybrid+code")
    assert bridge.before_submit == server._job_submitted
    server._job_submitted("schematic.place_part", {})  # no sessions yet: nothing to do
    server._code_sessions = etch_code.CodeSessions(Clock())
    kept(server._code_sessions, "a")
    server._job_submitted("workspace.inspect", {})
    assert server._code_sessions.begin("a", "f1") == (STATE, None)
    server._code_sessions.end("a", STATE, "f1")
    write = next(a for a, e in sorted(etch_code.surface()[1].items()) if e not in etch_code.READ_EFFECTS)
    server._job_submitted(write, {})
    assert server._code_sessions.begin("a", "f1") == (None, "write")
    server._job_submitted("no.such.action", {})        # undeclared = treated as a write
    assert server._code_sessions.info("a")["bytes"] == 0


def test_mcp_etch_code_schema_has_session():
    tool = next(t for t in mcp_server.PROFILES["hybrid+code"] if t["name"] == "etch_code")
    assert tool["inputSchema"]["properties"]["session"]["type"] == "string"


def test_mcp_dispatch_passes_session_through_the_guard(monkeypatch):
    # the live run found it: the schema listed session, but the guard's declared params for etch_code did not
    server = mcp_server.McpServer(Mock(), profile="hybrid+code")
    seen = {}
    monkeypatch.setattr(server, "_code", lambda arguments: seen.update(arguments) or mcp_server._text_result({"ok": True}))
    reply = server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                           "params": {"name": "etch_code", "arguments": {"script": "result = 1", "session": "s1"}}})
    assert "UNDECLARED" not in json.dumps(reply) and seen.get("session") == "s1"


RUNTIME = bool(os.environ.get("ETCH_PYODIDE_DIR") and (os.environ.get("ETCH_DENO") or shutil.which("deno")))
needs_runtime = pytest.mark.skipif(not RUNTIME, reason="needs Deno + ETCH_PYODIDE_DIR (optional runtime)")


def repl(sessions, script, name=None, fp="f1"):
    return etch_code.run_script(script, call_host=FakeHost(), surface_map=SURFACE, effects=EFFECTS,
                                sessions=sessions, session=name, fingerprint=lambda: fp)


@needs_runtime
def test_real_sandbox_keeps_variables_defs_and_imports_across_runs():
    s = etch_code.CodeSessions(Clock())
    one = repl(s, "import math\ndef twice(v):\n    return 2 * v\nrows = etch_api.board.read_thing(a=1)['echo']\n"
                  "result = 1")
    assert one["ok"], one.get("error")
    assert one["session"]["run"] == 1 and {"rows", "twice"} <= set(one["session"]["kept"])
    two = repl(s, "result = [rows, twice(math.floor(2.5))]")
    assert two["ok"], two.get("error")
    assert two["result"] == [{"a": 1}, 4] and two["session"]["run"] == 2 and two["session"]["cleared"] is None
    other = repl(s, "result = 'rows' in globals()", name="other")
    assert other["result"] is False


@needs_runtime
def test_real_sandbox_says_why_the_state_is_gone():
    s = etch_code.CodeSessions(Clock())
    repl(s, "x = 5\nresult = x")
    s.clear_all("write")
    out = repl(s, "result = 'x' in globals()")
    assert out["result"] is False and out["session"]["cleared"] == "write" and "write" in out["session"]["note"]
    repl(s, "x = 6\nresult = x")
    out = repl(s, "result = 'x' in globals()", fp="f2")
    assert out["result"] is False and out["session"]["cleared"] == "fingerprint"
    repl(s, "x = 7\nresult = etch_api.session.reset()")
    out = repl(s, "result = ['x' in globals(), etch_api.session.info()['session']]", fp="f2")
    assert out["result"] == [False, "default"]
