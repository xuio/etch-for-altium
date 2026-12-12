"""Second-plan convergence after design.pcb.apply (F06-PVLIB-FIX1 ruling).

A resource this apply created in a family that cannot store ownership (via-profile, layer-stack, ...) re-exports as
observe, so the second plan holds one ADOPT_NOT_STORABLE adopt for it. That alone converges; an ownership diff with
any other change, on a storable family, or on a resource the apply did not create still fails.
Both twins (Python design_plan and the C# ProviderData CLI) run every case.
"""
from __future__ import annotations

import json
import subprocess
from copy import deepcopy
from pathlib import Path

import pytest

from etch_for_altium.design_plan import converged_after_create
from providerdata_cli import LAZY_CLI

V1 = "pcb/via-profile/pvlive2-v1"
V2 = "pcb/via-profile/pvlive2-v2"
TEXT = "pcb/text/T0001"
OWNERSHIP = {"path": "/ownership", "before": "observe", "after": "managed"}
NOT_STORABLE = ("ADOPT_NOT_STORABLE: ownership of resource_type=via-profile cannot be stored by the writer: the family "
                "has no native per-object field for the etch ownership key (only text, fill, region, keepout and "
                "dimension do); change the resource or leave it observe")


def _op(address: str, action: str, changes: list[dict]) -> dict:
    return {"address": address, "action": action, "before_hash": None, "after_hash": "sha256:" + "0" * 64,
            "risk": "top", "required_approvals": [], "changes": deepcopy(changes)}


def _plan(operations: list[dict], blockers: list[dict]) -> dict:
    return {"operations": operations, "blockers": blockers}


def _blocked(op: dict, reason: str) -> dict:
    row = deepcopy(op)
    row["action"] = "blocked"
    row["reason"] = reason
    return row


FIRST = _plan([_op(V1, "create", [{"path": "/spec", "before": None, "after": {}}]),
               _op(V2, "create", [{"path": "/spec", "before": None, "after": {}}]),
               _op(TEXT, "update", [{"path": "/spec/x_nm", "before": 0, "after": 1}])], [])


def _adopt(address: str, extra: list[dict] | None = None, reason: str = NOT_STORABLE) -> tuple[dict, dict]:
    op = _op(address, "adopt", [OWNERSHIP, *(extra or [])])
    return op, _blocked(op, reason)


def _second(*rows: tuple[dict, dict]) -> dict:
    return _plan([op for op, _ in rows], [blocker for _, blocker in rows])


@pytest.fixture(params=["python", "csharp"])
def converged(request, tmp_path: Path):
    if request.param == "python":
        return converged_after_create

    def run(first: dict, second: dict) -> bool:
        paths = []
        for name, plan in (("first", first), ("second", second)):
            path = tmp_path / f"{name}.json"
            path.write_text(json.dumps(plan))
            paths.append(path)
        result = subprocess.run(["dotnet", str(LAZY_CLI), "design-plan-converged", "--first-plan", str(paths[0]),
                                 "--second-plan", str(paths[1])], capture_output=True, text=True)
        assert result.returncode == 0, result.stderr
        return json.loads(result.stdout)["converged"]
    return run


def test_an_empty_second_plan_converges(converged):
    assert converged(FIRST, _plan([], [])) is True


def test_only_the_ownership_of_created_non_storable_resources_differs_converges(converged):
    assert converged(FIRST, _second(_adopt(V1), _adopt(V2))) is True


def test_ownership_plus_any_other_field_still_fails(converged):
    assert converged(FIRST, _second(_adopt(V1, [{"path": "/spec/hole_nm", "before": 300000, "after": 400000}]),
                                    _adopt(V2))) is False


def test_a_storable_family_with_an_ownership_diff_still_fails(converged):
    first = _plan([_op(TEXT, "create", [{"path": "/spec", "before": None, "after": {}}])], [])
    assert converged(first, _second(_adopt(TEXT, reason="exact approval tuple is absent"))) is False


def test_a_non_storable_adopt_of_a_resource_the_apply_did_not_create_still_fails(converged):
    first = _plan([_op(V1, "create", [{"path": "/spec", "before": None, "after": {}}])], [])
    assert converged(first, _second(_adopt(V1), _adopt(V2))) is False


def test_any_other_operation_or_blocker_still_fails(converged):
    update = _op(V1, "update", [{"path": "/spec/hole_nm", "before": 300000, "after": 400000}])
    assert converged(FIRST, _plan([update], [])) is False
    op, blocker = _adopt(V1)
    assert converged(FIRST, _plan([op], [])) is False
    assert converged(FIRST, _plan([op], [blocker, _blocked(_op(V2, "create", []), "writer not promoted")])) is False
    reverse = _op(V1, "adopt", [{"path": "/ownership", "before": "managed", "after": "observe"}])
    assert converged(FIRST, _plan([reverse], [_blocked(reverse, NOT_STORABLE)])) is False


# H256 readback: a route the apply wrote may come back snapped or re-cut by Altium within DragToleranceNm.
ROUTE = "pcb/route/n-3v3"


def _track(start: list[int], end: list[int]) -> dict:
    return {"kind": "track", "layer": "TOP", "net": "+3V3", "width_nm": 254000, "start_nm": start, "end_nm": end}


def _route_update(remove: list[dict], add: list[dict]) -> dict:
    op = _op(ROUTE, "update", [{"path": "/segments", "before": len(remove), "after": len(add),
                                "removed": len(remove), "added": len(add)}])
    op["route_delta"] = {"remove_members": deepcopy(remove), "add_members": deepcopy(add), "modified": []}
    return op


ROUTED_FIRST = _plan([*FIRST["operations"], _route_update([_track([0, 0], [1_000_000, 0])],
                                                          [_track([0, 0], [2_000_000, 0])])], [])


@pytest.mark.parametrize("shift, expected", [(0, True), (20_000, True), (50_000, True), (50_001, False), (120_000, False)])
def test_a_written_route_converges_only_within_drag_tolerance(converged, shift, expected):
    drift = _route_update([_track([0, 0], [2_000_000, 0])], [_track([0, 0], [2_000_000 + shift, 0])])
    if shift == 0:
        drift["route_delta"]["add_members"] = [_track([2_000_000, 0], [0, 0])]  # reversed ends, same copper
    assert converged(ROUTED_FIRST, _plan([drift], [])) is expected


def test_a_route_drift_needs_a_route_write_in_the_first_plan(converged):
    drift = _route_update([_track([0, 0], [2_000_000, 0])], [_track([0, 0], [2_010_000, 0])])
    assert converged(FIRST, _plan([drift], [])) is False


def test_a_route_drift_with_its_own_blocker_or_twice_fails(converged):
    drift = _route_update([_track([0, 0], [2_000_000, 0])], [_track([0, 0], [2_010_000, 0])])
    assert converged(ROUTED_FIRST, _plan([drift], [_blocked(drift, "ROUTE: something")])) is False
    assert converged(ROUTED_FIRST, _plan([drift, deepcopy(drift)], [])) is False


def test_a_route_drift_and_a_not_storable_adopt_converge_together(converged):
    drift = _route_update([_track([0, 0], [2_000_000, 0])], [_track([0, 0], [2_010_000, 0])])
    op, blocker = _adopt(V1)
    assert converged(ROUTED_FIRST, _plan([drift, op], [blocker])) is True


# CHURN-4 twin parity (ROUTEW1D): a collinear re-split and an n:m re-cut of the written copper converge in both twins.
L_SHAPE = [_track([0, 0], [1_000_000, 0]), _track([1_000_000, 0], [1_000_000, 1_000_000])]


@pytest.mark.parametrize("add, expected", [
    ([_track([0, 0], [400_000, 0]), _track([400_000, 0], [1_000_000, 0]),
      _track([1_000_000, 1_000_000], [1_000_000, 0])], True),  # collinear re-split, one end reversed
    ([_track([0, 0], [600_000, 0]), _track([600_000, 0], [1_000_000, 30_000]),
      _track([1_000_000, 30_000], [1_000_000, 1_000_000])], True),  # n:m re-cut of the corner, 30 um off
    ([_track([0, 0], [600_000, 0]), _track([600_000, 0], [1_000_000, 80_000]),
      _track([1_000_000, 80_000], [1_000_000, 1_000_000])], False),  # n:m re-cut 80 um off: beyond DragToleranceNm
])
def test_a_written_route_re_cut_n_to_m_converges_in_both_twins(converged, add, expected):
    first = _plan([*FIRST["operations"], _route_update([_track([0, 0], [1_000_000, 0])], L_SHAPE)], [])
    assert converged(first, _plan([_route_update(L_SHAPE, add)], [])) is expected


APPROVAL_ABSENT = "exact approval tuple is absent"


def test_a_converged_route_drift_with_its_own_approval_absent_blocker_converges(converged):
    # ROUTEWLIVE2 cf7470c4: the second plan is built without the approval ledger (it binds the pre-mutation root),
    # so the electrical-risk route update that drifted back to the same copper carries its own approval blocker.
    drift = _route_update([_track([0, 0], [2_000_000, 0])], [_track([2_000_000, 0], [0, 0])])
    assert converged(ROUTED_FIRST, _plan([drift], [_blocked(drift, APPROVAL_ABSENT)])) is True
    op, blocker = _adopt(V1)
    assert converged(ROUTED_FIRST, _plan([drift, op], [_blocked(drift, APPROVAL_ABSENT), blocker])) is True


def test_the_approval_absent_exemption_is_exact(converged):
    drift = _route_update([_track([0, 0], [2_000_000, 0])], [_track([0, 0], [2_010_000, 0])])
    far = _route_update([_track([0, 0], [2_000_000, 0])], [_track([0, 0], [2_120_000, 0])])
    assert converged(ROUTED_FIRST, _plan([far], [_blocked(far, APPROVAL_ABSENT)])) is False  # drift not converged
    other = _blocked(drift, APPROVAL_ABSENT)
    other["route_delta"]["add_members"] = [_track([0, 0], [3_000_000, 0])]  # not this operation's blocker
    assert converged(ROUTED_FIRST, _plan([drift], [other])) is False
    twice = _blocked(drift, APPROVAL_ABSENT)
    assert converged(ROUTED_FIRST, _plan([drift], [twice, deepcopy(twice)])) is False
    coded = _blocked(drift, APPROVAL_ABSENT)
    coded["code"] = "X"
    assert converged(ROUTED_FIRST, _plan([drift], [coded])) is False
    text = _op(TEXT, "update", [{"path": "/spec/x_nm", "before": 1, "after": 2}])
    assert converged(ROUTED_FIRST, _plan([drift, text], [_blocked(text, APPROVAL_ABSENT)])) is False
    op, _ = _adopt(V1)
    assert converged(ROUTED_FIRST, _plan([drift, op], [_blocked(drift, APPROVAL_ABSENT)])) is False  # adopt unblocked


# CONVOWN1 (ATNMLIVE1 570ee185): an UPDATE of a family that cannot store ownership (document origin, spec managed)
# re-exports as observe, so the second plan's only residue is the ADOPT_NOT_STORABLE adopt; that converges as for a create.
DOC = "pcb/document/main"
DOC_NOT_STORABLE = NOT_STORABLE.replace("resource_type=via-profile", "resource_type=document")
DOC_FIRST = _plan([_op(DOC, "update", [{"path": "/spec/coordinate_origin_nm", "before": [0, 0],
                                        "after": [25400000, 12700000]}])], [])


def test_an_update_whose_only_residue_is_the_not_storable_ownership_adopt_converges(converged):
    assert converged(DOC_FIRST, _second(_adopt(DOC, reason=DOC_NOT_STORABLE))) is True
    first = _plan([*DOC_FIRST["operations"], *FIRST["operations"][:1]], [])
    assert converged(first, _second(_adopt(DOC, reason=DOC_NOT_STORABLE), _adopt(V1))) is True


def test_the_updated_ownership_exemption_is_exact(converged):
    origin = {"path": "/spec/coordinate_origin_nm", "before": [0, 0], "after": [25400000, 12700000]}
    assert converged(DOC_FIRST, _second(_adopt(DOC, [origin], reason=DOC_NOT_STORABLE))) is False
    op, _ = _adopt(DOC, reason=DOC_NOT_STORABLE)
    assert converged(DOC_FIRST, _plan([op], [])) is False
    assert converged(DOC_FIRST, _second(_adopt(DOC, reason="exact approval tuple is absent"))) is False
    assert converged(DOC_FIRST, _second(_adopt(DOC, reason=DOC_NOT_STORABLE), _adopt(DOC, reason=DOC_NOT_STORABLE))) is False
    adopted_first = _plan([_op(DOC, "adopt", [OWNERSHIP])], [])
    assert converged(adopted_first, _second(_adopt(DOC, reason=DOC_NOT_STORABLE))) is False
    coded = _blocked(op, DOC_NOT_STORABLE)
    coded["code"] = "X"
    assert converged(DOC_FIRST, _plan([op], [coded])) is False
    assert converged(DOC_FIRST, _plan([_op(DOC, "update", [origin])], [])) is False
