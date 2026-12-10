"""Write generated/action-schemas.json: a JSON Schema of every native action's params and its reply (result)
schemas. ``--check`` fails when it is stale. The params come from the handler source through the same reader
scripts/generate_api_surface.py uses for generated/action-params.json (never from that file, GEN-REGEN-3PASS); the
results come from the recorded replies through the reader scripts/generate_reply_schemas.py uses for
generated/reply-schemas.json (never from that bundle, GEN-ORDER2). So the generators run in any order and one run
of each is final."""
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
from generate_reply_schemas import results as reply_results

ROOT = Path(__file__).resolve().parents[1]
OUTPUT = ROOT / "generated/action-schemas.json"


PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _rows() -> list[dict]:
    try:
        return catalogue_rows(PLUGIN / "CapabilityCatalog.cs")
    except ValueError as error:
        raise SystemExit(f"generate_action_schemas: {error}") from None


def source_params(rows: list[dict] | None = None) -> dict:
    """The action-params document generate_api_surface writes, read from the handler source in this run."""
    return json.loads(params_manifest(PLUGIN, _rows() if rows is None else rows))


def source_results(rows: list[dict] | None = None) -> dict:
    """The results generate_reply_schemas writes to generated/reply-schemas.json, built from the recorded replies
    in this run with that script's reader (never from the bundle, so the two run in either order: GEN-ORDER2)."""
    return reply_results({str(row["action"]) for row in (_rows() if rows is None else rows)})


def render() -> str:
    rows = _rows()
    params = source_params(rows)
    verbs = {name: etch_schemas.verb_schema(*etch_mcp_catalog.verb_schema_rows(name)) for name in etch_mcp_catalog.VERBS}
    document = etch_schemas.build(params, etch_paging.shared_keys, verbs, source_results(rows))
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
