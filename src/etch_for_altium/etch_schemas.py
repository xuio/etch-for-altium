"""Typed JSON Schemas per catalog name: a param schema for every native action, result schemas for a growing read set.

One source per side, no hand-kept second copy:

- params of a native action: ``generated/action-params.json`` (the static reading of the handler source,
  ``scripts/action_params.py``), converted by :func:`param_schema`. A direct MCP tool's params are its ``inputSchema``.
- results: :data:`RESULTS`, generated from recorded replies by ``scripts/generate_reply_schemas.py`` (job receipts and
  ``fixtures/action-schemas/replies``), never hand-written; ``tests/test_reply_schemas.py`` checks provenance and
  rerun identity, ``tests/test_action_schemas.py`` validates the repo recordings through the CLI and the MCP reply.

``scripts/generate_action_schemas.py`` writes ``generated/action-schemas.json`` from both (``--check`` fails on drift);
``etch describe <name> --schema`` and MCP ``etch_describe sections=["schema"]`` serve it. Nothing here talks to Altium.
"""
from __future__ import annotations

import functools
import re
from typing import Any

from etch_for_altium import etch_naming, etch_netquery, etch_resources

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
    if spec.get("suffix"):                             # an EndsWith(.., OrdinalIgnoreCase) check in the reader
        out["pattern"] = _ci(spec["suffix"]) + "$"
    # Nested fields of an object param (or of an array's items) read by a validator: listed and their required ones
    # required, but other keys stay allowed (the plugin does not refuse them).
    if spec.get("properties"):
        out["properties"] = {name: _field(nested) for name, nested in spec["properties"].items()}
        required = [name for name, nested in spec["properties"].items() if nested.get("required") is True]
        if required:
            out["required"] = required
    if spec.get("items"):
        out["items"] = _field(spec["items"])
    if spec.get("required_unless"):
        out["description"] = f"required unless {spec['required_unless']}"
    if spec.get("required_if"):
        out["description"] = "; ".join(filter(None, [out.get("description"), f"required if {spec['required_if']}"]))
    return out


def _ci(word: str) -> str:
    """A case-insensitive regex for ``word`` without inline flags (JSON Schema patterns are ECMA-262)."""
    return "".join(f"[{c.lower()}{c.upper()}]" if c.isalpha() else re.escape(c) for c in word)


#: required_unless guard texts (scripts/action_params.py reads them from the handler source) -> the JSON Schema
#: branch that makes the field optional. Each branch is at least as permissive as the handler: a schema must never
#: refuse a call the plugin accepts.
_UNLESS_FORMS: tuple[tuple[re.Pattern[str], Any], ...] = (
    (re.compile(r"^(\w+)$"), lambda m: {"required": [m[1]]}),
    (re.compile(r'^parameters\.TryGetProperty\("(\w+)", out var \w+\) && \w+\.ValueKind == JsonValueKind\.(Object|Array)$'),
     lambda m: {"required": [m[1]], "properties": {m[1]: {"type": m[2].lower()}}}),
    (re.compile(r'^JsonFields\.String\(parameters, "(\w+)"\) is not null$'),
     lambda m: {"required": [m[1]], "properties": {m[1]: {"type": "string"}}}),
    (re.compile(r"^IsSchLib\(parameters\)$"),         # LibraryMutationActions.IsSchLib: path ends .SchLib, any case
     lambda m: {"required": ["path"], "properties": {"path": {"type": "string", "pattern": _ci(".SchLib") + "$"}}}),
    (re.compile(r"^(\w+) is true$"), lambda m: {"required": [m[1]], "properties": {m[1]: {"const": True}}}),
    (re.compile(r'^(\w+) is ("[^"]+"(?: or "[^"]+")*)$'),   # the handler lowercases the value first (BomActions)
     lambda m: {"required": [m[1]], "properties": {m[1]: {
         "type": "string", "pattern": "^(" + "|".join(_ci(v) for v in re.findall(r'"([^"]+)"', m[2])) + ")$"}}}),
)


def unless_branches(text: str) -> list[dict[str, Any]] | None:
    """The JSON Schema branches of one required_unless text (guards joined by ``||``); None = a guard no form reads."""
    branches = []
    for guard in text.split(" || "):
        found = next(((build, hit) for pattern, build in _UNLESS_FORMS if (hit := pattern.match(guard.strip()))), None)
        if found is None:
            return None
        branches.append(found[0](found[1]))
    return branches


def if_conditions(text: str, names: Any = ()) -> list[dict[str, Any]] | None:
    """The JSON Schema conditions of one required_if text: alternatives joined by ``||``, each a conjunction of
    required_unless forms joined by ``&&``; None = a part no form reads or one naming no field in ``names`` (a C#
    local such as ``readOnly`` is not a param)."""
    conditions = []
    for alternative in text.split(" || "):
        merged: dict[str, Any] = {"required": []}
        for part in (branches := unless_branches(" || ".join(p.strip() for p in alternative.split(" && ")))) or []:
            merged["required"] += [name for name in part.get("required", []) if name not in merged["required"]]
            for name, rule in part.get("properties", {}).items():
                if name in merged.setdefault("properties", {}) and merged["properties"][name] != rule:
                    return None
                merged["properties"][name] = rule
        if branches is None or not set(merged["required"]) <= set(names):
            return None
        conditions.append(merged)
    return conditions


def _canonical_text(text: str, renames: dict[str, str]) -> str:
    """A condition text (``required unless a or b``) with whole-word old param names replaced by canonical ones."""
    return re.sub(r"\b[A-Za-z_][A-Za-z0-9_]*\b", lambda m: renames.get(m.group(0), m.group(0)), text)


def _canonical_names(node: Any, renames: dict[str, str]) -> Any:
    """A condition (or a list of them) with old param names replaced by canonical ones: the field names in
    ``required`` lists and ``properties`` keys are renamed, constraint values stay."""
    if isinstance(node, list):
        return [_canonical_names(item, renames) for item in node]
    if not isinstance(node, dict):
        return node
    return {key: ([renames.get(name, name) for name in value] if key == "required" and isinstance(value, list)
                  else {renames.get(name, name): _canonical_names(sub, renames) for name, sub in value.items()}
                  if key == "properties" and isinstance(value, dict) else _canonical_names(value, renames))
            for key, value in node.items()}


def param_schema(action: str, hint: dict[str, Any], shared: dict[str, str] | None = None) -> dict[str, Any] | None:
    """JSON Schema of one native action's params from its action-params row; None when the row has no params
    (not derivable from the source). ``shared`` = the paging aliases (etch_paging.shared_keys) the MCP/CLI accept."""
    if "params" not in hint:
        return None
    fields = hint["params"]
    # Old param names (etch_naming.param_aliases, the PARAM_RENAMES table) still work but warn PARAM_DEPRECATED:
    # the canonical name takes the old name's place (type, description, required-ness, conditions); the old name
    # follows it as a deprecated, never required alias; giving both is refused (etch_naming.resolve).
    renames = {old: canonical for old, canonical in etch_naming.param_aliases(action).items()
               if old in fields and canonical not in fields}
    properties: dict[str, Any] = {}
    for name, spec in fields.items():
        if name not in renames:
            properties[name] = _field(spec)
            continue
        properties[renames[name]] = _field(spec)
        note = f"old name of {renames[name]} (PARAM_DEPRECATED, removed in the {etch_naming.REMOVAL} release)"
        properties[name] = {**_field(spec), "deprecated": True,
                            "description": "; ".join(filter(None, [_field(spec).get("description"), note]))}
    for alias, native in (shared or {}).items():
        if alias not in properties:
            properties[alias] = {**_TYPES.get((fields.get(native) or {}).get("type"), {}),
                                 "description": f"shared paging name: alias of {native}"}
    schema: dict[str, Any] = {"type": "object", "properties": properties}
    required = [name for name, spec in fields.items() if spec.get("required") is True]
    if required:
        schema["required"] = required
    conditional, unread = [], {}
    for name, spec in fields.items():                  # required_unless -> allOf[anyOf[required name | guard]]
        if spec.get("required_unless") and spec.get("required") is not True:
            branches = unless_branches(spec["required_unless"])
            if branches is None:
                unread[name] = spec["required_unless"]
            else:
                conditional.append({"anyOf": [{"required": [name]}, *branches]})
    unread_if = {}
    for name, spec in fields.items():                  # required_if -> allOf[anyOf[required name | not condition]]
        if spec.get("required_if") and spec.get("required") is not True:
            conditions = if_conditions(spec["required_if"], fields)
            if conditions is None:
                unread_if[name] = spec["required_if"]
            else:
                conditional += [{"anyOf": [{"required": [name]}, {"not": condition}]} for condition in conditions]
    if renames:                                        # conditions name the canonical field; both names refused
        for name, prop in properties.items():
            if "description" in prop and not prop.get("deprecated"):
                prop["description"] = _canonical_text(prop["description"], renames)
        schema.update(_canonical_names({key: schema[key] for key in ("required",) if key in schema}, renames))
        conditional = _canonical_names(conditional, renames)
        conditional += [{"not": {"required": [canonical, old]}} for old, canonical in renames.items()]
        unread = {renames.get(name, name): _canonical_text(text, renames) for name, text in unread.items()}
        unread_if = {renames.get(name, name): _canonical_text(text, renames) for name, text in unread_if.items()}
    if conditional:
        schema["allOf"] = conditional
    if unread:
        schema["x-required-unless"] = unread
    if unread_if:
        schema["x-required-if"] = unread_if
    if hint.get("closed", True):                       # UNKNOWN_FIELD check found in the handler
        schema["additionalProperties"] = False
    return schema


# ---- result schemas (the read set first; phase 2 adds the rest) -------------------------------------------------

#: Read-set names whose reply shape has no recorded public reply yet (no Mac fixture): a VM capture comes first.
NEEDS_CAPTURE = ("bom.inspect", "design.outjob.pull", "design.variant.pull", "design.variant.query", "etch_erc_config",
                 "etch_pull", "pcb.rules.export", "variant.inspect")


def _generated_results() -> dict[str, dict[str, Any]]:
    """name -> result schema GENERATED from recorded replies (scripts/generate_reply_schemas.py writes
    generated/reply-schemas.json; fixtures/action-schemas/returns/<name>.json names the sources). Never hand-written."""
    bundle = etch_resources.read_json("generated/reply-schemas.json")
    return {name: entry["result"] for name, entry in sorted(bundle["results"].items())}


#: name -> result schema (a native action: the job's ``result``; an MCP tool: its reply), generated, see above.
RESULTS: dict[str, dict[str, Any]] = _generated_results()


_ROW_TYPES = {"string": "string", "integer": "integer", "number": "number", "boolean": "boolean"}


def verb_schema(rows: list[dict[str, Any]], aliases: dict[str, str] | None = None,
                one_of: list[list[str]] | None = None) -> dict[str, Any]:
    """A client verb's params (etch_exec {name, params}) from its describe rows (etch_mcp_catalog._param: argparse).
    Closed like verb_argv: unknown keys fail; a long-flag spelling is an alias of its row."""
    properties: dict[str, Any] = {}
    for row in rows:
        item: dict[str, Any] = {"type": _ROW_TYPES[row["type"].removesuffix("[]")]}
        if row.get("choices"):
            item["enum"] = list(row["choices"])
        field = {"type": "array", "items": item} if row["type"].endswith("[]") else dict(item)
        if "default" in row:
            field["default"] = row["default"]
        if row.get("help"):
            field["description"] = row["help"]
        properties[row["name"]] = field
    for alias, dest in sorted((aliases or {}).items()):
        properties[alias] = {**properties[dest], "description": f"alias of {dest}"}
    schema: dict[str, Any] = {"type": "object", "properties": properties,
                              "required": [row["name"] for row in rows if row.get("required")],
                              "additionalProperties": False}
    groups = [{"oneOf": [{"required": [key]} for key in group]} for group in one_of or []]
    if groups:
        schema["allOf"] = groups
    return schema


def build(action_params: dict[str, Any], shared_keys: Any,
          verbs: dict[str, dict[str, Any]] | None = None,
          results: dict[str, dict[str, Any]] | None = None) -> dict[str, Any]:
    """The generated/action-schemas.json document (sorted, deterministic). ``results`` defaults to
    :data:`RESULTS`; the generator passes the ones it builds from the recorded replies in the same run."""
    actions = action_params["actions"]
    results = RESULTS if results is None else results
    params = {name: param_schema(name, actions[name], shared_keys(name)) for name in sorted(actions)}
    return {"schema": SCHEMA, "version": VERSION, "dialect": DIALECT,
            "note": "params generated from generated/action-params.json (handler-source reading); verbs from the "
                    "client argparse definitions (the rows etch_describe lists); results generated from recorded "
                    "replies (etch_schemas.RESULTS). A null param schema = not derivable from the source.",
            "counts": {"params": sum(1 for value in params.values() if value is not None),
                       "params_missing": sorted(name for name, value in params.items() if value is None),
                       "verbs": len(verbs or {}), "results": len(results),
                       "results_need_capture": sorted(set(NEEDS_CAPTURE) - set(results))},
            "params": params, "verbs": {name: (verbs or {})[name] for name in sorted(verbs or {})},
            "results": {name: results[name] for name in sorted(results)}}


@functools.lru_cache(maxsize=1)
def document() -> dict[str, Any]:
    """generated/action-schemas.json (read once per process)."""
    return etch_resources.read_json("generated/action-schemas.json")


def for_name(name: str, document: dict[str, Any], tool_input: dict[str, Any] | None = None) -> dict[str, Any]:
    """The ``schema`` section of one describe reply: params + result (null = not catalogued yet)."""
    params = tool_input if tool_input is not None else document["params"].get(name, document["verbs"].get(name))
    return {"$schema": DIALECT, "params": params, "result": document["results"].get(name)}
