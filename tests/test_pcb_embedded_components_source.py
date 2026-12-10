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


APPLY = "pcb.embedded_components.apply"
REFUSALS = {
    "EMBEDDED_LAYER_NOT_SIGNAL": 422, "EMBEDDED_LAYER_NOT_INNER": 422, "EMBEDDED_TARGET_PLACEMENT_NONE": 422,
    "CAVITY_HEIGHT_INVALID": 422, "CAVITY_OUTLINE_INVALID": 422, "EMBEDDED_COMPONENT_NOT_FOUND": 404,
    "EMBEDDED_COMPONENT_AMBIGUOUS": 409, "EMBEDDED_LAYER_HAS_COMPONENTS": 409, "EMBEDDED_PLACEMENT_INVALID": 400,
    "EMBEDDED_OPERATIONS_INVALID": 400, "EMBEDDED_FAULT_AFTER_INVALID": 400, "EMBEDDED_APPLY_READBACK_MISMATCH": 500,
}


def test_apply_registered_mutating_in_catalog_and_dispatch():
    assert f'new("{APPLY}", "pcb-construction", "available", true,' in (SRC / "Etch.Plugin/CapabilityCatalog.cs").read_text()
    assert f'"{APPLY}" => PcbEmbeddedComponentActions.Apply(client, parameters),' in (SRC / "Etch.Plugin/ManagedActions.cs").read_text()


def test_apply_params_hash_guard_and_transaction_order():
    assert 'JsonFields.Only(parameters, "pcb.embedded_components.apply params", "path", "if_hash", "operations", "fault_after")' in ACTION
    body = ACTION[ACTION.index("internal static object Apply("):ACTION.index("const string None")]
    order = ["GuardHash(", "Operations(parameters)", "Pending(context.Board, ops)", "Backup(context.Path)", "PreProcess()",
             "PostProcess()", "SaveReopen(client, context)", "Pending(reopened, ops)", "Rollback("]
    positions = [body.index(token) for token in order]
    assert positions == sorted(positions)
    assert 'status = "noop"' in body


def test_apply_refusal_codes_with_status():
    for code, status in REFUSALS.items():
        assert f'new ApiException({status}, "{code}"' in ACTION, code


def test_apply_refusal_codes_registered():
    errors = (ROOT / "src/etch_for_altium/etch_errors.py").read_text()
    codes = (ROOT / "docs/ERROR-CODES.md").read_text()
    for code in [*REFUSALS, "EMBEDDED_APPLY_ROLLED_BACK", "CAVITY_CREATE_FAILED"]:
        assert f'"{code}":' in errors, code
        assert f"| `{code}` |" in codes, code


def test_apply_native_members_from_design():
    for member in ("IPCB_SignalLayerHelper.SetState_ComponentPlacement(", "component.FlipComponent()", "PCBContourFactory(",
                   "IPCB_RegionHelper.SetOutlineContour(", '"eRegionKind_Cavity"', "SetState_CavityHeight(", "AddPCBObject(region)"):
        assert member in ACTION, member
    assert 'fault == "readback"' in ACTION


def test_outline_rule_is_simple_polygon():
    body = ACTION[ACTION.index("internal static string? OutlineProblem("):ACTION.index("static bool Crosses(")]
    for text in ("at least 3 points", "zero area", "crosses itself"):
        assert text in body


def test_embed_flip_uses_planned_placement_of_same_call():
    """A set_component_placement earlier in the same call decides the flip of a later embed_component (X03-EMBED5)."""
    change = ACTION.split("static void Change(", 1)[1].split("\n    }\n", 1)[0]
    assert "Dictionary<string, string> placement" in change
    assert "placement[layer.Name] = op.Placement!;" in change
    assert "SidePlacement(layers, layer, placement)" in change
    assert "SidePlacement(layers, from, placement)" in change
    assert "Change(context, layers, op, placement);" in ACTION
    side = ACTION.split("static string SidePlacement(", 1)[1].split(";", 1)[0]
    assert "placement[layer.Name]" in side and "layer.Placement" not in side


def test_signal_layer_scan_skips_internal_planes_by_id_before_type_tests():
    # Altium answers every `is` test with yes, so the stack iterator's planes are told apart by layer id.
    assert 'static bool IsPlaneLayer(int id) => id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1")' in ACTION
    guarded = 'if (!IsPlaneLayer((int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer)) && layer is PCB.IPCB_SignalLayer signalLayer'
    assert ACTION.count(guarded) == 2
    assert ACTION.count("is PCB.IPCB_SignalLayer") == 2


def test_apply_fault_after_is_a_test_only_param():
    assert '"fault_after": "test-only"' in (ROOT / "src/etch_for_altium/etch_mcp_capabilities.py").read_text()
    assert APPLY in json.loads((ROOT / "fixtures/action-schemas/params.json").read_text())


def test_inspect_reports_flipped_from_native_getter():
    # X03-EMBED9: body-down embedding flips the part; report the native state, no file parsing.
    # X03-EMBED10: AD26 resets FlippedOnLayer after save/reopen (par8 C1 on BodyDown read false),
    # while FlipComponent's mirrored designator text survives; flipped reads both natively.
    assert ("Flipped: component.GetState_FlippedOnLayer() || "
            "(PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Mirror() ?? false)") in ACTION
    assert "flipped = value.Flipped" in ACTION
    assert 'version = "1.2.0"' in ACTION
    doc = (ROOT / "docs/MANAGED-API.md").read_text()
    assert "`flipped` (native FlippedOnLayer or mirrored designator text" in doc
    assert "semantic, not byte-exact" in doc
