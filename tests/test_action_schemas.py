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

import jsonschema
import pytest

from etch_for_altium import etch_cli, etch_mcp_catalog, etch_paging, etch_schemas, mcp_server
from netquery_demo import demo_export
from test_mcp_server import call, daily_server

ROOT = Path(__file__).resolve().parents[1]
FIXTURES = ROOT / "fixtures/action-schemas"
DOCUMENT = etch_schemas.document()


def _fixture(name: str) -> dict:
    return json.loads((FIXTURES / name).read_text(encoding="utf-8"))


def _valid(schema: dict, value: object) -> None:
    errors = sorted(jsonschema.Draft202012Validator(schema).iter_errors(value), key=lambda error: list(error.path))
    assert not errors, [f"{list(error.path)}: {error.message}" for error in errors[:5]]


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


# ---- contract: one example per schema'd name ---------------------------------------------------------------------

EXAMPLES = _fixture("params.json")
#: Examples the MCP policy refuses by design (not promoted, or a design-file write through a named path).
MCP_REFUSED = _fixture("mcp-refused.json")


def test_every_param_schema_has_one_example() -> None:
    assert set(EXAMPLES) == {name for name, schema in DOCUMENT["params"].items() if schema is not None}


@pytest.mark.parametrize("name", sorted(EXAMPLES))
def test_example_params_validate_and_pass_the_mcp_guard(name: str) -> None:
    _valid(DOCUMENT["params"][name], EXAMPLES[name])
    _valid(next(tool for tool in mcp_server.PROFILES["all"] if tool["name"] == "etch_exec")["inputSchema"],
           {"name": name, "params": EXAMPLES[name]})
    if name in MCP_REFUSED:
        with pytest.raises(etch_mcp_catalog.PolicyRefusal, match="not promoted" if MCP_REFUSED[name] == "not promoted"
                           else "design file through a path"):
            etch_mcp_catalog.guard_action(name, EXAMPLES[name])
    else:
        etch_mcp_catalog.guard_action(name, EXAMPLES[name])


def test_every_result_schema_has_a_recorded_reply() -> None:
    assert {path.stem for path in (FIXTURES / "replies").glob("*.json")} == set(DOCUMENT["results"])


@pytest.mark.parametrize("name", ["etch_ask", "etch_summary"])
def test_recorded_and_live_daily_replies_match_the_result_schema(name: str, tmp_path, monkeypatch) -> None:
    schema = DOCUMENT["results"][name]
    _valid(schema, _fixture(f"replies/{name}.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    monkeypatch.setenv("ETCH_MCP_ROOTS", str(tmp_path))
    export = tmp_path / "demo-export.json"
    export.write_text(json.dumps(demo_export()), encoding="utf-8")
    if name == "etch_ask":
        arguments, argv = {"source": "rails", "project": str(export), "limit": 2}, ["ask", "rails", str(export), "--limit", "2"]
    else:
        arguments, argv = {"project": str(export)}, ["summary", str(export)]
    over_mcp = call(daily_server(Mock())[0], name, arguments)["value"]
    over_cli = _cli_json([*argv, "--json"])
    _valid(schema, over_mcp)
    _valid(schema, over_cli)
    assert {key: value for key, value in over_mcp.items() if key != "exit_code"} == over_cli
    _valid(DOCUMENT["results"][name], {**over_cli, "unknown_future_key": 1})        # open objects: growth is no break


@pytest.mark.parametrize("name", ["pcb.query", "sch.query"])
@pytest.mark.parametrize("verbose", [False, True])
def test_recorded_native_query_replies_match_through_compact_and_verbose(name: str, verbose: bool) -> None:
    recorded = _fixture(f"replies/{name}.json")
    _valid(DOCUMENT["params"][name], recorded["params"])
    _, spec = etch_paging.to_native(name, recorded["params"])
    job = etch_paging.annotate(recorded["job"], spec)
    # MCP etch_exec_read and CLI `etch call` share _shape_job (compact by default, --verbose / verbose=true full).
    shaped = mcp_server._shape_job(job, {"verbose": verbose, "fields": [], "name": name})
    _valid(DOCUMENT["results"][name], shaped["result"])
    assert isinstance(shaped["result"]["matches"], list if verbose else dict)
    assert shaped["result"]["paging"]["truncated"] is recorded["job"]["result"]["truncated"]
    one_row = {"status": "succeeded", "result": {"matches": recorded["job"]["result"]["matches"][:1]}}
    single = mcp_server._shape_job(one_row, {"verbose": False, "fields": [], "name": name})
    _valid(DOCUMENT["results"][name], single["result"])
