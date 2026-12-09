"""Typed action schemas (etch_schemas, generated/action-schemas.json): generator drift, describe --schema parity
between the CLI and MCP, and the contract test (one example per schema'd name, validated through both shapes)."""
from __future__ import annotations

import io
import json
import subprocess
import sys
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import Mock

import pytest

from etch_for_altium import etch_cli, etch_schemas, mcp_server
from test_mcp_server import call

ROOT = Path(__file__).resolve().parents[1]


def _cli_json(argv: list[str]) -> dict:
    out = io.StringIO()
    with redirect_stdout(out):
        assert etch_cli.main(argv) == 0
    return json.loads(out.getvalue())


def test_generated_schemas_are_current() -> None:
    result = subprocess.run([sys.executable, str(ROOT / "scripts/generate_action_schemas.py"), "--check"],
                            capture_output=True, text=True, env={"PYTHONPATH": str(ROOT / "src"), "PATH": ""})
    assert result.returncode == 0, result.stderr


def test_every_action_with_derived_params_has_a_param_schema() -> None:
    document = etch_schemas.document()
    hints = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))["actions"]
    assert set(document["params"]) == set(hints)
    missing = {name for name, hint in hints.items() if "params" not in hint}
    assert {name for name, schema in document["params"].items() if schema is None} == missing
    assert document["counts"]["params"] == len(hints) - len(missing)


def test_param_schema_maps_types_required_enums_defaults_and_paging_aliases() -> None:
    hint = {"params": {"mode": {"type": "string", "enum": ["a", "b"], "required": True},
                       "names": {"type": "string[]"}, "page_limit": {"type": "integer", "default": 50},
                       "path": {"type": "string", "required_unless": "snapshot_id"}, "blob": {}}, "closed": False}
    schema = etch_schemas.param_schema("x", hint, {"limit": "page_limit", "page": "page_offset"})
    assert schema["required"] == ["mode"] and "additionalProperties" not in schema
    assert schema["properties"]["mode"] == {"type": "string", "enum": ["a", "b"]}
    assert schema["properties"]["names"] == {"type": "array", "items": {"type": "string"}}
    assert schema["properties"]["page_limit"]["default"] == 50 and schema["properties"]["blob"] == {}
    assert schema["properties"]["path"]["description"] == "required unless snapshot_id"
    assert schema["properties"]["limit"]["type"] == "integer" and "alias of page_offset" in \
        schema["properties"]["page"]["description"]
    assert etch_schemas.param_schema("x", {"derived": "no-dispatch"}) is None


@pytest.mark.parametrize("name", ["pcb.query", "etch_ask", "etch_summary", "bom.inspect", "status"])
def test_describe_schema_is_the_same_json_from_cli_and_mcp(name: str) -> None:
    server = mcp_server.McpServer(Mock(), profile="hybrid")
    over_mcp = call(server, "etch_describe", {"name": name, "sections": ["schema"]})["value"]
    assert over_mcp == _cli_json(["describe", name, "--schema", "--json"]) == \
        mcp_server.describe_reply({"name": name, "sections": ["schema"]})
    assert set(over_mcp) == {"name", "kind", "schema"} and over_mcp["schema"]["$schema"] == etch_schemas.DIALECT


def test_describe_schema_refuses_unknown_sections_and_names() -> None:
    with pytest.raises(ValueError, match="unknown sections"):
        mcp_server.describe_reply({"name": "pcb.query", "sections": ["errors"]})
    with pytest.raises((KeyError, ValueError)):
        mcp_server.describe_reply({"name": "no.such.action", "sections": ["schema"]})
