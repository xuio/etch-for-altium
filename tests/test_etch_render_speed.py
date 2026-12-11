"""Faster library render and model preview: three frames per footprint instead of four (the fit's last frame seeds
the capture), the one-frame 2D fit with a fallback, a pooled frame buffer with
a fast equality hash, selection writes only where they change, a frozen screen during PcbLib renders, a state-major
model preview, a reused inspect and parallel preview downloads.

The C# test tool (native/managed-plugin/tools/RenderSpeedTests) runs the plugin's exact RenderSpeedCore.cs; the
static checks pin the wiring in the renderer; the client check runs the preview download against a fake bridge."""
from __future__ import annotations

import os
import re
import shutil
import subprocess
import threading
import time
from pathlib import Path

import pytest

from etch_for_altium import etch_daily, etch_model
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin"
SRC = PLUGIN / "src/Etch.Plugin"
TOOL = PLUGIN / "tools/RenderSpeedTests/RenderSpeedTests.csproj"
ENV = {**os.environ, "DOTNET_ROLL_FORWARD": "Major"}


def _read(name: str) -> str:
    return (SRC / name).read_text(encoding="utf-8")


def _body(text: str, signature: str, lines: int = 80) -> str:
    start = text.index(signature)
    return "\n".join(text[start:].splitlines()[:lines])


@pytest.fixture(scope="module")
def cases() -> set[str]:
    if not shutil.which("dotnet"):
        pytest.skip("the render speed cases require dotnet")
    with tool_lock(TOOL):
        result = subprocess.run(["dotnet", "run", "--project", str(TOOL), "--configuration", "Release", "--verbosity", "quiet"],
                                capture_output=True, text=True, timeout=600, env=ENV)
    lines = result.stdout.splitlines()
    assert any(line.endswith(" 0 failed") for line in lines), result.stdout[-4000:] + result.stderr[-2000:]
    assert result.returncode == 0, result.stdout[-4000:] + result.stderr[-2000:]
    return {line[5:] for line in lines if line.startswith("PASS ")}


@pytest.mark.parametrize("case", [
    "frame hash: XXH64 reference vectors",
    "frame hash: identical frames hash equal",
    "frame hash: a one-bit change anywhere changes the hash",
    "frame hash: order matters (swapped pixels differ)",
    "frame hash: length matters",
    "frame hash: tagged as a non-cryptographic equality hash",
    "frame hash: a 6.4 MB frame hashes in under 25 ms",
    "pool: a returned buffer is reused",
    "pool: keeps at most its capacity, discards the rest",
    "pool: the same item is never pooled twice",
    "pool: a size change allocates and drops the wrong-sized items",
    "pool: capacity 0 never keeps anything",
    "capture: without a seed two identical new frames are needed",
    "capture: a seed equal to the first new frame is stable after one frame",
    "capture: a seed that differs falls back to the two-frame rule",
    "capture: only consecutive identical frames count",
    "capture: a seed is confirmed only by the first new frame",
    "fit: margins are 5 % with a 24 px floor",
    "fit: a well-framed foreground is accepted in one frame",
    "fit: foreground on the left margin falls back",
    "fit: foreground on the right margin falls back",
    "fit: foreground on the top or bottom margin falls back",
    "fit: the exact margin edge is inside",
    "fit: no foreground falls back",
    "fit: the one-frame fit aims at the refit's fill (86.4 %)",
    "fit: one-frame scale fills the limiting axis",
    "fit: one-frame scale shrinks content wider than the image",
    "fit: content at the one-frame fill keeps the pixel margins (slack for paint overhang)",
    "fit: empty content leaves the zoom alone",
    "fit: a footprint at the one-frame fill is not underfilled",
    "fit: a footprint at 59 % fill is underfilled and refits",
    "fit: the underfill limit sits near 75 % fill",
    "selection: only selected children are written when remembered",
    "selection: clear writes only what is selected now",
    "selection: nothing selected means nothing to refresh",
    "selection: a second visit records nothing",
    "selection: restore selects again only what was selected before",
    "selection: a second restore writes nothing",
    "selection: one failing restore does not stop the others",
    "schedule: each state is applied once in the 3D pass",
    "schedule: every state captures all views, in request order, once",
    "schedule: 24 states x 2 views need 48 applies (view-major needed 72)",
    "schedule: no 3D view means no 3D pass",
    "inspect cache: a byte-identical file (same sha256) reuses the row",
    "inspect cache: every lookup returns a fresh object",
    "inspect cache: another hash or footprint misses",
    "inspect cache: bounded, the oldest entry goes first",
])
def test_render_speed_core(cases: set[str], case: str) -> None:
    assert case in cases


# ---------------------------------------------------------------- static wiring in the renderer

def test_frames_use_the_pool_and_the_equality_hash() -> None:
    render = _read("RenderActions.cs")
    frame = _body(render, "private static PcbFrame RenderPcbFrame(", 40)
    assert "FrameBitmaps.Rent(" in frame and "new Bitmap(width, height, PixelFormat.Format32bppRgb)" in frame
    assert 'Prof.Span("frame.alloc_clear")' in frame and 'Prof.Span("frame.render_to_dc")' in frame
    hashing = _body(render, "private static PcbFrame HashNativeFrame(", 30)
    assert 'Prof.Span("frame.copy_hash")' in hashing and "FrameHash.Of(pixels)" in hashing and "PixelBuffers.Rent(" in hashing
    assert "HashBytes(pixels)" not in render, "frame stability must not pay for SHA-256"
    # the saved PNG keeps its SHA-256
    capture = _body(render, "private static PendingCapture CaptureStablePcbPending(", 60)
    assert "var fileHash = HashBytes(bytes);" in capture
    assert "var fileHash = HashBytes(bytes);" in _body(render, "private static PendingCapture EncodeOnLane(", 40)
    # the bounds scan reads the frame's own pixel copy: no second copy out of the bitmap
    bounds = _body(render, "private static PixelBounds? TryFindRenderedObjectBounds(", 6)
    assert "frame.Pixels" in bounds and "LockBits" not in bounds


def test_capture_is_seeded_by_the_untouched_fit_frame() -> None:
    render = _read("RenderActions.cs")
    assert "string? seedFrameHash = null" in _body(render, "private static CaptureResult CaptureStablePcb(", 3)
    capture = _body(render, "private static PendingCapture CaptureStablePcbPending(", 30)
    assert "new StableFrameTracker(seedFrameHash)" in capture
    assert "var restored = QuietGate.BeforeVisualWork();" in capture and "seedFrameHash = null;" in capture
    fit = _body(render, "private static string? ApplyVerifiedPixelFit(", 25)
    assert "return frameHash;   // the camera is untouched since this frame" in fit
    library = _body(render, "private static object RenderPcbLib(", 220)
    assert library.count("camera, null, seed, deferEncode: true)") == 2
    states = _body(render, "internal static List<(string Id, JsonArray Captures)> RenderPcbLibStates(", 120)
    assert "seed: seed" in states


def test_optimistic_fit_and_its_fallback() -> None:
    render = _read("RenderActions.cs")
    fit = _body(render, "private static string? PrepareVerifiedPixelFit2D(", 35)
    optimistic, underfill, fallback = fit.index("RenderMarginVerifiedFrame("), fit.index("FitMargins.Underfilled("), fit.index("pose.Zoom * 0.50")
    assert optimistic < underfill < fallback, "the one-frame fit comes first, an underfilled frame refits, the back-off refit is the fallback"
    assert 'JobPhases.Count("fit.underfill");' in fit
    check = _body(render, "int width, int height, out PixelBounds? foreground)", 25)
    assert "var before = lastPcbFrameHash;" in check and "Environment.TickCount64 + 120" in check
    assert "InsideFitMargins(" in check
    fit2d = _body(render, "private static void ApplyLibraryFit2D(", 20)
    assert "ApplyBoundsFit2D(board, lx, ly, hx, hy, targetWidth, targetHeight);" in fit2d and "FitMargins.OneFrameScale(" in fit2d
    # the cache version changes with the framing
    assert 'RenderCacheVersion = "native-render-v19-' in render


def test_model_preview_fits_every_state_in_2d_and_runs_state_major() -> None:
    states = _body(_read("RenderActions.cs"), "internal static List<(string Id, JsonArray Captures)> RenderPcbLibStates(", 120)
    # the 3D cameras start from the 2D pixel fit's frame, so it runs even without a 2d capture (framing as before)
    assert "var seed = PrepareVerifiedPixelFit2D(graphical, nativeGraphical, destinationRect, sourceRect, width, height);" in states
    assert "RenderSchedule.StateMajor(states.Count, threeDViews)" in states
    assert 'Prof.Span("render.pcblib_states")' in states


def test_selection_scope_writes_only_changes() -> None:
    render = _read("RenderActions.cs")
    scope = _body(render, "private sealed class PcbLibSelectionScope", 70)
    assert "SelectionLedger<PCB.IPCB_Primitive>" in scope and "ledger.ClearIfSelected(" in scope
    assert "if (changed)\n                Refresh();" in scope
    assert "if (ledger.Restore(IsSelected, SetSelected) > 0)" in scope
    select = _body(render, "private static PCB.IPCB_LibComponent SelectFootprint(", 12)
    assert select.index("selection?.Remember(component);") < select.index("SetState_CurrentComponent")


def test_library_render_freezes_the_screen_and_thaws_before_visual_work() -> None:
    render = _read("RenderActions.cs")
    library = _body(render, "private static object RenderPcbLib(", 90)
    assert "using var frozen = new FrozenScreenScope(editorView);" in library and "var editorView = PcbEditorViewWindow(client);" in library
    states = _body(render, "internal static List<(string Id, JsonArray Captures)> RenderPcbLibStates(", 40)
    assert "new FrozenScreenScope(editorView)" in states
    # never the main window: the etch panel (progress bar, ETA) must keep painting
    assert "new FrozenScreenScope(AutomationModule.MainWindowHandle)" not in render
    view = _body(render, "private static IntPtr PcbEditorViewWindow(", 10)
    assert 'EditorCanvasOf(client, "pcblib").Handle' in view and "AutomationModule.MainWindowHandle ? IntPtr.Zero" in view
    assert "FrozenScreenScope.ThawActive();" in _body(render, "private static void RunProcess(", 6)
    assert "FrozenScreenScope.ThawActive();" in _body(render, "private static CaptureResult CaptureStable(IClient client,", 6)
    assert "FrozenScreenScope.ThawActive();" in _body(render, "private static byte[] Capture(Rectangle source, int width, int height)", 5)


def test_model_preview_reuses_the_inspect_of_identical_bytes() -> None:
    preview = _read("LibraryModelPreview.cs")
    assert "InspectComponent(client, copy, component, Hash(copy))" in preview
    inspect = _body(preview, "private static JsonObject InspectComponent(", 12)
    assert "InspectedRows.TryGet(sha256, component, out var cached)" in inspect
    actions = _read("LibraryModelActions.cs")
    assert "!export && includePads && PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path) is null ? Hash(path) : null" in actions
    assert "if (loadedSha is not null && loadedSha == sourceSha)" in actions


def test_new_spans_are_literal_names() -> None:
    names = set(re.findall(r'Prof\.Span\("([a-z0-9_.:]+)"', "".join(_read(name) for name in ("RenderActions.cs", "LibraryModelPreview.cs", "WorkspaceActions.cs"))))
    for name in ("frame.alloc_clear", "frame.render_to_dc", "frame.copy_hash", "pcblib.open", "pcblib.hash", "pcblib.select",
                 "pcblib.clear_active", "pcblib.selection_restore", "render.fit2d_bounds", "render.display_scope_setup",
                 "render.display_scope_restore", "render.viewport_setup", "render.viewport_restore", "render.pcblib_states",
                 "model.inspect_component", "model.open_live", "model.live_set", "model.live_probe", "model.copy_library",
                 "document.open_show_or_hide", "document.set_shown", "document.end_load"):
        assert name in names, name
    docs = (ROOT / "docs/PROFILING.md").read_text(encoding="utf-8")
    for name in ("frame.render_to_dc", "pcblib.select", "model.live_set", "document.open_show_or_hide"):
        assert f"`{name}`" in docs, name


def test_worker_compiles_the_render_core() -> None:
    worker = (PLUGIN / "src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert 'Include="..\\Etch.Plugin\\RenderSpeedCore.cs"' in worker


# ---------------------------------------------------------------- client: preview downloads run concurrently

class _Bridge:
    def __init__(self) -> None:
        self.calls: list[str] = []
        self.active = 0
        self.peak = 0
        self.lock = threading.Lock()

    def call(self, action, params):
        self.calls.append(action)
        if action == "library.model_transform.inspect":
            return {"components": [{"pads": [], "models": [{"body_unique_id": "b", "transform": {
                "origin_mm": [0, 0], "rotation_deg": 0, "model_rotation_deg": [0, 0, 0], "model_dz_mm": 0, "standoff_height_mm": 0}}]}]}
        assert action == "library.model_transform.preview"
        previews = [{"id": f"c{index}", "transform": params["transforms"][0]["transform"], "measurements": {},
                     "captures": [{"view": view, "path": rf"C:\x\c{index}-{view}.png", "sha256": "0" * 64} for view in ("front", "top")]}
                    for index in range(4)]
        return {"previews": previews, "receipt_path": r"C:\x\r.json", "current_transform": {}, "pads_bounds_mm": None,
                "courtyard_bounds_mm": None}

    def download_artifact(self, native, digest, destination):
        with self.lock:
            self.active += 1
            self.peak = max(self.peak, self.active)
        time.sleep(0.05)
        Path(destination).write_bytes(b"png")
        with self.lock:
            self.active -= 1


def test_preview_stages_once_and_downloads_in_parallel(monkeypatch, tmp_path) -> None:
    staged = type("Staged", (), {"native": r"C:\Etch\slot\lib.PcbLib", "sha256": "1" * 64})()
    stages = []
    monkeypatch.setattr(etch_model, "_stage", lambda bridge, library: stages.append(library) or (None, staged))
    monkeypatch.setattr(etch_model, "annotate", lambda *args, **kwargs: {})
    monkeypatch.setattr(etch_model, "contact_sheets", lambda *args, **kwargs: [])
    bridge = _Bridge()
    result = etch_model.preview(bridge, tmp_path / "lib.PcbLib", "FP", tmp_path, lambda message: None,
                                candidates=[{"id": "a", "fields": {"model_dz_mm": 0.1}}], views=["front", "top"])
    assert len(stages) == 1, "the preview's own inspect reuses the staged library"
    assert bridge.calls == ["library.model_transform.inspect", "library.model_transform.preview"]
    assert bridge.peak > 1 and etch_daily.DOWNLOAD_WORKERS > 1
    assert all(Path(path).is_file() for row in result["previews"] for path in row["captures"].values())


def test_library_png_encode_runs_off_the_ui_thread() -> None:
    render = _read("RenderActions.cs")
    lane = _body(render, "private static PendingCapture EncodeOnLane(", 55)
    # UI thread: pixel copy detached, bitmap back to its pool via the frame's Dispose; the lane encodes and hashes
    assert "frame.DetachPixels()" in lane and "RenderOutputWrites.Encode(() =>" in lane
    assert "EncodePngPixels(pixels, stride, width, height, dpiX, dpiY)" in lane and "PixelBuffers.Return(pixels);" in lane
    # the batch's first deferred PNG is encoded both ways and must match byte for byte
    assert "Interlocked.Exchange(ref verifyNextDeferredEncode, 0) == 1 ? EncodePng(frame.Bitmap) : null" in lane
    assert '"RENDER_PNG_ENCODE_MISMATCH"' in lane and "check.AsSpan().SequenceEqual(bytes)" in lane
    assert "pending.Fail(error);" in lane and "throw;   // the lane fails the job at its flush" in lane
    encode = _body(render, "private static byte[] EncodePngPixels(", 20)
    assert "PixelFormat.Format32bppRgb" in encode and "bitmap.SetResolution(dpiX, dpiY);" in encode and "ImageFormat.Png" in encode
    capture = _body(render, "private static PendingCapture CaptureStablePcbPending(", 60)
    # a cold verification needs the fresh bitmap: that capture still encodes on the UI thread
    assert "if (deferEncode && !ColdExpectedHashes.ContainsKey(path))" in capture
    library = _body(render, "private static object RenderPcbLib(", 280)
    assert library.count("deferEncode: true") == 2
    assert "Interlocked.Exchange(ref verifyNextDeferredEncode, 1);" in library
    assert "captures[index] = pending.Join();" in library
    assert "try { RenderOutputWrites.Flush(); }" in library[library.index("captures[index] = pending.Join();"):][:500]
    assert library.index("captures[index] = pending.Join();") < library.index('"render.complete"')
    assert "SameImage(twoDCapture, capture)" in library
    core = (PLUGIN / "src/Etch.Plugin/SpeedCore.cs").read_text(encoding="utf-8")
    assert "Encodes = new(maxItems: 16, maxBytes: 64L * 1024 * 1024)" in core
