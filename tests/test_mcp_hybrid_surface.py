"""The default (hybrid) MCP surface matches its documentation: tool names, tool count and token figures (INT187)."""
from __future__ import annotations

import json
import re
from pathlib import Path

from etch_for_altium import etch_mcp_catalog, etch_mcp_config, mcp_server

ROOT = Path(__file__).resolve().parents[1]
DOC = (ROOT / "docs" / "CLIENTS-AND-MCP.md").read_text(encoding="utf-8")


def _tokens(tools: list[dict]) -> float:
    """Tool-definition cost as an MCP client sends it: compact JSON, about 4 characters per token."""
    return len(json.dumps(tools, separators=(",", ":"))) / 4


def _hybrid_section() -> str:
    start = DOC.index("The default **hybrid** surface")
    return DOC[start:DOC.index("- `etch_search {query", start)]


def test_summary_is_direct_and_ask_erc_config_stay_in_the_catalog():
    hybrid = {tool["name"] for tool in mcp_server.PROFILES["hybrid"]}
    assert "etch_summary" in hybrid
    assert {"etch_ask", "etch_erc_config"}.isdisjoint(hybrid)
    for verb in ("ask", "erc-config", "summary"):     # reachable through etch_exec_read
        assert etch_mcp_catalog.kind_of(verb) == "verb", verb
        rows = etch_mcp_catalog.search(mcp_server.PROFILES["all"], verb, kind="verb", limit=40)["results"]
        row = next(row for row in rows if row["name"] == verb)
        assert row["read_only"], verb


def test_documented_hybrid_tools_are_exactly_the_profile():
    section = _hybrid_section()
    listed = set(re.findall(r"`(etch_[a-z_]+)`", section)) - {"etch_ask", "etch_erc_config", "etch_exec_read"}
    meta = {tool["name"] for tool in mcp_server.META_TOOLS}
    assert listed == {tool["name"] for tool in mcp_server.PROFILES["hybrid"]} - meta
    count = int(re.search(r"lists (\d+) tools", section).group(1))
    assert count == len(mcp_server.PROFILES["hybrid"])


def test_documented_token_figures_are_within_ten_percent():
    section = _hybrid_section()
    hybrid_k, full_k = (float(value) for value in re.findall(r"about (\d+(?:\.\d+)?)k", section)[:2])
    for documented, measured in ((hybrid_k, _tokens(mcp_server.PROFILES["hybrid"])),
                                 (full_k, _tokens(mcp_server.PROFILES["all"]))):
        assert abs(documented * 1000 - measured) <= 0.1 * measured, (documented, measured)
    source = Path(etch_mcp_config.__file__).read_text(encoding="utf-8")
    assert f"about {full_k}k tokens" in source and f"about {hybrid_k}k)" in source


def test_instructions_point_to_summary_first():
    assert "etch_summary first" in mcp_server.INSTRUCTIONS
