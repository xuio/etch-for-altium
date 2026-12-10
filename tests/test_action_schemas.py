"""Typed action schemas (etch_schemas, generated/action-schemas.json): generator drift, describe --schema parity
between the CLI and MCP, and the contract test (one example per schema'd name, validated through both shapes)."""
from __future__ import annotations

import importlib.util
import io
import json
import subprocess
import sys
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import Mock

import jsonschema
import pytest

from etch_for_altium import etch_cli, etch_mcp_catalog, etch_naming, etch_paging, etch_schemas, mcp_server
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
    assert over_mcp["schema"]["params"] is not None


def test_describe_schema_refuses_unknown_sections_and_names() -> None:
    # "schema" is a reserved section: it stands alone (other names are the generic describe key filter).
    with pytest.raises(ValueError, match="stands alone"):
        mcp_server.describe_reply({"name": "pcb.query", "sections": ["schema", "errors"]})
    with pytest.raises((KeyError, ValueError)):
        mcp_server.describe_reply({"name": "no.such.action", "sections": ["schema"]})


# ---- contract: one example per schema'd name ---------------------------------------------------------------------

EXAMPLES = _fixture("params.json")
#: Examples the MCP policy refuses by design (not promoted, or a design-file write through a named path).
MCP_REFUSED = _fixture("mcp-refused.json")


def test_every_param_schema_has_one_example() -> None:
    assert set(EXAMPLES) == {name for name, schema in DOCUMENT["params"].items() if schema is not None}


def _invalid(schema: dict, value: object) -> None:
    assert list(jsonschema.Draft202012Validator(schema).iter_errors(value)), value


def test_bom_export_schema_carries_the_conditional_output_path() -> None:
    """PARAMFIX2: output_path is required unless format is an OutJob-native one (BomActions.cs lowercases format)."""
    schema = DOCUMENT["params"]["bom.export"]
    _invalid(schema, {"project": "a.PrjPcb"})
    _invalid(schema, {"project": "a.PrjPcb", "format": "csv"})
    for value in ({"project": "a.PrjPcb", "output_path": "bom.csv"}, {"project": "a.PrjPcb", "format": "xlsx"},
                  {"project": "a.PrjPcb", "format": "PDF"}, {"project": "a.PrjPcb", "format": "native"}):
        _valid(schema, value)


def test_every_conditional_requirement_is_exported_as_json_schema() -> None:
    actions = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))["actions"]
    rows = [(name, key) for name, hint in actions.items() for key, spec in (hint.get("params") or {}).items()
            if spec.get("required_unless")]
    assert rows
    for name, key in rows:
        schema = DOCUMENT["params"][name]
        assert "x-required-unless" not in schema, name
        key = etch_naming.param_aliases(name).get(key, key) if key in schema["properties"] and \
            schema["properties"][key].get("deprecated") else key          # renamed: the canonical name carries it
        assert any(key in (branch.get("required") or []) for group in schema.get("allOf", [])
                   for branch in group.get("anyOf", [])), (name, key)


def test_required_unless_forms_translate_to_any_of() -> None:
    hint = {"params": {"plan_id": {"type": "string"}, "a": {"type": "string", "required_unless": "plan_id"},
                       "path": {"type": "string"},
                       "sha": {"type": "string", "required_unless": "IsSchLib(parameters)"},
                       "d_path": {"type": "string", "required_unless": 'parameters.TryGetProperty("desired", out var '
                                  'desired) && desired.ValueKind == JsonValueKind.Object'},
                       "desired": {"type": "object"}, "rb": {"type": "string"},
                       "h": {"type": "string", "required_unless": 'JsonFields.String(parameters, "rb") is not null'},
                       "odd": {"type": "string", "required_unless": "Something(parameters) > 2"}}}
    schema = etch_schemas.param_schema("x", hint)
    _invalid(schema, {"sha": "1", "d_path": "p", "h": "x"})
    _valid(schema, {"plan_id": "p", "path": "a.SchLib", "desired": {}, "rb": "r"})
    _invalid(schema, {"plan_id": "p", "path": "a.PcbLib", "desired": {}, "rb": "r"})
    _invalid(schema, {"plan_id": "p", "path": "a.SchLib", "desired": "no", "rb": "r"})
    assert schema["x-required-unless"] == {"odd": "Something(parameters) > 2"}


def test_required_if_conditions_translate_to_any_of_not() -> None:
    hint = {"params": {"format": {"type": "string"}, "src": {"type": "string"},
                       "out": {"type": "string", "required_if": 'format is "a" or "b" || format is "c" && src'},
                       "odd": {"type": "string", "required_if": "Weird(format) > 2"},
                       "on": {"type": "boolean"}, "when_on": {"type": "string", "required_if": "on is true"},
                       "local": {"type": "string", "required_if": "planNow (local)"}}}
    schema = etch_schemas.param_schema("x", hint)
    _invalid(schema, {"on": True})
    _valid(schema, {"on": False})
    _invalid(schema, {"format": "A"})
    _invalid(schema, {"format": "c", "src": "s"})
    _valid(schema, {"format": "c"})
    _valid(schema, {"format": "z"})
    _valid(schema, {"format": "b", "out": "o"})
    assert schema["x-required-if"] == {"odd": "Weird(format) > 2", "local": "planNow (local)"}


def test_pcb_export_schema_needs_the_outjob_params_for_an_outjob_format() -> None:
    schema = DOCUMENT["params"]["pcb.export"]
    full = {"format": "gerber", "project": "p.PrjPcb", "outjob_path": "o.OutJob", "out_dir": "out",
            "output_medium": "Gerber"}
    _valid(schema, full)
    _invalid(schema, {key: value for key, value in full.items() if key != "output_medium"})
    _valid(schema, {"format": "zzz"})                                   # other formats: no OutJob params needed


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
    assert {path.stem for path in (FIXTURES / "replies").glob("*.json")} <= set(DOCUMENT["results"])
    assert {path.stem for path in (FIXTURES / "returns").glob("*.json")} == set(DOCUMENT["results"])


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
    _valid(schema, {**over_cli, "exit_code": 0})   # the CLI reports exit_code as its process exit code
    assert {key: value for key, value in over_mcp.items() if key != "exit_code"} == over_cli
    _valid(DOCUMENT["results"][name], {**over_cli, "exit_code": 0, "unknown_future_key": 1})        # open objects: growth is no break


@pytest.mark.parametrize("name", ["pcb.query", "sch.query"])
@pytest.mark.parametrize("verbose", [False, True])
def test_recorded_native_query_replies_match_through_compact_and_verbose(name: str, verbose: bool) -> None:
    recorded = _fixture(f"replies/{name}.json")
    _valid(DOCUMENT["params"][name], recorded["params"])
    _, spec = etch_paging.to_native(name, recorded["params"])
    job = etch_paging.annotate(recorded["job"], spec)
    # MCP etch_exec_read and CLI `etch call` share _shape_job (compact by default, --verbose / verbose=true full).
    shaped = mcp_server._shape_job(job, {"verbose": verbose, "fields": [], "name": name})
    # the generated schema documents the compact reply an etch_code call gets: every recording is shaped that way
    # and validated, rows included, whichever form the caller asked for
    compact = mcp_server._shape_job(job, {"verbose": False, "fields": [], "name": name})
    _valid(DOCUMENT["results"][name], compact["result"])
    assert isinstance(shaped["result"]["matches"], list if verbose else dict)
    assert shaped["result"]["paging"]["truncated"] is recorded["job"]["result"]["truncated"]
    one_row = {**job, "result": {**job["result"], "matches": job["result"]["matches"][:1]}}
    single = mcp_server._shape_job(one_row, {"verbose": False, "fields": [], "name": name})
    assert isinstance(single["result"]["matches"], list)
    _valid(DOCUMENT["results"][name], single["result"])


@pytest.mark.parametrize("path", sorted((FIXTURES / "replies").glob("*.json")), ids=lambda path: path.stem)
def test_every_recorded_reply_validates_compact_against_its_generated_schema(path: Path) -> None:
    sys.path.insert(0, str(ROOT / "scripts"))
    import generate_reply_schemas as gen
    recorded = json.loads(path.read_text(encoding="utf-8"))
    job = recorded.get("job")
    reply = gen.code_reply(path.stem, {**job, "params": recorded.get("params")}) if isinstance(job, dict) else recorded
    _valid(DOCUMENT["results"][path.stem], reply)


def test_recorded_outjob_inspect_reply_matches_through_compact_and_verbose() -> None:
    recorded = _fixture("replies/outjob.inspect.json")
    _valid(DOCUMENT["params"]["outjob.inspect"], recorded["params"])
    for verbose in (False, True):
        shaped = mcp_server._shape_job(recorded["job"], {"verbose": verbose, "fields": [], "name": "outjob.inspect"})
        _valid(DOCUMENT["results"]["outjob.inspect"], shaped["result"])
        assert shaped["result"]["media"][0]["enabled_outputs"]


def test_results_needing_capture_are_known_names_without_a_schema() -> None:
    need = set(DOCUMENT["counts"]["results_need_capture"])
    tools = {tool["name"] for tool in mcp_server.PROFILES["all"]}
    assert need and need.isdisjoint(DOCUMENT["results"]) and need <= set(DOCUMENT["params"]) | tools


def _verb_example(name: str) -> dict:
    rows, _, groups = etch_mcp_catalog.verb_schema_rows(name)
    by_name = {row["name"]: row for row in rows}
    example = {row["name"]: etch_mcp_catalog._placeholder(row) for row in rows if row.get("required")}
    return {**example, **{group[0]: etch_mcp_catalog._placeholder(by_name[group[0]]) for group in groups}}


@pytest.mark.parametrize("name", sorted(etch_mcp_catalog.VERBS))
def test_verb_param_schema_matches_what_verb_argv_accepts(name: str) -> None:
    schema = DOCUMENT["verbs"][name]
    example = _verb_example(name)
    _valid(schema, example)
    etch_mcp_catalog.verb_argv(name, example)
    assert not jsonschema.Draft202012Validator(schema).is_valid({**example, "not_a_param": 1})
    with pytest.raises(ValueError):
        etch_mcp_catalog.verb_argv(name, {**example, "not_a_param": 1})
    rows = {row["name"]: row for row in etch_mcp_catalog.verb_schema_rows(name)[0]}
    assert set(rows) <= set(schema["properties"]) and set(schema["required"]) <= set(rows)


def test_every_verb_has_a_param_schema() -> None:
    assert set(DOCUMENT["verbs"]) == set(etch_mcp_catalog.VERBS) and DOCUMENT["counts"]["verbs"] == len(DOCUMENT["verbs"])


def test_action_schemas_take_params_from_the_handler_source_not_the_generated_file(monkeypatch) -> None:
    """GEN-REGEN-3PASS: generate_action_schemas once read generated/action-params.json, which
    generate_api_surface writes, so a run in the other order was stale until a further pass. The params
    now come from the handler source, so one run in any order is final."""
    spec = importlib.util.spec_from_file_location("_gen_action_schemas", ROOT / "scripts/generate_action_schemas.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    read_text = Path.read_text

    def guarded(self: Path, *args, **kwargs) -> str:
        if self.as_posix().endswith("generated/action-params.json"):
            raise AssertionError(f"generate_action_schemas read {self}")
        return read_text(self, *args, **kwargs)

    monkeypatch.setattr(Path, "read_text", guarded)
    assert module.render() == read_text(ROOT / "generated/action-schemas.json", encoding="utf-8")


def test_action_schemas_take_results_from_the_recorded_replies_not_the_generated_bundle(monkeypatch) -> None:
    """GEN-ORDER2: generate_action_schemas once took its results from etch_schemas.RESULTS, i.e. from
    generated/reply-schemas.json, which generate_reply_schemas writes (and that script took its action names
    from generated/actions.json, which generate_api_surface writes). The results now come from the recorded
    replies through the reply generator's own reader, so one run in any order is final."""
    spec = importlib.util.spec_from_file_location("_gen_action_schemas2", ROOT / "scripts/generate_action_schemas.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    monkeypatch.setattr(etch_schemas, "RESULTS", {"stale.bundle": {"type": "object"}})
    read_text = Path.read_text
    generated = ("generated/reply-schemas.json", "generated/actions.json", "generated/action-params.json")

    def guarded(self: Path, *args, **kwargs) -> str:
        if self.as_posix().endswith(generated):
            raise AssertionError(f"generate_action_schemas read {self}")
        return read_text(self, *args, **kwargs)

    monkeypatch.setattr(Path, "read_text", guarded)
    assert module.render() == read_text(ROOT / "generated/action-schemas.json", encoding="utf-8")
