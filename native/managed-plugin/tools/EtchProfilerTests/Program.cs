using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.Plugin;

// usage: EtchProfilerTests [sample-trace.json] — span nesting/self time, ring bound, off cost, aggregates, trace format.
var passed = 0;
var failed = 0;
void Case(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine("PASS " + name); }
    else { failed++; Console.WriteLine("FAIL " + name + ": " + detail); }
}
JsonObject Row(JsonObject report, string name) =>
    report["spans"]!.AsArray().Select(n => n!.AsObject()).FirstOrDefault(r => (string?)r["name"] == name) ?? new JsonObject();
double D(JsonNode? node) => node?.GetValue<double>() ?? double.NaN;

var core = new ProfilerCore();
Prof.Install(core.Bridge());

// ---------------------------------------------------------------- off by default
Case("off by default", !core.Enabled && !Prof.On);
using (Prof.Span("off.span")) { }
Case("off: nothing recorded", core.EventCount == 0 && core.Retained().Length == 0);

// ---------------------------------------------------------------- near-zero cost when off (generous bound)
for (var i = 0; i < 10_000; i++) using (Prof.Span("warm")) { }
var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
var started = Stopwatch.GetTimestamp();
const int offRounds = 2_000_000;
for (var i = 0; i < offRounds; i++)
{
    using (Prof.Span("off.hot", "2d")) { }
    Prof.Count("calls");
}
var offNs = Stopwatch.GetElapsedTime(started).TotalMilliseconds * 1e6 / offRounds;
var offAllocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
Case("off: a hook costs under 50 ns (one flag read)", offNs < 50, $"{offNs:F2} ns");
Case("off: hooks allocate nothing", offAllocated < 1024, $"{offAllocated} bytes");
Console.WriteLine("INFO off_ns_per_hook=" + offNs.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));

// ---------------------------------------------------------------- nesting and self time
core.Start(null, null, includeDetails: false);
Case("start: on", core.Enabled && Prof.On);
using (Prof.Span("outer"))
{
    Thread.Sleep(15);
    using (Prof.Span("inner"))
    {
        Thread.Sleep(30);
        using (Prof.Span("leaf")) Thread.Sleep(5);
    }
    using (Prof.Span("inner")) Thread.Sleep(10);
}
var report = core.Report(50);
var outer = Row(report, "outer");
var inner = Row(report, "inner");
var leaf = Row(report, "leaf");
Case("nesting: counts", (long?)outer["count"] == 1 && (long?)inner["count"] == 2 && (long?)leaf["count"] == 1, report.ToJsonString());
Case("nesting: parent total covers children", D(outer["total_ms"]) >= D(inner["total_ms"]) && D(inner["total_ms"]) >= D(leaf["total_ms"]));
Case("self time: parent self = total - children", Math.Abs(D(outer["self_ms"]) - (D(outer["total_ms"]) - D(inner["total_ms"]))) < 0.01,
    $"{outer["self_ms"]} vs {outer["total_ms"]} - {inner["total_ms"]}");
Case("self time: inner self excludes the leaf", Math.Abs(D(inner["self_ms"]) - (D(inner["total_ms"]) - D(leaf["total_ms"]))) < 0.01);
Case("self time: outer self ~ its own 15 ms sleep", D(outer["self_ms"]) >= 14 && D(outer["self_ms"]) < D(outer["total_ms"]) - 40, outer.ToJsonString());
Case("self time: leaf self = leaf total", Math.Abs(D(leaf["self_ms"]) - D(leaf["total_ms"])) < 0.001);
Case("spans sorted by self time", report["spans"]!.AsArray().Select(r => D(r!["self_ms"])).Zip(report["spans"]!.AsArray().Skip(1).Select(r => D(r!["self_ms"]))).All(p => p.First >= p.Second));

// an unclosed child is closed by its parent (exception paths that skip a Dispose)
var token = core.Begin("parent.unwind", null);
core.Begin("child.left.open", null);
core.End(token);
Case("unwind: an open child is closed with its parent", Row(core.Report(50), "child.left.open")["count"]?.GetValue<long>() == 1);

// counters roll up
using (Prof.Span("counted.outer"))
using (Prof.Span("counted.inner"))
    Prof.Count("altium_process_calls", 3);
var counted = core.Report(100);
Case("counters roll up into the enclosing span",
    (long?)Row(counted, "counted.inner")["counters"]?["altium_process_calls"] == 3 && (long?)Row(counted, "counted.outer")["counters"]?["altium_process_calls"] == 3);

// phases do not change self time
using (Prof.Span("with.phase"))
{
    Thread.Sleep(5);
    Prof.Phase("render2d.capture", Stopwatch.Frequency / 200);
}
var phased = core.Report(100);
Case("phase: own track, no effect on parent self time", (string?)Row(phased, "phase:render2d.capture")["cat"] == "phase"
    && Math.Abs(D(Row(phased, "with.phase")["self_ms"]) - D(Row(phased, "with.phase")["total_ms"])) < 0.001);

// ---------------------------------------------------------------- details
using (Prof.Span("detail.span", "2d")) { }
Case("details: dropped unless include_details", core.Retained().Where(e => e.Name == "detail.span").All(e => e.Detail is null));
core.Start(null, null, includeDetails: true);
using (Prof.Span("detail.span", new string('x', 500))) { }
using (Prof.SpanN("detail.n", 42)) { }
using (Prof.SpanPath("detail.path", @"C:\Designs\Secret Board\Main.PcbDoc")) { }
var details = core.Retained();
Case("details: truncated to the bound", details.First(e => e.Name == "detail.span").Detail!.Length == ProfilerCore.MaxDetailLength);
Case("details: numbers", details.First(e => e.Name == "detail.n").Detail == "42");
var tag = details.First(e => e.Name == "detail.path").Detail!;
Case("details: a path is a hashed tag (no name, no folder)", System.Text.RegularExpressions.Regex.IsMatch(tag, "^\\.pcbdoc#[0-9a-f]{8}$")
    && !tag.Contains("Secret", StringComparison.OrdinalIgnoreCase) && !tag.Contains("Main", StringComparison.OrdinalIgnoreCase), tag);
Case("details: path tag is stable and case-insensitive", Prof.PathTag(@"c:\designs\secret board\main.pcbdoc") == tag && Prof.PathTag("/x/a.PcbLib") != tag);

// ---------------------------------------------------------------- ring buffer bound
core.Start(null, maxEvents: 1000, includeDetails: false);
for (var i = 0; i < 5000; i++) using (Prof.Span("ring")) { }
var ring = core.Report(10);
Case("ring: retained is bounded", (long?)ring["events"]!["retained"] == 1000 && core.Retained().Length == 1000);
Case("ring: recorded and dropped counted", (long?)ring["events"]!["recorded"] == 5000 && (long?)ring["events"]!["dropped"] == 4000);
Case("ring: aggregates keep every span", (long?)Row(ring, "ring")["count"] == 5000);
core.Start(null, maxEvents: 5, includeDetails: false);
Case("ring: capacity clamped to the minimum", (int)core.Report()["events"]!["capacity"]! == ProfilerCore.MinMaxEvents);

// ---------------------------------------------------------------- aggregate math
Case("percentile: nearest rank", ProfilerCore.Percentile([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], 0.5) == 5
    && ProfilerCore.Percentile([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], 0.95) == 10 && ProfilerCore.Percentile([7], 0.95) == 7 && ProfilerCore.Percentile([], 0.5) == 0);
core.Start(null, null, false);
foreach (var ms in new[] { 2, 4, 6, 8, 10 })
{
    var t = core.Begin("agg", null);
    Thread.Sleep(ms);
    core.End(t);
}
var agg = Row(core.Report(), "agg");
Case("aggregates: mean = total / count", Math.Abs(D(agg["mean_ms"]) - D(agg["total_ms"]) / 5) < 0.01, agg.ToJsonString());
Case("aggregates: p50 <= p95 <= max", D(agg["p50_ms"]) <= D(agg["p95_ms"]) && D(agg["p95_ms"]) <= D(agg["max_ms"]) && D(agg["p50_ms"]) >= 5.5);
Case("aggregates: wall clock and overhead estimate", D(core.Report()["wall_ms"]) > 0 && D(core.Report()["overhead"]!["ns_per_span"]) > 0);

// ---------------------------------------------------------------- jobs, stages, scope
core.Start(null, null, false);
using (var job = core.BeginJob("job-1", "render.library", 12.5))
{
    job!.Stage("preflight");
    job.Stage("action");
    using (Prof.Span("render.capture_stable_pcb")) Thread.Sleep(3);
    Prof.Step();
    Prof.Step();
    job.Stage("serialize");
}
using (var job = core.BeginJob("job-2", "library.inspect", 0))
{
    job!.Stage("action");
    using (Prof.Span("library.inspect")) { }
}
var jobs = core.Report(50);
var render = jobs["actions"]!.AsArray().First(a => (string?)a!["action"] == "render.library")!;
Case("job: per-action breakdown", (long?)render["jobs"] == 1 && render["top"]!.AsArray().Any(r => (string?)r!["name"] == "render.capture_stable_pcb"), render.ToJsonString());
Case("job: queue wait recorded", Math.Abs(D(Row(jobs, "job.queue_wait")["total_ms"]) - 12.5) < 0.01);
Case("job: stages nest under the job", core.Retained().Where(e => e.Name.StartsWith("job.", StringComparison.Ordinal) && e.Name != "job.queue_wait").All(e => e.Depth == 1)
    && core.Retained().First(e => e.Name == "render.capture_stable_pcb").Depth == 2);
Case("job: gc and allocation counters", jobs["recent_jobs"]!.AsArray().All(j => j!["alloc_bytes"] is not null && j["gc0"] is not null));
Case("job: progress steps on the phase track", core.Retained().Count(e => e.Name == "progress.step" && e.Cat == "phase") == 2);
var only = core.Report(50, ["job-2"]);
Case("job filter: only that job's events", only["spans"]!.AsArray().All(r => (string?)r!["name"] != "render.capture_stable_pcb")
    && only["actions"]!.AsArray().Count == 1 && (string?)only["actions"]![0]!["action"] == "library.inspect", only.ToJsonString());
core.Start(["library.inspect"], null, false);
using (Prof.Span("outside.any.job")) { }
using (var job = core.BeginJob("job-3", "render.library", 0))
    Case("scope: other actions are not profiled", job is null);
using (var job = core.BeginJob("job-4", "library.inspect", 0))
    using (Prof.Span("inside.scoped")) { }
Case("scope: only spans inside scoped jobs", core.Retained().Any(e => e.Name == "inside.scoped") && core.Retained().All(e => e.Name != "outside.any.job"));

// ---------------------------------------------------------------- stop / clear
core.Stop();
using (Prof.Span("after.stop")) { }
Case("stop: no new events, readout stays", !core.Enabled && core.Retained().All(e => e.Name != "after.stop") && core.EventCount > 0);
core.Clear();
Case("clear: everything dropped", core.EventCount == 0 && ((JsonArray)core.Report()["spans"]!).Count == 0);

// ---------------------------------------------------------------- Chrome trace format
core.Start(null, null, true);
using (var job = core.BeginJob("job-t", "render.library", 1))
{
    job!.Stage("action");
    using (Prof.Span("trace.outer")) { Thread.Sleep(2); using (Prof.SpanN("trace.inner", 3)) Thread.Sleep(2); }
    Prof.Phase("render2d.fit", Stopwatch.Frequency / 1000);
}
var traceBytes = core.ChromeTrace();
var trace = JsonNode.Parse(traceBytes)!.AsObject();
var events = trace["traceEvents"]!.AsArray().Select(n => n!.AsObject()).ToArray();
var complete = events.Where(e => (string?)e["ph"] == "X").ToArray();
Case("trace: top-level object with traceEvents and displayTimeUnit", (string?)trace["displayTimeUnit"] == "ms" && complete.Length >= 6);
Case("trace: X events carry name, cat, ts, dur, pid, tid, args", complete.All(e => e["name"] is not null && e["cat"] is not null && e["ts"]!.GetValue<double>() > 1e15
    && e["dur"]!.GetValue<double>() >= 0 && (int?)e["pid"] == 1 && e["tid"] is not null && e["args"] is JsonObject));
Case("trace: metadata names the process and threads", events.Any(e => (string?)e["ph"] == "M" && (string?)e["name"] == "process_name")
    && events.Any(e => (string?)e["ph"] == "M" && (string?)e["name"] == "thread_name"));
Case("trace: events sorted by ts", complete.Select(e => e["ts"]!.GetValue<double>()).Zip(complete.Skip(1).Select(e => e["ts"]!.GetValue<double>())).All(p => p.First <= p.Second));
var to = complete.First(e => (string?)e["name"] == "trace.outer");
var ti = complete.First(e => (string?)e["name"] == "trace.inner");
Case("trace: child inside parent", D(ti["ts"]) >= D(to["ts"]) && D(ti["ts"]) + D(ti["dur"]) <= D(to["ts"]) + D(to["dur"]) + 0.01);
Case("trace: phases on their own track", complete.Where(e => (string?)e["cat"] == "phase").All(e => (int)e["tid"]! >= 1_000_000));
Case("trace: job id and action in args", (string?)to["args"]!["job"] == "job-t" && (string?)to["args"]!["action"] == "render.library");
Case("trace: job filter", JsonNode.Parse(core.ChromeTrace(["nope"]))!["traceEvents"]!.AsArray().All(e => (string?)e!["ph"] == "M"));
if (args.Length > 0)
    File.WriteAllBytes(args[0], traceBytes);
core.Clear();

Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
