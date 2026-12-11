"""Fanout sites (SITE-1): one call per part (and side) plans fanout stubs + vias as copper IR, offline, no Altium.

Patterns: ``dogbone`` (one via row, straight stub out of the pad: leaded/SOIC/QFP), ``alternate`` (fine pitch: two
staggered rows fanned out at 45 degrees so every via clears its neighbours), ``via-array`` (a grid of vias inside an
exposed pad). ``auto`` picks via-array for the EP, alternate where the pin pitch is below via diameter + clearance,
else dogbone. Corners are 45 degree legs joined by tangent arcs (H197).

Reserved sites: every planned stub + via is judged by the copper check (copper_check.check, the same rows as
`etch copper check`) against the context's pads and the other planned sites. A site whose via or stub would make a
Clearance, ViasUnderSMD, HoleToHoleClearance, MinimumSolderMaskSliver or ShortCircuit row is not planned: it is
refused with code FANOUT_SITE_REFUSED naming the pin, the rule (class + rule name) and measured/required. Vias of
the EP array are in their own pad by design (via_in_pad_ok). Tenting is the copper IR via field (TENT-1):
``tent`` none|top|bottom|both|auto (auto tents a via side only where its mask opening would make a sliver).
A via whose mask opening leaves a blocking MinimumSolderMaskSliver row against a pad of any part (SITE-1A11) is first
moved outward along its stub's last leg (50 um steps, at most one via diameter; reply ``moved``) and refused only
when no such position leaves the site clean.
Every length option carries a unit (H169); the reply's lengths are in mm (``*_mm`` keys)."""
from __future__ import annotations

import json
import math
from typing import Any, Iterable

from . import copper_check, copper_ir, drc_rules, etch_routing_paths
from .etch_lengths import parse_length

SCHEMA = "org.etch.pcb-copper-fanout"
VERSION = 1
NM = 1_000_000
PATTERNS = ("auto", "dogbone", "alternate", "via-array")
SIDES = ("W", "E", "S", "N")
NORMAL = {"W": (-1, 0), "E": (1, 0), "S": (0, -1), "N": (0, 1)}
TENTS = ("none", "top", "bottom", "both", "auto")
REFUSE_CLASSES = ("Clearance", "ViasUnderSMD", "HoleToHoleClearance", "MinimumSolderMaskSliver", "ShortCircuit")
LENGTH_OPTIONS = ("via_diameter", "via_hole", "width", "clearance", "ep_pitch", "arc_radius", "mask_expansion",
                  "via_mask_expansion", "mask_sliver", "hole_gap")
DEFAULT_WIDTH_NM = 200_000
DEFAULT_EP_PITCH_NM = 1_000_000


class FanoutError(copper_ir.CopperInputError):
    pass


def _centre(pad: dict[str, Any]) -> tuple[int, int]:
    core = pad["core"]
    if core[0] == "rect":
        l, b, r, t = core[1]
        return (l + r) // 2, (b + t) // 2
    (x1, y1), (x2, y2) = core[1], core[2]
    return (x1 + x2) // 2, (y1 + y2) // 2


def _rows(value: Any) -> list[dict[str, Any]]:
    if isinstance(value, dict) and "columns" in value:
        return [dict(zip(value["columns"], row)) for row in value.get("rows") or []]
    return [r for r in value or [] if isinstance(r, dict)]


def _layer_key(layer: str) -> str:
    return layer.replace(" ", "").replace("-", "").upper()  # Top Layer -> TOPLAYER, Mid-Layer 1 -> MIDLAYER1


def _ev(node: Any, obj: dict[str, Any], box: tuple[int, int, int, int]) -> Any:
    """A Width scope over a box: True, False, 'straddle' (the box crosses an InRegion edge) or 'unknown' (outside
    the subset). and/or follow Kleene logic; unknown wins over straddle."""
    op = node[0]
    if op == "region":
        l, b, r, t = node[1:]
        if l <= box[0] and box[2] <= r and b <= box[1] and box[3] <= t:
            return True
        if box[2] < l or box[0] > r or box[3] < b or box[1] > t:
            return False
        return "straddle"
    if op in ("unknown", "flag"):
        return "unknown"
    if op in ("and", "or"):
        x, y = _ev(node[1], obj, box), _ev(node[2], obj, box)
        if (op == "and" and False in (x, y)) or (op == "or" and True in (x, y)):
            return op == "or"
        if "unknown" in (x, y):
            return "unknown"
        if "straddle" in (x, y):
            return "straddle"
        return op == "and"
    return drc_rules.matches(node, obj)


class _WidthRules:
    """The board's enabled Width rules (.RUL) by priority; InRegion scopes (bare mil) judge a box (FANOUT-SCOPE1B).
    Per-layer keys (<LAYER>_MINWIDTH/_PREFWIDTH/_MAXWIDTH) count only for a layer of the context's signal stack."""

    def __init__(self, rule_set: Any, layers: Iterable[str]) -> None:
        self.layers = {_layer_key(x) for x in layers}
        self.classes = dict(rule_set.net_classes)
        self.rules: list[tuple[Any, Any]] = []
        for r in sorted((r for r in rule_set.rules if r.kind == "Width" and r.enabled), key=lambda r: r.priority):
            try:
                node = drc_rules.parse_scope(r.scope1_text, region=True)
            except drc_rules.Unsupported:
                node = drc_rules.parse_scope(r.scope1_text, True, region=True)
            missing = drc_rules._classes(node) - set(self.classes)
            self.rules.append((r, drc_rules._unknown_classes(node, missing) if missing else node))

    def limits(self, rule: Any, layer: str) -> tuple[Any, Any, Any]:
        """(min, preferred, max) nm; max missing -> inf, min missing -> preferred."""
        key = _layer_key(layer)
        own = [f"{key}_MINWIDTH", f"{key}_PREFWIDTH", f"{key}_MAXWIDTH"]
        if key in self.layers and all(k in rule.values for k in own):
            return tuple(rule.nm(k) for k in own)
        v = rule.values
        pref = rule.nm("PREFEREDWIDTH") if "PREFEREDWIDTH" in v else None
        lo = rule.nm("MINLIMIT") if "MINLIMIT" in v else pref or 0
        return lo, pref if pref is not None else max(lo, DEFAULT_WIDTH_NM), \
            rule.nm("MAXLIMIT") if "MAXLIMIT" in v else math.inf

    def judge(self, net: str, layer: str, box: tuple[int, int, int, int]) -> dict[str, Any] | None:
        """Limits for copper of the net in the box: {rule, rules, lo, pref, hi}, a refusal {code, rule, rules}, or
        None (no Width rule matches: context/default width). A straddled rule adds its limits to the next match."""
        obj = {"net": net, "kind": "track", "layers": [layer],
               "net_classes": [c for c, nets in self.classes.items() if net in nets]}
        held: list[Any] = []
        for rule, node in self.rules:
            v = _ev(node, obj, box)
            if v is False:
                continue
            names = [r.name for r in held] + [rule.name]
            if v == "unknown":
                return {"code": "FANOUT_RULE_SCOPE_UNSUPPORTED", "rule": rule.name, "rules": names}
            if v == "straddle":
                held.append(rule); continue
            lims = [self.limits(r, layer) for r in (*held, rule)]
            lo, hi = max(x[0] for x in lims), min(x[2] for x in lims)
            if lo > hi:
                return {"code": "FANOUT_RULE_SCOPE_STRADDLE", "rule": rule.name, "rules": names}
            return {"rule": rule.name, "rules": names, "lo": lo, "hi": hi, "pref": min(max(lims[-1][1], lo), hi)}
        if held:
            lims = [self.limits(r, layer) for r in held]
            lo, hi = max(x[0] for x in lims), min(x[2] for x in lims)
            names = [r.name for r in held]
            if lo > hi:
                return {"code": "FANOUT_RULE_SCOPE_STRADDLE", "rule": names[-1], "rules": names}
            return {"rule": names[0], "rules": names, "lo": lo, "hi": hi, "pref": min(max(DEFAULT_WIDTH_NM, lo), hi)}
        return None


def _member_box(m: dict[str, Any]) -> tuple[int, int, int, int]:
    w = m.get("width_nm", 0) // 2
    if m["kind"] == "arc":
        (x, y), r = m["center_nm"], m["radius_nm"] + w
        return (x - r, y - r, x + r, y + r)
    (x1, y1), (x2, y2) = m["start_nm"], m["end_nm"]
    return (min(x1, x2) - w, min(y1, y2) - w, max(x1, x2) + w, max(y1, y2) + w)


def _seg_box(a: tuple[int, int], b: tuple[int, int], width: int) -> tuple[int, int, int, int]:
    return _member_box({"kind": "track", "width_nm": width, "start_nm": a, "end_nm": b})


def _rule_refusal(site: dict[str, Any], j: dict[str, Any]) -> dict[str, Any]:
    via = site.get("via")
    return {"code": j["code"], "pin": site["pin"], "net": site["net"], "side": site["side"], "rule": j["rule"],
            "rules": j["rules"], "via_mm": [via["at_nm"][0] / NM, via["at_nm"][1] / NM] if via else None}


def _apply_width_rules(sites: list[dict[str, Any]], wr: "_WidthRules", lengths: dict[str, Any],
                       arc_radius: int | None, notes: list[str]) -> list[dict[str, Any]]:
    """Judge each stub segment: one width inside every segment's limits (preferred of the first segment, clipped),
    neck floor = the joint minimum; refusals (rows) for sites no width satisfies."""
    refused = []
    for s in sites:
        if "_stub" not in s:
            continue
        pts, layer, width, _, half = s["_stub"]
        js = [wr.judge(s["net"], layer, _seg_box(a, b, width)) for a, b in zip(pts, pts[1:])]
        bad = next((j for j in js if j and "code" in j), None)
        ok = [j for j in js if j]
        if bad or not ok:
            if bad:
                s["refused"] = _rule_refusal(s, bad); refused.append(s["refused"])
            continue
        lo, hi = max(j["lo"] for j in ok), min(j["hi"] for j in ok)
        names = list(dict.fromkeys(n for j in ok for n in j["rules"]))
        if lo > hi:
            s["refused"] = _rule_refusal(s, {"code": "FANOUT_RULE_SCOPE_STRADDLE", "rule": ok[0]["rule"], "rules": names})
            refused.append(s["refused"]); continue
        first = ok[0]
        w = lengths.get("width") or min(max(first["pref"], lo), hi)
        if not lo <= w <= hi:
            s["refused"] = _rule_refusal(s, {"code": "FANOUT_RULE_WIDTH", "rule": first["rule"], "rules": names})
            refused.append(s["refused"]); continue
        if w != width:
            s["members"] = _members(pts, layer, w, arc_radius if arc_radius is not None else 2 * w, notes, s["pin"])
        s["_stub"] = (pts, layer, w, w if lengths.get("width") else lo, half)
        s["width_rule"] = first["rule"]
    return refused


def _check_width_rules(sites: list[dict[str, Any]], wr: "_WidthRules") -> list[dict[str, Any]]:
    """After necks and moves: each track/arc against its own judge (out of range: STRADDLE when it crosses a rule
    edge, else FANOUT_RULE_WIDTH)."""
    refused = []
    for s in sites:
        if "refused" in s or "_stub" not in s:
            continue
        for m in s["members"]:
            if m["kind"] not in ("track", "arc"):
                continue
            j = wr.judge(s["net"], s["_stub"][1], _member_box(m))
            if j and ("code" in j or not j["lo"] <= m["width_nm"] <= j["hi"]):
                code = j.get("code") or ("FANOUT_RULE_SCOPE_STRADDLE" if len(j["rules"]) > 1 else "FANOUT_RULE_WIDTH")
                s["refused"] = _rule_refusal(s, {**j, "code": code}); refused.append(s["refused"])
                break
    return refused


def _net_rules(values: list[dict[str, Any]]) -> tuple[dict[str, tuple[int, int]], dict[str, int], dict[str, int]]:
    """Per-net via (diameter, hole), preferred width and minimum width (nm) from context rules or a via-sites ``via``
    block (a width row without ``min`` has min = preferred: no neck-down)."""
    vias: dict[str, tuple[int, int]] = {}; widths: dict[str, int] = {}; mins: dict[str, int] = {}
    for value in values:
        rules = value.get("rules")
        if isinstance(rules, dict):
            for row in _rows(rules.get("via")):
                vias.setdefault(row["net"], (round(row["preferred_d"] * NM), round(row["preferred_hole"] * NM)))
            for row in _rows(rules.get("width")):
                widths.setdefault(row["net"], round(row["preferred"] * NM))
                mins.setdefault(row["net"], min(widths[row["net"]], round((row.get("min") or row["preferred"]) * NM)))
        for net, text in (value.get("via") or {}).items() if isinstance(value.get("via"), dict) else ():
            d, h = (round(float(x) * NM) for x in str(text).split("/"))
            vias.setdefault(net, (d, h))
    return vias, widths, mins


def _sides(pads: dict[str, dict[str, Any]], ep: set[str]) -> dict[str, str]:
    xs = [_centre(p)[0] for k, p in pads.items() if k not in ep]; ys = [_centre(p)[1] for k, p in pads.items() if k not in ep]
    box = (min(xs), min(ys), max(xs), max(ys))
    out = {}
    for label, pad in pads.items():
        if label in ep:
            continue
        x, y = _centre(pad)
        dist = {"W": x - box[0], "E": box[2] - x, "S": y - box[1], "N": box[3] - y}
        out[label] = min(SIDES, key=lambda s: (dist[s], SIDES.index(s)))
    return out


def _find_ep(pads: dict[str, dict[str, Any]]) -> set[str]:
    smd = {k: p["size"][0] * p["size"][1] for k, p in pads.items() if p["smd"]}
    if len(smd) < 4:
        return set()
    median = sorted(smd.values())[len(smd) // 2]
    return {k for k, a in smd.items() if a >= 4 * median}


def _members(points: list[tuple[float, float]], layer: str, width: int, arc_radius: int, notes: list[str],
             where: str) -> list[dict[str, Any]]:
    pieces = etch_routing_paths.segments([(x / NM, y / NM) for x, y in points], arc_radius=arc_radius / NM or None,
                                         notes=notes, where=where)
    out = []
    for p in pieces:
        if p["kind"] == "track":
            out.append({"kind": "track", "layer": layer, "width_nm": width,
                        "start_nm": [round(p["a"][0] * NM), round(p["a"][1] * NM)],
                        "end_nm": [round(p["b"][0] * NM), round(p["b"][1] * NM)]})
        else:
            out.append({"kind": "arc", "layer": layer, "width_nm": width, "center_nm": [round(p["c"][0] * NM), round(p["c"][1] * NM)],
                        "radius_nm": round(p["r"] * NM), "start_angle_udeg": round(p["start"] * 1e6),
                        "end_angle_udeg": round(p["end"] * 1e6) or 360_000_000})
    return out


def _via(at: tuple[int, int], size: tuple[int, int], layers: list[str], tent: tuple[bool, bool]) -> dict[str, Any]:
    via = {"kind": "via", "at_nm": [int(at[0]), int(at[1])], "diameter_nm": size[0], "hole_diameter_nm": size[1],
           "start_layer": layers[0], "stop_layer": layers[-1]}
    if tent[0]:
        via["tent_top"] = True
    if tent[1]:
        via["tent_bottom"] = True
    return via


def _stagger(allpos: list[int], want: list[int], pitch: int, size: int, widths: dict[int, int], gap: int, sep: int,
             exit_d: float, d_first: float) -> tuple[int, dict[int, tuple[list[tuple[float, float]], tuple[float, float]]]] | None:
    """Fine-pitch escape (SITE-1A6/1A7): K (2-4) staggered via rows near the pad edge, every via in line with its
    pin (pin i -> row (+-i + phase) mod K); the stubs of deeper rows pass between the vias of the shallower rows in
    lanes a stub clearance apart, jogging only between rows. Each stub keeps its own width (``widths`` per
    position); of the feasible row phases the one with the fewest wide pins (wider than the side's narrowest
    stub) off row 0 wins, then the shallowest. Coordinates (along, depth from the pad centre); reply
    (K, {position: (stub points, via)}) or None when no K fits."""
    w_min = min(widths[p] for p in want)
    wide = {p for p in want if widths[p] > w_min}
    for k_rows in (2, 3, 4):
        if k_rows * pitch < size + sep or k_rows * pitch - (size + 2 * gap + w_min) < max(0, k_rows - 2) * (w_min + gap):
            continue
        best = None
        for sign in (1, -1):
            for phase in range(k_rows):
                row = {p: (sign * i + phase) % k_rows for i, p in enumerate(allpos)}
                got = _stagger_rows(row, k_rows, want, pitch, size, widths, gap, sep, exit_d, d_first)
                if got is None:
                    continue
                key = (sum(1 for p in wide if row[p] > 0), max(v[1] for _, v in got.values()))
                if best is None or key < best[0]:
                    best = (key, got)
        if best:
            return k_rows, best[1]
    return None


def _stagger_rows(row: dict[int, int], k_rows: int, want: list[int], pitch: int, size: int, widths: dict[int, int],
                  gap: int, sep: int, exit_d: float, d_first: float):
    """One row assignment of :func:`_stagger`: {position: (stub points, via)} or None when a lane does not fit."""
    hh = {p: size / 2 + gap + widths[p] / 2 for p in want}  # via centre to the centre of p's passing stub

    def ss(a: int, b: int) -> float:  # stub centre to stub centre
        return (widths[a] + widths[b]) / 2 + gap

    diag = math.sqrt(max(0.0, (size + sep) ** 2 - pitch ** 2))  # depth step: vias of adjacent pins, adjacent rows
    vias = {k: sorted(p for p in want if row[p] == k) for k in range(k_rows)}
    lanes: dict[int, list[float]] = {p: [] for p in want}
    prev = {p: float(p) for p in want}
    for k in range(k_rows - 1):
        groups: dict[int, list[int]] = {}
        for p in sorted((p for p in want if row[p] > k), key=lambda p: prev[p]):
            groups.setdefault(sum(v < prev[p] for v in vias[k]), []).append(p)
        for i, ps in groups.items():
            lo = [vias[k][i - 1] + hh[p] if i > 0 else -math.inf for p in ps]
            hi = [vias[k][i] - hh[p] if i < len(vias[k]) else math.inf for p in ps]
            lane = [min(max(prev[p], lo[j]), hi[j]) for j, p in enumerate(ps)]
            for j in range(1, len(lane)):
                lane[j] = max(lane[j], lane[j - 1] + ss(ps[j - 1], ps[j]))
            if lane[-1] > hi[-1]:
                lane[-1] = hi[-1]
                for j in range(len(lane) - 2, -1, -1):
                    lane[j] = min(lane[j], lane[j + 1] - ss(ps[j], ps[j + 1]))
            if any(x < l - 1 or x > u + 1 for x, l, u in zip(lane, lo, hi)) \
                    or any(lane[j + 1] - lane[j] < ss(ps[j], ps[j + 1]) - 1 for j in range(len(lane) - 1)):
                return None
            for p, x in zip(ps, lane):
                lanes[p].append(x)
        for p in want:
            if row[p] > k:
                prev[p] = lanes[p][-1]

    def need(a: float, b: float, k: int, p: int) -> float:  # depth off row k's vias for p's leg spanning a..b
        lo_, hi_ = min(a, b), max(a, b)
        m = min((0.0 if lo_ <= v <= hi_ else min(abs(v - lo_), abs(v - hi_)) for v in vias[k]), default=math.inf)
        return math.sqrt(hh[p] ** 2 - m * m) if m < hh[p] else 0.0

    def nxt(p: int, k: int) -> float:
        return lanes[p][k + 1] if k + 1 < row[p] else float(p)

    depth = [max([d_first] + [exit_d + abs(lanes[p][0] - p) + need(p, lanes[p][0], 0, p)
                              for p in want if row[p] > 0])]
    for k in range(k_rows - 1):
        step = max([diag] + [need(lanes[p][k], nxt(p, k), k, p) + abs(nxt(p, k) - lanes[p][k])
                             + (need(lanes[p][k], nxt(p, k), k + 1, p) if row[p] > k + 1 else 0.0)
                             for p in want if row[p] > k])
        depth.append(depth[-1] + step)
    out = {}
    for p in want:
        pts = [(float(p), 0.0), (float(p), exit_d)]
        last = float(p)
        for k in range(row[p]):
            x = lanes[p][k]
            pts += [(x, depth[k] - need(last, x, k, p)), (x, depth[k] + need(x, nxt(p, k), k, p))]
            last = x
        via = (float(p), depth[row[p]])
        clean: list[tuple[float, float]] = []
        for q in pts + [via]:  # drop repeated points and the middle of collinear runs
            if clean and math.dist(clean[-1], q) < 1:
                continue
            if len(clean) >= 2 and abs((clean[-1][0] - clean[-2][0]) * (q[1] - clean[-1][1])
                                       - (clean[-1][1] - clean[-2][1]) * (q[0] - clean[-1][0])) < 1e3:
                clean[-1] = q
                continue
            clean.append(q)
        out[p] = (clean, via)
    return out


def _plan_one(context: Iterable[dict[str, Any]], part: str, *, sides: Iterable[str] = (), pattern: str = "auto",
         nets: Iterable[str] = (), tent: str = "none", ep_tent: str = "bottom", copper: Iterable[Any] = (),
         rules: Any = None, **lengths: int | None) -> dict[str, Any]:
    """Fanout of one part (lengths in nm). Reply: IR resources (members per net), sites, refused sites, check counts."""
    values = list(context)
    if pattern not in PATTERNS:
        raise FanoutError("FANOUT_PATTERN_INVALID", f"pattern {pattern!r}: one of {', '.join(PATTERNS)}")
    if tent not in TENTS or ep_tent not in TENTS[:-1]:
        raise FanoutError("FANOUT_TENT_INVALID", f"tent {tent!r}/ep_tent {ep_tent!r}: one of {', '.join(TENTS)}")
    sides = [s.upper() for s in sides]
    if any(s not in (*SIDES, "EP") for s in sides):
        raise FanoutError("FANOUT_SIDE_INVALID", f"sides {sides}: each one of {', '.join(SIDES)}, EP")
    ctx = copper_check._context(values)
    layers = ctx["layers"] or ["Top Layer", "Bottom Layer"]
    pads = {k: p for k, p in ctx["pads"].items() if k.split(".")[0] == part}
    if not pads:
        raise FanoutError("FANOUT_PART_UNKNOWN", f"part {part!r} has no pads in the context")
    via_rules, width_rules, min_rules = _net_rules(values)
    ep = _find_ep(pads)
    side_of = _sides(pads, ep) if len(pads) > len(ep) else {}
    want = set(nets)
    notes: list[str] = []
    gap = lengths.get("clearance") or max([ctx["default_gap"] or 0, *ctx["gaps"].values()]) or \
        copper_check.DEFAULTS_NM["clearance"]
    arc_radius = lengths.get("arc_radius")
    wr = _WidthRules(rules, layers) if rules is not None else None
    rule_refused: list[dict[str, Any]] = []

    def pad_width(label: str) -> int:
        """Preliminary stub width: explicit option, the board Width rule at the pad centre, context, default."""
        net = pads[label]["net"]
        if lengths.get("width"):
            return lengths["width"]
        if wr is not None:
            cx, cy = _centre(pads[label])
            j = wr.judge(net, pads[label]["layer"], (round(cx), round(cy), round(cx), round(cy)))
            if j and "code" not in j:
                return j["pref"]
        return width_rules.get(net) or DEFAULT_WIDTH_NM

    tent_all = {"none": (False, False), "top": (True, False), "bottom": (False, True), "both": (True, True),
                "auto": (False, False)}

    def via_size(net: str, pin: str) -> tuple[int, int]:
        if lengths.get("via_diameter") and lengths.get("via_hole"):
            return lengths["via_diameter"], lengths["via_hole"]
        if net in via_rules:
            return via_rules[net]
        if via_rules:
            return max(via_rules.values())
        raise FanoutError("FANOUT_VIA_SIZE_MISSING", f"{pin}: no via rule for net {net!r} in the context; pass "
                          "via_diameter and via_hole with units")

    def neck_min(net: str, width: int) -> int:  # an explicit width option is fixed (no neck)
        return width if lengths.get("width") else min(width, min_rules.get(net, width))

    sites: list[dict[str, Any]] = []
    skipped: list[str] = []
    by_side: dict[str, list[str]] = {}
    for label, pad in pads.items():
        if not pad["net"] or (want and pad["net"] not in want):
            continue
        if not pad["smd"]:
            skipped.append(f"{label}: through-hole pad, no fanout via needed"); continue
        if label in ep:
            if (not sides or "EP" in sides) and pattern in ("auto", "via-array"):
                by_side.setdefault("EP", []).append(label)
            continue
        if sides and side_of[label] not in sides:
            continue
        if wr is not None:
            cx, cy = _centre(pad)
            j = wr.judge(pad["net"], pad["layer"], (round(cx), round(cy), round(cx), round(cy)))
            if j and "code" in j:
                rule_refused.append(_rule_refusal({"pin": label, "net": pad["net"], "side": side_of[label]}, j))
                continue
        by_side.setdefault(side_of[label], []).append(label)
    patterns: dict[str, str] = {}
    for side, labels in sorted(by_side.items()):
        if side == "EP":
            patterns["EP"] = "via-array"
            for label in labels:
                sites += _ep_array(label, pads[label], via_size(pads[label]["net"], label), gap,
                                   lengths.get("ep_pitch") or DEFAULT_EP_PITCH_NM, layers, tent_all[ep_tent])
            continue
        nx, ny = NORMAL[side]
        along = (lambda p: _centre(p)[1]) if nx else (lambda p: _centre(p)[0])
        # every SMD pin of the side (netted or not) sets the pitch from its distinct positions (holes and shield
        # pads beside a connector row do not); pads sharing a position (paired A/B, #1/#2) get one site
        allside = sorted({along(pads[k]) for k, s in side_of.items() if s == side and pads[k]["smd"]})
        pitch = min((b - a for a, b in zip(allside, allside[1:]) if b > a), default=10 * NM)
        labels.sort(key=lambda k: (along(pads[k]), k))
        seen: set[int] = set()
        for k in list(labels):
            if along(pads[k]) in seen:
                labels.remove(k); skipped.append(f"{k}: shares its position with another pad, one site")
            seen.add(along(pads[k]))
        size0 = via_size(pads[labels[0]]["net"], labels[0])
        width0 = pad_width(labels[0])
        sep = max(gap, lengths.get("mask_sliver") or copper_check.DEFAULTS_NM["mask_sliver"])  # via-via, via-pad
        chosen = pattern if pattern != "auto" else ("alternate" if pitch < size0[0] + sep else "dogbone")
        if chosen == "via-array":
            raise FanoutError("FANOUT_PATTERN_INVALID", f"side {side}: via-array is for an exposed pad only")
        patterns[side] = chosen
        mid = (allside[0] + allside[-1]) / 2
        # alternate: every other pin to the second row, in line with its pin (rows one via pitch apart, the
        # first one clearance off the pad edge) when a stub passes the neighbour's via and a row holds its vias;
        # only a pitch too fine for that spreads the vias laterally (45 degree leg per pin, then straight out)
        inline = chosen != "alternate" or (pitch >= size0[0] / 2 + gap + width0 / 2 and 2 * pitch >= size0[0] + sep)
        step = pitch if inline else max(pitch, size0[0] + width0 + 2 * gap)
        keep0 = max(gap, (lengths.get("mask_sliver") or copper_check.DEFAULTS_NM["mask_sliver"])
                    + 2 * (lengths.get("mask_expansion") or copper_check.DEFAULTS_NM["mask_expansion"]))
        half0 = pads[labels[0]]["size"][0] / 2 if nx else pads[labels[0]]["size"][1] / 2
        stagger = None if inline else _stagger(allside, [along(pads[k]) for k in labels], pitch, size0[0],
                                               {along(pads[k]): pad_width(k) for k in labels},
                                               gap, sep, half0 + gap, half0 + keep0 + size0[0] / 2)
        if stagger:
            notes.append(f"side {side}: pitch {pitch / NM:g} mm, {stagger[0]} staggered via rows in line with the pins")
            for label in labels:
                pad = pads[label]; cx, cy = _centre(pad)
                pts_l, via_l = stagger[1][along(pad)]
                glob = (lambda t, n: (round(cx + nx * n), round(t))) if nx else (lambda t, n: (round(t), round(cy + ny * n)))
                pts = [glob(*q) for q in pts_l]
                width = pad_width(label)
                members = _members(pts, pad["layer"], width, arc_radius if arc_radius is not None else 2 * width,
                                   notes, label)
                sites.append({"pin": label, "net": pad["net"], "side": side, "pattern": chosen, "members": members,
                              "via": _via(glob(*via_l), via_size(pad["net"], label), layers, tent_all[tent]),
                              "_stub": (pts, pad["layer"], width, neck_min(pad["net"], width), half0)})
            continue
        if not inline:
            notes.append(f"side {side}: pitch {pitch / NM:g} mm too fine for in-line via rows, vias spread laterally")
        max_shift = max((abs((along(pads[k]) - mid) * (step / pitch - 1)) for k in labels), default=0) \
            if chosen == "alternate" else 0
        for i, label in enumerate(labels):
            pad = pads[label]; net = pad["net"]
            size = via_size(net, label)
            width = pad_width(label)
            cx, cy = _centre(pad)
            half = pad["size"][0] / 2 if nx else pad["size"][1] / 2
            # copper keep-off of the first via: the mask web (sliver) plus both openings' expansion, so the
            # diagonal neighbour pad keeps its web too
            keep = max(gap, (lengths.get("mask_sliver") or copper_check.DEFAULTS_NM["mask_sliver"])
                       + 2 * (lengths.get("mask_expansion") or copper_check.DEFAULTS_NM["mask_expansion"]))
            exit_d = half + gap
            d1 = max(half + keep + size[0] / 2, exit_d + max_shift + size[0] / 2 if max_shift > 1 else 0)
            pos = along(pad)
            row = allside.index(pos) % 2 if chosen == "alternate" else 0
            d = d1 + row * (size[0] + sep if inline else size[0] + gap + width / 2)
            lateral = mid + (pos - mid) * (step / pitch) if chosen == "alternate" else pos
            shift = lateral - pos
            pts = [(cx, cy), (cx + nx * exit_d, cy + ny * exit_d)]
            if abs(shift) > 1:
                bend = exit_d + abs(shift)
                pts.append((cx + nx * bend + (shift if not nx else 0), cy + ny * bend + (shift if nx else 0)))
            via_at = (round(cx + nx * d + (shift if not nx else 0)), round(cy + ny * d + (shift if nx else 0)))
            pts.append(via_at)
            members = _members(pts, pad["layer"], width, arc_radius if arc_radius is not None else 2 * width,
                               notes, label)
            sites.append({"pin": label, "net": net, "side": side, "pattern": chosen, "members": members,
                          "via": _via(via_at, size, layers, tent_all[tent]),
                          "_stub": (pts, pad["layer"], width, neck_min(net, width), half)})
    if wr is not None:
        rule_refused += _apply_width_rules(sites, wr, lengths, arc_radius, notes)
        sites = [s for s in sites if "refused" not in s]
    _require_cover(values, sites, part, gap)
    necks = _neck(sites, values, copper, ep, lengths, arc_radius)
    refused, moved = _reserve(sites, values, copper, ep, lengths, tent, layers, arc_radius)
    if wr is not None:
        refused += _check_width_rules(sites, wr)
    refused = rule_refused + refused
    necks = [n for n in necks if "refused" not in sites[n.pop("_i")]]
    planned = [s for s in sites if "refused" not in s]
    by_net: dict[str, list[dict[str, Any]]] = {}
    for s in planned:
        by_net.setdefault(s["net"], []).extend(s["members"] + [s["via"]])
    resources = [copper_ir.net_resource(net, members) for net, members in sorted(by_net.items())]
    final = _judge(planned, values, copper, ep, lengths) if planned else {"rows": []}
    mine = _owner(planned)  # rows between context objects only (pad-pad) are the board's, not the fanout's
    rows = [r for r in final["rows"] if r["class"] in REFUSE_CLASSES and r.get("blocking", True)
            and any(o in mine for o in r["objects"])]
    return {"schema": SCHEMA, "version": VERSION, "part": part, "patterns": patterns,
            "rules_mm": {"clearance": gap / NM, "arc_radius": None if arc_radius is None else arc_radius / NM,
                         **({"mask_sliver": lengths["mask_sliver"] / NM} if lengths.get("mask_sliver") else {})},
            "ep": sorted(ep), "resources": resources,
            "sites": [{"pin": s["pin"], "net": s["net"], "side": s["side"], "pattern": s["pattern"],
                       "via_mm": [s["via"]["at_nm"][0] / NM, s["via"]["at_nm"][1] / NM],
                       "via_size_mm": [s["via"]["diameter_nm"] / NM, s["via"]["hole_diameter_nm"] / NM],
                       **{k: True for k in copper_ir.TENT_FIELDS if s["via"].get(k)},
                       **({"neck": s["neck"]} if "neck" in s else {}),
                       **({"width_rule": s.get("width_rule"), "width_mm": s["_stub"][2] / NM}
                          if wr is not None and "_stub" in s else {})} for s in planned],
            "necks": necks, "moved": [m for m in moved if not any(m["pin"] == r["pin"] for r in refused)],
            "refused": refused, "check": {"rows": len(rows), "classes": sorted({r["class"] for r in rows})},
            "skipped": skipped, "notes": sorted(set(notes)), "ok": not refused and not rows}


def _box_mm(box: tuple[float, float, float, float]) -> str:
    return "[" + ", ".join(f"{v / NM:g}" for v in box) + "] mm"


def _site_box(site: dict[str, Any], gap: int) -> tuple[int, int, int, int]:
    """The area a site's copper judges against: via and stub (track ends, arc circles) plus half width and clearance."""
    via = site["via"]; r = via["diameter_nm"] // 2
    xs = [via["at_nm"][0] - r, via["at_nm"][0] + r]; ys = [via["at_nm"][1] - r, via["at_nm"][1] + r]
    for m in site["members"]:
        w = m.get("width_nm", 0) // 2
        if m["kind"] == "arc":
            c, rr = m["center_nm"], m["radius_nm"] + w
            xs += [c[0] - rr, c[0] + rr]; ys += [c[1] - rr, c[1] + rr]
        else:
            for x, y in (m["start_nm"], m["end_nm"]):
                xs += [x - w, x + w]; ys += [y - w, y + w]
    return (min(xs) - gap, min(ys) - gap, max(xs) + gap, max(ys) + gap)


def _require_cover(values: list[Any], sites: list[dict[str, Any]], part: str, gap: int) -> None:
    """G1: a site is judged only against what the context holds. pcb.routing.context declares the area its pads and
    obstacles cover (``obstacle_area_mm``); a site reaching outside every declared area is refused (never planned
    through unseen pads). A context declaring no area (offline fixtures) is taken as complete."""
    areas = [tuple(round(float(x) * NM) for x in v["obstacle_area_mm"]) for v in values
             if isinstance(v, dict) and isinstance(v.get("obstacle_area_mm"), list) and len(v["obstacle_area_mm"]) == 4]
    if not areas:
        return
    out = [(s["pin"], b) for s in sites for b in [_site_box(s, gap)]
           if not any(a[0] <= b[0] and a[1] <= b[1] and b[2] <= a[2] and b[3] <= a[3] for a in areas)]
    if out:
        need = (min(b[0] for _, b in out), min(b[1] for _, b in out), max(b[2] for _, b in out), max(b[3] for _, b in out))
        pins = sorted({p for p, _ in out})
        raise FanoutError("FANOUT_CONTEXT_UNCOVERED",
                          f"{part}: {len(out)} site(s) ({', '.join(pins[:6])}{', ...' if len(pins) > 6 else ''}) reach "
                          f"area {_box_mm(need)} outside the context's obstacle area "
                          f"{', '.join(_box_mm(a) for a in areas)}; pull pcb.routing.context with a scope covering "
                          "it (the part's nets, or a region), not a component scope")


def plan(context: Iterable[dict[str, Any]], part: str | Iterable[str], *, copper: Iterable[Any] = (),
         **options: Any) -> dict[str, Any]:
    """Fanout of one part, or of several in one plan (G2): parts are planned in order, the sites of earlier parts are
    copper obstacles for later ones, and the bundle holds one resource per net (a net shared by parts, e.g. USB_D,
    carries the sites of every part once). One part keeps the single-part reply."""
    parts = [part] if isinstance(part, str) else list(dict.fromkeys(part))
    if not parts:
        raise FanoutError("FANOUT_PART_UNKNOWN", "no part given")
    values, copper = list(context), list(copper)
    rules = options.pop("rules", None)
    if rules is not None:
        if options.get("mask_sliver") is not None:
            raise FanoutError("FANOUT_RULES_CONFLICT", "mask_sliver and a rules file both given: the rules file's "
                              "MinimumSolderMaskSliver sets it (pass one)")
        sliver = rules.max_nm("MinimumSolderMaskSliver", "MINSOLDERMASKWIDTH")
        options = {**options, "rules": rules, **({"mask_sliver": sliver} if sliver else {})}
    if len(parts) == 1:
        return _plan_one(values, parts[0], copper=copper, **options)
    replies: list[dict[str, Any]] = []
    by_net: dict[str, list[dict[str, Any]]] = {}
    seen: set[str] = set()
    for name in parts:
        mine = [{"resources": [copper_ir.net_resource(n, m) for n, m in sorted(by_net.items())]}] if by_net else []
        reply = _plan_one(values, name, copper=copper + mine, **options)
        replies.append(reply)
        for r in reply["resources"]:
            for m in r["members"]:
                key = json.dumps([r["net"], m], sort_keys=True)
                if key not in seen:
                    seen.add(key); by_net.setdefault(r["net"], []).append(m)
    nets_of = {r["part"]: {x["net"] for x in r["resources"]} for r in replies}
    shared = sorted({n for a in nets_of.values() for n in a if sum(n in b for b in nets_of.values()) > 1})
    rows = sum(r["check"]["rows"] for r in replies)
    return {"schema": SCHEMA, "version": VERSION, "part": parts[0], "parts": parts,
            "patterns": {r["part"]: r["patterns"] for r in replies}, "rules_mm": replies[0]["rules_mm"],
            "ep": sorted({e for r in replies for e in r["ep"]}),
            "resources": [copper_ir.net_resource(n, m) for n, m in sorted(by_net.items())], "shared_nets": shared,
            "sites": [dict(s, part=r["part"]) for r in replies for s in r["sites"]],
            "necks": [dict(n, part=r["part"]) for r in replies for n in r["necks"]],
            "moved": [dict(m, part=r["part"]) for r in replies for m in r["moved"]],
            "refused": [dict(x, part=r["part"]) for r in replies for x in r["refused"]],
            "check": {"rows": rows, "classes": sorted({c for r in replies for c in r["check"]["classes"]})},
            "skipped": [x for r in replies for x in r["skipped"]],
            "notes": sorted({x for r in replies for x in r["notes"]}), "ok": all(r["ok"] for r in replies)}


def _ep_array(label, pad, size, gap, pitch, layers, tent):
    (l, b, r, t) = pad["core"][1] if pad["core"][0] == "rect" else (
        _centre(pad)[0] - pad["size"][0] // 2, _centre(pad)[1] - pad["size"][1] // 2,
        _centre(pad)[0] + pad["size"][0] // 2, _centre(pad)[1] + pad["size"][1] // 2)
    margin = size[0] / 2 + gap
    out = []
    nxs = max(1, int((r - l - 2 * margin) // pitch) + 1); nys = max(1, int((t - b - 2 * margin) // pitch) + 1)
    x0 = (l + r) / 2 - (nxs - 1) * pitch / 2; y0 = (b + t) / 2 - (nys - 1) * pitch / 2
    for i in range(nxs):
        for j in range(nys):
            at = (round(x0 + i * pitch), round(y0 + j * pitch))
            out.append({"pin": label, "net": pad["net"], "side": "EP", "pattern": "via-array", "members": [],
                        "via": _via(at, size, layers, tent)})
    return out


def _judge(sites, values, copper, ep, lengths):
    by_net: dict[str, list] = {}
    for s in sites:
        by_net.setdefault(s["net"], []).extend(s["members"] + [s["via"]])
    bundle = {"resources": [{"net": n, "members": m} for n, m in sorted(by_net.items())]}
    opts = {k: lengths.get(k) for k in ("mask_expansion", "via_mask_expansion", "mask_sliver", "hole_gap")}
    return copper_check.check([*copper, bundle], values, via_in_pad_ok=sorted(ep), clearance=lengths.get("clearance"),
                              **opts)


def _owner(sites):
    """check-row object label -> site index (labels as copper_check._items writes them)."""
    owner = {}; count: dict[str, int] = {}
    for i, s in enumerate(sites):
        if "refused" in s:
            continue
        for m in s["members"] + [s["via"]]:
            k = count.get(s["net"], 0); count[s["net"]] = k + 1
            if m["kind"] == "via":
                owner[f"{s['net']}:via@{m['at_nm'][0] / NM:.3f},{m['at_nm'][1] / NM:.3f}"] = i
            else:
                owner[f"{s['net']}:{m['kind']}#{k}"] = i
    return owner


NECK_STEP_NM = 25_000  # neck width and neck length search step


def _split(pts: list[tuple[int, int]], at: float) -> tuple[list[tuple[int, int]], list[tuple[int, int]]]:
    """Polyline cut at path length ``at`` (nm): (head, tail); tail empty when ``at`` reaches the end."""
    run = 0.0
    for i, (a, b) in enumerate(zip(pts, pts[1:])):
        seg = math.dist(a, b)
        if seg > 0 and run + seg > at:
            f = (at - run) / seg
            q = (round(a[0] + f * (b[0] - a[0])), round(a[1] + f * (b[1] - a[1])))
            return _dedup(pts[:i + 1] + [q]), _dedup([q] + pts[i + 1:])
        run += seg
    return pts, []


def _dedup(pts: list[tuple[int, int]]) -> list[tuple[int, int]]:
    out: list[tuple[int, int]] = []
    for q in pts:
        if not out or math.dist(out[-1], q) >= 1:
            out.append(q)
    return out


def _stub_members(site, neck_w: int, neck_at: float, arc_radius, notes):
    pts, layer, width, _, _ = site["_stub"]
    head, tail = _split(pts, neck_at)
    out = []
    for part, w in ((head, neck_w), (tail, width)):
        if len(part) >= 2:
            out += _members(part, layer, w, arc_radius if arc_radius is not None else 2 * w, notes, site["pin"])
    return out


def _neck(sites, values, copper, ep, lengths, arc_radius):
    """Neck-down (SITE-1A8, owner H206): a stub in a blocking row whose net's Width rule has min < preferred takes the
    widest width (steps of 25 um, never below min) at which its tracks and arcs leave no blocking row, from the pad centre for as
    short as needed (pad edge + 25 um steps), then its preferred width. Sites are judged together, one stub at a time;
    a stub that does not clear even at min keeps its preferred width for _reserve to refuse. Reply: neck rows."""
    notes: list[str] = []
    necks = []
    tried: set[int] = set()

    def bad_sites():
        owner = _owner(sites)
        rows = _judge(sites, values, copper, ep, lengths)["rows"]
        return {owner[o] for r in rows if r["class"] in REFUSE_CLASSES and r.get("blocking", True)
                for o in r["objects"] if o in owner and ":via@" not in o}  # a via's rows are not the stub's

    for _ in range(len(sites)):
        cand = sorted(i for i in bad_sites() if i not in tried and sites[i]["_stub"][3] < sites[i]["_stub"][2])
        if not cand:
            break
        i = cand[0]; tried.add(i); s = sites[i]
        pts, _, width, w_min, half = s["_stub"]
        total = sum(math.dist(a, b) for a, b in zip(pts, pts[1:]))
        keep = s["members"]
        steps = list(range(width - NECK_STEP_NM, w_min, -NECK_STEP_NM)) + [w_min]
        neck_w = next((w for w in steps if (s.__setitem__("members", _stub_members(s, w, total, arc_radius, notes))
                                             or i not in bad_sites())), None)
        if neck_w is None:
            s["members"] = keep
            continue
        at = half
        while at < total:
            s["members"] = _stub_members(s, neck_w, at, arc_radius, notes)
            if i not in bad_sites():
                break
            at += NECK_STEP_NM
        else:
            at = total
            s["members"] = _stub_members(s, neck_w, at, arc_radius, notes)
        s["neck"] = {"count": 1, "width_mm": neck_w / NM, "length_mm": round(max(0.0, at - half)) / NM}
        necks.append({"_i": i, "pin": s["pin"], "net": s["net"], **s["neck"], "preferred_mm": width / NM,
                      "min_mm": w_min / NM})
    return necks


MOVE_STEP_NM = 50_000  # mask-sliver move step (SITE-1A11)


def _bad(sites, values, copper, ep, lengths):
    """Indices of sites in a blocking refuse-class row."""
    owner = _owner(sites)
    rows = _judge(sites, values, copper, ep, lengths)["rows"]
    return {owner[o] for r in rows if r["class"] in REFUSE_CLASSES and r.get("blocking", True)
            for o in r["objects"] if o in owner}


def _move(i, live, values, copper, ep, lengths, arc_radius):
    """Mask-sliver move (SITE-1A11, ruling main 02:38): slide the via of live[i] outward along its stub's last leg in
    50 um steps, at most one via diameter (the site's allowed area), to the first position where the site is in no
    blocking row; the stub is extended to the via, tenting is kept. Reply: (from, to) in nm, or None (site unchanged)."""
    s = live[i]
    if "_stub" not in s or "neck" in s or "moved" in s:
        return None
    pts, layer, width, w_min, half = s["_stub"]
    (ax, ay), (bx, by) = pts[-2], pts[-1]
    seg = math.dist((ax, ay), (bx, by))
    if seg <= 0:
        return None
    ux, uy = (bx - ax) / seg, (by - ay) / seg
    keep = (s["members"], s["via"], s["_stub"])
    notes: list[str] = []
    for d in range(MOVE_STEP_NM, s["via"]["diameter_nm"] + 1, MOVE_STEP_NM):
        at = (round(bx + ux * d), round(by + uy * d))
        npts = pts[:-1] + [at]
        s["members"] = _members(npts, layer, width, arc_radius if arc_radius is not None else 2 * width, notes,
                                s["pin"])
        s["via"] = dict(keep[1], at_nm=[at[0], at[1]])
        s["_stub"] = (npts, layer, width, w_min, half)
        if i not in _bad(live, values, copper, ep, lengths):
            s["moved"] = True
            return (bx, by), at
    s["members"], s["via"], s["_stub"] = keep
    s["moved"] = False  # tried once
    return None


def _reserve(sites, values, copper, ep, lengths, tent, layers, arc_radius=None):
    """Judge all sites together; a via in a blocking mask-sliver row is moved outward first (_move); refuse the later
    site of each offending row (one per round) until clean. Reply: (refused, moved)."""
    refused, moved = [], []
    for _ in range(2 * len(sites) + 1):
        live = [s for s in sites if "refused" not in s]
        if not live:
            break
        result = _judge(live, values, copper, ep, lengths)
        owner = _owner(live)
        rows = [r for r in result["rows"] if r["class"] in REFUSE_CLASSES and r.get("blocking", True)
                and any(o in owner for o in r["objects"])]
        if not rows:
            break
        changed = False
        for row in rows:
            hit = sorted({owner[o] for o in row["objects"] if o in owner})
            site = live[hit[-1]]
            if "refused" in site:
                continue
            if (tent == "auto" and row["class"] == "MinimumSolderMaskSliver" and
                    any(o.split(":")[1].startswith("via@") for o in row["objects"] if o in owner)):
                side = "tent_top" if row.get("layer") == layers[0] else "tent_bottom"
                if not site["via"].get(side):
                    site["via"][side] = True; changed = True; continue
            sliver = (row["class"] == "MinimumSolderMaskSliver" and
                      any(":via@" in o for o in row["objects"] if owner.get(o) == hit[-1]))
            if sliver and "moved" not in site:
                mv = _move(hit[-1], live, values, copper, ep, lengths, arc_radius)
                if mv:
                    moved.append({"pin": site["pin"], "net": site["net"], "side": site["side"],
                                  "rule": row["class"] + (f" ({row['rule']})" if row.get("rule") else ""),
                                  "against": next((o for o in row["objects"] if owner.get(o) != hit[-1]), None),
                                  "from_mm": [mv[0][0] / NM, mv[0][1] / NM], "via_mm": [mv[1][0] / NM, mv[1][1] / NM],
                                  "by_mm": round(math.dist(*mv)) / NM})
                    changed = True
                    break  # labels changed: judge again
            other = [o for o in row["objects"] if owner.get(o) != hit[-1]]
            site["refused"] = {"code": "FANOUT_SITE_REFUSED", "pin": site["pin"], "net": site["net"],
                               "side": site["side"], "rule": row["class"] + (f" ({row['rule']})" if row.get("rule") else ""),
                               "against": other[0] if other else None, "measured_mm": row.get("measured_mm"),
                               "required_mm": row.get("required_mm"),
                               "via_mm": [site["via"]["at_nm"][0] / NM, site["via"]["at_nm"][1] / NM]}
            if sliver:
                site["refused"]["move_mm"] = site["via"]["diameter_nm"] / NM  # outward move tried, none clears
            refused.append(site["refused"]); changed = True
        if not changed:
            break
    return refused, moved


def parse_options(options: dict[str, Any]) -> dict[str, int]:
    """CLI/MCP boundary: every length carries a unit (H169); bare numbers refused with the etch_lengths codes."""
    return {k: parse_length(options[k], k) for k in LENGTH_OPTIONS if options.get(k) is not None}


def plan_files(context: Iterable[str], part: str | Iterable[str], *, out: str | None = None, copper: Iterable[str] = (),
               **options: Any) -> dict[str, Any]:
    values = [copper_check._load(p, "context")[0] for p in context]
    cu = [copper_check._load(p, "copper")[0] for p in copper]
    values = [v["result"] if isinstance(v, dict) and "result" in v and not copper_check.CONTEXT_KEYS & set(v) else v
              for v in values]
    kw = {k: options[k] for k in ("sides", "pattern", "nets", "tent", "ep_tent") if options.get(k) is not None}
    for k in ("sides", "nets"):
        if isinstance(kw.get(k), str):
            kw[k] = [x for x in kw[k].split(",") if x]
    if options.get("rules") is not None:
        try:
            kw["rules"] = drc_rules.load(options["rules"])
        except drc_rules.RulesError as exc:
            raise FanoutError("FANOUT_RULES_INVALID", f"rules {options['rules']}: {exc}") from None
    reply = plan(values, part, copper=cu, **kw, **parse_options(options))
    if out:
        with open(out, "w", encoding="utf-8") as fh:
            json.dump({"resources": reply["resources"]}, fh, indent=1)
        reply["out"] = out
    reply["resources"] = [{"net": r["net"], "summary": r["summary"]} for r in reply["resources"]] if out else reply["resources"]
    return reply
