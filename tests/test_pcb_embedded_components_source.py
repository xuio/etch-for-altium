"""Source contracts for pcb.embedded_components.inspect (X03, read-only)."""
from __future__ import annotations

import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
ACTION = (SRC / "Etch.Plugin/PcbEmbeddedComponentActions.cs").read_text()
NAME = "pcb.embedded_components.inspect"


def test_registered_in_catalog_dispatch_and_worker():
    assert f'new("{NAME}", "pcb-construction", "available", false,' in (SRC / "Etch.Plugin/CapabilityCatalog.cs").read_text()
    assert f'"{NAME}" => PcbEmbeddedComponentActions.Inspect(client, parameters),' in (SRC / "Etch.Plugin/ManagedActions.cs").read_text()
    assert 'Include="..\\Etch.Plugin\\PcbEmbeddedComponentActions.cs"' in (SRC / "Etch.Worker/Etch.Worker.csproj").read_text()


def test_read_only_guard_and_params():
    assert 'JsonFields.Only(parameters, "pcb.embedded_components.inspect params", "path")' in ACTION
    assert "ReadOnlyDocumentGuard.Begin(" in ACTION and "guard.Seal(" in ACTION
    assert '"EMBEDDED_COMPONENTS_INSPECT_MUTATED_FILE"' in ACTION


def test_uses_manifest_member_forms():
    assert "PCB.IPCB_SignalLayerHelper.GetState_ComponentPlacement(signalLayer)" in ACTION
    assert "GetState_LayerName()" in ACTION and "GetState_Name()" not in ACTION
    assert '"eRegionKind_Cavity"' in ACTION and "GetState_CavityHeight()" in ACTION
    assert "GetState_IsEmbeddedComponentCavity()" in ACTION


def test_param_example_mcp_docs_changelog_and_codes():
    params = json.loads((ROOT / "fixtures/action-schemas/params.json").read_text())
    assert set(params[NAME]) == {"path"}
    assert f"'{NAME}': _d('read', {{\"path\": \"design-doc\"}})," in (ROOT / "src/etch_for_altium/etch_mcp_capabilities.py").read_text()
    assert f"`{NAME}`" in (ROOT / "docs/MANAGED-API.md").read_text()
    changelog = (ROOT / "CHANGELOG.md").read_text()
    assert f"`{NAME}`" in changelog[: changelog.index("\n## 1.")]
    errors = (ROOT / "src/etch_for_altium/etch_errors.py").read_text()
    for code in ("EMBEDDED_COMPONENTS_INSPECT_MUTATED_FILE", "LAYER_STACK_UNAVAILABLE", "COMPONENT_ITERATOR_UNAVAILABLE"):
        assert f'"{code}"' in errors


def test_designator_is_component_name_with_source_designator_field():
    # X03-DESIGNATOR-DUP: multi-channel parts repeat the source designator (LED1 x6).
    assert "PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text()" in ACTION
    assert "designator = value.Designator, source_designator = value.Source" in ACTION
    assert "owner_source_designator" in ACTION
    assert "AddCavity(board, (PCB.IPCB_Region)child, component.GetState_SourceDesignator()" not in ACTION
