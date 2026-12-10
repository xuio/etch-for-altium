"""Static contract checks for the wire-bond actions (the live proof runs on an instance)."""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
ACTIONS = ("pcb.wirebonds.inspect", "pcb.wirebonds.apply")


def _source() -> str:
    return (PLUGIN / "PcbWirebondActions.cs").read_text(encoding="utf-8")


def test_actions_are_registered_everywhere() -> None:
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    dispatch = (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    from etch_for_altium.etch_mcp_capabilities import ACTIONS as caps  # noqa: PLC0415

    for action, method in zip(ACTIONS, ("Inspect", "Apply")):
        assert f'new("{action}", "pcb' in catalog
        assert f'"{action}" => PcbWirebondActions.{method}(client, parameters)' in dispatch
        assert action in caps
    assert caps["pcb.wirebonds.inspect"]["effect"] == "read"
    assert caps["pcb.wirebonds.apply"]["effect"] == "write-design"
    assert "PcbWirebondActions.cs" in worker


def test_inspect_is_guarded_read_only_and_reads_the_typed_bond() -> None:
    source = _source()
    inspect = source[source.index("internal static object Inspect("):source.index("internal static object Apply(")]
    assert "ReadOnlyDocumentGuard.Begin" in inspect and "guard.Seal(" in inspect
    for member in ("GetPrimitivesAtStart", "GetPrimitivesAtEnd", "GetState_Length3D", "GetState_WirebondTemplate", "ObjectRecords.Pcb("):
        assert member in source
    assert "is RT_PCB.IPCB_Wirebond" in source


def test_apply_creates_through_the_typed_board_route_with_readback() -> None:
    source = _source()
    apply = source[source.index("internal static object Apply("):source.index("static List<JsonObject> Plan(")]
    assert apply.index("GuardHash(") < apply.index("Plan(") < apply.index("Backup(") < apply.index("Write(")
    assert apply.index("SaveReopen(") < apply.index('"WIREBONDS_READBACK_MISMATCH"') < apply.index("PcbTopologyActions.Rollback(")
    assert "dryRun" in apply and '"planned"' in apply
    assert "PCBInterfaces.IPCB_Board2Ex" in source and ".CreateWirebond(" in source
    assert "GetWirebondTemplatesManager()" in source


def test_apply_refuses_without_finger_layer_or_template() -> None:
    source = _source()
    for code in (
        "WIREBONDS_NO_BOND_FINGER",
        "WIREBONDS_DIE_PAD_NOT_FOUND",
        "WIREBONDS_NO_WIREBONDING_LAYER",
        "WIREBONDS_NO_TEMPLATE",
        "WIREBONDS_TEMPLATE_NOT_FOUND",
        "WIREBONDS_NOT_FOUND",
        "WIREBONDS_NOTHING_REQUESTED",
        "PCB_WIREBONDS_ROLLED_BACK",
    ):
        assert f'"{code}"' in source
    assert "mlWirebondingTop" in source and "mlWirebondingBottom" in source
    # The layer and finger checks run in the plan, before the backup and the first write.
    apply = source[source.index("internal static object Apply("):source.index("static List<JsonObject> Plan(")]
    plan = source[source.index("static List<JsonObject> Plan("):]
    assert '"WIREBONDS_NO_WIREBONDING_LAYER"' in plan and '"WIREBONDS_NO_BOND_FINGER"' in plan
    assert apply.index("Plan(") < apply.index("Backup(")


def test_no_dialog_policy_any_window_fails_closed() -> None:
    # No dialog is expected: the action starts no ActionDialogPolicy, so the global monitor fails every modal closed.
    assert "ActionDialogPolicy" not in _source()
    assert "RunProcess" not in _source() and "PlaceWireBond" not in _source()


def test_params_are_closed() -> None:
    source = _source()
    assert 'JsonFields.Only(parameters, InspectAction + " params", "path")' in source
    assert 'JsonFields.Only(parameters, ApplyAction + " params", "path", "expected_sha256", "add", "remove", "dry_run")' in source
    assert 'JsonFields.Only(item, "add[] item", "die_pad", "finger", "template")' in source


def test_templates_avoid_members_the_net8_reference_set_lacks() -> None:
    # Altium 26.10 (the net8 reference set) ships IPCB_WirebondTemplatesIterator with DoNotUse_Next_0 /
    # DoNotUse_WirebondTemplate_1 placeholders and ISafeInterfaceList with DoNotUse_* members only, so the release
    # build cannot enumerate templates: known templates come from existing bonds plus GetTemplateByID.
    src = _source()
    assert "CreateIterator" not in src
    assert "WirebondTemplatesIterator" not in src
    assert "GetTemplates()" not in src
    assert "GetTemplateByID(" in src
    assert "GetState_WirebondTemplate()" in src
    assert '"WIREBONDS_NO_TEMPLATE"' in src
    assert "templates_source" in src
