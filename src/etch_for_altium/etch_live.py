"""Live-editor verbs (C6): find objects with Altium's query languages, show one in the
operator's editor, read or re-check the operator's selection, open a project and keep it open.

They work on host paths of documents Altium has (or will keep) open. A path that names a file on this machine
(relative or absolute) is staged first, into the same host slot `etch eco` and `etch check` use: `open` stages the
project folder, `find` and `show` the one document (never over a host-side edit). Nothing is downloaded. Each is one
native action; the result is the action's result unchanged.
"""
from __future__ import annotations

import json
from pathlib import Path, PureWindowsPath
from typing import Any


def _suffix(path: str) -> str:
    return PureWindowsPath(path).suffix.lower()


def _host_document(bridge: Any, document: str) -> str:
    """The host path of ``document``: unchanged for a host path; a local file is staged into its host slot."""
    from . import etch_daily
    if not etch_daily.is_local_file(document):
        return document
    settings = etch_daily.load_settings()
    local = Path(document).expanduser().resolve()
    return etch_daily.Stager(bridge, settings).push_library(local, etch_daily.slot_path(settings, local)).native


def _host_project(bridge: Any, project: str, *, stage: bool) -> str:
    """The host path of ``project``; a local project is staged (``stage``) or only mapped to its slot (close)."""
    from . import etch_daily, etch_ops
    if not etch_daily.is_local_file(project):
        return project
    settings = etch_daily.load_settings()
    if not stage:
        return etch_daily.slot_path(settings, Path(project))
    return etch_ops._native_project(etch_daily.Stager(bridge, settings), project)[0]


def find(bridge: Any, document: str, expression: str, *, limit: int | None = None) -> dict:
    """pcb.query / sch.query by extension: the native query language of that editor."""
    action = {".pcbdoc": "pcb.query", ".schdoc": "sch.query"}.get(_suffix(document))
    if action is None:
        raise ValueError(f"find needs a .PcbDoc or .SchDoc host path, got {document}")
    params: dict[str, Any] = {"path": _host_document(bridge, document), "expression": expression}
    if limit is not None:
        params["limit"] = limit
    return bridge.call(action, params)


def show_target(document: str, *, net: str | None = None, designator: str | None = None, pad: str | None = None,
                pin: str | None = None, uid: str | None = None, kind: str | None = None,
                violation: dict | None = None, record: dict | None = None) -> dict:
    """Build a design.show target from the CLI/MCP shorthand (exactly one selector)."""
    pcb = _suffix(document) == ".pcbdoc"
    if not pcb and _suffix(document) != ".schdoc":
        raise ValueError(f"show needs a .PcbDoc or .SchDoc host path, got {document}")
    chosen = [name for name, value in (("net", net), ("designator", designator), ("pin", pin), ("uid", uid),
                                       ("violation", violation), ("record", record)) if value is not None]
    if len(chosen) != 1:
        raise ValueError("pass exactly one of net, designator (+pad), pin, uid, a DRC violation or an object record")
    if pad is not None and designator is None:
        raise ValueError("pad needs designator")
    if pin is not None:
        from .etch_design import split_pin
        designator, pad = split_pin(pin)
        if not designator or not pad:
            raise ValueError(f"pin must be DESIGNATOR-PIN (or DESIGNATOR.PIN), got {pin}")
    if net is not None:
        if not pcb:
            raise ValueError("net targets are PCB only")
        return {"kind": "net", "name": net}
    if violation is not None:
        if not pcb:
            raise ValueError("DRC violations are PCB only")
        return {"kind": "drc-violation", "violation": violation}
    if record is not None:
        return {"kind": "locator", "record": record} if "locator" in record else {"kind": "locator", "locator": record}
    if uid is not None:
        return {"kind": kind or ("primitive" if pcb else "schematic-component"), "unique_id": uid}
    if pad is not None:
        return {"kind": "pad" if pcb else "schematic-pin", "designator": designator, "pad": pad}
    return {"kind": "component" if pcb else "schematic-component", "designator": designator}


def show(bridge: Any, document: str, target: dict, *, keep_open: bool = False) -> dict:
    """design.show; keep_open retains a document that is not open yet (else SHOW_DOCUMENT_NOT_OPEN)."""
    document = _host_document(bridge, document)
    params: dict[str, Any] = {"document_path": document, "target": target}
    if keep_open:
        params["retain_document_path"] = document
    return bridge.call("design.show", params)


def drc_violation(path: Path, index: int) -> dict:
    """One violations[] row of a saved pcb.drc result (the job, its result or the bare result)."""
    value = json.loads(path.read_text(encoding="utf-8-sig"))
    value = value.get("result", value) if isinstance(value, dict) else value
    rows = value.get("violations") if isinstance(value, dict) else None
    if not isinstance(rows, list) or not -len(rows) <= index < len(rows):
        raise ValueError(f"{path} has no violations[{index}]")
    return rows[index]


def selection(bridge: Any, *, snapshot_id: str | None = None, page: int | None = None, page_size: int | None = None) -> dict:
    params = {key: value for key, value in (("snapshot_id", snapshot_id), ("page", page), ("page_size", page_size)) if value is not None}
    return bridge.call("altium.selection.get", params)


def validate(bridge: Any, *, snapshot_id: str | None = None, objects: list | None = None) -> dict:
    if (snapshot_id is None) == (objects is None):
        raise ValueError("validate needs exactly one of snapshot_id or objects")
    return bridge.call("altium.selection.validate", {"snapshot_id": snapshot_id} if snapshot_id else {"objects": objects})


def selection_objects(path: Path) -> list:
    """The objects[] of a saved selection/query result, or a bare list of records/locators."""
    value = json.loads(path.read_text(encoding="utf-8-sig"))
    value = value.get("result", value) if isinstance(value, dict) else value
    objects = value if isinstance(value, list) else value.get("objects") or value.get("matches")
    if not isinstance(objects, list) or not objects:
        raise ValueError(f"{path} holds no objects")
    return objects


def open_project(bridge: Any, project: str, *, compile: bool = True) -> dict:
    if _suffix(project) != ".prjpcb":
        raise ValueError(f"open needs a .PrjPcb host path, got {project}")
    return bridge.call("workspace.open_project", {"project_path": _host_project(bridge, project, stage=True),
                                                  "compile": compile})


def close_project(bridge: Any, project: str) -> dict:
    return bridge.call("workspace.close_project", {"project_path": _host_project(bridge, project, stage=False)})


def format_find(result: dict, *, limit: int = 40) -> list[str]:
    matches = result.get("matches") or []
    lines = [f"{result.get('match_count', len(matches))} match(es) for {result.get('expression')}"
             + (" (truncated)" if result.get("truncated") else "")]
    for match in matches[:limit]:
        label = match.get("designator") or (match.get("owner") or {}).get("designator") or ""
        lines.append("  " + " ".join(str(part) for part in (match.get("kind") or match.get("object_type"), label, match.get("pad") or "",
                                                            match.get("net") or "", match.get("layer") or "", match.get("unique_id") or "") if part))
    if len(matches) > limit:
        lines.append(f"  ... {len(matches) - limit} more (--json for all)")
    return lines


def format_selection(result: dict, *, limit: int = 40) -> list[str]:
    summary = result.get("summary") or {}
    lines = [f"{summary.get('total', 0)} selected in {result.get('active_document')}"
             + (f"  snapshot {result['snapshot_id']}" if result.get("snapshot_id") else "")]
    for item in (result.get("objects") or [])[:limit]:
        physical = ((item.get("mapping") or {}).get("physical") or {})
        mapped = f" -> {physical.get('status')}" + (f" {physical['footprint_unique_id']}" if physical.get("footprint_unique_id") else "") if physical else ""
        label = item.get("designator") or (item.get("owner") or {}).get("designator") or ""
        lines.append("  " + " ".join(str(part) for part in (item.get("kind"), label, item.get("pad") or "",
                                                            item.get("net") or "") if part) + mapped)
    return lines
