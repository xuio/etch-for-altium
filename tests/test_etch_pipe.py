"""Incremental Messages capture, DRC spans and collision block from the main pass, and documents kept open for the
next queued job on the same document.

The C# test tool (native/managed-plugin/tools/PipeTests) runs the plugin's exact Altium-free cores
(MessageCaptureCore.cs, DocumentHandoffCore.cs, DrcCollisionCore.cs); the static checks pin the wiring in the host."""
from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
from pathlib import Path

import pytest
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin"
SRC = PLUGIN / "src"
TOOL = PLUGIN / "tools/PipeTests/PipeTests.csproj"
ENV = {**os.environ, "DOTNET_ROLL_FORWARD": "Major"}


def _read(name: str) -> str:
    return (SRC / name).read_text(encoding="utf-8")


def _method(source: str, signature: str) -> str:
    """The body of the method whose declaration contains `signature` (brace matched)."""
    start = source.index(signature)
    open_brace = source.index("{", start)
    depth = 0
    for index in range(open_brace, len(source)):
        depth += {"{": 1, "}": -1}.get(source[index], 0)
        if depth == 0:
            return source[open_brace:index + 1]
    raise AssertionError(signature)


@pytest.fixture(scope="module")
def cases() -> set[str]:
    if not shutil.which("dotnet"):
        pytest.skip("the pipe core cases require dotnet")
    with tool_lock(TOOL):
        result = subprocess.run(["dotnet", "run", "--project", str(TOOL), "--configuration", "Release", "--verbosity", "quiet"],
                                capture_output=True, text=True, timeout=600, env=ENV)
    lines = result.stdout.splitlines()
    assert any(line.endswith(" 0 failed") for line in lines), result.stdout[-4000:] + result.stderr[-2000:]
    assert result.returncode == 0, result.stdout[-4000:] + result.stderr[-2000:]
    return {line[5:] for line in lines if line.startswith("PASS ")}


@pytest.mark.parametrize("case", [
    "messages: more than 64 added rows with every row captured are not a capture truncation",
    "messages: more than 64 new errors with every row captured are all handed to the validation findings",
    "messages: added rows past the 5000-row window are a capture truncation",
    "messages: an unchanged panel reuses the snapshot (a few probe rows, no full read)",
    "messages: appended rows read only the new rows and give the full read's snapshot",
    "messages: incremental and full delta are equal (new errors for Messages-judged actions too)",
    "messages: a panel reset to the same count is a full read with the full read's delta",
    "messages: truncation at 5000 (the window slides) equals a full read",
    "messages: more than 5000 new rows read only the new window",
    "messages: a lower max level, a shorter panel or an earlier null row force a full read",
    "messages: random histories: incremental snapshots and deltas equal full reads",
    "messages: host-only actions skip the read (no delta, nothing needs attention)",
    "messages: the artifact is written only when messages changed (and the inline samples cannot hold it)",
    "messages: an unchanged panel skips the row comparison and gives the comparison's empty delta",
    "messages: any doubt about an unchanged panel runs the full comparison",
    "handoff: kept only when a job for the same document is queued",
    "handoff: the first queued job naming the document decides (a write next closes it)",
    "handoff: a failed job, a modified document or a job that is not an eligible read closes it",
    "handoff: a board with DRC violations goes only to a job that clears them first",
    "handoff: paths compare normalized and case-insensitively",
    "handoff: staleness is the file's content hash, not its length or time",
    "handoff: a kept document goes stale after 30 minutes or when its file is gone",
    "handoff: nothing stays kept once the queue for the document is empty",
    "drc: kind-24 rows of a text report are summed (electrical clearance rows are not)",
    "drc: kind-24 rows of an HTML report are summed",
    "drc: a report without a kind-24 row gives no count",
    "drc: the main pass may stand in only for as-authored rules, kind 24 in its set, violation objects on and an enabled rule",
    "drc: the main pass covered it only when not truncated, under the collision limit and both counts agree",
    "drc: violations sort by rule, object ids, descriptor and description, the same in every run and both collision paths",
    "drc: the order key leaves out the per-run name and id; equal keys keep their incoming order",
])
def test_pipe_core_case(cases: set[str], case: str) -> None:
    assert case in cases


# ---------------------------------------------------------------- Messages capture wiring

def test_host_only_list_is_the_dispatchers_own_switch() -> None:
    """The actions that skip the Messages read are exactly the arms the host answers itself (no worker, no Altium)."""
    dispatcher = _read("Etch.Plugin/MainThreadDispatcher.cs")
    switch = dispatcher[dispatcher.index("var result = job.Action switch"):]
    switch = switch[:switch.index("};")]
    arms = set(re.findall(r'"([a-z_.]+)" =>', switch))
    core = _read("Etch.Plugin/MessageCaptureCore.cs")
    listed = set(re.findall(r'"([a-z_.]+)"', core[core.index("HostOnlyActions ="):].split(";")[0]))
    assert arms == listed == {"system.worker.status", "system.worker.reload", "sync.mutation_guard.probe"}
    assert "_ => ReloadableWorkerHost.Execute(job.Action, SelfTestCanary.WithGrant(job.Action, job.Params, job.SelfTest), job.Id)" in switch


def test_dispatcher_reads_messages_incrementally_and_fully_for_judged_actions() -> None:
    run = _method(_read("Etch.Plugin/MainThreadDispatcher.cs"), "private void RunJob(")
    assert "var hostOnlyMessages = MessageCaptureCore.IsHostOnly(job.Action);" in run
    assert "var fullMessages = FailsOnNativeMessageErrors(job.Action);" in run
    assert "hostOnlyMessages ? null : AltiumMessageCapture.CaptureForJob(fullMessages)" in run
    assert ("messagesBefore is null ? AltiumMessageCapture.Skipped() : AltiumMessageCapture.Diff(messagesBefore, "
            "AltiumMessageCapture.CaptureForJob(fullMessages), job.Id)") in run
    assert "AltiumMessageCapture.Capture()" not in run
    capture = _read("Etch.Plugin/AltiumMessageCapture.cs")
    # Diagnostic actions keep the full read; only the job boundary remembers its snapshot.
    assert "internal static MessagePanelSnapshot Capture() => Read(full: true);" in capture
    assert "full || !boundary ? MessageCaptureCore.ReadFull(source) : MessageCaptureCore.ReadIncremental(source, s_last)" in capture
    assert "MessageCaptureCore.ShouldWriteArtifact(jobId, before, after, added.Count, delta)" in capture
    worker = (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert "MessageCaptureCore.cs" in worker and "DrcCollisionCore.cs" in worker


# ---------------------------------------------------------------- DRC

def test_drc_spans_and_main_pass_collision_block() -> None:
    drc = _method(_read("Etch.Plugin/PcbActions.cs"), "internal static object RunDrc(")
    for span in ("drc.open", "drc.hash", "drc.polygon_preflight", "drc.clear_violations", "drc.collision", "drc.main", "drc.readback"):
        assert f'"{span}"' in drc, span
    # The separate pass runs unless the main pass may cover it, and again (after a clear) when the main pass did not.
    assert "if (collisionCheck && !mainPassMayCover)" in drc
    fallback = drc[drc.index("if (mainPassMayCover)"):]
    assert fallback.index("ClearTransientViolations(path)") < fallback.index("RunCollisionPass();") < fallback.index("RunMainPass();")
    collision = _read("Etch.Plugin/PcbCollisionActions.cs")
    for span in ("drc.collision.configure", "drc.collision.run", "drc.collision.readback", "drc.collision.restore", "drc.collision.from_main_pass"):
        assert f'"{span}"' in collision, span
    assert 'source = "dedicated-pass"' in collision and 'source = "main-pass"' in collision
    rules = _read("Etch.Plugin/PcbRuleActions.cs")
    assert "PCB.IPCB_AbstractIteratorHelper.AddFilter_ObjectSet(iterator, new PCB.TObjectSet(new[] { id }))" in rules
    assert 'Environment.GetEnvironmentVariable("ETCH_FILTERED_ITERATORS") != "0"' in rules


# ---------------------------------------------------------------- documents kept for a queued job

def test_lifecycle_keeps_documents_only_through_the_handoff_rule() -> None:
    lifecycle = _read("Etch.Plugin/DocumentLifecycle.cs")
    begin = _method(lifecycle, "internal static DocumentLifecycleSession Begin(")
    assert begin.index("DocumentHandoff.Refresh(client, job, declared);") < begin.index("var initial = NativeDocuments(client);")
    finish = _method(lifecycle, "internal void Finish(")
    assert finish.count("DocumentHandoffCore.Keep(") == 2
    inherited = finish[finish.index("DocumentHandoff.Store.Find(initial.Path)"):]
    assert inherited.index("if (current.Modified)") < inherited.index("Close(initial.Path)")
    assert "!DocumentHandoff.Store.Holds(value.Path)" in finish   # a kept document is not "remained open"
    dispatcher = _read("Etch.Plugin/MainThreadDispatcher.cs")
    assert "DocumentHandoff.Queue = QueuedDocumentJobs;" in dispatcher
    assert "DocumentHandoff.Sweep(_client);" in _method(dispatcher, "internal void DrainOne(")


def test_kept_ownership_is_in_the_receipt_schema_and_core() -> None:
    schema = json.loads((ROOT / "schemas/document-lifecycle-report.schema.json").read_text(encoding="utf-8"))
    text = json.dumps(schema)
    assert "job-kept-open-for-next-queued-job" in text
    assert '"job-kept-open-for-next-queued-job"' in _read("Etch.ProviderData/DocumentLifecycleCore.cs")
    assert 'KeptOwnership = "job-kept-open-for-next-queued-job"' in _read("Etch.Plugin/DocumentHandoffCore.cs")


def test_profiling_doc_lists_the_new_spans() -> None:
    doc = (ROOT / "docs/PROFILING.md").read_text(encoding="utf-8")
    for name in ("drc.open", "drc.polygon_preflight", "drc.clear_violations", "drc.collision.configure", "drc.collision.run",
                 "drc.collision.readback", "drc.collision.restore", "drc.collision.from_main_pass", "drc.main", "drc.readback",
                 "drc.hash", "drc.collision_fallback", "messages.capture_reused", "messages.capture_appended",
                 "messages.capture_full", "messages.delta_unchanged"):
        assert f"`{name}`" in doc, name


def test_drc_violations_read_back_in_stable_order() -> None:
    """Main pass, separate collision pass and the collision block from the main pass all use the one stable key."""
    pcb = _read("Etch.Plugin/PcbActions.cs")
    collision = _read("Etch.Plugin/PcbCollisionActions.cs")
    ordered = 'DrcCollisionCore.Ordered(PcbRuleActions.ObjectsOfKind(board, AltiumEnum.Value<PCB.TObjectId>("eViolationObject")), '
    assert ordered + "ViolationOrderKey)" in _method(pcb, "internal static object RunDrc(")
    assert ordered + "PcbActions.ViolationOrderKey)" in _method(collision, "CollisionPass(")
    assert "DrcCollisionCore.Ordered(kind24, PcbActions.ViolationOrderKey)" in _method(collision, "FromMainPass(")
    key = _method(pcb, "internal static string?[] ViolationOrderKey(")
    assert "GetState_Name()" in key and "rule?.GetState_Name()" in key
    assert "violation.GetState_Name()" not in key and "value.GetState_UniqueId()" not in key and "violation.GetState_UniqueId()" not in key


def test_unchanged_panel_delta_is_counted_and_routed_through_the_core() -> None:
    diff = _method(_read("Etch.Plugin/AltiumMessageCapture.cs"), "internal static JobMessageDiagnostics Diff(")
    assert 'if (MessageCaptureCore.Unchanged(before, after))\n            Prof.Count("messages.delta_unchanged");' in diff
    assert "MessageCaptureCore.Delta(before, after)" in diff


def test_validation_findings_judge_capture_not_the_inline_sample() -> None:
    """outjob.run validation findings are refused as messages_incomplete only when rows were not captured; the 64-row
    inline sample (AddedTruncated) is no capture truncation, so a fatal row yields fatal_error_row (OUTJOB-FIX1)."""
    body = _method(_read("Etch.Plugin/MainThreadDispatcher.cs"), "private static bool TryReportValidationFindings(")
    assert "MessageCaptureCore.CaptureIncomplete(delta)" in body
    assert "delta.AddedTruncated" not in body


def test_validation_findings_get_every_captured_new_error_not_the_inline_sample() -> None:
    """O03-MSGTRUNC1: the 64-row NewErrors sample made a complete capture of 67 rows read as messages_incomplete."""
    body = _method(_read("Etch.Plugin/MainThreadDispatcher.cs"), "private static bool TryReportValidationFindings(")
    assert "delta.CapturedNewErrors.Select(" in body
    assert "delta.NewErrors.Select(" not in body
