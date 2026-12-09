# Test-only stand-in for code_sandbox/runner.mjs: plain CPython speaking the same JSON-lines protocol with the same
# prelude, so host-side caps, refusals and the trace are tested without Deno/Pyodide. NOT a sandbox.
import ast
import json
import sys


def send(obj):
    sys.__stdout__.write(json.dumps(obj) + "\n")
    sys.__stdout__.flush()


def host_call(request):
    send({"op": "call", **json.loads(request)})
    return sys.stdin.readline()


send({"op": "ready", "ms": 0, "runtime": "cpython-fake"})
for line in iter(sys.stdin.readline, ""):
    msg = json.loads(line)
    if msg.get("op") != "run":
        break
    tree = ast.parse(msg["prelude"])
    last = tree.body.pop()
    scope = {"__etch_msg": line, "__etch_host_call": host_call}
    exec(compile(tree, "<prelude>", "exec"), scope)
    send({"op": "done", "ms": 0, **json.loads(eval(compile(ast.Expression(last.value), "<prelude>", "eval"), scope))})
