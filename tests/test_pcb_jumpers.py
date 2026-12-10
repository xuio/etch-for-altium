from pathlib import Path

from etch_for_altium.etch_errors import CODES
from etch_for_altium.etch_mcp_capabilities import ACTIONS

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "PcbJumperActions.cs").read_text()


def test_registered_in_catalogue_dispatch_worker_and_mcp():
    assert 'new("pcb.jumpers.inspect", "pcb-state", "available", false,' in (PLUGIN / "CapabilityCatalog.cs").read_text()
    assert '"pcb.jumpers.inspect" => PcbJumperActions.Inspect(client, parameters),' in (PLUGIN / "ManagedActions.cs").read_text()
    assert "PcbJumperActions.cs" in (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text()
    assert ACTIONS["pcb.jumpers.inspect"]["effect"] == "read"
    assert set(ACTIONS["pcb.jumpers.inspect"]["params"]) == {"path", "artifact_path"}


def test_read_only_guard_and_code_registered():
    assert 'ReadOnlyDocumentGuard.Begin(document, path, "pcb.jumpers.inspect"' in SOURCE
    assert "guard.Seal(" in SOURCE
    assert "PCB_JUMPERS_INSPECT_MUTATED_FILE" in CODES
    assert "`PCB_JUMPERS_INSPECT_MUTATED_FILE`" in (ROOT / "docs/MANAGED-API.md").read_text()


def test_native_jumper_surfaces_and_no_writes():
    for member in ("ComponentKinds.Token(component)", "GetState_JumperID()", "GetState_JumpersVisible()", ".GetSubnets()"):
        assert member in SOURCE
    for forbidden in ("SetState_JumperID", "SetState_JumpersVisible", "SubnetIndices_Set", "RunSubnetConnector", "SetModified"):
        assert forbidden not in SOURCE
    assert "subnet_jumpers" in SOURCE


def test_grouping_reports_bridged_nets():
    # Group(): one row per (designator, jumper_id); distinct ordinal-sorted nets; bridges when > 1 net.
    assert ".GroupBy(pad => (pad.Designator, pad.JumperId))" in SOURCE
    assert "bridges_nets = nets.Length > 1" in SOURCE
    assert "jumperPads.AddRange(pads.Where(pad => pad.JumperId != 0));" in SOURCE


APPLY = (PLUGIN / "PcbJumperApplyActions.cs").read_text()
APPLY_CODES = (
    "PCB_JUMPERS_APPLY_STALE", "PCB_JUMPERS_COMPONENT_NOT_FOUND", "PCB_JUMPERS_PAD_NOT_FOUND",
    "PCB_JUMPERS_SET_KIND_INVALID", "PCB_JUMPERS_SET_KIND_PADS_MISMATCH", "PCB_JUMPERS_ASSIGNMENTS_INVALID",
    "PCB_JUMPERS_FAULT_INVALID", "PCB_JUMPERS_READBACK_MISMATCH", "PCB_JUMPERS_APPLY_ROLLED_BACK",
)


def test_apply_registered_as_write_design():
    assert 'new("pcb.jumpers.apply", "pcb-state", "available", true,' in (PLUGIN / "CapabilityCatalog.cs").read_text()
    assert '"pcb.jumpers.apply" => PcbJumperApplyActions.Apply(client, parameters),' in (PLUGIN / "ManagedActions.cs").read_text()
    assert "PcbJumperApplyActions.cs" in (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text()
    assert ACTIONS["pcb.jumpers.apply"]["effect"] == "write-design"
    assert set(ACTIONS["pcb.jumpers.apply"]["params"]) == {
        "path", "designator", "assignments", "set_kind", "if_hash", "out_dir", "fault_after"}


def test_apply_codes_registered_and_documented():
    api = (ROOT / "docs/MANAGED-API.md").read_text()
    for code in APPLY_CODES:
        assert code in APPLY or code == "PCB_JUMPERS_APPLY_ROLLED_BACK" and "RolledBackCode" in APPLY
        assert code in CODES
        assert f"`{code}`" in api
    from etch_for_altium.etch_errors import STALE_KEYS
    assert STALE_KEYS["PCB_JUMPERS_APPLY_STALE"] == "if_hash"


def test_apply_native_write_sequence_and_rollback():
    order = ["context.Server.PreProcess();", "((PCB.IPCB_Primitive)pad).BeginModify();",
             "pad.SetState_JumperID(item.JumperId);", "((PCB.IPCB_Primitive)pad).EndModify();", "context.Server.PostProcess();", "PcbTopologyActions.SaveReopen(client, context);",
             "PCB_JUMPERS_READBACK_MISMATCH", "PcbTopologyActions.Rollback(client, context.Path, backup, error, RolledBackCode);"]
    positions = [APPLY.index(token) for token in order]
    assert positions == sorted(positions)
    assert 'ComponentKinds.Apply(component, "jumper")' in APPLY
    assert "byte_exact = restored == hashBefore" in APPLY
    kinds = (PLUGIN / "ComponentKinds.cs").read_text()
    assert "((RT_PCB.IPCB_Component)(object)component).SetState_ComponentKind(Value(token));" in kinds
