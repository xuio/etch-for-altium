# Test-only stand-in for code_sandbox/runner.mjs: plain CPython speaking the same JSON-lines protocol with the same
# prelude, so host-side caps, refusals and the trace are tested without Deno/Pyodide. NOT a sandbox.
import json
import os
import sys

_LOG = sys.argv[sys.argv.index("--log") + 1] if "--log" in sys.argv else None


def received(line, op):
    if _LOG:
        with open(_LOG, "a") as f:
            f.write(f"{os.getpid()} {op} {len(line.encode())}\n")


def send(obj):
    sys.__stdout__.write(json.dumps(obj) + "\n")
    sys.__stdout__.flush()


def host_call(request):
    send({"op": "call", **json.loads(request)})
    return sys.stdin.readline()


send({"op": "ready", "ms": 0, "runtime": "cpython-fake"})
scope = None
for line in iter(sys.stdin.readline, ""):
    msg = json.loads(line)
    received(line, msg.get("op"))
    if msg.get("op") == "setup" and scope is None:
        scope = {"__etch_msg": line, "__etch_host_call": host_call}
        exec(compile(msg["prelude"], "<prelude>", "exec"), scope)
        continue
    if msg.get("op") != "run":
        break
    if scope is None:
        send({"op": "done", "ms": 0, "error": {"type": "SandboxError", "message": "runner setup failed: no setup"}})
        continue
    scope["__etch_script"], scope["__etch_skills"] = msg["script"], msg.get("skills")
    send({"op": "done", "ms": 0, **json.loads(eval("_run(__etch_script, None, __etch_skills)", scope))})
