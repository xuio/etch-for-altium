"""U6 (H170): length action/MCP params carry a unit; a bare number is refused with BARE_LENGTH."""
from __future__ import annotations

import json
import re
from pathlib import Path
from unittest.mock import Mock

import pytest

from etch_for_altium.mcp_server import McpServer
from test_mcp_server import call

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin"
PARAMS = json.loads((ROOT / "generated" / "action-params.json").read_text(encoding="utf-8"))["actions"]

LENGTH_PARAMS = (("schematic.coords.round.plan", "grid"), ("schematic.coords.round.apply", "grid"),
                 ("schematic.junctions.cross.apply", "grid"), ("multiboard.assembly.mating_candidates", "ray_radius"))


@pytest.mark.parametrize(("action", "name"), LENGTH_PARAMS)
def test_length_action_params_are_unit_strings(action, name):
    assert PARAMS[action]["params"][name]["type"] == "string"


def test_length_action_params_read_through_the_shared_parser():
    sources = {p.name: p.read_text(encoding="utf-8") for p in (PLUGIN / "SchematicCoordRoundActions.cs",
                                                                PLUGIN / "SchematicJunctionCrossActions.cs",
                                                                PLUGIN / "MultiBoardAssemblyActions.cs")}
    joined = "\n".join(sources.values())
    assert not re.search(r'JsonFields\.(Int|Double)\((parameters|value), "(grid|ray_radius)"', joined)
    assert sources["SchematicCoordRoundActions.cs"].count('JsonFields.LengthString(parameters, "grid")') == 2
    assert sources["SchematicJunctionCrossActions.cs"].count('JsonFields.LengthString(parameters, "grid")') == 1
    assert 'JsonFields.LengthString(parameters, "ray_radius")' in sources["MultiBoardAssemblyActions.cs"]
    assert 'JsonFields.LengthString(value, "ray_radius")' in sources["MultiBoardAssemblyActions.cs"]
    helper = (PLUGIN / "JsonFields.cs").read_text(encoding="utf-8")
    assert "LengthCore.ParseLength(" in helper and "error.Code" in helper


def _server_with_geometry(tmp_path):
    from test_etch_spatial import geometry
    path = tmp_path / "geometry.json"
    path.write_text(json.dumps({"result": geometry()}), encoding="utf-8")
    factory = Mock(side_effect=AssertionError("a saved .json must not build a host client"))
    return McpServer(Mock(name="legacy"), daily_bridge_factory=factory, profile="all"), str(path)


@pytest.mark.parametrize(("args", "key"), [({"query": "gaps", "net": "SPI", "within": 0.5}, "within"),
                                           ({"query": "under", "part": ["U1"], "layers": ["L2"], "margin": 1}, "margin"),
                                           ({"query": "pair", "nets": ["SPI", "SW"], "coupled_within": 0.2}, "coupled_within")])
def test_mcp_spatial_refuses_bare_lengths(tmp_path, args, key):
    server, path = _server_with_geometry(tmp_path)
    result = call(server, "etch_spatial", {"source": path, **args})
    assert result["isError"] and result["value"]["error"]["code"] == "BARE_LENGTH"
    assert key in result["value"]["error"]["message"]


def test_mcp_spatial_lengths_with_units_match_mm(tmp_path):
    server, path = _server_with_geometry(tmp_path)
    mm = call(server, "etch_spatial", {"query": "gaps", "source": path, "net": "SPI", "within": "0.5mm"})["value"]
    mil = call(server, "etch_spatial", {"query": "gaps", "source": path, "net": "SPI", "within": "19.685mil"})["value"]
    assert mm["exit_code"] == 0 and "SW" in mm["text"] and "SW" in mil["text"]
    under = call(server, "etch_spatial", {"query": "under", "source": path, "part": ["U1"], "layers": ["L2"], "margin": "1mm"})
    assert not under.get("isError")
    bad = call(server, "etch_spatial", {"query": "gaps", "source": path, "net": "SPI", "within": "0.5 furlong"})
    assert bad["isError"] and bad["value"]["error"]["code"] in ("LENGTH_UNIT_UNKNOWN", "LENGTH_SYNTAX")


def test_mcp_render_margin_refuses_bare_and_describes_units():
    from etch_for_altium import mcp_server
    with pytest.raises(mcp_server.etch_daily.InputError) as bare:
        mcp_server._length_mm({"margin": 3}, "margin", 3.0)
    assert bare.value.code == "BARE_LENGTH"
    assert mcp_server._length_mm({"margin": "2.54mm"}, "margin", 3.0) == pytest.approx(2.54)
    assert mcp_server._length_mm({"margin": "100mil"}, "margin", 3.0) == pytest.approx(2.54)
    assert mcp_server._length_mm({}, "margin", 3.0) == 3.0
    server = McpServer(Mock(name="legacy"), profile="all")
    tools = server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/list", "params": {}})["result"]["tools"]
    render = next(tool for tool in tools if tool["name"] == "etch_render")["inputSchema"]["properties"]
    assert "unit" in render["margin"]["description"]
