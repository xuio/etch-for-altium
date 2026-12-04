"""``etch islands``: which net groups are DC-separated, and which parts bridge them.

Built on :mod:`netgraph` over one ``etch export`` document; nothing here talks to Altium.

Every fitted part gets a *role* from its kind:

- ``merge``: a DC path; all nets on its pins become one island (resistors below ``--r-bridge``, 0 Ω,
  jumpers, net ties, inductors, beads, fuses, diodes, transistors, ICs not marked isolating, unknown parts).
- ``bridge``: no DC path; reported as a bridge between the islands its pins touch (capacitors, resistors
  >= ``--r-bridge``, crystals, relays (coil/contacts apart, always reviewed), clamps (TVS/ESD/GDT/varistor:
  a clamp across a barrier is listed in it), transformers, optocouplers, isolators, connectors with magnetics).
- ``connector``: its pins never merge with each other; listed per island.
- ``open``: not fitted, or a mechanical part on at most one net; ignored, listed.

A pad-only part (``PAD``/``H``/``MH``/``FID`` prefix) is ``mechanical`` only when proven (no net on its pads, or a
mounting-hole/fiducial pattern); one whose pads carry electrical nets is a ``connector`` (a cable exit), see
:func:`netgraph.refine_mechanical`. A mechanical part on two or more nets (a mounting hole on GND and PE) never
merges them and never counts as a separation either: it is a ``bridge`` with ``unverified`` set ("unverified
(mechanical, N nets)"), listed on the barrier between those islands and under ``review``, so that barrier is never
shown as clean.

Override order: ``--rules`` file (designator / glob / ``lib:`` ``comment:`` ``description:`` ``mpn:`` glob ->
kind or role), then the part parameter ``ETCH_ISOLATION`` (bridge | merge | connector | open | a kind), then
the automatic classification. Every part's kind, role and reason are in the JSON; unknown parts, resistors
without a readable value and RJ45 jacks that do not say whether they have magnetics are listed under
``review`` so a wrong guess is visible.

Structural safety net (keyword lists are never complete): after the union, an island that holds ground-like nets
of two different classes (plain GND/AGND/DGND/24V_RTN vs an iso/secondary/primary/HV ground vs shield/PE, see
:func:`ground_class`) is a ``review`` entry (``ground_merge``) and a WARNING line naming both nets and the merging
parts on the shortest path between them: the classic hidden barrier (0 Ω / jumper / missed PhotoMOS or isolator
across GND and GND_ISO). AGND and DGND in one island are one class and do not warn; a path made only of chokes or
beads is worded "DC path via winding". A value saying DNP/DNF/NF/NC/no-pop makes the part ``open`` (reviewed when
the export still says fitted).

An island is *significant* when it holds a ground-like net, a pin of a merging part or of a connector (with
another pin on it), or two bridging parts of which one isolates; the others are
floating nodes between bridging parts (e.g. the midpoint of a resistor chain). Bridging parts plus the
floating nodes they connect form a *barrier*; a barrier joining two or more significant islands is
reported with all its parts (the four resistors of a divider chain appear as one barrier).
"""
from __future__ import annotations

import json
import re
from dataclasses import replace
from pathlib import Path
from typing import Any

from .netgraph import _GROUND, _NOT_MAIN, _SHIELD, ISOLATING, KINDS, Netlist, Part, ground_class, parse_si  # noqa: F401

ROLES = ("merge", "bridge", "connector", "open")
DEFAULT_R_BRIDGE = 1e6
PARAMETER = "ETCH_ISOLATION"
_BRIDGE_KINDS = {"capacitor", "crystal", "relay", "clamp", "varistor", *ISOLATING}



class IslandsError(ValueError):
    """Bad rules file, bad threshold or an unknown main net."""


#: Selector fields a rule pattern may start with (netgraph.Netlist.match).
RULE_FIELDS = ("designator", "comment", "value", "lib", "description", "mpn")


def parse_threshold(text: Any) -> float:
    value = parse_si(text)
    if value is None or value <= 0:
        raise IslandsError(f"--r-bridge {text!r} is not a resistance (e.g. 1M, 470k, 2.2e6)")
    return value


def load_rules(path: str | Path | None) -> list[tuple[str, str]]:
    """``{pattern: kind|role}`` (top level or under ``parts:``), JSON or YAML, in file order."""
    if not path:
        return []
    # Errors never quote the file (N6): a rules path can name any readable file, and the message reaches MCP
    # callers. They give the entry number instead of its key or value.
    try:
        text = Path(path).expanduser().read_text(encoding="utf-8")
    except UnicodeDecodeError:
        raise IslandsError(f"{path}: not a UTF-8 text file") from None
    try:
        data = json.loads(text)
    except json.JSONDecodeError:
        import yaml
        try:
            data = yaml.safe_load(text)
        except yaml.YAMLError as error:
            mark = getattr(error, "problem_mark", None)
            where = f" (line {mark.line + 1})" if mark is not None else ""
            raise IslandsError(f"{path}: not valid JSON or YAML{where}") from None
    if isinstance(data, dict) and isinstance(data.get("parts"), dict):
        data = data["parts"]
    if not isinstance(data, dict):
        raise IslandsError(f"{path}: expected a mapping of designator/pattern -> kind")
    rules = []
    for index, (pattern, kind) in enumerate(data.items(), 1):
        kind = str(kind).strip().lower()
        if kind not in ROLES and kind not in KINDS:
            raise IslandsError(f"{path}: entry {index}: unknown kind (roles {', '.join(ROLES)} or a kind: "
                               f"{', '.join(KINDS)})")
        field = str(pattern).partition(":")[0].lower() if ":" in str(pattern) else "designator"
        if field not in RULE_FIELDS:
            raise IslandsError(f"{path}: entry {index}: unknown selector field (designator glob or "
                               f"{', '.join(f + ':' for f in RULE_FIELDS if f != 'designator')})")
        rules.append((str(pattern), kind))
    return rules


def _role(part: Part, r_bridge: float) -> tuple[str, str]:
    if part.kind == "relay":
        return "bridge", "relay: coil and contacts kept apart (no merge)"
    if part.kind in ("clamp", "varistor"):
        return "bridge", "clamp: no DC path below its clamping voltage"
    if part.kind in ("resistor", "thermistor"):
        if part.value is None:
            return "merge", "value not parsed, assumed below r-bridge"
        limit = format_ohm(r_bridge)
        return ("bridge", f">= r-bridge {limit}") if part.value >= r_bridge else ("merge", f"< r-bridge {limit}")
    if part.kind in _BRIDGE_KINDS:
        return "bridge", "no DC path"
    if part.kind == "connector":
        return "connector", "connector pins do not merge"
    if part.kind == "mechanical":
        if len(part.nets) >= 2:
            return "bridge", f"unverified (mechanical, {len(part.nets)} nets): not merged, not a proven separation"
        return "open", "mechanical: never merges nets"
    if part.kind == "unknown":
        return "merge", "unclassified, assumed DC path"
    return "merge", "DC path"


def _specificity(pattern: str) -> int:
    """Literal characters of a glob (``U1*`` 2 < ``U12*`` 3); the ``field:`` prefix does not count."""
    glob = pattern.partition(":")[2] if ":" in pattern else pattern
    return len(re.sub(r"\[[^\]]*\]|[*?]", "", glob))


def classify_parts(netlist: Netlist, *, r_bridge: float = DEFAULT_R_BRIDGE,
                   rules: list[tuple[str, str]] | None = None) -> dict[str, dict]:
    """designator -> {kind, role, reason, source} with overrides applied. ``netlist`` is not modified (a kind
    override works on a copy of the part), so other consumers can reuse it.

    Rule precedence per part: an exact designator beats every glob; among globs the most specific (most literal
    characters) wins; two equally specific globs that disagree raise :class:`IslandsError`. A pattern listed twice
    keeps its last kind."""
    for pattern, kind in rules or []:
        if kind not in ROLES and kind not in KINDS:
            raise IslandsError(f"rule {pattern}: unknown kind {kind!r} (roles {', '.join(ROLES)} or a kind)")
    candidates: dict[str, dict[str, tuple[tuple[int, int], str]]] = {}
    for pattern, kind in dict(rules or []).items():
        exact = pattern in netlist.parts
        rank = (1, 0) if exact else (0, _specificity(pattern))
        for designator in ([pattern] if exact else netlist.match(pattern)):
            candidates.setdefault(designator, {})[pattern] = (rank, kind)
    ruled: dict[str, tuple[str, str]] = {}
    for designator, matched in candidates.items():
        best = max(rank for rank, _ in matched.values())
        top = {pattern: kind for pattern, (rank, kind) in matched.items() if rank == best}
        if len(set(top.values())) > 1:
            raise IslandsError(f"{designator}: conflicting rules " + ", ".join(f"{p} -> {k}" for p, k in top.items())
                               + " (equally specific; make one more specific or use the exact designator)")
        pattern, kind = next(iter(top.items()))
        ruled[designator] = (kind, f"rules {pattern}")
    out = {}
    for designator, part in netlist.parts.items():
        kind, reason, source = part.kind, part.reason, "auto"
        forced_role = None
        override = ruled.get(designator)
        if override is None:
            param = part.parameter(PARAMETER)
            if param not in (None, ""):
                value = str(param).strip().lower()
                if value not in ROLES and value not in KINDS:
                    raise IslandsError(f"{designator}: parameter {PARAMETER}={param!r} is not a role or kind")
                override = (value, f"parameter {PARAMETER}={param}")
        if override is not None:
            value, why = override
            source = "rules" if why.startswith("rules") else "parameter"
            if value in ROLES:
                forced_role, reason = value, why
            else:
                kind, reason = value, why
                part = replace(part, kind=value, value=part.value if part.value is not None else parse_si(part.value_text))
        if not part.fitted:
            role, role_reason = "open", "not fitted"
        elif forced_role:
            role, role_reason = forced_role, "override"
        elif part.dnp_value:
            role, role_reason = "open", f"value {part.dnp_value!r} says not populated"
        else:
            role, role_reason = _role(part, r_bridge)
        out[designator] = {"kind": kind, "role": role, "reason": f"{reason}; {role_reason}", "source": source}
    return out


_INDUCTIVE = {"inductor", "ferrite", "common_mode_choke"}


def _merge_path(netlist: Netlist, classes: dict[str, dict], members: set[str], start: str, goal: str) -> list[str]:
    """Merging parts on a shortest net-to-net path inside one island (BFS)."""
    by_net: dict[str, list[str]] = {}
    for designator, part in netlist.parts.items():
        if classes[designator]["role"] == "merge":
            for net in set(part.nets) & members:
                by_net.setdefault(net, []).append(designator)
    previous: dict[str, tuple[str, str] | None] = {start: None}
    queue = [start]
    while queue and goal not in previous:
        net = queue.pop(0)
        for designator in by_net.get(net, ()):
            for other in netlist.parts[designator].nets:
                if other in members and other not in previous:
                    previous[other] = (net, designator)
                    queue.append(other)
    path, net = [], goal
    while previous.get(net):
        net, designator = previous[net]
        path.append(designator)
    return path[::-1]


def _ground_merges(netlist: Netlist, classes: dict[str, dict], islands: list[dict]) -> list[dict]:
    """One review row per island holding ground-like nets of two or more classes (see :func:`ground_class`)."""
    rows = []
    for island in islands:
        by_class: dict[str, str] = {}
        for net in sorted(island["nets"], key=lambda n: (-len(netlist.nets[n]), n)):
            cls = ground_class(net)
            if cls:
                by_class.setdefault(cls, net)
        if len(by_class) < 2:
            continue
        first = "plain" if "plain" in by_class else next(iter(by_class))
        for cls, net in by_class.items():
            if cls == first:
                continue
            a = by_class[first]
            path = _merge_path(netlist, classes, set(island["nets"]), a, net)
            kinds = {classes[d]["kind"] for d in path}
            via = ", ".join(f"{d} ({classes[d]['kind']}, {classes[d]['source']})" for d in path) or "net names"
            note = ("DC path via winding; same island - fine if this is a filter, a hidden merge if a barrier was meant"
                    if path and kinds <= _INDUCTIVE else "a hidden barrier merged?")
            rows.append({"part": path[0] if path else "-", "ground_merge": True, "nets": sorted([a, net]),
                         "classes": [first, cls], "island": island["id"], "path": path,
                         "issue": f"merges two ground-like nets ({a} [{first}], {net} [{cls}]) into island "
                                  f"{island['id']} via {via}: {note}"})
    return rows


def _ground_rank(net: str) -> int:
    if net.upper() in ("GND", "GROUND", "0V"):
        return 0
    if _GROUND.search(net):
        return 1
    if _SHIELD.search(net):
        return 2
    return 3


class _Union:
    def __init__(self):
        self.parent: dict[str, str] = {}

    def find(self, item: str) -> str:
        self.parent.setdefault(item, item)
        while self.parent[item] != item:
            self.parent[item] = self.parent[self.parent[item]]
            item = self.parent[item]
        return item

    def join(self, items: list[str]) -> None:
        roots = [self.find(item) for item in items]
        for root in roots[1:]:
            self.parent[root] = roots[0]


def analyse(document: dict, *, r_bridge: float = DEFAULT_R_BRIDGE, rules: list[tuple[str, str]] | None = None,
            main: str | None = None) -> dict:
    """The islands report for one export document (JSON-ready)."""
    netlist = Netlist(document)
    classes = classify_parts(netlist, r_bridge=r_bridge, rules=rules)
    nets = netlist.nets
    union = _Union()
    for net in nets:
        union.find(net)
    for designator, part in netlist.parts.items():
        if classes[designator]["role"] == "merge" and part.nets:
            union.join(part.nets)
    groups: dict[str, list[str]] = {}
    for net in nets:
        groups.setdefault(union.find(net), []).append(net)
    merging_nets = {net for d, p in netlist.parts.items() if classes[d]["role"] == "merge" for net in p.nets}
    connector_nets = {net for d, p in netlist.parts.items() if classes[d]["role"] == "connector" for net in p.nets}
    bridges_at: dict[str, set[str]] = {}
    for designator, part in netlist.parts.items():
        if classes[designator]["role"] == "bridge":
            for net in part.nets:
                bridges_at.setdefault(net, set()).add(designator)

    raw = []
    for members in groups.values():
        members.sort(key=lambda n: (_ground_rank(n), -len(nets[n]), n))
        pins = sum(len(nets[n]) for n in members)
        # Significant: ground-like, a merging part's net, a connector pin (mains L/N at an inlet that only feeds a
        # transformer and a Y-cap), or two+ bridging parts of which one isolates (a transformer winding + its snubber).
        # A lone pin (a net-name tie, an unused pad) and a resistor-divider midpoint stay floating.
        bridging = {d for n in members for d in bridges_at.get(n, ())}
        significant = (any(_ground_rank(n) < 3 for n in members)
                       or (pins > 1 and any(n in merging_nets or n in connector_nets for n in members))
                       or (len(bridging) >= 2 and any(classes[d]["kind"] in ISOLATING for d in bridging)))
        if _ground_rank(members[0]) < 3:
            name = members[0]
        else:
            name = max(members, key=lambda n: (len(nets[n]), -len(n), n))
        raw.append({"name": name, "nets": sorted(members), "pin_count": pins, "significant": significant})
    raw.sort(key=lambda i: (not i["significant"], _ground_rank(i["name"]), -i["pin_count"], i["name"]))
    if main is not None:
        main_net = next((n for n in nets if n.lower() == main.lower()), None)
        if main_net is None:
            raise IslandsError(f"--main: no net {main!r} in this design")
    else:
        main_net = next((n for n in nets if n.upper() == "GND"), None)
    warnings = []
    island_of: dict[str, str] = {}
    islands = []
    for index, island in enumerate(raw, 1):
        island["id"] = f"I{index}" if island["significant"] else f"F{index}"
        for net in island["nets"]:
            island_of[net] = island["id"]
        islands.append(island)
    if main_net:
        main_id = island_of[main_net]
    else:
        candidates = {}
        for net in sorted(nets, key=lambda n: (-len(nets[n]), n)):
            if _GROUND.search(net) and not _NOT_MAIN.search(net):
                candidates.setdefault(island_of[net], net)
        pool = [i for i in islands if i["id"] in candidates] or [i for i in islands if i["significant"]]
        main_id = max(pool, key=lambda i: i["pin_count"], default={"id": None})["id"]
        if len(candidates) != 1 and main_id is not None:
            named = ", ".join(candidates.values()) or "none ground-like"
            warnings.append(f"no net named GND: main island {main_id} picked by size (candidates: {named}); "
                            "name the reference with --main")
    by_id = {i["id"]: i for i in islands}

    for island in islands:
        island["main"] = island["id"] == main_id
        island["connectors"] = {}
        island["parts"] = 0
    for designator, part in netlist.parts.items():
        role = classes[designator]["role"]
        touched = sorted({island_of[n] for n in part.nets})
        if role == "connector":
            for pin, net in part.pins.items():
                by_id[island_of[net]]["connectors"].setdefault(designator, []).append(pin)
        elif role == "merge" and touched:
            by_id[touched[0]]["parts"] += 1

    # Barriers: bridge parts + the floating islands they connect.
    bridges = []
    barrier_union = _Union()
    for designator, part in netlist.parts.items():
        if classes[designator]["role"] != "bridge":
            continue
        sides: dict[str, list[str]] = {}
        for pin, net in part.pins.items():
            sides.setdefault(island_of[net], []).append(pin)
        if len(sides) < 2:
            continue
        unverified = classes[designator]["kind"] == "mechanical"
        bridges.append({"part": designator, "kind": classes[designator]["kind"], "value": part.value_text,
                        "value_si": part.value, "description": part.description,
                        "islands": {iid: pins for iid, pins in sorted(sides.items())},
                        **({"unverified": True, "role": f"unverified (mechanical, {len(part.nets)} nets)"} if unverified else {})})
        floating = [iid for iid in sides if not by_id[iid]["significant"]]
        barrier_union.join([f"part:{designator}"] + [f"isl:{iid}" for iid in floating])
    barrier_groups: dict[str, dict] = {}
    for bridge in bridges:
        key = barrier_union.find(f"part:{bridge['part']}")
        group = barrier_groups.setdefault(key, {"parts": [], "islands": set(), "via": set()})
        group["parts"].append(bridge["part"])
        for iid in bridge["islands"]:
            (group["islands"] if by_id[iid]["significant"] else group["via"]).add(iid)
    barriers = []
    for group in barrier_groups.values():
        if len(group["islands"]) < 2:
            continue
        barriers.append({"islands": sorted(group["islands"], key=_id_key),
                         "names": [by_id[i]["name"] for i in sorted(group["islands"], key=_id_key)],
                         "parts": sorted(group["parts"], key=_natural),
                         "via_floating": sorted(group["via"], key=_id_key)})
    barriers.sort(key=lambda b: [_id_key(i) for i in b["islands"]])

    bridge_by_part = {b["part"]: b for b in bridges}
    summary = []
    for island in islands:
        if not island["significant"] or island["main"]:
            continue
        rows: dict[tuple, list[str]] = {}
        for barrier in barriers:
            if island["id"] in barrier["islands"]:
                others = tuple(i for i in barrier["islands"] if i != island["id"])
                rows.setdefault(others, []).extend(barrier["parts"])
        for others, parts in sorted(rows.items(), key=lambda item: (main_id not in item[0], [_id_key(i) for i in item[0]])):
            summary.append({"island": island["name"], "id": island["id"], "to": [by_id[i]["name"] for i in others],
                            "to_ids": list(others), "to_main": main_id in others,
                            "parts": [_part_label(netlist.parts[d], bridge_by_part[d]["kind"])
                                      + (f" [{bridge_by_part[d]['role']}]" if bridge_by_part[d].get("unverified") else "")
                                      for d in sorted(parts, key=_natural)],
                            **({"unverified": sorted(d for d in parts if bridge_by_part[d].get("unverified"))}
                               if any(bridge_by_part[d].get("unverified") for d in parts) else {})})

    split = []
    for designator, part in netlist.parts.items():
        if classes[designator]["role"] != "connector":
            continue
        touched = sorted({island_of[n] for n in part.nets if by_id[island_of[n]]["significant"]}, key=_id_key)
        if len(touched) > 1:
            split.append({"part": designator, "islands": touched, "names": [by_id[i]["name"] for i in touched]})

    review = _ground_merges(netlist, classes, islands)
    for designator, part in netlist.parts.items():
        cls = classes[designator]
        if part.dnp_value and part.fitted and cls["role"] == "open":
            review.append({"part": designator, "issue": f"fitted flag vs DNP value: exported as fitted but "
                           f"{part.dnp_value!r} says not populated; treated as open (not merged)",
                           "value": part.dnp_value})
        if (cls["role"] == "merge" and part.kind in ("resistor", "thermistor") and part.value is not None
                and part.value < 1 and len(part.nets) >= 2
                and re.match(r"^\s*\d+(?:[.,]\d+)?\s*m(?![eE][gG])", part.value_text)):
            review.append({"part": designator, "issue": f"value {part.value_text!r} read as {part.value:g} ohm "
                           "(lowercase m = milli) and merges its nets; if 1M (mega) was meant it is a bridge",
                           "value": part.value_text})
        if cls["source"] != "auto":
            continue
        if part.kind == "mechanical" and len(part.nets) >= 2 and part.fitted:
            review.append({"part": designator, "issue": f"unverified bridge: mechanical part on {len(part.nets)} nets "
                           f"({', '.join(part.nets[:4])}); not merged and not a proven separation (it may bond them); "
                           "set a rule (merge/bridge/connector) once checked", "description": part.description})
        if part.kind == "isolator" and "hall" in part.reason and part.fitted:
            review.append({"part": designator, "issue": "hall current sensor: treated as an isolator; its sensed "
                           "conductor pins are a DC path that is not merged here", "description": part.description})
        if part.kind == "relay" and part.fitted:
            review.append({"part": designator, "issue": "relay: treated as a bridge (coil and contacts not merged); "
                                                        "check which side its contacts belong to",
                           "description": part.description})
        elif part.kind in ("resistor", "thermistor") and part.value_source == "description" and part.fitted:
            review.append({"part": designator, "issue": f"value {part.value_text!r} not parsed; used the description "
                                                        f"value {format_ohm(part.value)}", "value": part.value_text})
        if part.kind == "unknown":
            review.append({"part": designator, "issue": "unclassified (merged)", "description": part.description})
        elif part.kind in ("resistor", "thermistor") and part.value is None and part.fitted:
            review.append({"part": designator, "issue": "resistor value not parsed (merged)", "value": part.value_text})
        elif part.kind == "connector" and re.search(r"RJ-?45|8P8C|modular\s+jack", part.text(), re.IGNORECASE):
            review.append({"part": designator, "issue": f"RJ45 jack without a magnetics keyword: treated as a plain "
                                                        f"connector; set {PARAMETER}=magnetics_connector if it has "
                                                        "integrated magnetics", "description": part.description})

    counts: dict[str, int] = {}
    for cls in classes.values():
        counts[cls["role"]] = counts.get(cls["role"], 0) + 1
    return {"schema": "org.etch.islands", "version": 1, "r_bridge_ohm": r_bridge,
            "main_island": main_id, "role_counts": dict(sorted(counts.items())), "warnings": warnings,
            "islands": [{key: island[key] for key in ("id", "name", "main", "significant", "pin_count", "parts", "nets",
                                                       "connectors")} for island in islands],
            "barriers": barriers, "summary": summary, "bridges": bridges, "split_connectors": split,
            "review": review,
            "parts": {d: {**classes[d], "value": netlist.parts[d].value_text, "value_si": netlist.parts[d].value,
                          "fitted": netlist.parts[d].fitted} for d in netlist.parts},
            **({"partial": True, "failed_scopes": document.get("failed_scopes") or []} if document.get("partial") else {})}


def format_ohm(value: float) -> str:
    for scale, suffix in ((1e9, "G"), (1e6, "M"), (1e3, "k")):
        if value >= scale:
            return f"{value / scale:g}{suffix}"
    return f"{value:g}"


def _natural(text: str) -> list:
    return [int(t) if t.isdigit() else t.lower() for t in re.split(r"(\d+)", text)]


def _id_key(iid: str) -> tuple:
    return (iid[0] != "I", int(iid[1:]))


def _part_label(part: Part, kind: str) -> str:
    shown = format_ohm(part.value) if part.value_source == "description" and part.value is not None else part.value_text
    value = f" {shown}" if shown and kind in ("capacitor", "resistor", "thermistor") else ""
    return f"{part.designator} ({kind}{value})"


def format_text(report: dict, *, nets_shown: int = 6) -> list[str]:
    """Compact text: significant islands, the island -> bridged-to table, review items."""
    significant = [i for i in report["islands"] if i["significant"]]
    floating = len(report["islands"]) - len(significant)
    lines = [f"islands: {len(significant)} (+{floating} floating nodes between bridging parts), main {report['main_island']}, "
             f"r-bridge {format_ohm(report['r_bridge_ohm'])} ohm; parts by role: "
             + ", ".join(f"{k} {v}" for k, v in report["role_counts"].items())]
    if report.get("partial"):
        lines.append("WARNING: partial export; islands may be incomplete")
    for warning in report.get("warnings") or []:
        lines.append(f"WARNING: {warning}")
    for row in report["review"]:
        if row.get("ground_merge"):
            lines.append(f"WARNING {row['part']} {row['issue']}")
    for island in significant:
        nets = ", ".join(island["nets"][:nets_shown]) + (f" +{len(island['nets']) - nets_shown}" if len(island["nets"]) > nets_shown else "")
        conns = list(island["connectors"].items())          # every connector pin, never truncated
        conn_text = "; ".join(f"{d}.{','.join(p)}" for d, p in conns)
        lines.append(f"{island['id']}{' (main)' if island['main'] else ''} {island['name']}: {len(island['nets'])} nets, "
                     f"{island['parts']} parts; nets {nets}" + (f"; connectors {conn_text}" if conns else ""))
    lines.append("island -> bridged to : parts")
    for row in report["summary"]:
        lines.append(f"  {row['island']} -> {' + '.join(row['to'])} : {', '.join(row['parts'])}")
    others = [b for b in report["barriers"] if not any(r["id"] in b["islands"] for r in report["summary"])]
    for barrier in others:
        lines.append(f"  {' <-> '.join(barrier['names'])} : {', '.join(barrier['parts'])}")
    if report["split_connectors"]:
        lines.append("connectors spanning islands: " + "; ".join(
            f"{row['part']} ({' / '.join(row['names'])})" for row in report["split_connectors"]))
    overridden = [f"{d} {p['kind']}/{p['role']} ({p['reason'].split(';')[0]})" for d, p in report["parts"].items()
                  if p["source"] != "auto"]
    if overridden:
        lines.append("overrides: " + "; ".join(overridden))
    for row in (r for r in report["review"] if not r.get("ground_merge")):
        lines.append(f"review {row['part']}: {row['issue']}" + (f" [{row.get('description')}]" if row.get("description") else ""))
    return lines
