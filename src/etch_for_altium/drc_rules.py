"""Board design rules for the offline copper check, read from a `pcb.rules.export` file (.RUL).

A rule has a kind, name, enabled flag, priority (1 = highest), two scope expressions and its values. Scopes are
parsed into a small AST over the offline subset (All, InNet, InNetClass, InComponent, OnLayer, IsVia, IsPad, And,
Or, parentheses). A rule whose scope leaves the subset, or whose kind the checker does not judge, is listed as
``native_only`` with a reason, never skipped silently. Per object (pair) the enabled, supported rule of the kind
with the highest priority (lowest number) whose scopes match wins, as in Altium. Numbers in Altium's scope language
are bare mil; values carry units (``5.9055mil``, ``0.15mm``); everything is held in nm.
"""

from __future__ import annotations

import re
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Iterable

NM_PER_MIL = 25_400
NM_PER_MM = 1_000_000

#: native rule kind (.RUL RULEKIND) -> the copper check class it drives
CHECKED_KINDS = {"Clearance": "Clearance", "HoleToHoleClearance": "HoleToHoleClearance",
                 "MinimumSolderMaskSliver": "MinimumSolderMaskSliver", "ViasUnderSMD": "ViasUnderSMD",
                 "UnRoutedNet": "UnRoutedNet", "Width": "Width", "ShortCircuit": "ShortCircuit",
                 "NetAntennae": "NetAntennae", "BoardOutlineClearance": "BoardOutlineClearance",
                 "HoleSize": "HoleSize"}  # HOLESIZE1B: unary, per pad/via hole (copper_check._hole_sizes)
# ANTVIA1 (VIAROWS1): NetAntennae judges vias offline (no own-net track/arc end inside); track antennae native only.
# DanglingVia (fewer than two layers) stays etch-only and advisory.
#: kinds that give the check a per-object value, not rows of their own (OFFCHK1B M2: the board's mask expansion)
VALUE_KINDS = {"SolderMaskExpansion", "PlaneConnect"}  # PlaneConnect: OFFCHK2B M3 + PLANERULE1 (plane joins by
#: rule + style); PlaneClearance: native-only again (PLANERULE1: native joins a rule-covered via whatever the gap)
BINARY_KINDS = {"Clearance", "HoleToHoleClearance", "MinimumSolderMaskSliver", "ShortCircuit"}
POUR_KINDS = {"UnpouredPolygon", "PolygonConnect"}
#: kinds native DRC alone judges, with the reason the coverage names (DRCKINDS2 (d), H183: the offline check is a
#: subset, native DRC is the final gate). The --pair DiffPairsRouting rows are a flag-driven estimate, not this rule.
NATIVE_ONLY_REASONS = {"DiffPairsRouting": "diff-pair routing not checked offline"}
#: kinds a later unit checks offline: native only "class not implemented" until then (Width, ShortCircuit: DRC-1C)
PLANNED_KINDS: set[str] = set()
#: Altium TRuleKind numbers (pcb.drc options_census.batch_rule_kinds) of .RUL kinds. 17 (ViasUnderSMD) follows the
#: enum order between BrokenNets (16) and PolygonConnectStyle (20); not read back from Altium by name.
REGION_KINDS = ("Width",)  # kinds whose scopes may use InRegion (bare mil), judged per segment box
POINT_REGION_KINDS = ("PlaneConnect",)  # InRegion (bare mil) judged at the object's point ``at`` (a via/pad centre)
KIND_NUMBERS = {"Clearance": 0, "ParallelSegment": 1, "Width": 2, "Length": 3, "MatchedLengths": 4,
                "DaisyChainStubLength": 5, "PlaneConnect": 6, "RoutingTopology": 7, "RoutingPriority": 8,
                "RoutingLayers": 9, "RoutingCorners": 10, "RoutingVias": 11, "PlaneClearance": 12,
                "SolderMaskExpansion": 13, "PasteMaskExpansion": 14, "ShortCircuit": 15, "UnRoutedNet": 16,
                "ViasUnderSMD": 17, "PolygonConnect": 20, "RoomDefinition": 22, "ComponentClearance": 24,
                "HoleSize": 42, "FabricationTestpoint": 43, "FabricationTestPointUsage": 44, "LayerPairs": 48,
                "FanoutControl": 49, "Height": 50, "DiffPairsRouting": 51, "HoleToHoleClearance": 52,
                "MinimumSolderMaskSliver": 53, "SilkToSolderMaskClearance": 54, "SilkToSilkClearance": 55,
                "NetAntennae": 56, "AssemblyTestpoint": 57, "AssemblyTestPointUsage": 58}
SUBSET_FUNCS = {"InNet": "net", "InNetClass": "net_class", "InComponent": "component", "OnLayer": "layer"}
SUBSET_WORDS = {"All", "IsVia", "IsPad"}
#: keywords outside the subset whose truth the checker knows per object (lenient parse only: the rule stays native
#: only, but objects that cannot match it go to the next rule). InPolygon: pulled tracks/arcs carry polygon
#: ownership; vias and pads are never polygon primitives.
LENIENT_FLAGS = {"InPolygon": "in_polygon"}


class RulesError(ValueError):
    code = "COPPER_CHECK_INPUT_INVALID"


class Unsupported(Exception):
    """A scope outside the offline subset (the reason names the construct)."""


def length_nm(text: str) -> int:
    """'5.9055mil' / '0.15mm' / bare (Altium reads bare numbers as mil) -> nm."""
    m = re.fullmatch(r"\s*(-?[0-9]*\.?[0-9]+)\s*(mil|mm)?\s*", str(text))
    if not m:
        raise RulesError(f"rule value {text!r} is not a length")
    return round(float(m.group(1)) * (NM_PER_MM if m.group(2) == "mm" else NM_PER_MIL))


_TOKEN = re.compile(r"\s*(?:(?P<str>'[^']*')|(?P<num>-?[0-9]*\.?[0-9]+)|(?P<id>[A-Za-z_][A-Za-z0-9_]*)|(?P<op><=|>=|<>|[(),<>=]))")


def _tokens(text: str) -> list[tuple[str, str]]:
    out, pos, text = [], 0, text.strip()
    while pos < len(text):
        m = _TOKEN.match(text, pos)
        if not m or m.end() == pos:
            raise Unsupported(f"scope text not parsed at {text[pos:pos + 12]!r}")
        out.append((m.lastgroup, m.group(m.lastgroup))); pos = m.end()
    return out


def parse_scope(text: str, lenient: bool = False, region: bool = False) -> Any:
    """Scope text -> AST: ('all',) | ('is', 'via'|'pad') | ('in', field, value) | ('and'|'or', a, b).
    Raises Unsupported for anything outside the subset (bare numbers in the reason are mil, shown in mm too).
    lenient: an unsupported function or keyword (with its comparison) becomes ('unknown',) instead, so a rule
    outside the subset can still be ruled out for an object (tri()); any other failure is ('unknown',) as a whole.
    region: InRegion(x1, y1, x2, y2) in bare mil (H171) becomes ('region', l, b, r, t) in nm, matched against the
    object's point ``at`` (fanout per-site rule pick); a unit inside the call stays outside the subset."""
    if lenient:
        try:
            return _parse(text, True, region)
        except Unsupported:
            return ("unknown",)
    return _parse(text, False, region)


_CMP = ("<", ">", "=", "<=", ">=", "<>")


def _parse(text: str, lenient: bool, region: bool = False) -> Any:
    toks = _tokens(text or "All")
    pos = 0

    def peek():
        return toks[pos] if pos < len(toks) else (None, None)

    def take():
        nonlocal pos
        pos += 1
        return toks[pos - 1]

    def expr():
        node = term()
        while peek()[0] == "id" and peek()[1].lower() == "or":
            take(); node = ("or", node, term())
        return node

    def term():
        node = factor()
        while peek()[0] == "id" and peek()[1].lower() == "and":
            take(); node = ("and", node, factor())
        return node

    def factor():
        kind, value = take() if pos < len(toks) else (None, None)
        if kind == "op" and value == "(":
            node = expr()
            if take()[1] != ")":
                raise Unsupported("unbalanced parentheses")
            if peek()[0] == "op" and peek()[1] in ("<", ">", "=", "<=", ">=", "<>"):
                raise Unsupported(f"comparison {peek()[1]!r} not in the offline subset")
            return node
        if kind != "id":
            raise Unsupported(f"unexpected {value!r} in scope")
        if peek() == ("op", "("):
            take(); args = []; units = False
            while peek() != ("op", ")"):
                if peek()[0] is None:
                    raise Unsupported("unbalanced parentheses")
                k, v = take()
                if k in ("str", "num"):
                    args.append((k, v))
                units = units or k == "id"
            take()
            if region and value == "InRegion" and not units and len(args) == 4 and all(k == "num" for k, _ in args):
                if peek()[0] == "op" and peek()[1] in _CMP:
                    raise Unsupported("comparison on InRegion not in the offline subset")
                x1, y1, x2, y2 = (round(float(v) * NM_PER_MIL) for _, v in args)  # bare mil (H171)
                return ("region", min(x1, x2), min(y1, y2), max(x1, x2), max(y1, y2))
            if lenient and (value not in SUBSET_FUNCS or len(args) != 1 or args[0][0] != "str"):
                if peek()[0] == "op" and peek()[1] in _CMP:
                    take(); take()
                return ("unknown",)
            if value not in SUBSET_FUNCS:
                mils = [v for k, v in args if k == "num"]
                extra = f" (bare mil: {', '.join(f'{float(v) * 0.0254:.4f}mm' for v in mils)})" if mils else ""
                raise Unsupported(f"scope function {value} not in the offline subset{extra}")
            if len(args) != 1 or args[0][0] != "str":
                raise Unsupported(f"{value} needs one quoted name")
            return ("in", SUBSET_FUNCS[value], args[0][1][1:-1])
        if value in SUBSET_WORDS:
            if peek()[0] == "op" and peek()[1] in ("<", ">", "=", "<=", ">=", "<>"):
                raise Unsupported(f"comparison on {value} not in the offline subset")
            return ("all",) if value == "All" else ("is", value[2:].lower())
        if lenient:
            if peek()[0] == "op" and peek()[1] in _CMP:
                take(); take()
                return ("unknown",)
            if value in LENIENT_FLAGS:  # a fact the checker knows per object: rules the rule out (tri)
                return ("flag", LENIENT_FLAGS[value])
            return ("unknown",)
        raise Unsupported(f"scope keyword {value} not in the offline subset")

    node = expr()
    if pos != len(toks):
        raise Unsupported(f"unexpected {toks[pos][1]!r} after the scope")
    return node


def matches(node: Any, obj: dict[str, Any]) -> bool:
    """obj: net, kind ('via'|'pad'|'track'|'arc'|'net'), component, layers (names), net_classes (names)."""
    op = node[0]
    if op == "all":
        return True
    if op == "and":
        return matches(node[1], obj) and matches(node[2], obj)
    if op == "or":
        return matches(node[1], obj) or matches(node[2], obj)
    if op == "is":
        return obj.get("kind") == node[1]
    if op == "region":  # parse_scope(region=True): the object's point ``at`` (nm) inside the rectangle
        at = obj.get("at")
        return at is not None and node[1] <= at[0] <= node[3] and node[2] <= at[1] <= node[4]
    _, what, value = node
    if what == "net":
        return obj.get("net") == value
    if what == "component":
        return obj.get("component") == value
    if what == "layer":
        return value in (obj.get("layers") or ())
    return value in (obj.get("net_classes") or ())


def box_eval(node: Any, obj: dict[str, Any], box: tuple[int, int, int, int]) -> Any:
    """A Width scope over a box (l, b, r, t nm): True, False, 'straddle' (the box crosses an InRegion edge) or
    'unknown' (outside the subset). InRegion holds when the region contains the whole box. and/or follow Kleene
    logic; unknown wins over straddle."""
    op = node[0]
    if op == "region":
        l, b, r, t = node[1:]
        if l <= box[0] and box[2] <= r and b <= box[1] and box[3] <= t:
            return True
        if box[2] < l or box[0] > r or box[3] < b or box[1] > t:
            return False
        return "straddle"
    if op == "unknown":
        return "unknown"
    if op == "flag":
        value = obj.get(node[1])
        return "unknown" if value is None else bool(value)
    if op in ("and", "or"):
        x, y = box_eval(node[1], obj, box), box_eval(node[2], obj, box)
        if (op == "and" and False in (x, y)) or (op == "or" and True in (x, y)):
            return op == "or"
        if "unknown" in (x, y):
            return "unknown"
        if "straddle" in (x, y):
            return "straddle"
        return op == "and"
    return matches(node, obj)


def tri(node: Any, obj: dict[str, Any]) -> bool | None:
    """matches() over a lenient AST: True, False, or None when an ('unknown',) leaf decides."""
    op = node[0]
    if op == "unknown":
        return None
    if op == "flag":
        value = obj.get(node[1])
        return None if value is None else bool(value)
    if op in ("and", "or"):
        x, y = tri(node[1], obj), tri(node[2], obj)
        if op == "and":
            return False if False in (x, y) else None if None in (x, y) else True
        return True if True in (x, y) else None if None in (x, y) else False
    return matches(node, obj)


def _unknown_classes(node: Any, names: set[str]) -> Any:
    if node[0] in ("and", "or"):
        return (node[0], _unknown_classes(node[1], names), _unknown_classes(node[2], names))
    return ("unknown",) if node[0] == "in" and node[1] == "net_class" and node[2] in names else node


def _classes(node: Any) -> set[str]:
    if node[0] in ("and", "or"):
        return _classes(node[1]) | _classes(node[2])
    return {node[2]} if node[0] == "in" and node[1] == "net_class" else set()


@dataclass
class Rule:
    kind: str
    name: str
    enabled: bool
    priority: int
    scope1_text: str
    scope2_text: str
    values: dict[str, str]
    scope1: Any = None
    scope2: Any = None
    reason: str | None = None  # set = native only
    partial: tuple[Any, Any] | None = None  # lenient scopes of a checked kind whose scope is outside the subset

    def nm(self, key: str) -> int:
        return length_nm(self.values[key])

    def may_match(self, a: dict[str, Any], b: dict[str, Any] | None = None) -> bool:
        """A native-only rule (scope outside the subset) that is not ruled out for the object (pair)."""
        s1, s2 = self.partial or (("unknown",), ("unknown",))
        if b is None:
            return tri(s1, a) is not False
        return (tri(s1, a) is not False and tri(s2, b) is not False) or (tri(s1, b) is not False and tri(s2, a) is not False)

    def match(self, a: dict[str, Any], b: dict[str, Any] | None = None) -> bool:
        if b is None:
            return matches(self.scope1, a)
        return (matches(self.scope1, a) and matches(self.scope2, b)) or (matches(self.scope1, b) and matches(self.scope2, a))


def parse_rul(text: str) -> list[Rule]:
    """The .RUL text pcb.rules.export writes (one record per line, '|KEY=VALUE', AD26 terminator byte B6)."""
    rules = []
    for line in text.splitlines():
        line = line.strip().rstrip("¶")
        if not line:
            continue
        f = dict(t.split("=", 1) for t in line.split("|") if "=" in t)
        if "RULEKIND" not in f or "NAME" not in f:
            raise RulesError("rules file record without RULEKIND/NAME (not a pcb.rules.export .RUL file)")
        if f.get("SOURCERULEID", "").strip():
            continue  # supplement record of another rule
        common = {"RULEKIND", "NAME", "ENABLED", "PRIORITY", "SCOPE1EXPRESSION", "SCOPE2EXPRESSION"}
        rules.append(Rule(f["RULEKIND"], f["NAME"], f.get("ENABLED", "TRUE").upper() == "TRUE",
                          int(f.get("PRIORITY") or 1), f.get("SCOPE1EXPRESSION", "All"),
                          f.get("SCOPE2EXPRESSION", "All"), {k: v for k, v in f.items() if k not in common}))
    if not rules:
        raise RulesError("rules file holds no rule")
    return rules


#: NETCLASSEN1: how an InNetClass scope treats a DISABLED net class (routing.context ``net_classes_enabled``).
#: Native DRC behaviour is not measured yet (NETCLASSLIVE1 on F3 decides): "undecided" = a rule that names a disabled
#: class stays native only (no offline guess); "empty" = the class matches no net; "members" = enabled or not, the
#: class matches its members.
DISABLED_NET_CLASS_SCOPE = "undecided"


@dataclass
class RuleSet:
    rules: list[Rule]
    batch_kinds: set[int] | None = None
    net_classes: dict[str, list[str]] = field(default_factory=dict)  # class -> nets (from the context, if any)
    native_only: list[dict[str, str]] = field(default_factory=list)
    batch_off: list[str] = field(default_factory=list)
    disabled: list[str] = field(default_factory=list)
    disabled_net_classes: set[str] = field(default_factory=set)  # NETCLASSEN1: classes whose enabled state is false

    def __post_init__(self) -> None:
        if DISABLED_NET_CLASS_SCOPE == "empty":
            self.net_classes = {k: ([] if k in self.disabled_net_classes else v) for k, v in self.net_classes.items()}
        for r in self.rules:
            if not r.enabled:
                self.disabled.append(r.name); continue
            num = KIND_NUMBERS.get(r.kind)
            # a value kind (mask expansion) is no DRC test: it applies whatever the batch DRC runs
            if self.batch_kinds is not None and num is not None and num not in self.batch_kinds \
                    and r.kind not in VALUE_KINDS:
                self.batch_off.append(r.name); r.reason = "batch_off"; continue
            if r.kind not in CHECKED_KINDS and r.kind not in VALUE_KINDS:
                why = ("polygon pours are native only (repour on apply)" if r.kind in POUR_KINDS
                       else NATIVE_ONLY_REASONS[r.kind] if r.kind in NATIVE_ONLY_REASONS
                       else "class not implemented" if r.kind in PLANNED_KINDS
                       else f"rule kind {r.kind} not checked offline")
                self._native(r, why); continue
            region = r.kind in REGION_KINDS or r.kind in POINT_REGION_KINDS  # box (pick_width) or point ``at``
            try:
                r.scope1, r.scope2 = parse_scope(r.scope1_text, region=region), parse_scope(r.scope2_text, region=region)
            except Unsupported as exc:
                r.partial = (parse_scope(r.scope1_text, True, region), parse_scope(r.scope2_text, True, region))
                self._native(r, str(exc)); continue
            missing = sorted((_classes(r.scope1) | _classes(r.scope2)) - set(self.net_classes))
            off = sorted((_classes(r.scope1) | _classes(r.scope2)) & self.disabled_net_classes) \
                if DISABLED_NET_CLASS_SCOPE == "undecided" else []
            if missing:
                r.partial = (_unknown_classes(r.scope1, set(missing)), _unknown_classes(r.scope2, set(missing)))
                self._native(r, f"net class {missing[0]!r} not in the context")
            elif off:
                r.partial = (_unknown_classes(r.scope1, set(off)), _unknown_classes(r.scope2, set(off)))
                self._native(r, f"net class {off[0]!r} is disabled: native InNetClass behaviour undecided")
        self.rules.sort(key=lambda r: (r.kind, r.priority))

    def _native(self, rule: Rule, reason: str) -> None:
        rule.reason = reason
        self.native_only.append({"rule": rule.name, "kind": rule.kind, "reason": reason})

    def active(self, kind: str) -> list[Rule]:
        return [r for r in self.rules if r.kind == kind and r.enabled and r.reason is None]

    def pick(self, kind: str, a: dict[str, Any], b: dict[str, Any] | None = None) -> Rule | None:
        """Highest-priority enabled, supported rule of the kind whose scopes match (None: nothing judges it offline).
        A higher-priority rule outside the scope subset that may match the object (pair) leaves it to native DRC."""
        rule, blocker = self.pick_open(kind, a, b)
        return None if blocker is not None else rule

    def pick_open(self, kind: str, a: dict[str, Any], b: dict[str, Any] | None = None) -> tuple[Rule | None, Rule | None]:
        """PRIOOPEN1: (rule, blocker). rule: the highest-priority supported rule whose scopes match; blocker: an
        unresolved rule (unknown net class or expression) of HIGHER priority that may match the object (pair), so
        native DRC may judge it by that rule instead (native: highest-priority matching rule wins, CALIB11/CALIB12).
        A blocker never hides pairs its scope rules out; an unresolved rule of lower priority has no effect."""
        blocker = None
        for r in self.rules:
            if r.kind != kind or not r.enabled:
                continue
            if r.reason is not None:
                if blocker is None and r.partial is not None and (
                        r.may_match(a, b) if kind in BINARY_KINDS else r.may_match(a) or (b is not None and r.may_match(b))):
                    blocker = r
                continue
            if r.match(a, b if kind in BINARY_KINDS else None) or (kind not in BINARY_KINDS and b is not None and r.match(b)):
                return r, blocker
        return None, blocker

    def pick_width(self, obj: dict[str, Any], box: tuple[int, int, int, int]) -> list[Rule] | None:
        """The Width rule judging a segment box, as a one-item list: the highest-priority rule whose scope matches it,
        like native DRC. InRegion matches a box inside the region or crossing its edge (r3nt: legs crossing
        Width_U1_PWR's edge have no native Width rows; BATCH-FIX7). None: no rule matches, or a higher-priority
        native-only rule may match (left to native DRC)."""
        for r in self.rules:
            if r.kind != "Width" or not r.enabled:
                continue
            if r.reason is not None:
                if r.partial is not None and box_eval(r.partial[0], obj, box) is not False:
                    return None
                continue
            if box_eval(r.scope1, obj, box) in (True, "straddle"):
                return [r]
        return None

    def checked_classes(self) -> list[str]:
        return sorted({CHECKED_KINDS[r.kind] for r in self.rules if r.kind in CHECKED_KINDS and r.enabled and r.reason is None})

    def max_nm(self, kind: str, key: str) -> int:
        return max([r.nm(key) for r in self.active(kind) if key in r.values] or [0])

    def coverage(self) -> dict[str, Any]:
        checked = self.checked_classes()
        n = sum(1 for r in self.rules if r.enabled and r.reason is None and r.kind in CHECKED_KINDS)
        value = {"source": "rules", "checked_classes": checked, "checked_rules": n, "native_only": self.native_only,
                 "disabled_rules": sorted(self.disabled)}
        value["batch_state"] = "unknown" if self.batch_kinds is None else "known"
        if self.batch_kinds is not None:
            value["batch_off_rules"] = sorted(self.batch_off)
        value["summary"] = (f"checked {len(checked)} rule classes ({n} rules); {len(self.native_only)} rules native only"
                            + (f"; {len(self.batch_off)} rules off in the native batch DRC" if self.batch_off else "")
                            + ("; native batch state unknown (no --drc-options)" if self.batch_kinds is None else "")
                            + (f"; {len(self.disabled)} rules disabled" if self.disabled else ""))
        return value


def load(path: str, drc_options: Any = None, net_classes: dict[str, list[str]] | None = None,
         disabled_net_classes: Iterable[str] | None = None) -> RuleSet:
    """A .RUL file (+ optionally a pcb.drc reply whose options_census.batch_rule_kinds says which kinds the native
    batch DRC runs) -> RuleSet. ``net_classes`` (class -> member nets, CLSCTX1): InNetClass scopes of those classes
    are judged offline; a class missing from it stays native only. ``disabled_net_classes`` (NETCLASSEN1): classes
    whose enabled state is false, handled per DISABLED_NET_CLASS_SCOPE."""
    try:
        text = Path(path).read_bytes().decode("latin-1")
    except OSError as exc:
        raise RulesError(f"rules file {path}: {exc.strerror or exc}") from None
    batch = None
    if drc_options is not None:
        census = (drc_options.get("result", drc_options) or {}).get("options_census") or {}
        if "batch_rule_kinds" not in census:
            raise RulesError("drc options file has no options_census.batch_rule_kinds (pass a pcb.drc reply)")
        batch = {int(k) for k in census["batch_rule_kinds"]}
        # DRCKINDS2 (a): a pcb.drc run with enable_kinds switches kinds on for that pass only and restores the board
        # batch set; main_pass.checked_kinds (else batch + enabled_kinds) is what that native pass really checked
        main = (drc_options.get("result", drc_options) or {}).get("main_pass") or {}
        if main.get("checked_kinds") is not None:
            batch = {int(k) for k in main["checked_kinds"]}
        else:
            batch |= {int(k) for k in main.get("enabled_kinds") or ()}
    return RuleSet(parse_rul(text), batch, dict(net_classes or {}), disabled_net_classes=set(disabled_net_classes or ()))


def defaults_coverage(classes: Iterable[str]) -> dict[str, Any]:
    checked = sorted(classes)
    return {"source": "defaults", "checked_classes": checked, "native_only": [],
            "summary": f"no rules file: {len(checked)} classes checked with flag/context/default limits"}
