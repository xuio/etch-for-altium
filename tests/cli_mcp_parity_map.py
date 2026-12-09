"""Shared surface builder for tests/test_cli_mcp_parity.py (every MCP tool has a CLI twin)."""
from __future__ import annotations

import argparse

from etch_for_altium import etch_mcp_catalog as catalog, etch_mcp_cli_schema as schema, mcp_server
from etch_for_altium.etch_mcp_cli_schema import NAME_MAP, TWINS, norm, spellings  # noqa: F401 (re-exported)


def parser() -> argparse.ArgumentParser:
    return catalog._parser()


def node(path: str) -> argparse.ArgumentParser:
    return schema.node(parser(), path)


def params(current: argparse.ArgumentParser) -> list[tuple[str, set[str]]]:
    """(dest, spellings) of every param on this command and all its subcommands, one pair per argparse action."""
    return [(action.dest, spellings(action)) for action in schema.actions(current)]


def names(current: argparse.ArgumentParser) -> set[str]:
    """Every spelling a param can take on this command and all its subcommands."""
    return set().union(*(spelled for _, spelled in params(current)))


def commands(current: argparse.ArgumentParser | None = None, prefix: str = "") -> list[str]:
    current = current or parser()
    sub = catalog._subparsers(current)
    if sub is None:
        return [prefix]
    return [path for word, child in sub.choices.items() for path in commands(child, f"{prefix} {word}".strip())]


def twin(tool: str) -> str | None:
    return schema.twin(tool, catalog.VERBS, catalog.RAW_TOOLS)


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
    """Twinned tool -> dests of CLI params with no MCP param (the other direction of gaps()); a param matches when any
    of its spellings (dest, long flag, positional metavar) is an MCP param of the tool."""
    out: dict[str, list[str]] = {}
    for tool, mcp in sorted(tools().items()):
        path = twin(tool)
        if not path or path.startswith("host ") or path == "call":
            continue
        back = {cli: param for param, cli in NAME_MAP.get(tool, {}).items()}
        missing = set()
        for dest, spelled in params(node(path)):
            if spelled & CLI_TRANSPORT:
                continue
            if not any({back.get(n, n), back.get(n, n) + "_path", back.get(n, n).removesuffix("_path")} & mcp
                       for n in spelled):
                missing.add(dest)
        if missing:
            out[tool] = sorted(missing)
    return out
