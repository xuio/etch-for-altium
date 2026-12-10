"""TENT-1: copper IR via tenting (tent_top / tent_bottom) through model, desired members, plan and the C# apply."""

import copy
import json
from pathlib import Path

import pytest

from etch_for_altium import copper_ir
from etch_for_altium.copper_ir import CopperInputError, net_resource, plan

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin"
# Members hash of VIA + TRACK on the base before TENT-1 (105cea53): untented IR must stay byte-identical.
BASE_HASH = "sha256:318867d8478d7099a82a4fedf33c4f5e2cf043bb2fc096b5932810883f3527d8"
VIA = {"kind": "via", "at_nm": [1000000, 2000000], "diameter_nm": 609600, "hole_diameter_nm": 304800,
       "start_layer": "Top Layer", "stop_layer": "Bottom Layer"}
TRACK = {"kind": "track", "layer": "Top Layer", "width_nm": 254000, "start_nm": [0, 0], "end_nm": [1000000, 2000000]}


def _via(**tent):
    return {**copy.deepcopy(VIA), **tent}


def test_old_ir_without_tent_fields_is_byte_identical():
    resource = net_resource("N", [_via(), TRACK])
    assert resource["summary"]["hash"] == BASE_HASH
    via = next(m for m in resource["members"] if m["kind"] == "via")
    assert "tent_top" not in via and "tent_bottom" not in via
    # explicit false is Altium's default (untented) and hashes like the old IR
    assert net_resource("N", [_via(tent_top=False, tent_bottom=False), TRACK])["summary"]["hash"] == BASE_HASH


def test_tented_via_round_trips_model_desired_and_plan():
    resource = net_resource("N", [_via(tent_top=True, tent_bottom=True), TRACK])
    via = next(m for m in resource["members"] if m["kind"] == "via")
    assert via["tent_top"] is True and via["tent_bottom"] is True
    assert resource["summary"]["hash"] != BASE_HASH  # copper-state fingerprint includes tenting
    desired = json.loads(json.dumps({"resources": [resource]}))  # desired json round trip
    again = copper_ir._index(desired)[resource["address"]]
    assert again["members"] == resource["members"]
    one_side = net_resource("N", [_via(tent_top=True), TRACK])
    member = next(m for m in one_side["members"] if m["kind"] == "via")
    assert member["tent_top"] is True and "tent_bottom" not in member


def test_tent_change_on_existing_via_is_an_update_op():
    actual = net_resource("N", [_via(), TRACK])
    desired = net_resource("N", [_via(tent_top=True, tent_bottom=True), TRACK])
    result = plan([desired], [actual], [actual])
    assert [op["op"] for op in result["ops"]] == ["update"]
    op = result["ops"][0]
    assert op["add_members"] == [{**_via(), "tent_top": True, "tent_bottom": True}]
    assert op["remove_members"] == [_via()]
    assert result["applicable"] is True
    # reverting the tent is an update back
    back = plan([actual], [desired], [desired])
    assert [o["op"] for o in back["ops"]] == ["update"]


@pytest.mark.parametrize("bad", ["yes", 1, 0, None, [True]])
@pytest.mark.parametrize("field", ["tent_top", "tent_bottom"])
def test_bad_tent_type_is_a_named_error(field, bad):
    with pytest.raises(CopperInputError) as error:
        net_resource("N", [_via(**{field: bad})])
    assert error.value.code == "COPPER_VIA_TENT_INVALID" and field in str(error.value)
    resource = net_resource("N", [_via()])
    resource["members"][0][field] = bad
    with pytest.raises(CopperInputError) as error:
        plan([resource], [], [])
    assert error.value.code == "COPPER_VIA_TENT_INVALID"


def test_tent_on_a_track_is_refused():
    with pytest.raises(CopperInputError) as error:
        net_resource("N", [{**TRACK, "tent_top": True}])
    assert error.value.code == "COPPER_VIA_TENT_INVALID"


def test_error_code_registered():
    from etch_for_altium import etch_errors
    assert "COPPER_VIA_TENT_INVALID" in etch_errors.CODES
    assert "`COPPER_VIA_TENT_INVALID`" in (ROOT / "docs" / "ERROR-CODES.md").read_text(encoding="utf-8")


def test_csharp_apply_sets_and_pull_reads_tenting():
    create = (PLUGIN / "RoomActions.cs").read_text(encoding="utf-8")
    assert "via.SetState_IsTenting_Top(" in create and "via.SetState_IsTenting_Bottom(" in create
    pull = (PLUGIN / "PcbMirrorActions.cs").read_text(encoding="utf-8")
    assert 'common["tent_top"]' in pull and 'common["tent_bottom"]' in pull
    apply = (PLUGIN / "PcbCopperApplyActions.cs").read_text(encoding="utf-8")
    assert "COPPER_VIA_TENT_INVALID" in apply and 'Tent(member, "tent_top")' in apply


def test_tent_not_persisted_error_registered():
    """TENT-FIX1B: a requested via tent that does not survive save/reopen fails closed with a named error."""
    from etch_for_altium import etch_errors
    assert "COPPER_VIA_TENT_NOT_PERSISTED" in etch_errors.CODES
    assert "`COPPER_VIA_TENT_NOT_PERSISTED`" in (ROOT / "docs" / "ERROR-CODES.md").read_text(encoding="utf-8")
    params = json.loads((ROOT / "generated" / "action-params.json").read_text(encoding="utf-8"))
    assert params["actions"]["design.pcb.copper.apply"]["errors"]["COPPER_VIA_TENT_NOT_PERSISTED"] == 422


def test_csharp_apply_traces_and_reasserts_tenting_after_board_add():
    """TENT-FIX1B: mask mode before tenting, tenting re-set inside BeginModify/EndModify after AddPCBObject,
    and a per-stage trace (configured/added/reasserted/post_process/persisted) checked on the reopened board."""
    create = (PLUGIN / "RoomActions.cs").read_text(encoding="utf-8")
    assert "internal static void ReassertViaTenting(" in create
    body = create[create.index("internal static void ReassertViaTenting("):]
    assert body.index("BeginModify()") < body.index("SetState_IsTenting_Top(") < body.index("EndModify()")
    assert "SetState_SolderMaskExpansionMode(" in create
    apply = (PLUGIN / "PcbCopperApplyActions.cs").read_text(encoding="utf-8")
    assert 'new ApiException(422, "COPPER_VIA_TENT_NOT_PERSISTED"' in apply
    add_at = apply.index("context.Board.AddPCBObject(created);")
    assert add_at < apply.index("RoomActions.ReassertViaTenting(", add_at)
    for stage in ("configured", "added", "reasserted", "post_process", "persisted"):
        assert f'"{stage}"' in apply


def test_csharp_tenting_switches_rule_mask_to_manual_keeping_expansion():
    """TENT-FIX1C: in Rule mode Altium takes via tenting from the Solder Mask Expansion rule and ignores
    SetState_IsTenting_* (par4 trace: false at every stage, from 'configured' on). A tent that does not read back
    moves the via to Manual mode with the rule's expansion (same opening), then sets tenting; ConfigureGeometry
    no longer forces Rule mode."""
    create = (PLUGIN / "RoomActions.cs").read_text(encoding="utf-8")
    body = create[create.index("internal static void ReassertViaTenting("):]
    body = body[: body.index("internal static System.Text.Json.Nodes.JsonObject ViaTentState(")]
    expansion = body.index("GetState_SolderMaskExpansion()")
    manual = body.index('SetState_SolderMaskExpansionMode((int)AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual"))')
    assert body.index("BeginModify()") < expansion < body.index("eCacheManual") < manual < body.index("SetState_IsTenting_Top(")
    configure = create[create.index("internal static void ConfigureGeometry("):]
    configure = configure[: configure.index('case "testpoint":')]
    assert '"eMaskExpansionMode_Rule"' not in configure
