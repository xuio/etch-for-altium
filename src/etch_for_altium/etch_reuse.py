"""Reusable design blocks: capture a schematic sheet plus its PCB layout once, place it again elsewhere.

A reuse block is an etch-owned JSON file (``org.etch.reuse-block``), not an Altium snippet. It holds:

- ``schematic``: the block's sheet as a sheet-book child (objects, ports, title block), the sheet symbol that
  instantiates it (size, entries) and the block's slice of the book's expected netlist;
- ``pcb``: the block's components relative to an anchor component (position, rotation, side, designator text),
  and the block's own copper (tracks, arcs, vias) clipped to the block: copper that leaves the block is cut at
  the last block pad it passes, and stubs that then end in nothing are dropped.

Placing it (``plan``) is deterministic and offline apart from read-only target reads:

- every instance becomes its own child sheet (``<doc>_<INSTANCE>.SchDoc``) plus a sheet symbol on the top
  sheet with a short wire and a net label on each entry;
- block designators are remapped to the next free numbers of the target (book and board), and an instance that
  is already in the target book keeps the designators it has;
- block nets are renamed by the instance's net map (block port nets -> target nets; power nets too);
- the PCB part is a ``pcb.room.apply`` plan: component placements (anchor + 0/90/180/270 rotation) and the
  copper, each primitive owned through its address. The instance's component class is the one Altium's ECO makes for
  its child sheet (the host moves that sheet's ECO room onto the placed parts); only an instance without such a class
  gets an etch ``BLK_<instance>`` class.

``apply`` runs the existing hash-bound native writes in order (sheet book, ECO, room apply, repour) and verifies
with ``pcb.room.verify``; a second ``plan`` against the result is empty.
"""
from __future__ import annotations

import copy
import hashlib
import json
import math
import re
import time
from pathlib import Path
from typing import Any, Callable, Iterable

BLOCK_SCHEMA = "org.etch.reuse-block"
PLAN_SCHEMA = "org.etch.reuse-plan"
VERSION = "1.0.0"
ROTATIONS = (0, 90, 180, 270)
_DESIGNATOR = re.compile(r"^([A-Za-z_]+)(\d+)$")
_SNAP_NM = 254  # Altium's internal grid: 1e-7 inch = 2.54 nm; keep integer nm and let readback allow 10 nm


class ReuseError(ValueError):
    """A block or a placement request that cannot be planned; ``code`` names the reason."""

    def __init__(self, code: str, message: str, **details: Any):
        super().__init__(f"{code}: {message}")
        self.code, self.details = code, details


# --------------------------------------------------------------------------- hashing

def canonical(value: Any) -> str:
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False)


def sha256_of(value: Any) -> str:
    return "sha256:" + hashlib.sha256(canonical(value).encode("utf-8")).hexdigest()


def _seal(document: dict, field: str) -> dict:
    body = {k: v for k, v in document.items() if k != field}
    return {**body, field: sha256_of(body)}


def verify_block(block: dict) -> dict:
    if block.get("schema") != BLOCK_SCHEMA:
        raise ReuseError("REUSE_BLOCK_SCHEMA", f"not a reuse block ({block.get('schema')!r})")
    body = {k: v for k, v in block.items() if k != "block_sha256"}
    if block.get("block_sha256") != sha256_of(body):
        raise ReuseError("REUSE_BLOCK_HASH_MISMATCH", "the block file changed after capture; capture it again")
    return block


# --------------------------------------------------------------------------- geometry

def rotate(point: Iterable[float], degrees: int) -> list[int]:
    """Rotate a point (nm) about the origin by a multiple of 90 degrees, exactly."""
    x, y = (int(round(v)) for v in point)
    turn = (degrees // 90) % 4
    return [[x, y], [-y, x], [-x, -y], [y, -x]][turn]


def to_block(point: Iterable[float], anchor: list[int]) -> list[int]:
    x, y = point
    return [int(round(x)) - anchor[0], int(round(y)) - anchor[1]]


def to_target(rel: Iterable[float], at: list[int], degrees: int) -> list[int]:
    rx, ry = rotate(rel, degrees)
    return [at[0] + rx, at[1] + ry]


def _udeg(degrees: float) -> int:
    return int(round(degrees * 1_000_000)) % 360_000_000


def _near(a: Iterable[float], b: Iterable[float], tol: float = 10.0) -> bool:
    return all(abs(p - q) <= tol for p, q in zip(a, b))


def _project(point: list[int], start: list[int], end: list[int]) -> tuple[float, float]:
    """Parameter t of the point's projection on start->end and the distance from the line."""
    dx, dy = end[0] - start[0], end[1] - start[1]
    length2 = dx * dx + dy * dy
    if length2 == 0:
        return 0.0, math.dist(point, start)
    t = ((point[0] - start[0]) * dx + (point[1] - start[1]) * dy) / length2
    foot = (start[0] + t * dx, start[1] + t * dy)
    return t, math.dist(point, foot)


def _inside(point: Iterable[float], box: tuple[int, int, int, int]) -> bool:
    x, y = point
    return box[0] <= x <= box[2] and box[1] <= y <= box[3]


# --------------------------------------------------------------------------- capture

def block_region(pads: list[dict], margin_nm: int) -> tuple[int, int, int, int]:
    xs0 = [p["at_nm"][0] - p.get("size_nm", [0, 0])[0] // 2 for p in pads]
    xs1 = [p["at_nm"][0] + p.get("size_nm", [0, 0])[0] // 2 for p in pads]
    ys0 = [p["at_nm"][1] - p.get("size_nm", [0, 0])[1] // 2 for p in pads]
    ys1 = [p["at_nm"][1] + p.get("size_nm", [0, 0])[1] // 2 for p in pads]
    return min(xs0) - margin_nm, min(ys0) - margin_nm, max(xs1) + margin_nm, max(ys1) + margin_nm


def _on_pad(point: list[int], pads: list[dict], net: str) -> bool:
    for pad in pads:
        if pad.get("net") != net:
            continue
        w, h = pad.get("size_nm", [0, 0])
        half = max(w, h) / 2 if pad.get("rotated") else None
        hx, hy = (half, half) if half is not None else (w / 2, h / 2)
        if abs(point[0] - pad["at_nm"][0]) <= hx + 1 and abs(point[1] - pad["at_nm"][1]) <= hy + 1:
            return True
    return False


def clip_copper(routes: list[dict], pads: list[dict], region: tuple[int, int, int, int]) -> list[dict]:
    """The block's own copper: tracks inside the region, tracks that leave it cut at the last same-net block pad
    they pass, vias inside the region; then stubs whose free end touches nothing are dropped (repeatedly)."""
    nets = {p.get("net") for p in pads if p.get("net")}
    kept: list[dict] = []
    for route in routes:
        net = route.get("net")
        if net not in nets:
            continue
        family = route["family"]
        if family == "via":
            if _inside(route["at_nm"], region):
                kept.append(dict(route))
            continue
        if family == "arc":
            if all(_inside(p, region) for p in _arc_ends(route)):
                kept.append(dict(route))
            continue
        start, end = route["start_nm"], route["end_nm"]
        a, b = _inside(start, region), _inside(end, region)
        if a and b:
            kept.append(dict(route))
            continue
        if not (a or b):
            continue
        inner, outer = (start, end) if a else (end, start)
        best = 0.0
        for pad in pads:
            if pad.get("net") != net:
                continue
            t, dist = _project(pad["at_nm"], inner, outer)
            w, h = pad.get("size_nm", [0, 0])
            if 0 < t <= 1 and dist <= min(w, h) / 2 and _inside(pad["at_nm"], region):
                best = max(best, t)
        if best > 0:
            cut = [int(round(inner[0] + best * (outer[0] - inner[0]))), int(round(inner[1] + best * (outer[1] - inner[1])))]
            kept.append({**route, "start_nm": list(inner), "end_nm": cut})
    return _prune(kept, pads)


def _arc_ends(route: dict) -> list[list[int]]:
    cx, cy = route["center_nm"]
    r = route["radius_nm"]
    out = []
    for key in ("start_angle_udeg", "end_angle_udeg"):
        angle = math.radians(route[key] / 1_000_000)
        out.append([int(round(cx + r * math.cos(angle))), int(round(cy + r * math.sin(angle)))])
    return out


def _ends(route: dict) -> list[list[int]]:
    if route["family"] == "track":
        return [route["start_nm"], route["end_nm"]]
    if route["family"] == "arc":
        return _arc_ends(route)
    return [route["at_nm"]]


def _prune(routes: list[dict], pads: list[dict]) -> list[dict]:
    """Drop tracks/arcs with an end that touches no block pad, no other kept copper and no via; drop vias that
    no kept track reaches. Repeats until stable."""
    current = list(routes)
    while True:
        survivors = []
        for route in current:
            net = route["net"]
            others = [r for r in current if r is not route and r["net"] == net]
            if route["family"] == "via":
                if any(_near(route["at_nm"], end, 1) for r in others if r["family"] != "via" for end in _ends(r)):
                    survivors.append(route)
                continue
            loose = [end for end in _ends(route) if not (_on_pad(end, pads, net) or any(_touches(end, r) for r in others))]
            if route["family"] == "track" and len(loose) == 1:
                trimmed = _trim(route, loose[0], pads, others)
                if trimmed is not None:
                    survivors.append(trimmed)
                continue
            if not loose and not (route["family"] == "track" and _near(route["start_nm"], route["end_nm"], 1)):
                survivors.append(route)
        if len(survivors) == len(current):
            return survivors
        current = survivors


def _trim(route: dict, loose: list[int], pads: list[dict], others: list[dict]) -> dict | None:
    """Cut a track's loose end back to the farthest same-net pad centre or copper end that lies on it."""
    good = route["end_nm"] if loose == route["start_nm"] else route["start_nm"]
    best = 0.0
    for pad in pads:
        if pad.get("net") == route["net"]:
            t, dist = _project(pad["at_nm"], good, loose)
            if 0 < t < 1 and dist <= min(pad.get("size_nm", [0, 0])) / 2:
                best = max(best, t)
    for other in others:
        for end in _ends(other):
            t, dist = _project(end, good, loose)
            if 0 < t < 1 and dist <= 1:
                best = max(best, t)
    if best <= 0:
        return None
    cut = [int(round(good[0] + best * (loose[0] - good[0]))), int(round(good[1] + best * (loose[1] - good[1])))]
    return {**route, "start_nm": list(good), "end_nm": cut}


def _touches(point: list[int], route: dict) -> bool:
    if route["family"] == "via":
        return _near(point, route["at_nm"], 1)
    if route["family"] == "track":
        t, dist = _project(point, route["start_nm"], route["end_nm"])
        return -1e-9 <= t <= 1 + 1e-9 and dist <= max(1.0, route.get("width_nm", 0) / 2)
    return any(_near(point, end, 1) for end in _ends(route))


def capture(*, book: dict, page_key: str, components: dict[str, dict], pads: list[dict], routes: list[dict],
            anchor: str, margin_nm: int = 1_500_000, block_id: str | None = None, source: dict | None = None,
            designator_centres: dict[str, list[int]] | None = None) -> dict:
    """Build a sealed reuse block from a sheet book page and the source board's read-only state.

    ``components``: designator -> {at_nm, rotation_udeg, side, overlay?}; ``pads``: [{designator, name, net, at_nm,
    size_nm}]; ``routes``: [{id, family, net, layer, ...geometry}] (absolute nm, as read from the board);
    ``designator_centres``: designator -> centre of its designator text (absolute nm), kept for the silkscreen pass."""
    child = next((c for c in book.get("children") or [] if c.get("page_key") == page_key), None)
    if child is None:
        raise ReuseError("REUSE_PAGE_NOT_FOUND", f"no child page {page_key!r} in the book")
    parent = _parent_of(book, child["id"])
    symbol = next(o for o in parent["objects"] if o.get("kind") == "sheet_symbol" and o.get("child_sheet") == child["id"])
    designators = sorted({o["designator"] for o in child["objects"] if o.get("kind") == "symbol"}, key=_designator_key)
    missing = [d for d in designators if d not in components]
    if missing:
        raise ReuseError("REUSE_COMPONENT_NOT_ON_BOARD", "block parts are not on the board", designators=missing)
    if anchor not in designators:
        raise ReuseError("REUSE_ANCHOR_NOT_IN_BLOCK", f"{anchor} is not on page {page_key}", designators=designators)
    block_pads = [p for p in pads if p["designator"] in designators]
    anchor_at = list(components[anchor]["at_nm"])
    region = block_region(block_pads, margin_nm)
    copper = clip_copper([r for r in routes if r.get("family") in ("track", "arc", "via")], block_pads, region)
    prefix = "sheet:" + page_key + "::"
    netlist = []
    for row in book.get("expected_netlist") or []:
        members = sorted(m[len(prefix):] for m in row.get("members", []) if m.startswith(prefix))
        if members:
            netlist.append({"net": row["net"], "members": members})
    ports = sorted({o["name"] for o in child["objects"] if o.get("kind") == "port"})
    power = sorted({o["net"] for o in child["objects"] if o.get("kind") == "power_port"})
    parts = {}
    for d in designators:
        c = components[d]
        entry = {"at_nm": to_block(c["at_nm"], anchor_at), "rotation_udeg": _udeg(c.get("rotation_udeg", 0) / 1_000_000),
                 "side": c.get("side", "top"), "locked": bool(c.get("locked"))}
        overlay = c.get("overlay")
        if overlay:
            entry["overlay"] = _overlay_to_block(overlay, anchor_at)
        if designator_centres and d in designator_centres:
            entry["designator_centre_nm"] = to_block(designator_centres[d], anchor_at)
        parts[d] = entry
    copper_rel = []
    for index, route in enumerate(sorted(copper, key=_route_key)):
        copper_rel.append(_route_to_block(route, anchor_at, index))
    body = {
        "schema": BLOCK_SCHEMA, "version": VERSION, "block_id": block_id or child["id"],
        "source": source or {},
        "schematic": {"page_key": page_key, "parent_page_key": parent.get("page_key") or book["project"]["page_key"],
                      "doc_name": child["doc_name"], "sheet": child["sheet"],
                      "objects": child["objects"], "provisional": child.get("provisional") or [],
                      "symbol": {k: v for k, v in symbol.items() if k not in ("id", "at", "child_sheet")},
                      "ports": ports, "power_nets": power, "netlist": netlist, "designators": designators},
        "pcb": {"anchor": anchor, "margin_nm": margin_nm, "components": parts, "copper": copper_rel,
                "nets": sorted({r["net"] for r in copper_rel} | {p["net"] for p in block_pads if p.get("net")})},
    }
    return _seal(body, "block_sha256")


def _parent_of(book: dict, child_id: str) -> dict:
    for page in [book, *(book.get("children") or [])]:
        if any(o.get("kind") == "sheet_symbol" and o.get("child_sheet") == child_id for o in page.get("objects", [])):
            return page
    raise ReuseError("REUSE_SHEET_SYMBOL_NOT_FOUND", f"no sheet symbol instantiates {child_id!r}")


def _route_key(route: dict) -> tuple:
    return (route["net"], route["family"], route.get("layer") or "", tuple(_ends(route)[0]), tuple(_ends(route)[-1]))


def _route_to_block(route: dict, anchor: list[int], index: int) -> dict:
    out = {k: v for k, v in route.items() if k not in ("id", "start_nm", "end_nm", "at_nm", "center_nm")}
    out["id"] = f"{route['family']}-{index}"
    for key in ("start_nm", "end_nm", "at_nm", "center_nm"):
        if key in route:
            out[key] = to_block(route[key], anchor)
    return out


def _overlay_to_block(overlay: dict, anchor: list[int]) -> dict:
    out = {}
    for name, spec in overlay.items():
        spec = dict(spec)
        if "at_nm" in spec:
            spec["at_nm"] = to_block(spec["at_nm"], anchor)
        out[name] = spec
    return out


# --------------------------------------------------------------------------- designators and nets

def _designator_key(value: str) -> tuple:
    m = _DESIGNATOR.match(value)
    return (m.group(1), int(m.group(2))) if m else (value, -1)


def book_designators(book: dict) -> set[str]:
    out = set()
    for page in [book, *(book.get("children") or [])]:
        out |= {o["designator"] for o in page.get("objects", []) if o.get("kind") == "symbol" and o.get("designator")}
    return out


def allocate(designators: list[str], taken: set[str], explicit: dict[str, str] | None = None) -> dict[str, str]:
    """Map every block designator to a free one: explicit entries first (must be free), then per prefix the next
    numbers above the highest taken one, in block order."""
    explicit = dict(explicit or {})
    used = set(taken)
    mapping: dict[str, str] = {}
    for source, target in sorted(explicit.items()):
        if source not in designators:
            raise ReuseError("REUSE_DESIGNATOR_NOT_IN_BLOCK", f"{source} is not a block designator")
        if target in used:
            raise ReuseError("REUSE_DESIGNATOR_TAKEN", f"{target} is already used in the target", designator=target)
        mapping[source] = target
        used.add(target)
    highest: dict[str, int] = {}
    for value in used:
        m = _DESIGNATOR.match(value)
        if m:
            highest[m.group(1)] = max(highest.get(m.group(1), 0), int(m.group(2)))
    for source in sorted(designators, key=_designator_key):
        if source in mapping:
            continue
        m = _DESIGNATOR.match(source)
        if not m:
            raise ReuseError("REUSE_DESIGNATOR_FORM", f"cannot renumber {source!r}")
        number = highest.get(m.group(1), 0) + 1
        highest[m.group(1)] = number
        mapping[source] = f"{m.group(1)}{number}"
        used.add(mapping[source])
    return mapping


def net_map(block: dict, requested: dict[str, str] | None) -> dict[str, str]:
    """Every block net -> target net name. Unmapped nets keep their names; a mapping for a net the block does
    not have is an error."""
    sch = block["schematic"]
    known = set(sch["ports"]) | set(sch["power_nets"]) | {row["net"] for row in sch["netlist"]} | set(block["pcb"]["nets"])
    requested = dict(requested or {})
    unknown = sorted(set(requested) - known)
    if unknown:
        raise ReuseError("REUSE_NET_NOT_IN_BLOCK", "net map names nets the block does not have", nets=unknown)
    return {net: requested.get(net, net) for net in sorted(known)}


# --------------------------------------------------------------------------- schematic (sheet book)

def _instance_child_id(block: dict, instance: str) -> str:
    return f"{block['block_id']}-{instance}".lower()


def _instance_doc(block: dict, instance: str) -> str:
    stem = block["schematic"]["doc_name"].rsplit(".", 1)[0]
    return f"{stem}_{instance}.SchDoc"


def instance_child(block: dict, instance: str, designators: dict[str, str], nets: dict[str, str]) -> dict:
    sch = block["schematic"]
    objects = []
    for obj in copy.deepcopy(sch["objects"]):
        kind = obj.get("kind")
        if "id" in obj:
            # Altium keeps object ids unique across a project: every instance's objects get their own.
            obj["id"] = _instance_object_id(obj["id"], instance)
        if kind == "symbol":
            obj["designator"] = designators[obj["designator"]]
        elif kind == "port":
            obj["name"] = nets.get(obj["name"], obj["name"])
        elif kind in ("power_port", "net_label"):
            obj["net"] = nets.get(obj["net"], obj["net"])
        objects.append(obj)
    sheet = copy.deepcopy(sch["sheet"])
    block_title = sheet.get("title_block", {}).get("Title")
    if block_title:
        sheet["title_block"]["Title"] = f"{block_title} ({instance})"
    return {"id": _instance_child_id(block, instance), "page_key": f"{sch['page_key']}_{instance}".upper(),
            "doc_name": _instance_doc(block, instance), "sheet": sheet, "objects": objects,
            "provisional": copy.deepcopy(sch.get("provisional") or [])}


def _instance_object_id(object_id: str, instance: str) -> str:
    return f"{object_id}_{instance}"


def _symbol_id(block: dict, instance: str) -> str:
    return f"REUSE-{_instance_child_id(block, instance)}".upper()


def instance_parent_objects(block: dict, instance: str, at: dict, nets: dict[str, str], stub_nm: int,
                            no_erc: Iterable[str] = ()) -> list[dict]:
    """The sheet symbol (bottom-left corner at ``at``), one wire per entry pointing away from the symbol and a net label at
    its end; optional No ERC markers on named nets."""
    sym = copy.deepcopy(block["schematic"]["symbol"])
    child_id = _instance_child_id(block, instance)
    sid = _symbol_id(block, instance)
    sym.update({"kind": "sheet_symbol", "id": sid, "at": {"x": at["x"], "y": at["y"]}, "child_sheet": child_id,
                "designator": f"{block['block_id']}_{instance}".upper(), "file_name": _instance_doc(block, instance)})
    w, h = sym["size"]["w"], sym["size"]["h"]
    out = [sym]
    for entry in sym.get("entries", []):
        entry["name"] = nets.get(entry["name"], entry["name"])
        entry["id"] = f"{sid}-{entry['id']}"
        y = at["y"] + h - entry["offset"]  # the book's sheet symbol "at" is its bottom-left corner
        x0 = at["x"] if entry.get("side", "left") == "left" else at["x"] + w
        x1 = x0 - stub_nm if entry.get("side", "left") == "left" else x0 + stub_nm
        out.append({"kind": "wire", "id": f"{entry['id']}-W", "vertices": [{"x": x1, "y": y}, {"x": x0, "y": y}]})
        out.append({"kind": "net_label", "id": f"{entry['id']}-L", "net": entry["name"], "at": {"x": x1, "y": y}})
        if entry["name"] in set(no_erc):
            out.append({"kind": "no_erc", "at": {"x": x1, "y": y}})
    return out


def _bbox(objects: list[dict]) -> list[tuple[int, int]]:
    points = []
    for obj in objects:
        if "at" in obj:
            points.append((obj["at"]["x"], obj["at"]["y"]))
        for v in obj.get("vertices", []):
            points.append((v["x"], v["y"]))
        if obj.get("kind") == "sheet_symbol":
            x, y, w, h = obj["at"]["x"], obj["at"]["y"], obj["size"]["w"], obj["size"]["h"]
            points += [(x + w, y + h), (x + w, y), (x, y + h)]
    return points


def parent_conflicts(existing: list[dict], new: list[dict], clearance: int) -> list[dict]:
    """Existing parent-sheet objects inside the new objects' bounding box (plus clearance)."""
    pts = _bbox(new)
    box = (min(p[0] for p in pts) - clearance, min(p[1] for p in pts) - clearance,
           max(p[0] for p in pts) + clearance, max(p[1] for p in pts) + clearance)
    hits = []
    for obj in existing:
        if any(_inside(p, box) for p in _bbox([obj])):
            hits.append({"id": obj.get("id"), "kind": obj.get("kind")})
    return hits


def parent_page(book: dict, block: dict) -> dict:
    """The target page that gets the sheet symbols: the page with the block's parent page key, else the top."""
    key = block["schematic"].get("parent_page_key")
    if key and key != book.get("project", {}).get("page_key"):
        for child in book.get("children") or []:
            if child["page_key"] == key:
                return child
    return book


def _sheet_count(book: dict) -> int:
    return 1 + len(book.get("children") or [])


def merge_book(target: dict, block: dict, instances: list[dict]) -> dict:
    """The target book with every instance's child sheet, parent objects and netlist rows (idempotent: an
    instance already in the book is replaced by its identical re-derivation)."""
    book = copy.deepcopy(target)
    parent = parent_page(book, block)
    for inst in instances:
        child_id = _instance_child_id(block, inst["instance"])
        # Order-preserving: an instance already in the book is replaced where it is.
        children = book.setdefault("children", [])
        at = next((i for i, c in enumerate(children) if c["id"] == child_id), None)
        if at is None:
            children.append(inst["child"])
        else:
            children[at] = inst["child"]
        sid = _symbol_id(block, inst["instance"])
        stubs = {(o["at"]["x"], o["at"]["y"]) for o in inst["parent_objects"] if o.get("kind") == "net_label"}
        mine = [i for i, o in enumerate(parent["objects"]) if str(o.get("id", "")).startswith(sid)
                or (o.get("kind") == "no_erc" and (o["at"]["x"], o["at"]["y"]) in stubs)]
        where = mine[0] if mine else len(parent["objects"])
        parent["objects"] = [o for i, o in enumerate(parent["objects"]) if i not in set(mine)]
        parent["objects"][where:where] = copy.deepcopy(inst["parent_objects"])
        order = list(book.get("apply_order") or [])
        if inst["child"]["page_key"] not in order:
            top = book["project"]["page_key"]
            order.insert(order.index(top) if top in order else len(order), inst["child"]["page_key"])
        book["apply_order"] = order
        rows = {row["net"]: row for row in book.get("expected_netlist") or []}
        prefix = "sheet:" + inst["child"]["page_key"] + "::"
        for row in rows.values():
            row["members"] = [m for m in row["members"] if not m.startswith(prefix)]
        for row in block["schematic"]["netlist"]:
            net = inst["nets"].get(row["net"], row["net"])
            members = [prefix + _remap_member(m, inst["designators"]) for m in row["members"]]
            target_row = rows.setdefault(net, {"net": net, "members": [], "scope": "project"})
            target_row["members"] = sorted(set(target_row["members"]) | set(members))
        book["expected_netlist"] = sorted((r for r in rows.values() if r["members"]), key=lambda r: r["net"])
        book.setdefault("bindings", {}).setdefault("prior_children", {}).setdefault(child_id, "new")
    total = str(_sheet_count(book))
    pages = [book, *book["children"]]
    for number, page in enumerate(pages, start=1):
        tb = page.get("sheet", {}).get("title_block")
        if tb is not None and "SheetTotal" in tb:
            tb["SheetTotal"] = total
            if page is not book and page["id"] in {_instance_child_id(block, i["instance"]) for i in instances}:
                tb["SheetNumber"] = str(number)
    return book


def _remap_member(member: str, designators: dict[str, str]) -> str:
    part, _, pin = member.rpartition(".")
    return f"{designators.get(part, part)}.{pin}"


# --------------------------------------------------------------------------- PCB (room plan)

def room_operations(block: dict, instance: str, at_nm: list[int], degrees: int, designators: dict[str, str],
                    nets: dict[str, str]) -> list[dict]:
    if degrees not in ROTATIONS:
        raise ReuseError("REUSE_ROTATION", "rotation must be 0, 90, 180 or 270", rotation=degrees)
    ops = []
    base = f"reuse/{block['block_id']}/{instance}".lower()
    for source in sorted(block["pcb"]["components"], key=_designator_key):
        part = block["pcb"]["components"][source]
        props: dict[str, Any] = {"designator": designators[source], "at_nm": to_target(part["at_nm"], at_nm, degrees),
                                 "rotation_udeg": (part["rotation_udeg"] + degrees * 1_000_000) % 360_000_000,
                                 "side": part.get("side", "top"), "locked": bool(part.get("locked"))}
        # Designator/comment text is not written: Altium re-positions it on reopen (autoposition), so a written
        # position does not read back. The block keeps the source text positions for a silkscreen pass.
        ops.append({"action": "create", "family": "component-placement", "address": f"{base}/component/{source}".lower(),
                    "instance_id": _instance_id(block, instance), "properties": props})
    for route in block["pcb"]["copper"]:
        family = route["family"]
        props = {"net_name": nets.get(route["net"], route["net"])}
        if family == "track":
            props.update({"layer": route["layer"], "start_nm": to_target(route["start_nm"], at_nm, degrees),
                          "end_nm": to_target(route["end_nm"], at_nm, degrees), "width_nm": route["width_nm"]})
        elif family == "arc":
            props.update({"layer": route["layer"], "center_nm": to_target(route["center_nm"], at_nm, degrees),
                          "radius_nm": route["radius_nm"], "line_width_nm": route["line_width_nm"],
                          "start_angle_udeg": (route["start_angle_udeg"] + degrees * 1_000_000) % 360_000_000,
                          "end_angle_udeg": (route["end_angle_udeg"] + degrees * 1_000_000) % 360_000_000})
        else:
            props.update({"at_nm": to_target(route["at_nm"], at_nm, degrees), "diameter_nm": route["diameter_nm"],
                          "hole_diameter_nm": route["hole_diameter_nm"],
                          "start_layer": route.get("start_layer", "Top Layer"), "stop_layer": route.get("stop_layer", "Bottom Layer")})
        ops.append({"action": "create", "family": family, "address": f"{base}/{route['id']}".lower(),
                    "instance_id": _instance_id(block, instance), "properties": props})
    return ops


def silk_placements(block: dict, at_nm: list[int], degrees: int, designators: dict[str, str]) -> list[dict]:
    """``pcb.silkscreen.apply`` placements that put each new designator where the source had it: same centre relative
    to the block, text rotated with the block but never upside down (180/270 read as 0/90)."""
    out = []
    for source in sorted(block["pcb"]["components"], key=_designator_key):
        part = block["pcb"]["components"][source]
        text = (part.get("overlay") or {}).get("designator") or {}
        if "designator_centre_nm" not in part or text.get("visible") is False:
            continue
        rotation = (int(text.get("rotation_udeg", 0)) + degrees * 1_000_000) % 360_000_000
        if rotation >= 180_000_000:
            rotation -= 180_000_000
        row = {"designator": designators[source], "centre_nm": to_target(part["designator_centre_nm"], at_nm, degrees),
               "rotation_udeg": rotation}
        for key in ("text_height_nm", "stroke_width_nm"):
            if key in text:
                row[key] = int(text[key])
        out.append(row)
    return out


def read_designator_centres(result: dict) -> dict[str, list[int]]:
    """``pcb.query`` ``IsDesignator`` records -> owner designator: centre of the text's bounding box (nm)."""
    out = {}
    for row in result.get("matches") or []:
        owner = (row.get("owner") or {}).get("designator")
        bounds = row.get("bounds_mm")
        if owner and bounds and len(bounds) == 4:
            out[owner] = [int(round((bounds[0] + bounds[2]) / 2 * 1_000_000)), int(round((bounds[1] + bounds[3]) / 2 * 1_000_000))]
    return out


def _instance_id(block: dict, instance: str) -> str:
    return re.sub(r"[^A-Za-z0-9_]", "_", f"{block['block_id']}_{instance}").upper()


def _overlay_to_target(overlay: dict, at: list[int], degrees: int) -> dict:
    out = {}
    for name, spec in overlay.items():
        spec = dict(spec)
        if "at_nm" in spec:
            spec["at_nm"] = to_target(spec["at_nm"], at, degrees)
        if "rotation_udeg" in spec:
            spec["rotation_udeg"] = (spec["rotation_udeg"] + degrees * 1_000_000) % 360_000_000
        out[name] = spec
    return out


def footprint_box(block: dict, at_nm: list[int], degrees: int, pad_extent_nm: int = 2_000_000) -> tuple[int, int, int, int]:
    pts = [to_target(p["at_nm"], at_nm, degrees) for p in block["pcb"]["components"].values()]
    return (min(p[0] for p in pts) - pad_extent_nm, min(p[1] for p in pts) - pad_extent_nm,
            max(p[0] for p in pts) + pad_extent_nm, max(p[1] for p in pts) + pad_extent_nm)


# --------------------------------------------------------------------------- plan

def plan(block: dict, target_book: dict, *, placements: list[dict], board_designators: Iterable[str] = (),
         board_components: dict[str, dict] | None = None, stub_nm: int = 3_000_000, clearance: int = 1_000_000,
         target_sha256: dict | None = None) -> dict:
    """Plan placing ``block`` once per placement into the target (book + board). Deterministic; no Altium."""
    verify_block(block)
    if not placements:
        raise ReuseError("REUSE_NO_PLACEMENTS", "nothing to place")
    names = [p["instance"] for p in placements]
    if len(set(names)) != len(names) or not all(re.fullmatch(r"[A-Za-z0-9]{1,8}", n) for n in names):
        raise ReuseError("REUSE_INSTANCE_NAME", "instance names must be unique, 1-8 letters/digits", instances=names)
    taken = book_designators(target_book) | set(board_designators)
    children = {c["id"]: c for c in target_book.get("children") or []}
    parent_existing = list(parent_page(target_book, block)["objects"])
    instances, operations, conflicts, boxes = [], [], [], []
    for p in placements:
        inst = p["instance"]
        nets = net_map(block, p.get("nets"))
        child_id = _instance_child_id(block, inst)
        if child_id in children:
            own = {o["id"]: o["designator"] for o in children[child_id]["objects"] if o.get("kind") == "symbol"}
            src = {_instance_object_id(o["id"], inst): o["designator"] for o in block["schematic"]["objects"] if o.get("kind") == "symbol"}
            designators = {src[i]: own[i] for i in src if i in own}
            if set(designators) != set(block["schematic"]["designators"]):
                raise ReuseError("REUSE_INSTANCE_DRIFT", f"instance {inst} in the book no longer matches the block")
            taken |= set(designators.values())
        else:
            designators = allocate(block["schematic"]["designators"], taken, p.get("designators"))
            taken |= set(designators.values())
        child = instance_child(block, inst, designators, nets)
        parent_objects = instance_parent_objects(block, inst, p["sheet_at"], nets, stub_nm, p.get("no_erc", ()))
        sid = _symbol_id(block, inst)
        stubs = {(o["at"]["x"], o["at"]["y"]) for o in parent_objects if o.get("kind") == "net_label"}
        others = [o for o in parent_existing if not str(o.get("id", "")).startswith(sid)
                  and not (o.get("kind") == "no_erc" and (o["at"]["x"], o["at"]["y"]) in stubs)]
        hits = parent_conflicts(others, parent_objects, clearance)
        if hits:
            conflicts.append({"code": "REUSE_SHEET_OVERLAP", "instance": inst, "objects": hits[:8]})
        at_nm, degrees = [int(v) for v in p["at_nm"]], int(p.get("rotation", 0))
        operations += room_operations(block, inst, at_nm, degrees, designators, nets)
        box = footprint_box(block, at_nm, degrees)
        for other_inst, other in boxes:
            if not (box[2] < other[0] or other[2] < box[0] or box[3] < other[1] or other[3] < box[1]):
                conflicts.append({"code": "REUSE_INSTANCES_OVERLAP", "instance": inst, "other": other_inst})
        boxes.append((inst, box))
        own_designators = set(designators.values())
        for d, comp in sorted((board_components or {}).items()):
            if d in own_designators:
                continue
            if _inside(comp["at_nm"], box):
                conflicts.append({"code": "REUSE_BOARD_OVERLAP", "instance": inst, "designator": d})
        instances.append({"instance": inst, "designators": designators, "nets": nets, "child": child,
                          "new_on_board": sorted(set(designators.values()) - set(board_components or {}), key=_designator_key),
                          "parent_objects": parent_objects, "at_nm": at_nm, "rotation": degrees,
                          "silk": silk_placements(block, at_nm, degrees, designators),
                          "joins": sorted({nets[n] for n in nets if n in set(block["schematic"]["power_nets"]) | set(block["schematic"]["ports"])})})
    book = merge_book(target_book, block, instances)
    book_changed = canonical(_comparable(book)) != canonical(_comparable(target_book))
    room = _seal({"block_sha256": block["block_sha256"], "operations": operations}, "plan_hash")
    body = {"schema": PLAN_SCHEMA, "version": VERSION, "block_sha256": block["block_sha256"],
            "target": target_sha256 or {}, "target_book_sha256": sha256_of(target_book),
            "instances": [{k: v for k, v in i.items() if k not in ("child", "parent_objects")} for i in instances],
            "book_changed": book_changed, "book": book if book_changed else None, "room_plan": room,
            "conflicts": conflicts, "applicable": not conflicts}
    return _seal(body, "plan_sha256")


def _comparable(book: dict) -> dict:
    """Bindings change with every apply; they are not content."""
    return {k: v for k, v in book.items() if k != "bindings"}


def bind_book(book: dict, state_hashes: dict) -> dict:
    """Bind a regenerated book to the project's current managed state (``etch sheets plan`` state_hashes)."""
    out = copy.deepcopy(book)
    pages = state_hashes.get("pages") or {}
    bindings = out.setdefault("bindings", {})
    bindings["prior_project_state"] = state_hashes.get("project") or "new"
    bindings["prior_sheet_state"] = pages.get(out["project"]["page_key"], "new")
    bindings["prior_children"] = {c["id"]: pages.get(c["page_key"], "new") for c in out.get("children") or []}
    return out


# --------------------------------------------------------------------------- live adapters (read-only)

def read_components(result: dict) -> dict[str, dict]:
    """pcb.room.inspect components -> designator: {at_nm, rotation_udeg, side, overlay}."""
    out = {}
    for row in result.get("components") or []:
        overlay = {}
        for name in ("designator", "comment"):
            spec = (row.get("overlay") or {}).get(name)
            if isinstance(spec, dict):
                keep = {k: spec[k] for k in ("at_nm", "rotation_udeg", "layer", "visible", "mirror", "text_height_nm", "stroke_width_nm") if k in spec}
                if keep:
                    overlay[name] = keep
        out[row["designator"]] = {"at_nm": [int(row["x_nm"]), int(row["y_nm"])],
                                  "rotation_udeg": _udeg(float(row.get("rotation_deg", 0))),
                                  "side": "bottom" if row.get("bottom_side") else "top", "overlay": overlay,
                                  "locked": bool(row.get("locked"))}
    return out


def read_routes(result: dict) -> list[dict]:
    """pcb.routing.topology.inspect -> [{id, family, net, layer, geometry}] (copper only)."""
    out = []
    for row in result.get("routes") or result.get("primitives") or []:
        family = row.get("family") or row.get("kind")
        geo = row.get("geometry") or row.get("properties") or row
        net = row.get("net_name") or row.get("net") or geo.get("net_name")
        if family not in ("track", "arc", "via") or not net or row.get("layer_kind", "copper") != "copper":
            continue
        item = {"id": row.get("stable_id") or row.get("unique_id"), "family": family, "net": net}
        if family == "track":
            item.update({"layer": row.get("layer") or geo.get("layer"), "start_nm": geo["start_nm"], "end_nm": geo["end_nm"],
                         "width_nm": geo["width_nm"]})
        elif family == "arc":
            item.update({"layer": row.get("layer") or geo.get("layer"), "center_nm": geo["center_nm"], "radius_nm": geo["radius_nm"],
                         "line_width_nm": geo.get("line_width_nm") or geo.get("width_nm"),
                         "start_angle_udeg": geo["start_angle_udeg"], "end_angle_udeg": geo["end_angle_udeg"]})
        else:
            item.update({"at_nm": geo["at_nm"], "diameter_nm": geo.get("diameter_nm") or geo.get("size_nm"),
                         "hole_diameter_nm": geo.get("hole_diameter_nm") or geo.get("hole_nm") or geo.get("hole_size_nm"),
                         "start_layer": geo.get("start_layer", "Top Layer"), "stop_layer": geo.get("stop_layer", "Bottom Layer")})
        out.append(item)
    return out


def read_pads(result: dict) -> list[dict]:
    """pcb.copper.inspect pads -> [{designator, name, net, at_nm, size_nm}] (size in board axes)."""
    out = []
    for pad in result.get("pads") or []:
        if not pad.get("designator"):
            continue
        w, h = (int(round(v * 1_000_000)) for v in pad.get("size_mm") or [0, 0])
        rot = float(pad.get("rotation_deg") or 0) % 180
        if 45 < rot < 135:
            w, h = h, w
        out.append({"designator": pad["designator"], "name": str(pad.get("pin")), "net": pad.get("net"),
                    "at_nm": [int(round(pad["x_mm"] * 1_000_000)), int(round(pad["y_mm"] * 1_000_000))], "size_nm": [w, h]})
    return out


# --------------------------------------------------------------------------- live (bridge) steps

def _result(value: dict) -> dict:
    return value.get("result", value) if isinstance(value, dict) else value


def live_capture(bridge: Any, *, pcb: str, book: dict, page_key: str, anchor: str, block_id: str | None = None,
                 margin_nm: int = 1_500_000) -> dict:
    """Read the source board (three read-only actions) and capture the block."""
    room = _result(bridge.call("pcb.room.inspect", {"path": pcb, "include_geometry": False}))
    copper = _result(bridge.call("pcb.copper.inspect", {"path": pcb}))
    topology = _result(bridge.call("pcb.routing.topology.inspect", {"path": pcb, "copper_only": True}))
    texts = _result(bridge.call("pcb.query", {"path": pcb, "expression": "IsDesignator", "limit": 5000}))
    for name, value in (("pcb.room.inspect", room), ("pcb.copper.inspect", copper)):
        if value.get("read_only_unchanged") is not True:
            raise ReuseError("REUSE_SOURCE_NOT_CLEAN", f"{name} did not confirm an unchanged source document",
                             read_only_unchanged=value.get("read_only_unchanged"))
    source = {"pcb_sha256": room.get("sha256"), "book_sha256": sha256_of(book), "page_key": page_key}
    return capture(book=book, page_key=page_key, components=read_components(room), pads=read_pads(copper),
                   routes=read_routes(topology), anchor=anchor, margin_nm=margin_nm, block_id=block_id, source=source,
                   designator_centres=read_designator_centres(texts))


def live_plan(bridge: Any, block: dict, target_book: dict, *, pcb: str, placements: list[dict]) -> dict:
    """Plan against the target board's components (read-only); an unchanged book plus a passing
    ``pcb.room.verify`` of the room plan means there is nothing to do (``empty``)."""
    room = _result(bridge.call("pcb.room.inspect", {"path": pcb, "include_geometry": False}))
    components = read_components(room)
    first = plan(block, target_book, placements=placements, board_designators=components,
                 board_components=components, target_sha256={"pcb": room.get("sha256")})
    verified = None
    if not first["book_changed"] and first["applicable"]:
        planned = set(o["properties"]["designator"] for o in first["room_plan"]["operations"]
                      if o["family"] == "component-placement")
        if planned <= set(components):
            check = _result(bridge.call("pcb.room.verify", {"path": pcb, "plan": first["room_plan"]}))
            verified = {"passed": bool(check.get("passed")), "difference_count": check.get("difference_count"),
                        "differences": (check.get("differences") or [])[:16]}
    body = {k: v for k, v in first.items() if k != "plan_sha256"}
    body["room_verified"] = verified
    body["empty"] = bool(verified and verified["passed"])
    return _seal(body, "plan_sha256")


def verify_plan(value: dict) -> dict:
    if value.get("schema") != PLAN_SCHEMA:
        raise ReuseError("REUSE_PLAN_SCHEMA", "not a reuse plan")
    body = {k: v for k, v in value.items() if k != "plan_sha256"}
    if value.get("plan_sha256") != sha256_of(body):
        raise ReuseError("REUSE_PLAN_HASH_MISMATCH", "the plan file changed after planning; plan again")
    if not value.get("applicable"):
        raise ReuseError("REUSE_PLAN_HAS_CONFLICTS", "resolve the conflicts and plan again", conflicts=value.get("conflicts"))
    return value


def live_apply(bridge: Any, stager: Any, reuse_plan: dict, *, pcb: str, project: str, target: str, book_path: str,
               library: str | None, library_hashes: str | None, template: str | None, log: Log, allow_locked: bool = False,
               sheets: Callable[..., dict] | None = None, eco: Callable[..., dict] | None = None) -> dict:
    """Apply a sealed plan: sheet book (bound to the project's managed state), ECO, room apply, repour, verify.

    Every step is one existing hash-bound native write with its own backup and verified rollback. A step that
    fails leaves the earlier ones applied; planning again resumes from there (finished steps plan empty).

    A PrjPcb changed after the book's last apply (e.g. a PcbDoc added to the project) blocks the book with
    ``PLAN_STALE``. That is never accepted silently: the apply stops with ``REUSE_PROJECT_ACCEPT_REQUIRED`` and names
    the person-only ``schematic.sheet_book.accept`` (project file only) as the step to take."""
    verify_plan(reuse_plan)
    steps: list[dict] = []
    if reuse_plan.get("empty"):
        return {"status": "unchanged", "plan_sha256": reuse_plan["plan_sha256"], "steps": steps}
    current = stager.remote_sha256(pcb)
    if current != (reuse_plan.get("target") or {}).get("pcb"):
        raise ReuseError("REUSE_PLAN_STALE", "the target PcbDoc changed since planning; plan again",
                         planned=(reuse_plan.get("target") or {}).get("pcb"), current=current)
    book = load_json(book_path)
    if sha256_of(book) != reuse_plan["target_book_sha256"]:
        raise ReuseError("REUSE_PLAN_STALE", "the target book is not the one the plan was made against")
    if reuse_plan["book_changed"]:
        if sheets is None or eco is None:
            raise ReuseError("REUSE_SHEETS_UNAVAILABLE", "sheet steps need the sheets and eco helpers")
        if not (library and library_hashes and template):
            raise ReuseError("REUSE_SHEETS_INPUTS", "a changed book needs --library, --library-hashes and --template")
        common = {"project": project, "target": target, "library": library, "library_hashes": library_hashes,
                  "template": template, "log": log}
        # The stored book may carry the bindings of its first apply ("new"): read the project's managed state,
        # bind the book to it and require an empty plan, so the book is proven to be what the sheets show.
        current = Path(book_path).with_name(Path(book_path).stem + ".current.json")
        state = sheets(bridge, stager, book_path, apply=False, **common)
        hashes = state.get("state_hashes") or {}
        write_json(current, bind_book(book, hashes))
        check = sheets(bridge, stager, str(current), apply=False, **common)
        if project_file_stale(check.get("blockers")):
            # schematic.sheet_book.accept is a person-only action: the apply names it and stops, it never runs it.
            raise ReuseError("REUSE_PROJECT_ACCEPT_REQUIRED",
                             "the PrjPcb changed after the book's last apply (e.g. a document was added); review it, accept "
                             "the project file with schematic.sheet_book.accept (project: true), then apply again",
                             blockers=check.get("blockers"))
        if not check.get("empty") or check.get("blockers"):
            raise ReuseError("REUSE_BOOK_NOT_CURRENT", "the target book does not match the project's sheets",
                             pages=check.get("pages"), blockers=check.get("blockers"))
        bound = bind_book(reuse_plan["book"], hashes)
        # The book's file name names its apply receipt, which must be new for every apply.
        stamp = time.strftime("%Y%m%dT%H%M%S", time.gmtime())
        local = Path(book_path).with_name(f"{Path(book_path).stem}.reuse-{reuse_plan['plan_sha256'][7:15]}-{stamp}.json")
        write_json(local, bound)
        applied = sheets(bridge, stager, str(local), apply=True, **common)
        steps.append({"step": "sheets", "applied": applied.get("applied"), "pages": applied.get("pages"),
                      "netlist_match": applied.get("netlist_match"), "compile_violations": applied.get("compile_violations"),
                      "book": str(local)})
        if applied.get("blockers") or not applied.get("applied") or applied.get("netlist_match") is False:
            raise ReuseError("REUSE_SHEETS_FAILED", "the sheet book did not apply cleanly", steps=steps)
        # The host loads every sheet of the project for the ECO compile (also when the project is not open).
        summary = eco(bridge, stager, project, pcb=pcb, apply=True, log=log)
        steps.append({"step": "eco", "applied": summary.get("applied"), "selected": summary.get("selected"),
                      "blockers": summary.get("blockers")})
        if summary.get("blockers"):
            raise ReuseError("REUSE_ECO_BLOCKED", "the ECO has blockers", steps=steps)
    room_plan = reuse_plan["room_plan"]
    # Parts that were not on the board when planning came from this apply's ECO: placing them is no takeover.
    # Parts already on the board are only moved when they are unlocked or the caller allows it explicitly.
    planned = {o["properties"]["designator"] for o in room_plan["operations"] if o["family"] == "component-placement"}
    fresh = {d for inst in reuse_plan["instances"] for d in inst.get("new_on_board", [])}
    takeover = allow_locked or planned <= fresh
    result = _result(bridge.call("pcb.room.apply", {"path": pcb, "expected_sha256": stager.remote_sha256(pcb),
                                                    "plan": room_plan, "allow_replace_owned": True,
                                                    "allow_locked_components": takeover}))
    steps.append({"step": "room", "status": result.get("status"), "applied_count": result.get("applied_count"),
                  "allow_locked_components": takeover,
                  "output_sha256": result.get("output_sha256")})
    pour = _result(bridge.call("pcb.maintenance.run", {"path": pcb, "expected_sha256": stager.remote_sha256(pcb),
                                                       "operation": "repour-all"}))
    steps.append({"step": "repour", "status": pour.get("status")})
    check = _result(bridge.call("pcb.room.verify", {"path": pcb, "plan": room_plan}))
    steps.append({"step": "verify", "passed": check.get("passed"), "difference_count": check.get("difference_count")})
    if not check.get("passed"):
        raise ReuseError("REUSE_VERIFY_FAILED", "the placed block does not read back as planned", steps=steps,
                         differences=(check.get("differences") or [])[:16])
    silk = [row for inst in reuse_plan["instances"] for row in inst.get("silk") or []]
    if silk:
        # Designators go where the source had them (the parts are placed and verified by now).
        placed = _result(bridge.call("pcb.silkscreen.apply", {"path": pcb, "expected_sha256": stager.remote_sha256(pcb),
                                                               "placements": silk}))
        steps.append({"step": "silk", "status": placed.get("status"), "placements": len(silk)})
    return {"status": "applied", "plan_sha256": reuse_plan["plan_sha256"], "steps": steps,
            "pcb_sha256": stager.remote_sha256(pcb)}


def project_file_stale(blockers: Any) -> bool:
    """True when the only book blockers say the PrjPcb changed after the last apply."""
    rows = list(blockers or [])
    texts = [row.get("message", "") if isinstance(row, dict) else str(row) for row in rows]
    return bool(rows) and all("PrjPcb changed after managed apply" in text for text in texts)


# PCB-only placement (gap U02). Altium's own PCB:PlaceReuseBlock places Workspace reuse-block items through the
# Design Reuse panel (no process parameters); etch places its own block onto parts already on the target board.
PCB_PLAN_SCHEMA = "org.etch.reuse-pcb-plan"


def _lower_hash(value: Any) -> str | None:
    return str(value).strip().lower() if value else None


def pcb_plan(block: dict, *, placements: list[dict], board_components: dict[str, dict],
             target_sha256: dict | None = None) -> dict:
    """Plan the block's layout onto existing board parts (``designators``: block -> board). Deterministic; no Altium."""
    verify_block(block)
    if not placements:
        raise ReuseError("REUSE_NO_PLACEMENTS", "nothing to place")
    names = [p.get("instance") for p in placements]
    if len(set(names)) != len(names) or not all(re.fullmatch(r"[A-Za-z0-9]{1,8}", str(n)) for n in names):
        raise ReuseError("REUSE_INSTANCE_NAME", "instance names must be unique, 1-8 letters/digits", instances=names)
    wanted = set(block["pcb"]["components"])
    used: dict[str, str] = {}
    instances, operations, conflicts, boxes = [], [], [], []
    for p in placements:
        inst = p["instance"]
        designators = {str(k): str(v) for k, v in (p.get("designators") or {}).items()}
        if set(designators) != wanted:
            raise ReuseError("REUSE_PCB_DESIGNATOR_MAP", "map every block designator to a board designator",
                             instance=inst, missing=sorted(wanted - set(designators), key=_designator_key),
                             extra=sorted(set(designators) - wanted, key=_designator_key))
        missing = sorted((d for d in designators.values() if d not in board_components), key=_designator_key)
        if missing:
            raise ReuseError("REUSE_PCB_COMPONENT_MISSING", "mapped parts are not on the board (run the ECO first)",
                             instance=inst, designators=missing)
        for d in designators.values():
            if d in used or list(designators.values()).count(d) > 1:
                raise ReuseError("REUSE_PCB_DESIGNATOR_REUSED", f"{d} is mapped twice", instance=inst,
                                 other=used.get(d, inst), designator=d)
            used[d] = inst
        nets = net_map(block, p.get("nets"))
        at_nm, degrees = [int(v) for v in p["at_nm"]], int(p.get("rotation", 0))
        operations += room_operations(block, inst, at_nm, degrees, designators, nets)
        box = footprint_box(block, at_nm, degrees)
        for other_inst, other in boxes:
            if not (box[2] < other[0] or other[2] < box[0] or box[3] < other[1] or other[3] < box[1]):
                conflicts.append({"code": "REUSE_INSTANCES_OVERLAP", "instance": inst, "other": other_inst})
        boxes.append((inst, box))
        for d, comp in sorted(board_components.items()):
            if d not in used and _inside(comp["at_nm"], box):
                conflicts.append({"code": "REUSE_BOARD_OVERLAP", "instance": inst, "designator": d})
        instances.append({"instance": inst, "designators": designators, "nets": nets, "at_nm": at_nm,
                          "rotation": degrees, "silk": silk_placements(block, at_nm, degrees, designators)})
    room = _seal({"block_sha256": block["block_sha256"], "operations": operations}, "plan_hash")
    target = {k: _lower_hash(v) for k, v in (target_sha256 or {}).items()}
    body = {"schema": PCB_PLAN_SCHEMA, "version": VERSION, "block_sha256": block["block_sha256"], "target": target,
            "instances": instances, "room_plan": room, "conflicts": conflicts, "applicable": not conflicts}
    return _seal(body, "plan_sha256")


def verify_pcb_plan(value: dict) -> dict:
    if not isinstance(value, dict) or value.get("schema") != PCB_PLAN_SCHEMA:
        raise ReuseError("REUSE_PCB_PLAN_SCHEMA", "not a PCB reuse plan (etch reuse pcb-plan)")
    body = {k: v for k, v in value.items() if k != "plan_sha256"}
    if value.get("plan_sha256") != sha256_of(body):
        raise ReuseError("REUSE_PLAN_HASH_MISMATCH", "the plan file changed after planning; plan again")
    if not value.get("applicable"):
        raise ReuseError("REUSE_PLAN_HAS_CONFLICTS", "resolve the conflicts and plan again", conflicts=value.get("conflicts"))
    if not (value.get("target") or {}).get("pcb"):
        raise ReuseError("REUSE_PLAN_UNBOUND", "the plan is not bound to a target PcbDoc hash; plan against the board")
    return value


def live_pcb_plan(bridge: Any, block: dict, *, pcb: str, placements: list[dict]) -> dict:
    """Plan against the target board (read-only); a passing ``pcb.room.verify`` means nothing to do (``empty``)."""
    room = _result(bridge.call("pcb.room.inspect", {"path": pcb, "include_geometry": False}))
    if room.get("read_only_unchanged") is False:
        raise ReuseError("REUSE_SOURCE_NOT_CLEAN", "pcb.room.inspect changed the target document")
    first = pcb_plan(block, placements=placements, board_components=read_components(room),
                     target_sha256={"pcb": room.get("sha256")})
    verified = None
    if first["applicable"]:
        check = _result(bridge.call("pcb.room.verify", {"path": pcb, "plan": first["room_plan"]}))
        verified = {"passed": bool(check.get("passed")), "difference_count": check.get("difference_count"),
                    "differences": (check.get("differences") or [])[:16]}
    body = {k: v for k, v in first.items() if k != "plan_sha256"}
    body["room_verified"] = verified
    body["empty"] = bool(verified and verified["passed"])
    return _seal(body, "plan_sha256")


def live_pcb_apply(bridge: Any, reuse_plan: dict, *, pcb: str, receipt: str, current_sha256: Callable[[], str],
                   if_hash: str | None = None, dry_run: bool = False, allow_locked: bool = False) -> dict:
    """Apply a sealed PCB reuse plan: hash-bound ``pcb.room.apply``, repour, ``pcb.room.verify`` readback, silk.

    Refusals write nothing: a changed plan, a receipt that is not the plan's ``plan_sha256``, an ``if_hash`` other
    than the planned PcbDoc hash, or a target that changed since planning. ``dry_run`` stops after those checks."""
    verify_pcb_plan(reuse_plan)
    if _lower_hash(receipt) != reuse_plan["plan_sha256"]:
        raise ReuseError("REUSE_RECEIPT_MISMATCH", "the receipt is not this plan's plan_sha256",
                         receipt=receipt, plan_sha256=reuse_plan["plan_sha256"])
    planned = reuse_plan["target"]["pcb"]
    if if_hash is not None and _lower_hash(if_hash) != planned:
        raise ReuseError("REUSE_IF_HASH_MISMATCH", "if_hash is not the PcbDoc hash the plan was made against",
                         if_hash=if_hash, planned=planned)
    current = _lower_hash(current_sha256())
    if current != planned:
        raise ReuseError("REUSE_PLAN_STALE", "the target PcbDoc changed since planning; plan again",
                         planned=planned, current=current)
    room_plan = reuse_plan["room_plan"]
    receipt_body = {"receipt": reuse_plan["plan_sha256"], "input_sha256": current,
                    "operations": len(room_plan["operations"]),
                    "instances": [i["instance"] for i in reuse_plan["instances"]]}
    if dry_run:
        return {"status": "dry-run", **receipt_body}
    if reuse_plan.get("empty"):
        return {"status": "unchanged", **receipt_body, "pcb_sha256": current}
    steps: list[dict] = []
    result = _result(bridge.call("pcb.room.apply", {"path": pcb, "expected_sha256": current, "plan": room_plan,
                                                    "allow_replace_owned": True,
                                                    "allow_locked_components": bool(allow_locked)}))
    steps.append({"step": "room", "status": result.get("status"), "applied_count": result.get("applied_count"),
                  "allow_locked_components": bool(allow_locked), "output_sha256": result.get("output_sha256")})
    pour = _result(bridge.call("pcb.maintenance.run", {"path": pcb, "expected_sha256": _lower_hash(current_sha256()),
                                                       "operation": "repour-all"}))
    steps.append({"step": "repour", "status": pour.get("status")})
    check = _result(bridge.call("pcb.room.verify", {"path": pcb, "plan": room_plan}))
    steps.append({"step": "verify", "passed": check.get("passed"), "difference_count": check.get("difference_count")})
    if not check.get("passed"):
        raise ReuseError("REUSE_VERIFY_FAILED", "the placed block does not read back as planned", steps=steps,
                         differences=(check.get("differences") or [])[:16])
    silk = [row for inst in reuse_plan["instances"] for row in inst.get("silk") or []]
    if silk:
        placed = _result(bridge.call("pcb.silkscreen.apply", {"path": pcb, "expected_sha256": _lower_hash(current_sha256()),
                                                               "placements": silk}))
        steps.append({"step": "silk", "status": placed.get("status"), "placements": len(silk)})
    return {"status": "applied", **receipt_body, "steps": steps, "pcb_sha256": _lower_hash(current_sha256())}


def format_plan(value: dict) -> list[str]:
    lines = [f"reuse plan {value['plan_sha256'][:19]}: {'empty (nothing to do)' if value.get('empty') else 'changes'}"]
    for inst in value["instances"]:
        moved = ", ".join(f"{k}->{v}" for k, v in sorted(inst["designators"].items(), key=lambda kv: _designator_key(kv[0])))
        renamed = ", ".join(f"{k}->{v}" for k, v in sorted(inst["nets"].items()) if k != v) or "none"
        lines.append(f"  {inst['instance']}: at {inst['at_nm']} rot {inst['rotation']}  parts {moved}  nets {renamed}")
    lines.append(f"  book: {'changes' if value['book_changed'] else 'unchanged'}; room operations: "
                 f"{len(value['room_plan']['operations'])}")
    for conflict in value.get("conflicts") or []:
        lines.append(f"  CONFLICT {conflict['code']}: {json.dumps({k: v for k, v in conflict.items() if k != 'code'})}")
    return lines


def load_json(path: str | Path) -> dict:
    return json.loads(Path(path).read_text())


def write_json(path: str | Path, value: Any) -> None:
    Path(path).write_text(json.dumps(value, indent=1, sort_keys=True) + "\n")


Log = Callable[[str], None]
