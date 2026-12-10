"""schematic.apply harness-connector TYPE label placement (HARNESS-TYPE-LOC1).

The connector's type label (eHarnessConnectorType, the harness type text) used to keep the factory
origin (0,0) because the writer set only its text. The writer now places it through the label's own
native interface (SCHInterfaces.IHarnessConnectorType: SetState_Location + SetState_Autoposition):
an explicit IR `type_label_at_internal` wins; an update keeps the placed label's offset from the
connector (and the connector location when the update names none); otherwise the label sits above the
connector's top-left corner with native autoposition on. The Altium-free rule lives in
HarnessTypeLabelPlan.cs and runs in PluginCoreTests."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
ACTIONS = (PLUGIN / "SchematicActions.cs").read_text(encoding="utf-8")
PLAN = PLUGIN / "HarnessTypeLabelPlan.cs"


def _between(text: str, start: str, end: str) -> str:
    i = text.index(start)
    return text[i:text.index(end, i + len(start))]


def test_plan_core_is_altium_free_and_linked():
    plan = PLAN.read_text(encoding="utf-8")
    assert "SCH." not in plan and "SCHInterfaces" not in plan and "rt_basic" not in plan
    for project in ("src/Etch.Worker/Etch.Worker.csproj", "tools/PluginCoreTests/PluginCoreTests.csproj"):
        assert "HarnessTypeLabelPlan.cs" in (ROOT / "native/managed-plugin" / project).read_text(encoding="utf-8"), project


def test_property_fields_accept_explicit_type_label_location():
    fields = re.search(r'"harness-connector" => \[([^\]]*)\]', ACTIONS)
    assert fields and '"type_label_at_internal"' in fields.group(1)
    validate = _between(ACTIONS, 'case "harness-connector":\n                RequiredString(properties, "name");', "break;")
    assert 'Point(properties, "type_label_at_internal")' in validate


def test_create_places_label_through_native_interface_after_finalize():
    place = _between(ACTIONS, "private static void PlaceHarnessTypeLabel(", "\n    }\n")
    assert "GetState_HarnessConnectorType()" in place
    assert "SetState_Location(" in place and "SetState_Autoposition(" in place
    assert "HarnessTypeLabelPlan.Resolve(" in place
    finalize = _between(ACTIONS, "FinalizeHarness((SCH.ISch_HarnessConnector)primitive, operation.Properties);", "if (operation.Kind == \"port\")")
    assert "PlaceHarnessTypeLabel(" in finalize


def test_update_keeps_label_offset_and_connector_location():
    update = _between(ACTIONS, 'if (operation.Action == "update" && operation.Kind == "harness-connector")', "schematic.UnRegisterSchObjectFromContainer(existing);")
    assert "GetState_HarnessConnectorType()" in update and "GetState_Autoposition()" in update
    assert "HarnessTypeLabelPlan.Kept" in update
    assert "HarnessTypeLabelPlan.WithLocation(" in update   # an update without at_internal keeps the placed connector


def test_update_does_not_duplicate_entries():
    # Update replaces the connector (unregister old, factory new); entries are added once, on the new owner.
    harness_case = _between(ACTIONS, 'case "harness-connector":\n                var harness', "break;")
    assert harness_case.count("AddSchObject(entry)") == 1
    assert "HARNESS_ENTRY_OWNERSHIP_MISMATCH" in ACTIONS


def test_readback_and_compare_report_type_label():
    detail = _between(ACTIONS, "private static object HarnessDetail(", "\n    }\n")
    assert "type_label" in detail and "GetState_Autoposition()" in detail
    compare = _between(ACTIONS, 'case "harness-connector":\n                // AD26 normalizes', "break;")
    assert '"type_label_at_internal"' in compare
