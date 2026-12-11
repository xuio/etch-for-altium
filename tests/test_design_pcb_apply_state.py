"""OWN-1C: design.pcb.apply keeps ownership of state-backed kinds (layer stack, rooms) in the project state file
(<project dir>/.etch/state.json) instead of "etch:" markers. The apply itself needs Altium, so these tests pin the
order of the state steps in the action source; the planner behaviour is covered by test_project_state.py."""

from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
ACTION = ROOT / "native/managed-plugin/src/Etch.Plugin/DesignPcbStateActions.cs"


def _source() -> str:
    return ACTION.read_text(encoding="utf-8")


def _apply() -> str:
    text = _source()
    start = text.index("internal static object Apply(IClient client")
    return text[start:text.index("private static (JsonObject Plan, JsonObject Request) Build(", start)]


def _only_list(text: str, label: str) -> str:
    match = re.search(r'JsonFields\.Only\(parameters, "' + re.escape(label) + r'"(.*?)\);', text, re.S)
    assert match, label
    return match.group(1)


def test_plan_and_apply_accept_state_path_and_import_state():
    text = _source()
    for label in ("design.pcb.plan params", "design.pcb.apply params"):
        fields = _only_list(text, label)
        assert '"state_path"' in fields and '"import_state"' in fields, label


def test_every_plan_build_uses_the_project_state():
    text = _source()
    build = text[text.index("private static (JsonObject Plan, JsonObject Request) Build("):text.index("private static InputsValue Inputs(")]
    calls = re.findall(r"DesignPlanCore\.BuildPcbPlan\((.*?)\)\)?[,;]", build, re.S)
    assert len(calls) == 3
    assert all("input.State" in call for call in calls), calls
    assert "ProjectStateCore.DefaultPath(" in text


def test_a_marked_board_without_state_is_refused_before_any_native_step():
    apply = _apply()
    refuse = apply.index("RefuseUnimportedState(freshPlan, input.StatePath);")
    assert refuse < apply.index("File.Copy(input.Path, backup, true)")
    assert refuse < apply.index('IClientHelper.OpenDocument(client, "PCB", input.Path)')
    text = ACTION.read_text(encoding="utf-8")
    helper = text[text.index("private static void RefuseUnimportedState("):]
    helper = helper[:helper.index("\n    }\n")]
    assert '"STATE_IMPORT_REQUIRED"' in helper and "import_required" in helper


def test_an_adopt_only_plan_writes_the_state_and_touches_no_altium_object():
    apply = _apply()
    state_only = apply.index("ProjectStateCore.StateOnly(freshPlan)")
    returned = apply.index('status = "state-only"', state_only)
    assert returned < apply.index("File.Copy(input.Path, backup, true)")
    assert returned < apply.index("IClientHelper.GetDocumentByPath(client, input.Path)")
    assert "ProjectStateCore.Write(" in apply[state_only:returned]
    assert "altium_object_model_touched = false" in apply[state_only:returned + 400]


def test_the_state_is_written_after_readback_and_restored_on_rollback():
    apply = _apply()
    converged = apply.index("DesignPlanCore.ConvergedAfterCreate(freshPlan, secondPlan)")
    pull = apply.index("PcbMirrorActions.Pull(")
    # The new state rows come from the read-back resources and feed the second plan.
    after = apply.index("ProjectStateCore.AfterApply(input.State, freshPlan, afterIndex, ", pull)
    assert after < apply.index("Build(input with { State = stateAfter", after)
    written = apply.index("ProjectStateCore.Write(", after)
    assert converged < written < apply.index("StampWrite(receiptPath, receipt)")
    catch = apply[apply.index("catch (Exception error)"):]
    assert "RestoreState(" in catch, "rollback must put the previous state bytes back"
    assert '["state"]' in apply and "state_path" in apply


def test_rooms_no_longer_write_an_etch_marker():
    text = _source()
    rooms = text[text.index("private static void ApplyRooms("):text.index("private static void ValidatePolygons(")]
    assert 'SetState_UniqueID("etch:"' not in rooms
