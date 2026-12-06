"""Long warnings once per session, then a short code (token cost of repeated offline reads).

A snapshot read or a spatial query repeats the same long warning on every call (missing libraries ~400 chars, the
approximately-modelled pad list ~500). :func:`compact` prints a long warning in full the first time per *scope* (a
snapshot handle, a geometry SHA-256) *within a session*, and afterwards as one short line with a code; ``etch
describe-warning CODE`` (MCP: ``etch_describe_warning``) prints the full text again, ``--verbose`` always prints it.

Sessions: an MCP server keeps its own in-memory :class:`Session` (a new process starts clean); the CLI keeps an
on-disk state under ``<etch state>/warnings/`` whose entries expire after :data:`CLI_SESSION_S` (8 h), so a fresh
session sees the full text again. The code is ``FAMILY-<6 hex of the full text>``; the full texts are kept on disk
for ``describe-warning``. A broken or unwritable state only means the full text is printed again, never that a
warning is dropped.
"""
from __future__ import annotations

import hashlib
import json
import re
import time
from pathlib import Path
from typing import Iterable

LONG = 160  # chars; shorter warnings are always printed as they are
CLI_SESSION_S = 8 * 3600  # a CLI "session": a code shown in full is abbreviated for this long, then shown again
_FAMILIES = (
    (re.compile(r"missing project librar"), "SNAP-LIBS"),
    (re.compile(r"older than the working tree"), "SNAP-STALE"),
    (re.compile(r"host's copy of"), "SNAP-DRIFT"),
    (re.compile(r"scope \S+ is (?:failed|partial|empty)"), "SNAP-SCOPE"),
    (re.compile(r"modelled approximately or skipped"), "GEOM-APPROX"),
    (re.compile(r"contours were simplified"), "GEOM-SIMPL"),
    (re.compile(r"partial export"), "EXPORT-PARTIAL"),
    (re.compile(r"is new for etch: run `etch upgrade check`"), "ALTIUM-NEW"),
)
_CODE = re.compile(r"^[A-Z][A-Z-]*-[0-9a-f]{6}$")


def code_for(text: str) -> str:
    family = next((name for pattern, name in _FAMILIES if pattern.search(text)), "W")
    return f"{family}-{hashlib.sha256(text.encode('utf-8')).hexdigest()[:6]}"


def _head(text: str, limit: int = 96) -> str:
    body = re.sub(r"^\s*WARNING:\s*", "", text)
    cut = min((i for i in (body.find(" ("), body.find(": [")) if 30 <= i <= limit), default=None)
    if cut is None:
        cut = body.rfind(" ", 0, limit) if len(body) > limit else len(body)
    return body[:cut].rstrip(" ,;:")


def _store(state_dir: Path | None) -> Path | None:
    return Path(state_dir) / "warnings" if state_dir else None


class Session:
    """In-memory "already shown" state (one per MCP server process) plus the full texts it has seen."""

    def __init__(self):
        self.shown: dict[str, set[str]] = {}
        self.texts: dict[str, str] = {}


def _short(prefix: str, code: str, line: str) -> str:
    return f"{prefix}[{code}]: {_head(line)} ... (shown in full before; `etch describe-warning {code}`)"


def _remember_text(store: Path | None, code: str, line: str) -> None:
    if store is None:
        return
    try:
        store.mkdir(parents=True, exist_ok=True)
        (store / f"{code}.txt").write_text(line + "\n", encoding="utf-8")
    except OSError:
        pass


def compact(lines: Iterable[str], *, scope: str | None, state_dir: Path | None, verbose: bool = False,
            prefix: str = "WARNING", session: Session | None = None, now: float | None = None) -> list[str]:
    """``lines`` with each long warning already shown for ``scope`` in this session replaced by
    ``PREFIX[CODE]: head ...``. ``session`` (MCP) keeps the state in memory; without it the CLI state on disk is
    used, with entries older than :data:`CLI_SESSION_S` treated as not shown."""
    lines = list(lines)
    store = _store(state_dir)
    if verbose or not scope or (store is None and session is None):
        return lines
    out: list[str] = []
    if session is not None:
        shown = session.shown.setdefault(scope, set())
        for line in lines:
            if len(line) <= LONG:
                out.append(line)
                continue
            code = code_for(line)
            session.texts[code] = line
            if code in shown:
                out.append(_short(prefix, code, line))
                continue
            shown.add(code)
            out.append(f"{line} [{code}]")
            _remember_text(store, code, line)
        return out
    now = time.time() if now is None else now
    try:
        seen = json.loads((store / "seen.json").read_text(encoding="utf-8"))
        if not isinstance(seen, dict):
            seen = {}
    except (OSError, ValueError):
        seen = {}
    marks = seen.get(scope) if isinstance(seen.get(scope), dict) else {}
    changed = False
    for line in lines:
        if len(line) <= LONG:
            out.append(line)
            continue
        code = code_for(line)
        stamp = marks.get(code)
        if isinstance(stamp, (int, float)) and now - stamp < CLI_SESSION_S:
            out.append(_short(prefix, code, line))
            continue
        out.append(f"{line} [{code}]")
        marks[code] = now
        changed = True
        _remember_text(store, code, line)
    if changed:
        seen = {key: value for key, value in seen.items() if isinstance(value, dict)
                and any(isinstance(t, (int, float)) and now - t < CLI_SESSION_S for t in value.values())}
        seen[scope] = marks
        try:
            tmp = store / f"seen.json.{abs(hash(scope))}.tmp"
            tmp.write_text(json.dumps(seen, sort_keys=True), encoding="utf-8")
            tmp.replace(store / "seen.json")
        except OSError:
            pass
    return out


def describe(code: str, state_dir: Path | None, session: Session | None = None) -> str | None:
    """The full text behind a code printed by :func:`compact` (None when unknown here)."""
    if session is not None and code in session.texts:
        return session.texts[code]
    store = _store(state_dir)
    if not _CODE.match(code or "") or store is None:
        return None
    try:
        return (store / f"{code}.txt").read_text(encoding="utf-8").rstrip("\n")
    except OSError:
        return None
