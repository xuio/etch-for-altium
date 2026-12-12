"""One pagination shape on the native reads that page: ``limit`` (rows per page) and ``page`` (0-based) in, and a
``paging`` object out (``limit``, ``page``, ``truncated``, ``next_page``, ``hint``).

The plugin's reads page under different names (``page_size``/``page``, ``page_offset``/``page_limit``, ``max_rows``,
``max_violations``, ``limit``). The client maps the shared names onto each action's own params before the call
(:func:`to_native`) and adds ``paging`` to the result after it (:func:`annotate`), for MCP and ``etch call`` alike.
The native names stay accepted as aliases for one release; a reply that used one names the shared name in
``paging.aliases``. Reads with no native offset take ``limit`` only: the hint then asks for a narrower read."""
from __future__ import annotations

from typing import Any

from . import etch_daily

#: action -> (native limit param, native page param, native offset param); None = the action has no such param.
NATIVE: dict[str, tuple[str, str | None, str | None]] = {
    "altium.selection.get": ("page_size", "page", None),
    "library.inspect": ("page_limit", None, "page_offset"),
    "project.compile": ("page_limit", None, "page_offset"),
    "project.compile_diagnostics": ("page_limit", None, "page_offset"),
    "schematic.inspect": ("page_limit", None, "page_offset"),
    "workspace.messages": ("page_limit", None, "page_offset"),
    "pcb.copper.inspect": ("limit", None, None),
    "pcb.query": ("limit", None, None),
    "sch.query": ("limit", None, None),
    "pcb.routing.context": ("max_rows", None, None),
    "pcb.routing.quality": ("max_rows", None, None),
    "pcb.routing.paths.check": ("max_violations", None, None),
}

#: What a read with no native offset can narrow by (the refine hint).
_REFINE = {
    "pcb.copper.inspect": "layers, nets, designators or region_mm",
    "pcb.query": "a narrower expression",
    "sch.query": "a narrower expression",
    "pcb.routing.context": "nets, net_class, components or area_mm",
    "pcb.routing.quality": "nets, net_class or area_mm",
    "pcb.routing.paths.check": "fewer primitives",
}


def shared_keys(action: str) -> dict[str, str]:
    """Shared name -> the native param whose declaration (role, type) it borrows; {} for an action that does not
    page. The catalogue guard reads it so `limit` / `page` count as declared params."""
    native = NATIVE.get(action)
    if native is None:
        return {}
    limit, page, offset = native
    return {"limit": limit, **({"page": page or offset} if page or offset else {})}


def _whole(value: Any, name: str, low: int) -> int:
    if isinstance(value, bool) or not isinstance(value, int) or value < low:
        raise etch_daily.InputError("ARGUMENT_INVALID", f"{name} must be a whole number >= {low}, not {value!r}")
    return value


def to_native(action: str, params: dict[str, Any] | None) -> tuple[dict[str, Any] | None, dict[str, Any] | None]:
    """(params for the plugin, paging spec for :func:`annotate`); unchanged params and None when the action does
    not page."""
    native = NATIVE.get(action)
    if native is None or not isinstance(params, dict):
        return params, None
    limit_key, page_key, offset_key = native
    aliases = {key: "limit" for key in (limit_key,) if key != "limit" and key in params}
    aliases.update({key: "page" for key in (page_key, offset_key) if key and key != "page" and key in params})
    out = dict(params)
    if "limit" in params and limit_key != "limit" and limit_key in params:
        raise etch_daily.InputError("ARGUMENT_INVALID", f"{action}: pass limit or {limit_key}, not both")
    if "page" in params and any(key in params for key in (page_key, offset_key) if key and key != "page"):
        raise etch_daily.InputError("ARGUMENT_INVALID", f"{action}: pass page or {page_key or offset_key}, not both")
    limit = out.pop("limit", None) if limit_key != "limit" else out.get("limit")
    limit = out.get(limit_key) if limit is None else limit
    if limit is not None:
        out[limit_key] = _whole(limit, "limit", 1)
    page = out.pop("page", None) if page_key != "page" else out.get("page")
    if page is not None:
        page = _whole(page, "page", 0)
        if page_key:
            out[page_key] = page
        elif offset_key:
            if page and limit is None:
                raise etch_daily.InputError("ARGUMENT_INVALID", f"{action}: page needs limit (rows per page)")
            out[offset_key] = page * (limit or 0)
        elif page:
            raise etch_daily.InputError("ARGUMENT_INVALID", f"{action} has no next page: narrow the read with "
                                        f"{_REFINE.get(action, 'its filters')} or raise limit")
    elif offset_key and offset_key in out and limit:
        page = int(out[offset_key]) // int(limit)
    return out, {"action": action, "limit": limit, "page": page or 0, "aliases": aliases,
                 "pageable": bool(page_key or offset_key), "params": dict(params)}


def _truncated(result: dict[str, Any]) -> bool:
    """True when the native result says more rows exist than it returned."""
    if isinstance(result.get("truncated"), bool):
        return result["truncated"]
    if isinstance(result.get("page"), dict) and "next_page" in result["page"]:      # altium.selection.get
        return result["page"]["next_page"] is not None
    for item in (result, *(value for value in result.values() if isinstance(value, dict))):
        if item.get("next_offset") is not None:                                         # page_offset / page_limit
            return True
        if isinstance(item.get("rows"), list) and isinstance(item.get("total"), int) and item["total"] > len(item["rows"]):
            return True                                                                 # {columns, rows, total}
        for value in item.values():
            if isinstance(value, dict) and isinstance(value.get("rows"), list) and isinstance(value.get("total"), int) \
                    and value["total"] > len(value["rows"]):
                return True
    return False


#: Reads without a native offset whose rows sit in a board area: their next calls split ``area_mm`` into strips.
_AREA_SPLIT = {"pcb.routing.context", "pcb.routing.quality"}
#: The native default row cap when the caller gave no limit (PcbRoutingPathActions / PcbRoutingQualityActions).
_DEFAULT_LIMIT = {"pcb.routing.context": 400, "pcb.routing.quality": 400}
_MAX_STRIPS = 16


def _total(result: dict[str, Any]) -> int | None:
    """The largest ``total`` of a truncated {rows, total} table in the result (top level or one level down)."""
    totals = []
    for item in (result, *(value for value in result.values() if isinstance(value, dict))):
        for table in (item, *(value for value in item.values() if isinstance(value, dict))):
            if isinstance(table.get("rows"), list) and isinstance(table.get("total"), int) \
                    and not isinstance(table["total"], bool) and table["total"] > len(table["rows"]):
                totals.append(table["total"])
    return max(totals) if totals else None


def _area(value: Any) -> list[float] | None:
    if isinstance(value, list) and len(value) == 4 and all(isinstance(v, (int, float)) and not isinstance(v, bool)
                                                           for v in value) and value[0] < value[2] and value[1] < value[3]:
        return list(value)
    return None


def _num(value: float) -> float | int:
    value = round(value, 4)
    return int(value) if value == int(value) else value


def next_calls(spec: dict[str, Any], result: dict[str, Any], total: int) -> list[dict[str, Any]]:
    """Complete parameter sets that together return every row of a truncated read without a native page: area strips
    (ceil(total / limit), at most 16, along the longer side; objects on a strip boundary come back in both) for the
    area reads, else one call with ``limit`` = total."""
    params = dict(spec.get("params") or {})
    action = spec["action"]
    limit = spec.get("limit") or _DEFAULT_LIMIT.get(action)
    area = _area(params.get("area_mm")) or _area(result.get("obstacle_area_mm")) or _area(result.get("area_mm"))
    if action in _AREA_SPLIT and area and limit:
        count = min(_MAX_STRIPS, max(2, -(-total // int(limit))))
        left, bottom, right, top = area
        along_x = right - left >= top - bottom
        low, high = (left, right) if along_x else (bottom, top)
        step = (high - low) / count
        calls = []
        for i in range(count):
            a, b = low + i * step, (high if i == count - 1 else low + (i + 1) * step)
            strip = [a, bottom, b, top] if along_x else [left, a, right, b]
            calls.append({**params, "area_mm": [_num(v) for v in strip]})
        return calls
    native_limit = NATIVE[action][0]
    return [{**{k: v for k, v in params.items() if k not in ("limit", native_limit)}, "limit": total}]


#: PLANEAUTO1B: reads the copper check makes itself (etch_ops.read_complete, `etch copper check --board`): with no
#: limit asked, a truncated reply is read once more with limit = its reported total (up to COMPLETE_MAX rows).
#: Generic `etch call` / MCP etch_exec replies stay paged (annotate only).
COMPLETE_BY_DEFAULT = frozenset({"pcb.routing.context"})
COMPLETE_MAX = 20000


def complete(job: Any, spec: dict[str, Any] | None, params: dict[str, Any] | None, call: Any) -> Any:
    """``job`` as read, or (COMPLETE_BY_DEFAULT action, no limit asked, reply cut, total <= COMPLETE_MAX) the reply of
    ``call(params with limit = total)``, annotated with ``paging.completed`` [default limit, total]. An explicit limit
    is kept as asked (its reply stays cut and says so)."""
    if (spec is None or spec.get("action") not in COMPLETE_BY_DEFAULT or spec.get("limit") is not None
            or not isinstance(job, dict) or not isinstance(job.get("result"), dict) or not _truncated(job["result"])):
        return annotate(job, spec)
    total = _total(job["result"])
    if total is None or total > COMPLETE_MAX:
        return annotate(job, spec)
    key = NATIVE[spec["action"]][0]
    again = annotate(call({**(params or {}), key: total}), {**spec, "limit": total})
    if isinstance(again, dict) and isinstance(again.get("result"), dict) and isinstance(again["result"].get("paging"), dict):
        again["result"]["paging"]["completed"] = [_DEFAULT_LIMIT.get(spec["action"]), total]
    return again


def annotate(job: Any, spec: dict[str, Any] | None) -> Any:
    """Add ``paging`` to the job's result (a dict): the shared shape for every paged read."""
    if spec is None or not isinstance(job, dict) or not isinstance(job.get("result"), dict):
        return job
    result = job["result"]
    truncated = _truncated(result)
    page = int(spec.get("page") or 0)
    paging: dict[str, Any] = {**({"limit": spec["limit"]} if spec.get("limit") is not None else {}), "page": page, "truncated": truncated,
                              "next_page": page + 1 if truncated and spec.get("pageable") else None}
    if truncated:
        paging["hint"] = (f"more rows: call again with page={page + 1}" if spec.get("pageable") else
                          f"more rows than limit: narrow the read with {_REFINE.get(spec['action'], 'its filters')} "
                          "or raise limit")
        total = None if spec.get("pageable") else _total(result)
        if total is not None:
            paging["total"] = total
            paging["next_calls"] = next_calls(spec, result, total)
            strips = len(paging["next_calls"]) > 1
            paging["hint"] = ("more rows: run every params set in next_calls ("
                              + (f"area_mm strips; a strip boundary object comes back twice), or one call with limit={total}"
                                 if strips else f"limit={total})")
                              + f", or narrow the read with {_REFINE.get(spec['action'], 'its filters')}")
    if spec.get("aliases"):
        paging["aliases"] = {old: f"{new} (the old name works for one release)" for old, new in spec["aliases"].items()}
    return {**job, "result": {**result, "paging": paging}}


#: Multi-row reads whose rows come back columnar in the compact reply (verbose keeps the row objects): action ->
#: result keys. Chosen by measured reply bytes (CHANGELOG); the native {columns, rows} tables already are.
COLUMNAR: dict[str, tuple[str, ...]] = {
    "pcb.query": ("matches",),
    "sch.query": ("matches",),
    "altium.selection.get": ("objects",),
    "project.compile": ("violations", "messages"),
    "project.compile_diagnostics": ("violations", "messages"),
    "pcb.routing.paths.check": ("violations",),
}
#: Row keys that only a later write needs (object locators): left out of compact rows unless `fields` names them.
LOCATOR_KEYS = ("locator",)


def columnar(result: dict[str, Any], action: str, fields: list[str] | None = None) -> tuple[dict[str, Any], list[str]]:
    """(result with each COLUMNAR list of row objects as {columns, rows}, the keys converted). Columns are the row
    keys in first-seen order (a row without a key has null there); locator columns only when `fields` names them."""
    keys = [key for key in COLUMNAR.get(action, ()) if isinstance(result.get(key), list) and len(result[key]) > 1
            and all(isinstance(row, dict) for row in result[key])]
    if not keys:
        return result, []
    wanted = set(fields or ())
    out, dropped = dict(result), set()
    for key in keys:
        columns: list[str] = []
        for row in result[key]:
            columns.extend(name for name in row if name not in columns)
        dropped.update(name for name in columns if name in LOCATOR_KEYS and name not in wanted)
        columns = [name for name in columns if name not in LOCATOR_KEYS or name in wanted]
        out[key] = {"columns": columns, "rows": [[row.get(name) for name in columns] for row in result[key]]}
    if dropped:
        out["columns_omitted"] = {name: f'fields=["{name}"] (etch call --fields {name}) or verbose returns it'
                                  for name in sorted(dropped)}
    return out, keys
