"""The `etch` argparse tree is the single source of the direct MCP tools' param types.

Every property of a daily/hybrid tool whose CLI twin declares the same param (dest, long flag or positional metavar)
takes its type, items and enum from that argparse action; the tool literal keeps only the description and the
MCP-only params (each listed with a reason in tests/test_cli_mcp_parity.py). MCP_SHAPE lists the params whose MCP
shape differs from the CLI value on purpose, one reason each.
"""
from __future__ import annotations

import argparse
import re
from typing import Any

#: MCP tools whose CLI twin is not the same-named verb (`etch_<verb>` -> `etch <verb>` is found automatically).
TWINS = {
    "etch_apply_release": "release batch apply", "etch_release": "release batch compile",
    "etch_approve": "release approve", "etch_reject": "release reject", "etch_attribution": "release attribution",
    "etch_review_plan": "release review-plan", "etch_plan": "release plan", "etch_review": "release review",
    "etch_board": "board", "etch_dialog": "dialog", "etch_sheets": "sheets", "etch_mcad": "mcad", "etch_state": "state restore", "etch_spatial": "pcb",
    "etch_design_review_queue": "review-queue", "etch_call": "call", "etch_exec": "call", "etch_exec_read": "call",
    "etch_process_policy_inspect": "call", "etch_search": "search", "etch_code": "run",
    "etch_copper_check": "copper check", "etch_copper_fanout": "copper fanout",
    "etch_copper_preview": "copper preview",
}
#: MCP param -> CLI flag where the spelling differs by design.
NAME_MAP = {
    "etch_exec": {"name": "action", "verbose": "compact"}, "etch_exec_read": {"name": "action", "verbose": "compact"},
    "etch_call": {"verbose": "compact"},
}

_INLINE = "MCP takes the object inline; the CLI flag takes a JSON file or string"
_ARRAY = "MCP takes a JSON array; the CLI takes a comma list or a repeated flag"
_SWITCH = "MCP switch; the CLI flag takes the value (project, saved file or snapshot) the switch defaults"
#: Params whose MCP shape differs from the CLI value on purpose (tool -> param -> reason).
MCP_SHAPE: dict[str, dict[str, str]] = {
    "etch_apply": {"options": _INLINE}, "etch_pull": {"options": _INLINE}, "etch_plan": {"options": _INLINE},
    "etch_render": {"options": _INLINE}, "etch_call": {"params": _INLINE}, "etch_islands": {"rules": _INLINE},
    "etch_show": {"record": _INLINE, "violation": _INLINE},
    "etch_spatial": {"rules": _INLINE, "part": _ARRAY, "layers": _ARRAY, "kinds": _ARRAY, "source_nets": _ARRAY,
                     "target_nets": _ARRAY, "nets": _ARRAY, "reference_nets": _ARRAY},
    "etch_ask": {"select": _ARRAY}, "etch_summary": {"erc": _SWITCH}, "etch_selection": {"validate": _SWITCH},
}
_TYPE_KEYS = ("type", "items", "enum")


def _subparsers(parser: argparse.ArgumentParser) -> argparse._SubParsersAction | None:
    return next((action for action in parser._actions if isinstance(action, argparse._SubParsersAction)), None)


def node(root: argparse.ArgumentParser, path: str) -> argparse.ArgumentParser:
    current = root
    for word in path.split():
        sub = _subparsers(current)
        if sub is None or word not in sub.choices:
            break                   # a positional choice (`dialog status`): the rest are values, not commands
        current = sub.choices[word]
    return current


def twin(tool: str, verbs: Any, raw_tools: Any = ()) -> str | None:
    """CLI command path of an MCP tool (`host <tool>` for a raw host tool), None without a twin."""
    if tool in raw_tools:
        return "host " + tool.removeprefix("etch_").replace("_", "-")
    if tool in TWINS:
        return TWINS[tool]
    base = tool.removeprefix("etch_")
    return next((verb for verb in (base.replace("_", " "), base.replace("_", "-")) if verb in verbs), None)


def norm(word: str) -> str:
    """One spelling form: lower case, every run of non-identifier characters (`-`, `,`, `[`, `|`, space) -> `_`."""
    return re.sub(r"[^0-9a-z_]+", "_", word.lower()).strip("_")


def spellings(action: argparse.Action) -> set[str]:
    """The names one CLI param can be matched by: its dest, its long flags and, for a positional only, its metavar.
    An optional flag's metavar is a value placeholder (`--older-than DAYS`), never a param name of its own."""
    out = {action.dest} | {norm(flag[2:]) for flag in action.option_strings if flag.startswith("--")}
    if action.metavar and not action.option_strings:
        out.add(norm(str(action.metavar)))
    return out


def actions(current: argparse.ArgumentParser) -> list[argparse.Action]:
    """Every param action of this command and all its subcommands, in declaration order."""
    out: list[argparse.Action] = []
    for action in current._actions:
        if isinstance(action, argparse._SubParsersAction):
            for sub in action.choices.values():
                out += actions(sub)
        else:
            out.append(action)
    return out


def matches(param: str, spelled: set[str]) -> bool:
    return bool({param, param + "_path", param.removesuffix("_path")} & spelled)


def derive(action: argparse.Action) -> dict[str, Any]:
    """JSON-schema type of one argparse action: flags -> boolean, int/float -> integer/number, repeatable or nargs
    +/* -> array, choices -> enum, everything else a string."""
    if action.nargs == 0:
        kind: dict[str, Any] = {"type": "boolean"}
    else:
        kind = {"type": {int: "integer", float: "number"}.get(action.type, "string")}
        if action.choices and kind["type"] == "string":
            kind = {"enum": list(action.choices)}
    if isinstance(action, argparse._AppendAction) or action.nargs in ("+", "*"):
        kind = {"type": "array", "items": kind}
    return kind


def generated(tool: dict[str, Any], root: argparse.ArgumentParser, verbs: Any) -> dict[str, Any]:
    """The tool with every CLI-backed property typed from its argparse action (MCP_SHAPE and MCP-only params kept)."""
    path = twin(tool["name"], verbs)
    schema = tool.get("inputSchema") or {}
    if path is None or not schema.get("properties"):
        return tool
    params = actions(node(root, path))
    keep = MCP_SHAPE.get(tool["name"], {})
    properties = {}
    for name, spec in schema["properties"].items():
        action = None if name in keep else next((a for a in params if matches(name, spellings(a))), None)
        properties[name] = spec if action is None else {**derive(action), **{k: v for k, v in spec.items()
                                                                            if k not in _TYPE_KEYS}}
    return {**tool, "inputSchema": {**schema, "properties": properties}}
