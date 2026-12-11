"""The optional profiler (docs/PROFILING.md): plugin core (ProfilerCore.cs, Prof.cs), host routes (Profiler.cs,
ManagedHttpHost.cs), dispatcher wiring, the client profiler and trace merge (etch_profile.py), the CLI (`etch profile`,
`--profile`) and the MCP tools.

The C# test tool (native/managed-plugin/tools/EtchProfilerTests) runs the plugin's exact profiler files: span nesting
and self time, the ring bound, near-zero cost while off, aggregate math, jobs/stages/scope and the Chrome trace format.
The static checks pin the host wiring: authenticated and route-signed routes, never paused, never a design write, and
no design data in any span detail."""
import contextlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
from unittest.mock import patch


import pytest

from etch_for_altium import etch_cli, etch_profile
from etch_for_altium.managed_bridge import ManagedBridge
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin"
SRC = PLUGIN / "src"
TOOL = PLUGIN / "tools/EtchProfilerTests/EtchProfilerTests.csproj"
ENV = {**os.environ, "DOTNET_ROLL_FORWARD": "Major"}

#: Chrome trace-event format (JSON object form) as Perfetto/speedscope read it: the parts etch writes.
TRACE_SCHEMA = {
    "type": "object",
    "required": ["traceEvents"],
    "properties": {
        "displayTimeUnit": {"enum": ["ms", "ns"]},
        "otherData": {"type": "object"},
        "traceEvents": {"type": "array", "items": {"oneOf": [
            {"type": "object", "required": ["name", "ph", "ts", "dur", "pid", "tid"],
             "properties": {"name": {"type": "string", "minLength": 1}, "cat": {"type": "string"}, "ph": {"const": "X"},
                            "ts": {"type": "number"}, "dur": {"type": "number", "minimum": 0},
                            "pid": {"type": "integer"}, "tid": {"type": "integer"}, "args": {"type": "object"}}},
            {"type": "object", "required": ["name", "ph", "pid", "tid", "args"],
             "properties": {"name": {"enum": ["process_name", "thread_name"]}, "ph": {"const": "M"},
                            "pid": {"type": "integer"}, "tid": {"type": "integer"},
                            "args": {"type": "object", "required": ["name"]}}},
        ]}},
    },
}


def _validate_trace(trace: dict) -> None:
    """TRACE_SCHEMA checked by hand (no jsonschema dependency in the test extra)."""
    assert isinstance(trace, dict) and isinstance(trace.get("traceEvents"), list)
    assert trace.get("displayTimeUnit", "ms") in ("ms", "ns")
    for event in trace["traceEvents"]:
        assert isinstance(event.get("pid"), int) and isinstance(event.get("tid"), int), event
        if event.get("ph") == "X":
            assert isinstance(event.get("name"), str) and event["name"], event
            assert isinstance(event.get("ts"), (int, float)) and isinstance(event.get("dur"), (int, float)) and event["dur"] >= 0, event
            assert isinstance(event.get("args", {}), dict) and isinstance(event.get("cat", ""), str), event
        else:
            assert event.get("ph") == "M" and event.get("name") in ("process_name", "thread_name"), event
            assert isinstance(event.get("args"), dict) and "name" in event["args"], event


def _read(relative: str) -> str:
    return (SRC / relative).read_text(encoding="utf-8")


@pytest.fixture(scope="module")
def tool(tmp_path_factory) -> tuple[set[str], dict]:
    if not shutil.which("dotnet"):
        pytest.skip("the profiler cases require dotnet")
    trace = tmp_path_factory.mktemp("profile") / "sample-trace.json"
    with tool_lock(TOOL):
        result = subprocess.run(["dotnet", "run", "--project", str(TOOL), "--configuration", "Release", "--verbosity", "quiet", "--", str(trace)],
                                capture_output=True, text=True, timeout=600, env=ENV)
    lines = result.stdout.splitlines()
    assert any(line.endswith(" 0 failed") for line in lines), result.stdout[-4000:] + result.stderr[-2000:]
    assert result.returncode == 0, result.stdout[-4000:] + result.stderr[-2000:]
    return {line[5:] for line in lines if line.startswith("PASS ")}, json.loads(trace.read_text(encoding="utf-8"))


@pytest.mark.parametrize("case", [
    "off by default",
    "off: nothing recorded",
    "off: a hook costs under 50 ns (one flag read)",
    "off: hooks allocate nothing",
    "nesting: counts",
    "nesting: parent total covers children",
    "self time: parent self = total - children",
    "self time: inner self excludes the leaf",
    "self time: outer self ~ its own 15 ms sleep",
    "unwind: an open child is closed with its parent",
    "counters roll up into the enclosing span",
    "phase: own track, no effect on parent self time",
    "details: dropped unless include_details",
    "details: truncated to the bound",
    "details: a path is a hashed tag (no name, no folder)",
    "ring: retained is bounded",
    "ring: recorded and dropped counted",
    "ring: aggregates keep every span",
    "ring: capacity clamped to the minimum",
    "percentile: nearest rank",
    "aggregates: mean = total / count",
    "aggregates: p50 <= p95 <= max",
    "aggregates: wall clock and overhead estimate",
    "job: per-action breakdown",
    "job: queue wait recorded",
    "job: stages nest under the job",
    "job: gc and allocation counters",
    "job: progress steps on the phase track",
    "job filter: only that job's events",
    "scope: other actions are not profiled",
    "scope: only spans inside scoped jobs",
    "stop: no new events, readout stays",
    "clear: everything dropped",
    "trace: top-level object with traceEvents and displayTimeUnit",
    "trace: X events carry name, cat, ts, dur, pid, tid, args",
    "trace: events sorted by ts",
    "trace: child inside parent",
    "trace: phases on their own track",
    "trace: job filter",
])
def test_profiler_core_case(tool, case):
    assert case in tool[0]


def test_plugin_trace_is_valid_chrome_trace_json(tool):
    trace = tool[1]
    _validate_trace(trace)
    assert trace["otherData"]["schema"] == "org.etch.profile.v1"
    assert {event["name"] for event in trace["traceEvents"] if event["ph"] == "M"} == {"process_name", "thread_name"}


# ------------------------------------------------------------------------------------------------ host wiring (static)

def test_profile_routes_are_authenticated_signed_and_never_paused():
    host = _read("Etch.Plugin/ManagedHttpHost.cs")
    profile = host.index("if (Profiler.IsRoute(path))")
    assert host.index("Authenticate(context.Request);") < profile
    assert host.index("EtchPause.RequireRouteAllowed(context.Request.HttpMethod, path);") < profile
    assert host.index("await ValidateRouteSignature(context.Request, path, routeBody)") < profile
    # The start body is read once and signed: /v1/profile/start is one of the POST routes whose body is read before
    # the route signature check. Parse the route set instead of matching one literal (other routes join it).
    body_read = host.index("byte[]? routeBody = null;")
    condition = host[body_read:host.index("routeBody = await ReadBoundedBody(", body_read)]
    assert 'context.Request.HttpMethod == "POST" && path is ' in condition
    body_routes = set(re.findall(r'"(/v1/[^"]+)"', condition))
    assert "/v1/profile/start" in body_routes
    assert {"/v1/artifacts/batch/hashes", "/v1/artifacts/batch/read", "/v1/artifacts/batch/write"} <= body_routes
    assert re.fullmatch(r'\s*(or\s+)?("/v1/[^"]+"\s*)(or\s+"/v1/[^"]+"\s*)*\)\s*',
                        condition.split("path is ", 1)[1]), "the body-read condition must be one plain or-pattern of routes"
    signed = host.index("await ValidateRouteSignature(context.Request, path, routeBody)")
    assert body_read < signed < host.index('path.StartsWith("/v1/artifacts/batch/", StringComparison.Ordinal)')
    assert signed < profile
    pause = _read("Etch.Plugin/EtchPauseCore.cs")
    assert "/v1/profile" not in pause                                       # never refused by the etch pause
    assert '"/v1/artifacts/batch/write",' in pause                          # a batch write is refused like POST content
    assert "/v1/artifacts/batch/hashes" not in pause and "/v1/artifacts/batch/read" not in pause   # reads still work
    signature = _read("Etch.ProviderData/RequestSignatureCore.cs")
    assert 'if (method == "DELETE")' in signature and "return Kind.Route;" in signature
    for route in ('["/v1/profile"]', '["/v1/profile/start"]', '["/v1/profile/stop"]', '["/v1/profile/trace"]'):
        assert route in host
    handler = _read("Etch.Plugin/Profiler.cs")
    for forbidden in ("Save", "IServerDocument", "DocumentLease", "JobJournal"):
        assert forbidden not in handler, forbidden


def test_host_signatures_accept_the_profile_requests():
    from test_request_signing import _capture, _check, _spec
    start = _spec(_capture(lambda b: b.profile_start(scope=["render.library"], max_events=5000)))
    stop = _spec(_capture(lambda b: b.profile_stop()))
    clear = _spec(_capture(lambda b: b.profile_clear()))
    assert clear["method"] == "DELETE" and "X-Etch-Signature" in clear["headers"]
    assert [r["accepted"] for r in _check([start, stop, clear])] == [True, True, True]


def test_dispatcher_and_worker_are_wired():
    dispatcher = _read("Etch.Plugin/MainThreadDispatcher.cs")
    assert "using var profJob = Profiler.BeginJob(job.Id, job.Action, job.TimingsMs[\"queue_wait\"]);" in dispatcher
    stages = re.findall(r'profJob\?\.Stage\("(\w+)"\)', dispatcher)
    # "serialize" (result JSON bytes and spill file) runs on the completion lane since the pipelining change, as a
    # span of its own inside "job.complete" (the journal, event and access-log tail that used to end "finalize").
    assert stages == ["messages_before", "preflight", "writer_lease", "action", "lifecycle_finish", "messages_after", "finalize"]
    complete = dispatcher[dispatcher.index("private void Complete("):]
    assert complete.index('Prof.Span("job.complete", action)') < complete.index('Prof.Span("job.serialize", action)') < complete.index("JsonSerializer.SerializeToUtf8Bytes(result)")
    assert r'..\Etch.Plugin\Prof.cs' in (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert "Prof.Phase(name, _watch.ElapsedTicks);" in _read("Etch.Plugin/JobPhases.cs")
    assert "Prof.Step();" in _read("Etch.Plugin/JobProgress.cs")
    assert 'Prof.Span("altium.process", process)' in _read("Etch.Plugin/NativeProcessPolicy.cs")
    assert "Profiler.PanelNote()" in _read("Etch.Plugin/EtchStatusPanel.cs")
    assert "Profiler.Install();" in _read("Etch.Plugin/ManagedHttpHost.cs")


#: Identifiers a span detail may be: enumerated words that never carry design data.
# "server": the warm-up's engine names (PCB, SCH, PCB3D) from WarmUpState.Servers.
# "stage": ForegroundLease.RecordCloseIncident, every caller passes one of four literal stage words (F37).
_SAFE_DETAIL_IDENTIFIERS = {"process", "view", "action", "server", "stage", "Prof.On ? RouteTemplate(context.Request.HttpMethod, path) : null"}
_CALL = re.compile(r"\bProf\.(Span|SpanN|SpanPath)\(")


def _calls(text: str):
    for match in _CALL.finditer(text):
        depth, index = 1, match.end()
        while depth:
            depth += {"(": 1, ")": -1}.get(text[index], 0)
            index += 1
        yield match.group(1), text[match.end():index - 1]


def _split_args(raw: str) -> list[str]:
    parts, depth, current, quoted = [], 0, "", False
    for char in raw:
        if char == '"' and not current.endswith("\\"):
            quoted = not quoted
        if not quoted and char in "([":
            depth += 1
        elif not quoted and char in ")]":
            depth -= 1
        if char == "," and depth == 0 and not quoted:
            parts.append(current.strip())
            current = ""
        else:
            current += char
    return parts + [current.strip()] if current.strip() else parts


def test_no_design_data_in_span_details():
    """Every Prof.Span call: the name is a string literal; the detail is a literal or an enumerated word; numbers go
    through SpanN and paths through SpanPath (hashed). A new call site with another detail must be added here on
    purpose, after checking it can never carry a component, net, parameter or file name."""
    sites = 0
    for path in sorted((SRC / "Etch.Plugin").glob("*.cs")):
        if path.name in ("Prof.cs", "ProfilerCore.cs"):
            continue
        for kind, raw in _calls(path.read_text(encoding="utf-8")):
            sites += 1
            args = _split_args(raw)
            assert re.fullmatch(r'"[a-z0-9_.:]+"', args[0]), f"{path.name}: span name must be a lower-case literal: {raw}"
            if kind == "Span" and len(args) == 2:
                assert re.fullmatch(r'"[^"{}]*"', args[1]) or args[1] in _SAFE_DETAIL_IDENTIFIERS, f"{path.name}: detail {args[1]!r}"
            assert len(args) <= 2, f"{path.name}: {raw}"
    assert sites >= 40


def test_profiler_core_has_no_design_data_sinks():
    core = _read("Etch.Plugin/ProfilerCore.cs")
    assert "Altium" not in re.sub(r"//.*|///.*", "", core).replace('"Altium main thread"', "")
    assert "internal static string PathTag(" in _read("Etch.Plugin/Prof.cs") and "SHA256" in _read("Etch.Plugin/Prof.cs")


# ------------------------------------------------------------------------------------------------ client

SAMPLE_REPORT = {
    "schema": "org.etch.profile.v1", "enabled": False, "wall_ms": 1200.0,
    "options": {"scope": "all", "max_events": 200000, "include_details": False},
    "events": {"recorded": 40, "retained": 40, "dropped": 0, "capacity": 200000},
    "overhead": {"ns_per_span": 310.0, "spans": 40, "estimated_ms": 0.012, "estimated_pct_of_wall": 0.001},
    "spans": [{"name": "render.capture_stable_pcb", "cat": "span", "count": 4, "total_ms": 800.0, "self_ms": 600.0, "mean_ms": 200.0,
               "p50_ms": 190.0, "p95_ms": 260.0, "max_ms": 260.0, "self_pct": 50.0},
              {"name": "image.encode_png", "cat": "span", "count": 4, "total_ms": 200.0, "self_ms": 200.0, "mean_ms": 50.0,
               "p50_ms": 50.0, "p95_ms": 55.0, "max_ms": 55.0, "self_pct": 16.7}],
    "actions": [{"action": "render.library", "jobs": 1, "total_ms": 1100.0, "mean_ms": 1100.0, "wall_pct": 91.7,
                 "top": [{"name": "render.capture_stable_pcb", "count": 4, "self_ms": 600.0, "total_ms": 800.0, "self_pct": 54.5}]}],
    "recent_jobs": [],
}


def test_report_lines_render_top_spans_and_actions():
    lines = etch_profile.report_lines(SAMPLE_REPORT, client={"wall_ms": 1500.0, "spans": [{"name": "client.http", "count": 6, "total_ms": 1450.0}]})
    text = "\n".join(lines)
    assert lines[0].startswith("profiling off  scope all  wall 1200.0 ms  events 40")
    assert "top 2 spans by self time" in text
    assert text.index("render.capture_stable_pcb") < text.index("image.encode_png")
    assert "render.library: 1 job(s), 1100.0 ms total" in text
    assert "server job time 1100.0 ms of 1500.0 ms client wall" in text
    assert "no spans recorded" in "\n".join(etch_profile.report_lines({**SAMPLE_REPORT, "spans": []}))


def test_route_template_hides_ids_and_queries():
    assert etch_profile.route_template("GET", "/v1/jobs/abc123?compact=true&wait_ms=5") == "GET /v1/jobs/{id}"
    assert etch_profile.route_template("GET", "/v1/jobs/abc/artifacts/def") == "GET /v1/jobs/{id}/artifacts/{id}"
    assert etch_profile.route_template("GET", "/v1/artifacts/content?path=C:/x/secret.PcbLib") == "GET /v1/artifacts/content"


class _Response(io.BytesIO):
    headers: dict = {}

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False


def test_client_spans_merge_into_a_valid_trace(monkeypatch):
    replies = iter([b'{"id": "job1", "status": "queued"}', b'{"id": "job1", "status": "succeeded", "result": {}}'])
    monkeypatch.setattr(ManagedBridge, "_urlopen", lambda self, request, timeout: _Response(next(replies)))
    bridge = ManagedBridge("http://127.0.0.1:8766", "x" * 32)
    profiler = etch_profile.CLIENT
    bridge.submit("system.ping", {})
    assert profiler.events == [] and profiler.job_ids == []          # off: nothing recorded
    profiler.start()
    try:
        replies = iter([b'{"id": "job1", "status": "queued"}', b'{"id": "job1", "status": "succeeded"}'])
        bridge.submit("system.ping", {})
        bridge.get_job("job1")
    finally:
        profiler.stop()
    assert profiler.job_ids == ["job1"]
    names = [(e["name"], e["args"].get("detail")) for e in profiler.events]
    assert names == [("client.http", "POST /v1/jobs"), ("client.http", "GET /v1/jobs/{id}")]
    server = {"traceEvents": [{"name": "process_name", "ph": "M", "pid": 1, "tid": 0, "args": {"name": "etch plugin"}},
                              {"name": "job", "cat": "job", "ph": "X", "ts": 1.7e15, "dur": 5.0, "pid": 1, "tid": 1, "args": {}}],
              "displayTimeUnit": "ms", "otherData": {"schema": "org.etch.profile.v1"}}
    merged = etch_profile.merge_trace(server, profiler.trace_events())
    _validate_trace(merged)
    assert {e["pid"] for e in merged["traceEvents"]} == {1, 2} and merged["otherData"]["client_events"] == 2
    assert profiler.summary()["spans"][0]["count"] == 2


class _FakeBridge:
    def __init__(self, enabled=False):
        self.calls, self.enabled = [], enabled

    def profile_status(self, top=30, jobs=None):
        self.calls.append(("status", top, jobs))
        return {**SAMPLE_REPORT, "enabled": self.enabled}

    def profile_start(self, scope=None, max_events=None, include_details=False):
        self.calls.append(("start", scope, max_events, include_details))
        return {**SAMPLE_REPORT, "enabled": True}

    def profile_stop(self):
        self.calls.append(("stop",))
        return SAMPLE_REPORT

    def profile_clear(self):
        self.calls.append(("clear",))
        return {"cleared": True}

    def profile_trace(self, jobs=None):
        self.calls.append(("trace", jobs))
        return {"traceEvents": [], "displayTimeUnit": "ms"}


def _run(argv, bridge, monkeypatch):
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: bridge)
    out, err = io.StringIO(), io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
        code = etch_cli.main(argv)
    return code, out.getvalue(), err.getvalue()


def test_cli_profile_commands(monkeypatch, tmp_path):
    bridge = _FakeBridge()
    code, out, _ = _run(["profile", "start", "--scope", "render.library", "--max-events", "5000", "--details"], bridge, monkeypatch)
    assert code == 0 and bridge.calls[-1] == ("start", ["render.library"], 5000, True)
    code, out, _ = _run(["profile", "report", "--json", "--job", "j1", "--top", "5"], bridge, monkeypatch)
    assert code == 0 and json.loads(out)["schema"] == "org.etch.profile.v1" and bridge.calls[-1] == ("status", 5, ["j1"])
    code, out, _ = _run(["profile", "trace", "--out", str(tmp_path / "t.json"), "--json"], bridge, monkeypatch)
    assert code == 0 and json.loads((tmp_path / "t.json").read_text())["displayTimeUnit"] == "ms"
    for action, call in (("stop", ("stop",)), ("clear", ("clear",))):
        assert _run(["profile", action, "--json"], bridge, monkeypatch)[0] == 0 and bridge.calls[-1] == call


def test_profile_flag_wraps_any_command(monkeypatch, tmp_path):
    bridge = _FakeBridge()
    monkeypatch.setattr(etch_cli.etch_daily, "configured_bridge", lambda args, **_: bridge)
    real_main = etch_cli._main

    def fake_main(argv, *, parser_only=False):
        if parser_only:
            return real_main(argv, parser_only=True)
        etch_profile.CLIENT.note_job("job-7")
        return 0

    monkeypatch.setattr(etch_cli, "_main", fake_main)
    trace = tmp_path / "trace.json"
    err = io.StringIO()
    with contextlib.redirect_stderr(err):
        code = etch_cli.main(["status", "--profile", "--profile-trace", str(trace)])
    assert code == 0
    assert [c[0] for c in bridge.calls] == ["status", "start", "stop", "status", "trace"]
    assert bridge.calls[3] == ("status", 15, ["job-7"]) and bridge.calls[4] == ("trace", ["job-7"])
    assert "etch profile:" in err.getvalue() and "top 2 spans by self time" in err.getvalue()
    _validate_trace(json.loads(trace.read_text()))
    # a session that already runs (someone else's) is left running
    bridge = _FakeBridge(enabled=True)
    with contextlib.redirect_stderr(io.StringIO()):
        etch_cli.main(["status", "--profile"])
    assert "start" not in [c[0] for c in bridge.calls] and "stop" not in [c[0] for c in bridge.calls]


def test_mcp_profile_tools_split_read_and_control():
    from etch_for_altium import etch_mcp_capabilities as caps, etch_mcp_catalog as catalog, mcp_server
    tools = {tool["name"]: tool for tool in mcp_server.TOOLS}
    assert caps.TOOLS["etch_profile"]["effect"] == "read"
    assert caps.TOOLS["etch_profile_control"]["effect"] == "write-host"
    assert caps.TOOLS["etch_profile_control"]["restricted"] == "profile control" and "profile control" in catalog.STEPS
    assert tools["etch_profile_control"]["inputSchema"]["properties"]["op"]["enum"] == ["start", "stop", "clear"]
    assert "op" not in tools["etch_profile"]["inputSchema"]["properties"]
