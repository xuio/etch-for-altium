"""Shared surface builder for tests/test_cli_mcp_parity.py (every MCP tool has a CLI twin)."""
from __future__ import annotations

import argparse

from etch_for_altium import etch_mcp_catalog as catalog, mcp_server

#: MCP tools whose CLI twin is not the same-named verb (`etch_<verb>` -> `etch <verb>` is found automatically).
TWINS = {
    "etch_apply_release": "release batch apply", "etch_release": "release batch compile",
    "etch_approve": "release approve", "etch_reject": "release reject", "etch_attribution": "release attribution",
    "etch_review_plan": "release review-plan", "etch_plan": "release plan", "etch_review": "release review",
    "etch_board": "board", "etch_dialog": "dialog", "etch_sheets": "sheets", "etch_mcad": "mcad", "etch_spatial": "pcb",
    "etch_design_review_queue": "review-queue", "etch_call": "call", "etch_exec": "call", "etch_exec_read": "call",
    "etch_process_policy_inspect": "call", "etch_search": "search",
}
#: MCP param -> CLI flag where the spelling differs by design.
NAME_MAP = {
    "etch_exec": {"name": "action", "verbose": "compact"}, "etch_exec_read": {"name": "action", "verbose": "compact"},
    "etch_call": {"verbose": "compact"}, "etch_describe": {"sections": "schema"},   # --schema = sections=["schema"]
}


def parser() -> argparse.ArgumentParser:
    return catalog._parser()


def node(path: str) -> argparse.ArgumentParser:
    current = parser()
    for word in path.split():
        sub = catalog._subparsers(current)
        if sub is None or word not in sub.choices:
            break                   # a positional choice (`dialog status`): the rest are values, not commands
        current = sub.choices[word]
    return current


def names(current: argparse.ArgumentParser) -> set[str]:
    """Every spelling a param can take on this command and all its subcommands (dest, long flag, metavar)."""
    out: set[str] = set()
    for action in current._actions:
        if isinstance(action, argparse._SubParsersAction):
            for sub in action.choices.values():
                out |= names(sub)
            continue
        out.add(action.dest)
        if action.metavar:
            out.add(str(action.metavar).lower().replace("-", "_"))
        out |= {flag[2:].replace("-", "_") for flag in action.option_strings if flag.startswith("--")}
    return out


def commands(current: argparse.ArgumentParser | None = None, prefix: str = "") -> list[str]:
    current = current or parser()
    sub = catalog._subparsers(current)
    if sub is None:
        return [prefix]
    return [path for word, child in sub.choices.items() for path in commands(child, f"{prefix} {word}".strip())]


def twin(tool: str) -> str | None:
    if tool in catalog.RAW_TOOLS:
        return "host " + tool.removeprefix("etch_").replace("_", "-")
    if tool in TWINS:
        return TWINS[tool]
    base = tool.removeprefix("etch_")
    return next((verb for verb in (base.replace("_", " "), base.replace("_", "-")) if verb in catalog.VERBS), None)


def tools() -> dict[str, set[str]]:
    """Tool -> its params over every profile (the hybrid and full schemas of one name may differ)."""
    out: dict[str, set[str]] = {}
    for profile in mcp_server.PROFILES.values():
        for tool in profile:
            out.setdefault(tool["name"], set()).update((tool.get("inputSchema") or {}).get("properties") or {})
    return out


def gaps() -> dict[tuple[str, str], str]:
    """(tool, param) pairs with no CLI spelling; param "*" = the tool has no CLI twin at all."""
    found: dict[tuple[str, str], str] = {}
    for tool, params in sorted(tools().items()):
        path = twin(tool)
        if path is None:
            found[(tool, "*")] = "no twin"
            continue
        if path.startswith("host "):
            continue            # `etch host` takes exactly the tool's schema (McpServer.run_host_tool checks it)
        spelled = names(node(path))
        mapped = NAME_MAP.get(tool, {})
        for param in sorted(params):
            cli = mapped.get(param, param)
            if not {cli, cli + "_path", cli.removesuffix("_path")} & spelled:
                found[(tool, param)] = path
    return found


#: CLI flags every client verb may carry that are client transport, not tool params (MCP has its own transport).
CLI_TRANSPORT = {"help", "json", "color", "detach", "wait_seconds", "instance", "json_errors", "profile", "profile_trace", "wait_timeout",
                 "command", "options_file", "snapshot_handle"}


def reverse_gaps() -> dict[str, list[str]]:
    """Twinned tool -> CLI spellings with no MCP param (the other direction of gaps())."""
    out: dict[str, list[str]] = {}
    for tool, params in sorted(tools().items()):
        path = twin(tool)
        if not path or path.startswith("host ") or path == "call":
            continue
        back = {cli: mcp for mcp, cli in NAME_MAP.get(tool, {}).items()}
        missing = [name for name in sorted(names(node(path)) - CLI_TRANSPORT)
                   if not {back.get(name, name), back.get(name, name) + "_path",
                           back.get(name, name).removesuffix("_path")} & params]
        if missing:
            out[tool] = missing
    return out
