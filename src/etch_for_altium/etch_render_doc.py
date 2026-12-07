"""``etch render`` for design documents: a SchDoc, PcbDoc or whole PrjPcb to images on the client.

One native ``render.document`` job per document; every capture is downloaded hash-verified
into a local directory with a ``manifest.json``. A local document is staged with its project
(like ``etch check``/``etch export``); nothing local is modified and no OutJob is involved.

PcbDoc selectors map onto the native framing parameters: ``--part`` (designator bounds from
``pcb.query`` + margin, absolute) and ``--region`` (mm relative to the board origin, like the export's
placement and copper geometry; ``--region-absolute`` for absolute mm as ``etch find`` reports bounds)
become ``pcb_region_nm`` with ``pcb_region_frame`` "board" / "absolute"; ``--net`` becomes a ``net-color`` highlight (the rest dimmed).
A SchDoc target takes ``--part`` (sch.query bounds + margin, framed with Zoom_Selected) and ``--region``
(sheet mm): both become ``sch_region_mils``, a native-resolution crop with a sheet<->px ``pixel_mapping``.
"""
from __future__ import annotations

import difflib
import hashlib
import json
import ntpath
import re
from pathlib import Path, PureWindowsPath
from typing import Any, Callable

from . import etch_daily, etch_render_tiles, etch_svg_raster
from .managed_bridge import JobWaitTimeout, ManagedBridgeError

DOCUMENT_SUFFIXES = (".schdoc", ".pcbdoc", ".prjpcb")
#: The fixed single-layer names render.document canonicalises (RenderActions.CanonicalLayer); any other name is
#: passed through and resolved on the host against the board's layer stack (inner signal/plane layers by their
#: stack name, "Mid-Layer n" / "Internal Plane n", or "L<n>" = n-th copper layer from the top).
LAYER_NAMES = ("Top Layer", "Bottom Layer", "Multi-Layer", "Top Overlay", "Bottom Overlay", "Top Paste",
               "Bottom Paste", "Top Solder", "Bottom Solder", "Mechanical 9", "Mechanical 11", "Mechanical 13",
               "Mechanical 15", "Mechanical 16")
_LAYER_KEYS = {name.replace(" ", "").replace("-", "").lower(): name for name in LAYER_NAMES}
_SIZE_LIMITS = ((640, 4096), (480, 4096))
_QUERY_LIMIT = 5000
#: Host scratch folder (under host_work_root, next to the staging slots) for renders of host-path targets.
HOST_SCRATCH_DIR = "_render"


class RenderDocumentsError(ValueError):
    """One or more documents failed; the manifest (with per-document errors) was still written."""


def _suffix(path: str) -> str:
    return (PureWindowsPath(path).suffix if etch_daily.is_native_path(path) else Path(path).suffix).lower()


def _slug(text: str) -> str:
    """Case/separator-insensitive key: the host names captures 'Sensor-Board--2d.png' for 'Sensor Board'."""
    return re.sub(r"[^a-z0-9]+", "-", text.lower())


def _bridge_error_fields(exc: BaseException) -> dict:
    """The host's error code and details for a failed document (the manifest keeps the refusal's evidence, e.g. which
    window covered a canvas capture), or nothing for a client-side failure."""
    payload = getattr(exc, "payload", None)
    if not isinstance(payload, dict):
        return {}
    error = payload.get("error", payload)
    if not isinstance(error, dict):
        return {}
    fields = {"code": error.get("code"), "details": error.get("details")}
    return {key: value for key, value in fields.items() if value is not None}


def _stem(path: str) -> str:
    return PureWindowsPath(path).stem if etch_daily.is_native_path(path) else Path(path).stem


def is_document(path: str) -> bool:
    return _suffix(path) in DOCUMENT_SUFFIXES


def parse_size(text: str | None) -> tuple[int, int] | None:
    if not text:
        return None
    try:
        width, height = (int(part) for part in text.lower().split("x"))
    except ValueError:
        raise ValueError(f"--size must be WIDTHxHEIGHT (e.g. 1920x1080), got {text!r}") from None
    (wmin, wmax), (hmin, hmax) = _SIZE_LIMITS
    if not (wmin <= width <= wmax and hmin <= height <= hmax):
        raise ValueError(f"--size {text}: width must be {wmin}-{wmax} and height {hmin}-{hmax} pixels")
    return width, height


#: render.document's views (Altium's own 2D and 3D cameras); "iso" is accepted for isometric, as the host does.
VIEW_NAMES = ("2d", "top", "bottom", "front", "back", "left", "right", "isometric")
_VIEW_ALIASES = {"iso": "isometric"}


def parse_views(values: list[str] | str | None) -> list[str]:
    """``--views`` (repeatable, comma-separated) as render.document's canonical view names, in order, unique."""
    names: list[str] = []
    for raw in [values] if isinstance(values, str) else values or []:
        if not isinstance(raw, str):
            raise ValueError(f"views must be names ({', '.join(VIEW_NAMES)}), got {raw!r}")
        for item in raw.split(","):
            key = item.strip().lower()
            if not key:
                continue
            name = _VIEW_ALIASES.get(key, key)
            if name not in VIEW_NAMES:
                raise ValueError(f"unknown view {item.strip()!r}; views are {', '.join(VIEW_NAMES)}")
            if name not in names:
                names.append(name)
    return names


def document_views(views: list[str] | str | None, options: dict | None) -> list[str]:
    """The views of a document render, from ``--views`` or ``--options '{"views": [...]}'`` (one of them).

    A document render takes no other ``--options`` key: each has its own flag, and a key the render would drop is
    refused here rather than silently ignored."""
    options = options or {}
    unsupported = sorted(key for key in options if key != "views")
    if unsupported:
        raise ValueError(f"--options for a SchDoc/PcbDoc/PrjPcb render accepts only views; {', '.join(unsupported)} "
                         "has no effect on a document (use the flags: --size, --layers, --projection, --force, ...)")
    if views and options.get("views"):
        raise ValueError("pass the views once: --views or --options '{\"views\": [...]}', not both")
    return parse_views(views or options.get("views"))


def _nm(mm: float) -> int:
    return int(round(mm * 1_000_000))


def parse_region(text: str | None) -> list[int] | None:
    """``x1,y1,x2,y2`` in millimetres -> integer nanometres (the frame is the caller's: board origin, absolute, sheet)."""
    if not text:
        return None
    try:
        values = [float(part) for part in text.split(",")]
    except ValueError:
        values = []
    if len(values) != 4:
        raise ValueError(f"--region must be x1,y1,x2,y2 in mm, got {text!r}")
    x1, y1, x2, y2 = values
    if x1 == x2 or y1 == y2:
        raise ValueError(f"--region {text}: needs a non-zero width and height")
    return [_nm(min(x1, x2)), _nm(min(y1, y2)), _nm(max(x1, x2)), _nm(max(y1, y2))]


def parse_layers(values: list[str] | None) -> list[str]:
    names = []
    for raw in values or []:
        for item in raw.split(","):
            key = item.strip().replace(" ", "").replace("-", "").lower()
            if not key:
                continue
            # board-stack names are resolved natively (an unknown one fails with UNKNOWN_LAYER listing the stack)
            name = _LAYER_KEYS.get(key, item.strip())
            if name not in names:
                names.append(name)
    return names


def _close(name: str, candidates: list[str]) -> str:
    found = difflib.get_close_matches(name, candidates, n=5, cutoff=0.5) or \
        [value for value in candidates if value.lower().startswith(name[:2].lower())][:5]
    return f"; close matches: {', '.join(found)}" if found else ""


def _query(bridge: Any, document: str, expression: str, limit: int, action: str = "pcb.query") -> dict:
    result = bridge.call(action, {"path": document, "expression": expression, "limit": limit})
    return result.get("result", result)


def part_region(bridge: Any, document: str, parts: list[str], margin_mm: float, *, action: str = "pcb.query",
                expression: str = "IsComponent") -> tuple[list[int], dict]:
    """Union of the named components' bounds (pcb.query / sch.query records) plus a margin, in nm.

    A name matches a record's ``physical_designator`` first (when pcb.query carries one), then its
    ``designator`` (pcb.query reports the source designator). A name that matches more than one
    component (multi-channel rooms share a source designator) is an error listing them, never an
    arbitrary pick; ``NAME@UNIQUE_ID`` picks one of them (SchDoc multi-part symbols, multi-channel parts).
    """
    result = _query(bridge, document, expression, _QUERY_LIMIT, action)
    records = [record for record in result.get("matches") or []
               if (record.get("physical_designator") or record.get("designator"))
               and record.get("bounds_mm") and len(record["bounds_mm"]) == 4]
    by_key: dict[str, dict[str, list[dict]]] = {"physical_designator": {}, "designator": {}}
    for record in records:
        for key, index in by_key.items():
            if record.get(key):
                index.setdefault(str(record[key]).upper(), []).append(record)

    def label(record: dict) -> str:
        return str(record.get("physical_designator") or record.get("designator"))

    sch = action == "sch.query"
    source = "sch.query" if sch else "pcb.query"
    chosen, names, ids = [], [], []
    for part in parts:
        # DESIGNATOR@UNIQUE_ID picks one symbol when several share a designator (SchDoc multi-part parts U5A/U5B,
        # PcbDoc multi-channel source designators).
        name, _, wanted_id = part.partition("@")
        hits = by_key["physical_designator"].get(name.upper()) or by_key["designator"].get(name.upper())
        if hits and wanted_id:
            hits = [record for record in hits if str(record.get("unique_id")).upper() == wanted_id.upper()]
            if not hits:
                raise ValueError(f"{name!r} has no {source} record with unique_id {wanted_id!r} in {document}")
        if not hits:
            known = sorted({label(record) for record in records})
            raise ValueError(f"unknown designator {name!r} in {document}{_close(name, known)}")
        if len(hits) > 1:
            listing = "; ".join(f"{label(record)} unique_id={record.get('unique_id')} bounds_mm={record.get('bounds_mm')}"
                                for record in hits)
            why = ("symbols of a multi-part component share the designator in sch.query" if sch else
                   "a multi-channel source designator; pcb.query reports no physical designator")
            raise ValueError(f"designator {name!r} matches {len(hits)} {'symbols' if sch else 'components'} in {document} "
                             f"({why}): {listing}. Pick one with --part {name}@<unique_id> (or frame with --region)")
        chosen.append([float(value) for value in hits[0]["bounds_mm"]])
        names.append(label(hits[0]))
        ids.append(hits[0].get("unique_id"))
    labels = _designator_labels(bridge, document, ids) if sch else None
    boxes = chosen + (labels["bounds_mm"] if labels else [])
    x1 = min(box[0] for box in boxes) - margin_mm
    y1 = min(box[1] for box in boxes) - margin_mm
    x2 = max(box[2] for box in boxes) + margin_mm
    y2 = max(box[3] for box in boxes) + margin_mm
    region = [_nm(x1), _nm(y1), _nm(x2), _nm(y2)]
    info = {"parts": names, "margin_mm": margin_mm, "region_mm": [round(value, 6) for value in (x1, y1, x2, y2)]}
    if labels is not None:
        info["designator_labels"] = {key: value for key, value in labels.items() if key != "bounds_mm"}
    if action == "sch.query":
        info["unique_ids"] = ids
    return region, info


def _designator_labels(bridge: Any, document: str, ids: list) -> dict:
    """Bounds of the chosen SchDoc symbols' designator texts (sch.query ``IsDesignator``, owner = symbol UniqueId).

    sch.query ``IsPart`` bounds cover the symbol body and pins but not its designator label, so a --part crop
    clipped the label. Best effort: a failed query keeps the body-only crop and reports why.
    """
    wanted = {str(value).upper() for value in ids if value}
    try:
        result = _query(bridge, document, "IsDesignator", _QUERY_LIMIT, "sch.query")
    except Exception as error:  # noqa: BLE001 - optional enrichment; the body crop stays valid
        return {"included": 0, "reason": f"sch.query IsDesignator failed: {type(error).__name__}: {error}", "bounds_mm": []}
    boxes = [[float(value) for value in record["bounds_mm"]] for record in result.get("matches") or []
             if str((record.get("owner") or {}).get("unique_id") or "").upper() in wanted
             and record.get("bounds_mm") and len(record["bounds_mm"]) == 4]
    out: dict = {"included": len(boxes), "bounds_mm": boxes}
    if not boxes:
        out["reason"] = "no designator record owned by the chosen symbol(s)"
    return out


def _mils(nm: int) -> float:
    return round(nm / 25_400, 4)


def sch_region_params(bridge: Any, document: str, parts: list[str] | None, margin_mm: float,
                      region: list[int] | None) -> tuple[dict, dict]:
    """SchDoc --part / --region -> ``sch_region_mils`` (sheet mils, +y up).

    ``--part`` takes the sch.query (IsPart) bounds + margin and also selects the parts, so the host frames
    them with Zoom_Selected before cropping (sharper; a margin beyond the zoomed view is clamped and
    reported as ``clamped_to_canvas``). ``--region`` is sheet millimetres and crops the Zoom_All view.
    """
    if parts:
        nm, info = part_region(bridge, document, parts, margin_mm, action="sch.query", expression="IsPart")
        ids = info.get("unique_ids") or []
        params: dict[str, Any] = {"sch_region_mils": [_mils(value) for value in nm]}
        if ids and all(ids):
            params["selected_unique_ids"] = ids
        return params, {"part": {**info, "region_mils": params["sch_region_mils"]}}
    assert region is not None
    mils = [_mils(value) for value in region]
    return {"sch_region_mils": mils}, {"region_mm": [value / 1_000_000 for value in region], "region_mils": mils}


def require_net(bridge: Any, document: str, net: str) -> None:
    """Fail with close matches when no object of ``document`` is in net ``net``."""
    if "'" in net:
        raise ValueError(f"net name {net!r} contains a quote; use etch call render.document with an explicit expression")
    if int(_query(bridge, document, f"InNet('{net}')", 1).get("match_count") or 0) > 0:
        return
    pads = _query(bridge, document, "IsPad", _QUERY_LIMIT)
    nets = sorted({str(record["net"]) for record in pads.get("matches") or [] if record.get("net")})
    raise ValueError(f"unknown net {net!r} in {document}{_close(net, nets)}")


HIGHLIGHT_MODES = ("dim", "filter", "dim-thicken", "graph-thicken")
"""Altium's own highlight methods for a query focus (net-color is the --net-only default)."""


def _query_name(kind: str, flag: str, name: str) -> str:
    """``Kind('name')``: one Altium query term. Names with spaces are fine inside the quotes; Altium's query
    language has no escape for a quote inside one, so such a name is refused (use --query with your own term)."""
    name = name.strip()
    if not name:
        raise ValueError(f"{flag}: empty name")
    if "'" in name:
        raise ValueError(f"{flag} {name!r} contains a quote; Altium's query strings cannot escape it "
                         "(write the term yourself with --query)")
    return f"{kind}('{name}')"


def _names(values: list[str] | str | None, *, split: bool) -> list[str]:
    """Flag values in order, duplicates dropped; designators may be comma lists (names stay whole: a class name may
    contain a comma). An empty value stays, so _query_name refuses it."""
    raw = [values] if isinstance(values, str) else list(values or [])
    items = [part.strip() for value in raw for part in (value.split(",") if split else [value])]
    return list(dict.fromkeys(item for item in items if item or not split))


def highlight_focus(*, net: str | None = None, highlight_parts: list[str] | None = None,
                    net_classes: list[str] | None = None, component_classes: list[str] | None = None,
                    query: str | None = None, mode: str | None = None, sch: bool = False) -> dict | None:
    """The ``render.document`` ``highlight`` object for the focus flags, or None without a focus.

    ``--net`` alone keeps Altium's net-color highlight (the net in its colour, the rest dimmed). Any other focus
    (``--highlight-part`` -> ``InComponent``, ``--net-class`` -> ``InNetClass``, ``--component-class`` ->
    ``InComponentClass``, ``--query`` verbatim, ``--net`` -> ``InNet`` when combined) is one Altium query, the terms
    joined with ``Or``, shown with Altium's own highlight method ``mode`` (default dim: the matches stand out, the rest
    dimmed). A SchDoc takes ``--query`` only, in the schematic dialect, with Altium's filter highlight."""
    parts = _names(highlight_parts, split=True)
    nets_c = _names(net_classes, split=False)
    comps_c = _names(component_classes, split=False)
    query = query.strip() if isinstance(query, str) else query
    if query == "":
        raise ValueError("--query: empty expression")
    if mode is not None and mode not in HIGHLIGHT_MODES:
        raise ValueError(f"--highlight-mode must be one of {', '.join(HIGHLIGHT_MODES)}, got {mode!r}")
    if sch:
        used = [flag for flag, value in {"--net": net, "--highlight-part": parts, "--net-class": nets_c,
                                         "--component-class": comps_c}.items() if value]
        if used:
            raise ValueError(f"{', '.join(used)} apply to a PcbDoc only; a SchDoc highlight takes --query "
                             "(schematic query, e.g. \"IsPart\")")
        if mode not in (None, "filter"):
            raise ValueError("a SchDoc highlight supports only --highlight-mode filter (Altium's schematic filter)")
        return {"mode": "filter", "expression": query} if query else None
    if not (net or parts or nets_c or comps_c or query):
        if mode is not None:
            raise ValueError("--highlight-mode needs a focus: --net, --highlight-part, --net-class, --component-class "
                             "or --query")
        return None
    if net and not (parts or nets_c or comps_c or query) and mode is None:
        return {"mode": "net-color", "net_name": net}
    terms = ([_query_name("InNet", "--net", net)] if net else []) \
        + [_query_name("InComponent", "--highlight-part", name) for name in parts] \
        + [_query_name("InNetClass", "--net-class", name) for name in nets_c] \
        + [_query_name("InComponentClass", "--component-class", name) for name in comps_c]
    if query:
        terms.append(f"({query})" if terms else query)    # parenthesised: its own And/Or bind inside it
    return {"mode": mode or "dim", "expression": " Or ".join(terms)}


# ----------------------------------------------------------------------------- resolving documents

def _find_project(document: Path) -> Path | None:
    """The .PrjPcb (in the document's folder or up to 4 levels above) that declares the document."""
    for parent in list(document.parents)[:5]:
        for project in sorted(parent.glob("*.PrjPcb")):
            declared = {(parent / rel).resolve() for rel in etch_daily._project_documents(project)}
            if document in declared:
                return project
        if (parent / ".git").exists():
            break
    return None


def host_scratch_root(settings: Any, target: str) -> str:
    """``<host_work_root>\\_render\\<sha256(target path)[:12]>``: where renders of a host-path target land.

    Never next to the source: a host design folder that is not an etch staging slot or canary stays untouched.
    """
    key = hashlib.sha256(ntpath.normcase(target).encode("utf-8")).hexdigest()[:12]
    return ntpath.join(str(settings.host_work_root).rstrip("\\/"), HOST_SCRATCH_DIR, key)


def staged_output_root(settings: Any, slot_directory: str, target: str) -> str:
    """Host folder for renders of a staged target: ``<slot>\\.etch-render`` inside an etch staging slot. In local mode
    the "slot" is the user's own design folder (slot_path returns the file itself), so renders go to the host
    scratch root instead and the design folder stays untouched (read-only MCP renders write nothing beside a design)."""
    if etch_daily._is_local(settings):
        return host_scratch_root(settings, target)
    return ntpath.join(slot_directory, ".etch-render")


def resolve(bridge: Any, stager: etch_daily.Stager | None, target: str, *, all_sheets: bool,
            log: Callable[[str], None], settings: Any = None) -> dict:
    """``{"kind", "label", "documents": [host paths], "host_output_root", "staged", "local_root",
    "skipped_documents"}`` for a target."""
    kind = _suffix(target)
    local_root, skipped = None, []
    if etch_daily.is_local_file(target):
        assert stager is not None
        local = Path(target).expanduser().resolve()
        project = local if kind == ".prjpcb" else _find_project(local)
        if project is not None:
            # read-only: a locally missing library is staged without and warned about (stager.log)
            staged = etch_daily.stage_project(stager, project, allow_missing_libraries=True)
            log(f"staged project {project.name} -> {staged['directory']}")
            directory = staged["directory"]
        else:
            native = etch_daily.slot_path(stager.settings, local)
            stager.push_input(local, native)
            log(f"no .PrjPcb declares {local.name}; staged the document alone -> {native}")
            directory = ntpath.dirname(native)
        local_root = (project or local).parent
        if kind == ".prjpcb":
            relative = etch_daily._project_documents(local, skipped=skipped)
            for value in skipped:
                log(f"warning: {local.name} declares {value}, outside the project folder: not staged, not rendered")
            documents = [etch_daily.slot_path(stager.settings, (local.parent / rel).resolve()) for rel in relative]
        else:
            documents = [etch_daily.slot_path(stager.settings, local)]
        staged_flag = True
    else:
        if not etch_daily.is_native_path(target):
            raise ValueError(f"{target}: not a local file and not a host path")
        directory = None
        if kind == ".prjpcb":
            from . import etch_live
            etch_live.open_project(bridge, target, compile=False)
            inspected = bridge.call("project.inspect", {})
            inspected = inspected.get("result", inspected)
            project = next((item for item in inspected.get("projects") or []
                            if str(item.get("path") or item.get("project_path") or "").lower() == target.lower()), None)
            if project is None:
                raise ValueError(f"project {target} is not loaded on the host after workspace.open_project")
            documents = [str(item.get("path")) for item in project.get("documents") or [] if item.get("path")]
        else:
            documents = [target]
        staged_flag = False
    if kind == ".prjpcb":
        sheets = [path for path in documents if _suffix(path) == ".schdoc"]
        boards = [path for path in documents if _suffix(path) == ".pcbdoc"]
        documents = (sheets if all_sheets else []) + boards
        if not documents:
            raise ValueError(f"{target} declares no {'SchDoc/' if all_sheets else ''}PcbDoc to render"
                             + ("" if all_sheets else " (add --all-sheets for the schematic sheets)"))
    # staged: <slot>\.etch-render (inside the staging slot; local mode: the scratch root); host path: the host
    # scratch root, never the design folder
    settings = settings or (stager.settings if stager is not None else None) or etch_daily.load_settings()
    output_root = staged_output_root(settings, directory, str(Path(target).expanduser().resolve())) if staged_flag \
        else host_scratch_root(settings, target)
    return {"kind": kind, "label": _stem(target), "documents": documents, "host_output_root": output_root,
            "staged": staged_flag, "local_root": local_root, "skipped_documents": skipped}


# ----------------------------------------------------------------------------- rendering

def _framed_views(views: list[str] | None) -> bool:
    """Views other than the plain single 2d capture (3D cameras, or more than one view)."""
    return bool(views) and views != ["2d"]


def _check_selectors(target: str, *, layers, parts, net, region, highlight: dict | None = None,
                     views: list[str] | None = None, violation: int | None = None) -> None:
    """Up-front selector checks, before anything is staged or rendered."""
    if _framed_views(views) and _suffix(target) == ".schdoc":
        raise ValueError(f"--views {','.join(views)}: a SchDoc renders 2d only")
    if _framed_views(views):
        framed = [flag for flag, value in {"--part": parts, "--region": region, "--violation": violation is not None,
                                           "--net/highlight focus": highlight}.items() if value]
        if framed:
            raise ValueError(f"{', '.join(framed)} frame or highlight one 2d capture; Altium's render does not apply "
                             f"them to --views {','.join(views)} (render the 3D views without them)")
    used = [flag for flag, value in {"--net": net, "--layers": layers}.items() if value]
    if used and _suffix(target) == ".schdoc":
        raise ValueError(f"{', '.join(used)} apply to a PcbDoc only; {_stem(target)} is a SchDoc "
                         "(a SchDoc renders the whole sheet, or crops it with --part/--region)")
    if parts and region:
        raise ValueError("pass either --part or --region, not both")
    if highlight and _suffix(target) == ".schdoc" and (parts or region):
        raise ValueError("a SchDoc highlight (--query) renders the whole sheet; leave out --part/--region")


def _document_params(bridge: Any, document: str, host_output: str, *, size, layers, parts, margin, net, region,
                     force: bool, sch_crop: bool = False, region_absolute: bool = False, drc: bool = False,
                     violation: int | None = None, projection: str | None = None,
                     highlight: dict | None = None, views: list[str] | None = None) -> tuple[dict, dict]:
    params: dict[str, Any] = {"path": document, "output_directory": host_output}
    if size:
        params["width"], params["height"] = size
    if force:
        params["force"] = True
    selection: dict[str, Any] = {}
    if views and _suffix(document) == ".pcbdoc":
        params["views"] = list(views)
        selection["views"] = list(views)
    if _suffix(document) == ".pcbdoc":
        if projection:
            params["projection"] = projection
        if drc or violation is not None:
            # Altium's own DRC display: the host runs the batch DRC and shows its violation markers in the capture
            params["drc"] = True
            selection["drc"] = True
        if violation is not None:
            params["pcb_region_nm"], selection["violation"] = violation_region(bridge, document, violation, margin, host_output)
            selection["region_frame"] = "absolute"
            region = parts = None
    if sch_crop and _suffix(document) == ".schdoc" and (parts or region):
        crop, selection = sch_region_params(bridge, document, parts, margin, region)
        params.update(crop)
        return params, selection
    if sch_crop and _suffix(document) == ".schdoc" and highlight:
        params["highlight"] = dict(highlight)
        return params, {"highlight": dict(highlight)}
    if _suffix(document) != ".pcbdoc":
        # a project's SchDocs (--all-sheets) render whole; the PcbDoc selectors apply to its PcbDocs only
        ignored = [flag for flag, value in {"--part": parts, "--net": net, "--region": region, "--layers": layers,
                                            "highlight": highlight and highlight.get("expression"),
                                            "--views": _framed_views(views)}.items() if value]
        if ignored:
            selection["ignored"] = ignored
        return params, selection
    if layers:
        params["layers"] = list(layers)
    if parts:
        params["pcb_region_nm"], selection["part"] = part_region(bridge, document, parts, margin)
        selection["region_frame"] = "absolute"      # pcb.query bounds are absolute (the native default frame)
    elif region:
        params["pcb_region_nm"] = list(region)
        # --region is board-origin-relative (the native side adds the origin) unless --region-absolute
        selection["region_frame"] = "absolute" if region_absolute else "board"
        if not region_absolute:
            params["pcb_region_frame"] = "board"      # sent only for "board": absolute is the native default
        selection["region_mm"] = [value / 1_000_000 for value in region]
    if net:
        require_net(bridge, document, net)
        selection["net"] = net
    if highlight:
        params["highlight"] = dict(highlight)
        if highlight.get("expression"):
            selection["highlight"] = dict(highlight)
    return params, selection


PROJECTIONS = ("orthographic", "perspective")


def _check_style(target: str, *, drc: bool, violation: int | None, projection: str | None, parts, region) -> None:
    """--drc / --violation / --projection checks, before anything is staged or rendered."""
    if projection is not None and projection not in PROJECTIONS:
        raise ValueError(f"--projection must be one of {', '.join(PROJECTIONS)}, got {projection!r}")
    if violation is not None:
        if isinstance(violation, bool) or not isinstance(violation, int) or violation < 1:
            raise ValueError(f"--violation is the 1-based row number of etch check --drc, got {violation!r}")
        if parts or region:
            raise ValueError("--violation frames the violation itself; leave out --part/--region")
    used = [flag for flag, value in {"--drc": drc, "--violation": violation is not None,
                                     "--projection": projection}.items() if value]
    if used and _suffix(target) == ".schdoc":
        raise ValueError(f"{', '.join(used)} apply to a PcbDoc only; {_stem(target)} is a SchDoc")


def violation_region(bridge: Any, document: str, number: int, margin: float,
                     host_output: str) -> tuple[list[int], dict]:
    """Absolute nm frame around DRC violation ``number`` (1-based, as etch check --drc lists them): the bounds of the
    objects Altium names in it, plus ``margin`` mm. The row comes from a native ``pcb.drc`` run."""
    from .etch_ops import _drc_row
    report = ntpath.join(host_output, f"{_stem(document)}-violations.drc.html")    # never beside the design
    result = bridge.call("pcb.drc", {"path": document, "report_path": report, "collision_check": False})
    result = result.get("result", result)
    rows = [_drc_row(item) for item in result.get("violations") or [] if isinstance(item, dict)]
    if not 1 <= number <= len(rows):
        raise ValueError(f"--violation {number}: {_stem(document)} has {len(rows)} DRC violation(s)")
    row = rows[number - 1]
    boxes = [item["bounds_mm"] for item in row.get("objects") or []
             if isinstance(item.get("bounds_mm"), list) and len(item["bounds_mm"]) == 4]
    if not boxes:
        raise ValueError(f"--violation {number} ({row.get('rule')}): Altium names no object with bounds to frame")
    box = [min(b[0] for b in boxes) - margin, min(b[1] for b in boxes) - margin,
           max(b[2] for b in boxes) + margin, max(b[3] for b in boxes) + margin]
    return [round(value * 1_000_000) for value in box], {"number": number, **row}


def _drc_summary(value: Any) -> dict | None:
    """The host's DRC block, without host paths: what Altium found and that its markers were shown and cleared."""
    if not isinstance(value, dict):
        return None
    keep = ("display", "layers", "drc_passed", "violation_count", "report", "cleared_after_capture")
    return {key: value[key] for key in keep if key in value}


def _download(bridge: Any, captures: list[dict], destination: Path, prefix: str, used: set[str],
              log: Callable[[str], None] = lambda _line: None, label: str = "") -> list[dict]:
    files, pending = [], []
    for index, capture in enumerate(captures):
        native, digest = capture.get("path"), capture.get("sha256")
        if not native or not digest:
            missing = " and ".join(key for key, value in (("path", native), ("sha256", digest)) if not value)
            log(f"warning: {label}: capture {index} ({native or capture.get('view') or 'unnamed'}) has no {missing}; "
                "not downloaded")
            continue
        digest = str(digest).split(":")[-1].lower()
        name = ntpath.basename(native)
        if prefix and not _slug(name).startswith(_slug(prefix)):
            name = f"{prefix}__{name}"
        if name.lower() in used:
            raise ValueError(f"two captures map to the same local file {name}")
        used.add(name.lower())
        target = destination / name
        pending.append((native, digest, target))
        files.append({"file": name, "host_path": native, "sha256": digest,
                      **{key: capture[key] for key in ("view", "layer", "width", "height", "camera", "render_backend", "pixel_mapping")
                         if key in capture}})          # present-as-null keeps the manifest shape stable
    etch_daily.download_all(bridge, pending)
    for entry, (_native, digest, target) in zip(files, pending):
        actual = etch_daily.sha256_file(target)       # download_artifact verifies; re-check what landed on disk
        if actual != digest:
            raise ValueError(f"{target}: sha256 {actual} != host {digest}")
    return files


def _rasterize_svgs(files: list[dict], destination: Path, used: set[str], long_edge: int,
                    log: Callable[[str], None] = lambda _line: None, label: str = "") -> list[dict]:
    """PNG beside every downloaded SVG capture (client side, etch_svg_raster); the SVG entry stays and gains
    ``raster`` plus ``mapping_check`` (the native-SVG crop's proof, lifted out of pixel_mapping)."""
    added = []
    for entry in files:
        if not entry["file"].lower().endswith(".svg"):
            continue
        mapping = entry.get("pixel_mapping") if isinstance(entry.get("pixel_mapping"), dict) else {}
        if mapping.get("mapping_check") is not None:
            entry["mapping_check"] = mapping["mapping_check"]
        name = entry["file"][:-4] + ".png"
        if name.lower() in used:
            entry["raster"] = {"backend": None, "reason": f"{name} is already a capture"}
            continue
        try:
            raster = etch_svg_raster.rasterize(destination / entry["file"], destination / name, long_edge)
        except (ValueError, OSError, UnicodeDecodeError) as exc:
            raster = {"backend": None, "reason": str(exc)}
        entry["raster"] = dict(raster, file=name if raster.get("backend") else None)
        if not raster.get("backend"):
            log(f"warning: {label}: {entry['file']} kept as SVG only, no PNG: {raster.get('reason')}")
            continue
        used.add(name.lower())
        added.append({"file": name, "rasterized_from": entry["file"], "sha256": etch_daily.sha256_file(destination / name),
                      "raster_backend": raster["backend"], "width": raster["width"], "height": raster["height"],
                      "render_backend": entry.get("render_backend")})
    return added


def _render_tiles(bridge: Any, params: dict, first: dict, full: tuple[int, int], clamp: tuple[int, int], destination: Path,
                  prefix: str, used: set[str], log: Callable[[str], None], label: str) -> dict:
    """``etch_render_tiles.render_tiled`` with this module's job call and download; tiles go to a ``.tiles``
    folder beside the stitched PNG, which takes the capture's own name."""
    import tempfile
    capture = (first.get("captures") or [{}])[0]
    name = ntpath.basename(str(capture.get("path") or "render.png"))
    stem, extension = name.rsplit(".", 1) if "." in name else (name, "png")
    name = f"{prefix}__{stem}-{full[0]}x{full[1]}.{extension}" if prefix else f"{stem}-{full[0]}x{full[1]}.{extension}"
    if name.lower() in used:
        raise ValueError(f"two captures map to the same local file {name}")
    used.add(name.lower())
    with tempfile.TemporaryDirectory(prefix="etch-tiles-") as work:
        workdir = Path(work)
        tile_used: set[str] = set()
        tiled = etch_render_tiles.render_tiled(
            lambda tile_params: bridge.call_job("render.document", tile_params),
            lambda captures, tile_prefix: _download(bridge, captures, workdir, tile_prefix, tile_used, log=log, label=label),
            params, first, full, clamp, workdir, destination / name, log=lambda line: log(f"{label}: {line}"))
    tiled["sha256"] = etch_daily.sha256_file(destination / name)
    tiled["view"], tiled["render_backend"] = "2d", "native-tiles"
    return tiled


def clamped_size(exc: Exception) -> tuple[int, int] | None:
    """N7: the largest same-aspect size the host suggests when Altium clamped the native viewport, else None."""
    payload = getattr(exc, "payload", None)
    error = (payload.get("error", payload) if isinstance(payload, dict) else None) or {}
    if not isinstance(error, dict) or error.get("code") != "PCB_TEMPORARY_VIEWPORT_SIZE_MISMATCH":
        return None
    suggested = (error.get("details") or {}).get("suggested") or {}
    width, height = suggested.get("width"), suggested.get("height")
    if not isinstance(width, int) or not isinstance(height, int) or width < 1 or height < 1:
        return None
    return width, height


def assemble_pdf(images: list[Path], target: Path) -> Path:
    from PIL import Image
    pages = []
    for path in images:
        with Image.open(path) as image:
            pages.append(image.convert("RGB"))
    if not pages:
        raise ValueError("--pdf: no PNG captures to assemble")
    target.parent.mkdir(parents=True, exist_ok=True)
    pages[0].save(target, "PDF", save_all=True, append_images=pages[1:], resolution=150.0)
    return target


def render_documents(bridge: Any, target: str, output_directory: str | None, *, size: tuple[int, int] | None = None,
                     layers: list[str] | None = None, parts: list[str] | None = None, margin: float = 3.0,
                     net: str | None = None, region: list[int] | None = None, region_absolute: bool = False,
                     all_sheets: bool = False, pdf: bool = False, force: bool = False, overwrite_host: bool = False,
                     log: Callable[[str], None] = lambda _line: None, stager: etch_daily.Stager | None = None,
                     settings: Any = None, drc: bool = False, violation: int | None = None,
                     projection: str | None = None, highlight_parts: list[str] | None = None,
                     net_classes: list[str] | None = None, component_classes: list[str] | None = None,
                     query: str | None = None, highlight_mode: str | None = None,
                     views: list[str] | None = None) -> dict:
    """Render a SchDoc/PcbDoc/PrjPcb natively and leave the images + manifest.json in a local directory.

    ``drc``: the PcbDoc capture shows Altium's own DRC display (the host runs Altium's batch DRC first; its violation
    markers, e.g. the Net Antennae marker, are drawn by Altium). ``violation`` (1-based, the order of ``etch check
    --drc`` rows) frames that violation's objects + ``margin`` and implies ``drc``. ``projection`` is Altium's own 3D
    projection for 3D views ("orthographic" default, or "perspective"). The focus flags (``net``, ``highlight_parts``,
    ``net_classes``, ``component_classes``, ``query``, ``highlight_mode``) become one Altium highlight
    (:func:`highlight_focus`). ``views`` (PcbDoc; :func:`parse_views` names) are Altium's own cameras, e.g.
    ``["isometric"]`` or ``["2d", "top", "isometric"]``; the default is the one 2d capture."""
    views = parse_views(views)
    focus = highlight_focus(net=net, highlight_parts=highlight_parts, net_classes=net_classes,
                                component_classes=component_classes, query=query, mode=highlight_mode,
                                sch=_suffix(target) == ".schdoc")
    _check_style(target, drc=drc, violation=violation, projection=projection, parts=parts, region=region)
    if all_sheets and _suffix(target) != ".prjpcb":
        raise ValueError("--all-sheets applies to a .PrjPcb")
    if region_absolute and not region:
        raise ValueError("--region-absolute needs --region")
    if output_directory and etch_daily.is_host_path(output_directory):
        raise ValueError(f"etch render writes into a directory on this machine; {output_directory} is a Windows host "
                         "path: omit it or pass a local directory")
    _check_selectors(target, layers=layers, parts=parts, net=net, region=region, highlight=focus, views=views,
                     violation=violation)
    if pdf:
        try:
            import PIL.Image  # noqa: F401  (assemble_pdf needs it; fail before anything is staged or rendered)
        except ImportError:
            raise ValueError("--pdf needs Pillow on this machine: pip install 'Pillow>=10'") from None
    if etch_daily.is_local_file(target) and stager is None:
        stager = etch_daily.Stager(bridge, etch_daily.load_settings(), overwrite_host=overwrite_host, log=log)
    resolved = resolve(bridge, stager, target, all_sheets=all_sheets, log=log, settings=settings)
    destination = Path(output_directory or Path.cwd() / "etch-render" / resolved["label"]).expanduser().resolve()
    root = resolved.get("local_root")
    if root is not None and destination.is_relative_to(Path(root).resolve()):
        log(f"warning: output directory {destination} is inside the project folder {root}; staging skips folders named "
            "'etch-render', any other name is uploaded with the project on the next stage")
    destination.mkdir(parents=True, exist_ok=True)
    multi = len(resolved["documents"]) > 1
    used: set[str] = set()
    rendered, errors = [], []
    for document in resolved["documents"]:
        stem = _stem(document)
        host_output = ntpath.join(resolved["host_output_root"], stem)
        try:
            params, selection = _document_params(bridge, document, host_output, size=size, layers=layers, parts=parts,
                                                 margin=margin, net=net, region=region, force=force,
                                                 region_absolute=region_absolute,
                                                 sch_crop=_suffix(target) == ".schdoc", drc=drc,
                                                 violation=violation, projection=projection, highlight=focus,
                                                 views=views)
            try:
                job = bridge.call_job("render.document", params)
            except ManagedBridgeError as exc:
                clamped = clamped_size(exc)
                if clamped is None or clamped == (params.get("width"), params.get("height")):
                    raise   # no smaller same-aspect size: a retry cannot help
                requested = (params.get("width"), params.get("height"))
                job = bridge.call_job("render.document", dict(params, width=clamped[0], height=clamped[1]))
                if _suffix(document) == ".pcbdoc" and not params.get("layers") and etch_render_tiles.tileable(job.get("result", {})):
                    # Larger than the host's viewport: the same camera at a larger zoom, as native tiles, stitched.
                    tiled = _render_tiles(bridge, params, job.get("result", {}), requested, clamped, destination,
                                          stem if multi else "", used, log, stem)
                    selection["size_tiled"] = {k: tiled[k] for k in ("tiles", "tile_size_max", "overlap_px_compared",
                                                                      "overlap_px_differing", "overlap_max_delta", "overlap_identical", "tile_affine_checks")}
                    job = dict(job, result=dict(job.get("result", {}), pixel_mapping=tiled["pixel_mapping"]))
                    files = [tiled]
                else:
                    log(f"warning: {stem}: Altium caps the native render viewport on this host; rendering at {clamped[0]}x{clamped[1]} "
                        f"(same aspect ratio) instead of {requested[0]}x{requested[1]}")
                    selection["size_clamped"] = {"requested": list(requested), "rendered": list(clamped)}
                    params["width"], params["height"] = clamped
                    files = None
            else:
                files = None
            result = job.get("result", {})
            captures = result.get("captures") or []
            if files is None:
                files = _download(bridge, captures, destination, stem if multi else "", used, log=log, label=stem)
            if not files:
                raise ValueError(f"render.document job {job.get('id')} returned no downloadable capture "
                                 f"({len(captures)} capture(s) without path/sha256)")
            files += _rasterize_svgs(files, destination, used, max(size) if size else etch_svg_raster.DEFAULT_LONG_EDGE,
                                     log=log, label=stem)
        except JobWaitTimeout:
            raise
        except (ValueError, ManagedBridgeError, OSError) as exc:
            log(f"{stem}: FAILED: {exc}")
            entry = {"document": document, "error": str(exc), **_bridge_error_fields(exc)}
            errors.append(entry)
            rendered.append({**entry, "files": []})
            continue
        log(f"{stem}: {len(files)} capture(s), job {job.get('id')}")
        # render.document puts the highlight block on the capture node (captures[i].highlight), not on the result.
        highlight = result.get("highlight") or next(
            (capture["highlight"] for capture in captures if capture.get("highlight")), {})
        rendered.append({"document": document, "job_id": job.get("id"), "params": params, "selection": selection,
                         "source_sha256": result.get("source_sha256"), "focus": result.get("focus"),
                         "pixel_mapping": result.get("pixel_mapping"),
                         "layers_resolved": result.get("layers_resolved"),
                         "camera": next((entry["camera"] for entry in files if entry.get("camera")), None),
                         "highlight_match_count": highlight.get("match_count") if highlight else None,
                         # as the native action reports it: matches and whether the highlight was proven cleared
                         "highlight": {"match_count": highlight.get("match_count"),
                                       "cleanup_proven": bool(highlight.get("cleanup_proven"))} if highlight else None,
                         "drc": _drc_summary(result.get("drc")),
                         "render_backends": sorted({entry["render_backend"] for entry in files if entry.get("render_backend")}),
                         "files": files})
    manifest = {"schema": "etch.render.document.manifest", "version": 1, "target": target,
                "staged": resolved["staged"], "output_directory": str(destination), "documents": rendered}
    if resolved.get("skipped_documents"):
        manifest["skipped_documents"] = resolved["skipped_documents"]
    if errors:
        manifest["errors"] = errors
    images = [destination / entry["file"] for item in rendered for entry in item["files"]
              if entry["file"].lower().endswith(".png")]
    if pdf and images:
        path = assemble_pdf(images, destination / f"{resolved['label']}.pdf")
        manifest["pdf"] = {"file": path.name, "pages": len(images), "sha256": etch_daily.sha256_file(path)}
    manifest_path = destination / "manifest.json"
    manifest_path.write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    if errors:
        detail = "; ".join(f"{_stem(item['document'])}: {item['error']}" for item in errors)
        raise RenderDocumentsError(f"{len(errors)} of {len(rendered)} document(s) failed (manifest: {manifest_path}): "
                                   f"{detail}")
    return manifest
