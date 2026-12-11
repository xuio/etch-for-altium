"""Review batch A (R1 + R3): local DRC checks the PcbDoc the project lists; DRC waivers match exactly and are part of
the reviewed copper plan."""
from __future__ import annotations

from unittest.mock import Mock

import pytest

from etch_for_altium import copper_apply, copper_ir, etch_daily, etch_ops
from test_copper_apply import DESIRED, setup


@pytest.fixture(autouse=True)
def isolated(tmp_path, monkeypatch):
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "config.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    monkeypatch.setenv("ETCH_STANDALONE", "1")
    monkeypatch.setenv("ETCH_REPLY_INLINE_MAX_BYTES", "32768")


ROOT = "C:\\w"
NATIVE = ROOT + "\\B.PrjPcb"
MAIN = ROOT + "\\pcb\\Main.PcbDoc"


def _local_project(tmp_path, monkeypatch, text, *, board=True, sibling=False):
    (tmp_path / "pcb").mkdir()
    if board:
        (tmp_path / "pcb" / "Main.PcbDoc").touch()
    if sibling:
        (tmp_path / "Obsolete.PcbDoc").touch()
    project = tmp_path / "B.PrjPcb"
    project.write_text(text)
    monkeypatch.setattr(etch_ops, "_native_project", lambda *args, **kwargs: (NATIVE, ROOT, tmp_path))
    monkeypatch.setattr(etch_daily, "slot_path", lambda settings, path:
                        ROOT + "\\" + str(path.relative_to(tmp_path)).replace("/", "\\"))
    seen = []

    def simulate(action, params, **kwargs):
        if action == "project.compile_diagnostics":
            return {"success": True, "messages": [], "violations": [], "violation_count": 0}
        if action == "project.inspect":
            return {"projects": [{"path": NATIVE, "documents": [{"path": MAIN}]}]}
        if action == "pcb.drc":
            seen.append(params["path"])
            return {"drc_passed": params["path"] != MAIN, "violations": []}
        raise AssertionError(action)

    bridge = Mock()
    bridge.call.side_effect = simulate
    return bridge, project, seen


@pytest.mark.parametrize("sibling", [False, True])
def test_local_drc_checks_the_board_listed_in_the_project(tmp_path, monkeypatch, sibling):
    bridge, project, seen = _local_project(tmp_path, monkeypatch, "[Document1]\nDocumentPath=pcb\\Main.PcbDoc\n",
                                           sibling=sibling)
    summary = etch_ops.check(bridge, Mock(), str(project), drc=True)
    assert (seen, summary["passed"]) == ([MAIN], False)


@pytest.mark.parametrize("board", [False, True])
def test_local_drc_without_a_listed_board_is_an_error(tmp_path, monkeypatch, board):
    # board=True: the project lists a missing PcbDoc; board=False: it lists none (a sibling exists either way).
    text = "[Document1]\nDocumentPath=pcb\\Gone.PcbDoc\n" if board else "[Document1]\nDocumentPath=A.SchDoc\n"
    bridge, project, seen = _local_project(tmp_path, monkeypatch, text, sibling=True)
    with pytest.raises(etch_daily.InputError) as caught:
        etch_ops.check(bridge, Mock(), str(project), drc=True)
    assert caught.value.code == ("FILE_NOT_FOUND" if board else "ARGUMENT_REQUIRED") and seen == []


WAIVER = {"rule": "Clearance", "object": "R1", "reason": "reviewed R1 only"}


def test_waiver_does_not_match_another_part():
    native = {"before": 0, "after": 1, "added_count": 1, "added": [{
        "rule": "Clearance", "descriptor": "Clearance between Pad R10-1 and Pad C2-1",
        "primitives": [{"component": "R10", "kind": "pad"}, {"component": "C2", "kind": "pad"}]}]}
    assert copper_apply.drc_report(native, [], [], "gate")["blocking_count"] == 1
    assert copper_apply.drc_report(native, [], [WAIVER], "gate")["blocking_count"] == 1


@pytest.mark.parametrize("obj, descriptor, components, expected", [
    ("R1", "Clearance between Pad R1-1 and Pad C2-1", ["R1", "C2"], True),
    ("R1", "Clearance between Pad R10-1 and Pad C2-1", ["R10", "C2"], False),
    ("R1", "Clearance between Pad R10-1 and Pad C2-1", [], False),       # no primitives: whole-token match only
    ("R1", "Clearance between Pad R1-1 and Track (1mm,2mm)", [], True),
    ("C2", "Clearance between Pad R1-1 and Pad C2-1", ["R1"], False),     # components present: exact only
    ("Clearance between Pad R1-1 and Pad C2-1", "Clearance between Pad R1-1 and Pad C2-1", ["R1", "C2"], True),
    ("*", "anything", [], True),
])
def test_accepted_object_matches_exactly(obj, descriptor, components, expected):
    assert copper_apply.accepted_object_matches(obj, descriptor, components) is expected


def test_new_waiver_requires_new_review(tmp_path):
    bridge, desired, last, plan = setup(tmp_path, DESIRED)
    desired["accepted_drc"] = [WAIVER]
    assert copper_ir.plan(desired, last, last)["plan_hash"] != plan["plan_hash"]
    with pytest.raises(copper_apply.CopperApplyError) as caught:
        copper_apply.apply(bridge, "C:/canary/b.PcbDoc", plan, plan["plan_hash"], desired,
                           last_applied=last, state_path=str(tmp_path / "state.json"),
                           work_dir=str(tmp_path / "work"), drc_mode="gate")
    assert caught.value.code == "PLAN_STALE" and caught.value.details["reason"] == "accepted_drc_changed"
