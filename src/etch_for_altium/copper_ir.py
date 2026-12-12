from __future__ import annotations

"""Copper as desired state (preview): per-net route resources, a geometry normalizer, scoped selection and a
three-way plan (last applied / desired / actual).

Address: ``pcb.copper.net["<net>"]``. A resource holds the net's normalized members (tracks, arcs, vias with
layer and width) and a summary (length per layer, counts, member hash). Normalization makes editor-only
changes produce the same hash: a track split into collinear pieces, a split arc, reordered members, reversed
endpoints and volatile object ids. The plan is output only; nothing here writes Altium.
"""

from collections import Counter, defaultdict
import hashlib
import json
import math
import os
import re
from typing import Any, Iterable

from .design_merkle import qualified_hash
from .etch_daily import InputError

SCHEMA = "org.etch.pcb-copper-net"
PLAN_SCHEMA = "org.etch.pcb-copper-plan"
VERSION = 1
SCOPE = "pcb.copper"
DEFAULT_GRID_NM = 10
ANGLE_GRID_UDEG = 1000
FULL_TURN_UDEG = 360_000_000
RESOLUTIONS = ("adopt", "revert")

#: CTXHOLE1: fixed layers a board may show under another display name (board S shows the Multi-Layer as "MultiLayer");
#: keys are the name without spaces/hyphens, lower case (RenderLayerResolver.NameKey). Copper layers are never mapped:
#: renamed copper (L1..L4) keeps the name the context layers and rules tables use.
FIXED_LAYER_ALIASES = {"multilayer": "Multi-Layer"}


def canonical_layer(name: Any) -> Any:
    """The canonical spelling of a fixed layer name ("MultiLayer", "Multi Layer" -> "Multi-Layer"); anything else as is."""
    if not isinstance(name, str):
        return name
    return FIXED_LAYER_ALIASES.get(name.replace(" ", "").replace("-", "").lower(), name)


def canonical_layers(row: dict[str, Any]) -> dict[str, Any]:
    """A context table row with its layer column (and a pad's per-layer ``layers`` entries) in canonical spelling."""
    if "layer" in row:
        row["layer"] = canonical_layer(row["layer"])
    if isinstance(row.get("layers"), list):
        row["layers"] = [[canonical_layer(e[0]), *e[1:]] if isinstance(e, list) and e else e for e in row["layers"]]
    return row
_ADDRESS = re.compile(r'^pcb\.copper\.net\[("(?:[^"\\]|\\.)*")\]$')


class CopperInputError(InputError):
    """A refused copper input with a stable product code (CLI and MCP error envelopes read ``code``)."""


def address(net: str) -> str:
    return "pcb.copper.net[" + json.dumps(net, ensure_ascii=False) + "]"


def parse_address(value: str) -> str:
    match = _ADDRESS.match(value.strip()) if isinstance(value, str) else None
    if not match:
        raise CopperInputError("SELECT_ADDRESS_INVALID",
                               f'not a copper address: {value!r} (use pcb.copper or pcb.copper.net["<net>"])')
    net = json.loads(match.group(1))
    if not net:
        raise CopperInputError("SELECT_ADDRESS_INVALID", "copper address names an empty net")
    return net


def parse_select(select: Iterable[str] | str | None) -> list[str] | None:
    """Net names selected, or None for the whole ``pcb.copper`` scope."""
    if select is None:
        return None
    items = [select] if isinstance(select, str) else list(select)
    if not items:
        raise CopperInputError("SELECT_EMPTY", "select needs at least one address")
    if any(isinstance(item, str) and item.strip() == SCOPE for item in items):
        return None
    names: list[str] = []
    seen: set[str] = set()
    for item in items:
        name = parse_address(item)
        if _fold(name) not in seen:  # Altium net names are case-insensitive
            seen.add(_fold(name))
            names.append(name)
    return names


def _fold(net: str) -> str:
    return net.upper()


def resolve_nets(names: Iterable[str], available: Iterable[str]) -> tuple[list[str], list[str]]:
    """Map selected net names onto the board's canonical names case-insensitively: (canonical, missing).

    Two board nets that differ only by case make a selection that hits both ambiguous (SELECT_AMBIGUOUS)."""
    by_fold: dict[str, set[str]] = defaultdict(set)
    for net in available:
        by_fold[_fold(net)].add(net)
    canonical: list[str] = []
    missing: list[str] = []
    for name in names:
        matches = sorted(by_fold.get(_fold(name), ()))
        if len(matches) > 1:
            raise CopperInputError("SELECT_AMBIGUOUS", f"net names differ only by case: {', '.join(matches)}")
        if matches:
            if matches[0] not in canonical:
                canonical.append(matches[0])
        else:
            missing.append(name)
    return canonical, missing


def _round(value: float, grid: int) -> int:
    return int(math.floor(value / grid + 0.5)) * grid


def _point(value: Iterable[float], grid: int) -> tuple[int, int]:
    x, y = value
    return _round(x, grid), _round(y, grid)


def _angle(value: float) -> int:
    return _round(value, ANGLE_GRID_UDEG) % FULL_TURN_UDEG


def _arc_point(center: tuple[int, int], radius: int, angle_udeg: int, grid: int) -> tuple[int, int]:
    rad = math.radians(angle_udeg / 1_000_000)
    return _point((center[0] + radius * math.cos(rad), center[1] + radius * math.sin(rad)), grid)


def _canonical(member: dict[str, Any], grid: int) -> dict[str, Any] | None:
    # Every length is grid-rounded, sizes too (B23): AD26 stores coords of 2.54 nm, so a written 400000 nm width
    # reads back as 399999 nm; a raw size made every native readback differ from its desired member.
    kind = member.get("kind")
    _refuse_foreign_tent(member)
    if kind == "track":
        a, b = sorted((_point(member["start_nm"], grid), _point(member["end_nm"], grid)))
        return {"kind": "track", "layer": member["layer"], "width_nm": _round(member["width_nm"], grid),
                "start_nm": list(a), "end_nm": list(b)}
    if kind == "arc":
        start = _angle(member["start_angle_udeg"]); end = _angle(member["end_angle_udeg"])
        full = start == end and member["start_angle_udeg"] != member["end_angle_udeg"]
        return {"kind": "arc", "layer": member["layer"], "width_nm": _round(member["width_nm"], grid),
                "center_nm": list(_point(member["center_nm"], grid)), "radius_nm": _round(member["radius_nm"], grid),
                "start_angle_udeg": 0 if full else start, "end_angle_udeg": FULL_TURN_UDEG if full else end}
    if kind == "via":
        out = {"kind": "via", "at_nm": list(_point(member["at_nm"], grid)), "diameter_nm": _round(member["diameter_nm"], grid),
               "hole_diameter_nm": _round(member["hole_diameter_nm"], grid),
               "start_layer": member.get("start_layer"), "stop_layer": member.get("stop_layer")}
        # TENT-1: solder-mask tenting per side. False (Altium's default, untented) is not written, so an IR without
        # the fields and a pull of untented vias hash exactly as before; true is part of the member and its hash.
        for side in TENT_FIELDS:
            if _tent(member, side):
                out[side] = True
        return out
    return None


TENT_FIELDS = ("tent_top", "tent_bottom")


def _tent(member: dict[str, Any], side: str) -> bool:
    value = member.get(side, False)
    if not isinstance(value, bool):
        raise CopperInputError("COPPER_VIA_TENT_INVALID", f"via {side} must be true or false, got {value!r}")
    return value


def _refuse_foreign_tent(member: dict[str, Any]) -> None:
    if member.get("kind") != "via" and any(side in member for side in TENT_FIELDS):
        raise CopperInputError("COPPER_VIA_TENT_INVALID", f"{member.get('kind')}: tent_top/tent_bottom apply to vias only")


def _sweep(arc: dict[str, Any]) -> int:
    return (arc["end_angle_udeg"] - arc["start_angle_udeg"]) % FULL_TURN_UDEG or FULL_TURN_UDEG


def _endpoints(member: dict[str, Any], grid: int) -> list[tuple[int, int]]:
    if member["kind"] == "track":
        return [tuple(member["start_nm"]), tuple(member["end_nm"])]
    if member["kind"] == "arc":
        if _sweep(member) == FULL_TURN_UDEG:
            return []
        center = tuple(member["center_nm"])
        return [_arc_point(center, member["radius_nm"], member["start_angle_udeg"], grid),
                _arc_point(center, member["radius_nm"], member["end_angle_udeg"], grid)]
    return []


def _collinear_through(p: tuple[int, int], q: tuple[int, int], r: tuple[int, int], tolerance: int) -> bool:
    dx, dy = r[0] - p[0], r[1] - p[1]
    length = math.hypot(dx, dy)
    if length == 0:
        return False
    distance = abs(dx * (q[1] - p[1]) - dy * (q[0] - p[0])) / length
    return distance <= tolerance and (q[0] - p[0]) * (r[0] - q[0]) + (q[1] - p[1]) * (r[1] - q[1]) > 0


def _merge_once(members: list[dict[str, Any]], grid: int, sources: list[list[int]] | None = None) -> bool:
    """One merge of two touching pieces. ``sources`` (PULLTINY1), when given, runs parallel to ``members``: the native
    segment indexes each member was built from; the merged member gets the union."""
    index: dict[tuple[str, tuple[int, int]], list[int]] = defaultdict(list)
    vias = {tuple(m["at_nm"]) for m in members if m["kind"] == "via"}
    for position, member in enumerate(members):
        for point in _endpoints(member, grid):
            index[(member["layer"], point)].append(position)
    for (layer, point), positions in index.items():
        if len(positions) != 2 or positions[0] == positions[1] or point in vias:
            continue
        a, b = members[positions[0]], members[positions[1]]
        if a["kind"] != b["kind"] or a["width_nm"] != b["width_nm"]:
            continue
        if a["kind"] == "track":
            p = tuple(a["end_nm"]) if tuple(a["start_nm"]) == point else tuple(a["start_nm"])
            r = tuple(b["end_nm"]) if tuple(b["start_nm"]) == point else tuple(b["start_nm"])
            if not _collinear_through(p, point, r, grid):
                continue
            s, e = sorted((p, r))
            merged = {**a, "start_nm": list(s), "end_nm": list(e)}
        else:
            if a["center_nm"] != b["center_nm"] or a["radius_nm"] != b["radius_nm"]:
                continue
            if a["end_angle_udeg"] % FULL_TURN_UDEG == b["start_angle_udeg"]:
                first, second = a, b
            elif b["end_angle_udeg"] % FULL_TURN_UDEG == a["start_angle_udeg"]:
                first, second = b, a
            else:
                continue
            if _sweep(first) + _sweep(second) > FULL_TURN_UDEG:
                continue
            full = _sweep(first) + _sweep(second) == FULL_TURN_UDEG
            merged = {**first, "start_angle_udeg": 0 if full else first["start_angle_udeg"],
                      "end_angle_udeg": FULL_TURN_UDEG if full else second["end_angle_udeg"]}
        keep = [m for i, m in enumerate(members) if i not in positions]
        members[:] = keep + [merged]
        if sources is not None:
            joined = sorted(sources[positions[0]] + sources[positions[1]])
            sources[:] = [s for i, s in enumerate(sources) if i not in positions] + [joined]
        return True
    return False


def _sort_key(member: dict[str, Any]) -> str:
    return json.dumps(member, sort_keys=True, separators=(",", ":"))


def member_id(address_: str, member: dict[str, Any]) -> str:
    """Stable id of one canonical IR member: ``<net address>/<kind>:<12 hex of its canonical form>``."""
    digest = hashlib.sha256(_sort_key(member).encode("utf-8")).hexdigest()[:12]
    return f"{address_}/{member['kind']}:{digest}"


def _on_track(track: dict[str, Any], point: tuple[int, int], tolerance: int) -> bool:
    (x1, y1), (x2, y2) = track["start_nm"], track["end_nm"]
    dx, dy = x2 - x1, y2 - y1
    length = math.hypot(dx, dy)
    if length == 0:
        return math.hypot(point[0] - x1, point[1] - y1) <= tolerance
    if abs(dx * (point[1] - y1) - dy * (point[0] - x1)) / length > tolerance:
        return False
    along = (dx * (point[0] - x1) + dy * (point[1] - y1)) / length
    return -tolerance <= along <= length + tolerance


def _track_length(track: dict[str, Any]) -> float:
    return math.dist(track["start_nm"], track["end_nm"])


def contained_tracks(members: Iterable[dict[str, Any]], grid_nm: int = DEFAULT_GRID_NM) -> list[tuple[dict[str, Any], dict[str, Any]]]:
    """(outer, inner) pairs of canonical members of one net: a track whose both ends lie on a LONGER track of the
    same layer and width (BATCH-FIX6). The native write keeps only one of them, so the readback misses the inner
    one (COPPER_APPLY_VERIFY_FAILED); plan-copper refuses such a desired state and compile_routes drops the inner."""
    tracks = [m for m in members if m.get("kind") == "track"]
    pairs = []
    for inner in tracks:
        for outer in tracks:
            if outer is inner or outer["layer"] != inner["layer"] or outer["width_nm"] != inner["width_nm"]:
                continue
            if _track_length(outer) > _track_length(inner) and all(
                    _on_track(outer, tuple(point), grid_nm) for point in (inner["start_nm"], inner["end_nm"])):
                pairs.append((outer, inner))
                break
    return pairs


def drop_contained(members: list[dict[str, Any]], grid_nm: int = DEFAULT_GRID_NM) -> tuple[list[dict[str, Any]], int]:
    """The members without every track contained in a longer same-layer, same-width track, and the count dropped."""
    inner = {id(pair[1]) for pair in contained_tracks(members, grid_nm)}
    return [m for m in members if id(m) not in inner], len(inner)


def refuse_contained(index: dict[str, dict[str, Any]], side: str = "desired",
                     actual: dict[str, dict[str, Any]] | None = None) -> None:
    """COPPER_TRACK_CONTAINED on the first net of ``index`` that holds a track inside a longer same-net,
    same-layer, same-width track; the message names both member ids (fix: delete the inner track). With
    ``actual`` (the board index), contained tracks that are already on the board are named with their board
    coordinates; the fix stays the same whichever track is on the board: keep only the longer one in the desired
    file (AUTH1B, BENCH1R-6F, AUTH1FIX2 N3)."""
    for addr in sorted(index):
        resource = index[addr]
        pairs = contained_tracks(resource["members"], resource.get("grid_nm", DEFAULT_GRID_NM))
        if pairs:
            outer, inner = pairs[0]
            message = (f"--{side} {addr}: track {member_id(addr, inner)} lies inside the longer track "
                       f"{member_id(addr, outer)} (same layer {inner['layer']}, width {inner['width_nm']} nm); "
                       f"Altium keeps only one of them. Fix: delete track {member_id(addr, inner)} "
                       f"({len(pairs)} contained track(s) in this net)")
            board = {member_id(addr, m) for m in ((actual or {}).get(addr) or {}).get("members", [])}
            on_board = _unique([m for pair in pairs for m in pair if member_id(addr, m) in board])
            if on_board:
                pointers = "; ".join(f"{member_id(addr, m)} {m['layer']} {tuple(m['start_nm'])}->{tuple(m['end_nm'])} nm"
                                     for m in on_board)
                message += (f". {len(on_board)} of these track(s) already exist on the board ({pointers}); "
                            f"keep only the longer track {member_id(addr, outer)} in the desired file")
            raise CopperInputError("COPPER_TRACK_CONTAINED", message)


def _unique(members: list[dict[str, Any]]) -> list[dict[str, Any]]:
    seen: set[int] = set(); out = []
    for member in members:
        if id(member) not in seen:
            seen.add(id(member)); out.append(member)
    return out


def _native_length(segment: dict[str, Any]) -> int:
    if segment.get("kind") == "track":
        return int(round(math.dist(segment["start_nm"], segment["end_nm"])))
    if segment.get("kind") == "arc":
        sweep = (segment["end_angle_udeg"] - segment["start_angle_udeg"]) % FULL_TURN_UDEG or FULL_TURN_UDEG
        return int(round(segment["radius_nm"] * math.radians(sweep / 1_000_000)))
    return 0


def _offset(member: dict[str, Any], piece: dict[str, Any]) -> int:
    """Largest distance (nm) of a folded piece's canonical end points from the member it was folded into: 0 for arcs
    (same circle by construction), the perpendicular/end distance for tracks."""
    if member["kind"] != "track":
        return 0
    (x1, y1), (x2, y2) = member["start_nm"], member["end_nm"]
    dx, dy = x2 - x1, y2 - y1; length2 = dx * dx + dy * dy
    worst = 0.0
    for px, py in (piece["start_nm"], piece["end_nm"]):
        t = 0.0 if length2 == 0 else max(0.0, min(1.0, ((px - x1) * dx + (py - y1) * dy) / length2))
        worst = max(worst, math.hypot(px - (x1 + t * dx), py - (y1 + t * dy)))
    return int(math.ceil(worst))


#: PULLTINY1: reasons a native piece is not its own member in the pull.
FOLD_REASONS = {"track": "folded_collinear_track", "arc": "folded_contiguous_arc"}


def _fold_rows(net: str, segments: list[dict[str, Any]], kept: list[int], canonical: list[dict[str, Any]],
               members: list[dict[str, Any]], sources: list[list[int]], grid: int) -> list[dict[str, Any]]:
    """One row per native piece that the pull folded into a longer member (PULLTINY1): its native position in the
    net's route row, kind, layer, net, native length, raw geometry, the member id it is now part of and the largest
    offset of its end points from that member. ``covered`` is false when that offset exceeds the grid (a chain of
    near-collinear pieces drifted); ``joint_lost`` is true when it exceeds half the member's width, i.e. a piece end
    lies outside the member's copper and a joint the piece made may be gone."""
    rows = []
    for member, source in zip(members, sources):
        if len(source) < 2:
            continue
        into = member_id(address(net), member)
        for position in source:
            native = segments[kept[position]]; piece = canonical[position]
            offset = _offset(member, piece)
            geometry = ({k: native[k] for k in ("start_nm", "end_nm")} if native["kind"] == "track" else
                        {k: native[k] for k in ("center_nm", "radius_nm", "start_angle_udeg", "end_angle_udeg")})
            rows.append({"native_index": kept[position], "kind": native["kind"], "layer": native["layer"], "net": net,
                         "length_nm": _native_length(native), "width_nm": native.get("width_nm"), **geometry,
                         "reason": FOLD_REASONS[native["kind"]], "into": into, "offset_nm": offset,
                         "covered": offset <= grid, "joint_lost": offset * 2 > member["width_nm"]})
    return sorted(rows, key=lambda r: r["native_index"])


def normalize(segments: Iterable[dict[str, Any]], grid_nm: int = DEFAULT_GRID_NM,
              folded: list[dict[str, Any]] | None = None, net: str = "") -> tuple[list[dict[str, Any]], int]:
    """Canonical members of one net plus the count of footprint-owned primitives left out.

    Rounds coordinates to ``grid_nm``, orders track endpoints, normalizes arc angles, merges collinear touching
    tracks (and contiguous arcs) of equal layer and width where nothing else meets the joint, and sorts. Only vias
    and other members block a joint: pads do not block the join (a stub meeting a pad centre merges with its
    collinear neighbour)."""
    if not isinstance(grid_nm, int) or grid_nm < 1:
        raise CopperInputError("GRID_INVALID", "grid_nm must be a positive integer")
    segments = list(segments)
    members: list[dict[str, Any]] = []; owned = 0; kept: list[int] = []
    for position, segment in enumerate(segments):
        if (segment.get("altium") or {}).get("component_key"):
            owned += 1; continue
        canonical = _canonical(segment, grid_nm)
        if canonical is not None:
            members.append(canonical); kept.append(position)
    pieces = [dict(m) for m in members]
    sources: list[list[int]] | None = [[i] for i in range(len(members))] if folded is not None else None
    while _merge_once(members, grid_nm, sources):
        pass
    if folded is not None and sources is not None:
        folded.extend(_fold_rows(net, segments, kept, pieces, members, sources, grid_nm))
    return sorted(members, key=_sort_key), owned


def summary(members: list[dict[str, Any]]) -> dict[str, Any]:
    length: dict[str, float] = defaultdict(float)
    for member in members:
        if member["kind"] == "track":
            length[member["layer"]] += math.dist(member["start_nm"], member["end_nm"])
        elif member["kind"] == "arc":
            length[member["layer"]] += member["radius_nm"] * math.radians(_sweep(member) / 1_000_000)
    counts = Counter(member["kind"] for member in members)
    return {"length_nm": {layer: int(round(value)) for layer, value in sorted(length.items())},
            "track_count": counts["track"], "arc_count": counts["arc"], "via_count": counts["via"],
            "hash": qualified_hash(sorted(members, key=_sort_key))}


def net_resource(net: str, segments: Iterable[dict[str, Any]], grid_nm: int = DEFAULT_GRID_NM,
                 folded: list[dict[str, Any]] | None = None) -> dict[str, Any]:
    members, owned = normalize(segments, grid_nm, folded, net)
    resource = {"schema": SCHEMA, "version": VERSION, "address": address(net), "net": net, "grid_nm": grid_nm,
                "members": members, "summary": summary(members)}
    if owned:
        resource["footprint_owned_excluded"] = owned
    return resource


def from_route_rows(rows: Iterable[dict[str, Any]], select: Iterable[str] | str | None = None,
                    grid_nm: int = DEFAULT_GRID_NM, folded: list[dict[str, Any]] | None = None) -> dict[str, Any]:
    """Copper resources from ``[{"net": name, "segments": [...]}]`` rows (scoped pull or snapshot routes).
    ``folded`` (PULLTINY1), when given, receives one row per native piece folded into a longer member."""
    names = parse_select(select)
    by_net: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for row in rows:
        by_net[row.get("net") or row.get("net_name") or ""].extend(row.get("segments") or [])
    wanted, missing = (sorted(by_net), []) if names is None else resolve_nets(names, by_net)
    resources = [net_resource(name, by_net[name], grid_nm, folded) for name in wanted]
    return {"scope": SCOPE, "resources": resources, "missing": [address(name) for name in missing]}


def from_collections(collections: dict[str, list[dict[str, Any]]], select: Iterable[str] | str | None = None,
                     grid_nm: int = DEFAULT_GRID_NM) -> dict[str, Any]:
    """Copper resources from a design.pcb.pull bundle's collections (routes + nets)."""
    names = {row["address"]: row.get("spec", {}).get("net_name", "") for row in collections.get("nets", [])}
    rows = [{"net": names.get("pcb/net/" + route["address"].removeprefix("pcb/route/"), ""),
             "segments": route.get("segments", [])} for route in collections.get("routes", [])]
    return from_route_rows([row for row in rows if row["net"]], select, grid_nm)


INPUT_SHAPES = "{resources: [...]}, the pull-copper reply as written ({copper: {resources}}) or a resource list"


def stored_form(value: Any, side: str = "input") -> Any:
    """G3: accept a design.pcb.pull reply as stored, not only the normalized one. Unwraps the spill shape of a reply
    over 32 KiB (``result_file.local_path``, no inline ``result``), a job envelope (``result``; its ``params.select``
    picks the nets) and a raw reply with ``copper_routes`` (normalized with :func:`pull_reply`, members kept).
    Anything else is returned unchanged."""
    from pathlib import Path
    select: Any = None
    for _ in range(4):
        if not isinstance(value, dict):
            return value
        stored = value.get("result_file")
        if "result" not in value and isinstance(stored, dict) and stored.get("local_path"):
            path = Path(str(stored["local_path"])).expanduser()
            try:
                value = json.loads(path.read_text(encoding="utf-8"))
            except FileNotFoundError:
                raise CopperInputError("COPPER_INPUT_NOT_FOUND", f"--{side}: the stored reply's result_file.local_path "
                                       f"{path} is gone; pull again") from None
            except ValueError as error:
                raise CopperInputError("COPPER_INPUT_INVALID", f"--{side}: stored reply {path}: not JSON ({error})") from None
            continue
        if isinstance(value.get("result"), dict) and not {"resources", "copper", "copper_routes"} & set(value):
            params = value.get("params")
            select = params.get("select") if isinstance(params, dict) and params.get("select") else select
            value = value["result"]
            continue
        if "copper_routes" in value:
            return pull_reply(value, select, members=True)
        return value
    return value


def _rows(value: Any, side: str = "input") -> list[dict[str, Any]]:
    """The resource rows of a copper input (COPPER-MAP2 B28): a bundle ``{resources}``, the ``etch pull --scope
    pcb.copper --members`` reply as written (``copper.resources``), a list or an address map. Anything else is
    COPPER_INPUT_INVALID naming the option, never a traceback. A stored pull reply is normalized first
    (:func:`stored_form`)."""
    value = stored_form(value, side)
    if isinstance(value, dict) and isinstance(value.get("copper"), dict) and "resources" in value["copper"]:
        value = value["copper"]
    elif isinstance(value, dict) and "resources" not in value and ("copper" in value or "status" in value):
        raise CopperInputError("COPPER_INPUT_INVALID", f"--{side}: a reply without copper resources; pull with "
                               "--scope pcb.copper --members and pass that reply")
    if isinstance(value, dict) and "resources" in value:
        value = value["resources"]
    if isinstance(value, dict):
        value = list(value.values())
    if not isinstance(value, list) or not all(isinstance(row, dict) for row in value):
        raise CopperInputError("COPPER_INPUT_INVALID", f"--{side}: not copper resources; expected {INPUT_SHAPES}")
    return value


def _index(resources: Any, side: str = "input") -> dict[str, dict[str, Any]]:
    if resources is None:
        return {}
    resources = _rows(resources, side)
    out: dict[str, dict[str, Any]] = {}
    for resource in resources:
        if resource.get("schema") != SCHEMA:
            raise CopperInputError("COPPER_RESOURCE_INVALID", f"not an {SCHEMA} resource: {resource.get('address')}")
        if resource["address"] in out:  # R2: never collapse two fragments silently (the later one used to win)
            raise CopperInputError("COPPER_ADDRESS_DUPLICATE",
                                   f"--{side}: two resources share address {resource['address']} "
                                   f"({len(out[resource['address']]['members'])} and {len(resource.get('members') or [])} "
                                   "members); merge them into one resource")
        out[resource["address"]] = _renormalize(resource)
    return out


def _renormalize(resource: dict[str, Any]) -> dict[str, Any]:
    """The resource with its members run through the pull normalizer again, so a hand-written or LLM-edited
    desired state (split pieces, reversed endpoints, any order) plans like the pulled one. Pulled members are
    already canonical, so this is a no-op for them. Unknown member kinds fail instead of being dropped."""
    grid = resource.get("grid_nm", DEFAULT_GRID_NM)
    members = resource.get("members")
    if not isinstance(members, list):
        raise CopperInputError("COPPER_RESOURCE_INVALID", f"{resource.get('address')}: members must be a list (a summary-only pull? pull with members)")
    for member in members:
        if not isinstance(member, dict) or member.get("kind") not in ("track", "arc", "via"):
            raise CopperInputError("COPPER_RESOURCE_INVALID",
                                   f"{resource.get('address')}: member kind must be track, arc or via")
    try:
        normalized, owned = normalize(members, grid)
    except CopperInputError as error:
        if error.code == "COPPER_VIA_TENT_INVALID":
            raise  # TENT-1: the named member error keeps its code
        raise CopperInputError("COPPER_RESOURCE_INVALID", f"{resource.get('address')}: bad member field {error}") from error
    except (KeyError, TypeError, ValueError) as error:
        raise CopperInputError("COPPER_RESOURCE_INVALID", f"{resource.get('address')}: bad member field {error}") from error
    if owned:
        raise CopperInputError("COPPER_RESOURCE_INVALID",
                               f"{resource.get('address')}: footprint-owned primitives are not copper members")
    return {**resource, "members": normalized}


def _hash(resource: dict[str, Any] | None) -> str | None:
    return None if resource is None else qualified_hash(resource["members"])


def _delta(source: dict[str, Any] | None, target: dict[str, Any] | None) -> dict[str, list[dict[str, Any]]]:
    have = Counter(_sort_key(m) for m in (source or {}).get("members", []))
    want = Counter(_sort_key(m) for m in (target or {}).get("members", []))
    return {"add_members": [json.loads(k) for k in sorted((want - have).elements())],
            "remove_members": [json.loads(k) for k in sorted((have - want).elements())]}


def _refuse_summary_only(actual: Any) -> None:
    """B27: the actual side must be a member pull. A pull without --members carries per-net summaries only and
    cannot be diffed; refuse it by name before any desired/state reading."""
    rows = _rows(actual, "actual")
    bare = [r.get("address") for r in rows if "summary" in r and "members" not in r]
    if bare:
        raise CopperInputError("COPPER_PULL_SUMMARY_ONLY",
                               f"the actual copper is a summaries-only pull ({len(bare)} net(s), first {bare[0]}); "
                               "pull again with --members")


def _refused(desired: Any) -> dict[str, list[str]]:
    """R2: address -> refusal codes of a design compile's ``refused`` rows (route.py ROUTE_VERIFY_*). A refused
    route left no copper in ``resources``; that absence is not a request to delete the net's copper."""
    value = stored_form(desired, "desired")
    rows = value.get("refused") if isinstance(value, dict) else None
    out: dict[str, list[str]] = {}
    for row in rows if isinstance(rows, list) else []:
        if isinstance(row, dict) and row.get("net"):
            out.setdefault(address(str(row["net"])), []).append(str(row.get("code") or "ROUTE_REFUSED"))
    return {k: sorted(set(v)) for k, v in out.items()}


def _pad_rows(value: Any, side: str, key: str) -> list[dict[str, str]]:
    """H255: pad-net rows ``{part, pad, net}`` under ``key`` of a dict: ``moved_pads`` (moved-pads input, a bare
    list of rows also accepted) or ``pad_nets`` (an optional section of a desired bundle; a bare list there is the
    copper resources, not pad rows)."""
    if isinstance(value, dict):
        value = value.get(key)
    elif key == "pad_nets":
        return []
    if value is None:
        return []
    if not isinstance(value, list):
        raise CopperInputError("COPPER_INPUT_INVALID", f"--{side}: pad nets must be a list of {{part, pad, net}} rows")
    rows = []
    for row in value:
        if not isinstance(row, dict) or not all(isinstance(row.get(k), str) and row.get(k) for k in ("part", "pad")) \
                or not isinstance(row.get("net"), str):
            raise CopperInputError("COPPER_INPUT_INVALID", f"--{side}: pad net row {row!r}: needs part, pad and net")
        rows.append({"part": row["part"], "pad": row["pad"], "net": row["net"]})
    return rows


def _board_wins(moved_pads: Any, desired: Any) -> tuple[dict[str, list[dict[str, str]]], dict[str, list[dict[str, Any]]]]:
    """H255: (address -> adopted pad rows, address -> disagreeing pad rows). After a place, the pads of a moved part
    carry the board's nets; a drift on such a net (the place re-cut or re-joined copper there) is the board's own
    change, so the board wins without --resolve. A desired ``pad_nets`` row that names another net for a moved pad
    is a real disagreement: both nets keep their conflict. Pads match case-insensitively (MOVEPADS3: the host's
    derived pad names come lower case from the bundle's endpoint addresses)."""
    board = _pad_rows(moved_pads, "moved-pads", "moved_pads")
    want = {(r["part"], r["pad"].casefold()): r["net"]
            for r in _pad_rows(stored_form(desired, "desired"), "desired", "pad_nets")}
    adopted: dict[str, list[dict[str, str]]] = {}; disagree: dict[str, list[dict[str, Any]]] = {}
    for row in board:
        named = want.get((row["part"], row["pad"].casefold()))
        if named is not None and named != row["net"]:
            item = {"part": row["part"], "pad": row["pad"], "board_net": row["net"], "desired_net": named}
            for net in {row["net"], named} - {""}:
                disagree.setdefault(address(net), []).append(item)
        elif row["net"]:
            adopted.setdefault(address(row["net"]), []).append(row)
    return adopted, disagree


#: MOVEPADS2: the placement fields that make a part "moved" between the prior state and the board pull.
PLACEMENT_FIELDS = ("at_nm", "rotation_udeg", "side")


def _placements(value: Any) -> dict[str, dict[str, Any]] | None:
    """MOVEPADS2: part -> placement row from the optional ``components`` section of a copper bundle (the pull as
    written: ``copper.components``; a state file: top-level ``components``). Rows: ``{part, at_nm, rotation_udeg,
    side, pads: [{pad, net}]}`` (pads needed on the board side only). None when the input carries no section."""
    value = stored_form(value, "input")
    if isinstance(value, dict) and isinstance(value.get("copper"), dict) and "components" in value["copper"]:
        value = value["copper"]
    rows = value.get("components") if isinstance(value, dict) else None
    if not isinstance(rows, list):
        return None
    out: dict[str, dict[str, Any]] = {}
    for row in rows:
        if isinstance(row, dict) and isinstance(row.get("part"), str) and row["part"]:
            out[row["part"]] = row
    return out


def derive_moved_pads(actual: Any, last_applied: Any) -> tuple[list[dict[str, str]] | None, dict[str, Any]]:
    """H255/MOVEPADS2: the moved parts' pad nets, derived from data plan-copper already has: a part present in the
    prior state's and the pull's ``components`` whose at_nm, rotation_udeg or side differs moved; a part only in the
    pull was placed (``added_parts``, its pads count like a move's); a part only in the prior state is reported in
    ``removed_parts``. Its pads (with the board's nets) come from the pull. Returns (rows or None, report). None =
    not derivable (a side lacks ``components``); the report names the missing input."""
    board, prior = _placements(actual), _placements(last_applied)
    missing = [name for name, rows in (("actual.components", board), ("prior_state.components", prior)) if rows is None]
    if missing:
        return None, {"source": "none", "missing": missing}
    moved = sorted(part for part in set(board) & set(prior) if _moved(board[part], prior[part]))
    added, removed = sorted(set(board) - set(prior)), sorted(set(prior) - set(board))  # MOVEPADS6 (MEDIUM-1)
    rows = [{"part": part, "pad": str(pad.get("pad")), "net": str(pad.get("net") or "")}
            for part in moved + added for pad in board[part].get("pads") or [] if isinstance(pad, dict) and pad.get("pad")]
    return rows, {"source": "derived", "moved_parts": moved, "added_parts": added, "removed_parts": removed}


def _placement_value(field: str, value: Any) -> Any:
    """MOVEPADS6 (LOW-1): comparable form of a placement field: rotation mod 360e6 udeg, at_nm as rounded ints."""
    try:
        if field == "rotation_udeg":
            return round(float(value)) % 360_000_000
        if field == "at_nm":
            return tuple(round(float(v)) for v in value)
    except (TypeError, ValueError):
        pass
    return value


def _moved(board: dict[str, Any], prior: dict[str, Any]) -> bool:
    """MOVEPADS6 (LOW-1): a placement field differs; a field missing on either side is unknown, not a move."""
    return any(_placement_value(k, board[k]) != _placement_value(k, prior[k])
               for k in PLACEMENT_FIELDS if board.get(k) is not None and prior.get(k) is not None)


def accepted_hash(desired: Any) -> str | None:
    """Hash of the desired bundle's ``accepted_drc`` waiver set (order-free), None when it has none. Part of the plan
    inputs, so a waiver added, removed or edited after planning makes the plan stale (BATCHA R3)."""
    rows = desired.get("accepted_drc") if isinstance(desired, dict) else None
    if not rows:
        return None
    return qualified_hash({"accepted_drc": sorted(json.dumps(row, sort_keys=True) for row in rows)})


def plan(desired: Any, actual: Any, last_applied: Any = None,
         resolutions: dict[str, str] | None = None, moved_pads: Any = None) -> dict[str, Any]:
    """Three-way copper plan. Output only; no write happens here.

    A net absent from desired and from last applied is unmanaged and ignored. Any actual copper that differs
    from last applied (out-of-band edit) or that was never applied is a ``drift`` op with choices adopt
    (desired := actual) or revert (Altium := desired); it is never silent, and the plan is not applicable while
    a drift op has no resolution.

    ``moved_pads`` (H255): the pad nets of the parts a place moved, as the board has them after the place. A drift
    on one of those nets plans as "board wins" only where desired is unchanged on that net: the board's copper is
    adopted into the state (state_refresh when desired equals it, else a drift resolved ``adopt`` with
    ``board_wins``; IR-only, never a board write), reported in ``adopted_pad_nets``. When desired changed too, the
    drift stays a conflict (--resolve) and names the moved pads in ``board_wins_candidate``. A desired ``pad_nets``
    row naming another net for such a pad keeps the conflict (reason ``pad_net_disagreement``). An explicit
    resolution still wins."""
    _refuse_summary_only(actual)
    d, a, last = _index(desired, "desired"), _index(actual, "actual"), _index(last_applied, "prior-state")
    refuse_contained(d, actual=a)
    resolutions = dict(resolutions or {})
    for key, value in resolutions.items():
        if value not in RESOLUTIONS:
            raise CopperInputError("RESOLUTION_INVALID", f"{key}: resolution must be adopt or revert")
    ops: list[dict[str, Any]] = []; counts: Counter[str] = Counter()
    if moved_pads is None:  # MOVEPADS2: derive the moved parts; an explicit moved_pads is the override
        moved_pads, moved_report = derive_moved_pads(actual, last_applied)
    else:
        moved_report = {"source": "explicit"}
    adopted_pads, disagree_pads = _board_wins(moved_pads, desired)
    adopted_rows: list[dict[str, str]] = []
    refused = _refused(desired)
    for addr in sorted(set(d) | set(last) | set(a) | set(refused)):
        if addr in refused:  # R2: blocked by name; the actual copper stays, no add/update/remove for this net
            ops.append({"op": "blocked", "address": addr, "reason": "route_refused", "codes": refused[addr]})
            counts["blocked"] += 1; resolutions.pop(addr, None); continue
        want, have, was = d.get(addr), a.get(addr), last.get(addr)
        hw, hh, hl = _hash(want), _hash(have), _hash(was)
        if want is None and was is None:
            counts["unmanaged"] += 1; continue
        if hw == hh:
            if hl != hh and addr in adopted_pads and addr not in disagree_pads:
                adopted_rows.extend(adopted_pads[addr])  # H255: desired already carries the board's re-cut
            counts["state_refresh" if hl != hh else "noop"] += 1; continue
        if hh == hl:
            op = "add" if have is None else "remove" if want is None else "update"
            ops.append({"op": op, "address": addr, **_delta(have, want)}); counts[op] += 1; continue
        wins = addr in adopted_pads and addr not in disagree_pads
        reason = ("pad_net_disagreement" if addr in disagree_pads else "unmanaged-actual" if was is None else
                  "conflict" if hw != hl else "out-of-band")
        row: dict[str, Any] = {"op": "drift", "address": addr, "reason": reason, "choices": list(RESOLUTIONS),
                               "actual_vs_last_applied": _delta(was, have), "revert": _delta(have, want)}
        if addr in disagree_pads:
            row["pads"] = disagree_pads[addr]
        choice = resolutions.pop(addr, None)
        if wins and not choice and hw == hl and have is not None:
            # H255 board wins (MOVEPADS6, ruling main 00:49): desired is unchanged on this moved part's pad net, so the
            # board's copper is adopted into the state with NO board write (the drift adopt path, IR-only).
            adopted_rows.extend(adopted_pads[addr])
            row.update(board_wins=True, pads=adopted_pads[addr], resolution="adopt",
                       desired_update={"address": addr, "members_hash": hh})
            ops.append(row); counts["drift"] += 1; counts["board_wins"] += 1; continue
        if wins and hw != hl:  # both sides changed: still a conflict (--resolve); the moved pads are named
            row["board_wins_candidate"] = adopted_pads[addr]
        if choice:
            row["resolution"] = choice
            if choice == "adopt":
                row["desired_update"] = {"address": addr, "members_hash": hh}
        else:
            counts["unresolved"] += 1
        ops.append(row); counts["drift"] += 1
    if resolutions:
        raise CopperInputError("RESOLUTION_UNMATCHED", "resolutions name no drift op: " + ", ".join(sorted(resolutions)))
    inputs = {name: qualified_hash({k: _hash(v) for k, v in rows.items()})
              for name, rows in (("desired", d), ("actual", a), ("last_applied", last))}
    if (waivers := accepted_hash(desired)) is not None:
        inputs["accepted_drc"] = waivers      # only when present: plans without waivers keep their hash
    body = {"schema": PLAN_SCHEMA, "version": VERSION, "inputs": inputs, "ops": ops,
            "counts": dict(sorted(counts.items())), "applicable": counts["unresolved"] == 0,
            "writes": "none (preview: plan output only)",
            # The actual addresses the plan saw plus the ones it adds (no copper yet): design.pcb.copper.apply re-pulls
            # exactly these and requires the same inputs.actual hash, so an added net that got copper since planning is
            # stale, and an empty actual still has a scope (B16: [] skipped the re-pull -> PULL_HASH_MISSING). Outside
            # plan_hash on purpose: a changed list cannot reproduce the hash anyway.
            "actual_scope": sorted(set(a) | {op["address"] for op in ops if op["op"] == "add"})}
    if adopted_rows:  # H255: each pad net the board won, reported (part, pad, net)
        body["adopted_pad_nets"] = sorted(adopted_rows, key=lambda r: (r["part"], r["pad"], r["net"]))
    body["moved_pads"] = moved_report  # MOVEPADS2: explicit, derived (moved_parts) or none (missing inputs)
    body["plan_hash"] = qualified_hash({k: body[k] for k in ("inputs", "ops")})
    return body


def compact_plan(value: dict[str, Any]) -> dict[str, Any]:
    """Plan with member lists replaced by counts (default LLM output; the full plan is one flag away)."""
    def shrink(delta: dict[str, Any]) -> dict[str, int]:
        return {"add": len(delta.get("add_members", [])), "remove": len(delta.get("remove_members", []))}
    ops = []
    for op in value["ops"]:
        row = {k: v for k, v in op.items() if k not in ("add_members", "remove_members", "actual_vs_last_applied", "revert")}
        if op["op"] != "drift":
            row["members"] = shrink(op)
        else:
            row["actual_vs_last_applied"] = shrink(op["actual_vs_last_applied"]); row["revert"] = shrink(op["revert"])
        ops.append(row)
    out = {**{k: v for k, v in value.items() if k not in ("ops", "actual_scope")}, "ops": ops}
    if "actual_scope" in value:
        out["actual_scope_count"] = len(value["actual_scope"])
    return out


def plan_files(desired: str, actual: str, prior_state: str | None = None, resolve: Iterable[str] = (),
               full: bool = False, output: str | None = None, moved_pads: str | None = None) -> dict[str, Any]:
    """One route for `altium-ir plan-copper`, `etch plan-copper` and the etch_plan_copper MCP tool: read the bundles,
    plan, optionally write the full plan to ``output``, return the compact plan (``full`` = member lists)."""
    from pathlib import Path
    resolutions: dict[str, str] = {}
    for item in resolve:
        key, sep, value = str(item).rpartition("=")
        if not sep or not key:
            raise CopperInputError("RESOLUTION_INVALID", f"{item!r}: expected ADDRESS=adopt|revert")
        resolutions[key] = value
    def load(path: str, side: str) -> Any:
        # B28: relative paths resolve against the working directory; a miss names the resolved path and the option.
        resolved = Path(path).expanduser().resolve()
        try:
            text = resolved.read_text(encoding="utf-8")
        except FileNotFoundError:
            raise CopperInputError("COPPER_INPUT_NOT_FOUND", f"--{side} {path}: no file at {resolved} (working "
                                   f"directory {Path.cwd()}, caller folder {os.environ.get('ETCH_CALLER_CWD') or 'unset'}); "
                                   "pass an absolute path") from None
        try:
            return json.loads(text)
        except ValueError as error:
            raise CopperInputError("COPPER_INPUT_INVALID", f"--{side} {resolved}: not JSON ({error}); expected "
                                   f"{INPUT_SHAPES}") from None
    actual_value = load(actual, "actual")
    _refuse_summary_only(actual_value)
    result = plan(load(desired, "desired"), actual_value, load(prior_state, "prior-state") if prior_state else None,
                  resolutions, load(moved_pads, "moved-pads") if moved_pads else None)
    if output:
        Path(output).expanduser().resolve().write_text(json.dumps(result, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    return result if full else compact_plan(result)


def compact_pull(value: dict[str, Any]) -> dict[str, Any]:
    """Scoped pull with members dropped (summary only)."""
    return {**value, "resources": [{k: v for k, v in r.items() if k != "members"} for r in value.get("resources", [])]}


def pull_select(scope: str | None, select: Iterable[str] | None) -> list[str] | None:
    """The design.pcb.pull ``select`` param for a scoped copper pull, or None when no scope was asked for."""
    if scope is None and not select:
        return None
    if scope not in (None, SCOPE):
        raise CopperInputError("SCOPE_UNSUPPORTED", f"pull scope must be {SCOPE}")
    items = list(select or []) or [SCOPE]
    parse_select(items)
    return items


#: UX-1 (CHECKPOINT-LIVE): a selected net with no copper comes back in ``missing`` with no resource; say what to do.
MISSING_HINT = ("the nets in missing have no copper on this board (or no such net): a desired resource for one of them "
                "is planned by plan-copper as an add (all its copper new); check the net name if you expected copper")


#: PULLTINY1: folded-piece rows listed inline in a pull reply; the count is never capped.
FOLD_LIMIT = 200
FOLD_HINT = ("folded_native lists native pieces (tiny or split tracks, split arcs) the pull merged into a longer member; "
             "the board is unchanged and the member covers them within grid_nm; fold_warnings lists rows it does not cover "
             "(COPPER_FOLD_OFFSET) or whose end lies outside the member's copper (COPPER_FOLD_JOINT_LOST): check those")


def fold_report(folded: list[dict[str, Any]], limit: int = FOLD_LIMIT) -> dict[str, Any]:
    """The pull reply's PULLTINY1 fields: ``folded_native_count``, ``folded_native`` (capped at ``limit``,
    ``folded_native_truncated``) and ``fold_warnings`` (rows whose member no longer covers them, never capped)."""
    if not folded:
        return {"folded_native_count": 0}
    warnings = [{"code": "COPPER_FOLD_JOINT_LOST" if row["joint_lost"] else "COPPER_FOLD_OFFSET", **row}
                for row in folded if not row["covered"]]
    return {"folded_native_count": len(folded), "folded_native": folded[:limit],
            "folded_native_truncated": len(folded) > limit, "fold_warnings": warnings, "fold_hint": FOLD_HINT}


def pull_reply(value: dict[str, Any], select: list[str] | None, members: bool = False,
               grid_nm: int = DEFAULT_GRID_NM, full: bool = False) -> dict[str, Any]:
    """Turn design.pcb.pull's raw ``copper_routes`` into normalized copper resources (summary only unless members).

    Compact by default: the board-wide ``dirty_addresses`` list becomes ``dirty_address_count`` (a scoped pull
    asks about a few nets, the list covers the whole board). ``full`` keeps the list and adds members."""
    if "copper_routes" not in value:
        raise CopperInputError("SCOPED_PULL_UNSUPPORTED", "the host plugin returned no copper rows; update the host plugin")
    value = dict(value)
    rows = value.pop("copper_routes"); missing = value.pop("copper_missing", []); value.pop("copper_scope", None)
    folded: list[dict[str, Any]] = []
    copper = from_route_rows(rows, select, grid_nm, folded)
    copper.update(fold_report(folded))
    copper["missing"] = [address(name) for name in missing]
    components = value.pop("copper_components", None)
    if isinstance(components, list):  # MOVEPADS2: placements + pad nets for moved-part derivation in plan-copper
        copper["components"] = components
    if copper["missing"]:
        copper["missing_hint"] = MISSING_HINT
    value["copper"] = copper if members or full else compact_pull(copper)
    if not full and isinstance(value.get("dirty_addresses"), list):
        value["dirty_address_count"] = len(value.pop("dirty_addresses"))
    return value
