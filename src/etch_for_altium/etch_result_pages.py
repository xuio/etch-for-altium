"""Pages over a spilled result: the full reply that an over-size MCP reply or `etch call` / `etch host` output left in
``<state_dir>/results/`` (``result_file.local_path``), read one bounded page at a time.

One shape for MCP (``etch_exec_read name=result``) and the CLI (``etch result``): input ``path`` + optional ``key``
(dotted path to the list, default the longest list), ``cursor`` (from the previous page) and ``limit``; output the
rows plus ``total``, ``offset`` and ``next_cursor`` (null on the last page). A cursor is bound to the file's sha256, so
a file rewritten by a newer call is refused (CURSOR_STALE) instead of paging two different results."""
from __future__ import annotations

import hashlib
import json
from pathlib import Path
from typing import Any

from . import etch_daily, etch_ops

DEFAULT_LIMIT = 50
MAX_LIMIT = 1000


def results_root() -> Path:
    """The one folder `etch result` may read (realpath): MCP confines the path param to it, not to the MCP roots."""
    return (Path(etch_daily.load_settings().state_dir) / "results").resolve()


def _lists(value: Any) -> dict[str, list]:
    """Candidate lists: top-level lists and the lists one object level down (``result.violations``)."""
    if isinstance(value, list):
        return {"": value}
    found: dict[str, list] = {}
    for key, item in (value.items() if isinstance(value, dict) else ()):
        if isinstance(item, list):
            found[key] = item
        elif isinstance(item, dict):
            found.update({f"{key}.{sub}": rows for sub, rows in item.items() if isinstance(rows, list)})
    return found


def _select(value: Any, key: str | None) -> tuple[str, list]:
    if key:
        item = value
        for part in key.split("."):
            item = item.get(part) if isinstance(item, dict) else None
        if not isinstance(item, list):
            raise etch_daily.InputError("RESULT_KEY_INVALID", f"{key} is not a list in the result")
        return key, item
    lists = _lists(value)
    if not lists:
        raise etch_daily.InputError("RESULT_KEY_INVALID", "the result has no list to page; read the file directly")
    return max(lists.items(), key=lambda pair: len(pair[1]))


def page(path: str | Path, *, key: str | None = None, cursor: str | None = None, limit: int | None = None) -> dict:
    """One page of rows of a spilled result file under ``<state_dir>/results/``."""
    if limit is None:
        limit = DEFAULT_LIMIT
    elif isinstance(limit, bool) or not isinstance(limit, int):
        raise etch_daily.InputError("ARGUMENT_INVALID", f"limit must be a whole number 1..{MAX_LIMIT}, not {limit!r}")
    if not 1 <= limit <= MAX_LIMIT:
        raise etch_daily.InputError("ARGUMENT_INVALID", f"limit must be 1..{MAX_LIMIT}")
    root = results_root()
    local = Path(path).expanduser().resolve()
    if not local.is_relative_to(root):
        raise etch_daily.InputError("PATH_NOT_ALLOWED", f"only result files under {root} can be paged")
    if not local.is_file():
        raise etch_daily.InputError("PATH_NOT_FOUND", f"result file not found: {local}")
    data = local.read_bytes()
    sha = hashlib.sha256(data).hexdigest()
    offset = 0
    if cursor:
        mark, _, number = str(cursor).partition(":")
        if not number.isdigit():
            raise etch_daily.InputError("CURSOR_INVALID", f"cursor {cursor!r} is not from a result page")
        if mark != sha[:12]:
            raise etch_daily.InputError("CURSOR_STALE", "the result file changed since this cursor; start again without cursor")
        offset = int(number)
    name, rows = _select(json.loads(data), key)
    # A page always fits inline: stop early when the rows reach half the reply cap (the first row always goes).
    budget, used, out = etch_ops.reply_inline_max_bytes() // 2, 0, []
    for row in rows[offset:offset + limit]:
        size = len(json.dumps(row, separators=(",", ":"), default=str, ensure_ascii=False).encode("utf-8"))
        if out and used + size > budget:
            break
        out.append(row)
        used += size
    end = offset + len(out)
    return {"result_file": str(local), "sha256": sha, "key": name, "total": len(rows), "offset": offset,
            "count": len(out), "rows": out, "next_cursor": f"{sha[:12]}:{end}" if end < len(rows) else None}
