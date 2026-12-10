"""Job progress: the plugin model (JobProgressCore.cs / JobProgress.cs, cases run by the EtchAccessTests tool in
test_etch_pause_access_log.py), its wiring (dispatcher, worker, job status route, panel, the long actions), and the
client side (etch_progress: the CLI line on a TTY, plain lines when piped, nothing with --json; the self test's
family ETA; the MCP etch_job description)."""
from __future__ import annotations

import io
import json
import re
from pathlib import Path
from types import SimpleNamespace

import pytest

from etch_for_altium import etch_progress, managed_bridge
from etch_for_altium.managed_bridge import ManagedBridge

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src/Etch.Plugin"
WORKER = ROOT / "native/managed-plugin/src/Etch.Worker"
FIELDS = ["label", "done", "total", "rate", "eta_s", "elapsed_s", "stalled", "queue_ahead"]


def _read(path: Path) -> str:
    return path.read_text(encoding="utf-8")


def _body(source: str, signature: str, lines: int = 80) -> str:
    start = source.index(signature)
    return "\n".join(source[start:].splitlines()[:lines])


RUNNING = {"id": "a" * 32, "action": "render.library", "status": "running",
           "progress": {"label": "Rendering R1", "done": 12, "total": 40, "rate": 2.5, "eta_s": 130,
                        "elapsed_s": 42, "stalled": False, "queue_ahead": None}}


# ---------------------------------------------------------------- wiring (static)

# Action -> (file, function signature, the reporter call it must contain). The worker's ReportActivity also feeds
# progress, so the actions that already report activity (render.library, library.refresh/state.plan/import/apply,
# outjob.run, release.run, component rule check, project.review, visual.inspect, model preview, ECO) count too.
WIRED = {
    "library.inspect (PcbLib)": ("LibraryActions.cs", "private static object InspectPcbLib(", "JobProgress.Report(index, footprintCount"),
    "library.inspect (SchLib)": ("LibraryActions.cs", "InspectSchLib(string path", "JobProgress.Report(symbolsRead++, null"),
    "library.schdoc_symbols.inspect": ("LibraryActions.cs", "internal static object InspectSchDocSymbols(", "JobProgress.Report(documentIndex++, documentCount"),
    "bulk.execute": ("ManagedActions.cs", "ExecuteBulk(IClient", "batch.Step(index, values.Length, action)"),
    "change_set.apply": ("ChangeSetActions.cs", "internal static object Apply(IClient", "batch.Step(results.Count, ordered.Count"),
    "pcb.drc": ("PcbActions.cs", "internal static object RunDrc(", "JobProgress.Phase("),
    "design.check": ("DesignCheckActions.cs", "internal static object Check(", "JobProgress.Phase("),
    "schematic.check": ("SchematicStateActions.cs", "internal static object Check(", "JobProgress.Phase("),
    "design.pcb.census": ("PcbCensusActions.cs", "internal static object Inspect(", "JobProgress.Phase("),
    "library.transfer.apply": ("LibraryTransferActions.cs", "internal static object Apply(", "JobProgress.Phase("),
    "library.release.prepare": ("LibraryReleaseActions.cs", "internal static object Prepare(", "JobProgress.Report(staged++"),
    "library.release.publish": ("LibraryReleaseActions.cs", "internal static object Publish(", "JobProgress.Report(checkedEntries++"),
    "render.library (activity)": ("RenderActions.cs", "Starting native PcbLib render batch", "AutomationModule.ReportActivity(\"render.capture\""),
    "library.refresh (activity)": ("LibraryStateActions.cs", "library.refresh.cache-hit", "AutomationModule.ReportActivity(\"library.refresh.component\""),
    "outjob.run (activity)": ("OutJobActions.cs", "outjob.native-dispatch", "AutomationModule.ReportActivity("),
}

# design.draftsman.drawing.apply: every step after the per-operation loop reports itself (DRAFT-STALL: a 600 s gap
# after "4/4 add_item" named no step). Signature -> the steps that must follow it, in order.
DRAFTSMAN_STEPS = {
    "internal static object Apply(IClient client": ["open_project", "readback", "receipt", "close_project"],
    "private static JsonArray Mutate(IClient client, Input input, JsonArray operations, int faultAfter)\n    {":
        ["open", "open_pcb", "update_board", "finish_items", "snap_dimensions", "save", "close"],
}


@pytest.mark.parametrize("signature", sorted(DRAFTSMAN_STEPS))
def test_draftsman_apply_reports_every_step(signature):
    source = _read(SRC / "DraftsmanDrawingActions.cs")
    body = source[source.index(signature):]
    body = body[:body.index("\n    }\n") + 6]
    steps = re.findall(r'Step\("([a-z_]+)"', body)
    assert steps == DRAFTSMAN_STEPS[signature], steps
    helper = _body(source, "private static void Step(string step, string message)", 1)
    assert 'AutomationModule.ReportActivity("draftsman." + step, "Draftsman: " + message)' in helper


def test_host_keeps_a_per_job_activity_trail():
    dispatcher = _body(_read(SRC / "MainThreadDispatcher.cs"), "private void RunJob(", 260)
    assert "Trail = JobActivityLog.Start(job.Id)," in dispatcher
    assert "job.Progress?.Trail?.End(finalOutcome);" in dispatcher
    core = _read(SRC / "JobProgressCore.cs")
    assert "Trail?.Observe(kind, label, done, total);" in _body(core, "internal void Sink(int kind", 4)
    assert "internal const int MaxLines = 500;" in core and "internal const int MaxLabelChars = 200;" in core
    log = _read(SRC / "JobErrorLog.cs")
    assert 'internal const string Pattern = "job-*-activity.jsonl";' in log
    assert "Prune(Folder, DateTime.UtcNow, JobActivityLog.Pattern)" in log
    append = _body(log, "internal static void Append(string folder", 20)
    assert "FileAttributes.ReparsePoint" in append and "FileMode.Append" in append


@pytest.mark.parametrize("name", sorted(WIRED))
def test_wired_action_calls_the_reporter(name):
    file, signature, call = WIRED[name]
    body = _body(_read(SRC / file), signature, lines=200)
    assert call in body, f"{name}: {call} not found after {signature} in {file}"


def test_worker_activity_feeds_job_progress():
    worker = _read(WORKER / "WorkerAutomationModule.cs")
    assert "JobProgress.FromActivity(phase, message, completed, total);" in _body(worker, "internal static void ReportActivity(", 8)
    host = _read(SRC / "AutomationModule.cs")
    assert "JobProgress.FromActivity(phase, message, completed, total);" in _body(host, "internal static void ReportActivity(", 6)
    csproj = _read(WORKER / "Etch.Worker.csproj")
    assert 'Include="..\\Etch.Plugin\\JobProgress.cs"' in csproj and 'Include="..\\Etch.Plugin\\JobProgressCore.cs"' in csproj
    entry = _read(WORKER / "WorkerEntry.cs")
    assert "public void AttachProgress(object? sink) => Etch.Plugin.JobProgress.Attach(sink as Action<int, string?, double, double>);" in entry


def test_dispatcher_attaches_and_detaches_the_sink():
    dispatcher = _read(SRC / "MainThreadDispatcher.cs")
    drain = _body(dispatcher, "private void RunJob(", 260)
    # The tracker repaints the panel and wakes the job's push stream (and its coalesced followers' streams).
    assert "job.Progress = new JobProgressTracker" in drain and "JobProgressPublished?.Invoke();" in drain
    assert "job.Changes.Bump();" in drain
    assert "JobProgress.Attach(job.Progress.Sink);" in drain
    assert "finally { JobProgress.Attach(null);" in drain
    host = _read(SRC / "ReloadableWorkerHost.cs")
    execute = _body(host, "internal static object Execute(string action", 30)
    assert 'worker.Invoke("AttachProgress", (object?)JobProgress.Current)' in execute
    assert 'worker.Invoke("AttachProgress", (object?)null)' in execute


def test_reporting_never_throws_into_the_action():
    facade = _read(SRC / "JobProgress.cs")
    send = _body(facade, "private static void Send(", 10)
    assert "try { sink(kind, label, done, total); }" in send and "catch (Exception) { }" in send
    core = _read(SRC / "JobProgressCore.cs")
    assert "internal const double PublishIntervalSeconds = 0.25;" in core
    assert "internal const int MinSamplesForEta = 3;" in core and "internal const double MinSpanForEtaSeconds = 2.0;" in core


def test_job_status_route_carries_progress():
    http = _read(SRC / "ManagedHttpHost.cs")
    assert http.count("progress = ProgressView(job)") == 2   # full and compact job views
    view = _body(http, "private static System.Text.Json.Nodes.JsonObject? ProgressView(", 12)
    assert "JobProgressApi.View(" in view and "catch (Exception) { return null; }" in view
    core = _read(SRC / "JobProgressCore.cs")
    fields = re.search(r'internal static readonly string\[\] Fields = \[(.*?)\];', core).group(1)
    assert [field.strip().strip('"') for field in fields.split(",")] == FIELDS
    openapi_runtime = _body(http, "internal static class OpenApiDocument", 80)
    for field in FIELDS:
        assert f'["{field}"]' in openapi_runtime
    generated = json.loads((ROOT / "generated/openapi.json").read_text(encoding="utf-8"))
    schema = generated["components"]["schemas"]["JobProgress"]
    assert schema["required"] == FIELDS and sorted(schema["properties"]) == sorted(FIELDS)
    job = generated["paths"]["/v1/jobs/{job_id}"]["get"]["responses"]["200"]["content"]["application/json"]["schema"]
    assert job == {"$ref": "#/components/schemas/Job"}


def test_panel_running_section():
    panel = _read(SRC / "EtchStatusPanel.cs")
    assert "private readonly EtchRunningSection _running = new();" in panel
    assert "Controls.Add(_running.Section);" in panel and "_running.RefreshRows();" in panel
    running = _read(SRC / "EtchPanelProgress.cs")
    assert "ProgressBar" not in running             # flat owner-drawn bar, not the WinForms 3D control
    assert "MainThreadDispatcher.JobProgressPublished ??= OnProgressPublished;" in running
    assert "Math.Min(queued.Length, JobProgressRows.MaxQueuedRows)" in running   # a burst shows 3 queued rows + the count
    assert "internal const int MaxQueuedRows = 3;" in _read(SRC / "JobProgressCore.cs")
    hook = _body(running, "private static void OnProgressPublished()", 20)
    assert "view.InvokeRequired" in hook and "IsReallyVisible(" in hook
    for banned in ("Clipboard", "Process.Start", "Application.DoEvents"):
        assert banned not in running and banned not in _read(SRC / "JobProgressCore.cs") and banned not in _read(SRC / "JobProgress.cs")


# ---------------------------------------------------------------- CLI rendering

def test_format_eta_matches_the_panel_wording():
    assert etch_progress.format_eta(3) == "almost done"
    assert etch_progress.format_eta(31) == "about 35 s left"
    assert etch_progress.format_eta(130) == "about 2 min left"
    assert etch_progress.format_eta(3700) == "about 1 h 2 min left"
    assert etch_progress.format_eta(None) == "" and etch_progress.format_eta(-2) == ""
    assert etch_progress.format_elapsed(65) == "1:05" and etch_progress.format_elapsed(3725) == "1:02:05"


def test_line_with_bar_count_label_and_eta():
    text = etch_progress.line(RUNNING, RUNNING["progress"])
    assert text == "render.library  [#######.................]  12 / 40  Rendering R1  0:42, about 2 min left"


def test_unknown_total_gives_an_indeterminate_bar_and_the_count():
    progress = {**RUNNING["progress"], "total": None, "eta_s": None, "done": 7}
    text = etch_progress.line(RUNNING, progress)
    assert "<" in text and "7 done" in text and "left" not in text


def test_stalled_and_queued_lines():
    assert "waiting" in etch_progress.line(RUNNING, {**RUNNING["progress"], "stalled": True, "eta_s": None})
    queued = {"action": "library.refresh", "status": "queued", "progress": {"label": "queued (2 ahead)"}}
    assert etch_progress.line(queued, queued["progress"]) == "library.refresh queued (2 ahead)"


def test_tty_redraws_one_line_and_clears_it():
    stream = io.StringIO()
    display = etch_progress.JobProgressDisplay(stream=stream, tty=True)
    display(RUNNING, 1.0)
    display({**RUNNING, "progress": {**RUNNING["progress"], "done": 13}}, 2.0)
    display.finish()
    out = stream.getvalue()
    assert "\n" not in out and out.count("\r") >= 3 and "13 / 40" in out
    assert out.endswith("\r") and out.rstrip("\r").endswith(" ")   # cleared with spaces


def test_piped_prints_plain_lines_on_change_only():
    stream = io.StringIO()
    clock = iter([0.0, 1.0, 2.0, 20.0]).__next__
    display = etch_progress.JobProgressDisplay(stream=stream, tty=False, clock=clock)
    display(RUNNING, 0)                                                     # first: printed
    display(RUNNING, 1)                                                     # same step, 1 s later: quiet
    display({**RUNNING, "progress": {**RUNNING["progress"], "label": "Rendering R2"}}, 2)   # new label: printed
    display({**RUNNING, "progress": {**RUNNING["progress"], "label": "Rendering R2"}}, 20)  # 18 s later: printed
    lines = stream.getvalue().splitlines()
    assert len(lines) == 3 and all(line.startswith("etch: progress render.library  12 / 40") for line in lines)
    assert "\r" not in stream.getvalue() and "[" not in stream.getvalue()


def test_older_host_without_progress_uses_the_activity_fallback_on_a_tty_only():
    calls = []
    job = {"action": "x", "status": "running"}
    etch_progress.JobProgressDisplay(stream=io.StringIO(), tty=True, fallback=lambda j, e: calls.append(e))(job, 3.0)
    etch_progress.JobProgressDisplay(stream=io.StringIO(), tty=False, fallback=lambda j, e: calls.append(e))(job, 4.0)
    assert calls == [3.0]


def test_display_never_raises():
    class Broken(io.StringIO):
        def write(self, *_):
            raise OSError("closed")
    display = etch_progress.JobProgressDisplay(stream=Broken(), tty=True)
    display(RUNNING, 1.0)
    display.finish()


def _cli_bridge(monkeypatch, *, json_flag: bool, tty: bool):
    from etch_for_altium import etch_cli, etch_daily, etch_snapshot
    monkeypatch.setattr(etch_snapshot, "refuse_live", lambda *a, **k: None)
    monkeypatch.setattr(etch_daily, "configured_bridge", lambda *a, **k: ManagedBridge("http://127.0.0.1:1", "t"))
    monkeypatch.setattr(etch_cli, "_warn_version_mismatch", lambda *a, **k: None)
    monkeypatch.setattr(etch_cli.sys.stderr, "isatty", lambda: tty, raising=False)
    return etch_cli._bridge(SimpleNamespace(json=json_flag, command="call", wait_timeout=None, detach=False))


def test_cli_installs_the_display_unless_json(monkeypatch):
    assert _cli_bridge(monkeypatch, json_flag=True, tty=True).on_poll is None
    piped = _cli_bridge(monkeypatch, json_flag=False, tty=False).on_poll
    assert isinstance(piped, etch_progress.JobProgressDisplay) and piped.fallback is None
    tty = _cli_bridge(monkeypatch, json_flag=False, tty=True).on_poll
    assert isinstance(tty, etch_progress.JobProgressDisplay) and tty.fallback is not None


def test_wait_job_polls_about_once_a_second_with_a_display_and_clears_it(monkeypatch):
    seen, waits = [], []

    class Display:
        finished = False

        def __call__(self, job, elapsed):
            seen.append(job["progress"]["done"])

        def finish(self):
            Display.finished = True

    replies = iter([{**RUNNING, "progress": {**RUNNING["progress"], "done": n}} for n in (1, 2)] + [{"id": "a" * 32, "status": "succeeded"}])
    bridge = ManagedBridge("http://127.0.0.1:1", "t", on_poll=Display(), poll_initial_s=0, poll_max_s=0, wait_timeout_s=None)
    monkeypatch.setattr(ManagedBridge, "get_job", lambda self, job_id, compact=False, wait_ms=0: (waits.append(wait_ms), next(replies))[1])
    assert bridge.wait_job("a" * 32)["status"] == "succeeded"
    assert seen == [1, 2] and Display.finished
    assert all(wait <= managed_bridge.PROGRESS_POLL_S * 1000 for wait in waits)


# ---------------------------------------------------------------- self test + MCP

def test_family_eta_text():
    times = iter([0.0, 60.0])
    eta = etch_progress.FamilyEta(5, clock=lambda: next(times))
    eta.step_done()
    eta.step_done()
    assert eta.text() == "[2/5, about 2 min left]"


def test_self_test_lines_carry_the_family_count():
    source = (ROOT / "src/etch_for_altium/etch_upgrade.py").read_text(encoding="utf-8")
    assert source.count("{eta.text()}") == 3 and "eta = FamilyEta(len(plan))" in source


def test_mcp_job_status_mentions_progress_and_passes_it_through():
    source = (ROOT / "src/etch_for_altium/mcp_server.py").read_text(encoding="utf-8")
    assert re.search(r'"name": "etch_job", "description": "[^"]*progress \{label, done, total, rate, eta_s', source)
    assert '"etch_job": lambda: self._job_tool(arguments)' in source
    assert "        if wait <= 0:\n            return self.bridge.get_job(job_id)\n" in source   # the host's object, unchanged
