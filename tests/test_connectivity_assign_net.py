"""pcb.connectivity.apply assign-primitive-net: the net must persist through save/close/reopen.

AD26 writes a primitive's net from the nets' member lists. SetState_Net alone on a pad that had no net left it outside
every net, so the save dropped the net and the readback failed (CONNECTIVITY_READBACK_MISMATCH). The apply adds the
primitive to the net's member list and re-analyses the old and new nets before the save, so a fresh open does not
set the modified flag."""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _section(text: str, start: str, end: str) -> str:
    begin = text.index(start)
    return text[begin:text.index(end, begin)]


def test_assign_makes_the_primitive_a_net_member():
    source = (PLUGIN / "ConnectivityActions.cs").read_text(encoding="utf-8")
    body = _section(source, 'if (kind == "assign-primitive-net")', 'if (kind is "upsert-net-class"')
    order = [body.index(step) for step in (
        "touchedNets.Add(previous);",
        "touchedNets.Add(net.GetState_Name());",
        "Reassign(board, primitive, net, renetted);",
    )]
    assert order == sorted(order)
    helper = _section(source, "internal static PCB.IPCB_Primitive Reassign(", "private static object? Effect(")
    order = [helper.index(step) for step in (
        "NetEditRulesCore.RecreateForNet(",
        "Replica(primitive) is { } copy",
        "copy.SetState_Net(net);",
        "board.RemovePCBObject(primitive);",
        "board.AddPCBObject(copy);",
        "primitive.BeginModify();",
        "primitive.SetState_Net(net);",
        "primitive.EndModify();",
        "NetEditRulesCore.AddToNetMembers(",
        "IsNetMember(net, primitive)",
        "((PCB.IPCB_Group)net).AddPCBObject(primitive);",
    )]
    assert order == sorted(order)
    member = _section(source, "private static bool IsNetMember(", "internal static string? NetName(")
    assert "GroupIterator_Create(group)" in member and "GroupIterator_Destroy(group, ref owned)" in member
    assert "value.Internal_GetState_ObjectID() == kind && value.GetState_UniqueId() == id" in member


def test_touched_nets_are_reanalysed_before_the_save():
    source = (PLUGIN / "ConnectivityActions.cs").read_text(encoding="utf-8")
    body = _section(source, "internal static object Apply(", "private static object[] Classes(")
    analyse = body.index("reanalyzedNets = PcbConnectionLines.ValidateNetsForSave(board, touchedNets, reanalyzeGeometry);")
    post = body.index("server.PostProcess();", analyse)
    save = body.index('document.DoSafeFileSave("");', post)
    assert analyse < post < save
    assert "reanalyzed_nets = reanalyzedNets," in body[save:]
    # A rename later in the same job keeps the touched net findable under its new name.
    rename = _section(source, 'if (kind == "rename-net")', 'if (kind == "assign-primitive-net")')
    assert 'if (touchedNets.Remove(RequiredString(op, "from")))' in rename
    assert 'touchedNets.Add(RequiredString(op, "to"));' in rename
    shared = (PLUGIN / "PcbConnectionLines.cs").read_text(encoding="utf-8")
    helper = _section(shared, "internal static string[] ReanalyzeNetsNamed(", "/// <summary>ReanalyzeNetsOf for the components")
    assert 'AltiumCast.Pcb<PCB.IPCB_Net>(primitive, "eNetObject")' in helper
    assert "AnalyzeKeepingGeometry(board, nets, geometry);" in helper and "if (wanted.Count == 0)" in helper


def test_readback_mismatch_reports_expected_and_actual_net():
    source = (PLUGIN / "ConnectivityActions.cs").read_text(encoding="utf-8")
    body = _section(source, 'else if (kind == "assign-primitive-net")', 'else if (kind is "upsert-net-class"')
    assert "objects.SingleOrDefault(" in body and "objects.Single(" not in body
    for field in ("expected_net = RequiredString(op, \"net\"),", "actual_net = actual,", "primitive_found = p is not null"):
        assert field in body
