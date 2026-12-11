"""Speed features: pipelining (completion lane, render output writes), automatic batching and coalescing of read jobs,
push instead of poll (job stream, keep-alive), quiet Altium during batch writes and engine warm-up at Altium start.

The C# test tool (native/managed-plugin/tools/SpeedTests) runs the plugin's exact SpeedCore.cs; the client side runs
against small local HTTP servers; the static checks pin the wiring in the host."""
from __future__ import annotations

import json
import os
import shutil
import socket
import subprocess
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import pytest

from etch_for_altium import managed_bridge
from etch_for_altium.managed_bridge import ManagedBridge
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin"
SRC = PLUGIN / "src/Etch.Plugin"
TOOL = PLUGIN / "tools/SpeedTests/SpeedTests.csproj"
ENV = {**os.environ, "DOTNET_ROLL_FORWARD": "Major"}
JOB = "a" * 32


def _read(name: str) -> str:
    return (SRC / name).read_text(encoding="utf-8")


@pytest.fixture(scope="module")
def cases() -> set[str]:
    if not shutil.which("dotnet"):
        pytest.skip("the speed core cases require dotnet")
    with tool_lock(TOOL):
        result = subprocess.run(["dotnet", "run", "--project", str(TOOL), "--configuration", "Release", "--verbosity", "quiet"],
                                capture_output=True, text=True, timeout=600, env=ENV)
    lines = result.stdout.splitlines()
    assert any(line.endswith(" 0 failed") for line in lines), result.stdout[-4000:] + result.stderr[-2000:]
    assert result.returncode == 0, result.stdout[-4000:] + result.stderr[-2000:]
    return {line[5:] for line in lines if line.startswith("PASS ")}


@pytest.mark.parametrize("case", [
    "pipeline: items run in submission order",
    "pipeline: idle after flush (no lingering consumer)",
    "pipeline: back-pressure blocks the producer at the bound",
    "pipeline: the byte bound blocks too (memory stays bounded)",
    "pipeline: a failure is re-thrown on the caller's thread at flush",
    "pipeline: later items still run after a failure",
    "pipeline: WaitFor waits for its own output only",
    "pipeline: WaitFor re-throws the write error of that output",
    "pipeline: output bytes identical to the inline writes (golden)",
    "encode lane: WaitFor waits for the encode and its write",
    "encode lane: flush leaves every output on disk, bytes identical to inline",
    "encode lane: an encode error fails the flush (the job)",
    "coalesce: same action and params (any member order) share a key",
    "coalesce: different params never merge",
    "coalesce: different actions never merge",
    "coalesce: writes are never coalesced",
    "coalesce: self-test jobs are never coalesced",
    "coalesce: UI and plugin actions are never coalesced",
    "coalesce: different access mode never merges",
    "coalesce: never across a document change (epoch)",
    "batch: a write never joins a batch",
    "batch: the visit ends at the budget",
    "batch: a long job still yields (its visit ends right after it)",
    "batch: small reads share visits (fewer UI visits than jobs)",
    "batch: the write runs alone in its visit",
    "batch: every visit stays within budget plus one job",
    "batch: queue order is kept",
    "signal: a waiter wakes on the next change",
    "signal: no change answers false at the timeout",
    "signal: plugin shutdown cancels a waiter",
    "sse: event framing",
    "sse: a payload stays on one data line",
    "quiet: restored when the action throws (reverse order), the action's error kept",
    "quiet: a step that fails to enter is skipped and never exited",
    "quiet: a restore error never stops the other restores and is never thrown",
    "quiet policy: bulk with a render step stays loud",
    "quiet policy: never for reads",
    "quiet policy: never for jobs that render or capture",
    "quiet policy: server.json switch off",
    "quiet gate: a capture or dialog restores screen updates before it runs",
    "quiet gate: restore happens once (the job's finally is then a no-op)",
    "quiet gate: a new job never inherits an open scope",
    "warm-up: switch off never runs",
    "warm-up: waits until Altium has been idle for 3 s (busy restarts the wait)",
    "warm-up: runs once per session",
    "warm-up: the engines are PCB, schematic and 3D",
])
def test_speed_core(cases: set[str], case: str) -> None:
    assert case in cases


# ---------------------------------------------------------------- client: push stream with polling fallback

class _Host:
    """A tiny plugin stand-in: GET /v1/jobs/{id} and (optionally) GET /v1/jobs/{id}/stream."""

    def __init__(self, stream: str = "ok"):
        self.stream = stream            # ok | missing | broken
        self.connections = 0
        self.paths: list[str] = []
        self.polls = 0
        host = self

        class Handler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def setup(self):
                host.connections += 1
                super().setup()

            def log_message(self, *args):  # noqa: D401
                pass

            def _json(self, status: int, value: dict) -> None:
                body = json.dumps(value).encode()
                self.send_response(status)
                self.send_header("Content-Type", "application/json; charset=utf-8")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def do_GET(self):  # noqa: N802
                host.paths.append(self.path)
                path = self.path.split("?")[0]
                if path.endswith("/stream"):
                    if host.stream == "missing":
                        self._json(400, {"error": {"code": "JOB_ID_INVALID", "message": "bad id"}})
                        return
                    self.send_response(200)
                    self.send_header("Content-Type", "text/event-stream; charset=utf-8")
                    self.send_header("Connection", "close")
                    self.end_headers()
                    self.wfile.write(b"retry: 1000\n\n")
                    self.wfile.write(b'event: progress\nid: 2\ndata: {"id": "%s", "status": "running", "progress": {"done": 1, "total": 2}}\n\n' % JOB.encode())
                    self.wfile.write(b": keep-alive\n\n")
                    if host.stream == "broken":
                        self.wfile.flush()
                        return
                    self.wfile.write(b'event: done\nid: 3\ndata: {"id": "%s", "status": "succeeded", "result": {"via": "stream"}}\n\n' % JOB.encode())
                    self.wfile.flush()
                    return
                if path.startswith("/v1/jobs/"):
                    host.polls += 1
                    done = host.polls >= 3
                    self._json(200, {"id": JOB, "status": "succeeded" if done else "running",
                                     "result": {"via": "poll"} if done else None,
                                     "stream": None if done else f"/v1/jobs/{JOB}/stream"})
                    return
                self._json(200, {"ok": True, "path": path})

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.url = f"http://127.0.0.1:{self.server.server_address[1]}"
        threading.Thread(target=self.server.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True).start()

    def close(self) -> None:
        self.server.shutdown()
        self.server.server_close()


@pytest.fixture
def host_factory():
    made: list[_Host] = []

    def make(**options) -> _Host:
        host = _Host(**options)
        made.append(host)
        return host
    yield make
    managed_bridge._keepalive_idle_reset()
    for host in made:
        host.close()
        managed_bridge._STREAM_UNSUPPORTED.discard(host.url)


def test_wait_uses_the_push_stream_and_reports_progress(host_factory) -> None:
    host = host_factory()
    seen: list[dict] = []
    bridge = ManagedBridge(host.url, "t" * 32, on_poll=lambda job, elapsed: seen.append(job), wait_timeout_s=30)
    job = bridge.wait_job(JOB)
    assert job["result"] == {"via": "stream"}
    assert any(item.get("progress", {}).get("done") == 1 for item in seen)
    assert host.polls == 1                                   # one status read, then the stream answered
    assert any(path.endswith("/stream") for path in host.paths)


def test_wait_falls_back_to_polling_on_an_older_host(host_factory) -> None:
    host = host_factory(stream="missing")
    job = ManagedBridge(host.url, "t" * 32, wait_timeout_s=30, poll_initial_s=0.01, poll_max_s=0.01).wait_job(JOB)
    assert job["result"] == {"via": "poll"}
    assert host.url in managed_bridge._STREAM_UNSUPPORTED     # this process stops asking that host


def test_a_stream_that_ends_early_falls_back_to_polling(host_factory) -> None:
    host = host_factory(stream="broken")
    job = ManagedBridge(host.url, "t" * 32, wait_timeout_s=30, poll_initial_s=0.01, poll_max_s=0.01).wait_job(JOB)
    assert job["status"] == "succeeded"
    assert host.url not in managed_bridge._STREAM_UNSUPPORTED


def test_push_can_be_switched_off(host_factory) -> None:
    host = host_factory()
    job = ManagedBridge(host.url, "t" * 32, push=False, wait_timeout_s=30, poll_initial_s=0.01, poll_max_s=0.01).wait_job(JOB)
    assert job["result"] == {"via": "poll"}
    assert not any(path.endswith("/stream") for path in host.paths)


def test_client_reuses_one_connection(host_factory, monkeypatch) -> None:
    monkeypatch.delenv("ETCH_KEEPALIVE", raising=False)
    host = host_factory()
    bridge = ManagedBridge(host.url, "t" * 32)
    for _ in range(5):
        assert bridge.capabilities()["ok"] is True
    assert host.connections == 1


def test_keepalive_can_be_switched_off(host_factory, monkeypatch) -> None:
    monkeypatch.setenv("ETCH_KEEPALIVE", "0")
    host = host_factory()
    bridge = ManagedBridge(host.url, "t" * 32)
    for _ in range(3):
        bridge.capabilities()
    assert host.connections == 3


def test_keepalive_recovers_when_the_host_closed_the_connection(host_factory, monkeypatch) -> None:
    monkeypatch.delenv("ETCH_KEEPALIVE", raising=False)
    first = host_factory()
    bridge = ManagedBridge(first.url, "t" * 32)
    bridge.capabilities()
    for entries in managed_bridge._keepalive_pool().values():   # the host dropped its idle keep-alive connection
        for connection, _, _ in entries:
            connection.sock.shutdown(socket.SHUT_RDWR)
    assert bridge.capabilities()["ok"] is True                  # a GET is retried once on a fresh connection


# ---------------------------------------------------------------- host wiring (static)

def test_dispatcher_wiring() -> None:
    source = _read("MainThreadDispatcher.cs")
    assert "DrainBudget.Continue(ran, visit.Elapsed, lastWasRead, IsRead(next), DrainBudget.Default)" in source
    assert "SampleUiState(force: true);" in source                       # popup/depth re-check before every extra job
    assert "_completions.Enqueue(() => Complete(job, followers, finalOutcome, result, mutating, milliseconds, preserved, starts));" in source
    assert "JobCoalesceCore.Key(request.Action, request.Params, capability.Mutating, request.SelfTest is not null, clientHeader" in source
    assert "Interlocked.Increment(ref _documentEpoch)" in source
    assert "_dispatcher?.NoteDocumentChange();" in _read("AltiumNotifications.cs")   # state generation
    assert "!FailsOnNativeMessageErrors(job.Action)" in source[source.index("private static bool IsRead("):][:300]
    # Quiet mode lives in the worker around the action, restored in finally and before every capture or dialog.
    worker = (PLUGIN / "src/Etch.Worker/WorkerEntry.cs").read_text(encoding="utf-8")
    assert "Etch.Plugin.QuietAltium.Begin(" in worker and "finally { Etch.Plugin.QuietGate.Exit();" in worker
    render = _read("RenderActions.cs")
    for signature in ("CaptureResult CaptureStable(IClient client,", "PendingCapture CaptureStablePcbPending(", "CaptureResult CaptureStableSchComponent("):
        body = render[render.index("private static " + signature):][:800]
        assert "QuietGate.BeforeVisualWork();" in body, signature
    assert "QuietGate.BeforeVisualWork();" in _read("ActionDialogPolicy.cs")[_read("ActionDialogPolicy.cs").index("internal static Driver Start("):][:300]
    assert "QuietGate" not in (SRC / "EngineWarmUp.cs").read_text(encoding="utf-8")
    warm = (SRC / "EngineWarmUp.cs").read_text(encoding="utf-8")
    assert "OpenDocument" not in warm and "MessagesManager" not in warm and "AddMessage" not in warm   # no documents, no Messages
    # Per-job guarantees stay inside RunJob: pause, compat preflight, lease, lifecycle, access-log row.
    run = source[source.index("private void RunJob("):source.index("private void Complete(")]
    for needle in ("EtchPause.RequireJobAllowed", "AltiumCompat.Preflight", "DocumentLease.Acquire", "DocumentLifecycleSession.Begin", "JobProgress.Attach("):
        assert needle in run, needle
    complete = source[source.index("private void Complete("):]
    assert complete.index("JobJournal.Persist(job, outcome);") < complete.index("job.Status = outcome;")
    assert "AccessLog.RecordJob(follower, false, outcome, milliseconds);" in complete     # one row per caller


def test_render_writes_are_pipelined_and_flushed() -> None:
    render = _read("RenderActions.cs")
    assert render.count("RenderOutputWrites.WriteAllBytes(path, bytes);") == 3   # SchLib, PcbLib inline, PcbLib encode lane
    assert "HashFile(string path) { RenderOutputWrites.WaitFor(path); return Etch.ProviderData.FileSha256.Hex(path); }" in render
    worker = (PLUGIN / "src/Etch.Worker/WorkerEntry.cs").read_text(encoding="utf-8")
    assert "Etch.Plugin.RenderOutputWrites.Flush();   // a job answers only after its output files are on disk" in worker
    assert "SpeedCore.cs" in (PLUGIN / "src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")


def test_stream_route_and_switches() -> None:
    host = _read("ManagedHttpHost.cs")
    assert 'path.EndsWith("/stream", StringComparison.Ordinal)' in host
    assert '["/v1/jobs/{id}/stream"]' in host
    assert "await Task.Delay(20)" not in host                              # long poll waits on the change signal
    assert "warm_up = EngineWarmUp.Health()," in host
    config = _read("ServerConfig.cs")
    assert "bool WarmUpAtStart = true" in config and "bool QuietBatchWrites = true" in config
    assert "EngineWarmUp.Tick(client, _dispatcher);" in _read("AutomationModule.cs")
    assert "EngineWarmUp.PanelLine()" in _read("EtchStatusPanel.cs")


def test_doctor_warm_up_row() -> None:
    from etch_for_altium.etch_ops import warm_up_row
    assert warm_up_row({"enabled": False, "status": "off"})[0] == "ok"
    ok = warm_up_row({"enabled": True, "status": "done", "servers": [{"server": "PCB", "outcome": "started"}]})
    assert ok[:2] == ("ok", "warm-up") and "PCB started" in ok[2]
    assert warm_up_row({"enabled": True, "status": "failed", "servers": []})[0] == "warn"
