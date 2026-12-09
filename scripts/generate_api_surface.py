#!/usr/bin/env python3
from __future__ import annotations

"""Generate the portable action manifest, OpenAPI contract, param hints and typed stubs (generated/etch_api)."""

import argparse
import json
import re
import sys
from pathlib import Path

try:
    from action_params import params_manifest
except ImportError:  # loaded by path from the tests
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    from action_params import params_manifest


PATTERN = re.compile(
    r'new\("(?P<action>[^"]+)",\s*"(?P<family>[^"]+)",\s*'
    r'"(?P<maturity>[^"]+)",\s*(?P<mutating>true|false),\s*"(?P<description>[^"]*)"\),')


#: Where a catalogue row starts; every such row must match PATTERN, or the generator fails naming it.
ROW_START = re.compile(r'^[ \t]*new\("', re.MULTILINE)


class CatalogueRowError(ValueError):
    """A catalogue row the generator cannot parse (it would otherwise be left out of every artifact)."""


CAPABILITIES = Path(__file__).resolve().parents[1] / "src/etch_for_altium/etch_mcp_capabilities.py"


def capabilities() -> dict[str, dict[str, object]]:
    """The hand-kept per-action capability declarations (effect, param roles, restricted step)."""
    import importlib.util
    spec = importlib.util.spec_from_file_location("etch_mcp_capabilities", CAPABILITIES)
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module.ACTIONS


def actions(source: Path) -> list[dict[str, object]]:
    declared = capabilities()
    result: list[dict[str, object]] = []
    text = source.read_text(encoding="utf-8")
    matches, unparsed = [], []
    for start in ROW_START.finditer(text):
        match = PATTERN.match(text, text.index("new(", start.start()))
        if match is None:
            line = text.count("\n", 0, start.start()) + 1
            unparsed.append(f"{source.name}:{line}: {text[start.start():].splitlines()[0].strip()}")
        else:
            matches.append(match)
    if unparsed:
        raise CatalogueRowError(
            f"{len(unparsed)} catalogue row(s) do not parse as new(\"action\", \"family\", \"maturity\", true|false, "
            "\"description\"), (one line; no double quote inside the description):\n  " + "\n  ".join(unparsed))
    for match in matches:
        row = match.groupdict()
        row = {**row, "mutating": row["mutating"] == "true"}
        cap = declared.get(str(row["action"]))
        if cap is None:      # fail closed: an action without a capability declaration never reaches the catalogue
            raise ValueError(f"{row['action']} has no capability declaration in {CAPABILITIES.name}: add it to "
                             "ACTIONS there (an effect from EFFECTS and one role from ROLES per param), then re-run "
                             "scripts/generate_api_surface.py")
        result.append({**row, **cap})
    if not result:
        raise ValueError(f"no managed actions found in {source}")
    return sorted(result, key=lambda row: str(row["action"]))


def manifest(rows: list[dict[str, object]]) -> str:
    return json.dumps({"schema": "org.etch.altium.actions", "version": "1.0.0",
                       "actions": rows}, indent=2, sort_keys=True) + "\n"


def openapi(rows: list[dict[str, object]]) -> str:
    names = [row["action"] for row in rows]
    document = {
        "openapi": "3.1.0",
        "info": {"title": "Altium Automation API", "version": "1.0.0"},
        "paths": {
            "/v1/health": {"get": {"operationId": "health", "responses": {"200": {"description": "Health"}}}},
            "/v1/activity": {"get": {"operationId": "activity", "responses": {"200": {"description": "Native activity"}}}},
            "/v1/capabilities": {"get": {"operationId": "capabilities", "responses": {"200": {"description": "Capabilities"}}}},
            "/v1/jobs": {"post": {"operationId": "submitJob", "requestBody": {"required": True,
                "content": {"application/json": {"schema": {"$ref": "#/components/schemas/JobRequest"}}}},
                "responses": {"202": {"description": "Queued job"}}}},
            "/v1/jobs/{job_id}": {"get": {"operationId": "getJob", "parameters": [{"name": "job_id", "in": "path", "required": True, "schema": {"type": "string"}}],
                "responses": {"200": {"description": "Job state", "content": {"application/json": {"schema": {"$ref": "#/components/schemas/Job"}}}}}}},
        },
        "components": {"schemas": {"JobRequest": {"type": "object", "additionalProperties": False,
            "required": ["action", "params"], "properties": {"action": {"type": "string", "enum": names},
            "params": {"type": "object", "additionalProperties": True}}},
            "Job": {"type": "object", "additionalProperties": True, "required": ["id", "action", "status"], "properties": {
                "id": {"type": "string"}, "action": {"type": "string"},
                "status": {"type": "string", "enum": ["queued", "running", "succeeded", "failed", "canceled", "interrupted"]},
                "progress": {"$ref": "#/components/schemas/JobProgress"}}},
            "JobProgress": {"type": ["object", "null"], "additionalProperties": False,
                "description": "Present while the job is queued or running; null once it has finished. Updated at most ~4 times per second.",
                "required": ["label", "done", "total", "rate", "eta_s", "elapsed_s", "stalled", "queue_ahead"],
                "properties": {
                    "label": {"type": "string", "description": "What the job is doing now; 'queued (n ahead)' while queued"},
                    "done": {"type": ["number", "null"], "description": "Items done; null for a step without a count"},
                    "total": {"type": ["number", "null"], "description": "Items in the step; null when unknown"},
                    "rate": {"type": ["number", "null"], "description": "Smoothed items per second"},
                    "eta_s": {"type": ["number", "null"], "description": "Seconds left; null until >= 3 samples over >= 2 s, with an unknown total, or while stalled"},
                    "elapsed_s": {"type": "number", "description": "Seconds since the job started"},
                    "stalled": {"type": "boolean", "description": "The count has not moved for much longer than the rate predicts"},
                    "queue_ahead": {"type": ["integer", "null"], "description": "Queued jobs that run before this one"}}}}},
    }
    return json.dumps(document, indent=2, sort_keys=True) + "\n"


def action_aliases(rows: list[dict], params: dict[str, dict], root: Path) -> str:
    """generated/action-aliases.json: the naming canon (src/etch_for_altium/etch_naming.py) applied to the catalogue."""
    import sys
    sys.path.insert(0, str(root / "src"))
    from etch_for_altium import etch_mcp_catalog, etch_naming
    table = etch_naming.build_table([row["action"] for row in rows], params, set(etch_mcp_catalog.LEGACY_ACTIONS))
    problems = etch_naming.check_table(table)
    if problems:
        raise SystemExit("naming canon:\n  " + "\n  ".join(problems))
    return json.dumps(table, indent=2, sort_keys=True) + "\n"


def stub_files(actions_text: str, params_text: str) -> dict[str, str]:
    """generated/etch_api/*.pyi (typed stubs, preview) from the manifest and param hints written in this run."""
    src = Path(__file__).resolve().parents[1] / "src"
    if str(src) not in sys.path:
        sys.path.insert(0, str(src))
    from etch_for_altium import etch_stubs
    return etch_stubs.render(json.loads(actions_text)["actions"], json.loads(params_text)["actions"],
                             etch_stubs.legacy_names())


def main() -> None:
    root = Path(__file__).resolve().parents[1]
    parser = argparse.ArgumentParser()
    parser.add_argument("--check", action="store_true")
    args = parser.parse_args()
    try:
        rows = actions(root / "native/managed-plugin/src/Etch.Plugin/CapabilityCatalog.cs")
    except ValueError as error:
        raise SystemExit(f"generate_api_surface: {error}") from None
    outputs = {
        root / "generated/actions.json": manifest(rows),
        root / "generated/openapi.json": openapi(rows),
        root / "generated/action-params.json": params_manifest(
            root / "native/managed-plugin/src/Etch.Plugin", rows),
    }
    outputs[root / "generated/action-aliases.json"] = action_aliases(
        rows, json.loads(outputs[root / "generated/action-params.json"])["actions"], root)
    stubs_dir = root / "generated/etch_api"
    stubs = stub_files(outputs[root / "generated/actions.json"], outputs[root / "generated/action-params.json"])
    outputs.update({stubs_dir / name: text for name, text in stubs.items()})
    extra = sorted(path for path in stubs_dir.glob("*.pyi") if path.name not in stubs) if stubs_dir.is_dir() else []
    if extra and args.check:
        raise SystemExit(f"generated API artifact is stale: {extra[0]} (no such family)")
    for path in extra:
        path.unlink()
    for path, content in outputs.items():
        if args.check:
            if not path.exists() or path.read_text(encoding="utf-8") != content:
                raise SystemExit(f"generated API artifact is stale: {path}")
        else:
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(content, encoding="utf-8")


if __name__ == "__main__":
    main()
