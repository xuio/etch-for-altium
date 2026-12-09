# etch code mode: runs INSIDE the sandbox, once per (one-use) runner, when the runner gets its setup message (before it
# is handed to a run). Expects two globals from the runner: __etch_msg (the JSON setup message: surface, reference,
# discovery) and __etch_host_call (str -> str, one synchronous round trip to the host). Builds the `etch_api` import
# surface from the host's surface map (family -> {function: canonical action}) and defines _run(script), which the
# runner calls for the run: the script runs in a fresh namespace, or in the session's restored one (REPL: kept
# top-level def/class/import statements replayed, kept variables unpickled); returns one JSON string:
# {result, stdout, error, state?}.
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


_ARG_CODES = frozenset({"UNKNOWN_FIELD", "FIELD_REQUIRED", "INVALID_PARAMS", "INVALID_FIELD_TYPE"})


def _call(action, params):
    reply = _json.loads(_host(_json.dumps({"name": action, "params": params}, default=str)))
    if reply.get("ok"):
        return reply.get("result")
    raise _error_of(reply, action, params)


class _Deferred:
    """One call for etch_api.gather, made by <function>.defer(**params); runs nothing by itself."""
    __slots__ = ("action", "params")

    def __init__(self, action, params):
        self.action, self.params = action, params


def _error_of(reply, action=None, params=None):
    """The script-side error of a failed call; a bad-argument code also names the expected signature and the closest
    known parameter names of each unknown keyword."""
    code, message = reply.get("code", "ERROR"), reply.get("message", "")
    entry = _REF.get(action) if action else None
    if code in _ARG_CODES and entry:
        import difflib
        known = [p[0] for p in entry.get("params", [])]
        close = sorted({m for k in (params or {}) if k not in known for m in difflib.get_close_matches(k, known, 3, 0.5)})
        message = (f"{message} | expected {entry['family']}.{entry['name']}{_signature(entry)}"
                   + (f" | did you mean: {', '.join(close)}" if close else ""))
    return EtchCallError(code, message, reply.get("data"))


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
    for call, item in zip(calls, reply.get("results", [])):
        if item.get("ok"):
            out.append(item.get("result"))
        else:
            err = _error_of(item, call.action, call.params)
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
    kind = entry.get("kind")
    code_mode = ("callable here" if kind == "read"
                 else "callable here one at a time, not in gather" if kind == "plan"
                 else "refused in code mode (read-only): use the etch tool/CLI")
    fields = entry.get("fields")
    fields_line = (f"fields=[...] (code mode): keep only these reply keys: {', '.join(fields)}\n" if fields else "")
    return (f"{entry.get('family')}.{fn}{_signature(entry)}\n"
            f"action {action}  effect={entry.get('effect')}  kind={kind} ({code_mode})\n"
            f"Returns: {entry.get('returns') or _DISC.get('no_returns', 'dict')}\n{fields_line}\n"
            f"{entry.get('doc') or entry.get('summary') or ''}")


def _proxy(action, fn):
    def call(**params):
        return _call(action, params)
    call.defer = lambda **params: _Deferred(action, params)
    call.__name__ = fn
    call.__qualname__ = fn
    call.__etch_action__ = action
    entry = _REF.get(action)
    call.__doc__ = _doc_of(action, fn, entry)
    if entry:
        call.__signature__ = _signature(entry)
    return call


_DISC = _msg.get("discovery") or {}
_LIMIT_DEFAULT = int(_DISC.get("limit_default", 5))
_LIMIT_MAX = int(_DISC.get("limit_max", 50))
_HELP_CHARS = int(_DISC.get("help_chars", 4000))
_PATHS = {}   # "<family>.<fn>" -> action, filled below


def _row(path, action, detail):
    entry = _REF.get(action) or {}
    row = {"name": path, "kind": entry.get("kind") or "unknown"}
    if detail in ("desc", "full"):
        row["summary"] = entry.get("summary") or ""
    if detail == "full":
        family, fn = path.split(".", 1)
        row["signature"] = f"{path}{_signature(entry)}" if entry else f"{path}(**params)"
        row["returns"] = entry.get("returns") or _DISC.get("no_returns", "dict")
    return row


def search(query="", family=None, limit=None, detail="desc"):
    """Find etch actions by words in their name, summary, description or parameter names (all words must match;
    name hits rank first). Pure local lookup: no host call, does not count against max_calls.
    detail: "name" -> {name, kind}; "desc" (default) -> + summary; "full" -> + signature, returns.
    Returns at most ``limit`` rows (default 5, max 50); ``name`` is what etch_api.help() and etch_api.<name> take."""
    if detail not in ("name", "desc", "full"):
        raise ValueError("detail must be 'name', 'desc' or 'full'")
    limit = _LIMIT_DEFAULT if limit is None else max(0, min(int(limit), _LIMIT_MAX))
    terms = str(query or "").lower().split()
    scored = []
    for path, action in _PATHS.items():
        if family is not None and path.split(".", 1)[0] != family:
            continue
        entry = _REF.get(action) or {}
        name = f"{path} {action}".lower()
        text = " ".join([entry.get("doc") or "", " ".join(p[0] for p in entry.get("params", []))]).lower()
        score = 0
        for term in terms:
            if term in name:
                score += 3
            elif term in text:
                score += 1
            else:
                score = -1
                break
        if score >= 0:
            scored.append((-score, path, action))
    if family in (None, "skills"):
        for skill, doc in _SKILLS.items():
            score = _score(terms, f"skills.{skill}".lower(), doc.lower())
            if score >= 0:
                scored.append((-score, f"skills.{skill}", None))
    return [_row(path, action, detail) if action else _skill_row(path, detail)
            for _, path, action in sorted(scored)[:limit]]


def _score(terms, name, text):
    score = 0
    for term in terms:
        if term in name:
            score += 3
        elif term in text:
            score += 1
        else:
            return -1
    return score


def _skill_row(path, detail):
    row = {"name": path, "kind": "skill"}
    if detail in ("desc", "full"):
        row["summary"] = _SKILLS.get(path.split(".", 1)[1], "")
    if detail == "full":
        row["signature"] = f"etch_api.skills.run({path.split('.', 1)[1]!r})"
        row["returns"] = "the skill's `result`"
    return row


def _closest(name, n=3):
    import difflib
    back = {action: path for path, action in _PATHS.items()}
    picks = []   # a catalogue action name that matches is told as its stub path (the only callable spelling)
    for m in difflib.get_close_matches(name, list(_PATHS) + list(back), 2 * n, 0.4):
        path = m if m in _PATHS else back[m]
        if path not in picks:
            picks.append(path)
    if len(picks) < n:   # also try the bare function name
        tail = {p.split(".", 1)[1]: p for p in _PATHS}
        picks += [tail[m] for m in difflib.get_close_matches(name.split(".")[-1], list(tail), n, 0.5)
                  if tail[m] not in picks]
    return picks[:n]


def help(name):  # noqa: A001 (etch_api.help, not the builtin)
    """The full generated doc of one action: signature, kind, code-mode access, return format, description.
    ``name`` = "<family>.<fn>" (as search() returns), the catalogue action name, or the function itself."""
    if callable(name) and getattr(name, "__etch_action__", None):
        name = name.__etch_action__
    name = str(name)
    skill = name.split(".", 1)[1] if name.startswith("skills.") else None
    if skill in _SKILLS:
        text = (f"skills.{skill} (saved skill): {_SKILLS[skill]}\n"
                f"Run: etch_api.skills.run({skill!r}) -> the skill's `result` (inside this script: same call cap, "
                f"read-only rule and timeout). Code: etch_api.skills.load({skill!r})['code'].")
        return text if len(text) <= _HELP_CHARS else text[:_HELP_CHARS - 3] + "..."
    action = _PATHS.get(name) or (name if name in _REF or name in _PATHS.values() else None)
    if action is None:
        text = (f"unknown etch action {name!r}; closest: {', '.join(_closest(name)) or 'none'}. "
                "Use etch_api.search('words') to find one.")
    else:
        path = next(p for p, a in _PATHS.items() if a == action)
        entry = _REF.get(action)
        text = _doc_of(action, path.split(".", 1)[1], entry)
    return text if len(text) <= _HELP_CHARS else text[:_HELP_CHARS - 3] + "..."


def _family_getattr(family):
    def __getattr__(attr):
        if attr.startswith("__"):
            raise AttributeError(attr)
        close = _closest(f"{family}.{attr}")
        raise AttributeError(f"etch_api.{family} has no function {attr!r}; closest: "
                             f"{', '.join(close) or 'none'}. Use etch_api.search('words') or etch_api.help(name).")
    return __getattr__


for _name in [n for n in _sys.modules if n == "etch_api" or n.startswith("etch_api.")]:
    del _sys.modules[_name]
_root = _types.ModuleType("etch_api")
_root.__path__ = []
_root.EtchCallError = EtchCallError
def _shape_of(obj, depth, items):
    if isinstance(obj, dict):
        if depth <= 0:
            return f"dict({len(obj)} keys)"
        keys = list(obj)
        parts = [f"{k!s:.40}: {_shape_of(obj[k], depth - 1, items)}" for k in keys[:12]]
        more = f", ...+{len(keys) - 12} keys" if len(keys) > 12 else ""
        return "{" + ", ".join(parts) + more + "}"
    if isinstance(obj, (list, tuple)):
        head = f"list[{len(obj)}]"
        if not obj or depth <= 0:
            return head
        return head + " [" + ", ".join(_shape_of(x, depth - 1, items) for x in obj[:items]) + \
            (", ..." if len(obj) > items else "") + "]"
    if isinstance(obj, str):
        return repr(obj) if len(obj) <= 40 else f"str[{len(obj)}] {obj[:30]!r}..."
    return repr(obj)[:40]


def summarize(obj, depth=3, items=1, chars=1000):
    """A short shape summary of a (big) reply: dict keys, list lengths and the first item(s), long strings cut;
    at most ``chars`` characters. Print this (or a filtered value) instead of a whole reply to stay under the
    output cap, e.g. ``print(etch_api.summarize(etch_api.pcb.pcb_inspect()))``."""
    text = _shape_of(obj, max(int(depth), 0), max(int(items), 1))
    return text if len(text) <= chars else text[:max(int(chars), 4) - 3] + "..."


# --- REPL session state (the host keeps it between runs; this runner is still used once) -------------------------
_SKIP_TYPES = (_types.ModuleType, _types.FunctionType, type)
_session = {"info": {}, "reset": False, "ns": None}


def _def_sources(script):
    """[(names, source)] of the top-level def/class/import statements of ``script`` (with decorators)."""
    import ast as _ast
    try:
        tree = _ast.parse(script)
    except SyntaxError:
        return []
    lines = script.splitlines()
    out = []
    for node in tree.body:
        if isinstance(node, (_ast.FunctionDef, _ast.AsyncFunctionDef, _ast.ClassDef)):
            names = [node.name]
        elif isinstance(node, (_ast.Import, _ast.ImportFrom)):
            names = [(a.asname or a.name).split(".")[0] for a in node.names]
        else:
            continue
        start = min([node.lineno] + [d.lineno for d in getattr(node, "decorator_list", [])])
        out.append((names, "\n".join(lines[start - 1:node.end_lineno])))
    return out


def _restore(ns, state):
    """Replay the kept statements, then unpickle the kept variables into ``ns``; [names not restored]."""
    import base64 as _b64
    import pickle as _pickle
    lost = []
    for names, source in state.get("defs") or []:
        try:
            exec(compile(source, "<session>", "exec"), ns)
        except BaseException:  # noqa: BLE001 (a statement that no longer runs is dropped, not fatal)
            lost.extend(names)
    if state.get("vars"):
        try:
            ns.update(_pickle.loads(_b64.b64decode(state["vars"])))
        except BaseException:  # noqa: BLE001
            lost.append("<variables>")
    return lost


def _capture(ns, defs, script):
    """The session state after a run: {defs, vars (base64 pickle), kept, skipped}."""
    import base64 as _b64
    import pickle as _pickle
    merged = {}
    for names, source in list(defs) + _def_sources(script):
        if all(n in ns for n in names):
            merged[tuple(names)] = source
    for key in [k for k in merged if any(not isinstance(ns.get(n), _SKIP_TYPES) for n in k)]:
        del merged[key]          # a name re-bound to a value: the value is kept, not the old statement
    def_names = {n for k in merged for n in k}
    kept, skipped, values = [], [], {}
    for name, value in ns.items():
        if name.startswith("__") or name in ("etch_api", "result") or name in def_names:
            continue
        if isinstance(value, _SKIP_TYPES):
            skipped.append({"name": name, "why": "defined outside a top-level def/class/import"})
            continue
        try:
            _pickle.dumps(value)
        except BaseException as e:  # noqa: BLE001
            skipped.append({"name": name, "why": "not picklable: " + type(e).__name__})
            continue
        values[name] = value
        kept.append(name)
    data = _b64.b64encode(_pickle.dumps(values)).decode() if values else ""
    return {"defs": [[list(k), v] for k, v in merged.items()], "vars": data,
            "kept": sorted(kept + sorted(def_names)), "skipped": skipped[:20]}


class _Session:
    """etch_api.session: this REPL session (variables and read data kept between runs, cleared on every etch write,
    on a document fingerprint change, after 30 min idle or on eviction)."""

    def reset(self):
        """Clear every kept variable and definition now; names defined later in this run are kept as usual."""
        ns = _session["ns"]
        if ns is not None:
            for name in [n for n in ns if not n.startswith("__") and n != "etch_api"]:
                del ns[name]
        _session["reset"] = True
        _session["defs"] = []
        return {"cleared": "reset"}

    def info(self):
        """The session block (name, run, kept names, bytes, last clear and why) plus the limits."""
        return dict(_session["info"])


_SKILLS = {}   # saved skill name -> doc line (the host's store, sent with each run; updated by save/delete)


def _skill_call(op, **params):
    reply = _json.loads(_host(_json.dumps({"name": "etch.skills." + op, "params": params}, default=str)))
    if reply.get("ok"):
        return reply.get("result")
    raise _error_of(reply)


def _skill_save(name, code, doc=""):
    """Save ``code`` as skill ``name`` with a one-line ``doc`` (host store; replaces a skill of that name).
    Only stores it: nothing runs. Name: a Python identifier (max 64); code max 16 KB; doc max 200 chars."""
    out = _skill_call("save", name=name, code=code, doc=doc)
    _SKILLS[out["name"]] = out["doc"]
    return out


def _skill_load(name):
    """{name, doc, code} of a saved skill."""
    return _skill_call("load", name=name)


def _skill_run(name, **values):
    """Run a saved skill inside this script (same call cap, read-only rule and timeout) in a fresh namespace with
    etch_api and ``values`` bound; returns the skill's ``result``."""
    code = _skill_call("run", name=name)["code"]
    ns = {"__name__": "__skill__", "etch_api": _root, **values}
    exec(compile(code, f"<skill {name}>", "exec"), ns)
    return ns.get("result")


def _skill_list():
    """[{name, doc, bytes}] of the saved skills."""
    return _skill_call("list")


def _skill_delete(name):
    """Delete a saved skill: {name, deleted}."""
    out = _skill_call("delete", name=name)
    _SKILLS.pop(name, None)
    return out


_skills_mod = _types.ModuleType("etch_api.skills")
for _n, _f in (("save", _skill_save), ("load", _skill_load), ("run", _skill_run), ("list", _skill_list),
               ("delete", _skill_delete)):
    _f.__name__ = _f.__qualname__ = _n
    setattr(_skills_mod, _n, _f)
_root.skills = _skills_mod
_sys.modules["etch_api.skills"] = _skills_mod
_root.session = _Session()
_root.gather = gather
_root.summarize = summarize
_root.search = search
_root.help = help
_sys.modules["etch_api"] = _root
for _family, _fns in sorted(_msg.get("surface", {}).items()):
    _mod = _types.ModuleType("etch_api." + _family)
    for _fn, _action in _fns.items():
        setattr(_mod, _fn, _proxy(_action, _fn))
        _PATHS[f"{_family}.{_fn}"] = _action
    _mod.__getattr__ = _family_getattr(_family)
    setattr(_root, _family, _mod)
    _sys.modules["etch_api." + _family] = _mod

def _run(script, state=None, skills=None):
    _out = _io.StringIO()
    _saved = (_sys.stdout, _sys.stderr)
    _sys.stdout = _sys.stderr = _out
    _main = _types.ModuleType("__main__")          # pickle finds the script's classes as __main__.<name>
    _ns = _main.__dict__
    _ns["etch_api"] = _root   # pre-bound; `import etch_api` still works
    _sys.modules["__main__"] = _main
    _error = None
    _SKILLS.clear()
    if isinstance(skills, str):
        _SKILLS.update(_json.loads(skills))
    _keep = isinstance(state, str)                 # JS null arrives as pyodide jsnull, not None: stateless
    _state = _json.loads(state) if _keep else {}
    _session.update(info=_state.get("info") or {}, reset=False, ns=_ns, defs=_state.get("defs") or [])
    _lost = _restore(_ns, _state) if _keep else []
    try:
        exec(compile(script, "<script>", "exec"), _ns)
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
    _reply = {"result": _json.loads(_encoded), "stdout": _out.getvalue()[-65536:], "error": _error}
    if _keep:
        try:
            _reply["state"] = dict(_capture(_ns, _session["defs"], script), lost=_lost, reset=_session["reset"])
        except BaseException as _e:  # noqa: BLE001
            _reply["state"] = {"defs": [], "vars": "", "kept": [], "skipped": [], "lost": _lost,
                               "reset": _session["reset"], "capture_error": type(_e).__name__}
    return _json.dumps(_reply)
