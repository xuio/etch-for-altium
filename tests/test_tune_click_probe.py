"""Offline guards for the probe-only tuning click route (TUNE-RE10, owner go H221; probe branch only, never merged)."""
from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
CLICK = (PLUGIN / "TuneClick.cs").read_text()
RUN = CLICK[CLICK.index("internal static object Run("):CLICK.index("object Done(")]


def test_edit_refuses_without_lock_before_opening_anything():
    lock = RUN.index("RequireBoardLock(lockLane);")
    assert 'if (mode == "edit")\n            RequireBoardLock(lockLane);' in RUN
    assert lock < RUN.index("PcbTopologyActions.Open(") < RUN.index("new CanvasInput(")
    body = CLICK[CLICK.index("internal static void RequireBoardLock("):CLICK.index("static void FailClosedOnModal(")]
    assert body.count('throw new ApiException(409, "TUNE_CLICK_LOCK_REQUIRED"') == 2
    assert "FOREGROUND RELEASE " in body and "TakeLast(30)" in body


def test_edit_runs_under_the_foreground_lease_with_real_cursor_input():
    assert "ForegroundLease.ShowDocument(client, context.Document);" in RUN
    assert RUN.index("ForegroundLease.ShowDocument(") < RUN.index("new CanvasInput(")
    assert "new CanvasInput(main, CanvasInput.ResolveCanvas(main), CanvasTransport.SystemInput)" in RUN
    assert "CanvasTransport.WindowMessages" not in CLICK


def test_unknown_modal_fails_closed_after_every_step():
    assert 'void Step(string name, Action act) { act(); Pump(300); FailClosedOnModal(modalsBefore, name);' in RUN
    body = CLICK[CLICK.index("static void FailClosedOnModal("):CLICK.index("static ushort Vk(")]
    assert 'throw new ApiException(409, "TUNE_CLICK_UNKNOWN_MODAL"' in body
    # a modal is never answered: no clicks or keys inside the modal check
    assert "Click(" not in body and "Key(" not in body and "PostMessage" not in CLICK


def test_input_target_is_allow_listed_to_the_properties_panel():
    assert 'if (!IsInside(target, panel.Value))' in RUN and '"TUNE_CLICK_TARGET_NOT_ALLOWED"' in RUN
    assert RUN.index("IsInside(target, panel.Value)") < RUN.index("new CanvasInput(")
    assert 'internal const string PanelCaption = "Properties";' in CLICK


def test_never_saves_and_rolls_back():
    assert "Save" not in CLICK.replace("TUNE_PROBE_NO_SAVE", "").replace("without save", "").replace("Never saves", "")
    assert CLICK.count("PcbTopologyActions.Rollback(") == 2
