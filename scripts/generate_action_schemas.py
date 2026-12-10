"""Write generated/action-schemas.json: a JSON Schema of every native action's params (from
generated/action-params.json) and the result schemas of etch_schemas.RESULTS. ``--check`` fails when it is stale.
Run after scripts/generate_api_surface.py (it reads that script's action-params.json)."""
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

ROOT = Path(__file__).resolve().parents[1]
OUTPUT = ROOT / "generated/action-schemas.json"


def render() -> str:
    params = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))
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
