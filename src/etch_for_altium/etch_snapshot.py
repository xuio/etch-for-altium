"""``etch snapshot``: read a project once, then answer reads offline from the stored results.

``etch snapshot <project.PrjPcb>`` stages the project once and runs the read-only scopes (the
``design.state.inspect`` export scopes, schematic connectivity and, per PcbDoc, bulk copper and PCB
connectivity). Every action is checked against the catalogue before anything reaches the host (no
upload, no health call): a scope whose action is marked ``mutating`` is refused. The results are
written on the client under ``<state_dir>/snapshots/<handle>/`` (``manifest.json`` +
``scopes/<sha256>.json``):

* the handle is the first 12 hex digits of a key over exactly the files staging uploads (every
  project-folder file except outputs/logs/previews/dotfiles, the external libraries and their model
  assets, see ``etch_daily.project_upload_plan``), the etch/export versions, the planned scopes
  (action names and non-path params), the host Worker build and the installed Altium's native-module
  hash. Unchanged files on the same host give the same handle, served without any Altium job;
* the key is checked against what staging actually pushed (a local save during staging aborts the
  snapshot), and staging hash-probes every file on the host: a file edited on the host is left alone,
  recorded under ``host_drift`` and makes the snapshot ``partial``;
* a snapshot is reused only when it is ``complete`` and ``reusable``: every scope ok, no missing
  library, no host drift, the Altium build known. ``--refresh`` always reads again and the new result
  replaces the old one under the same handle;
* scope files are content-addressed and the manifest is replaced atomically under a per-handle lock,
  so a reader holding the previous manifest still reads consistent data (and retries once);
* a failed scope is recorded with its error code and message and surfaced by every reader
  (``SNAPSHOT_SCOPE_FAILED``); it is never stored as an empty success. An export with no components
  is status ``empty``: readers print it, warn, and exit with status 1 (:data:`EMPTY_EXIT`);
* readers verify each scope file against the sha256 in the manifest (``SNAPSHOT_CORRUPT``) and warn
  when the project's working tree no longer matches the snapshot.

With a handle (``--snapshot H`` or ``ETCH_SNAPSHOT=H``) the etch client refuses to build a host
connection at all (:func:`refuse_live`), so a command that would need live Altium fails with
``SNAPSHOT_UNSUPPORTED`` instead of silently calling it.
"""
from __future__ import annotations

import contextlib
import hashlib
import json
import os
import secrets
import shutil
import time
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Callable, Iterator

from . import __version__, etch_actions, etch_daily, etch_design
from .etch_platform import is_windows, lock_file, unlock_file  # fcntl.flock on POSIX, msvcrt.locking on Windows

FORMAT = "etch.snapshot/2"
_OLD_FORMATS = ("etch.snapshot/1",)
ENV = "ETCH_SNAPSHOT"
#: Bump when scope semantics change in a way the planned actions/params do not show (they are hashed too).
SCOPE_SET_VERSION = "3"
#: Exit status of a reader whose export scope is empty (the data is still printed, with a warning).
EMPTY_EXIT = 1
DEFAULT_KEEP = 3
_HANDLE_MIN = 4
_HANDLE_LEN = 12
_HEX = frozenset("0123456789abcdef")
_PATH_PARAMS = frozenset({"project_path", "path"})
_PLACEHOLDER_PROJECT = "<host-project>"
_PLACEHOLDER_DIRECTORY = "<host-directory>"
#: Leftover ``.tmp-``/``.trash-`` directories older than this are swept on create and prune.
STALE_SECONDS = 3600


class SnapshotError(ValueError):
    """A snapshot request that cannot be answered; ``code`` is the stable error code."""

    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code


def handle_from(args: Any = None) -> str | None:
    """The snapshot handle of this invocation: ``--snapshot`` (``args.snapshot_handle``) or ``ETCH_SNAPSHOT``."""
    value = getattr(args, "snapshot_handle", None) if args is not None else None
    return (value or os.environ.get(ENV) or "").strip() or None


def refuse_live(args: Any = None, what: str = "this command") -> None:
    """Fail closed before any host connection is made while a snapshot handle is in effect."""
    handle = handle_from(args)
    if handle:
        raise SnapshotError("SNAPSHOT_UNSUPPORTED",
                            f"{what} needs live Altium, but snapshot {handle} is selected (--snapshot / {ENV}); "
                            "snapshot reads never contact the host. Supported offline: etch view, etch export, etch trace, etch spice, "
                            "etch islands, etch snapshot --show/--scope/--list/--prune and the MCP etch_view/etch_trace/etch_spice/"
                            "etch_export/etch_islands tools. Unset the handle to run it live")


def root(settings: etch_daily.EtchSettings) -> Path:
    return settings.state_dir / "snapshots"


def _is_handle_name(name: str) -> bool:
    return len(name) == _HANDLE_LEN and set(name) <= _HEX


# --------------------------------------------------------------------------- keying

#: A file modified this close (ns) to when it was hashed gets no recorded stat ("racy": a later edit in
#: the same timestamp tick would keep size and mtime), so readers always re-hash it.
RACY_NS = 2_000_000_000


#: Stat fields that must all match a recorded row before its sha256 is reused (as git does): size and
#: mtime_ns, plus ctime_ns/ino/dev, which user tools cannot set back (cp -p, rsync -t, touch -r, a restore).
STAT_FIELDS = ("size", "mtime_ns", "ctime_ns", "ino", "dev")


def _stat_row(st: os.stat_result) -> dict[str, int]:
    return {"size": st.st_size, "mtime_ns": st.st_mtime_ns, "ctime_ns": st.st_ctime_ns, "ino": st.st_ino, "dev": st.st_dev}


def _digest(path: Path, known: dict[str, Any] | None = None) -> dict[str, Any]:
    """``{sha256, size, mtime_ns, ctime_ns, ino, dev}`` of a file. ``known`` (a row recorded earlier) is
    reused without hashing only when all of ``STAT_FIELDS`` still match (a row without them, e.g. from an
    older manifest, is always re-hashed); the stat is recorded only when the file did not change while it
    was hashed and is not racy, otherwise the stat fields are None (always re-hashed). Not covered: clock
    skew on network shares."""
    before = path.stat()
    stat = _stat_row(before)
    if known and known.get("sha256") and all(known.get(f) is not None and known[f] == stat[f] for f in STAT_FIELDS):
        return {"sha256": known["sha256"], **stat}
    sha = etch_daily.sha256_file(path)
    after = path.stat()
    stable = _stat_row(after) == stat and time.time_ns() - after.st_mtime_ns >= RACY_NS
    return {"sha256": sha, **(stat if stable else dict.fromkeys(STAT_FIELDS))}


def inventory(project: Path, known: dict[str, dict[str, Any]] | None = None) -> tuple[dict[str, Any], dict[str, str]]:
    """What staging uploads, hashed: ``({files, libraries, missing_libraries}, {local path: sha256})``.

    ``files`` are project-folder files (relative paths), ``libraries`` the external library documents
    and their model assets (absolute paths); each row carries ``sha256`` and the ``STAT_FIELDS``.
    ``known`` maps row paths to rows recorded earlier: a file whose recorded stat still matches is
    not re-hashed (the reader's staleness check). The second value covers the files staging reports
    in ``pushed`` (folder files and external libraries) for the after-staging check.
    """
    known = known or {}
    missing: list[str] = []
    files, external, assets = etch_daily.project_upload_plan(project, missing=missing)
    folder = project.parent
    pushed: dict[str, str] = {}
    rows = []
    for path in files:
        relative = str(path.relative_to(folder)).replace("\\", "/")
        row = {"path": relative, **_digest(path, known.get(relative))}
        pushed[str(path)] = row["sha256"]
        rows.append(row)
    libraries = []
    for path in [*external, *assets]:
        row = {"path": str(path), **_digest(path, known.get(str(path)))}
        if path in external:
            pushed[str(path)] = row["sha256"]
        libraries.append(row)
    return {"files": rows, "libraries": libraries, "missing_libraries": sorted(missing)}, pushed


def _plan_digest(scopes: list["Scope"]) -> str:
    """Scope names, actions and every non-path param (paths are host slot paths, keyed by the files)."""
    digest = hashlib.sha256()
    for scope in scopes:
        params = {key: value for key, value in scope.params.items() if key not in _PATH_PARAMS}
        digest.update(json.dumps([scope.name, scope.action, params], sort_keys=True, default=str).encode() + b"\0")
    return digest.hexdigest()


def content_key(project: Path, hashed: dict[str, Any], *, build_id: str, native_modules: str | None,
                scopes: list["Scope"]) -> dict[str, Any]:
    """Key material over the staged file hashes, versions, planned scopes, host build, Altium build and
    the resolved project path (two copies of one project never share a handle)."""
    digest = hashlib.sha256("\0".join((FORMAT, __version__, etch_design.VERSION, SCOPE_SET_VERSION,
                                       f"staging-{etch_daily.STAGING_LAYOUT_VERSION}", build_id,
                                       native_modules or "altium-unknown", str(project.expanduser().resolve()),
                                       _plan_digest(scopes))).encode())
    for row in hashed["files"]:
        digest.update(f"\0f\0{row['path']}\0{row['sha256']}".encode())
    for row in hashed["libraries"]:
        digest.update(f"\0l\0{row['path']}\0{row['sha256']}".encode())
    for name in hashed["missing_libraries"]:
        digest.update(f"\0m\0{name}".encode())
    key = digest.hexdigest()
    return {"key": key, "handle": key[:_HANDLE_LEN]}


# --------------------------------------------------------------------------- scopes

@dataclass(frozen=True)
class Scope:
    name: str
    action: str
    params: dict[str, Any]


def plan_scopes(project: Path, native_project: str, native_directory: str) -> list[Scope]:
    """The read-only scopes of one snapshot (export first: the views are built from it). Per-PcbDoc
    scopes are named by the document's project-relative path (``copper:Layout/Board.PcbDoc``)."""
    from .etch_ops import EXPORT_SCOPES
    scopes = [Scope("design-state", "design.state.inspect", {"project_path": native_project, "scopes": list(EXPORT_SCOPES)}),
              Scope("schematic-connectivity", "schematic.connectivity.inspect", {"project_path": native_project})]
    for relative in etch_daily._project_documents(project):
        if relative.lower().endswith(".pcbdoc") and (project.parent / relative).is_file():
            native_pcb = native_directory + "\\" + relative.replace("/", "\\")
            scopes.append(Scope(f"copper:{relative}", "pcb.copper.inspect", {"path": native_pcb}))
            scopes.append(Scope(f"pcb-connectivity:{relative}", "pcb.connectivity.inspect", {"path": native_pcb}))
    seen: dict[str, str] = {}
    for scope in scopes:
        folded = scope.name.casefold()
        if folded in seen:
            raise SnapshotError("SNAPSHOT_SCOPE_COLLISION", f"scopes {seen[folded]!r} and {scope.name!r} differ only in "
                                                            "case (or repeat); rename one document")
        seen[folded] = scope.name
    return scopes


def require_read_only(actions: list[str]) -> None:
    """Every action must be in the catalogue and not ``mutating``; checked before the first host call."""
    rows = {row["action"]: row for row in etch_actions.catalogue()}
    for action in actions:
        row = rows.get(action)
        if row is None:
            raise SnapshotError("SNAPSHOT_ACTION_UNKNOWN", f"{action} is not in the action catalogue")
        if row.get("mutating") is not False:
            raise SnapshotError("SNAPSHOT_MUTATING_ACTION", f"{action} is marked mutating in the catalogue; a snapshot "
                                                            "runs read-only actions only")


def _error_of(exc: BaseException) -> tuple[str, str]:
    payload = getattr(exc, "payload", None)
    error = payload.get("error") if isinstance(payload, dict) else None
    if isinstance(error, dict) and error.get("code"):
        return str(error["code"]), str(error.get("message") or exc)
    code = getattr(exc, "code", None)
    return (code if isinstance(code, str) and code else type(exc).__name__.upper()), str(exc)


def _now() -> str:
    return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())


def _write(directory: Path, value: Any) -> dict[str, Any]:
    """Write a scope result content-addressed (``scopes/<sha256>.json``)."""
    data = json.dumps(value, sort_keys=True, separators=(",", ":"), default=str).encode("utf-8")
    sha = hashlib.sha256(data).hexdigest()
    target = directory / "scopes" / f"{sha}.json"
    if not target.exists():
        target.write_bytes(data)
    return {"file": f"scopes/{sha}.json", "sha256": sha, "bytes": len(data)}


# --------------------------------------------------------------------------- create

def _reusable(manifest: dict[str, Any] | None, key: str) -> bool:
    return (manifest is not None and manifest.get("key") == key and manifest.get("status") == "complete"
            and manifest.get("reusable") is True)


def create(bridge: Any, stager: etch_daily.Stager, project: str, *, refresh: bool = False,
           log: Callable[[str], None] = lambda _line: None) -> dict[str, Any]:
    """Snapshot a local project (see the module doc); returns the manifest (``reused`` tells a cache hit)."""
    if not etch_daily.is_client_file(project):
        raise SnapshotError("SNAPSHOT_NEEDS_LOCAL_PROJECT", "etch snapshot needs a local .PrjPcb (its file hashes key the snapshot)")
    local = Path(project).expanduser().resolve()
    if local.suffix.lower() != ".prjpcb":
        raise SnapshotError("SNAPSHOT_NEEDS_LOCAL_PROJECT", f"{local.name} is not a .PrjPcb")
    # Local-only work first: nothing reaches the host (no health call, no upload) before the plan is
    # known to be read-only.
    try:
        hashed, local_digests = inventory(local)
    except (OSError, ValueError) as exc:
        raise SnapshotError("SNAPSHOT_PROJECT_UNREADABLE", f"cannot list {local.name}'s files: {exc}") from exc
    planned = plan_scopes(local, _PLACEHOLDER_PROJECT, _PLACEHOLDER_DIRECTORY)
    require_read_only([scope.action for scope in planned] + [ALTIUM_FACTS_ACTION])
    from .etch_ops import host_build_id
    health = bridge.health()
    build_id = host_build_id(health)
    if not build_id:
        raise SnapshotError("SNAPSHOT_HOST_BUILD_UNKNOWN", "the host did not report its Worker build; a snapshot keys on it")
    altium = _altium_facts(bridge)
    modules = altium.get("native_modules_sha256")
    keyed = content_key(local, hashed, build_id=build_id, native_modules=modules, scopes=planned)
    base = root(stager.settings)
    base.mkdir(parents=True, exist_ok=True)
    sweep_stale(base)
    final = base / keyed["handle"]
    existing = _read_manifest(final) if final.is_dir() else None
    if not refresh and _reusable(existing, keyed["key"]):
        return {**existing, "reused": True}
    if not modules:
        log("WARNING: the host did not report its Altium native-module hash; this snapshot will not be reused")
    started = _now()
    staged = etch_daily.stage_project(stager, local, allow_missing_libraries=True, probe_all=True, report_host_changes=True)
    pushed = staged.get("pushed") or {}
    changed = sorted(set(local_digests) ^ set(pushed) | {path for path, sha in local_digests.items() if pushed.get(path) != sha})
    if changed:
        names = ", ".join(Path(path).name for path in changed[:6])
        raise SnapshotError("SNAPSHOT_SOURCE_CHANGED", f"{len(changed)} file(s) of {local.name} changed while the snapshot "
                                                       f"was staged ({names}); nothing was stored, run it again")
    host_drift = list(staged.get("host_changed") or [])
    for row in host_drift:
        log(f"WARNING: host copy of {row['path']} differs from the local file (host {str(row.get('host_sha256'))[:12]}, "
            f"local {str(row.get('local_sha256'))[:12]}); it was not overwritten, so this snapshot is partial")
    scopes = plan_scopes(local, staged["project"], staged["directory"])
    if [(scope.name, scope.action) for scope in scopes] != [(scope.name, scope.action) for scope in planned]:
        raise SnapshotError("SNAPSHOT_SOURCE_CHANGED", f"{local.name}'s document list changed while the snapshot was staged; "
                                                       "run it again")
    temporary = base / f".tmp-{keyed['handle']}-{os.getpid()}-{secrets.token_hex(4)}"
    (temporary / "scopes").mkdir(parents=True)
    try:
        with _owned(temporary) as owner:
            records: dict[str, dict[str, Any]] = {}
            for scope in scopes:
                records.update(_run_scope(bridge, scope, temporary, log, settings=stager.settings))
                os.utime(owner)                     # heartbeat for sweep_stale
            statuses = [row["status"] for row in records.values()]
            complete = all(status == "ok" for status in statuses) and not hashed["missing_libraries"] and not host_drift
            manifest = {
                "schema": FORMAT, "handle": keyed["handle"], "key": keyed["key"], "run_id": secrets.token_hex(8),
                "project": {"local": str(local), "native": staged["project"], "name": local.name},
                "files": hashed["files"], "libraries": hashed["libraries"], "missing_libraries": hashed["missing_libraries"],
                "host_drift": host_drift, "reusable": bool(modules),
                "etch_version": __version__, "export_version": etch_design.VERSION, "scope_set": SCOPE_SET_VERSION,
                "host": {**_host_facts(health), "altium": altium}, "created_at": started, "finished_at": _now(),
                "status": "complete" if complete else "partial",
                "scopes": records,
            }
            (temporary / "manifest.json").write_text(json.dumps(manifest, indent=2, sort_keys=True, default=str), encoding="utf-8")
        (temporary / ".owner").unlink()      # claim released; the manifest write was the last activity
        _publish(temporary, final, keyed["key"], refresh=refresh)
    finally:
        if temporary.exists():
            shutil.rmtree(temporary, ignore_errors=True)
    published = _read_manifest(final) or manifest
    return {**published, "reused": published.get("run_id") != manifest["run_id"]}


def _run_scope(bridge: Any, scope: Scope, directory: Path, log: Callable[[str], None], *,
               settings: etch_daily.EtchSettings | None = None) -> dict[str, dict[str, Any]]:
    """Run one scope; the design-state scope also yields the normalized ``export`` scope.

    The design-state scope goes through :func:`etch_ops.inspect_design_state` (the plugin writes the result to a
    file under the work root and the client downloads it), so a big board does not hit RESULT_TOO_LARGE.
    """
    record: dict[str, Any] = {"action": scope.action, "params": scope.params, "started_at": _now()}
    try:
        if scope.action == "design.state.inspect" and settings is not None:
            from .etch_ops import inspect_design_state
            result = inspect_design_state(bridge, settings, scope.params["project_path"])
        else:
            result = bridge.call(scope.action, scope.params)
            result = result.get("result", result) if isinstance(result, dict) else result
    except Exception as exc:  # recorded and surfaced, never stored as an empty success
        code, message = _error_of(exc)
        log(f"snapshot scope {scope.name} failed: {code}: {message}")
        failed = {"status": "failed", "code": code, "message": message, "finished_at": _now()}
        records = {scope.name: {**record, **failed}}
        if scope.name == "design-state":   # the export is built from it: it failed with the same error
            records["export"] = {"action": "(Mac) etch_design.normalize of design-state", "params": {},
                                 "started_at": record["started_at"], **failed}
        return records
    record["finished_at"] = _now()
    records = {scope.name: {**record, "status": "ok", **_write(directory, result)}}
    if isinstance(result, dict) and (result.get("partial") or result.get("failed_scopes")):
        records[scope.name]["status"] = "partial"
        records[scope.name]["failed_scopes"] = result.get("failed_scopes") or []
    if scope.name == "design-state":
        from .etch_ops import partial_warnings
        document = etch_design.normalize(result)
        failed = [row for row in (result.get("failed_scopes") or []) if isinstance(row, dict)]
        if failed or result.get("partial"):
            document["partial"] = True
            document["failed_scopes"] = [{key: row.get(key) for key in ("scope", "path", "code", "message") if row.get(key) is not None}
                                         for row in failed]
        status = "partial" if document.get("partial") else ("ok" if document.get("components") else "empty")
        export = {"action": "(Mac) etch_design.normalize of design-state", "params": {}, "status": status,
                  "started_at": record["started_at"], "finished_at": _now(), **_write(directory, document)}
        if status == "empty":
            export.update(code="SNAPSHOT_SCOPE_EMPTY", message="the export has no components")
        elif status == "partial":
            export["failed_scopes"] = document.get("failed_scopes") or []
            for line in partial_warnings(document):
                log(line)
        records["export"] = export
    return records


ALTIUM_FACTS_ACTION = "system.upgrade_gate.status"


def _altium_facts(bridge: Any) -> dict[str, Any]:
    """The installed Altium identity (native modules sha256) and its canary status, from the read-only
    upgrade-gate status; an error is recorded, not raised (an unknown identity only blocks reuse)."""
    try:
        result = bridge.call(ALTIUM_FACTS_ACTION, {})
    except Exception as exc:
        code, message = _error_of(exc)
        return {"status": "failed", "code": code, "message": message}
    daily = (result.get("result", result) if isinstance(result, dict) else {}).get("daily") or {}
    return {key: daily.get(key) for key in ("native_modules_sha256", "status", "code") if daily.get(key) is not None}


def _host_facts(health: dict) -> dict[str, Any]:
    """Versions from /v1/health: Worker build and whatever Altium/host version fields it reports."""
    facts: dict[str, Any] = {}
    for key, value in (health or {}).items():
        lowered = key.lower()
        if any(word in lowered for word in ("token", "secret", "key", "password")):
            continue
        if lowered in {"worker", "altium", "version", "altium_version", "host", "build", "plugin"} or "version" in lowered:
            facts[key] = value
    return facts


# --------------------------------------------------------------------------- storage

@contextlib.contextmanager
def _lock(directory: Path) -> Iterator[Path | None]:
    """Exclusive per-handle lock (``.lock-<handle>`` next to the snapshot) around publish and prune;
    yields the lock file's path. Lock files are removed with their snapshot (``_remove``) or as
    orphans (``sweep_stale``), so a holder re-opens when the file it locked was unlinked meanwhile."""
    directory.parent.mkdir(parents=True, exist_ok=True)
    path = directory.parent / f".lock-{directory.name}"
    while True:
        handle = open(path, "a+b")
        try:
            lock_file(handle)
            if _same_file(handle, path):
                break
        except BaseException:
            handle.close()
            raise
        handle.close()                          # locked an unlinked file: take the current one
    try:
        yield path
    finally:
        unlock_file(handle)
        handle.close()


def _same_file(handle: Any, path: Path) -> bool:
    try:
        return os.fstat(handle.fileno()).st_ino == os.stat(path).st_ino
    except FileNotFoundError:
        return False


def _try_lock(path: Path) -> Any:
    """An open handle holding a non-blocking exclusive lock on ``path``, or None when another process
    holds it (or the file is gone)."""
    try:                                                         # never O_CREAT: a vanished .owner stays gone
        handle = os.fdopen(os.open(path, os.O_RDWR | getattr(os, "O_BINARY", 0)), "r+b")
    except OSError:
        return None
    try:
        lock_file(handle, blocking=False)
    except OSError:
        handle.close()
        return None
    if not _same_file(handle, path):
        handle.close()
        return None
    return handle


@contextlib.contextmanager
def _owned(temporary: Path) -> Iterator[Path]:
    """A creator's claim on its ``.tmp-`` directory: ``.owner`` is locked for the whole run (a sweep
    never removes a locked one, however long the run takes) and touched after every scope."""
    owner = temporary / ".owner"
    with open(owner, "a+b") as handle:
        lock_file(handle)
        yield owner


def _referenced(manifest: dict[str, Any] | None) -> set[str]:
    return {Path(str(record["file"])).name for record in ((manifest or {}).get("scopes") or {}).values()
            if isinstance(record, dict) and record.get("file")}


def _retrying(operation: Callable[[], Any], *, attempts: int = 8) -> Any:
    """Windows: a reader holding a file open makes rename/replace raise PermissionError for a moment;
    retry with a short backoff (0.05 s doubling, ~6 s total) before giving up."""
    delay = 0.05
    for attempt in range(attempts):
        try:
            return operation()
        except PermissionError:
            if attempt == attempts - 1:
                raise
            time.sleep(delay)
            delay *= 2


def _publish(temporary: Path, final: Path, key: str, *, refresh: bool) -> None:
    """Publish under the per-handle lock. A new handle is one atomic rename. An existing one keeps a
    concurrent creator's complete, reusable result unless this run is a refresh; otherwise the new
    content-addressed scope files are moved in next to the old ones and the manifest is replaced
    atomically (files of the previous manifest stay one generation for readers that still hold it)."""
    with _lock(final):
        if not final.exists():
            _retrying(lambda: os.rename(temporary, final))
            return
        current = _read_manifest(final)
        if not refresh and _reusable(current, key):
            return                              # another run published a complete snapshot of the same files
        scopes = final / "scopes"
        scopes.mkdir(exist_ok=True)
        for source in (temporary / "scopes").iterdir():
            target = scopes / source.name
            if not target.exists():
                _retrying(lambda: os.replace(source, target))
        new = json.loads((temporary / "manifest.json").read_text(encoding="utf-8"))
        _retrying(lambda: os.replace(temporary / "manifest.json", final / "manifest.json"))
        keep = _referenced(new) | _referenced(current)
        for path in scopes.iterdir():
            if path.name not in keep:
                with contextlib.suppress(OSError):
                    path.unlink()


def _last_activity(path: Path) -> float:
    """Newest mtime of a ``.tmp-``/``.trash-`` directory, its ``.owner`` heartbeat, manifest and scope files."""
    stamps = [path.stat().st_mtime]
    for child in (path / ".owner", path / "manifest.json", path / "scopes"):
        with contextlib.suppress(OSError):
            stamps.append(child.stat().st_mtime)
    with contextlib.suppress(OSError):
        stamps += [child.stat().st_mtime for child in (path / "scopes").iterdir()]
    return max(stamps)


def sweep_stale(base: Path, *, max_age: float = STALE_SECONDS) -> list[str]:
    """Remove ``.tmp-``/``.trash-`` leftovers (killed creators, failed deletes) idle for ``max_age`` s and
    orphaned ``.lock-<handle>`` files. A ``.tmp-`` whose creator still holds its ``.owner`` lock is in
    use and never removed, however old; idle time is the newest activity inside it, not the directory's
    own mtime (which writing scope files does not change)."""
    removed: list[str] = []
    if not base.is_dir():
        return removed
    cutoff = time.time() - max_age
    for path in sorted(base.iterdir()):
        try:
            if path.name.startswith((".tmp-", ".trash-")) and path.is_dir():
                claim = _try_lock(path / ".owner") if path.name.startswith(".tmp-") else None
                if path.name.startswith(".tmp-") and (path / ".owner").exists() and claim is None:
                    continue                    # its creator is running
                try:
                    if _last_activity(path) < cutoff:
                        if claim is not None and is_windows():
                            claim.close()       # Windows cannot delete the open .owner
                        _retrying(lambda: shutil.rmtree(path))
                        removed.append(path.name)
                finally:
                    if claim is not None:
                        claim.close()
            elif path.name.startswith(".lock-") and path.is_file() and not (base / path.name[len(".lock-"):]).exists():
                claim = _try_lock(path)
                if claim is not None:
                    try:
                        if not (base / path.name[len(".lock-"):]).exists():
                            if is_windows():    # Windows cannot unlink an open file; a new opener makes it fail
                                claim.close()
                            path.unlink()
                            removed.append(path.name)
                    finally:
                        claim.close()
        except OSError:
            pass
    return removed


def _remove(directory: Path) -> None:
    with _lock(directory) as lock:
        trash = directory.parent / f".trash-{directory.name}-{secrets.token_hex(4)}"
        _retrying(lambda: os.rename(directory, trash))
        if lock is not None:
            with contextlib.suppress(OSError):
                lock.unlink()                   # waiters re-open (see _lock)
    shutil.rmtree(trash, ignore_errors=True)


def prune(settings: etch_daily.EtchSettings, project: str | None = None, *, keep: int = DEFAULT_KEEP) -> dict[str, Any]:
    """Keep the newest ``keep`` (at least 1) snapshots per project (only ``project``'s when given) and
    delete the rest; without a project, unreadable and old-format snapshot directories go too. The
    snapshot selected by ``ETCH_SNAPSHOT`` (the one being served) is never deleted. Stale
    ``.tmp-``/``.trash-`` leftovers and orphaned lock files are swept either way."""
    if keep < 1:
        raise SnapshotError("SNAPSHOT_PRUNE_INVALID", f"--keep must be 1 or more (got {keep}); a project's newest "
                                                      "snapshot is always kept")
    served = handle_from(None)
    base = root(settings)
    swept = sweep_stale(base)
    groups: dict[str, list[tuple[str, Path]]] = {}
    unreadable: list[Path] = []
    for directory in sorted(base.iterdir()) if base.is_dir() else []:
        if directory.name.startswith(".") or not directory.is_dir():
            continue
        manifest = _read_manifest(directory)
        if manifest is None or not _is_handle_name(directory.name):
            unreadable.append(directory)
            continue
        stamp = str(manifest.get("finished_at") or manifest.get("created_at") or "")
        groups.setdefault(str((manifest.get("project") or {}).get("local")), []).append((stamp, directory))
    target = str(Path(project).expanduser().resolve()) if project else None
    removed, kept = [], []
    for name, rows in sorted(groups.items()):
        if target is not None and name != target:
            continue
        rows.sort(key=lambda row: (row[0], row[1].name), reverse=True)
        kept += [directory.name for _stamp, directory in rows[:keep]]
        for _stamp, directory in rows[keep:]:
            if served and directory.name.startswith(served.lower()):
                kept.append(directory.name)     # being served (ETCH_SNAPSHOT): never pruned
                continue
            _remove(directory)
            removed.append(directory.name)
    if target is None:
        for directory in unreadable:
            if served and directory.name.startswith(served.lower()):
                continue
            _remove(directory)
            removed.append(directory.name)
    return {"removed": removed, "kept": kept, "swept": swept, "keep": keep, "project": target}


# --------------------------------------------------------------------------- read (no host)

def _read_manifest(directory: Path) -> dict[str, Any] | None:
    try:
        value = json.loads((directory / "manifest.json").read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return None
    return value if isinstance(value, dict) and value.get("schema") == FORMAT else None


def resolve(settings: etch_daily.EtchSettings, handle: str) -> Path:
    """The snapshot directory of a handle or a unique prefix (hex, at least 4 characters), only under
    the snapshots root (never a path)."""
    handle = handle.strip().lower()
    if len(handle) < _HANDLE_MIN or len(handle) > _HANDLE_LEN or not set(handle) <= _HEX:
        raise SnapshotError("SNAPSHOT_NOT_FOUND", f"{handle!r} is not a snapshot handle (hex, {_HANDLE_MIN}-{_HANDLE_LEN} characters)")
    base = root(settings)
    matches = [path for path in base.iterdir() if path.name.startswith(handle) and _is_handle_name(path.name)
               and path.is_dir()] if base.is_dir() else []
    if not matches:
        raise SnapshotError("SNAPSHOT_NOT_FOUND", f"no snapshot {handle} under {base}; create one with `etch snapshot <project.PrjPcb>`")
    if len(matches) > 1:
        raise SnapshotError("SNAPSHOT_AMBIGUOUS", f"{handle} matches {', '.join(sorted(path.name for path in matches))}")
    return matches[0]


class Snapshot:
    """A published snapshot, read-only. Scope data is verified against the manifest sha256."""

    def __init__(self, directory: Path):
        self.directory = directory
        self.manifest = self._load()
        self._stale: list[str] | None = None

    def _load(self) -> dict[str, Any]:
        manifest = _read_manifest(self.directory)
        if manifest is None:
            if not self.directory.is_dir():
                raise SnapshotError("SNAPSHOT_NOT_FOUND", f"snapshot {self.directory.name} no longer exists (pruned?)")
            try:
                schema = json.loads((self.directory / "manifest.json").read_text(encoding="utf-8")).get("schema")
            except (OSError, ValueError, AttributeError):
                schema = None
            if schema in _OLD_FORMATS:
                raise SnapshotError("SNAPSHOT_FORMAT_OLD", f"snapshot {self.directory.name} is {schema}; this etch reads "
                                                           f"{FORMAT}: take it again (`etch snapshot <project>`) and "
                                                           "`etch snapshot --prune` the old one")
            raise SnapshotError("SNAPSHOT_CORRUPT", f"{self.directory} has no readable {FORMAT} manifest")
        if manifest.get("handle") != self.directory.name:
            raise SnapshotError("SNAPSHOT_CORRUPT", f"{self.directory} holds the manifest of {manifest.get('handle')!r}")
        return manifest

    @property
    def handle(self) -> str:
        return str(self.manifest["handle"])

    def record(self, name: str) -> dict[str, Any]:
        """A scope record by exact name, or ``kind:<file name>`` when exactly one document matches."""
        scopes = self.manifest.get("scopes") or {}
        if name in scopes:
            return scopes[name]
        kind, _, leaf = name.partition(":")
        candidates = [key for key in scopes if leaf and "/" not in leaf and key.partition(":")[0] == kind
                      and key.partition(":")[2].rsplit("/", 1)[-1] == leaf]
        if len(candidates) == 1:
            return scopes[candidates[0]]
        if len(candidates) > 1:
            raise SnapshotError("SNAPSHOT_SCOPE_AMBIGUOUS", f"{name!r} matches {', '.join(sorted(candidates))}")
        raise SnapshotError("SNAPSHOT_SCOPE_UNKNOWN", f"snapshot {self.handle} has no scope {name!r}; it has: "
                                                      + ", ".join(sorted(scopes)))

    def _path(self, name: str, record: dict[str, Any]) -> Path:
        sha = str(record.get("sha256") or "")
        if len(sha) != 64 or not set(sha) <= _HEX or record.get("file") != f"scopes/{sha}.json":
            raise SnapshotError("SNAPSHOT_CORRUPT", f"scope {name} of snapshot {self.handle} points at {record.get('file')!r}, "
                                                    "not its content-addressed file")
        return self.directory / "scopes" / f"{sha}.json"

    def scope(self, name: str, *, allow_partial: bool = True) -> Any:
        """The stored result of one scope. A failed scope raises SNAPSHOT_SCOPE_FAILED with its recorded error.
        A missing or mismatching file is retried once with a freshly read manifest (a concurrent publish)."""
        for attempt in (0, 1):
            record = self.record(name)
            if record.get("status") == "failed" or not record.get("file"):
                raise SnapshotError("SNAPSHOT_SCOPE_FAILED", f"scope {name} of snapshot {self.handle} failed when the "
                                                             f"snapshot was taken: {record.get('code')}: {record.get('message')}")
            if record.get("status") == "partial" and not allow_partial:
                raise SnapshotError("SNAPSHOT_SCOPE_PARTIAL", f"scope {name} of snapshot {self.handle} is partial")
            try:
                data = self._path(name, record).read_bytes()
            except FileNotFoundError:
                data = None
            if data is not None and hashlib.sha256(data).hexdigest() == record.get("sha256"):
                return json.loads(data)
            if attempt == 0:
                self.manifest = self._load()
        raise SnapshotError("SNAPSHOT_CORRUPT", f"scope {name} of snapshot {self.handle} is missing or does not match its "
                                                "manifest sha256")

    def stale_files(self) -> list[str]:
        """Files of the project's working tree that differ from the snapshot (empty when the project is
        gone or unchanged, or cannot be listed). Files whose recorded stat (``STAT_FIELDS``) matches are
        not re-hashed."""
        if self._stale is None:
            self._stale = []
            local = Path(str((self.manifest.get("project") or {}).get("local") or ""))
            if local.name and local.is_file():
                known = {str(row["path"]): row for field in ("files", "libraries")
                         for row in self.manifest.get(field) or [] if isinstance(row, dict) and row.get("path")}
                try:
                    current, _ = inventory(local, known)
                except (OSError, ValueError):
                    return self._stale
                for field in ("files", "libraries"):
                    then = {row["path"]: row["sha256"] for row in self.manifest.get(field) or [] if isinstance(row, dict)}
                    now = {row["path"]: row["sha256"] for row in current[field]}
                    self._stale += sorted(path for path in set(then) | set(now) if then.get(path) != now.get(path))
        return self._stale

    def warnings(self) -> list[str]:
        """Lines every reader prints on stderr: scopes that are not ok (failed, partial, empty), missing
        libraries, host drift, an unknown Altium build and a working tree that moved on."""
        lines = []
        manifest = self.manifest
        for name, record in sorted((manifest.get("scopes") or {}).items()):
            if record.get("status") != "ok":
                detail = f": {record.get('code')}: {record.get('message')}" if record.get("code") else ""
                lines.append(f"WARNING: snapshot {self.handle} scope {name} is {record.get('status')}{detail}")
        missing = manifest.get("missing_libraries") or []
        if missing:
            lines.append(f"WARNING: snapshot {self.handle} was taken without {len(missing)} missing project "
                         f"librar{'y' if len(missing) == 1 else 'ies'} ({', '.join(missing[:4])}); library-derived data "
                         "(models, parameters, footprints) may be incomplete")
        from .legacy_overlay import config_value
        for row in _drift(manifest):
            lines.append(f"WARNING: snapshot {self.handle} read the host's copy of {row.get('path')}, which differs from the "
                         f"local file (host {str(config_value(row, 'host_sha256', 'FIELD_KEYS'))[:12]}, local {str(row.get('local_sha256'))[:12]})")
        if manifest.get("reusable") is not True:
            lines.append(f"WARNING: snapshot {self.handle}: the host did not report its Altium build; it is never reused")
        stale = self.stale_files()
        if stale:
            project = (manifest.get("project") or {}).get("local")
            lines.append(f"WARNING: snapshot {self.handle} is older than the working tree: {len(stale)} file(s) differ "
                         f"({', '.join(stale[:4])}); `etch snapshot {project}` takes a current one")
        return lines

    def summary(self) -> dict[str, Any]:
        manifest = self.manifest
        return {"handle": self.handle, "status": manifest.get("status"), "project": manifest.get("project", {}).get("local"),
                "created_at": manifest.get("created_at"), "etch_version": manifest.get("etch_version"),
                "host": manifest.get("host"), "files": len(manifest.get("files") or []),
                "missing_libraries": manifest.get("missing_libraries") or [],
                "host_drift": _drift(manifest), "reusable": manifest.get("reusable") is True,
                "run_id": manifest.get("run_id"), "warnings": self.warnings(),
                "scopes": {name: {key: record.get(key) for key in ("status", "action", "bytes", "code", "message")
                                  if record.get(key) is not None}
                           for name, record in sorted((manifest.get("scopes") or {}).items())}}


def open_snapshot(settings: etch_daily.EtchSettings, handle: str) -> Snapshot:
    return Snapshot(resolve(settings, handle))


@dataclass(frozen=True)
class ExportRead:
    """The ``export`` scope of a snapshot plus what a reader must print: warnings, and ``empty`` (exit 1)."""
    handle: str
    document: dict[str, Any]
    warnings: list[str]
    empty: bool

    @property
    def exit_code(self) -> int:
        return EMPTY_EXIT if self.empty else 0


def read_export(settings: etch_daily.EtchSettings, handle: str, *, operand: str | None = None) -> ExportRead:
    """The stored export of ``handle`` for view/export/islands (CLI and MCP); a project operand next to
    a handle is refused (SNAPSHOT_OPERAND_CONFLICT)."""
    if operand:
        raise SnapshotError("SNAPSHOT_OPERAND_CONFLICT", f"--snapshot {handle} replaces the project operand {operand}; "
                                                         "drop one of them")
    snapshot = open_snapshot(settings, handle)
    from .etch_design import upgrade
    document = upgrade(snapshot.scope("export"))      # a snapshot stored by an earlier etch reads as current
    lines = snapshot.warnings()
    return ExportRead(snapshot.handle, document, lines, snapshot.record("export").get("status") == "empty")


def listing(settings: etch_daily.EtchSettings) -> list[dict[str, Any]]:
    base = root(settings)
    rows = []
    for directory in sorted(base.iterdir()) if base.is_dir() else []:
        manifest = _read_manifest(directory) if _is_handle_name(directory.name) else None
        if manifest is not None:
            rows.append({"handle": manifest["handle"], "status": manifest.get("status"),
                         "project": manifest.get("project", {}).get("name"), "created_at": manifest.get("created_at")})
    return rows


def summary_lines(summary: dict[str, Any]) -> list[str]:
    lines = [f"snapshot {summary['handle']} {summary['status']}{' (reused)' if summary.get('reused') else ''}: "
             f"{summary['project']} ({summary['files']} project files, taken {summary['created_at']})"]
    for name, record in summary["scopes"].items():
        detail = f" {record['code']}: {record.get('message')}" if record.get("code") else ""
        size = f" {record['bytes']} B" if record.get("bytes") is not None else ""
        lines.append(f"  {name} [{record['status']}]{size}{detail}")
    lines += [f"  {line}" for line in summary.get("warnings") or []]
    lines.append(f"read offline: etch --snapshot {summary['handle']} view parts | ETCH_SNAPSHOT={summary['handle']} etch export")
    return lines


def _drift(manifest: dict) -> list:
    """The manifest's drift list; pre-rename etch.snapshot/2 manifests carry it under the overlay's legacy field name."""
    from .legacy_overlay import config_value
    return list(config_value(manifest, "host_drift", "FIELD_KEYS") or [])
