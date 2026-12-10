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
