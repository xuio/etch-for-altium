"""Offline rule lint: warnings only, never errors, never part of an emitted file (WIDTH-CCC-WARN1, owner H213).

``RULE_WIDTH_CCC_DEFAULT``: a scoped Width rule (scope other than ``All``) that leaves ``check_connected_copper`` at
the writer's default (true) while a competing enabled Width rule that also matches its objects sets it false. With
the check on, Altium's DRC judges connected-copper groups (pad + copper) and a scope term that no net term can take
(``InRegion``, ``InComponent``) may never reach the pads it was written for (B22/BENCH1R-3J: Width_U1_PWR needed
an explicit false). The default stays as it is; the warning asks the source to state the value.

Overlap is judged from the net terms of ``scope1`` only (``InNet``, ``InNetClass`` expanded with the given classes):
a scope that is ``All``, has no net term or uses ``Not`` may match any object; two scopes with net terms overlap when
their net sets share a net.
"""
from __future__ import annotations

import re
from typing import Any, Iterable, Mapping

CODE = "RULE_WIDTH_CCC_DEFAULT"
_WIDTH_KINDS = {"width", "erulemaxminwidth", "maxminwidth"}
_NET = re.compile(r"\bInNet\s*\(\s*'([^']*)'\s*\)")
_CLASS = re.compile(r"\bInNetClass\s*\(\s*'([^']*)'\s*\)")


def _is_width(row: Mapping[str, Any]) -> bool:
    return re.sub(r"[^a-z0-9]", "", str(row.get("kind", "")).lower()) in _WIDTH_KINDS


def _props(row: Mapping[str, Any]) -> Mapping[str, Any]:
    return row.get("constraints") or row.get("properties") or {}


def _nets(scope: str, classes: Mapping[str, Iterable[str]]) -> set[str] | None:
    """The nets a scope can match, or None when it may match any object."""
    text = (scope or "All").strip()
    if text == "All" or re.search(r"\bNot\b", text):
        return None
    nets = set(_NET.findall(text))
    for name in _CLASS.findall(text):
        if name not in classes:
            return None
        nets.update(classes[name])
    return nets or None


def width_ccc_warnings(rules: Iterable[Mapping[str, Any]], *, net_classes: Mapping[str, Iterable[str]] | None = None,
                       sites: Mapping[str, str] | None = None) -> list[str]:
    """One warning per scoped Width rule left at the ccc default that a competing ccc-false Width rule overlaps.

    ``rules`` takes IR header rows (``constraints``) or board-file rows (``properties``, any kind spelling)."""
    classes = {k: list(v) for k, v in (net_classes or {}).items()}
    sites = sites or {}
    width = [r for r in rules if _is_width(r) and r.get("enabled", True) is not False]

    def at(name: str) -> str:
        return f" ({sites[name]})" if sites.get(name) else ""

    out: list[str] = []
    for rule in sorted(width, key=lambda r: str(r.get("name"))):
        if (rule.get("scope1") or "All").strip() == "All" or "check_connected_copper" in _props(rule):
            continue
        mine = _nets(rule.get("scope1", "All"), classes)
        rivals = [r for r in width if r is not rule and _props(r).get("check_connected_copper") is False]
        rivals = [r for r in rivals if mine is None or (theirs := _nets(r.get("scope1", "All"), classes)) is None
                  or mine & theirs]
        for rival in sorted(rivals, key=lambda r: str(r.get("name")))[:1]:
            name, other = rule.get("name"), rival.get("name")
            out.append(f"{CODE}: Width rule {name!r}{at(name)} leaves check_connected_copper at Altium's default "
                       f"(true) while Width rule {other!r}{at(other)}, which also matches its objects, sets it false; "
                       f"DRC then judges connected-copper groups and {name!r} may not take its pads. Set "
                       f"check_connected_copper explicitly on {name!r}")
    return out
