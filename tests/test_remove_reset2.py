"""REMOVE-RESET2: no caller removes violation objects and then resets the error markers.

SAVEREOPEN1B found live that IPCB_Board.RemovePCBObject on the violation objects of a large DRC pass, followed by the
native PCB:ResetAllErrorMarkers, faults in ADVPCB.DLL (access violation, or E_UNEXPECTED at the next CloseDocument);
the native reset alone drops the violation objects. SAVEREOPEN1/1C moved the guard DRC, the pre-save clear and the
maintenance reset to PcbActions.ResetViolations. REMOVE-RESET2D/2E then found the mix the other way round faulting too:
a DRC pass followed by the native reset in the same document session (pcb.drc's collision pass; render.document drc,
also on main). Ruled (main 11:06): every path that runs DRC clears with the remove-only ClearTransientViolations; the
native reset stays only where no DRC runs (pcb.maintenance reset-error-markers, the pre-save clear). design.pcb.copper.apply gets a
rollback canary (fault_after "drc") so the byte-exact rollback after the guard DRC can be proven live.
"""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _read(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def test_explicit_violation_removal_in_every_drc_running_caller():
    # REMOVE-RESET2D/2E: the native reset after a DRC pass faulted ADVPCB.DLL live (pcb.drc collision pass on a fresh
    # NODEMCU_ESP12 copy; render.document drc on Bench1, on main too), so every DRC-running caller removes only.
    users = sorted(path.name for path in PLUGIN.glob("*.cs") if "ClearTransientViolations(" in path.read_text(encoding="utf-8"))
    assert users == ["PcbActions.cs", "PcbCollisionActions.cs", "PcbComponentStateActions.cs", "PcbTopologyActions.cs", "RenderStyle.cs"], users


_METHOD = re.compile(r"^    (?:internal|private|public)(?: static)?(?: partial)? [^\n;=]*\(", re.M)
_DRC = ("RunDrc(", "DrcRows(", "CollisionPass(")
_RESET = ("ResetViolations(", "ResetErrorMarkers(", "ResetAllErrorMarkers")


def _methods(text: str):
    starts = [m.start() for m in _METHOD.finditer(text)] + [len(text)]
    return [text[a:b] for a, b in zip(starts, starts[1:])]


def test_no_drc_running_method_dispatches_the_native_reset():
    # The offline form of the ruling: a method that runs a DRC pass never reaches PCB:ResetAllErrorMarkers itself.
    offenders = []
    for path in sorted(PLUGIN.glob("*.cs")):
        for body in _methods(path.read_text(encoding="utf-8")):
            header = body.split("\n", 1)[0].strip()
            if any(d in body for d in _DRC) and any(r in body for r in _RESET):
                offenders.append(f"{path.name}: {header[:90]}")
    assert offenders == [], offenders


def test_native_reset_callers_run_no_drc():
    callers = sorted(path.name for path in PLUGIN.glob("*.cs") if "PcbActions.ResetViolations(" in path.read_text(encoding="utf-8"))
    assert callers == ["PcbAdvancedActions.cs"], callers
    text = _read("PcbAdvancedActions.cs")
    body = next(b for b in _methods(text) if "PcbActions.ResetViolations(" in b)
    assert '"reset-error-markers"' in body and not any(d in body for d in _DRC)


def test_error_marker_reset_runs_only_through_the_native_reset_path():
    # ResetErrorMarkers is the raw native dispatch; callers go through ResetViolations (count, modified flag kept),
    # except the pre-save clear, which counts and resets itself (SAVEREOPEN1B).
    callers = sorted(path.name for path in PLUGIN.glob("*.cs") if re.search(r"PcbActions\.ResetErrorMarkers\(", path.read_text(encoding="utf-8")))
    assert callers == ["PcbPreSave.cs"], callers


def _run_drc() -> str:
    text = _read("PcbActions.cs")
    return text[text.index("internal static object RunDrc("):text.index("private static object ViolationDetails(")]


def test_pcb_drc_clears_prior_violations_by_removal_only_before_both_passes():
    drc = _run_drc()
    assert "clearedPriorViolationCount = ClearTransientViolations(path);" in drc
    fallback = drc[drc.index("if (mainPassMayCover)"):]
    assert fallback.index("ClearTransientViolations(path);") < fallback.index("RunCollisionPass();") < fallback.index("RunMainPass();")
    # No native reset inside pcb.drc: mixing it with the collision pass's removal faulted ADVPCB.DLL.
    assert "ResetViolations(" not in drc and "ResetErrorMarkers(" not in drc and "ResetAllErrorMarkers" not in drc.split("authority =")[0]


def test_collision_pass_clears_its_own_markers_by_removal_only():
    text = _read("PcbCollisionActions.cs")
    body = text[text.index("internal static (object Result, bool? Passed) CollisionPass("):]
    final = body[body.rindex("finally { PcbActions.ClearTransientViolations(path); }") - 2000:]
    assert "DRC_OPTIONS_RESTORE_FAILED" in final
    assert "ResetViolations(" not in text and "ResetErrorMarkers(" not in text
    assert "PcbCollisionActions.CollisionPass(server, board, path" in _read("PcbActions.cs")


def test_render_cleanup_removes_only_after_its_drc():
    style = _read("RenderStyle.cs")
    cleanup = style[style.index("PcbActions.ClearTransientViolations(path);") - 600:]
    assert "var modifiedBefore = document?.GetModified() ?? true;" in cleanup
    assert cleanup.index("PcbActions.ClearTransientViolations(path);") < cleanup.index("document!.SetModified(false);")
    assert "ResetViolations(" not in style and "ResetErrorMarkers(" not in style


def test_component_state_capture_removes_only_before_and_after_the_drc():
    text = _read("PcbComponentStateActions.cs")
    before = text.index("var clearedBeforeCapture = PcbActions.ClearTransientViolations(nativePath);")
    drc = text.index("PcbActions.RunDrc(client", before)
    after = text.index("var clearedAfterEvidence = PcbActions.ClearTransientViolations(nativePath);", drc)
    assert before < drc < after
    assert "ResetViolations(" not in text and "ResetErrorMarkers(" not in text


def test_guard_drc_rows_remove_only_and_keep_the_modified_flag():
    text = _read("PcbTopologyActions.cs")
    body = text[text.index("internal static RouteApplyGuard.DrcRun DrcRows("):]
    body = body[:body.index("return new(rows, max, capped);")]
    assert "PcbActions.ClearTransientViolations(path);" in body
    assert body.index("GetModified()") < body.index("PcbActions.ClearTransientViolations(path);") < body.index("SetModified(")
    assert not any(r in body for r in _RESET)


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
    rollback = text.index('PcbTopologyActions.Rollback(client, context.Path, backup, error, "COPPER_APPLY_ROLLED_BACK", expectedSha256)')
    assert drc_after < fault < injected < rollback, "the canary fires after the after-pass DRC, inside the rolled-back try"
    # the canary needs the guard DRC: drc false + fault_after is refused before any document work
    refusal = text.index("COPPER_FAULT_AFTER_INVALID")
    assert refusal < text.index("PcbTopologyActions.Open(client, parameters, true)")


def test_copper_apply_canary_is_registered():
    from etch_for_altium.etch_errors import CODES  # noqa: PLC0415
    from etch_for_altium.etch_mcp_capabilities import ACTIONS  # noqa: PLC0415

    assert "COPPER_FAULT_AFTER_INVALID" in CODES
    assert ACTIONS["design.pcb.copper.apply"]["params"]["fault_after"] == "test-only"  # main ruling 11:4x: fault_* params are test-only
