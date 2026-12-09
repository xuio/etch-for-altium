"""``etch trace`` and ``etch spice``: sub-circuits over one ``etch export`` document (no Altium).

``trace`` walks the netlist graph (:class:`netgraph.Netlist`) from a net or part, part-hop by part-hop, and stops at
supply and ground nets (name-classified by :func:`netgraph.net_role`) so a trace does not flood the board; every stop
is reported with its reason.

``spice`` writes a SPICE netlist of a selection (parts, nets + depth, or sheets). Dialect: plain SPICE as read by
LTspice and fastspice (``*`` comments, ``.subckt``/``.ends``, ``.model``, numbers in plain exponent form, no engine
options), which ngspice also parses. Values come only from :func:`netgraph.parse_si` over the BOM value; a value is
never invented. A part without a parseable value, or not fitted / DNP, is left out (an open) with a comment and a
``review`` entry; the CLI exits 3 unless ``--allow-incomplete``. ICs and every part without a two-terminal model are
``.subckt`` stubs (empty bodies, i.e. open) with one port per pin. Nets that leave the selection become ports of
a wrapper ``.subckt``; the ground net maps to node ``0`` only when it is ground-classified (or named with
``--ground``). Output is deterministic (no dates): same export + selection = same bytes.
"""
from __future__ import annotations

import fnmatch
import re
from typing import Any

from . import __version__
from .etch_design import pin_ref, split_pin
from .netgraph import KINDS, Netlist, Part, _description_value, ground_class, net_role

TRACE_SCHEMA = "org.etch.trace"
#: Part kinds a trace includes but does not walk past unless --stop-kinds says otherwise (``none`` = walk through all).
DEFAULT_STOP_KINDS = ("ic", "connector")
SPICE_SCHEMA = "org.etch.spice"
INCOMPLETE_EXIT = 3
#: Review kinds that leave a part out (open) because the tool cannot be sure: the CLI exits 3 on any of them.
INCOMPLETE_KINDS = ("dnp", "no_value", "jumper_open", "dc_loop")
#: Line width of the written netlist: longer statements continue on ``+`` lines, longer comments on ``*`` lines.
WIDTH = 80


class CircuitError(ValueError):
    pass


def _source(document: dict) -> dict:
    project = document.get("project") or {}
    name = project.get("name") if isinstance(project, dict) else str(project)
    return {"project": name or "", "content_sha256": document.get("content_sha256") or "",
            "export_version": document.get("version") or "", "etch_version": __version__}


def _natural(text: str) -> tuple:
    """Natural sort key; ties (R01/R1, gnd/GND) are broken on the raw string, never on export order."""
    return [int(t) if t.isdigit() else t.lower() for t in re.split(r"(\d+)", text)], text


def _resolve_nets(netlist: Netlist, patterns: list[str]) -> list[str]:
    found: list[str] = []
    for pattern in patterns:
        hits = [n for n in netlist.nets if fnmatch.fnmatchcase(n.lower(), pattern.lower())]
        if not hits and (net := netlist.pin_net.get(pin_ref(*split_pin(pattern)))):
            hits = [net]                       # a pin (R1-1 or R1.1) names the net on it
        if not hits:
            raise CircuitError(f"no net matches {pattern!r}")
        found += [n for n in sorted(hits, key=_natural) if n not in found]
    return found


def _resolve_parts(netlist: Netlist, patterns: list[str]) -> list[str]:
    found: list[str] = []
    for pattern in patterns:
        hits = netlist.match(pattern)
        if not hits and pin_ref(*split_pin(pattern)) in netlist.pin_net:
            hits = [split_pin(pattern)[0]]     # a pin (R1-1 or R1.1) names its part
        if not hits:
            raise CircuitError(f"no part matches {pattern!r}")
        found += [d for d in sorted(hits, key=_natural) if d not in found]
    return found


def _split(values: list[str] | None) -> list[str]:
    return [item.strip() for value in values or [] for item in str(value).split(",") if item.strip()]


# --------------------------------------------------------------------------------------------------------- trace
def stop_kind_set(stop_kinds: list[str] | None) -> set[str]:
    """``--stop-kinds`` -> kinds; empty = the default (ic, connector), ``none`` = no kind stops the walk."""
    wanted = [k.lower() for k in _split(stop_kinds)]
    if not wanted:
        return set(DEFAULT_STOP_KINDS)
    if "none" in wanted:
        if len(wanted) > 1:
            raise CircuitError("--stop-kinds none cannot be combined with other kinds")
        return set()
    unknown = [k for k in wanted if k not in KINDS]
    if unknown:
        raise CircuitError(f"unknown --stop-kinds {', '.join(unknown)}; valid: none, {', '.join(KINDS)}")
    return set(wanted)


def trace(document: dict, *, nets: list[str] | None = None, parts: list[str] | None = None, depth: int = 2,
          through: list[str] | None = None, stop: list[str] | None = None, max_fanout: int = 0,
          stop_kinds: list[str] | None = None) -> dict:
    """Parts and nets within ``depth`` part-hops of the start nets/parts.

    Depth 1 = the parts on the start nets (and their other nets); each further level adds the parts on those nets.
    A net is not expanded when it is supply/ground-like (unless named in ``through``), named in ``stop``, has more
    than ``max_fanout`` pins (0 = no limit), or was reached only through a part whose kind is in ``stop_kinds``
    (default :data:`DEFAULT_STOP_KINDS`; ``["none"]`` walks through every kind).
    """
    netlist = Netlist(document)
    start_nets = _resolve_nets(netlist, _split(nets))
    start_parts = _resolve_parts(netlist, _split(parts))
    if not start_nets and not start_parts:
        raise CircuitError("trace needs --net and/or --part")
    if depth < 0:
        raise CircuitError("depth must be >= 0")
    through_set = set(_resolve_nets(netlist, _split(through))) if through else set()
    stop_set = set(_resolve_nets(netlist, _split(stop))) if stop else set()
    kinds = stop_kind_set(stop_kinds)
    parts_of: dict[str, list[str]] = {n: sorted({split_pin(p)[0] for p in pins}, key=_natural)
                                      for n, pins in netlist.nets.items()}
    net_depth: dict[str, int] = {}
    part_depth: dict[str, int] = {}
    stopped: dict[str, dict] = {}

    def stop_reason(net: str) -> str | None:
        if net in through_set:
            return None
        if net in stop_set:
            return "named in --stop"
        role = net_role(net)
        if role:
            return f"{role[0]} ({role[1]})"
        if max_fanout and len(netlist.nets[net]) > max_fanout:
            return f"fan-out {len(netlist.nets[net])} pins > {max_fanout}"
        return None

    def reach_net(net: str, level: int, via: str | None) -> bool:
        reason = stop_reason(net)
        if reason and net not in start_nets:
            entry = stopped.setdefault(net, {"net": net, "reason": reason, "pins": len(netlist.nets[net]), "via": []})
            if via and via not in entry["via"]:
                entry["via"].append(via)
            return False
        if net not in net_depth:
            net_depth[net] = level
            return True
        return False

    frontier: list[str] = []
    for net in start_nets:
        net_depth[net] = 0
        frontier.append(net)
    for designator in start_parts:
        part_depth[designator] = 0
        for pin, net in netlist.parts[designator].pins.items():
            if reach_net(net, 0, pin_ref(designator, pin)):
                frontier.append(net)
    for level in range(1, depth + 1):
        new_parts = [d for net in frontier for d in parts_of.get(net, []) if d not in part_depth]
        frontier = []
        for designator in dict.fromkeys(new_parts):
            part_depth[designator] = level
            part = netlist.parts[designator]
            if part.kind in kinds:
                for pin, net in part.pins.items():
                    if net not in net_depth:
                        reason = stop_reason(net) or f"behind {part.kind} part (--stop-kinds)"
                        entry = stopped.setdefault(net, {"net": net, "reason": reason,
                                                         "pins": len(netlist.nets[net]), "via": []})
                        entry["via"].append(pin_ref(designator, pin))
                continue
            for pin, net in part.pins.items():
                if reach_net(net, level, pin_ref(designator, pin)):
                    frontier.append(net)
    for net in list(stopped):
        if net in net_depth:
            del stopped[net]
    part_rows = []
    for designator in sorted(part_depth, key=lambda d: (part_depth[d], _natural(d))):
        part = netlist.parts[designator]
        part_rows.append({"designator": designator, "depth": part_depth[designator], "kind": part.kind,
                          "value": part.value_text or part.comment, "value_si": part.value, "fitted": part.fitted,
                          "pins": dict(part.pins)})
    net_rows = [{"net": n, "depth": net_depth[n], "pins": len(netlist.nets[n]),
                 "role": (net_role(n) or ("signal", ""))[0]}
                for n in sorted(net_depth, key=lambda n: (net_depth[n], _natural(n)))]
    return {"schema": TRACE_SCHEMA, "version": 1, "source": _source(document),
            "start": {"nets": start_nets, "parts": start_parts}, "depth": depth, "stop_kinds": sorted(kinds),
            "parts": part_rows, "nets": net_rows, "stopped": sorted(stopped.values(), key=lambda s: _natural(s["net"])),
            "partial": bool(document.get("partial")), "failed_scopes": document.get("failed_scopes") or []}


def format_trace(report: dict) -> list[str]:
    start = ", ".join(report["start"]["nets"] + report["start"]["parts"])
    lines = [f"trace {start} depth {report['depth']}: {len(report['parts'])} parts, {len(report['nets'])} nets, "
             f"{len(report['stopped'])} stops"]
    if report.get("partial"):
        scopes = [s.get("scope", "?") if isinstance(s, dict) else str(s) for s in report["failed_scopes"]]
        lines.append(f"WARNING partial export (failed scopes: {', '.join(scopes) or '?'})")
    reached = {row["net"] for row in report["nets"]}
    stops = {row["net"] for row in report["stopped"]}
    for row in report["parts"]:
        nets = " ".join(f"{pin}={net}{'*' if net in stops else '' if net in reached else '?'}"
                        for pin, net in sorted(row["pins"].items(), key=lambda kv: _natural(kv[0])))
        fitted = "" if row["fitted"] else " NOT FITTED"
        lines.append(f"  d{row['depth']} {row['designator']:<8} {row['kind']:<11} {row['value'] or '-':<14}{fitted} {nets}")
    for row in report["stopped"]:
        lines.append(f"  stop {row['net']} [{row['reason']}, {row['pins']} pins] via {', '.join(row['via'])}")
    lines.append("  (* = stopped net, ? = beyond depth)")
    return lines


# --------------------------------------------------------------------------------------------------------- spice
_TWO_TERMINAL = {"resistor": "R", "thermistor": "R", "capacitor": "C", "inductor": "L", "ferrite": "L", "diode": "D"}
_SHORT_KINDS = {"net_tie"}
#: Ground names mapped to node 0 without --ground (a lone VSS or GND_SENSE is NOT: it goes to review).
_AUTO_GROUND = re.compile(r"^(?:[ADPS]?GND[ADPS]?|GROUND|[AD]GROUND|0V)$", re.IGNORECASE)
#: Plausible ranges; a value outside is refused (open + review), e.g. ``1MF`` (M = mega) or a mis-read code.
_RANGE = {"C": (1e-13, 0.1, "0.1 pF..100 mF"), "L": (1e-9, 1.0, "1 nH..1 H")}
_ANODE = ("a", "anode", "+")
_CATHODE = ("k", "cathode", "c", "-")


def _diode_pins(pins: list[tuple[str, str]]) -> tuple[str, str, str] | None:
    """(anode pin, cathode pin, rule) for a two-pin diode, or None when the pins do not say."""
    names = {pin.strip().lower(): pin for pin, _ in pins}
    anode = next((names[n] for n in _ANODE if n in names), None)
    cathode = next((names[n] for n in _CATHODE if n in names), None)
    if anode and cathode and anode != cathode:
        return anode, cathode, f"pin names {anode}=anode {cathode}=cathode"
    if set(names) == {"1", "2"}:
        return "2", "1", "numeric pins: ASSUMED pin 1 = cathode, pin 2 = anode (no pin names in the export)"
    return None


def select(document: dict, netlist: Netlist, *, parts: list[str] | None = None, nets: list[str] | None = None,
           depth: int = 1, sheets: list[str] | None = None, **trace_args: Any) -> tuple[list[str], str]:
    chosen: list[str] = []
    labels = []
    if parts:
        chosen += _resolve_parts(netlist, _split(parts))
        labels.append("parts " + ",".join(_split(parts)))
    if nets:
        if depth < 1:
            raise CircuitError("spice --nets needs --depth >= 1 (depth 0 selects no parts)")
        report = trace(document, nets=nets, depth=depth, **trace_args)
        chosen += [row["designator"] for row in report["parts"]]
        labels.append(f"nets {','.join(_split(nets))} depth {depth}")
    if sheets:
        globs = [g.lower() for g in _split(sheets)]
        hits = [d for d, c in (document.get("components") or {}).items()
                if any(fnmatch.fnmatchcase(str(c.get("sheet") or "").lower(), g) for g in globs)]
        if not hits:
            raise CircuitError(f"no part on a sheet matching {', '.join(_split(sheets))}")
        chosen += hits
        labels.append("sheets " + ",".join(_split(sheets)))
    if not chosen:
        raise CircuitError(f"selection is empty ({'; '.join(labels)})" if labels else "spice needs --parts, --nets or --sheet")
    return sorted(dict.fromkeys(chosen), key=_natural), "; ".join(labels)


#: Per-dialect writer rules. Values, node names and topology are identical in every dialect; only comment syntax
#: differs. No dialect gets engine options, Rser/Cpar, unit suffixes (µ, Ω, Meg) or a title/.end (the file is an
#: include library: the bench that .include's it owns the title line, analysis and .end).
DIALECTS = {
    "ltspice": {"label": "LTspice / fastspice", "inline": ";"},
    "ngspice": {"label": "ngspice", "inline": "$"},
    "spice3": {"label": "Berkeley SPICE3: no inline comments, they go on the line above", "inline": None},
    "xyce": {"label": "Xyce", "inline": ";"},
}
DIALECT_ALIASES = {"fastspice": "ltspice"}
#: Accepted --dialect values (CLI choices; the MCP enum derives from them).
DIALECT_CHOICES = ("ltspice", "fastspice", "ngspice", "spice3", "xyce")


def canonical_dialect(dialect: str | None) -> str:
    name = DIALECT_ALIASES.get((dialect or "ltspice").lower(), (dialect or "ltspice").lower())
    if name not in DIALECTS:
        raise CircuitError(f"unknown dialect {dialect!r}; valid: {', '.join([*DIALECTS, *DIALECT_ALIASES])}")
    return name


def render(model: list, dialect: str) -> str:
    """Lines (str) and (statement, inline comment) pairs -> netlist text in one dialect."""
    inline = DIALECTS[dialect]["inline"]
    out: list[str] = []
    fold = {"±": "+/-", "µ": "u", "μ": "u", "Ω": "ohm", "°": "deg"}
    for line in model:
        if isinstance(line, tuple):
            text, comment = line
            if inline and len(text) + len(comment) + 4 <= WIDTH:
                out.append(f"{text}  {inline} {comment}")
            else:
                out += _wrap_comment(f"* {comment}") + _wrap_statement(text)
        elif line.startswith("*"):
            out += _wrap_comment(line)
        else:
            out += _wrap_statement(line)
    text = "\n".join(out) + "\n"
    # ASCII only: some engines read decks as Latin-1/UTF-16; comments keep their meaning folded.
    return "".join(fold.get(ch, ch if ord(ch) < 128 else "?") for ch in text)


def _wrap_statement(text: str) -> list[str]:
    """A statement longer than :data:`WIDTH` split at spaces onto ``+`` continuation lines."""
    if len(text) <= WIDTH:
        return [text]
    lines, current = [], ""
    for token in text.split(" "):
        if current and len(current) + 1 + len(token) > WIDTH:
            lines.append(current)
            current = "+ " + token
        else:
            current = f"{current} {token}" if current else token
    return lines + [current]


def _wrap_comment(text: str) -> list[str]:
    """A ``*`` comment longer than :data:`WIDTH` split at spaces onto further ``*   `` lines (words never broken)."""
    if len(text) <= WIDTH:
        return [text]
    lead = re.match(r"\*\s*", text).group()
    lines, current = [], ""
    for token in text[len(lead):].split(" "):
        if current and len(current) + 1 + len(token) > WIDTH:
            lines.append(current)
            current = "*     " + token
        else:
            current = f"{current} {token}" if current else lead + token
    return lines + [current]


def _node_names(nets: list[str], ground: set[str]) -> dict[str, str]:
    """Deterministic, case-insensitively unique SPICE node names ([A-Za-z0-9_], ground -> 0)."""
    names: dict[str, str] = {}
    taken = {"0", "gnd", "gnd!"}          # ngspice treats a node named gnd as ground, even inside a .subckt
    for net in sorted(nets, key=_natural):
        if net in ground:
            names[net] = "0"
            continue
        base = re.sub(r"[^A-Za-z0-9_]", "_", net) or "n"
        if not base[0].isalpha():
            base = "n" + base
        name, k = base, 2
        while name.lower() in taken:
            name, k = f"{base}_{k}", k + 1
        taken.add(name.lower())
        names[net] = name
    return names


def _number(value: float) -> str:
    return f"{value:.6g}"


def _element_name(letter: str, designator: str) -> str:
    clean = re.sub(r"[^A-Za-z0-9_]", "_", designator)
    return clean if clean[:1].upper() == letter else f"{letter}_{clean}"


def spice(document: dict, *, parts: list[str] | None = None, nets: list[str] | None = None, depth: int = 1,
          sheets: list[str] | None = None, ground: list[str] | None = None, name: str = "ETCH_SELECTION",
          dialect: str = "ltspice", ports: list[str] | None = None, close: list[str] | None = None,
          leak: float | None = None, **trace_args: Any) -> dict:
    """Netlist text + review of one selection; see the module docstring for the rules."""
    dialect = canonical_dialect(dialect)
    if leak is not None and not leak > 0:
        raise CircuitError("--leak must be a resistance > 0 (e.g. 1e12)")
    netlist = Netlist(document)
    chosen, label = select(document, netlist, parts=parts, nets=nets, depth=depth, sheets=sheets, **trace_args)
    used = sorted({net for d in chosen for net in netlist.parts[d].pins.values()}, key=_natural)
    review: list[dict] = []
    if ground:
        ground_nets = set(_resolve_nets(netlist, _split(ground)))
        ground_why = "named with --ground"
        odd = sorted((n for n in ground_nets if ground_class(n) != "plain"), key=_natural)
        if len(ground_nets) > 1 or odd:
            review.append({"kind": "ground", "issue": f"--ground merges {', '.join(sorted(ground_nets, key=_natural))} "
                           "into node 0" + (f"; not a plain ground: {', '.join(odd)} (shield/isolated/signal net "
                                            "shorted to the reference)" if odd else "")})
    else:
        plain = [n for n in used if ground_class(n) == "plain"]
        simple = [n for n in plain if _AUTO_GROUND.match(n)]
        exact = [n for n in simple if n.upper() in ("GND", "GROUND", "0V")]
        ground_nets = set(simple if len(simple) == 1 else exact if len(exact) == 1 else [])
        ground_why = "auto: the one plain ground name (GND/AGND/GROUND/0V style)"
        if len(plain) > len(ground_nets):
            review.append({"kind": "ground", "issue": f"ground-like nets ({', '.join(plain)}): "
                           f"{', '.join(sorted(ground_nets)) or 'none'} mapped to 0, the others are ports; "
                           "name the reference with --ground"})
    selected = set(chosen)
    closed = set(_resolve_parts(netlist, _split(close))) if close else set()
    not_jumpers = sorted((d for d in closed if netlist.parts[d].kind != "jumper"), key=_natural)
    if not_jumpers:
        raise CircuitError(f"--close only closes jumpers; not a jumper: {', '.join(not_jumpers)}")
    forced = set(_resolve_nets(netlist, _split(ports))) if ports else set()
    if forced - set(used):
        raise CircuitError(f"--port nets not on the selection: {', '.join(sorted(forced - set(used)))}")
    if forced & ground_nets:
        raise CircuitError(f"--port net is the ground node: {', '.join(sorted(forced & ground_nets))}")
    ports = [n for n in used if n not in ground_nets
             and (n in forced or any(split_pin(p)[0] not in selected for p in netlist.nets.get(n, [])))]
    node = _node_names(used, ground_nets)
    subckt = re.sub(r"[^A-Za-z0-9_]", "_", name) or "ETCH_SELECTION"
    parent: dict[str, str] = {}
    has_l: dict[str, bool] = {}

    def find(n: str) -> str:
        while parent.get(n, n) != n:
            n = parent[n]
        return n

    def dc_loop(designator: str, row: dict, a: str, b: str, inductive: bool) -> bool:
        """True (element dropped + reviewed) when a 0 V link / inductor would close a loop of 0 V links and
        inductors (a singular DC matrix); else joins a and b."""
        ra, rb = find(a), find(b)
        if ra != rb:
            parent[ra] = rb
            has_l[rb] = has_l.get(ra, False) or has_l.get(rb, False) or inductive
            return False
        exact = a == b or not (inductive or has_l.get(ra, False))
        kind = "redundant_short" if exact else "dc_loop"
        what = ("both ends on the same node" if a == b else
                "ends already joined by 0 V links" if exact else "closes a loop of 0 V links / inductors")
        body.append(f"* {designator} ({netlist.parts[designator].kind}) OMITTED: {what} (singular at DC)")
        review.append({"kind": kind, "designator": designator, "issue": f"{what}: left out" +
                       ("" if exact else " (open); the loop changes AC behaviour, model it by hand")})
        row["status"] = "omitted"
        elements.append(row)
        return True

    body: list[str] = []
    stubs: list[str] = []
    models: list[str] = []
    elements = []
    # 0 V links first, so a loop of links and inductors drops the inductor (the link sets the DC operating point)
    def link_first(designator: str) -> bool:
        part = netlist.parts[designator]
        return not (part.kind == "resistor" and part.value == 0 or part.kind in _SHORT_KINDS or designator in closed)

    for designator in sorted(chosen, key=link_first):
        part = netlist.parts[designator]
        pins = sorted(part.pins.items(), key=lambda kv: _natural(kv[0]))
        where = " ".join(f"{pin}={net}" for pin, net in pins)
        bom = (part.value_text or part.comment or "-").replace("\n", " ")
        row = {"designator": designator, "kind": part.kind, "bom_value": part.value_text, "comment": part.comment,
               "value_si": None, "element": None, "status": "stub"}
        if not part.fitted or part.dnp_value:
            why = "not fitted" if not part.fitted else f"DNP mark in value {part.dnp_value!r}"
            body.append(f"* {designator} ({part.kind}, {bom}) OMITTED (open): {why}; pins {where}")
            review.append({"kind": "dnp", "designator": designator, "issue": f"{why}: left out (open)"})
            row["status"] = "omitted"
            elements.append(row)
            continue
        letter = _TWO_TERMINAL.get(part.kind)
        if part.kind == "jumper" and designator in closed and len(pins) != 2:
            body.append(f"* {designator} jumper {bom} OMITTED (open): --close needs a 2-pin jumper, it has {len(pins)} "
                        f"pins; pins {where}")
            review.append({"kind": "jumper_open", "designator": designator,
                           "issue": f"--close on a {len(pins)}-pin jumper: which pins connect is unknown; left open"})
            row["status"] = "omitted"
            elements.append(row)
            continue
        if part.kind == "jumper" and designator not in closed:
            body.append(f"* {designator} jumper {bom} OMITTED (open): jumper state unknown; pins {where}")
            review.append({"kind": "jumper_open", "designator": designator,
                           "issue": f"jumper state unknown: left open; pass --close {designator} if it is closed"})
            row["status"] = "omitted"
            elements.append(row)
            continue
        if part.kind == "resistor" and part.value == 0 or part.kind in _SHORT_KINDS or designator in closed:
            if len(pins) == 2:
                if dc_loop(designator, row, node[pins[0][1]], node[pins[1][1]], False):
                    continue
                ename = _element_name("V", designator)
                why = "closed with --close" if designator in closed and part.kind != "net_tie" else "0 ohm link"
                body.append(f"* {designator} {part.kind} {bom}: {why} as a 0 V source")
                body.append(f"{ename} {node[pins[0][1]]} {node[pins[1][1]]} 0")
                row.update(element=ename, status="short", value_si=0.0)
                elements.append(row)
                continue
        if letter and len(pins) == 2:
            value = part.value
            source = part.value_source
            if part.kind == "ferrite" and value is None:
                value = _description_value("inductor", f"{part.description} {part.value_text} {part.comment}")
                source = "description" if value is not None else ""
            polarity = _diode_pins(pins) if letter == "D" else None
            if letter == "D" and polarity:
                anode, cathode, rule = polarity
                ename = _element_name("D", designator)
                model = f"D_{re.sub(r'[^A-Za-z0-9_]', '_', designator)}"
                body.append(f"* {designator} diode {bom}: polarity by {rule}; model is a stub")
                body.append(f"{ename} {node[part.pins[anode]]} {node[part.pins[cathode]]} {model}")
                models.append((f".model {model} D", f"STUB: engine default diode, not {part.part_number or bom}"))
                review.append({"kind": "model_stub", "designator": designator,
                               "issue": f"diode as default-model stub; polarity by {rule}"})
                row.update(element=ename, status="model_stub")
                elements.append(row)
                continue
            if letter == "D":
                letter = None      # pin names say nothing about polarity: a stub (open) below, reviewed
            elif value is not None and letter in _RANGE and not _RANGE[letter][0] <= value <= _RANGE[letter][1]:
                body.append(f"* {designator} ({part.kind}, BOM {bom!r}) OMITTED (open): value {_number(value)} outside "
                            f"{_RANGE[letter][2]}; pins {where}")
                review.append({"kind": "no_value", "designator": designator, "issue": f"{part.kind} value {bom!r} read "
                               f"as {_number(value)}, outside {_RANGE[letter][2]}: left out (open)"})
                row["status"] = "omitted"
                elements.append(row)
                continue
            if letter and value is None:
                body.append(f"* {designator} ({part.kind}, BOM {bom!r}) OMITTED (open): no parseable value; pins {where}")
                review.append({"kind": "no_value", "designator": designator,
                               "issue": f"{part.kind} value {bom!r} not parseable: left out (open)"})
                row["status"] = "omitted"
                elements.append(row)
                continue
        if letter == "C" and part.value is not None and re.match(r"^\s*\d+(?:[.,]\d+)?\s*m(?![A-Za-z])",
                                                                 str(part.value_text or "")):
            review.append({"kind": "ambiguous_milli", "designator": designator,
                           "issue": f"capacitor value {bom!r} read as millifarads ({_number(part.value)} F); check the BOM"})
        if letter and len(pins) == 2:
            if letter == "L" and dc_loop(designator, row, node[pins[0][1]], node[pins[1][1]], True):
                continue
            ename = _element_name(letter, designator)
            note = f"BOM {bom}" + (" (value from description)" if source == "description" else "")
            if source == "description":
                review.append({"kind": "value_from_description", "designator": designator,
                               "issue": f"value {_number(value)} read from the description, not the Value field"})
            if part.kind == "ferrite":
                note += "; ferrite bead as ideal L (no loss model)"
                review.append({"kind": "model_stub", "designator": designator,
                               "issue": "ferrite bead modelled as ideal inductor from the stated inductance"})
            elif part.kind == "thermistor":
                note += "; thermistor at its nominal value"
            body.append((f"{ename} {node[pins[0][1]]} {node[pins[1][1]]} {_number(value)}", f"{designator} {note}"))
            row.update(element=ename, status="element", value_si=value)
            elements.append(row)
            continue
        # everything else: an empty .subckt stub with one port per pin (open circuit), named pins p<number>
        if not pins:
            body.append(f"* {designator} ({part.kind}, {bom}) has no connected pins: skipped")
            row["status"] = "skipped"
            elements.append(row)
            continue
        stub = f"STUB_{re.sub(r'[^A-Za-z0-9_]', '_', designator)}"
        pin_names: list[str] = []
        for pin, _ in pins:
            base, k = f"p{re.sub(r'[^A-Za-z0-9_]', '_', pin)}", 2
            name_ = base
            while name_.lower() in {n.lower() for n in pin_names}:
                name_, k = f"{base}_{k}", k + 1
            pin_names.append(name_)
        ports_of = " ".join(pin_names)
        stubs += [f"* {designator}: {part.kind} {bom} {part.part_number}".rstrip() + " (stub: open, add a model here)",
                  f".subckt {stub} {ports_of}", ".ends"]
        ename = _element_name("X", designator)
        body.append((f"{ename} {' '.join(node[net] for _, net in pins)} {stub}", f"{designator} {part.kind} {bom}"))
        if part.kind == "diode" and len(pins) == 2:
            review.append({"kind": "model_stub", "designator": designator, "issue": "diode pins "
                           f"{', '.join(p for p, _ in pins)} do not say which is the anode: stub (open)"})
        elif part.kind in ("resistor_array", "common_mode_choke", "varistor", "clamp", "diode", "resistor",
                         "capacitor", "inductor", "ferrite", "thermistor"):
            review.append({"kind": "model_stub", "designator": designator,
                           "issue": f"{part.kind} with {len(pins)} pins has no generated model: stub (open)"})
        row.update(element=ename, status="stub")
        elements.append(row)
    if leak is not None:
        body.append(f"* --leak: {_number(leak)} ohm from every node to 0 (a DC path for nodes behind open stubs, "
                    "omitted parts or capacitors; bench aid, not part of the design)")
        body += [f"Rleak_{node[n]} {node[n]} 0 {_number(leak)}" for n in used if node[n] != "0"]
    incomplete = [r for r in review if r["kind"] in INCOMPLETE_KINDS]
    src = _source(document)
    head = [f"* etch spice netlist ({SPICE_SCHEMA} v1), etch {src['etch_version']}",
            f"* design: {src['project'] or '?'}  export sha256: {src['content_sha256'] or '?'}",
            f"* selection: {label}  ({len(chosen)} parts)",
            f"* dialect: {dialect} ({DIALECTS[dialect]['label']}); values from the BOM via etch's",
            "*   SI parser, never invented; stubs are empty .subckt (open circuit) with pins p<number>",
            *([f"* leak: {_number(leak)} ohm to 0 on every node (--leak)"] if leak is not None else []),
            f"* ground: {', '.join(sorted(ground_nets)) + ' -> node 0 (' + ground_why + ')' if ground_nets else 'none mapped to node 0'}",
            f"* ports (nets leaving the selection{', plus --port' if forced else ''}), in .subckt order: {' '.join(node[p] for p in ports) or '(none)'}"]
    if document.get("partial"):
        head.append("* WARNING: the export is partial; nets/parts may be missing")
    head.append("* node map (design net -> node):")
    head += [f"*   {net} -> {node[net]}" for net in used]
    if review:
        head.append(f"* REVIEW ({len(review)}; incomplete: {len(incomplete)}):")
        head += [f"*   {r.get('designator', '-')} [{r['kind']}] {r['issue']}" for r in review]
    model = head + [""] + stubs + ([""] if stubs else []) + \
        [f".subckt {subckt} {' '.join(node[p] for p in ports)}".rstrip()] + body + models + [f".ends {subckt}"]
    return {"schema": SPICE_SCHEMA, "version": 1, "source": src, "selection": label, "parts": chosen,
            "subckt": subckt, "ports": [{"net": p, "node": node[p]} for p in ports],
            "ground": sorted(ground_nets), "nodes": {n: node[n] for n in used}, "elements": elements,
            "review": review, "incomplete": bool(incomplete), "dialect": dialect, "netlist": render(model, dialect),
            "partial": bool(document.get("partial"))}
