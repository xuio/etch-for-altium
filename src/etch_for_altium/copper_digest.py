"""`etch copper digest` / `etch copper freemap`: token-cheap board context for routing lanes (offline, no host).

Inputs are replies as written: a ``pcb.routing.context`` reply (layers, rules, pads of the asked nets, the other nets'
pads as obstacles, ratsnest connections) and optionally the ``etch pull --scope pcb.copper --members`` reply (tracks,
arcs, vias). All geometry is integer nm inside; text output is mm. Every list is capped and a cut is marked.
"""
from __future__ import annotations

import json
import math
import re
from collections import defaultdict
from dataclasses import dataclass, field
from typing import Any

from . import copper_ir

CONTEXT_SCHEMA = "org.etch.pcb-routing-context"
DIGEST_BYTES = 2048
DEFAULT_LIMIT = 40
FREEMAP_COLS = 40
FREEMAP_ROWS = 12
FREEMAP_INTERVALS = 4


class DigestInputError(ValueError):
    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code


def _nm(mm: Any) -> int:
    return int(round(float(mm) * 1_000_000))


def _mm(nm: float) -> str:
    text = f"{nm / 1_000_000:.3f}".rstrip("0").rstrip(".")
    return "0" if text == "-0" else text


def _xy(x: float, y: float) -> str:
    return f"{_mm(x)},{_mm(y)}"


def _table(value: dict, key: str) -> list[dict[str, Any]]:
    block = value.get(key) or {}
    columns = block.get("columns") or []
    return [copper_ir.canonical_layers(dict(zip(columns, row))) for row in block.get("rows") or []]


@dataclass
class Pad:
    ref: str
    net: str
    layer: str
    l: int
    b: int
    r: int
    t: int
    shape: str = "rect"

    @property
    def part(self) -> str:
        return self.ref.split(".", 1)[0]

    @property
    def centre(self) -> tuple[float, float]:
        return (self.l + self.r) / 2, (self.b + self.t) / 2


@dataclass
class Board:
    name: str
    sha: str
    layers: list[tuple[str, str]]
    extent: list[int] | None
    rules: dict[str, list[dict[str, Any]]]
    pads: list[Pad]
    scope_nets: list[str]
    open_rows: list[dict[str, Any]]
    tracks: list[tuple[str, str, int, int, int, int, int]] = field(default_factory=list)
    vias: list[tuple[str, int, int, int, int, str, str]] = field(default_factory=list)
    copper_nets: set[str] = field(default_factory=set)
    #: PADNM1B: pad geometry resolution of the context (2.54 = exact IU columns, 100 = 4-decimal mm)
    pad_resolution_nm: float | None = None

    def nets(self) -> list[str]:
        names = {p.net for p in self.pads if p.net} | self.copper_nets | set(self.scope_nets)
        return sorted(names, key=str.casefold)

    def parts(self) -> dict[str, list[Pad]]:
        out: dict[str, list[Pad]] = defaultdict(list)
        for pad in self.pads:
            out[pad.part].append(pad)
        return dict(sorted(out.items(), key=lambda kv: _natural(kv[0])))


def _natural(text: str) -> list[Any]:
    return [int(t) if t.isdigit() else t.casefold() for t in re.split(r"(\d+)", text)]


def _unwrap(value: Any) -> Any:
    for key in ("value", "result"):
        if isinstance(value, dict) and value.get("schema") != CONTEXT_SCHEMA and isinstance(value.get(key), dict):
            value = value[key]
    return value


def _iu_nm(ctx: dict[str, Any]) -> float | None:
    """PADNM1B: nanometres per IU of a routing.context 1.1.0 reply, None for an older (4-decimal mm) one."""
    v = ctx.get("iu_nm")
    return float(v) if isinstance(v, (int, float)) and not isinstance(v, bool) and v > 0 else None


def _at(row: dict[str, Any], key: str, iu_nm: float | None) -> int:
    """A context value in nm: the exact `<key>_iu` column when present (1.1.0), else the mm column."""
    iu = row.get(f"{key}_iu")
    if iu_nm and isinstance(iu, int) and not isinstance(iu, bool):
        return round(iu * iu_nm)
    return _nm(row.get(key) or 0)


def _pad_box(row: dict[str, Any], iu_nm: float | None = None) -> tuple[int, int, int, int]:
    x, y = _at(row, "x", iu_nm), _at(row, "y", iu_nm)
    sx, sy = _at(row, "size_x", iu_nm), _at(row, "size_y", iu_nm)
    angle = math.radians(float(row.get("rotation") or 0))
    c, s = abs(math.cos(angle)), abs(math.sin(angle))
    hx, hy = round((sx * c + sy * s) / 2), round((sx * s + sy * c) / 2)
    return x - hx, y - hy, x + hx, y + hy


def load(context: Any, copper: Any = None) -> Board:
    """A routing-context reply (+ optional pull-copper reply) -> :class:`Board`; a wrong shape is DIGEST_INPUT_INVALID."""
    ctx = _unwrap(context)
    if not isinstance(ctx, dict) or ctx.get("schema") != CONTEXT_SCHEMA:
        raise DigestInputError("DIGEST_INPUT_INVALID", f"context: not a {CONTEXT_SCHEMA} reply; run "
                               "`etch call pcb.routing.context` and pass its reply as written")
    if str(ctx.get("units", "mm")) != "mm":
        raise DigestInputError("DIGEST_INPUT_INVALID", f"context: units {ctx.get('units')!r}; only mm replies are read")
    pads: dict[str, Pad] = {}
    iu_nm = _iu_nm(ctx)
    for row in _table(ctx, "pads"):
        l, b, r, t = _pad_box(row, iu_nm)
        pads[row["pad"]] = Pad(row["pad"], row.get("net") or "", row.get("layer") or "", l, b, r, t,
                               str(row.get("shape") or "rect"))
    seen: dict[str, int] = defaultdict(int)
    for row in _table(ctx, "obstacles"):
        if row.get("kind") != "pad":
            continue
        ref = str(row.get("ref") or "?")
        box = tuple(_at(row, k, iu_nm) for k in ("l", "b", "r", "t"))
        if ref in pads and (pads[ref].l, pads[ref].b, pads[ref].r, pads[ref].t) == box:
            continue
        seen[ref] += 1
        key = ref if ref not in pads else f"{ref}#{seen[ref]}"
        pads[key] = Pad(ref, row.get("net") or "", row.get("layer") or "", *box)
    area = ctx.get("obstacle_area_mm")
    board = Board(
        name=str(ctx.get("path") or "?").replace("\\", "/").rsplit("/", 1)[-1],
        sha=str(ctx.get("sha256") or "").removeprefix("sha256:")[:8],
        layers=[(r.get("name"), r.get("kind")) for r in _table(ctx, "layers")],
        extent=[_nm(v) for v in area] if isinstance(area, list) and len(area) == 4 else None,
        rules={k: _table(ctx.get("rules") or {}, k) for k in ("clearance", "width", "via", "diff_pair")},
        pads=list(pads.values()), scope_nets=list(ctx.get("nets") or []), open_rows=_table(ctx, "connections"),
        pad_resolution_nm=(iu_nm or 100.0) if pads else None)
    if copper is not None:
        try:
            rows = copper_ir._rows(copper, "copper")
        except copper_ir.CopperInputError as exc:
            raise DigestInputError("DIGEST_INPUT_INVALID", str(exc)) from exc
        for resource in rows:
            net = str(resource.get("net") or "")
            board.copper_nets.add(net)
            grid = int(resource.get("grid_nm") or copper_ir.DEFAULT_GRID_NM)
            for m in resource.get("members") or []:
                if m.get("kind") == "via":
                    x, y = m["at_nm"]
                    board.vias.append((net, x, y, int(m.get("diameter_nm") or 0), int(m.get("hole_diameter_nm") or 0),
                                       str(m.get("start_layer") or ""), str(m.get("stop_layer") or "")))
                elif m.get("kind") in ("track", "arc"):
                    ends = copper_ir._endpoints(m, grid)  # an arc counts as its chord (stated in the docs)
                    (x1, y1), (x2, y2) = ends[0], ends[-1]
                    board.tracks.append((net, str(m.get("layer") or ""), x1, y1, x2, y2, int(m.get("width_nm") or 0)))
    return board


def load_files(context_path: str, copper_path: str | None = None) -> Board:
    def read(path: str) -> Any:
        try:
            with open(path, encoding="utf-8") as handle:
                return json.load(handle)
        except (OSError, json.JSONDecodeError) as exc:
            raise DigestInputError("DIGEST_INPUT_INVALID", f"{path}: {exc}") from exc
    return load(read(context_path), read(copper_path) if copper_path else None)


def _side(pads: list[Pad]) -> str:
    layers = {p.layer for p in pads}
    if "Multi-Layer" in layers:
        return "TH"
    return "B" if layers == {"Bottom Layer"} else "T" if layers <= {"Top Layer"} else "/".join(sorted(layers))


def _net_state(board: Board, net: str) -> str:
    tracks = sum(1 for t in board.tracks if t[0] == net)
    vias = sum(1 for v in board.vias if v[0] == net)
    copper = f"{tracks}t/{vias}v" if net in board.copper_nets else "cu?"
    if net in board.scope_nets:
        opens = sum(1 for r in board.open_rows if r.get("net") == net)
        state = "routed" if opens == 0 else f"open{opens}"
    else:
        state = "open?"
    return f"{copper} {state}"


def _rules_line(board: Board) -> str:
    parts = []
    for kind, fmt in (("clearance", lambda r: f"{r['gap']}mm"),
                      ("width", lambda r: f"{r['min']}/{r['preferred']}/{r['max']}mm"),
                      ("via", lambda r: f"d{r['preferred_d']}/h{r['preferred_hole']}mm"),
                      ("diff_pair", lambda r: f"w{r['preferred_width']}/g{r['preferred_gap']}mm")):
        groups: dict[str, list[str]] = defaultdict(list)
        for row in board.rules.get(kind) or []:
            try:
                groups[f"{fmt(row)}[{row.get('rule')}]"].append(str(row.get("net")))
            except KeyError:
                continue
        if groups:
            parts.append(f"{kind} " + " ".join(f"{k}:{','.join(v)}" for k, v in groups.items()))
    return "; ".join(parts) or "none in the context"


def _cap_lines(lines: list[str], budget: int, hint: str) -> list[str]:
    """Keep whole lines within ``budget`` bytes; a cut ends with a marked ``... +N more`` line."""
    out, used = [], 0
    for index, line in enumerate(lines):
        if used + len(line) + 1 > budget:
            out.append(f"... +{len(lines) - index} more (TRUNCATED; {hint})")
            break
        out.append(line)
        used += len(line) + 1
    return out


def digest(board: Board, max_bytes: int = DIGEST_BYTES) -> str:
    """The ~2 kB board digest: board, layers, rules, parts (pad centroid + side + pad count), nets (pads, state)."""
    head = [f"board {board.name} sha {board.sha or '?'} extent "
            + (f"{_xy(*board.extent[:2])}..{_xy(*board.extent[2:])}mm" if board.extent else "?")
            + (f" pad_res {board.pad_resolution_nm:g}nm" if board.pad_resolution_nm else ""),  # PADNM1B
            "layers " + " ".join(f"{n}({(k or '?')[0].upper()})" for n, k in board.layers),
            "rules " + _rules_line(board)]
    parts = board.parts()
    part_items = [f"{ref}@{_xy(*_centroid(pads))} {_side(pads)} {len(pads)}p" for ref, pads in parts.items()]
    net_items = []
    for net in board.nets():
        pads = sorted((p for p in board.pads if p.net == net), key=lambda p: _natural(p.ref))
        counts: dict[str, int] = {}
        for p in pads:
            counts[p.ref] = counts.get(p.ref, 0) + 1
        refs = " ".join(r if n == 1 else f"{r}x{n}" for r, n in counts.items()) if len(counts) <= 6 \
            else f"{len(pads)} pads"
        net_items.append(f"{net}[{_net_state(board, net)}]: {refs}")
    body = head + [f"parts({len(part_items)}) pose=pad centroid mm: " + "; ".join(part_items)] + \
        [f"nets({len(net_items)}) [Nt/Nv copper, open=ratsnest]:"] + net_items
    footer = "more: --nets A,B | --parts [A,B] | --region X0,Y0,X1,Y1 (mm) | freemap"
    text = "\n".join(_wrap(body)) + "\n" + footer
    if len(text.encode()) <= max_bytes:
        return text
    lines = _cap_lines(_wrap(body), max_bytes - len(footer) - 80, "use --nets/--parts for the rest")
    return "\n".join(lines) + "\n" + footer


def _wrap(lines: list[str], width: int = 160) -> list[str]:
    out = []
    for line in lines:
        while len(line) > width:
            cut = line.rfind("; ", 0, width)
            cut = cut if cut > 0 else width
            out.append(line[:cut + 1])
            line = "  " + line[cut + 2:]
        out.append(line)
    return out


def _centroid(pads: list[Pad]) -> tuple[float, float]:
    return (sum(p.centre[0] for p in pads) / len(pads), sum(p.centre[1] for p in pads) / len(pads))


def _pad_line(p: Pad) -> str:
    return f"{p.ref} {p.net or '-'} {p.layer[:3]} {_xy(*p.centre)} {_mm(p.r - p.l)}x{_mm(p.t - p.b)}"


def query_nets(board: Board, nets: list[str], limit: int = DEFAULT_LIMIT, page: int = 1) -> str:
    known = {n.casefold(): n for n in board.nets()}
    missing = [n for n in nets if n.casefold() not in known]
    if missing:
        raise DigestInputError("DIGEST_UNKNOWN_NET", f"unknown net(s) {', '.join(missing)}; known: "
                               + ", ".join(list(known.values())[:30]))
    lines = []
    for net in (known[n.casefold()] for n in nets):
        lines.append(f"net {net} [{_net_state(board, net)}]")
        for row in board.rules.get("width") or []:
            if row.get("net") == net:
                lines.append(f"  width {row['min']}/{row['preferred']}/{row['max']}mm [{row.get('rule')}]")
        for row in board.rules.get("clearance") or []:
            if row.get("net") == net:
                lines.append(f"  clearance {row['gap']}mm [{row.get('rule')}]")
        lines += ["  pad " + _pad_line(p) for p in sorted(board.pads, key=lambda p: _natural(p.ref)) if p.net == net]
        lines += [f"  open {r['from']}->{r['to']} {_xy(_nm(r['x1']), _nm(r['y1']))}->{_xy(_nm(r['x2']), _nm(r['y2']))}"
                  f" len {r['length']}mm" for r in board.open_rows if r.get("net") == net]
        lines += [f"  track {L[:3]} {_xy(a, b)}->{_xy(c, d)} w{_mm(w)}" for n, L, a, b, c, d, w in board.tracks if n == net]
        lines += [f"  via {_xy(x, y)} d{_mm(d)}/h{_mm(h)}" for n, x, y, d, h, *_ in board.vias if n == net]
    return "\n".join(_cap_rows(lines, limit, page))


def query_parts(board: Board, names: list[str] | None, limit: int = DEFAULT_LIMIT, page: int = 1) -> str:
    parts = board.parts()
    if not names:
        rows = [f"{ref}@{_xy(*_centroid(p))} {_side(p)} {len(p)}p box "
                f"{_xy(min(q.l for q in p), min(q.b for q in p))}..{_xy(max(q.r for q in p), max(q.t for q in p))}"
                for ref, p in parts.items()]
        return "\n".join(_cap_rows(rows, limit, page))
    folded = {k.casefold(): k for k in parts}
    missing = [n for n in names if n.casefold() not in folded]
    if missing:
        raise DigestInputError("DIGEST_UNKNOWN_PART", f"unknown part(s) {', '.join(missing)}")
    lines = []
    for ref in (folded[n.casefold()] for n in names):
        pads = parts[ref]
        lines.append(f"part {ref}@{_xy(*_centroid(pads))} {_side(pads)} {len(pads)}p")
        lines += ["  " + _pad_line(p) for p in sorted(pads, key=lambda p: _natural(p.ref))]
    return "\n".join(_cap_rows(lines, limit, page))


def query_region(board: Board, region: list[int], limit: int = DEFAULT_LIMIT, layer: str | None = None,
                 page: int = 1) -> str:
    x0, y0, x1, y1 = region
    on = (lambda name: True) if not layer else (lambda name: name in (layer, "Multi-Layer"))
    lines = [f"region {_xy(x0, y0)}..{_xy(x1, y1)}mm" + (f" layer {layer}" if layer else "")]
    lines += ["pad " + _pad_line(p) for p in sorted(board.pads, key=lambda p: _natural(p.ref))
              if p.r >= x0 and p.l <= x1 and p.t >= y0 and p.b <= y1 and on(p.layer)]
    for n, L, a, b, c, d, w in board.tracks:
        if max(a, c) + w / 2 >= x0 and min(a, c) - w / 2 <= x1 and max(b, d) + w / 2 >= y0 and min(b, d) - w / 2 <= y1 \
                and on(L):
            lines.append(f"track {n} {L[:3]} {_xy(a, b)}->{_xy(c, d)} w{_mm(w)}")
    lines += [f"via {n} {_xy(x, y)} d{_mm(d)}" for n, x, y, d, *_ in board.vias
              if x + d / 2 >= x0 and x - d / 2 <= x1 and y + d / 2 >= y0 and y - d / 2 <= y1]
    return "\n".join(_cap_rows(lines, limit, page))


def _cap_rows(lines: list[str], limit: int, page: int = 1) -> list[str]:
    """Rows of one page (1-based, `limit` rows each); a cut ends with a `next: --page N` hint."""
    pages = max(1, -(-len(lines) // limit))
    if page < 1 or page > pages:
        raise DigestInputError("ARGUMENT_INVALID", f"--page must be 1..{pages} ({len(lines)} rows, {limit} per page)")
    start = (page - 1) * limit
    out = ([f"page {page}/{pages} rows {start + 1}-{min(start + limit, len(lines))} of {len(lines)}"]
           if page > 1 else []) + lines[start:start + limit]
    rest = len(lines) - start - limit
    if rest > 0:
        out.append(f"... +{rest} more rows (TRUNCATED; next: --page {page + 1}, or raise --limit or narrow the query)")
    return out


# ---- freemap -------------------------------------------------------------------------------------------------------

def _rect_span(y: float, l: int, b: int, r: int, t: int, reach: float) -> tuple[float, float] | None:
    dy = max(b - y, 0, y - t)
    if dy >= reach:
        return None
    half = math.sqrt(reach * reach - dy * dy)
    return l - half, r + half


def _circle_span(y: float, cx: int, cy: int, reach: float) -> tuple[float, float] | None:
    dy = abs(y - cy)
    if dy >= reach:
        return None
    half = math.sqrt(reach * reach - dy * dy)
    return cx - half, cx + half


def _capsule_span(y: float, x1: int, y1: int, x2: int, y2: int, reach: float) -> tuple[float, float] | None:
    spans = [s for s in (_circle_span(y, x1, y1, reach), _circle_span(y, x2, y2, reach)) if s]
    length = math.hypot(x2 - x1, y2 - y1)
    if length > 0:
        nx, ny = -(y2 - y1) / length * reach, (x2 - x1) / length * reach
        poly = [(x1 + nx, y1 + ny), (x2 + nx, y2 + ny), (x2 - nx, y2 - ny), (x1 - nx, y1 - ny)]
        xs = []
        for (ax, ay), (bx, by) in zip(poly, poly[1:] + poly[:1]):
            if (ay - y) * (by - y) <= 0 and ay != by:
                xs.append(ax + (y - ay) * (bx - ax) / (by - ay))
        if xs:
            spans.append((min(xs), max(xs)))
    if not spans:
        return None
    return min(s[0] for s in spans), max(s[1] for s in spans)


def _rule_gap(board: Board, net: str | None) -> int | None:
    gaps = [_nm(r["gap"]) for r in board.rules.get("clearance") or [] if "gap" in r and (not net or r.get("net") == net)]
    return max(gaps) if gaps else None


def freemap(board: Board, layer: str, region: list[int], width: int, clearance: int | None = None,
            net: str | None = None, step: int | None = None) -> str:
    """Legal centreline positions for a ``width`` track of ``net`` on ``layer`` inside ``region``: per row the free
    x intervals (mm) and an ASCII strip (``.`` free, ``#`` blocked). Pads, tracks and vias of other nets block at
    ``clearance`` + width/2 (clearance: given, else the net's (else the largest) context clearance rule)."""
    names = [n for n, _ in board.layers]
    match = next((n for n in names if n.casefold() == layer.casefold()), None)
    prefixed = [n for n in names if n.casefold().startswith(layer.casefold())]
    match = match or (prefixed[0] if len(prefixed) == 1 else None)
    if match is None:
        raise DigestInputError("DIGEST_UNKNOWN_LAYER", f"layer {layer!r} not in the stack: {', '.join(names)}")
    gap = clearance if clearance is not None else _rule_gap(board, net) or _rule_gap(board, None)
    if gap is None:
        raise DigestInputError("DIGEST_INPUT_INVALID", "no clearance rule in the context; pass --clearance")
    x0, y0, x1, y1 = region
    if step is None:
        step = max(50_000, math.ceil((y1 - y0) / (FREEMAP_ROWS - 1) / 50_000) * 50_000)
    rows = int((y1 - y0) // step) + 1
    if rows > FREEMAP_ROWS:
        raise DigestInputError("DIGEST_REGION_TOO_LARGE", f"{rows} rows at step {_mm(step)}mm; at most {FREEMAP_ROWS}: "
                               "raise --step or shrink --region")
    cols = FREEMAP_COLS
    colw = (x1 - x0) / cols
    reach_pad = gap + width / 2
    folded = (net or "").casefold()

    def foreign(name: str) -> bool:
        return not folded or name.casefold() != folded

    lines = [f"freemap {match} region {_xy(x0, y0)}..{_xy(x1, y1)}mm width {_mm(width)}mm clearance {_mm(gap)}mm"
             f" net {net or '-'}; row step {_mm(step)}mm; col {_mm(colw)}mm; '.'=legal centre, '#'=blocked"]
    for i in range(rows):
        y = y1 - i * step  # north row first, like a plan view
        spans = []
        for p in board.pads:
            if p.layer in (match, "Multi-Layer") and foreign(p.net):
                s = _rect_span(y, p.l, p.b, p.r, p.t, reach_pad)
                if s:
                    spans.append(s)
        for n, L, a, b, c, d, w in board.tracks:
            if L == match and foreign(n):
                s = _capsule_span(y, a, b, c, d, gap + width / 2 + w / 2)
                if s:
                    spans.append(s)
        for n, x, vy, dia, _h, start, stop in board.vias:
            if foreign(n) and _via_on(names, match, start, stop):
                s = _circle_span(y, x, vy, gap + width / 2 + dia / 2)
                if s:
                    spans.append(s)
        free = _subtract((x0, x1), spans)
        strip = "".join("." if any(a <= x0 + (k + 0.5) * colw <= b for a, b in free) else "#" for k in range(cols))
        shown = [f"{_mm(a)}-{_mm(b)}" for a, b in free[:FREEMAP_INTERVALS]]
        if len(free) > FREEMAP_INTERVALS:
            shown.append(f"+{len(free) - FREEMAP_INTERVALS}")
        lines.append(f"{_mm(y):>6} {strip} {' '.join(shown) or 'none'}")
    return "\n".join(lines)


def _via_on(names: list[str], layer: str, start: str, stop: str) -> bool:
    if start not in names or stop not in names:
        return True
    lo, hi = sorted((names.index(start), names.index(stop)))
    return lo <= names.index(layer) <= hi


def _subtract(window: tuple[int, int], spans: list[tuple[float, float]]) -> list[tuple[int, int]]:
    """Free closed intervals of ``window`` outside the open blocked spans, rounded inward to 10 um."""
    lo, hi = window
    free, cursor = [], float(lo)
    for a, b in sorted(spans):
        if a > cursor:
            free.append((cursor, min(a, hi)))
        cursor = max(cursor, b)
        if cursor >= hi:
            break
    if cursor < hi:
        free.append((cursor, hi))
    out = []
    for a, b in free:
        a2, b2 = math.ceil(a / 10_000) * 10_000, math.floor(b / 10_000) * 10_000
        if b2 > a2:
            out.append((a2, b2))
    return out


def estimate_tokens(text: str) -> int:
    """A conservative token estimate (bytes / 3.5) used for the size reports and tests."""
    return math.ceil(len(text.encode()) / 3.5)
