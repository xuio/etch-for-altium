"""H172 iterative copper apply: drc_mode report (default) / gate + accepted_drc, restore, iteration and hand edits."""
import copy
import json
from collections import Counter

import pytest

from etch_for_altium import copper_apply, copper_ir
from etch_for_altium.copper_ir import address, net_resource, plan
from test_copper_apply import BOARD, DESIRED, NM, FakeBridge, RefusedError, native_writes, resources, setup, track

MIN_WIDTH = 11 * NM
PATH = "C:/canary/b.PcbDoc"


def _mm(nm):
    return f"{nm / 1e6:.3f}mm"


def width_rows(board):
    """DRC model: every track narrower than MIN_WIDTH is one Width row (descriptor prints its endpoints in mm)."""
    return [{"rule": "Width", "descriptor": f"Width Constraint (Min={_mm(MIN_WIDTH)}) (Actual={_mm(s['width_nm'])}) "
                                            f"Track ({_mm(s['start_nm'][0])},{_mm(s['start_nm'][1])})"
                                            f"({_mm(s['end_nm'][0])},{_mm(s['end_nm'][1])}) on {s['layer']}"}
            for net in sorted(board) for s in board[net] if s["kind"] == "track" and s["width_nm"] < MIN_WIDTH]


class DrcBridge(FakeBridge):
    """FakeBridge plus the native DRC delta: gate (the native default, today's host) refuses and restores on new
    rows beyond drc_allowed_new; report keeps the write and returns every new row."""

    def __init__(self, board, corrupt=False, capped=False):
        super().__init__(board, corrupt); self.capped = capped

    def call(self, action, params):
        if action != copper_apply.NATIVE_ACTION or params.get("preflight") or "rollback_backup" in params or not params.get("drc", True):
            return super().call(action, params)
        before = width_rows(self.board)
        reply = super().call(action, params)
        added = list((Counter(json.dumps(r, sort_keys=True) for r in width_rows(self.board))
                      - Counter(json.dumps(r, sort_keys=True) for r in before)).elements())
        added = [json.loads(r) for r in added]
        mode = params.get("drc_mode", "gate"); allowed = params.get("drc_allowed_new", 0)
        reply["drc"] = {"before": len(before), "after": len(before) + len(added), "added_count": len(added),
                        "added_by_rule": dict(Counter(r["rule"] for r in added)), "added": added, "capped": self.capped, "mode": mode}
        if mode == "gate" and (self.capped or len(added) > allowed):
            self.board = self.backups.pop(reply["backup"])
            raise RefusedError(422, "COPPER_DRC_REGRESSION")
        return reply


def drc_setup(tmp_path, desired_board=DESIRED, **kw):
    _, desired, last, p = setup(tmp_path, desired_board)
    return DrcBridge(BOARD, **kw), desired, last, p


def run(bridge, desired, last, p, tmp_path, **kw):
    if copper_ir.accepted_hash(desired) != p["inputs"].get("accepted_drc"):
        p = plan(desired, last, last)       # BATCHA R3: the waiver set is reviewed with the plan (actual == last here)
    return copper_apply.apply(bridge, PATH, p, p["plan_hash"], desired, last_applied=last,
                              state_path=str(tmp_path / "state.json"), work_dir=str(tmp_path / "work"), **kw)


B_TRACK = copper_ir.normalize([track(0, 0, 0, 80 * NM)])[0][0]


def test_report_is_the_default_and_keeps_the_write_on_a_new_drc_row(tmp_path):
    # Fail-first (H172): before this change the same call rolled back with COPPER_DRC_REGRESSION.
    bridge, desired, last, p = drc_setup(tmp_path); original = bridge.sha()
    receipt = run(bridge, desired, last, p, tmp_path)
    assert bridge.sha() != original and receipt["status"] == "applied" and (tmp_path / "state.json").exists()
    assert native_writes(bridge)[0][1]["drc_mode"] == "report" and "drc_allowed_new" not in native_writes(bridge)[0][1]
    drc = receipt["drc"]
    assert receipt["drc_mode"] == "report" and drc["status"] == "new_violations" and drc["added_count"] == 1
    assert [(r["rule"], r["count"]) for r in drc["by_rule"]] == [("Width", 1)]
    row = drc["by_rule"][0]["rows"][0]
    assert row["members"] == [{"object": "track", "address": address("B"), "member_id": copper_apply.member_id(address("B"), B_TRACK)}]
    assert receipt["restore"]["command"].startswith("etch restore-copper --receipt ")
    assert receipt["restore"]["backup"] == "bak-0" and receipt["restore"]["restore_sha256"] == original


def test_gate_rolls_back_a_row_outside_the_accepted_list(tmp_path):
    bridge, desired, last, p = drc_setup(tmp_path); original = bridge.sha()
    with pytest.raises(copper_apply.CopperApplyError) as error:
        run(bridge, desired, last, p, tmp_path, drc_mode="gate")
    assert error.value.code == "COPPER_DRC_REGRESSION" and bridge.sha() == original
    assert error.value.details["drc"]["unaccepted_count"] == 1 and "rollback_backup" in bridge.calls[-1][1]
    assert not (tmp_path / "state.json").exists()


@pytest.mark.parametrize("entry", [
    {"rule": "Width", "address": "MEMBER", "reason": "neck-down at the connector"},
    {"rule": "width", "address": address("B"), "reason": "whole net accepted"},
    {"rule": "Width", "object": "Track (0.000mm,0.000mm)", "reason": "descriptor match"},
    {"rule": "Width", "object": "*", "reason": "every Width row"}])
def test_gate_accepts_rows_named_in_the_ir_and_reports_unmatched_entries(tmp_path, entry):
    bridge, desired, last, p = drc_setup(tmp_path)
    entry = {**entry, "address": copper_apply.member_id(address("B"), B_TRACK)} if entry.get("address") == "MEMBER" else entry
    unused = {"rule": "SilkToSolderMaskClearance", "object": "*", "reason": "H173 cosmetic"}
    desired = {**desired, "accepted_drc": [entry, unused]}
    receipt = run(bridge, desired, last, p, tmp_path, drc_mode="gate")
    assert receipt["status"] == "applied" and receipt["drc"]["unaccepted_count"] == 0
    assert [e["matched"] for e in receipt["drc"]["accepted"]] == [1, 0] and receipt["drc"]["accepted_unmatched"] == [unused]


def test_gate_allowed_new_alias_and_parameter_errors(tmp_path):
    bridge, desired, last, p = drc_setup(tmp_path)
    assert run(bridge, desired, last, p, tmp_path, drc_mode="gate", drc_allowed_new=1)["drc"]["allowed_new"] == 1
    for kw, code in [({"drc_mode": "report", "drc_allowed_new": 0}, "COPPER_DRC_MODE_CONFLICT"),
                     ({"drc_mode": "loose"}, "COPPER_DRC_MODE_INVALID"),
                     ({"drc_mode": "gate", "drc_allowed_new": -1}, "COPPER_DRC_ALLOWED_INVALID")]:
        with pytest.raises(copper_apply.CopperApplyError) as error:
            run(bridge, desired, last, p, tmp_path, **kw)
        assert error.value.code == code
    with pytest.raises(copper_apply.CopperApplyError) as error:
        run(bridge, {**desired, "accepted_drc": [{"rule": "Width", "reason": "no target"}]}, last, p, tmp_path)
    assert error.value.code == "COPPER_ACCEPTED_INVALID"


def test_gate_refuses_an_incomplete_delta_report_keeps_it(tmp_path):
    bridge, desired, last, p = drc_setup(tmp_path, capped=True); original = bridge.sha()
    desired_all = {**desired, "accepted_drc": [{"rule": "Width", "object": "*", "reason": "x"}]}
    with pytest.raises(copper_apply.CopperApplyError) as error:
        run(bridge, desired_all, last, p, tmp_path, drc_mode="gate")
    assert error.value.code == "COPPER_DRC_REGRESSION" and bridge.sha() == original
    receipt = run(bridge, desired, last, p, tmp_path)
    assert receipt["drc"]["capped"] and not receipt["drc"]["complete"] and bridge.sha() != original


@pytest.mark.parametrize("mode", ["report", "gate"])
def test_integrity_failures_roll_back_in_both_modes(tmp_path, mode):
    # verify mismatch
    bridge, desired, last, p = drc_setup(tmp_path, corrupt=True); original = bridge.sha()
    with pytest.raises(copper_apply.CopperApplyError) as error:
        run(bridge, desired, last, p, tmp_path, drc_mode=mode)
    assert error.value.code == "COPPER_APPLY_VERIFY_FAILED" and bridge.sha() == original
    # input hash: Altium changed since planning
    bridge, desired, last, p = drc_setup(tmp_path)
    bridge.board["C"].append(track(0, 0, 1 * NM, 1 * NM)); edited = bridge.sha()
    with pytest.raises(copper_apply.CopperApplyError) as error:
        run(bridge, desired, last, p, tmp_path, drc_mode=mode)
    assert error.value.code == "PLAN_STALE" and bridge.sha() == edited and not native_writes(bridge)
    # native error / dialog stop: the native action restores on its own; the host writes nothing
    bridge, desired, last, p = drc_setup(tmp_path); original = bridge.sha()
    real = bridge.call
    def failing(action, params):
        if action == copper_apply.NATIVE_ACTION and "nets" in params:
            raise RefusedError(422, "DIALOG_UNKNOWN")
        return real(action, params)
    bridge.call = failing
    with pytest.raises(RefusedError):
        run(bridge, desired, last, p, tmp_path, drc_mode=mode)
    assert bridge.sha() == original and not (tmp_path / "state.json").exists()


@pytest.mark.parametrize("prior_state", [False, True])
def test_restore_from_the_receipt_is_hash_checked_and_resets_state(tmp_path, prior_state):
    bridge, desired, last, p = drc_setup(tmp_path); original = bridge.sha()
    state = tmp_path / "state.json"
    if prior_state:
        state.write_text(json.dumps(last))
    receipt = run(bridge, desired, last, p, tmp_path)
    result = copper_apply.restore(bridge, receipt["receipt_path"])
    assert result["status"] == "restored" and bridge.sha() == original
    assert bridge.calls[-1][1] == {"path": PATH, "rollback_backup": "bak-0", "expected_sha256": receipt["output_sha256"],
                                   "restore_sha256": original}
    assert (json.loads(state.read_text()) == last) if prior_state else not state.exists()
    with pytest.raises(copper_apply.CopperApplyError) as error:   # second restore: the board no longer has the written bytes
        copper_apply.restore(bridge, receipt["receipt_path"])
    assert error.value.code == "COPPER_RESTORE_BOARD_CHANGED" and bridge.sha() == original


def test_restore_refuses_a_hand_edited_board_and_keeps_it(tmp_path):
    bridge, desired, last, p = drc_setup(tmp_path)
    receipt = run(bridge, desired, last, p, tmp_path)
    bridge.board.setdefault("C", []).append(track(0, 70 * NM, 80 * NM, 70 * NM))   # hand edit after the apply
    edited = bridge.sha()
    with pytest.raises(copper_apply.CopperApplyError) as error:
        copper_apply.restore(bridge, receipt["receipt_path"])
    assert error.value.code == "COPPER_RESTORE_BOARD_CHANGED" and bridge.sha() == edited
    assert error.value.details == {"expected_sha256": receipt["output_sha256"], "backup": "bak-0"}


def test_restore_copper_cli_and_mcp_twin_share_one_route(tmp_path, monkeypatch, capsys):
    from unittest.mock import Mock
    from etch_for_altium import etch_cli
    from etch_for_altium.mcp_server import McpServer
    from test_mcp_server import call
    bridge, desired, last, p = drc_setup(tmp_path); original = bridge.sha()
    receipt = run(bridge, desired, last, p, tmp_path)
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: bridge)
    assert etch_cli.main(["restore-copper", "--receipt", receipt["receipt_path"]]) == 0
    out = capsys.readouterr().out
    assert json.JSONDecoder().raw_decode(out[out.index("{"):])[0]["status"] == "restored" and bridge.sha() == original
    assert etch_cli.main(["restore-copper", "--receipt", receipt["receipt_path"]]) == 2
    assert "COPPER_RESTORE_BOARD_CHANGED" in capsys.readouterr().err
    host = Mock(name="bridge"); host.call.side_effect = bridge.call
    again = call(McpServer(host, profile="all"), "etch_restore_copper", {"receipt": receipt["receipt_path"]})
    assert "COPPER_RESTORE_BOARD_CHANGED" in json.dumps(again) and bridge.sha() == original


def test_restore_refuses_a_receipt_without_backup(tmp_path):
    receipt = tmp_path / "r.json"; receipt.write_text(json.dumps({"schema": copper_apply.RECEIPT_SCHEMA, "path": PATH}))
    with pytest.raises(copper_apply.CopperApplyError) as error:
        copper_apply.restore(FakeBridge(BOARD), str(receipt))
    assert error.value.code == "COPPER_RESTORE_RECEIPT_INVALID"


def _pull(bridge):
    return resources(bridge.board)


def test_iteration_report_fix_the_member_replan_only_that_member_reapply_clean(tmp_path):
    bridge, desired, last, p = drc_setup(tmp_path)
    first = run(bridge, desired, last, p, tmp_path)
    assert first["drc"]["added_count"] == 1
    bad = first["drc"]["by_rule"][0]["rows"][0]["members"][0]
    # the agent edits exactly the reported IR member (widens it)
    fixed = copy.deepcopy(DESIRED); fixed["B"][0] = track(0, 0, 0, 80 * NM, width=12 * NM)
    desired2 = resources(fixed); state = json.loads((tmp_path / "state.json").read_text())
    assert bad["address"] == address("B")
    p2 = plan(desired2, _pull(bridge), state)
    assert [(op["op"], op["address"], len(op["remove_members"]), len(op["add_members"])) for op in p2["ops"]] == [
        ("update", address("B"), 1, 1)]
    assert p2["ops"][0]["remove_members"] == [B_TRACK]
    second = copper_apply.apply(bridge, PATH, p2, p2["plan_hash"], desired2, last_applied=state,
                                state_path=str(tmp_path / "state.json"), work_dir=str(tmp_path / "work2"))
    assert second["drc"]["added_count"] == 0 and second["drc"]["status"] == "clean"
    assert [n["address"] for n in second["nets"]] == [address("B")]
    final = plan(desired2, _pull(bridge), json.loads((tmp_path / "state.json").read_text()))
    assert final["ops"] == []


def test_hand_edit_shows_as_exactly_that_diff_in_the_next_plan(tmp_path):
    bridge, desired, last, p = drc_setup(tmp_path)
    run(bridge, desired, last, p, tmp_path)
    state = json.loads((tmp_path / "state.json").read_text())
    moved = track(0, 60 * NM, 50 * NM, 60 * NM)
    bridge.board["C"][0] = moved                           # the user moves one member by hand in Altium
    p2 = plan(desired, _pull(bridge), state)
    assert [(op["op"], op["address"], op["reason"]) for op in p2["ops"]] == [("drift", address("C"), "out-of-band")]
    diff = p2["ops"][0]["actual_vs_last_applied"]
    assert diff == {"add_members": copper_ir.normalize([moved])[0], "remove_members": copper_ir.normalize(BOARD["C"])[0]}
    assert not p2["applicable"]                              # adopt into the IR or revert (overwrite) - never silent


def test_drc_objects_parse_mm_and_mil():
    objs = copper_apply.drc_objects("Clearance Constraint: (0.1mm < 0.2mm) Between Track (1.5mm,2mm)(3mm,2mm) on Top Layer "
                                    "And Via (100mil,200mil) from Top Layer to Bottom Layer")
    assert objs == [{"kind": "track", "points_nm": [[1_500_000, 2_000_000], [3_000_000, 2_000_000]]},
                    {"kind": "via", "points_nm": [[2_540_000, 5_080_000]]}]
    assert copper_apply.drc_objects("Silk To Solder Mask (Clearance=0mm) Track Pad U1-1") == []


# MASK-GATE1 (H177 amends H173): in gate mode a solder-mask sliver row between a via/track and a pad of ANOTHER net
# blocks unless accepted; silk rows and other mask rows (same net, pad-pad) never block; report mode keeps the copper.
def _prim(kind, net, component=None):
    return {"kind": kind, "net": net, "component": component, "bounds_mm": [0.0, 0.0, 0.1, 0.1]}


def _mask(first, second, rule="MinimumSolderMaskSliver"):
    return {"rule": rule, "descriptor": "Minimum Solder Mask Sliver Constraint: (0.05mm < 0.1mm) Between "
                                        f"{first['kind'].title()} And {second['kind'].title()} [Top Solder] Mask Sliver [0.05mm]",
            "primitives": [first, second]}


CROSS_VIA = _mask(_prim("via", "B"), _prim("pad", "GND", "U1"))
CROSS_TRACK = _mask(_prim("track", "B"), _prim("pad", None, "U1"))
SAME_NET = _mask(_prim("via", "B"), _prim("pad", "B", "U1"))
PAD_PAD = _mask(_prim("pad", "B", "U1"), _prim("pad", "GND", "U1"))
SILK = {"rule": "SilkToSolderMaskClearance", "descriptor": "Silk To Solder Mask (Clearance=0.1mm) Between Track And Pad",
        "primitives": [_prim("track", None), _prim("pad", "GND", "U1")]}
RENAMED = _mask(_prim("via", "B"), _prim("pad", "GND", "U1"), rule="FineMask")
NO_OBJECTS = {"rule": "MinimumSolderMaskSliver", "descriptor": "Minimum Solder Mask Sliver Constraint: (0.05mm < 0.1mm)"}
WIDTH_OK = {"rule": "Width", "object": "*", "reason": "the fixture's narrow track"}


class MaskBridge(DrcBridge):
    """DrcBridge plus fixed extra DRC rows in the after-write delta."""

    def __init__(self, board, extra):
        super().__init__(board); self.extra = extra

    def call(self, action, params):
        reply = super().call(action, params)
        if action == copper_apply.NATIVE_ACTION and isinstance(reply, dict) and "drc" in reply:
            drc = reply["drc"]; drc["added"] = drc["added"] + copy.deepcopy(self.extra)
            drc["added_count"] += len(self.extra); drc["after"] += len(self.extra)
            drc["added_by_rule"] = dict(Counter(r["rule"] for r in drc["added"]))
        return reply


def mask_setup(tmp_path, extra, accepted=(WIDTH_OK,)):
    _, desired, last, p = setup(tmp_path, DESIRED)
    return MaskBridge(BOARD, extra), {**desired, "accepted_drc": list(accepted)}, last, p


@pytest.mark.parametrize("row", [CROSS_VIA, CROSS_TRACK, RENAMED, NO_OBJECTS])
def test_gate_blocks_a_mask_sliver_against_a_pad_of_another_net(tmp_path, row):
    bridge, desired, last, p = mask_setup(tmp_path, [row]); original = bridge.sha()
    with pytest.raises(copper_apply.CopperApplyError) as error:
        run(bridge, desired, last, p, tmp_path, drc_mode="gate")
    drc = error.value.details["drc"]
    assert error.value.code == "COPPER_DRC_REGRESSION" and bridge.sha() == original and drc["blocking_count"] == 1
    assert "rollback_backup" in bridge.calls[-1][1] and not (tmp_path / "state.json").exists()
    mask = [r for rule in drc["by_rule"] for r in rule["rows"] if r["rule"] != "Width"][0]
    assert mask["blocks"] is True
    assert mask["class"] == ("mask_unclassified" if row is NO_OBJECTS else "mask_cross_net")


def test_gate_passes_an_accepted_cross_net_mask_row(tmp_path):
    accepted = (WIDTH_OK, {"rule": "MinimumSolderMaskSliver", "object": "U1", "reason": "reviewed sliver"})
    bridge, desired, last, p = mask_setup(tmp_path, [CROSS_VIA], accepted)
    receipt = run(bridge, desired, last, p, tmp_path, drc_mode="gate")
    assert receipt["status"] == "applied" and receipt["drc"]["blocking_count"] == 0
    assert receipt["drc"]["unaccepted_count"] == 0


def test_gate_never_blocks_silk_same_net_or_pad_pad_mask_rows(tmp_path):
    bridge, desired, last, p = mask_setup(tmp_path, [SILK, SAME_NET, PAD_PAD])
    receipt = run(bridge, desired, last, p, tmp_path, drc_mode="gate")
    drc = receipt["drc"]
    assert receipt["status"] == "applied" and drc["blocking_count"] == 0 and drc["unaccepted_count"] == 3
    classes = sorted((r["class"], r["blocks"]) for rule in drc["by_rule"] for r in rule["rows"] if r["rule"] != "Width")
    assert classes == [("mask_other", False), ("mask_other", False), ("silk", False)]


def test_report_keeps_the_copper_and_lists_the_mask_row_class(tmp_path):
    bridge, desired, last, p = mask_setup(tmp_path, [CROSS_VIA], accepted=())
    original = bridge.sha()
    receipt = run(bridge, desired, last, p, tmp_path)
    drc = receipt["drc"]
    assert receipt["status"] == "applied" and bridge.sha() != original and drc["mode"] == "report"
    rows = {r["rule"]: r for rule in drc["by_rule"] for r in rule["rows"]}
    assert rows["MinimumSolderMaskSliver"]["class"] == "mask_cross_net" and rows["Width"]["class"] == "rule"
    assert drc["unaccepted_count"] == 2 and drc["blocking_count"] == 2


def test_row_class_rule():
    assert copper_apply.drc_row_class(CROSS_VIA) == "mask_cross_net"
    assert copper_apply.drc_row_class(SAME_NET) == "mask_other"
    assert copper_apply.drc_row_class({"rule": "SilkToSilkClearance", "descriptor": "Silk To Silk"}) == "silk"
    assert copper_apply.drc_row_class({"rule": "Clearance", "descriptor": "Clearance Constraint"}) == "rule"
