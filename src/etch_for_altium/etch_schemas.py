"""Typed JSON Schemas per catalog name: a param schema for every native action, result schemas for a growing read set.

One source per side, no hand-kept second copy:

- params of a native action: ``generated/action-params.json`` (the static reading of the handler source,
  ``scripts/action_params.py``), converted by :func:`param_schema`. A direct MCP tool's params are its ``inputSchema``.
- results: :data:`RESULTS` below, written against the real compact reply (the OUTCAP shapes: ``paging`` with
  limit/page/truncated, columnar ``{columns, rows}`` tables). ``tests/test_action_schemas.py`` validates one recorded
  example per schema (``fixtures/action-schemas/``) through the CLI and the MCP reply.

``scripts/generate_action_schemas.py`` writes ``generated/action-schemas.json`` from both (``--check`` fails on drift);
``etch describe <name> --schema`` and MCP ``etch_describe sections=["schema"]`` serve it. Nothing here talks to Altium.
"""
from __future__ import annotations

import functools
from typing import Any

from etch_for_altium import etch_netquery, etch_resources

SCHEMA = "org.etch.action-schemas"
VERSION = "1.0.0"
DIALECT = "https://json-schema.org/draft/2020-12/schema"

#: action-params type -> JSON Schema fragment (``None`` = the reader could not tell: any JSON value).
_TYPES: dict[str | None, dict[str, Any]] = {
    "string": {"type": "string"}, "integer": {"type": "integer"}, "number": {"type": "number"},
    "boolean": {"type": "boolean"}, "object": {"type": "object"}, "array": {"type": "array"},
    "string[]": {"type": "array", "items": {"type": "string"}}, None: {},
}


def _field(spec: dict[str, Any]) -> dict[str, Any]:
    out = dict(_TYPES.get(spec.get("type"), {}))
    if "enum" in spec:
        out["enum"] = list(spec["enum"])
    if "default" in spec:
        out["default"] = spec["default"]
    if spec.get("required_unless"):
        out["description"] = f"required unless {spec['required_unless']}"
    return out


def param_schema(action: str, hint: dict[str, Any], shared: dict[str, str] | None = None) -> dict[str, Any] | None:
    """JSON Schema of one native action's params from its action-params row; None when the row has no params
    (not derivable from the source). ``shared`` = the paging aliases (etch_paging.shared_keys) the MCP/CLI accept."""
    if "params" not in hint:
        return None
    fields = hint["params"]
    properties = {name: _field(spec) for name, spec in fields.items()}
    for alias, native in (shared or {}).items():
        if alias not in properties:
            properties[alias] = {**_TYPES.get((fields.get(native) or {}).get("type"), {}),
                                 "description": f"shared paging name: alias of {native}"}
    schema: dict[str, Any] = {"type": "object", "properties": properties}
    required = [name for name, spec in fields.items() if spec.get("required") is True]
    if required:
        schema["required"] = required
    if hint.get("closed", True):                       # UNKNOWN_FIELD check found in the handler
        schema["additionalProperties"] = False
    return schema


# ---- result schemas (the read set first; phase 2 adds the rest) -------------------------------------------------

_STR = {"type": "string"}
_INT = {"type": "integer", "minimum": 0}
_BOOL = {"type": "boolean"}
_STRS = {"type": "array", "items": _STR}
_WARNINGS = {"type": "array"}
_EXIT = {"type": "integer", "description": "MCP replies only (the CLI reports it as the process exit code)"}

#: The shared ``paging`` object every paged read carries (etch_paging.annotate).
PAGING = {"type": "object", "required": ["page", "truncated", "next_page"],
          "properties": {"limit": {"type": "integer"}, "page": _INT, "truncated": _BOOL,
                         "next_page": {"type": ["integer", "null"]}, "hint": _STR,
                         "aliases": {"type": "object", "additionalProperties": _STR}}}

#: A compact multi-row list: columnar {columns, rows} (two rows or more), else the row objects (etch_paging.columnar).
ROWS = {"oneOf": [
    {"type": "object", "required": ["columns", "rows"], "additionalProperties": False,
     "properties": {"columns": _STRS, "rows": {"type": "array", "items": {"type": "array"}}}},
    {"type": "array", "items": {"type": "object"}}]}


def _object(required: list[str], properties: dict[str, Any]) -> dict[str, Any]:
    """An open object (replies may grow keys; a new key is not a break)."""
    return {"type": "object", "required": required, "properties": properties}


def _native_query(expression: str) -> dict[str, Any]:
    return _object(["matches"], {
        "expression": {"type": "string", "description": expression},
        "matches": ROWS, "truncated": _BOOL, "paging": PAGING,
        "columns_omitted": {"type": "object", "additionalProperties": _STR}})


_NET_QUERY = _object(["schema", "version", "source", "where", "count", "returned", "rows"], {
    "schema": {"const": etch_netquery.SCHEMA}, "version": _STR,
    "source": {"enum": list(etch_netquery.SOURCES)},
    "where": _STRS, "variant": _STR, "group_by": _STR, "count": _INT, "returned": _INT,
    "rows": {"type": "array", "items": {"type": "object"}},
    "truncated": _BOOL, "hint": _STR, "notes": _STRS, "warnings": _WARNINGS, "exit_code": _EXIT})

_SUMMARY = _object(["schema", "version", "project", "sheets", "counts", "part_kinds", "power_rails", "net_classes",
                    "component_classes", "diff_pairs", "variants", "pin_types_reported", "compile"], {
    "schema": {"const": etch_netquery.SUMMARY_SCHEMA}, "version": _STR, "project": {"type": ["string", "null"]},
    "export_version": {"type": ["string", "null"]}, "content_sha256": {"type": ["string", "null"]},
    "sheets": {"type": "array", "items": _object(["name", "parents", "children", "part_count", "net_count"], {
        "name": _STR, "parents": _STRS, "children": _STRS, "part_count": _INT, "net_count": _INT})},
    "hierarchy_reported": _BOOL,
    "counts": _object(["components", "fitted", "nets", "pins", "single_pin_nets", "cross_sheet_nets",
                       "multi_driver_nets"], {key: _INT for key in (
                           "components", "fitted", "nets", "pins", "single_pin_nets", "cross_sheet_nets",
                           "multi_driver_nets")}),
    "part_kinds": {"type": "object", "additionalProperties": _object(["count", "reasons"], {
        "count": _INT, "reasons": {"type": "object", "additionalProperties": _INT}})},
    "power_rails": _STRS, "net_classes": _STRS, "component_classes": _STRS, "diff_pairs": _STRS, "variants": _STRS,
    "parameter_names": {"type": "object", "additionalProperties": _INT}, "project_parameters": _STRS,
    "pin_types_reported": _BOOL,
    "compile": _object(["stale"], {"compiled": _BOOL, "needs_compile": _BOOL, "violation_count": _INT,
                                   "stale": {"type": ["boolean", "null"]}, "partial_export": {"type": "array"}}),
    "erc": {"type": "object"}, "warnings": _WARNINGS, "exit_code": _EXIT})

#: name -> result schema of the compact reply (MCP text payload / CLI --json; a native action: the job's ``result``).
RESULTS: dict[str, dict[str, Any]] = {
    "etch_ask": _NET_QUERY,
    "etch_summary": _SUMMARY,
    "pcb.query": _native_query("the PCB query expression that was run"),
    "sch.query": _native_query("the schematic query expression that was run"),
}


def build(action_params: dict[str, Any], shared_keys: Any) -> dict[str, Any]:
    """The generated/action-schemas.json document (sorted, deterministic)."""
    actions = action_params["actions"]
    params = {name: param_schema(name, actions[name], shared_keys(name)) for name in sorted(actions)}
    return {"schema": SCHEMA, "version": VERSION, "dialect": DIALECT,
            "note": "params generated from generated/action-params.json (handler-source reading); results from "
                    "etch_schemas.RESULTS (compact reply). A null param schema = not derivable from the source.",
            "counts": {"params": sum(1 for value in params.values() if value is not None),
                       "params_missing": sorted(name for name, value in params.items() if value is None),
                       "results": len(RESULTS)},
            "params": params, "results": {name: RESULTS[name] for name in sorted(RESULTS)}}


@functools.lru_cache(maxsize=1)
def document() -> dict[str, Any]:
    """generated/action-schemas.json (read once per process)."""
    return etch_resources.read_json("generated/action-schemas.json")


def for_name(name: str, document: dict[str, Any], tool_input: dict[str, Any] | None = None) -> dict[str, Any]:
    """The ``schema`` section of one describe reply: params + result (null = not catalogued yet)."""
    params = tool_input if tool_input is not None else document["params"].get(name)
    return {"$schema": DIALECT, "params": params, "result": document["results"].get(name)}
