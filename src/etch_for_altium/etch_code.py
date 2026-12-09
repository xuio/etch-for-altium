"""etch code mode (MCP etch_code in the default profile hybrid+code; CLI twin etch run): run one Python script in a
WebAssembly sandbox (Pyodide on Deno, code_sandbox/runner.mjs) whose only way out is ``etch_api.<family>.<function>(**params)``. Each proxied call comes
back to this host, which counts it, refuses anything that is not a read (code mode is READ-ONLY: CODE_WRITE_REFUSED),
and only then hands it to ``call_host`` (the MCP/CLI side runs authorize() + the ordinary job there).

Caps: 120 s wall (the runner is killed), 64 calls by default (max 200), 64 KB script and 64 KB output. One runner per run:
a refused runtime effect is fatal to Pyodide, and a script can write protocol lines itself, so the host closes the
runner after the first ``done`` and never trusts the runner's own counts. The reply always carries a compact call trace
and lifts safety keys (partial, warnings, failed_scopes, receipts, hashes, command) out of the call results so a script
cannot hide them. The runtime is optional and not packaged: ``deno`` (PATH or ETCH_DENO) plus ETCH_PYODIDE_DIR."""
from __future__ import annotations

import hashlib
import json
import os
import queue
import re
import shutil
import subprocess
import threading
import time
from contextlib import contextmanager
from pathlib import Path
from typing import Any, Callable

PROFILE = "hybrid+code"
DEFAULT_TIMEOUT_S = 120.0
DEFAULT_MAX_CALLS = 64
MAX_CALLS_LIMIT = 200
SCRIPT_CAP_BYTES = 64 * 1024
OUTPUT_CAP_BYTES = 64 * 1024
SAFETY_KEYS = ("partial", "warnings", "failed_scopes", "receipts", "hashes", "command")
READ_EFFECTS = frozenset({"read"})
#: Big reads that take fields=[...] in code mode: the host drops `fields` from the call and keeps only those top-level
#: reply keys. The valid names come from the recorded reply schemas (etch_schemas.RESULTS), never from a hand list.
FIELDS_ACTIONS = ("pcb.inspect", "pcb.copper.inspect", "altium.selection.get")
#: What to do next when a run's output is cut or a run times out.
CUT_HINT = "filter in code / print a summary (etch_api.summarize(obj), fields=[...] on big reads) instead of whole replies"
SANDBOX_DIR = Path(__file__).with_name("code_sandbox")


class CodeCallRefused(Exception):
    """Raised by a ``call_host`` callback to refuse one proxied call with an etch error code."""

    def __init__(self, code: str, message: str):
        super().__init__(f"{code}: {message}")
        self.code = code
        self.message = message


class CodeModeUnavailable(RuntimeError):
    code = "CODE_RUNTIME_MISSING"


def surface(rows: list[dict[str, Any]] | None = None,
            legacy: frozenset[str] | None = None) -> tuple[dict[str, dict[str, str]], dict[str, str]]:
    """(family module -> {function: action}, action -> effect) for the installed catalogue, same names as the stubs."""
    from .etch_stubs import function_name, legacy_names, module_name
    if rows is None:
        from . import etch_actions
        rows = etch_actions.catalogue()
    legacy = legacy_names() if legacy is None else legacy
    families: dict[str, dict[str, str]] = {}
    effects: dict[str, str] = {}
    for row in rows:
        action = str(row["action"])
        if action in legacy:
            continue
        families.setdefault(module_name(str(row["family"])), {})[function_name(action)] = action
        effects[action] = str(row.get("effect") or "")
    return families, effects


def runtime_command(env: dict[str, str] | None = None) -> list[str]:
    """The runner command line; raises CodeModeUnavailable when Deno or the Pyodide dist folder is missing."""
    env = dict(os.environ if env is None else env)
    deno = env.get("ETCH_DENO") or shutil.which("deno")
    dist = env.get("ETCH_PYODIDE_DIR") or ""
    if not deno or not dist or not Path(dist, "pyodide.mjs").is_file():
        raise CodeModeUnavailable("code mode needs Deno (PATH or ETCH_DENO) and ETCH_PYODIDE_DIR = a Pyodide 0.28 dist "
                                  "folder (pyodide.mjs, pyodide.asm.js, pyodide.asm.wasm, python_stdlib.zip, "
                                  "pyodide-lock.json, package.json)")
    dist = str(Path(dist).resolve())
    snap = None if env.get("ETCH_CODE_SNAPSHOT", "1").strip() == "0" else _snapshot_for(deno, dist)
    # No --allow-net/run/write/env: Deno refuses those even if a script reaches the JS side through `js`.
    read = f"--allow-read={dist}" + (f",{snap}" if snap else "")
    return [deno, "run", "--no-prompt", "--no-config", "--unstable-detect-cjs", read,
            str(SANDBOX_DIR / "runner.mjs"), dist, *(["--snapshot", str(snap)] if snap else [])]


SNAPSHOT_FILES = ("pyodide.mjs", "pyodide.asm.js", "pyodide.asm.wasm", "python_stdlib.zip")
_SNAPSHOTS: dict[tuple, dict[str, Any]] = {}
_SNAPSHOT_LOCK = threading.Lock()


def snapshot_dir() -> Path:
    from .etch_platform import cache_dir
    return cache_dir() / "code-sandbox"


def _snapshot_key(deno: str, dist: str) -> tuple:
    files = [Path(dist, name) for name in SNAPSHOT_FILES] + [SANDBOX_DIR / "runner.mjs", Path(deno)]
    return tuple((str(f), *(lambda st: (st.st_size, st.st_mtime_ns))(f.stat())) if f.exists() else (str(f),)
                 for f in files)


def _snapshot_for(deno: str, dist: str) -> Path | None:
    """The memory snapshot for this Deno + Pyodide + runner (made once, ~2 s, by a runner that never sees user code);
    None (plain start) when it cannot be made. Each run's runner loads it read-only, so a run never changes it."""
    import hashlib
    key = _snapshot_key(deno, dist)
    with _SNAPSHOT_LOCK:
        known = _SNAPSHOTS.get(key)
        if known is not None:
            return known.get("path")
        digest = hashlib.sha256()
        for entry in key:
            path = Path(entry[0])
            digest.update(path.name.encode() + b"\0" + (path.read_bytes() if path.name != Path(deno).name
                                                        else repr(entry).encode()) + b"\0")
        target = snapshot_dir() / f"pyodide-{digest.hexdigest()[:20]}.snap"
        reason = None
        if not target.is_file() or target.stat().st_size == 0:
            target.parent.mkdir(parents=True, exist_ok=True)
            tmp = target.with_name(f"{target.name}.{os.getpid()}.tmp")
            reason = _make_snapshot(deno, dist, tmp)
            if reason is None and tmp.is_file() and tmp.stat().st_size > 0:
                os.replace(tmp, target)
            else:
                reason = reason or "the snapshot runner wrote no file"
                tmp.unlink(missing_ok=True)
        _SNAPSHOTS[key] = {"state": "failed", "reason": reason} if reason else {"state": "ready", "path": target}
        return None if reason else target


def _make_snapshot(deno: str, dist: str, target: Path) -> str | None:
    """Run the runner in --make-snapshot mode (read the dist, write only ``target``); None on success, else why not."""
    cmd = [deno, "run", "--no-prompt", "--no-config", "--unstable-detect-cjs", f"--allow-read={dist}",
           f"--allow-write={target}", str(SANDBOX_DIR / "runner.mjs"), dist, "--make-snapshot", str(target)]
    try:
        done = subprocess.run(cmd, stdin=subprocess.DEVNULL, capture_output=True, timeout=120)
    except (OSError, subprocess.TimeoutExpired) as exc:
        return f"snapshot runner failed: {type(exc).__name__}"
    if done.returncode != 0 or b'"op":"snapshot"' not in done.stdout:
        return f"snapshot runner exit {done.returncode}: {done.stderr.decode(errors='replace')[-300:]}"
    return None


def snapshot_status(env: dict[str, str] | None = None) -> dict[str, Any]:
    """{state: ready|failed|off|missing, path?, reason?} for the runtime this environment selects."""
    env = dict(os.environ if env is None else env)
    if env.get("ETCH_CODE_SNAPSHOT", "1").strip() == "0":
        return {"state": "off"}
    try:
        cmd = runtime_command(env)
    except CodeModeUnavailable as exc:
        return {"state": "missing", "reason": str(exc)}
    known = _SNAPSHOTS.get(_snapshot_key(cmd[0], cmd[cmd.index(str(SANDBOX_DIR / "runner.mjs")) + 1])) or {}
    return {key: str(value) for key, value in known.items()}


def _reader(stream: Any, lines: queue.Queue) -> None:
    for line in iter(stream.readline, b""):
        lines.put(line)
    lines.put(None)


class _Runner:
    """One sandbox process plus the queue its stdout lines arrive on. Used for exactly one run, then killed.
    ``setup`` (the encoded setup line: prelude, surface, reference) is written at start by a background thread, so a
    pre-started runner has it parsed and etch_api built before a run takes it; the run line then carries the script."""

    def __init__(self, cmd: list[str], setup: bytes = b""):
        self.cmd = tuple(cmd)
        self.setup = setup
        self.proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
        self.lines: queue.Queue = queue.Queue()
        threading.Thread(target=_reader, args=(self.proc.stdout, self.lines), daemon=True).start()
        self._writer = threading.Thread(target=self._write_setup, daemon=True)
        self._writer.start()

    def _write_setup(self) -> None:
        if not self.setup:
            return
        try:
            self.proc.stdin.write(self.setup)
            self.proc.stdin.flush()
        except (OSError, ValueError):
            pass   # the runner died; the run reports it

    def setup_written(self, timeout: float) -> bool:
        self._writer.join(max(timeout, 0.001))
        return not self._writer.is_alive()

    def kill(self) -> None:
        try:
            self.proc.kill()
            self.proc.wait(5)
        except (OSError, subprocess.TimeoutExpired):
            pass


class RunnerPool:
    """Keeps ONE fresh, never-used runner started so the next run skips the runtime start-up. A run takes the waiting
    runner out of the pool (it is never handed out twice and never put back) and a new one starts at once; runners
    stay one-use. Long-lived hosts (the MCP server) own a pool; one-shot callers (`etch run`) pass none."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._waiting: _Runner | None = None
        self._closed = False

    def take(self, cmd: list[str], setup: bytes = b"") -> tuple[_Runner, bool]:
        """(runner, warm): the waiting runner when it was started for ``cmd`` + ``setup`` and is alive, else a new one;
        either way a replacement for ``cmd`` + ``setup`` starts before this returns."""
        with self._lock:
            waiting, self._waiting = self._waiting, None
        warm = (waiting is not None and waiting.cmd == tuple(cmd) and waiting.setup == setup
                and waiting.proc.poll() is None)
        if waiting is not None and not warm:
            waiting.kill()
        runner = waiting if warm else _Runner(cmd, setup)
        self._refill(cmd, setup)
        return runner, warm

    def _refill(self, cmd: list[str], setup: bytes = b"") -> None:
        fresh = None if self._closed else _Runner(cmd, setup)
        with self._lock:
            stale, self._waiting = self._waiting, fresh
            if self._closed and fresh is not None:
                stale, self._waiting = fresh, None
        if stale is not None:
            stale.kill()

    def waiting_pid(self) -> int | None:
        with self._lock:
            return self._waiting.proc.pid if self._waiting is not None else None

    def close(self) -> None:
        with self._lock:
            self._closed = True
            waiting, self._waiting = self._waiting, None
        if waiting is not None:
            waiting.kill()


SESSION_IDLE_S = 30 * 60
SESSION_MAX = 8
SESSION_STATE_CAP_BYTES = 8 * 1024 * 1024
SESSION_DEFAULT = "default"
SESSION_NAME_CHARS = 64
_TOMBSTONES_MAX = 32
CLEAR_NOTES = {
    "write": "an etch write ran since the last run (every write clears all sessions)",
    "fingerprint": "the open documents changed (workspace fingerprint differs or could not be read)",
    "idle": f"idle for more than {SESSION_IDLE_S // 60} min",
    "evicted": f"evicted: more than {SESSION_MAX} sessions, this one was used least recently",
    "reset": "etch_api.session.reset() ran",
    "too_large": f"the kept state was over {SESSION_STATE_CAP_BYTES // (1024 * 1024)} MB and was not kept",
}


#: Reply keys that change on every read of an unchanged workspace (never part of the fingerprint).
_VOLATILE_KEYS = frozenset({"job_id", "id", "elapsed_ms", "duration_ms", "timing", "timings", "generated_at",
                            "timestamp", "started_at", "finished_at", "now", "uptime_s", "receipt"})


def _stable(value: Any) -> Any:
    if isinstance(value, dict):
        return {k: _stable(v) for k, v in value.items() if k not in _VOLATILE_KEYS}
    if isinstance(value, list):
        return [_stable(v) for v in value]
    return value


def workspace_fingerprint(reply: Any) -> str:
    """sha256 of the canonical JSON of a workspace.inspect reply without its volatile keys: equal while the open
    projects, documents, variants and their counts are unchanged (an etch_code session is cleared when it changes)."""
    canon = json.dumps(_stable(reply), sort_keys=True, separators=(",", ":"), default=str)
    return hashlib.sha256(canon.encode()).hexdigest()


class _Session:
    __slots__ = ("name", "state", "fingerprint", "last", "runs", "bytes", "pending")

    def __init__(self, name: str, now: float):
        self.name, self.state, self.fingerprint, self.last = name, None, None, now
        self.runs, self.bytes, self.pending = 0, 0, None


class CodeSessions:
    """REPL sessions of one host (the MCP server process = one agent connection). The state is opaque host-side
    data (pickled variables + top-level def/class/import sources, made and read only inside the sandbox); runners stay
    one-use. Cleared on every etch write (clear_all), on a fingerprint change, after SESSION_IDLE_S idle; LRU-evicted
    above SESSION_MAX; a state over SESSION_STATE_CAP_BYTES is not kept. ``clock`` is injectable for tests."""

    def __init__(self, clock: Callable[[], float] = time.monotonic, *, idle_s: float = SESSION_IDLE_S,
                 max_sessions: int = SESSION_MAX, cap_bytes: int = SESSION_STATE_CAP_BYTES):
        self.clock, self.idle_s, self.max_sessions, self.cap_bytes = clock, idle_s, max_sessions, cap_bytes
        self._lock = threading.Lock()
        self._sessions: dict[str, _Session] = {}
        self._gone: dict[str, str] = {}        # name -> why it ended (idle | evicted), told on its next run

    def _expire(self, now: float) -> None:
        for name in [n for n, s in self._sessions.items() if now - s.last > self.idle_s]:
            del self._sessions[name]
            self._bury(name, "idle")

    def _bury(self, name: str, why: str) -> None:
        self._gone[name] = why
        while len(self._gone) > _TOMBSTONES_MAX:
            self._gone.pop(next(iter(self._gone)))

    def clear_all(self, reason: str = "write") -> int:
        """Drop the kept state of every session (an etch write changed the design); the next run says why."""
        n = 0
        with self._lock:
            for sess in self._sessions.values():
                if sess.state is not None:
                    sess.state, sess.bytes, sess.pending, n = None, 0, reason, n + 1
        return n

    def begin(self, name: str, fingerprint: str | None) -> tuple[dict[str, Any] | None, str | None]:
        """(state to restore or None, why the state was cleared or None) for a run of session ``name``."""
        with self._lock:
            now = self.clock()
            sess = self._sessions.get(name)
            if sess is not None and now - sess.last > self.idle_s:
                del self._sessions[name]
                self._bury(name, "idle")
                sess = None
            self._expire(now)
            cleared = None
            if sess is None:
                cleared = self._gone.pop(name, None)
                while len(self._sessions) >= self.max_sessions:
                    lru = min(self._sessions.values(), key=lambda s: s.last)
                    del self._sessions[lru.name]
                    self._bury(lru.name, "evicted")
                sess = self._sessions[name] = _Session(name, now)
            cleared, sess.pending = sess.pending or cleared, None
            if sess.state is not None and sess.fingerprint != fingerprint:
                sess.state, sess.bytes, cleared = None, 0, "fingerprint"
            sess.last = now
            return sess.state, cleared

    def end(self, name: str, state: dict[str, Any] | None, fingerprint: str | None) -> str | None:
        """Keep ``state`` (from the sandbox) for the next run; returns "too_large" when it was not kept."""
        with self._lock:
            sess = self._sessions.get(name)
            if sess is None:
                return None
            sess.runs += 1
            sess.last = self.clock()
            if sess.pending:             # an etch write ran while this script ran: its data is stale already
                why, sess.pending, sess.state, sess.bytes = sess.pending, None, None, 0
                return why
            size = len(json.dumps(state).encode()) if state else 0
            if size > self.cap_bytes:
                sess.state, sess.bytes = None, 0
                return "too_large"
            sess.state, sess.bytes, sess.fingerprint = state, size, fingerprint
            return None

    def info(self, name: str) -> dict[str, Any]:
        with self._lock:
            sess = self._sessions.get(name)
            return {"session": name, "runs": sess.runs if sess else 0, "bytes": sess.bytes if sess else 0,
                    "sessions": len(self._sessions), "idle_limit_s": self.idle_s, "max_sessions": self.max_sessions,
                    "state_cap_bytes": self.cap_bytes}

    def names(self) -> list[str]:
        with self._lock:
            return sorted(self._sessions)


SESSION_NAME_RE = re.compile(r"[A-Za-z0-9._-]{1,%d}" % SESSION_NAME_CHARS)
_ON_DISK = object()     # a kept state that lives in <name>.state.json and is read only by its own session's run


def session_dir() -> Path:
    """Where `etch run --session` keeps its sessions (never under instances/: one store per machine user)."""
    from .etch_platform import cache_dir
    return cache_dir() / "code-sessions"


#: Session fingerprint modes: "workspace" reads workspace.inspect before each session run; "off" skips it.
FINGERPRINT_MODES = ("workspace", "off")
#: Saved snippets (etch_api.skills): one ``<name>.py`` per skill under skills_dir(), first line ``# skill: <doc>``.
SKILL_NAME = re.compile(r"[A-Za-z_][A-Za-z0-9_]{0,63}")
SKILL_CODE_CAP_BYTES = 16 * 1024
SKILL_DOC_CHARS = 200
SKILL_MAX = 200
SKILL_DOC_PREFIX = "# skill: "
#: Sandbox call names the host answers from the skill store itself (never sent to Altium, no etch call counted).
SKILL_OPS = ("save", "load", "run", "list", "delete")
SKILL_CALL_PREFIX = "etch.skills."


class CodeSkillError(Exception):
    def __init__(self, code: str, message: str):
        super().__init__(f"{code}: {message}")
        self.code, self.message = code, message


def skills_dir() -> Path:
    """Where etch_api.skills keeps saved snippets (one store per machine user, shared by MCP and `etch run`)."""
    from .etch_platform import cache_dir
    return cache_dir() / "code-skills"


class CodeSkills:
    """Host-side store of saved code-mode snippets. Saving only stores text (syntax-checked with compile(), never
    executed); a skill runs only inside an etch_code run (etch_api.skills.run), under that run's caps and read-only
    rule."""

    def __init__(self, root: Path | str):
        self.root = Path(root)

    def _path(self, name: Any) -> Path:
        if not isinstance(name, str) or not SKILL_NAME.fullmatch(name):
            raise CodeSkillError("CODE_SKILL_NAME", f"skill name {str(name)[:70]!r}: a Python identifier of at "
                                                    "most 64 characters (letters, digits, _)")
        return self.root / f"{name}.py"

    def _read(self, path: Path) -> tuple[str, str]:
        text = path.read_text(encoding="utf-8")
        head, _, code = text.partition("\n")
        return (head[len(SKILL_DOC_PREFIX):] if head.startswith(SKILL_DOC_PREFIX) else ""), code

    def save(self, name: Any, code: Any, doc: Any = "") -> dict[str, Any]:
        path = self._path(name)
        if not isinstance(code, str) or not code.strip():
            raise CodeSkillError("CODE_SKILL_BAD", "code must be a non-empty string")
        size = len(code.encode())
        if size > SKILL_CODE_CAP_BYTES:
            raise CodeSkillError("CODE_SKILL_TOO_LARGE", f"code is {size} bytes, the cap is {SKILL_CODE_CAP_BYTES}")
        if not isinstance(doc, str) or "\n" in doc or "\r" in doc or len(doc) > SKILL_DOC_CHARS:
            raise CodeSkillError("CODE_SKILL_BAD", f"doc must be one line of at most {SKILL_DOC_CHARS} characters")
        try:
            compile(code, f"<skill {name}>", "exec")   # syntax only; nothing runs
        except (SyntaxError, ValueError) as exc:
            raise CodeSkillError("CODE_SKILL_SYNTAX", f"{type(exc).__name__}: {exc}"[:300]) from None
        replaced = path.exists()
        if not replaced and len(self.index()) >= SKILL_MAX:
            raise CodeSkillError("CODE_SKILL_LIMIT", f"{SKILL_MAX} skills saved; delete one first")
        self.root.mkdir(parents=True, exist_ok=True)
        tmp = path.with_name(f".{name}.{os.getpid()}.tmp")
        tmp.write_text(f"{SKILL_DOC_PREFIX}{doc}\n{code}", encoding="utf-8")
        os.replace(tmp, path)
        return {"name": name, "doc": doc, "bytes": size, "replaced": replaced}

    def load(self, name: Any) -> dict[str, Any]:
        path = self._path(name)
        if not path.is_file():
            import difflib
            close = difflib.get_close_matches(name, list(self.index()), 3, 0.5)
            raise CodeSkillError("CODE_SKILL_UNKNOWN", f"no saved skill {name!r}; closest: {', '.join(close) or 'none'}"
                                                       "; etch_api.skills.list() lists them")
        doc, code = self._read(path)
        return {"name": name, "doc": doc, "code": code}

    def list(self) -> list[dict[str, Any]]:
        rows = []
        for path in sorted(self.root.glob("*.py")) if self.root.is_dir() else []:
            if SKILL_NAME.fullmatch(path.stem):
                doc, code = self._read(path)
                rows.append({"name": path.stem, "doc": doc, "bytes": len(code.encode())})
        return rows

    def index(self) -> dict[str, str]:
        return {row["name"]: row["doc"] for row in self.list()}

    def delete(self, name: Any) -> dict[str, Any]:
        path = self._path(name)
        gone = path.is_file()
        if gone:
            path.unlink()
        return {"name": name, "deleted": gone}


def _skill_event(op: str, name: str, code: str | None, after: int, **extra: Any) -> dict[str, Any]:
    """A trace host event for a skill-store write: name, size and sha256 of the code, never the code itself."""
    event: dict[str, Any] = {"host": f"skills.{op}", "skill": name, **extra}
    if code is not None:
        event.update(bytes=len(code.encode()), sha256=hashlib.sha256(code.encode()).hexdigest())
    event["after"] = after
    return event


def _with_host_events(trace: list[dict[str, Any]], events: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """Trace with the host events placed after the etch call they followed (``after`` = etch calls before it)."""
    if not events:
        return trace
    out: list[dict[str, Any]] = []
    pending = iter(events)
    event = next(pending, None)
    for n in range(len(trace) + 1):
        while event is not None and event["after"] <= n:
            out.append(event)
            event = next(pending, None)
        if n < len(trace):
            out.append(trace[n])
    return out


def _handle_skill(msg: dict[str, Any], skills: CodeSkills | None, events: list[dict[str, Any]] | None = None,
                  after: int = 0) -> dict[str, Any]:
    """Answer an etch.skills.* call from the store; save and delete (host-store writes) append a host event."""
    events = events if events is not None else []
    op = str(msg.get("name"))[len(SKILL_CALL_PREFIX):]
    params = msg.get("params") if isinstance(msg.get("params"), dict) else {}
    if skills is None:
        return {"ok": False, "code": "CODE_SKILLS_UNAVAILABLE", "message": "this host keeps no saved skills"}
    try:
        if op == "save":
            saved = skills.save(params.get("name"), params.get("code"), params.get("doc", ""))
            events.append(_skill_event("save", saved["name"], params["code"], after, replaced=saved["replaced"]))
            return {"ok": True, "result": saved}
        if op in ("load", "run"):
            return {"ok": True, "result": skills.load(params.get("name"))}
        if op == "list":
            return {"ok": True, "result": skills.list()}
        if op == "delete":
            try:
                old = skills.load(params.get("name"))["code"]
            except CodeSkillError as exc:
                if exc.code != "CODE_SKILL_UNKNOWN":
                    raise
                old = None
            gone = skills.delete(params.get("name"))
            events.append(_skill_event("delete", gone["name"], old, after, deleted=gone["deleted"]))
            return {"ok": True, "result": gone}
    except CodeSkillError as exc:
        return {"ok": False, "code": exc.code, "message": exc.message}
    except OSError as exc:
        return {"ok": False, "code": "CODE_SKILL_IO", "message": f"{type(exc).__name__}: {exc}"[:300]}
    return {"ok": False, "code": "CODE_SKILL_BAD", "message": f"unknown skill operation {op[:40]!r}"}


@contextmanager
def _locked(path: Path):
    """An exclusive lock between `etch` processes (flock; msvcrt on Windows)."""
    with open(path, "a+b") as fh:
        if os.name == "nt":
            import msvcrt
            fh.seek(0)
            while True:
                try:
                    msvcrt.locking(fh.fileno(), msvcrt.LK_LOCK, 1)
                    break
                except OSError:          # LK_LOCK gives up after ~10 s; keep waiting
                    time.sleep(0.05)
            try:
                yield
            finally:
                fh.seek(0)
                msvcrt.locking(fh.fileno(), msvcrt.LK_UNLCK, 1)
        else:
            import fcntl
            fcntl.flock(fh, fcntl.LOCK_EX)
            try:
                yield
            finally:
                fcntl.flock(fh, fcntl.LOCK_UN)


def _write_atomic(path: Path, text: str) -> None:
    tmp = path.with_name(f".{path.name}.{os.getpid()}.tmp")
    tmp.write_text(text, encoding="utf-8")
    os.replace(tmp, path)


class FileCodeSessions(CodeSessions):
    """`etch run --session`: the same sessions and rules as CodeSessions (idle, LRU above max, cap, fingerprint,
    clear on any etch write, tombstones), kept in ``root`` so that separate `etch` processes share them:
    index.json (every session's metadata + tombstones) and one <name>.state.json per kept state, all under a lock
    file. The clock is wall time (``time.time``) because it spans processes."""

    def __init__(self, root: Path | str, clock: Callable[[], float] = time.time, **kw: Any):
        super().__init__(clock, **kw)
        self.root = Path(root)

    def _state_path(self, name: str) -> Path:
        return self.root / f"{name}.state.json"

    @contextmanager
    def _disk(self, *, create: bool = True):
        if not self.root.is_dir():
            if not create:
                yield False
                return
            self.root.mkdir(parents=True, exist_ok=True)
        with _locked(self.root / ".lock"):
            self._load()
            before = {n: s.state for n, s in self._sessions.items()}
            yield True
            self._save(before)

    def _load(self) -> None:
        try:
            index = json.loads((self.root / "index.json").read_text(encoding="utf-8"))
        except (OSError, ValueError):
            index = {}
        self._sessions, self._gone = {}, dict(index.get("gone") or {})
        for row in index.get("sessions") or []:
            sess = _Session(row["name"], row["last"])
            sess.fingerprint, sess.runs, sess.bytes, sess.pending = (row.get("fingerprint"), row.get("runs", 0),
                                                                     row.get("bytes", 0), row.get("pending"))
            sess.state = _ON_DISK if row.get("kept") else None
            self._sessions[sess.name] = sess

    def _save(self, before: dict[str, Any]) -> None:
        for name, old in before.items():
            sess = self._sessions.get(name)
            if old is not None and (sess is None or sess.state is None):
                self._state_path(name).unlink(missing_ok=True)
        for sess in self._sessions.values():
            if sess.state is not None and sess.state is not _ON_DISK:
                _write_atomic(self._state_path(sess.name), json.dumps(sess.state))
        rows = [{"name": s.name, "last": s.last, "fingerprint": s.fingerprint, "runs": s.runs, "bytes": s.bytes,
                 "pending": s.pending, "kept": s.state is not None} for s in self._sessions.values()]
        _write_atomic(self.root / "index.json", json.dumps({"sessions": rows, "gone": self._gone}))

    def begin(self, name: str, fingerprint: str | None) -> tuple[dict[str, Any] | None, str | None]:
        with self._disk():
            state, cleared = super().begin(name, fingerprint)
            if state is _ON_DISK:
                try:
                    state = json.loads(self._state_path(name).read_text(encoding="utf-8"))
                except (OSError, ValueError):   # a lost state file = no state, said as such
                    sess = self._sessions[name]
                    state, sess.state, sess.bytes, cleared = None, None, 0, cleared or "lost"
            return state, cleared

    def end(self, name: str, state: dict[str, Any] | None, fingerprint: str | None) -> str | None:
        with self._disk():
            return super().end(name, state, fingerprint)

    def clear_all(self, reason: str = "write") -> int:
        with self._disk(create=False) as there:
            return super().clear_all(reason) if there else 0

    def reset(self, name: str) -> bool:
        """Forget session ``name`` (its state and its run count); True when it existed."""
        with self._disk(create=False) as there:
            return bool(there) and self._sessions.pop(name, None) is not None

    def info(self, name: str) -> dict[str, Any]:
        with self._disk(create=False):
            return super().info(name)

    def names(self) -> list[str]:
        with self._disk(create=False):
            return super().names()


def clear_sessions_on_write(action: str, _params: Any = None) -> None:
    """ManagedBridge.before_submit of every `etch` client (configured_bridge) and of the MCP host: a job whose
    declared effect is not "read" (or that has no declaration) may change the design, so the `etch run --session`
    states are dropped (the next run says cleared: write). Costs one stat when no session was ever kept."""
    root = session_dir()
    if not (root / "index.json").is_file():
        return
    from . import etch_mcp_catalog
    decl = etch_mcp_catalog.declaration("action", action)
    if decl is None or decl.get("effect") != "read":
        FileCodeSessions(root).clear_all("write")


def _error(code: str, message: str, **extra: Any) -> dict[str, Any]:
    return {"code": code, "message": message, **extra}


_REFERENCE_CACHE: dict[str, Any] = {}


def _default_reference() -> dict[str, dict[str, Any]]:
    """reference() of the installed catalogue, built once per process (the catalogue does not change while it runs)."""
    if "ref" not in _REFERENCE_CACHE:
        _REFERENCE_CACHE["ref"] = reference()
    return _REFERENCE_CACHE["ref"]


#: etch_api.search: default and largest result count; etch_api.help: longest text (chars).
SEARCH_LIMIT_DEFAULT = 5
SEARCH_LIMIT_MAX = 50
HELP_CHARS_MAX = 4000
#: The return line of an action without a recorded reply (etch_schemas.RESULTS: generated from recordings).
NO_RESULT_SCHEMA = "dict (no recorded reply yet: inspect the reply keys)"
RETURNS_CHARS = 700


def _shape(schema: Any, depth: int = 0) -> str:
    """A compact one-line rendering of a JSON Schema: {key: type, key?: a|b, rows: [..]} (? = optional)."""
    if not isinstance(schema, dict):
        return "any"
    if "const" in schema:
        return json.dumps(schema["const"])
    if isinstance(schema.get("enum"), list):
        return "|".join(json.dumps(v) for v in schema["enum"])
    for key in ("oneOf", "anyOf"):
        if isinstance(schema.get(key), list):
            return " or ".join(_shape(s, depth) for s in schema[key])
    kind = schema.get("type")
    if kind == "array":
        return f"[{_shape(schema.get('items'), depth + 1)}]" if schema.get("items") else "list"
    if isinstance(schema.get("additionalProperties"), dict) and not schema.get("properties") and depth < 2:
        return "{str: " + _shape(schema["additionalProperties"], depth + 1) + "}"
    props = schema.get("properties")
    if (kind == "object" or props) and isinstance(props, dict) and depth < 2:
        required = set(schema.get("required") or [])
        return "{" + ", ".join(f"{k}{'' if k in required else '?'}: {_shape(v, depth + 1)}"
                               for k, v in props.items()) + "}"
    return str(kind or "any") if not isinstance(kind, list) else "|".join(map(str, kind))


def _returns(action: str, results: dict[str, Any]) -> str:
    if action not in results:
        return NO_RESULT_SCHEMA
    text = _shape(results[action])
    return text if len(text) <= RETURNS_CHARS else text[:RETURNS_CHARS - 3] + "..."


#: Longest full doc an action ships into the sandbox (help(name)); the catalogue description, cut at a word.
REFERENCE_DOC_CHARS = 1500


def _kind(action: str, effect: str) -> str:
    """read | plan (a read that prepares an apply) | apply | write. Code mode calls only read and plan."""
    if effect in READ_EFFECTS:
        return "plan" if action.endswith((".plan", "_plan")) else "read"
    return "apply" if action.endswith((".apply", "_apply")) else "write"


def reference(rows: list[dict[str, Any]] | None = None, hints: dict[str, dict[str, Any]] | None = None,
              legacy: frozenset[str] | None = None) -> dict[str, dict[str, Any]]:
    """action -> generated reference entry {family, name, effect, kind, summary, doc, params, open} for every action of
    ``surface()``; params = [[name, annotation, required, default]] in stub order (etch_stubs rules: same types, enums
    as Literal, test-only params left out; default None = ``...``), open = extra keywords allowed or fields unknown.
    Generated from the catalogue and the handler-derived hints on every call, never hand-written."""
    from .etch_stubs import SKIPPED_ROLES, _annotation, _doc, function_name, legacy_names, module_name
    if rows is None or hints is None:
        from . import etch_actions
        rows = etch_actions.catalogue() if rows is None else rows
        hints = etch_actions.params() if hints is None else hints
    legacy = legacy_names() if legacy is None else legacy
    from .etch_schemas import RESULTS
    out: dict[str, dict[str, Any]] = {}
    for row in rows:
        action = str(row["action"])
        if action in legacy:
            continue
        roles = row.get("params") or {}
        hint = hints.get(action) or {}
        fields = hint.get("params")
        params: list[list[Any]] = []
        is_open = True
        if isinstance(fields, dict):
            kept = [(name, spec) for name, spec in fields.items() if roles.get(name) not in SKIPPED_ROLES]
            for want in (True, False):
                for name, spec in kept:
                    if bool(spec.get("required")) is want:
                        default = spec.get("default")
                        params.append([name, _annotation(spec), want,
                                       default if isinstance(default, (bool, int, float, str)) else None])
            is_open = hint.get("closed", True) is False
        text = " ".join(str(row.get("description") or "").split())
        if len(text) > REFERENCE_DOC_CHARS:
            text = text[:REFERENCE_DOC_CHARS - 3].rsplit(" ", 1)[0] + "..."
        effect = str(row.get("effect") or "")
        out[action] = {"family": module_name(str(row["family"])), "name": function_name(action), "effect": effect,
                       "kind": _kind(action, effect), "summary": _doc(text).replace("\\\\", "\\"), "doc": text,
                       "params": params, "open": is_open, "returns": _returns(action, RESULTS)}
        fields = _reply_fields(action, RESULTS)
        if fields:
            out[action]["fields"] = fields
    return out


def _reply_fields(action: str, results: dict[str, Any]) -> list[str]:
    """The fields= names of a FIELDS_ACTIONS action: the top-level keys of its recorded reply schema."""
    if action not in FIELDS_ACTIONS:
        return []
    props = (results.get(action) or {}).get("properties")
    return sorted(props) if isinstance(props, dict) else []


_ENCODED_REFERENCE: list[Any] = [None, ""]   # [reference object, its JSON]: encoded once per reference object


def _setup_message(*, prelude: str, surface: dict[str, Any], reference: dict[str, Any]) -> dict[str, Any]:
    return {"op": "setup", "reference": reference, "prelude": prelude, "surface": surface,   # reference first: _setup_line
            "discovery": {"limit_default": SEARCH_LIMIT_DEFAULT, "limit_max": SEARCH_LIMIT_MAX,
                          "help_chars": HELP_CHARS_MAX, "no_returns": NO_RESULT_SCHEMA}}


def _setup_line(*, prelude: str, surface: dict[str, Any], reference: dict[str, Any]) -> bytes:
    """The setup message as one JSON line; the reference part (~300 KB) is encoded once per reference object."""
    msg = _setup_message(prelude=prelude, surface=surface, reference={})
    if _ENCODED_REFERENCE[0] is not reference:
        _ENCODED_REFERENCE[:] = [reference, json.dumps(reference, default=str)]
    head = json.dumps(msg, default=str)
    marker = '"reference": {}'
    return (head.replace(marker, '"reference": ' + _ENCODED_REFERENCE[1], 1) + "\n").encode()


_PRELUDE: list[str] = []


def _prelude() -> str:
    if not _PRELUDE:
        _PRELUDE.append((SANDBOX_DIR / "prelude.py").read_text(encoding="utf-8"))
    return _PRELUDE[0]


def _run_message(*, script: str, state: dict[str, Any] | None = None, keep: bool = False,
                 info: dict[str, Any] | None = None, skills: dict[str, str] | None = None) -> dict[str, Any]:
    msg: dict[str, Any] = {"op": "run", "script": script}
    if skills:
        msg["skills"] = json.dumps(skills)   # name -> doc line, for etch_api.search/help (family "skills")
    if keep:
        msg["state"] = json.dumps({**(state or {}), "info": info or {}})
    return msg


def run_script(script: str, *, call_host: Callable[[str, dict[str, Any]], Any],
               surface_map: dict[str, dict[str, str]] | None = None, effects: dict[str, str] | None = None,
               reference: dict[str, dict[str, Any]] | None = None,
               max_calls: int = DEFAULT_MAX_CALLS, timeout_s: float = DEFAULT_TIMEOUT_S,
               command: list[str] | None = None, pool: RunnerPool | None = None,
               sessions: CodeSessions | None = None, session: str | None = None,
               fingerprint: Callable[[], str | None] | None = None, fingerprint_mode: str = "workspace",
               skills: CodeSkills | None = None) -> dict[str, Any]:
    """Run ``script`` read-only and return the envelope {ok, result, stdout, error, calls, trace, safety?, ...}.
    ``pool`` supplies a pre-started runner (envelope ``runner``: warm) and starts the next one; without it every run
    starts its own runner (cold). With ``sessions`` the run is a REPL step of ``session`` (default "default"):
    the kept state is restored first and the new one kept after (envelope ``session``); ``fingerprint`` (the open
    documents' hash, read before the script) clears the state when it changed; ``fingerprint_mode`` "off" never
    reads it (for an instance with a project this caller did not open: writes and idle still clear). ``skills``: the
    saved-snippet store behind etch_api.skills (None = no store; a skill runs inside this run, same caps)."""
    t0 = time.monotonic()
    caps = {"max_calls": max_calls, "timeout_s": timeout_s, "output_bytes": OUTPUT_CAP_BYTES}
    base = {"mode": "read-only", "caps": caps}
    if not isinstance(script, str) or not script.strip():
        return _finish(base, t0, error=_error("CODE_BAD_PARAMS", "script must be a non-empty string"))
    if len(script.encode()) > SCRIPT_CAP_BYTES:
        return _finish(base, t0, error=_error("CODE_BAD_PARAMS", f"script is larger than {SCRIPT_CAP_BYTES} bytes"))
    if isinstance(max_calls, bool) or not isinstance(max_calls, int) or not 1 <= max_calls <= MAX_CALLS_LIMIT:
        return _finish(base, t0, error=_error("CODE_BAD_PARAMS", f"max_calls must be an integer 1..{MAX_CALLS_LIMIT}"))
    if fingerprint_mode not in FINGERPRINT_MODES:
        return _finish(base, t0, error=_error("CODE_BAD_PARAMS", f"fingerprint must be one of "
                                                                 f"{', '.join(FINGERPRINT_MODES)}"))
    name = SESSION_DEFAULT if session is None else session
    if sessions is not None and (not isinstance(name, str) or not name.strip() or len(name) > SESSION_NAME_CHARS):
        return _finish(base, t0, error=_error("CODE_BAD_PARAMS", f"session must be a non-empty string of at most "
                                                                 f"{SESSION_NAME_CHARS} characters"))
    if surface_map is None or effects is None:
        surface_map, effects = surface()
        reference = _default_reference() if reference is None else reference
    try:
        cmd = command or runtime_command()
    except CodeModeUnavailable as exc:
        return _finish(base, t0, error=_error(exc.code, str(exc)))
    fields_map = {action: list(entry["fields"]) for action, entry in (reference or {}).items()
                  if isinstance(entry, dict) and entry.get("fields")}
    setup = _setup_line(prelude=_prelude(), surface=surface_map, reference=reference or {})
    fp = state = cleared = info = None
    if sessions is not None:
        try:
            fp = "off" if fingerprint_mode == "off" else fingerprint() if fingerprint is not None else None
        except Exception:   # noqa: BLE001 (an unreadable fingerprint clears a kept state, it does not fail the run)
            fp = None
        state, cleared = sessions.begin(name, fp)
        info = {**sessions.info(name), "cleared": cleared, "fingerprint": fp}
        base["session"] = {"name": name, "run": info["runs"] + 1, "cleared": cleared}
    runner, warm = pool.take(cmd, setup) if pool is not None else (_Runner(cmd, setup), False)
    base["runner"] = "warm" if warm else "cold"
    proc, lines = runner.proc, runner.lines
    trace: list[dict[str, Any]] = []
    host_events: list[dict[str, Any]] = []
    safety: list[dict[str, Any]] = []
    done: dict[str, Any] | None = None
    error: dict[str, Any] | None = None
    started = False

    def send(obj: dict[str, Any]) -> None:
        proc.stdin.write((json.dumps(obj, default=str) + "\n").encode())
        proc.stdin.flush()

    try:
        while True:
            remaining = t0 + timeout_s - time.monotonic()
            line = None
            try:
                line = lines.get(timeout=max(remaining, 0.001)) if remaining > 0 else None
            except queue.Empty:
                pass
            if line is None and remaining <= 0 or line is None and time.monotonic() - t0 >= timeout_s:
                n = len(trace)
                error = _error("CODE_TIMEOUT", f"the script ran longer than {timeout_s:g} s; the sandbox was stopped "
                                               f"after {n} etch call{'' if n == 1 else 's'}; make fewer or smaller "
                                               f"calls per run: {CUT_HINT}", calls=n)
                break
            if line is None:
                error = _error("CODE_SANDBOX_CRASH", "the sandbox ended without a result (a refused runtime effect, "
                                                     "e.g. os.system, ends the run)")
                break
            try:
                msg = json.loads(line)
            except ValueError:
                error = _error("CODE_SANDBOX_PROTOCOL", "the sandbox wrote a line that is not JSON")
                break
            op = msg.get("op") if isinstance(msg, dict) else None
            if op == "ready" and not started:
                started = True
                base["runtime"] = msg.get("runtime")
                if not runner.setup_written(t0 + timeout_s - time.monotonic()):
                    error = _error("CODE_TIMEOUT", f"the sandbox did not take its setup within {timeout_s:g} s")
                    break
                try:
                    index = skills.index() if skills is not None else {}
                except OSError:
                    index = {}
                send(_run_message(script=script, state=state, keep=sessions is not None, info=info, skills=index))
            elif op == "call" and started and str(msg.get("name")).startswith(SKILL_CALL_PREFIX):
                send(_handle_skill(msg, skills, host_events, len(trace)))
            elif op == "call" and started:
                send(_handle_call(msg, call_host, effects, max_calls, trace, safety, fields_map))
            elif op == "done" and started:
                done = msg
                break
            else:
                error = _error("CODE_SANDBOX_PROTOCOL", f"unexpected sandbox message {str(op)[:40]!r}")
                break
    except OSError:
        error = _error("CODE_SANDBOX_CRASH", "the sandbox closed its input")
    finally:
        runner.kill()   # one use per runner, whatever happened
    result = stdout = None
    if done is not None:
        result, stdout = done.get("result"), done.get("stdout") or ""
        script_error = done.get("error")
        if script_error and error is None:
            error = _error(str(script_error.get("code") or "CODE_SCRIPT_ERROR"), str(script_error.get("message", "")),
                           type=script_error.get("type"), traceback=script_error.get("traceback"))
    if sessions is not None:
        base["session"] = _session_block(sessions, name, base["session"], done, state, fp)
    return _finish(base, t0, error=error, result=result, stdout=stdout, trace=_with_host_events(trace, host_events),
                   safety=safety)


def _refusal(name: Any, params: Any, effects: dict[str, str], max_calls: int, used: int,
             fields_map: dict[str, list[str]] | None = None, gather: bool = False) -> dict[str, Any] | None:
    if used >= max_calls:
        return {"ok": False, "code": "CODE_CALL_CAP", "message": f"more than {max_calls} etch calls in one script"}
    if not isinstance(name, str) or name not in effects:
        return {"ok": False, "code": "CODE_UNKNOWN_ACTION", "message": f"{str(name)[:120]!r} is not in the catalogue"}
    if not isinstance(params, dict):
        return {"ok": False, "code": "CODE_BAD_PARAMS", "message": "params must be an object"}
    if effects[name] not in READ_EFFECTS:   # also inside gather (same code as a single call)
        return {"ok": False, "code": "CODE_WRITE_REFUSED",
                "message": f"code mode is read-only: {name} has effect {effects[name] or 'unknown'}; "
                           "run it as a direct etch call (plan/apply)"}
    kind = _kind(name, effects[name])
    if gather and kind != "read":
        return {"ok": False, "code": "CODE_GATHER_WRITE",
                "message": f"{name} is a {kind} call: etch_api.gather runs calls in parallel and takes reads only; "
                           "call plans one at a time outside gather (applies run as direct etch calls)"}
    valid = (fields_map or {}).get(name)
    if valid and "fields" in params:
        wanted = params["fields"]
        if not isinstance(wanted, list) or not wanted or not all(isinstance(f, str) for f in wanted):
            return {"ok": False, "code": "CODE_BAD_PARAMS",
                    "message": f"fields must be a non-empty list of reply key names; valid: {', '.join(valid)}"}
        unknown = [f for f in wanted if f not in valid]
        if unknown:
            return {"ok": False, "code": "UNKNOWN_FIELD",
                    "message": f"{name} has no reply field {', '.join(map(repr, unknown))[:300]}; "
                               f"valid fields: {', '.join(valid)}"}
    return None


def _invoke(name: str, params: dict[str, Any], call_host: Callable[[str, dict[str, Any]], Any],
            entry: dict[str, Any], fields_map: dict[str, list[str]] | None = None
            ) -> tuple[dict[str, Any], dict[str, Any] | None]:
    """(reply, lifted safety keys or None) for one authorized read. fields= (FIELDS_ACTIONS, checked by _refusal) is
    taken off the call and applied to the reply after the safety keys were lifted from the full reply."""
    picked = None
    wanted = params.get("fields") if (fields_map or {}).get(name) else None
    if wanted is not None:
        params = {key: value for key, value in params.items() if key != "fields"}
        entry["fields"] = len(wanted)
    try:
        result = call_host(name, params)
        reply = {"ok": True, "result": result}
        if isinstance(result, dict):
            if result.get("job_id"):
                entry["job"] = result["job_id"]
            picked = {key: result[key] for key in SAFETY_KEYS if result.get(key) not in (None, False, [], {}, "")} or None
            if wanted is not None:
                reply["result"] = {key: result[key] for key in wanted if key in result}
    except CodeCallRefused as exc:
        reply = {"ok": False, "code": exc.code, "message": exc.message}
    except Exception as exc:  # noqa: BLE001 (one failed call is the script's to handle)
        reply = {"ok": False, "code": "CODE_HOST_ERROR", "message": f"{type(exc).__name__}: {exc}"[:500]}
    return reply, picked


def _handle_call(msg: dict[str, Any], call_host: Callable[[str, dict[str, Any]], Any], effects: dict[str, str],
                 max_calls: int, trace: list[dict[str, Any]], safety: list[dict[str, Any]],
                 fields_map: dict[str, list[str]] | None = None) -> dict[str, Any]:
    if "batch" in msg:
        return _handle_batch(msg["batch"], call_host, effects, max_calls, trace, safety, fields_map)
    name, params = msg.get("name"), msg.get("params")
    entry: dict[str, Any] = {"i": len(trace) + 1, "name": str(name)[:120]}
    t = time.monotonic()
    reply = _refusal(name, params, effects, max_calls, len(trace), fields_map)
    picked = None
    if reply is None:
        reply, picked = _invoke(name, params, call_host, entry, fields_map)
    if picked:
        safety.append({"call": entry["i"], "name": name, **picked})
    entry["code"] = "OK" if reply.get("ok") else reply["code"]
    entry["ms"] = round((time.monotonic() - t) * 1000, 1)
    if len(trace) <= max_calls:  # one over-cap entry is kept, later ones only count
        trace.append(entry)
    return reply


#: Concurrent host calls per etch_api.gather. Altium runs jobs one at a time on its main thread (the plugin
#: serializes them); what overlaps is the rest of each call: HTTP, the plugin's completion lane (result
#: serialization) and client-side shaping. Only reads run here: plan/apply items are refused (CODE_GATHER_WRITE).
GATHER_PARALLEL = 4


def _handle_batch(batch: Any, call_host: Callable[[str, dict[str, Any]], Any], effects: dict[str, str],
                  max_calls: int, trace: list[dict[str, Any]], safety: list[dict[str, Any]],
                  fields_map: dict[str, list[str]] | None = None) -> dict[str, Any]:
    """etch_api.gather: check every item in order (cap, catalogue, reads only: a plan/apply item is CODE_GATHER_WRITE)
    like single calls, then run the allowed
    ones on up to GATHER_PARALLEL threads; trace and safety stay in item order."""
    from concurrent.futures import ThreadPoolExecutor
    if not isinstance(batch, list) or not batch:
        return {"ok": False, "code": "CODE_BAD_PARAMS", "message": "gather needs at least one deferred call"}
    t = time.monotonic()
    used = len(trace)
    slots: list[tuple[dict[str, Any], Any, Any, dict[str, Any] | None]] = []
    for item in batch:
        name, params = (item.get("name"), item.get("params")) if isinstance(item, dict) else (None, None)
        entry = {"i": used + 1, "name": str(name)[:120], "gather": True}
        refusal = _refusal(name, params, effects, max_calls, used, fields_map, gather=True)
        used += 1
        slots.append((entry, name, params, refusal))
    todo = [slot for slot in slots if slot[3] is None]
    replies: dict[int, tuple[dict[str, Any], dict[str, Any] | None]] = {}
    if todo:
        with ThreadPoolExecutor(max_workers=min(GATHER_PARALLEL, len(todo))) as pool:
            futures = {slot[0]["i"]: pool.submit(_invoke, slot[1], slot[2], call_host, slot[0], fields_map) for slot in todo}
            replies = {i: future.result() for i, future in futures.items()}
    results = []
    ms = round((time.monotonic() - t) * 1000, 1)
    for entry, name, _params, refusal in slots:
        reply, picked = (refusal, None) if refusal is not None else replies[entry["i"]]
        if picked:
            safety.append({"call": entry["i"], "name": name, **picked})
        entry["code"] = "OK" if reply.get("ok") else reply["code"]
        entry["ms"] = ms
        if len(trace) <= max_calls:
            trace.append(entry)
        results.append(reply)
    return {"ok": True, "results": results}


def _session_block(sessions: CodeSessions, name: str, block: dict[str, Any], done: dict[str, Any] | None,
                   before: dict[str, Any] | None, fp: str | None) -> dict[str, Any]:
    """Keep the sandbox's new state (a run without a result keeps the old one) and say what is kept and why not."""
    new = done.get("state") if isinstance(done, dict) else None
    cleared = block.get("cleared")
    if isinstance(new, dict):
        if new.get("reset"):
            cleared = "reset"
        keep = {"defs": new.get("defs") or [], "vars": new.get("vars") or ""}
        cleared = sessions.end(name, keep if keep["defs"] or keep["vars"] else None, fp) or cleared
        block = {**block, "kept": list(new.get("kept") or []) if cleared != "too_large" else [],
                 "skipped": new.get("skipped") or [], "restored_lost": new.get("lost") or []}
    else:
        sessions.end(name, before, fp)   # sandbox crash/timeout: the previous state stays as it was
        block = {**block, "kept": None, "note_state": "no new state (the run did not finish); the previous one stays"}
    block["cleared"] = cleared
    block["bytes"] = sessions.info(name)["bytes"]
    if cleared:
        block["note"] = "session state cleared before or during this run: " + CLEAR_NOTES.get(cleared, cleared)
    return {k: v for k, v in block.items() if v not in (None, [], "") or k in ("cleared", "kept")}


def _finish(base: dict[str, Any], t0: float, *, error: dict[str, Any] | None, result: Any = None, stdout: str | None = None,
            trace: list[dict[str, Any]] | None = None, safety: list[dict[str, Any]] | None = None) -> dict[str, Any]:
    out: dict[str, Any] = {"ok": error is None, "result": result, "stdout": stdout or "", "error": error,
                           "calls": sum(1 for e in trace or [] if "host" not in e), "trace": trace or [], **base}
    if safety:
        out["safety"] = safety
        if any(item.get("partial") for item in safety):
            out["partial"] = True
    size = len(json.dumps({"result": result, "stdout": out["stdout"]}, default=str).encode())
    if size > OUTPUT_CAP_BYTES:
        out["stdout"] = out["stdout"][-4096:]
        if len(json.dumps(result, default=str).encode()) > OUTPUT_CAP_BYTES - 8192:
            out["result"] = None
        out["partial"] = True
        kept = len(json.dumps({"result": out["result"], "stdout": out["stdout"]}, default=str).encode())
        calls = out["calls"]
        dropped = "result dropped, " if result is not None and out["result"] is None else ""
        out["truncated"] = {"bytes": size, "cap": OUTPUT_CAP_BYTES, "cut_bytes": size - kept, "calls": calls,
                            "message": f"output was {size} bytes, over the {OUTPUT_CAP_BYTES}-byte cap: {size - kept} "
                                       f"bytes cut ({dropped}stdout kept its last 4096 chars) after {calls} etch "
                                       f"call{'' if calls == 1 else 's'}; next run: {CUT_HINT}"}
    out["ms"] = round((time.monotonic() - t0) * 1000)
    return out
