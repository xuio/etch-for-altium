"""REMOVE-RESET2: no caller removes violation objects and then resets the error markers.

SAVEREOPEN1B found live that IPCB_Board.RemovePCBObject on the violation objects of a large DRC pass, followed by the
native PCB:ResetAllErrorMarkers, faults in ADVPCB.DLL (access violation, or E_UNEXPECTED at the next CloseDocument);
the native reset alone drops the violation objects. SAVEREOPEN1/1C moved the guard DRC, the pre-save clear and the
maintenance reset to PcbActions.ResetViolations; this unit moves the rest (pcb.drc, the collision pass, the render
cleanup, the component-state capture) and removes the explicit removal helper. design.pcb.copper.apply gets a
rollback canary (fault_after "drc") so the byte-exact rollback after the guard DRC can be proven live.
"""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _read(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def test_no_plugin_file_removes_violation_objects_explicitly():
    offenders = [path.name for path in PLUGIN.glob("*.cs") if "ClearTransientViolations" in path.read_text(encoding="utf-8")]
    assert offenders == [], f"explicit violation removal left in {offenders}"


def test_error_marker_reset_runs_only_through_the_native_reset_path():
    # ResetErrorMarkers is the raw native dispatch; callers go through ResetViolations (count, modified flag kept),
    # except the pre-save clear, which counts and resets itself (SAVEREOPEN1B).
    callers = sorted(path.name for path in PLUGIN.glob("*.cs") if re.search(r"PcbActions\.ResetErrorMarkers\(", path.read_text(encoding="utf-8")))
    assert callers == ["PcbPreSave.cs"], callers


def test_pcb_drc_resets_prior_violations_natively_before_both_passes():
    text = _read("PcbActions.cs")
    drc = text[text.index("internal static object RunDrc("):]
    assert "clearedPriorViolationCount = ResetViolations(client, path);" in drc
    fallback = drc[drc.index("if (mainPassMayCover)"):]
    assert fallback.index("ResetViolations(client, path);") < fallback.index("RunCollisionPass();") < fallback.index("RunMainPass();")


def test_collision_pass_resets_its_own_markers_natively():
    text = _read("PcbCollisionActions.cs")
    body = text[text.index("internal static (object Result, bool? Passed) CollisionPass("):]
    params = body[body.index("CollisionPass("):]
    assert "IClient client" in params[:params.index(")")], "the collision pass needs the client for the native reset"
    final = body[body.rindex("finally { PcbActions.ResetViolations(client, path); }") - 2000:]
    assert "DRC_OPTIONS_RESTORE_FAILED" in final
    assert "PcbCollisionActions.CollisionPass(client, server, board, path" in _read("PcbActions.cs")


def test_render_cleanup_uses_the_native_reset():
    style = _read("RenderStyle.cs")
    cleanup = style[style.index("PcbActions.ResetViolations(client, path);") - 600:]
    assert "var modifiedBefore = document?.GetModified() ?? true;" in cleanup
    assert cleanup.index("PcbActions.ResetViolations(client, path);") < cleanup.index("document!.SetModified(false);")


def test_component_state_capture_resets_natively_before_and_after_the_drc():
    text = _read("PcbComponentStateActions.cs")
    before = text.index("var clearedBeforeCapture = PcbActions.ResetViolations(client, nativePath);")
    drc = text.index("PcbActions.RunDrc(client", before)
    after = text.index("var clearedAfterEvidence = PcbActions.ResetViolations(client, nativePath);", drc)
    assert before < drc < after


def test_copper_apply_rollback_canary_after_the_guard_drc():
    text = _read("PcbCopperApplyActions.cs")
    assert 'JsonFields.String(parameters, "fault_after")' in text
    # the param must pass the unknown-field guard, or the canary is refused before it can fire
    only = text[text.index('JsonFields.Only(parameters, "design.pcb.copper.apply params"'):]
    assert '"fault_after"' in only[:only.index(";")]
    assert "COPPER_FAULT_AFTER_INVALID" in text
    drc_after = text.index('PcbTopologyActions.DrcRows(client, context.Path, "copper-after")')
    fault = text.index('if (fault == "drc")', drc_after)
    injected = text.index('"INJECTED_FAULT"', fault)
    rollback = text.index('PcbTopologyActions.Rollback(client, context.Path, backup, error, "COPPER_APPLY_ROLLED_BACK")')
    assert drc_after < fault < injected < rollback, "the canary fires after the after-pass DRC, inside the rolled-back try"
    # the canary needs the guard DRC: drc false + fault_after is refused before any document work
    refusal = text.index("COPPER_FAULT_AFTER_INVALID")
    assert refusal < text.index("PcbTopologyActions.Open(client, parameters, true)")


def test_copper_apply_canary_is_registered():
    from etch_for_altium.etch_errors import CODES  # noqa: PLC0415
    from etch_for_altium.etch_mcp_capabilities import ACTIONS  # noqa: PLC0415

    assert "COPPER_FAULT_AFTER_INVALID" in CODES
    assert ACTIONS["design.pcb.copper.apply"]["params"]["fault_after"] == "value"
