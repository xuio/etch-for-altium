"""schematic.unions.inspect (gap S14): read-only union census over a SchDoc.

The public ISch object API has no union surface (no UnionIndex getter/setter, no union manager);
the record field UnionIndex is read through ISch_BasicContainer.ExportToParameters. Create/break
stays a recorded gap: no write action may exist until a public route does.
"""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = PLUGIN / "SchematicUnionActions.cs"


def _text(path: Path) -> str:
    return path.read_text(encoding="utf-8")


def test_catalogue_declares_read_only_inspect():
    catalogue = _text(PLUGIN / "CapabilityCatalog.cs")
    row = re.search(r'new\("schematic\.unions\.inspect", "schematic", "available", (true|false),', catalogue)
    assert row and row.group(1) == "false"


def test_no_write_action_without_public_route():
    catalogue = _text(PLUGIN / "CapabilityCatalog.cs")
    assert not re.search(r'"schematic\.unions\.(create|break|plan|apply)"', catalogue)


def test_dispatch_and_worker_compile():
    assert '"schematic.unions.inspect" => SchematicUnionActions.Inspect(client, parameters)' in _text(PLUGIN / "ManagedActions.cs")
    worker = _text(ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj")
    assert 'Include="..\\Etch.Plugin\\SchematicUnionActions.cs"' in worker


def test_source_uses_public_read_route_only():
    source = _text(SOURCE)
    assert "ExportToParameters()" in source
    assert "ReadOnlyDocumentGuard.Begin(" in source
    assert "READ_ONLY_INSPECTION_MUTATED_FILE" in source
    for forbidden in ("SetState_UnionIndex", "Edp.", "IUnionManager", "OptionalRe(", "RunProcess", "SetState_"):
        assert forbidden not in source, forbidden


def test_params_schema_example_and_mcp_kind():
    params = json.loads(_text(ROOT / "fixtures/action-schemas/params.json"))
    flat = json.dumps(params)
    assert '"schematic.unions.inspect"' in flat
    capabilities = _text(ROOT / "src/etch_for_altium/etch_mcp_capabilities.py")
    assert re.search(r"'schematic\.unions\.inspect': _d\('read',", capabilities)


def test_documented_with_gap():
    api = _text(ROOT / "docs/MANAGED-API.md")
    assert "schematic.unions.inspect" in api
    assert "no public schematic union write route" in api
    assert "schematic.unions.inspect" in _text(ROOT / "CHANGELOG.md")
