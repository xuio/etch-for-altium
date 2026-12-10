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
