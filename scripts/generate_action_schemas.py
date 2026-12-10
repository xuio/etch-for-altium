"""Write generated/action-schemas.json: a JSON Schema of every native action's params and the result schemas
of etch_schemas.RESULTS. ``--check`` fails when it is stale. The params come from the handler source through the
same reader scripts/generate_api_surface.py uses for generated/action-params.json (never from that file), so the
two scripts can run in either order and one run is final (GEN-REGEN-3PASS)."""
from __future__ import annotations

import argparse
import sys
import json
from pathlib import Path

from etch_for_altium import etch_mcp_catalog, etch_paging, etch_schemas
try:
    from generated_io import write_if_changed
except ImportError:  # loaded by path from the tests
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    from generated_io import write_if_changed
from action_params import params_manifest
from generate_api_surface import actions as catalogue_rows

ROOT = Path(__file__).resolve().parents[1]
OUTPUT = ROOT / "generated/action-schemas.json"


def source_params() -> dict:
    """The action-params document generate_api_surface writes, read from the handler source in this run."""
    plugin = ROOT / "native/managed-plugin/src/Etch.Plugin"
    try:
        rows = catalogue_rows(plugin / "CapabilityCatalog.cs")
    except ValueError as error:
        raise SystemExit(f"generate_action_schemas: {error}") from None
    return json.loads(params_manifest(plugin, rows))


def render() -> str:
    params = source_params()
    verbs = {name: etch_schemas.verb_schema(*etch_mcp_catalog.verb_schema_rows(name)) for name in etch_mcp_catalog.VERBS}
    document = etch_schemas.build(params, etch_paging.shared_keys, verbs)
    compact = {"separators": (",", ":"), "ensure_ascii": False}
    lines = ["{"]
    for index, (key, value) in enumerate(document.items()):
        tail = "," if index < len(document) - 1 else ""
        if key in ("params", "verbs", "results"):    # one line per name: small diffs, greppable
            rows = [f" {json.dumps(name)}:{json.dumps(schema, **compact)}" for name, schema in value.items()]
            lines.append(f' {json.dumps(key)}: {{\n' + ",\n".join(rows) + f"\n }}{tail}")
        else:
            lines.append(f" {json.dumps(key)}: {json.dumps(value, **compact)}{tail}")
    return "\n".join(lines) + "\n}\n"


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="fail when generated/action-schemas.json is stale")
    args = parser.parse_args()
    content = render()
    if args.check:
        if not OUTPUT.exists() or OUTPUT.read_text(encoding="utf-8") != content:
            raise SystemExit(f"generated action schemas are stale: run scripts/generate_action_schemas.py ({OUTPUT})")
        return
    write_if_changed(OUTPUT, content)


if __name__ == "__main__":
    main()
