"""``etch diff --review DIR``: one self-contained review artifact for two revisions of a board.

``etch diff`` already owns the semantic diff of two revisions (parts added/removed/changed/moved, nets, BOM,
board sections, classes); this module adds what a reviewer needs next to it, read-only on both sides:

* the copper route delta (``pcb.routing.topology.inspect``, keyed on Altium's geometry ``stable_id``): tracks,
  arcs and vias added or removed, and the nets they belong to;
* the DRC delta: Altium's batch DRC (``pcb.drc``) on both boards, violations new in the newer revision and
  violations it resolved;
* Altium renders of both boards (2D, the Bottom Layer as Altium draws it in single-layer mode, and a 3D
  isometric view) in Altium's current view colours. The 2D renders focus the changed objects with Altium's own
  highlight (``render.document`` ``highlight`` mode ``dim``: the changed parts and nets drawn normally, everything
  else dimmed by Altium); 3D renders are not highlighted (render.document does not prove a 3D highlight).

The directory then holds ``review.html`` (no external assets: the PNGs next to it, inline CSS), ``review.json``
(the machine-readable summary) and at most :data:`MAX_IMAGES` PNGs with fixed names (``before-2d.png``, ...).
No host paths, local paths, job ids or timestamps are written, so two runs over the same files differ only where
Altium's renders differ.
"""
from __future__ import annotations

import hashlib
import html
import json
import ntpath
import re
import tempfile
from collections import Counter
from pathlib import Path
from typing import Any, Callable

SCHEMA = "org.etch.review-artifact"
VERSION = "1.0.0"
SIDES = ("before", "after")
#: The renders per side, in order: (kind, label). 2 sides x 3 = MAX_IMAGES.
KINDS = (("2d", "2D (Altium highlight on the changed objects)"), ("bottom", "Bottom Layer (single-layer mode)"),
         ("3d", "3D isometric"))
MAX_IMAGES = len(SIDES) * len(KINDS)
#: Longest edge of a PNG in the artifact (the renders are taken at this size; larger inputs are scaled down).
DEFAULT_SIZE = (1200, 800)
#: Rows per list in review.html (review.json carries the complete lists up to MAX_ROWS).
HTML_ROWS = 40
MAX_ROWS = 500
#: Designators + nets named in one highlight expression; the rest is listed in focus.not_highlighted.
MAX_FOCUS_TERMS = 60

_PATH_KEYS = frozenset({"host_path", "path", "output_directory", "report", "report_path", "baseline_path",
                        "restored_path", "artifact_path", "project", "project_path", "directory", "local_path"})
_ABSOLUTE = re.compile(r"^(?:[A-Za-z]:[\\/]|\\\\|/)")


# ----------------------------------------------------------------------------- pure helpers

def redact(value: Any) -> Any:
    """``value`` without host or local paths: path-valued keys keep only the file name, and any other string that is
    an absolute Windows/UNC/POSIX path is reduced to its last segment."""
    if isinstance(value, dict):
        return {key: (_basename(item) if key in _PATH_KEYS and isinstance(item, str) else redact(item))
                for key, item in value.items()}
    if isinstance(value, list):
        return [redact(item) for item in value]
    if isinstance(value, str) and _ABSOLUTE.match(value):
        return _basename(value)
    return value


def _basename(path: str) -> str:
    return re.split(r"[\\/]", path.rstrip("\\/"))[-1] if path else path


def _mm(value: Any) -> Any:
    """Nanometre integers -> mm (4 decimals); lists and dicts recursively; ``*_nm`` keys renamed ``*_mm``."""
    if isinstance(value, dict):
        return {(key[:-3] + "_mm" if key.endswith("_nm") else key): (_mm(item) if key.endswith("_nm") else item)
                for key, item in value.items()}
    if isinstance(value, list):
        return [_mm(item) for item in value]
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        return round(value / 1_000_000, 4)
    return value


def _route_key(record: dict) -> str:
    stable = record.get("stable_id")
    if stable:
        return str(stable)
    return json.dumps([record.get("family"), record.get("layer"), record.get("net_name"), record.get("geometry")],
                      sort_keys=True)


def _route_row(record: dict) -> dict:
    row = {"family": record.get("family"), "layer": record.get("layer"), "net": record.get("net_name"),
           "geometry": _mm(record.get("geometry") or {})}
    return {key: value for key, value in row.items() if value not in (None, "", {})}


def _route_sort(row: dict) -> tuple:
    return (str(row.get("net") or ""), str(row.get("family") or ""), str(row.get("layer") or ""),
            json.dumps(row.get("geometry"), sort_keys=True))


def route_delta(before: list[dict], after: list[dict]) -> dict:
    """Copper tracks/arcs/vias added and removed between two ``pcb.routing.topology.inspect`` route lists."""
    old = Counter(_route_key(record) for record in before)
    new = Counter(_route_key(record) for record in after)
    added_keys, removed_keys = new - old, old - new

    def take(records: list[dict], keys: Counter) -> list[dict]:
        keys = Counter(keys)
        rows = []
        for record in records:
            key = _route_key(record)
            if keys[key] > 0:
                keys[key] -= 1
                rows.append(_route_row(record))
        return sorted(rows, key=_route_sort)

    added, removed = take(after, added_keys), take(before, removed_keys)
    return {"before_count": len(before), "after_count": len(after),
            "added_count": len(added), "removed_count": len(removed),
            "added": added[:MAX_ROWS], "removed": removed[:MAX_ROWS],
            "nets_added_on": sorted({row["net"] for row in added if row.get("net")}),
            "nets_removed_from": sorted({row["net"] for row in removed if row.get("net")})}


def _drc_signature(row: dict) -> str:
    """A DRC violation by rule and the objects it names (kind, designator, net); not by message or position, so a
    violation that only moves with its parts stays the same violation."""
    objects = sorted(json.dumps({key: item.get(key) for key in ("kind", "designator", "net")}, sort_keys=True)
                     for item in row.get("objects") or [])
    return json.dumps([row.get("rule"), objects])


def drc_delta(before: list[dict] | None, after: list[dict] | None, *, errors: dict | None = None) -> dict:
    """Violations new in ``after`` (``added``) and gone from ``before`` (``resolved``), as ``etch check --drc`` rows."""
    if before is None or after is None:
        return {"available": False, "errors": errors or {}}
    old = Counter(_drc_signature(row) for row in before)
    new = Counter(_drc_signature(row) for row in after)

    def pick(rows: list[dict], keys: Counter) -> list[dict]:
        keys, picked = Counter(keys), []
        for row in rows:
            key = _drc_signature(row)
            if keys[key] > 0:
                keys[key] -= 1
                picked.append(row)
        return sorted(picked, key=lambda row: (str(row.get("rule")), _drc_signature(row)))

    added, resolved = pick(after, new - old), pick(before, old - new)
    return {"available": True, "before_count": len(before), "after_count": len(after),
            "added_count": len(added), "resolved_count": len(resolved),
            "added": added[:MAX_ROWS], "resolved": resolved[:MAX_ROWS]}


def _quotable(name: Any) -> bool:
    return isinstance(name, str) and bool(name) and "'" not in name


def focus(changes: dict, routes: dict, side: str) -> dict:
    """What to highlight on one side: the parts and nets that changed, as an Altium query expression.

    before: parts removed, moved or changed and nets removed, re-pinned or with removed copper; after: parts added,
    moved or changed and nets added, re-pinned or with added copper. Names Altium's query language cannot quote
    (a ``'``) and terms beyond :data:`MAX_FOCUS_TERMS` are listed in ``not_highlighted``."""
    moved = [row["designator"] for row in changes.get("components_moved") or []]
    changed = [row["designator"] for row in changes.get("components_changed") or []]
    re_pinned = [row["net"] for row in changes.get("nets_changed") or []]
    if side == "before":
        parts = list(changes.get("components_removed") or []) + moved + changed
        nets = list(changes.get("nets_removed") or {}) + re_pinned + list(routes.get("nets_removed_from") or [])
    else:
        parts = list(changes.get("components_added") or []) + moved + changed
        nets = list(changes.get("nets_added") or {}) + re_pinned + list(routes.get("nets_added_on") or [])
    parts = list(dict.fromkeys(parts))
    nets = list(dict.fromkeys(nets))
    terms, skipped = [], []
    for kind, names in (("InComponent", parts), ("InNet", nets)):
        for name in names:
            if _quotable(name) and len(terms) < MAX_FOCUS_TERMS:
                terms.append(f"{kind}('{name}')")
            else:
                skipped.append(name)
    return {"components": parts, "nets": nets, "expression": " Or ".join(terms) or None,
            "not_highlighted": skipped}


def semantic_summary(changes: dict) -> dict:
    """The ``etch diff`` result, compact: counts plus the lists (bounded), without revision paths."""
    keys = ("components_added", "components_removed", "components_changed", "components_moved", "nets_changed",
            "bom_changed", "board_changed")
    summary: dict[str, Any] = {"schema": changes.get("schema"), "version": changes.get("version"),
                               "identical": bool(changes.get("identical"))}
    counts = {key: len(changes.get(key) or []) for key in keys}
    counts["nets_added"] = len(changes.get("nets_added") or {})
    counts["nets_removed"] = len(changes.get("nets_removed") or {})
    summary["counts"] = dict(sorted(counts.items()))
    for key in keys:
        summary[key] = (changes.get(key) or [])[:MAX_ROWS]
    summary["components_moved"] = [{"designator": row.get("designator"), "distance_mm": row.get("distance_mm"),
                                    "before": _placement(row.get("before")), "after": _placement(row.get("after"))}
                                   for row in summary["components_moved"]]
    summary["nets_added"] = sorted(changes.get("nets_added") or {})
    summary["nets_removed"] = sorted(changes.get("nets_removed") or {})
    for key in ("classes_changed", "project_parameters_changed", "board_origin_changed", "partial", "note"):
        if changes.get(key):
            summary[key] = changes[key]
    return redact(summary)


def _placement(value: Any) -> Any:
    if not isinstance(value, dict):
        return value
    return {key: value.get(key) for key in ("x_mm", "y_mm", "rotation_deg", "side") if key in value}


# ----------------------------------------------------------------------------- the artifact files

def _png(source: Path, target: Path, max_edge: int) -> dict:
    """Copy one render into the artifact as an optimised PNG (lossless: Altium's colours stay exact), scaled down
    only when its long edge is over ``max_edge``; no metadata, so equal pixels give equal bytes."""
    from PIL import Image
    with Image.open(source) as image:
        image = image.convert("RGB")
        if max(image.size) > max_edge:
            scale = max_edge / max(image.size)
            image = image.resize((max(1, round(image.width * scale)), max(1, round(image.height * scale))),
                                 Image.Resampling.LANCZOS)
        image.save(target, format="PNG", optimize=True)
        width, height = image.size
    return {"width": width, "height": height, "bytes": target.stat().st_size,
            "sha256": hashlib.sha256(target.read_bytes()).hexdigest()}


def _table(headers: list[str], rows: list[list[Any]], total: int | None = None) -> str:
    if not rows:
        return "<p class=none>none</p>"
    head = "".join(f"<th>{html.escape(item)}</th>" for item in headers)
    body = "".join("<tr>" + "".join(f"<td>{html.escape(_cell(item))}</td>" for item in row) + "</tr>"
                   for row in rows[:HTML_ROWS])
    more = (f"<p class=more>{(total or len(rows)) - HTML_ROWS} more in review.json</p>"
            if (total or len(rows)) > HTML_ROWS else "")
    return f"<table><tr>{head}</tr>{body}</table>{more}"


def _cell(value: Any) -> str:
    if value is None:
        return ""
    if isinstance(value, (dict, list)):
        return json.dumps(value, sort_keys=True)
    return str(value)


def _where(placement: Any) -> str:
    if not isinstance(placement, dict):
        return ""
    return (f"{placement.get('x_mm')}, {placement.get('y_mm')} mm, {placement.get('rotation_deg')} deg, "
            f"{placement.get('side')}")


def render_html(document: dict) -> str:
    """review.html for a review.json document: inline CSS, the PNGs by relative file name, nothing external."""
    semantic, routing, drc = document["semantic"], document["routing"], document["drc"]
    labels = document["revisions"]
    title = f"Review: {labels['before']} -> {labels['after']}"
    counts = semantic.get("counts") or {}
    parts = [f"<h1>{html.escape(title)}</h1>",
             f"<p>Board: {html.escape(str(document['board']['before']))} -> {html.escape(str(document['board']['after']))}. "
             f"Renders: Altium, current view colours. Schema {SCHEMA} {VERSION}.</p>",
             "<h2>Summary</h2>",
             _table(["section", "count"], [[key, value] for key, value in counts.items()]
                    + [["routes added", routing.get("added_count")], ["routes removed", routing.get("removed_count")],
                       ["DRC violations added", drc.get("added_count") if drc.get("available") else "unavailable"],
                       ["DRC violations resolved", drc.get("resolved_count") if drc.get("available") else "unavailable"]])]
    if semantic.get("identical") and not routing.get("added_count") and not routing.get("removed_count"):
        parts.append("<p><b>No design change found.</b></p>")
    parts += ["<h2>Parts</h2>",
              _table(["moved", "distance mm", "before", "after"],
                     [[row["designator"], row.get("distance_mm"), _where(row.get("before")), _where(row.get("after"))]
                      for row in semantic.get("components_moved") or []]),
              _table(["added"], [[name] for name in semantic.get("components_added") or []]),
              _table(["removed"], [[name] for name in semantic.get("components_removed") or []]),
              _table(["changed", "fields"], [[row.get("designator"), sorted((row.get("changes") or {}))]
                                             for row in semantic.get("components_changed") or []]),
              "<h2>Nets</h2>",
              _table(["net", "pins added", "pins removed"], [[row.get("net"), row.get("pins_added"), row.get("pins_removed")]
                                                            for row in semantic.get("nets_changed") or []]),
              _table(["net added"], [[name] for name in semantic.get("nets_added") or []]),
              _table(["net removed"], [[name] for name in semantic.get("nets_removed") or []]),
              "<h2>Board, rules and classes</h2>",
              _table(["board section changed"], [[name] for name in semantic.get("board_changed") or []]),
              f"<p>Classes changed: {'yes' if semantic.get('classes_changed') else 'no'}.</p>",
              "<h2>Copper routes</h2>",
              _table(["added", "net", "layer", "geometry"],
                     [[row.get("family"), row.get("net"), row.get("layer"), row.get("geometry")]
                      for row in routing.get("added") or []], routing.get("added_count")),
              _table(["removed", "net", "layer", "geometry"],
                     [[row.get("family"), row.get("net"), row.get("layer"), row.get("geometry")]
                      for row in routing.get("removed") or []], routing.get("removed_count")),
              "<h2>DRC (Altium batch DRC)</h2>"]
    if drc.get("available"):
        parts += [f"<p>{drc['before_count']} violation(s) before, {drc['after_count']} after.</p>",
                  _table(["new violation", "objects", "message"],
                         [[row.get("rule"), row.get("objects"), row.get("message")] for row in drc.get("added") or []],
                         drc.get("added_count")),
                  _table(["resolved violation", "objects", "message"],
                         [[row.get("rule"), row.get("objects"), row.get("message")] for row in drc.get("resolved") or []],
                         drc.get("resolved_count"))]
    else:
        parts.append(f"<p>DRC delta unavailable: {html.escape(_cell(drc.get('errors')))}</p>")
    parts.append("<h2>Renders</h2>")
    for side in SIDES:
        info = document["focus"][side]
        highlighted = info.get("highlighted")
        parts.append(f"<h3>{side} ({html.escape(str(labels[side]))})</h3><p>Focus: "
                     + (html.escape(info["expression"]) + f" ({info.get('match_count')} object(s))" if highlighted
                        else "none (plain render)") + "</p><div class=row>")
        for image in [item for item in document["images"] if item["side"] == side]:
            parts.append(f"<figure><img src=\"{html.escape(image['file'])}\" width={image['width']} "
                         f"height={image['height']} alt=\"{html.escape(image['label'])}\">"
                         f"<figcaption>{html.escape(image['label'])}</figcaption></figure>")
        parts.append("</div>")
    if document.get("notes"):
        parts.append("<h2>Notes</h2><ul>" + "".join(f"<li>{html.escape(note)}</li>" for note in document["notes"]) + "</ul>")
    style = ("body{font:14px/1.4 sans-serif;margin:24px;color:#222}table{border-collapse:collapse;margin:6px 0}"
             "td,th{border:1px solid #ccc;padding:2px 8px;text-align:left;vertical-align:top}th{background:#eee}"
             ".row{display:flex;flex-wrap:wrap;gap:12px}figure{margin:0}img{max-width:560px;height:auto;"
             "border:1px solid #999}.none,.more{color:#777;margin:2px 0}")
    return ("<!DOCTYPE html>\n<html lang=en><head><meta charset=utf-8>"
            f"<title>{html.escape(title)}</title><style>{style}</style></head><body>\n"
            + "\n".join(parts) + "\n</body></html>\n")


def write_artifact(out: Path, document: dict) -> dict:
    """review.json + review.html into ``out`` (the PNGs are already there). Returns the files written."""
    out.mkdir(parents=True, exist_ok=True)
    document = redact(document)
    (out / "review.json").write_text(json.dumps(document, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    (out / "review.html").write_text(render_html(document), encoding="utf-8")
    return {"directory": str(out), "files": ["review.html", "review.json", *[item["file"] for item in document["images"]]]}


# ----------------------------------------------------------------------------- host side (read-only)

def _result(value: Any) -> dict:
    return value.get("result", value) if isinstance(value, dict) else {}


def _error_code(exc: Exception) -> str:
    payload = getattr(exc, "payload", None)
    if isinstance(payload, dict):
        error = payload.get("error", payload)
        if isinstance(error, dict) and error.get("code"):
            return str(error["code"])
    return type(exc).__name__


def _board(bridge: Any, stager: Any, project: str, log: Callable[[str], None]) -> tuple[str, str, list[str]]:
    """(PcbDoc host path, host scratch folder for this review, other PcbDocs not reviewed) of one revision."""
    from . import etch_render_doc
    resolved = etch_render_doc.resolve(bridge, stager, project, all_sheets=False, log=log)
    boards = [path for path in resolved["documents"] if path.lower().endswith(".pcbdoc")]
    if not boards:
        raise ValueError(f"{_basename(project)} declares no PcbDoc to review")
    return boards[0], ntpath.join(resolved["host_output_root"], "review"), [ntpath.basename(path) for path in boards[1:]]


def _drc_rows(bridge: Any, board: str, report: str) -> list[dict]:
    from .etch_ops import _drc_row
    result = _result(bridge.call("pcb.drc", {"path": board, "report_path": report}))
    return [_drc_row(item) for item in result.get("violations") or [] if isinstance(item, dict)]


def _captures(job: dict) -> list[dict]:
    return [item for item in _result(job).get("captures") or [] if isinstance(item, dict) and item.get("path")]


def _render_side(bridge: Any, board: str, host_root: str, expression: str | None, size: tuple[int, int],
                 log: Callable[[str], None]) -> tuple[dict[str, dict], dict]:
    """{kind: capture} for one board and the highlight facts. The 2D job highlights ``expression`` with Altium's
    own dim highlight and adds the Bottom Layer as a single-layer capture of the same highlight state; a query that
    matches nothing on this side renders plain."""
    from .managed_bridge import ManagedBridgeError
    width, height = size
    base = {"path": board, "width": width, "height": height, "force": True}
    facts: dict[str, Any] = {"highlighted": False}
    job = None
    if expression:
        try:
            job = bridge.call_job("render.document", dict(base, output_directory=host_root + "\\2d-focus",
                                                          layers=["Bottom Layer"],
                                                          highlight={"mode": "dim", "expression": expression}))
        except ManagedBridgeError as exc:
            if _error_code(exc) != "HIGHLIGHT_QUERY_EMPTY":
                raise
            log(f"review: the focus matches nothing on {ntpath.basename(board)}; plain render")
            facts["query_empty"] = True
    if job is not None:
        block = next((item["highlight"] for item in _captures(job) if item.get("highlight")), {})
        facts.update(highlighted=True, match_count=block.get("match_count"),
                     cleanup_proven=bool(block.get("cleanup_proven")), mode="dim")
    else:
        job = bridge.call_job("render.document", dict(base, output_directory=host_root + "\\2d",
                                                      views=["2d"], layers=["Bottom Layer"]))
    found: dict[str, dict] = {}
    for capture in _captures(job):
        name = ntpath.basename(capture["path"]).lower()
        if "net-composite" in name:
            continue
        kind = "bottom" if capture.get("layer") else "2d" if (capture.get("view") in (None, "2d")) else None
        if kind and kind not in found:
            found[kind] = capture
    three = bridge.call_job("render.document", dict(base, output_directory=host_root + "\\3d", views=["isometric"]))
    if (captures := _captures(three)):
        found["3d"] = captures[0]
    return found, facts


def build(bridge: Any, stager: Any, *, before: str, after: str, labels: dict, changes: dict, out: Path,
          size: tuple[int, int] = DEFAULT_SIZE, log: Callable[[str], None] = lambda _line: None) -> dict:
    """Write the review artifact for ``before`` -> ``after`` (two projects, local or on the host) into ``out``.

    Read-only on both boards: routing inspect, batch DRC (bytes proven unchanged by pcb.drc) and renders (the
    highlight is restored and proven by render.document); every host file lands in the etch render scratch area."""
    out = Path(out).expanduser().resolve()
    out.mkdir(parents=True, exist_ok=True)
    for name in ["review.html", "review.json", *[f"{side}-{kind}.png" for side in SIDES for kind, _ in KINDS]]:
        (out / name).unlink(missing_ok=True)          # a rerun never leaves a stale image behind
    boards, routes, drc, drc_errors, notes = {}, {}, {}, {}, []
    for side, project in (("before", before), ("after", after)):
        board, host_root, others = _board(bridge, stager, project, log)
        boards[side] = (board, ntpath.join(host_root, side))
        if others:
            notes.append(f"{side}: only {ntpath.basename(board)} is reviewed; also in the project: {', '.join(others)}")
        routes[side] = _result(bridge.call("pcb.routing.topology.inspect", {"path": board, "copper_only": True})).get("routes") or []
        try:
            drc[side] = _drc_rows(bridge, board, ntpath.join(host_root, side, "drc.html"))
        except Exception as exc:          # the review still shows what it could read; the DRC section says why not
            drc_errors[side] = _error_code(exc)
            log(f"review: DRC on {side} failed: {_error_code(exc)}: {exc}")
    route_changes = route_delta(routes["before"], routes["after"])
    focuses = {side: focus(changes, route_changes, side) for side in SIDES}
    images: list[dict] = []
    with tempfile.TemporaryDirectory(prefix="etch-review-") as scratch:
        for side in SIDES:
            board, host_root = boards[side]
            found, facts = _render_side(bridge, board, host_root, focuses[side]["expression"], size, log)
            focuses[side].update(facts)
            for kind, label in KINDS:
                capture = found.get(kind)
                if capture is None:
                    notes.append(f"{side}: Altium returned no {kind} capture")
                    continue
                raw = Path(scratch) / f"{side}-{kind}-raw.png"
                bridge.download_artifact(capture["path"], str(capture["sha256"]).split(":")[-1], raw)
                name = f"{side}-{kind}.png"
                facts_png = _png(raw, out / name, max(size))
                images.append({"file": name, "side": side, "kind": kind, "label": f"{side}: {label}",
                               "highlighted": kind != "3d" and bool(facts.get("highlighted")), **facts_png})
    document = {"schema": SCHEMA, "version": VERSION, "revisions": dict(labels),
                "board": {side: ntpath.basename(boards[side][0]) for side in SIDES},
                "semantic": semantic_summary(changes), "routing": route_changes,
                "drc": drc_delta(drc.get("before"), drc.get("after"), errors=drc_errors),
                "focus": focuses, "images": images,
                "notes": notes + ["3D renders are not highlighted (render.document proves its highlight in 2D only)."]}
    written = write_artifact(out, document)
    log(f"review: {len(images)} image(s) -> {out}")
    return {**written, "images": len(images), "drc_available": document["drc"]["available"]}
