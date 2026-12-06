"""A job sent while Altium is still starting waits in the queue until Altium's main window is up, instead of running on the
UI thread during Altium's start (the first library render failed with EDITOR_CANVAS_NOT_FOUND). AltiumStartupCore via
ProviderDataCli recheck-math, plus the dispatcher wiring."""
from __future__ import annotations

from pathlib import Path

from test_recheck_math_core import run

ROOT = Path(__file__).resolve().parents[1]
DISPATCHER = ROOT / "native/managed-plugin/src/Etch.Plugin/MainThreadDispatcher.cs"

# What the VM showed after an Altium start: the listener opens while only the start-up window is up; the main window
# (class TDocumentForm, the editor frame) follows about 5 s later.
STARTING = [["TApplication", 0, 0], ["TSideShadowForm", 753, 46], ["TStartUpWindow", 320, 234]]
READY = [["TDocumentForm", 1686, 1334], ["TApplication", 0, 0]]


def test_main_window_ready_only_after_the_start_up_window(tmp_path):
    assert run(tmp_path, op="main-window-ready", windows=STARTING) == {"ready": False}
    assert run(tmp_path, op="main-window-ready", windows=READY) == {"ready": True}
    assert run(tmp_path, op="main-window-ready", windows=READY + [["TStartUpWindow", 320, 234]]) == {"ready": False}
    assert run(tmp_path, op="main-window-ready", windows=[["TDocumentForm", 300, 200]]) == {"ready": False}
    assert run(tmp_path, op="main-window-ready", windows=[]) == {"ready": False}


def test_dispatcher_starts_no_job_before_the_main_window_and_is_bounded():
    source = DISPATCHER.read_text(encoding="utf-8")
    ready = source[source.index("private bool NativeDispatchReady"):source.index("internal MainThreadDispatcher(")]
    assert "&& AltiumStarted;" in ready
    assert "AltiumStartupCore.MainWindowReady(NativeWindowProbe.VisibleTopWindows())" in ready
    assert "AltiumStartupCore.MainWindowTimeoutMs" in ready and "_altiumStarted = true" in ready
    sample = source[source.index("internal void SampleUiState("):]
    assert sample.index("SampleAltiumStarted();") < sample.index("GetProcessControl")
    drain = source[source.index("internal void DrainOne()"):]
    assert drain.index("!NativeDispatchReady") < drain.index("_queue.TryDequeue")
