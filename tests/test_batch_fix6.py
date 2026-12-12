"""BATCH-FIX6: (A) plan-copper refuses a desired track lying inside a longer same-net, same-layer, same-width track and
compile_routes never emits one; (B) apply-copper repours the pours that overlap the changed copper before its DRC and
lists them in the receipt."""
from __future__ import annotations

from pathlib import Path

import pytest

from etch_for_altium import copper_apply, copper_ir, etch_errors
from etch_for_altium.copper_ir import CopperInputError, address, net_resource, plan
from etch_for_altium.design.route import TOP, Placement, Routes, compile_routes, pad

from test_copper_apply import BOARD, DESIRED, FakeBridge, resources, track

NM = 1_000_000
SOURCE = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbCopperApplyActions.cs"


def _ir(board):
    return {"resources": [net_resource(n, segs) for n, segs in sorted(board.items())]}


def test_plan_refuses_a_contained_track_with_both_ids():
    # The BENCH1R-4H repro shape (USB_D_N, r4g): same start, the short track lies inside the long one.
    outer, inner = track(33_750_000, 21_657_670, 33_750_000, 22_400_000), track(33_750_000, 21_710_680, 33_750_000, 22_400_000)
    # Guard net (sorts first, so a false positive there would be the refused net): touching, other-width and
    # other-layer tracks over the same span are not "contained".
    base = track(0, 0, 10 * NM, 0)
    wider = {**track(2 * NM, 0, 5 * NM, 0), "width_nm": base["width_nm"] + 100_000}
    bottom = {**track(2 * NM, 0, 5 * NM, 0), "layer": "Bottom Layer"}
    side = track(10 * NM, 0, 10 * NM, 5 * NM)
    desired = _ir({"A_GUARD": [base, wider, bottom, side], "USB_D_N": [outer, inner]})
    with pytest.raises(CopperInputError) as error:
        plan(desired, _ir({}), None)
    assert error.value.code == "COPPER_TRACK_CONTAINED"
    assert "A_GUARD" not in str(error.value)
    members = desired["resources"][1]["members"]
    ids = {copper_ir.member_id(address("USB_D_N"), m) for m in members}
    assert len(ids) == 2 and all(i in str(error.value) for i in ids)
    assert "COPPER_TRACK_CONTAINED" in etch_errors.CODES
    assert copper_ir.contained_tracks([base, track(0, 0, 10 * NM, 0)]) == []   # equal length: not "inside a longer"


def test_compile_routes_never_emits_a_contained_track():
    ctx = {"units": "mm", "board_outline_mm": [0, 0, 20, 10],
           "layers": {"columns": ["name", "kind"], "rows": [[TOP, "signal"]]},
           "pads": {"columns": ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape"],
                    "rows": [["A.1", "N1", 2, 5, TOP, 1, 1, 0, "rect"]]},
           "obstacles": {"columns": ["kind", "net", "layer", "l", "b", "r", "t", "ref"], "rows": []},
           "rules": {"clearance": {"columns": ["net", "gap", "rule"], "rows": [["N1", 0.2, "Clearance"]]}}}
    r = Routes(width="0.2mm")
    r.path("N1", pad("A.1")).go("E", "6mm")
    r.path("N1", pad("A.1")).go("E", "2mm")      # lies inside the first leg
    ir = compile_routes(r, Placement.from_context(ctx), context=ctx)
    (res,) = ir["resources"]
    assert [m["kind"] for m in res["members"]] == ["track"]
    assert any("inside a longer" in note for note in ir["notes"])
    assert copper_ir.contained_tracks(res["members"]) == []
    plan(_ir({}) | {"resources": ir["resources"]}, _ir({}), None)           # plan-copper accepts the compiled IR


class PourBridge(FakeBridge):
    """The native write reports the pours its overlap repour rebuilt (C# RepourOverlapping)."""

    def call(self, action, params):
        reply = super().call(action, params)
        if action == copper_apply.NATIVE_ACTION and reply.get("status") == "written":
            reply["repoured"] = [{"name": "GND_BOTTOM", "net": "GND", "layer": "Bottom Layer"}]
        return reply


def test_apply_receipt_lists_the_repoured_pours(tmp_path):
    for bridge, expected in ((PourBridge(BOARD), ["GND_BOTTOM"]), (FakeBridge(BOARD), [])):
        actual = last = resources(BOARD)
        desired = resources(DESIRED)
        p = plan(desired, actual, last)
        receipt = copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, last_applied=last,
                                     work_dir=str(tmp_path / str(len(expected))))
        assert [row["name"] for row in receipt["repoured"]] == expected


def test_native_apply_repours_overlapping_pours_after_the_write_and_before_save_and_drc():
    source = SOURCE.read_text(encoding="utf-8")
    body = source[source.index("internal static object Apply("):source.index("private static object RestoreBackup(")]
    repour = body.index("RepourOverlapping(")
    assert body.index("context.Server.PostProcess(); }") < repour < body.index("PcbTopologyActions.SaveReopen(")
    assert repour < body.index('DrcRows(client, context.Path, "copper-after")')
    assert body.index("changed.Add(ChangedBox(primitive));") < body.index("RemovePCBObject(primitive)")
    assert "repoured," in body[body.index('status = "written"'):]
    helper = source[source.index("internal static JsonArray RepourOverlapping("):]  # REPOURMOVE1: shared with design.pcb.apply
    helper = helper[:helper.index("\n    }\n")]
    # same layer (a via counts on every layer) and box overlap; shelved pours are left alone; the overlapping pours are
    # marked invalid (BeginModify/EndModify) and repoured through the board's RepourAllPolygons, never IPCB_Polygon.Rebuild
    assert "c.AllLayers || c.Layer == layer" in helper and "IsShelved" in helper
    assert "SetState_CopperPourInvalid()" in helper and "BeginModify()" in helper and "EndModify()" in helper
    assert "RepourAllPolygons()" in helper and "Rebuild()" not in helper
    assert "RepourAllPolygons" not in body


def test_native_apply_never_uses_primitives_walked_before_the_drc():
    """BATCH-FIX6G: the before-DRC destroys objects of a walk taken before it ("Object accessed after being destroyed",
    jobs 680526c1 + d959838c; the same apply with --no-drc passed, job d953f9ec). After the DRC the board is walked
    again and the plan's remove primitives, the nets and the pours come from that walk."""
    source = SOURCE.read_text(encoding="utf-8")
    body = source[source.index("internal static object Apply("):source.index("private static object RestoreBackup(")]
    drc = body.index('DrcRows(client, context.Path, "copper-before")')
    rewalk = body.index('objects = Step("rewalk", () => PcbTopologyActions.Objects(context.Board));', drc)
    assert drc < rewalk < body.index("plans = Resolve(", rewalk) < body.index("var pours = ") < body.index("context.Server.PreProcess();")
    assert body.index("nets = NetsOf(objects);", drc) < body.index("context.Server.PreProcess();")


def test_native_apply_names_the_failing_step():
    """BATCH-FIX6G: a native failure after the before-DRC names its step (error details) instead of a bare Altium
    message without a worker frame."""
    source = SOURCE.read_text(encoding="utf-8")
    body = source[source.index("internal static object Apply("):source.index("private static object RestoreBackup(")]
    for step in ("rewalk", "pour_scan", "write", "repour", "save_reopen", "readback"):
        assert f'Step("{step}", ' in body, step
    helper = source[source.index("private static T Step<T>("):]
    helper = helper[:helper.index("\n    }\n")]
    assert "COPPER_APPLY_STEP_FAILED" in helper and "when (error is not ApiException)" in helper and "step" in helper


def test_contained_tracks_already_on_the_board_are_named_with_pointers():
    # AUTH1B (BENCH1R-6F): the desired file repeats tracks the board already holds; the refusal says which ones are
    # on the board (id, layer, coordinates) and suggests dropping them from the desired file.
    outer, inner = track(33_750_000, 21_657_670, 33_750_000, 22_400_000), track(33_750_000, 21_710_680, 33_750_000, 22_400_000)
    desired = _ir({"USB_D_N": [outer, inner]})
    on_board = _ir({"USB_D_N": [inner]})
    with pytest.raises(CopperInputError) as error:
        plan(desired, on_board, None)
    text = str(error.value)
    inner_id = next(copper_ir.member_id(address("USB_D_N"), m) for m in desired["resources"][0]["members"]
                    if m["start_nm"] != outer["start_nm"] and m["kind"] == "track")
    assert error.value.code == "COPPER_TRACK_CONTAINED"
    outer_id = next(copper_ir.member_id(address("USB_D_N"), m) for m in desired["resources"][0]["members"]
                    if m["start_nm"] == outer["start_nm"] and m["kind"] == "track")
    assert "1 of these track(s) already exist on the board" in text
    assert f"keep only the longer track {outer_id} in the desired file" in text and "stays as it is" not in text
    assert f"{inner_id} {inner['layer']} (33750000, 21710680)->(33750000, 22400000) nm" in text
    # Not on the board: the plain refusal, no board pointer.
    with pytest.raises(CopperInputError) as plain:
        plan(desired, _ir({}), None)
    assert "already exist on the board" not in str(plain.value)


def test_auth1fix2_n3_outer_track_on_the_board_gets_the_same_fix():
    # AUTH1FIX2 N3: the OUTER track is the board copy; the advice must not conflict (no "delete it, it stays").
    outer, inner = track(33_750_000, 21_657_670, 33_750_000, 22_400_000), track(33_750_000, 21_710_680, 33_750_000, 22_400_000)
    desired = _ir({"USB_D_N": [outer, inner]})
    with pytest.raises(CopperInputError) as error:
        plan(desired, _ir({"USB_D_N": [outer]}), None)
    text = str(error.value)
    ids = {m["start_nm"][1]: copper_ir.member_id(address("USB_D_N"), m) for m in desired["resources"][0]["members"]
           if m["kind"] == "track"}
    assert f"Fix: delete track {ids[21_710_680]}" in text
    assert f"keep only the longer track {ids[21_657_670]} in the desired file" in text
    assert "stays as it is" not in text and "drop them" not in text
