from __future__ import annotations

"""`etch actions` / `etch describe`: discover managed actions without a host.

Everything comes from the generated catalogue (generated/actions.json, from CapabilityCatalog.cs)
and the parameter hints derived from the handler source (generated/action-params.json, see
scripts/action_params.py). Nothing here talks to Altium.
"""

import difflib
import functools
import json
import re
from pathlib import Path
from typing import Any

from . import etch_resources

SUMMARY_CHARS = 84
LISTING_SUMMARY_CHARS = 58  # text listing only (LISTING-BUDGET); --json rows keep SUMMARY_CHARS
_ARTICLES = {"a", "an", "the"}
_SHORT_MATURITY = {"available": "", "canary-required": "canary", "available-diagnostic": "diag",
                   "available-experimental": "exp", "available-native-guarded": "guarded", "seed-only": "seed"}
_PLACEHOLDER = {"string": "<{name}>", "integer": 0, "number": 0.0, "boolean": False, "string[]": [], "array": [],
                "object": {}}


def _load(name: str) -> dict[str, Any]:
    return etch_resources.read_json(f"generated/{name}")


def catalogue() -> list[dict[str, Any]]:
    return list(_load("actions.json")["actions"])


def params() -> dict[str, dict[str, Any]]:
    return dict(_load("action-params.json")["actions"])


def summary(description: str) -> str:
    """First clause of the catalogue description, at most SUMMARY_CHARS characters."""
    text = re.split(r"(?<=[a-z0-9)\]])(?:; |: |\. )", description, maxsplit=1)[0].rstrip(".")
    if len(text) <= SUMMARY_CHARS:
        return text
    return text[:SUMMARY_CHARS - 3].rsplit(" ", 1)[0].rstrip(",;:") + "..."


def emit(value: dict[str, Any], lines: list[str], as_json: bool) -> None:
    """Text by default (the token-lean form, also when piped); --json gives one compact JSON line."""
    print(json.dumps(value, separators=(",", ":"), ensure_ascii=False) if as_json else "\n".join(lines))


_RE_OVERLAY_SOURCE = "native/managed-plugin/src/Etch.Plugin/ReOverlay.cs"


@functools.lru_cache(maxsize=1)
def overlay_requirements() -> dict[str, dict[str, str]]:
    """Actions that need the private overlay ("unavailable") or lose output without it ("degraded"),
    read from the plugin seam (ReOverlay.cs); empty when the source is not present.
    Read once per process (`etch actions` asks for every row)."""
    try:
        text = etch_resources.path(_RE_OVERLAY_SOURCE).read_text(encoding="utf-8")
    except OSError:
        return {"unavailable": {}, "degraded": {}}
    blocks = {}
    for key, name in (("unavailable", "OverlayOnlyActions"), ("degraded", "DegradedActions")):
        match = re.search(name + r" = new Dictionary<string, string>\(StringComparer\.Ordinal\)\s*\{(.*?)\n    \};", text, re.S)
        blocks[key] = dict(re.findall(r'\["([\w.]+)"\] = "([^"]*)"', match.group(1))) if match else {}
    return blocks


def _flags(row: dict[str, Any]) -> str:
    flags = "r" if row.get("effect") == "read" else "w"
    short = _SHORT_MATURITY.get(str(row["maturity"]), str(row["maturity"]))
    overlay = overlay_requirements()
    if row["action"] in overlay["unavailable"]:
        short = f"{short},ovl" if short else "ovl"
    elif row["action"] in overlay["degraded"]:
        short = f"{short},ovl~" if short else "ovl~"
    return f"{flags},{short}" if short else flags


def listing(text: str | None = None, *, family: str | None = None, read_only: bool = False) -> dict[str, Any]:
    needle = (text or "").lower()
    families: dict[str, list[list[str]]] = {}
    for row in catalogue():
        if family and row["family"] != family:
            continue
        if read_only and row.get("effect") != "read":
            continue
        if needle and needle not in row["action"].lower() and needle not in row["description"].lower():
            continue
        families.setdefault(str(row["family"]), []).append([row["action"], _flags(row), summary(row["description"])])
    count = sum(len(rows) for rows in families.values())
    return {"count": count, "legend": "r=read w=writes (declared effect); canary=canary-gated, diag/exp/guarded/seed=maturity; "
                      "ovl=needs the private overlay (unavailable in public builds), ovl~=degraded without it",
            "families": dict(sorted(families.items()))}


def listing_summary(name: str, flags: str, text: str) -> str:
    """The summary as the text listing shows it: words the row already states are dropped (a leading
    "Read-only" on an [r] row; a leading verb that is a segment of the action name, with its article), then
    the rest is capped at LISTING_SUMMARY_CHARS on a word boundary ("..." marks a cut)."""
    words = text.split(" ")
    if flags.startswith("r") and len(words) > 1 and words[0].lower().rstrip(",") == "read-only":
        words = words[1:]
    if len(words) > 1 and words[0].lower() in set(re.split(r"[._-]", name.lower())):
        words = words[1:]
        if len(words) > 1 and words[0].lower() in _ARTICLES:
            words = words[1:]
    text = " ".join(words)
    if len(text) <= LISTING_SUMMARY_CHARS:
        return text
    return text[:LISTING_SUMMARY_CHARS - 3].rsplit(" ", 1)[0].rstrip(",;:") + "..."


def listing_lines(value: dict[str, Any]) -> list[str]:
    """The lean text listing (`etch actions`): one `family:` header per group, then one unindented
    `name [flags] summary` row per action (budget: < 40_000 bytes for the whole catalogue)."""
    lines = [f"{value['count']} actions ({value['legend']}); `etch describe <action>` for params"]
    for family, rows in value["families"].items():
        lines.append(f"{family}:")
        lines.extend(f"{name} [{flags}] {listing_summary(name, flags, text)}" for name, flags, text in rows)
    return lines


def _example(name: str, fields: dict[str, dict[str, Any]]) -> str:
    required = {field: _PLACEHOLDER.get(str(spec.get("type")), "<{name}>") for field, spec in fields.items()
                if spec.get("required")}
    params_json = json.dumps({field: value.format(name=field) if isinstance(value, str) else value
                              for field, value in required.items()}, separators=(",", ":"))
    return f"etch call {name} --params '{params_json}'"


_NO_FOCUS = re.compile(r"without [\w ,/]{0,40}?(?:focus|foreground)|no (?:[\w/]+, )*(?:[\w/]+ )?(?:focus|foreground)|"
                       r"focus, or visibility|no show/open", re.IGNORECASE)
_FOCUS = re.compile(r"foreground|focus|live editor|operator's (?:altium|editor)|select and frame|show and", re.IGNORECASE)


def guarantees(row: dict[str, Any]) -> dict[str, str]:
    """What the catalogue states about side effects. ``effect`` is the declared capability effect (the source of
    read_only everywhere); ``modifies_documents`` is the catalogue's ``mutating`` flag (design bytes); ``focus`` is read from the description wording and says ``not declared`` when the
    catalogue is silent. The catalogue does not record which documents an action touches; etch runs
    every action on the host copy in the project's staging slot (``outputs`` is the one daily command that
    can change the local project, and only with ``--allow-project-changes``)."""
    description = str(row.get("description") or "")
    if _NO_FOCUS.search(description):
        focus = "no (stated in the description)"
    elif _FOCUS.search(description):
        focus = "the description mentions the editor focus/foreground/selection: it may read, need or change it"
    else:
        focus = "not declared by the catalogue"
    return {"effect": str(row.get("effect")),
            "modifies_documents": "yes (catalogue: mutating)" if row["mutating"] else "no (design bytes unchanged)",
            "changes_focus": focus,
            "documents_outside_slot": "not declared by the catalogue (etch passes host slot paths; staging is per project)"}


def describe(name: str) -> dict[str, Any]:
    """One action's catalogue row and param hints. A canonical name (etch_naming) describes its wire action; params
    are keyed by their canonical names and ``aliases`` names the old spellings that still work."""
    from . import etch_naming
    rows = {row["action"]: row for row in catalogue()}
    wire = etch_naming.wire_name(name)
    row = rows.get(wire)
    if row is None:
        close = difflib.get_close_matches(name, list(rows), n=5, cutoff=0.5)
        close += [action for action in rows if name in action and action not in close][:5]
        raise ValueError(f"unknown action {name!r}" + (f"; did you mean: {', '.join(close)}" if close else
                                                         "; see `etch actions`"))
    hint = params().get(wire, {"derived": "missing"})
    value: dict[str, Any] = {"action": name, "family": row["family"], "maturity": row["maturity"],
                             "mutating": row["mutating"], "description": row["description"], "guarantees": guarantees(row)}
    aliases = {**({"name": wire} if wire != name else {}),
               **({"params": etch_naming.param_aliases(wire)} if etch_naming.param_aliases(wire) else {})}
    if aliases:
        value["aliases"] = aliases
    if "params" in hint:
        value["params"] = etch_naming.present_params(wire, hint["params"])
        value["params_closed"] = hint.get("closed", True)
        value["errors"] = hint.get("errors", {})
        if hint.get("common_errors"):   # shared helpers: their codes once, by helper (not repeated in errors)
            groups = _load("action-params.json").get("common_errors") or {}
            value["common_errors"] = {key: groups.get(key, {}) for key in hint["common_errors"]}
        value["example"] = _example(name, value["params"])
    else:
        value["params"] = None
    value["source"] = hint.get("derived")
    overlay = overlay_requirements()
    if wire in overlay["unavailable"]:
        value["re_overlay"] = f"unavailable without the private overlay (public build): {overlay['unavailable'][wire]}"
    elif wire in overlay["degraded"]:
        value["re_overlay"] = f"degraded without the private overlay (public build): {overlay['degraded'][wire]}"
    value["note"] = ("params/errors are a static reading of the handler source (hints, not a schema): field names come from the "
                     "UNKNOWN_FIELD list; type/default from the typed accessor and its literal fallback; 'required' = "
                     "checked on the handler's main path, 'required unless <cond>' = not needed when that early-return "
                     "condition holds; checks inside other branches are not shown; result keys are not catalogued "
                     "(see docs/MANAGED-API.md)")
    return value


ERRORS_SHOWN = 40  # text view; --json has every code (helpers two calls deep are scanned too)


def describe_lines(value: dict[str, Any]) -> list[str]:
    lines = [f"{value['action']} [{'mutating' if value['mutating'] else 'read'}, {value['maturity']}, {value['family']}]",
             value["description"]]
    lines.extend(f"{key.replace('_', ' ')}: {text}" for key, text in value["guarantees"].items())
    if value.get("re_overlay"):
        lines.append(f"re overlay: {value['re_overlay']}")
    if value["params"] is None:
        lines.append(f"params: not derivable from source ({value['source']}); unknown fields fail with UNKNOWN_FIELD "
                     "listing the valid ones")
        return lines
    if not value["params"]:
        lines.append("params: none")
    else:
        lines.append("params:" + ("" if value["params_closed"] else " (open: no UNKNOWN_FIELD check found)"))
        for field, spec in value["params"].items():
            parts = [str(spec.get("type", "?"))]
            if spec.get("required"):
                parts.append("required")
            elif spec.get("required_unless"):
                parts.append(f"required unless {spec['required_unless']}")
            if not spec.get("required") and spec.get("required_if"):
                parts.append(f"required if {spec['required_if']}")
            if "default" in spec:
                parts.append(f"default {json.dumps(spec['default'])}")
            if "enum" in spec:
                parts.append("one of " + "|".join(spec["enum"]))
            lines.append(f"  {field}: {', '.join(parts)}")
    if value["errors"]:
        codes = [f"{code}({status})" for code, status in value["errors"].items()]
        more = f" +{len(codes) - ERRORS_SHOWN} more (--json)" if len(codes) > ERRORS_SHOWN else ""
        lines.append("errors: " + " ".join(codes[:ERRORS_SHOWN]) + more)
    if value.get("common_errors"):
        for key, codes in value["common_errors"].items():
            note = COMMON_ERROR_NOTES.get(key, "")
            lines.append(f"common errors via {key} (shared by many actions{note}): "
                         + " ".join(f"{code}({status})" for code, status in codes.items()))
    lines.append("example: " + value["example"])
    lines.append(f"source: {value['source']} (static source reading; branch-only checks not shown; result keys: docs/MANAGED-API.md)")
    return lines


#: Extra wording for a common_errors group whose helper is reached statically by actions that may not run it.
COMMON_ERROR_NOTES = {"DesignPcbStateActions.RequireWritablePcbDoc": "; only when the action writes"}


INCOMPATIBLE = "unavailable-altium-incompatible"
TEST_ONLY = "available-test-only"


def _reason_text(reason: Any) -> str:
    if not isinstance(reason, dict):
        return str(reason)
    where = ".".join(str(reason[key]) for key in ("type", "name") if reason.get(key))
    why = str(reason.get("why") or reason.get("k") or "")
    return f"{where}: {why}" if where and why else where or why or json.dumps(reason, sort_keys=True)


def _reasons(row: dict[str, Any]) -> list[str]:
    compat = row.get("altium_compat") if isinstance(row.get("altium_compat"), dict) else {}
    return [_reason_text(reason) for reason in (compat.get("reasons") or row.get("reasons") or row.get("Reasons") or [])]


def live_report(capabilities: dict[str, Any]) -> dict[str, Any]:
    """Compare a host's live action list (GET /v1/capabilities) with generated/actions.json.

    Counts per state, every action not plain ``available`` with its reasons, and the failures: any action
    in state ``unavailable-altium-incompatible`` and any live state that differs from the generated one.
    ``available-test-only`` rows (test.host.*) are reported, never a failure; actions present on one side
    only are listed (``etch doctor`` / version_check judge those)."""
    generated = {row["action"]: row for row in catalogue()}
    live = {str(row["action"]): row for row in capabilities.get("actions") or []
            if isinstance(row, dict) and row.get("action")}
    counts: dict[str, int] = {}
    non_available, drift, incompatible, test_only = [], [], [], []
    for name in sorted(live):
        row = live[name]
        state = str(row.get("maturity") or "?")
        counts[state] = counts.get(state, 0) + 1
        expected = generated.get(name, {}).get("maturity")
        if state == TEST_ONLY:
            test_only.append(name)
        elif expected is not None and state != expected:
            drift.append({"action": name, "live": state, "generated": expected})
        if state == INCOMPATIBLE or (row.get("altium_compat") or {}).get("state") == "incompatible":
            incompatible.append({"action": name, "reasons": _reasons(row)})
        if state != "available":
            non_available.append({"action": name, "maturity": state, "generated": expected, "reasons": _reasons(row)})
    return {"live": len(live), "generated": len(generated), "counts": dict(sorted(counts.items())),
            "non_available": non_available, "state_drift": drift, "incompatible": incompatible,
            "test_only": test_only, "live_only": sorted(set(live) - set(generated) - set(test_only)),
            "generated_only": sorted(set(generated) - set(live)), "ok": not drift and not incompatible}


def live_lines(report: dict[str, Any]) -> list[str]:
    lines = [f"live {report['live']} actions, generated {report['generated']}: "
             + ", ".join(f"{state} {count}" for state, count in report["counts"].items())]
    for row in report["non_available"]:
        note = f" (generated: {row['generated']})" if row["generated"] not in (None, row["maturity"]) else ""
        lines.append(f"  {row['action']}  {row['maturity']}{note}" + (f"  {'; '.join(row['reasons'])}" if row["reasons"] else ""))
    lines += [f"  {row['action']}  available (generated: {row['generated']})" for row in report["state_drift"]
              if row["live"] == "available"]
    for key, label in (("live_only", "live only (not in generated/actions.json)"), ("generated_only", "not served live")):
        if report[key]:
            lines.append(f"{label}: {', '.join(report[key])}")
    if report["ok"]:
        lines.append("OK: every live state equals generated/actions.json; none unavailable-altium-incompatible")
    else:
        lines.append(f"FAIL: {len(report['state_drift'])} state drift(s), {len(report['incompatible'])} "
                     "unavailable-altium-incompatible: " + ", ".join(
                         sorted({row["action"] for row in report["state_drift"] + report["incompatible"]})))
    return lines
