"""REPOURMOVE1: design.pcb.apply repours the pours that overlap the copper a component or route change moved.

REPOURPROBE1 (par4 copy A): a copper-carrying component move + route change applied through design.pcb.apply left the
overlapping pours stale (DRC 0 -> 3); repour-all restored DRC 0 and kept state. The copper path already repours by
overlap (PcbCopperApplyActions.RepourOverlapping); design.pcb.apply now reuses that helper for plans without polygon ops.
"""

from __future__ import annotations

import re
from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin"
STATE = PLUGIN / "DesignPcbStateActions.cs"
COPPER = PLUGIN / "PcbCopperApplyActions.cs"


def _apply_body(source: str) -> str:
    start = source.index('TraceStep("ApplyComponents", null, "ApplyComponents");')
    return source[start:source.index('TraceStep("save", null, "IServerDocument.SetModified");', start)]


def _method(source: str, signature: str) -> str:
    body = source[source.index(signature):]
    return body[:body.index("\n    }\n")]


def test_the_overlap_repour_is_shared_not_copied():
    copper = COPPER.read_text(encoding="utf-8")
    assert "internal static JsonArray RepourOverlapping(" in copper
    assert "internal static (int Layer, bool AllLayers, int X1, int Y1, int X2, int Y2) ChangedBox(" in copper
    definitions = [path.name for path in PLUGIN.glob("*.cs") if re.search(r"JsonArray RepourOverlapping\(", path.read_text(encoding="utf-8"))]
    assert definitions == ["PcbCopperApplyActions.cs"]


def test_a_multilayer_pad_counts_on_every_layer():
    helper = _method(COPPER.read_text(encoding="utf-8"), "ChangedBox(PCB.IPCB_Primitive value)")
    assert "eViaObject" in helper and "eV6_MultiLayer" in helper


def test_apply_repours_overlapping_pours_after_component_and_route_writes():
    body = _apply_body(STATE.read_text(encoding="utf-8"))
    repour = body.index("PcbCopperApplyActions.RepourOverlapping(")
    assert body.index("ApplyComponents(") < repour and body.index("ApplyRoutes(") < repour
    assert body.index("finally { server.PostProcess(); }") < repour
    # only when the plan has no polygon op (those already repour every pour), and the step is traced for rollback errors
    gate = body[:repour]
    assert "polygonResources.Length == 0 && polygonDeleteAddresses.Length == 0 && !polygonManagerAffected" in gate[gate.rindex("if ("):]
    assert 'TraceStep("repour_overlap"' in body
    assert "Fault(ref setters, faultAfter)" in body[repour:]


def test_component_and_route_writes_record_their_copper_boxes():
    source = STATE.read_text(encoding="utf-8")
    components = _method(source, "private static HashSet<string> ApplyComponents(")
    begin = components.index("primitive.BeginModify();")
    end = components.index("finally { primitive.EndModify(); }")
    assert components.index("CaptureMovedCopper(") < begin and components.rindex("CaptureMovedCopper(") > end
    routes = _method(source, "private static void ApplyRoutes(")
    assert routes.index("changed.Add(PcbCopperApplyActions.ChangedBox(primitive));") < routes.index("board.RemovePCBObject(primitive);")
    assert routes.index("board.AddPCBObject(created);") < routes.index("changed.Add(PcbCopperApplyActions.ChangedBox(created));")
    capture = _method(source, "private static void CaptureMovedCopper(")
    assert "ComponentPads(component)" in capture and "PcbCopperApplyActions.ChangedBox(" in capture


def test_receipt_and_reply_report_the_repoured_pours():
    source = STATE.read_text(encoding="utf-8")
    assert '["repoured"] = repoured.DeepClone()' in source
    assert "repoured = repoured.DeepClone()," in source or "repoured = repoured," in source


def test_no_copper_change_repours_nothing():
    helper = _method(COPPER.read_text(encoding="utf-8"), "JsonArray RepourOverlapping(")
    assert "if (changed.Count == 0)\n            return rows;" in helper
