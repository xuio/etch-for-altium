# etch code mode: runs INSIDE the sandbox for every script. Expects two globals from the runner:
# __etch_msg (the JSON run message) and __etch_host_call (str -> str, one synchronous round trip to the host).
# Builds the `etch_api` import surface from the host's surface map (family -> {function: canonical action}),
# runs the script in a fresh namespace and returns one JSON string: {result, stdout, error}.
# This file is not a security boundary: the runtime is (WASM + Deno permissions), and the host authorizes every call.
import io as _io
import json as _json
import sys as _sys
import traceback as _tb
import types as _types

_msg = _json.loads(__etch_msg)  # noqa: F821 (runner global)
_host = __etch_host_call  # noqa: F821 (runner global)


class EtchCallError(Exception):
    """A proxied etch call failed or was refused by the host (code = etch error code)."""

    def __init__(self, code, message, data=None):
        super().__init__(f"{code}: {message}")
        self.code = code
        self.data = data


def _call(action, params):
    reply = _json.loads(_host(_json.dumps({"name": action, "params": params}, default=str)))
    if reply.get("ok"):
        return reply.get("result")
    raise EtchCallError(reply.get("code", "ERROR"), reply.get("message", ""), reply.get("data"))


class _Deferred:
    """One call for etch_api.gather, made by <function>.defer(**params); runs nothing by itself."""
    __slots__ = ("action", "params")

    def __init__(self, action, params):
        self.action, self.params = action, params


def _error_of(reply):
    return EtchCallError(reply.get("code", "ERROR"), reply.get("message", ""), reply.get("data"))


def gather(*calls, return_exceptions=False):
    """Run independent read calls concurrently on the host and return their results in order:
    ``a, b = etch_api.gather(etch_api.x.f.defer(p=1), etch_api.y.g.defer())``. Each call counts against
    max_calls. A failed call raises its EtchCallError (the first one, after all ran) unless
    return_exceptions=True, which puts the error in its place instead."""
    if not all(isinstance(c, _Deferred) for c in calls):
        raise TypeError("gather() takes etch_api.<family>.<function>.defer(**params) items")
    if not calls:
        return []
    reply = _json.loads(_host(_json.dumps({"batch": [{"name": c.action, "params": c.params} for c in calls]},
                                          default=str)))
    if not reply.get("ok"):
        raise _error_of(reply)
    out, first = [], None
    for item in reply.get("results", []):
        if item.get("ok"):
            out.append(item.get("result"))
        else:
            err = _error_of(item)
            out.append(err)
            first = first or err
    if first is not None and not return_exceptions:
        raise first
    return out


_REF = _msg.get("reference") or {}   # action -> generated entry (etch_code.reference); empty = no reference
_ANY = "dict[str, Any]"


def _signature(entry):
    import inspect
    P = inspect.Parameter
    params = [P(name, P.KEYWORD_ONLY, annotation=ann,
                default=P.empty if required else (Ellipsis if default is None else default))
              for name, ann, required, default in entry.get("params", [])]
    if entry.get("open", True):
        params.append(P("params" if not params else "extra", P.VAR_KEYWORD, annotation="Any"))
    return inspect.Signature(params, return_annotation=_ANY)


def _doc_of(action, fn, entry):
    if not entry:
        return f"etch action {action} (proxied; the host checks parameters and access)."
    code_mode = ("callable here" if entry.get("kind") in ("read", "plan")
                 else "refused in code mode (read-only): use the etch tool/CLI")
    return (f"{entry.get('family')}.{fn}{_signature(entry)}\n"
            f"action {action}  effect={entry.get('effect')}  kind={entry.get('kind')} ({code_mode})\n\n"
            f"{entry.get('doc') or entry.get('summary') or ''}")


def _proxy(action, fn):
    def call(**params):
        return _call(action, params)
    call.defer = lambda **params: _Deferred(action, params)
    call.__name__ = fn
    call.__qualname__ = fn
    entry = _REF.get(action)
    call.__doc__ = _doc_of(action, fn, entry)
    if entry:
        call.__signature__ = _signature(entry)
    return call


for _name in [n for n in _sys.modules if n == "etch_api" or n.startswith("etch_api.")]:
    del _sys.modules[_name]
_root = _types.ModuleType("etch_api")
_root.__path__ = []
_root.EtchCallError = EtchCallError
_root.gather = gather
_sys.modules["etch_api"] = _root
for _family, _fns in sorted(_msg.get("surface", {}).items()):
    _mod = _types.ModuleType("etch_api." + _family)
    for _fn, _action in _fns.items():
        setattr(_mod, _fn, _proxy(_action, _fn))
    setattr(_root, _family, _mod)
    _sys.modules["etch_api." + _family] = _mod

_out = _io.StringIO()
_saved = (_sys.stdout, _sys.stderr)
_sys.stdout = _sys.stderr = _out
_ns = {"__name__": "__main__", "etch_api": _root}   # pre-bound; `import etch_api` still works
_error = None
try:
    exec(compile(_msg["script"], "<script>", "exec"), _ns)
except BaseException as _e:  # noqa: BLE001 (SystemExit/KeyboardInterrupt from a script end the run, not the runner)
    _error = {"type": type(_e).__name__, "message": str(_e)[:2000],
              "traceback": "".join(_tb.format_exception(_e))[-4000:]}
    if isinstance(_e, EtchCallError):
        _error["code"] = _e.code
finally:
    _sys.stdout, _sys.stderr = _saved

_result = _ns.get("result")
try:
    _encoded = _json.dumps(_result)
except (TypeError, ValueError):
    _encoded = _json.dumps(repr(_result))
    _error = _error or {"type": "ResultNotJson", "message": "`result` is not JSON-serializable; returned repr()"}
_json.dumps({"result": _json.loads(_encoded), "stdout": _out.getvalue()[-65536:], "error": _error})
