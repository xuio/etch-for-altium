using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Etch.Plugin;

// usage: SpeedTests — pipelining, coalescing, batching, push signal/SSE, quiet scope, warm-up (SpeedCore.cs).
var passed = 0;
var failed = 0;
void Case(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine("PASS " + name); }
    else { failed++; Console.WriteLine("FAIL " + name + ": " + detail); }
}
JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();
var root = Path.Combine(Path.GetTempPath(), "etch-speed-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    // ---------------------------------------------------------------- pipeline
    {
        var lane = new OrderedWorkPipeline(maxItems: 4);
        var order = new List<int>();
        for (var index = 0; index < 50; index++)
        {
            var value = index;
            lane.Enqueue(() => { Thread.Sleep(value % 3); lock (order) order.Add(value); });
        }
        lane.Flush();
        Case("pipeline: items run in submission order", order.SequenceEqual(Enumerable.Range(0, 50)), string.Join(",", order));
        Case("pipeline: idle after flush (no lingering consumer)", lane.Pending == 0 && lane.Completed == 50);
    }
    {
        var lane = new OrderedWorkPipeline(maxItems: 2);
        using var gate = new ManualResetEventSlim(false);
        lane.Enqueue(() => gate.Wait());
        lane.Enqueue(() => { });
        var third = Task.Run(() => lane.Enqueue(() => { }));
        var blocked = !third.Wait(150);
        gate.Set();
        var released = third.Wait(5000);
        lane.Flush();
        Case("pipeline: back-pressure blocks the producer at the bound", blocked && released, $"blocked={blocked} released={released}");
    }
    {
        var lane = new OrderedWorkPipeline(maxItems: 8, maxBytes: 100);
        using var gate = new ManualResetEventSlim(false);
        lane.Enqueue(() => gate.Wait(), 80);
        var second = Task.Run(() => lane.Enqueue(() => { }, 80));
        var blocked = !second.Wait(150);
        gate.Set();
        second.Wait(5000);
        lane.Flush();
        Case("pipeline: the byte bound blocks too (memory stays bounded)", blocked);
    }
    {
        var lane = new OrderedWorkPipeline();
        var ranAfter = false;
        lane.Enqueue(() => throw new IOException("disk full"));
        lane.Enqueue(() => ranAfter = true);
        Exception? caught = null;
        try { lane.Flush(); } catch (Exception ex) { caught = ex; }
        Case("pipeline: a failure is re-thrown on the caller's thread at flush", caught is IOException { Message: "disk full" }, caught?.ToString() ?? "none");
        Case("pipeline: later items still run after a failure", ranAfter);
        Exception? again = null;
        try { lane.Flush(); } catch (Exception ex) { again = ex; }
        Case("pipeline: a failure is reported once", again is null);
    }
    {
        var lane = new OrderedWorkPipeline();
        using var gate = new ManualResetEventSlim(false);
        var a = Path.Combine(root, "a.png");
        var b = Path.Combine(root, "b.png");
        lane.Enqueue(() => File.WriteAllBytes(a, [1]), 1, a);
        lane.Enqueue(() => { gate.Wait(); File.WriteAllBytes(b, [2]); }, 1, b);
        var waitA = Task.Run(() => lane.WaitFor(a));
        var aDone = waitA.Wait(3000) && File.Exists(a);
        var waitB = Task.Run(() => lane.WaitFor(b));
        var bBlocked = !waitB.Wait(150);
        gate.Set();
        var bDone = waitB.Wait(3000) && File.Exists(b);
        Case("pipeline: WaitFor waits for its own output only", aDone && bBlocked && bDone, $"{aDone} {bBlocked} {bDone}");
        Exception? failure = null;
        var c = Path.Combine(root, "missing-dir", "c.png");
        lane.Enqueue(() => File.WriteAllBytes(c, [3]), 1, c);
        try { lane.WaitFor(c); } catch (Exception ex) { failure = ex; }
        Case("pipeline: WaitFor re-throws the write error of that output", failure is DirectoryNotFoundException, failure?.GetType().Name ?? "none");
    }
    {
        // Identical output bytes: the lane writes exactly what the inline path wrote (PNG bytes and UTF-8 sidecars).
        var random = new Random(7);
        var inline = Path.Combine(root, "inline");
        var piped = Path.Combine(root, "piped");
        Directory.CreateDirectory(inline);
        Directory.CreateDirectory(piped);
        var payloads = Enumerable.Range(0, 40).Select(index =>
        {
            var bytes = new byte[random.Next(1, 300_000)];
            random.NextBytes(bytes);
            return (Name: $"fp-{index}", Bytes: bytes, Text: JsonSerializer.Serialize(new { cache_key = $"k{index}", note = "µm ± Ω", index }, new JsonSerializerOptions { WriteIndented = true }));
        }).ToArray();
        foreach (var item in payloads)
        {
            File.WriteAllBytes(Path.Combine(inline, item.Name + ".png"), item.Bytes);
            File.WriteAllText(Path.Combine(inline, item.Name + ".png.json"), item.Text);
        }
        RenderOutputWrites.Enabled = true;
        foreach (var item in payloads)
        {
            RenderOutputWrites.WriteAllBytes(Path.Combine(piped, item.Name + ".png"), item.Bytes);
            RenderOutputWrites.WriteAllText(Path.Combine(piped, item.Name + ".png.json"), item.Text);
        }
        RenderOutputWrites.Flush();
        var same = payloads.All(item =>
            File.ReadAllBytes(Path.Combine(inline, item.Name + ".png")).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(piped, item.Name + ".png"))) &&
            File.ReadAllBytes(Path.Combine(inline, item.Name + ".png.json")).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(piped, item.Name + ".png.json"))));
        Case("pipeline: output bytes identical to the inline writes (golden)", same);
        Case("pipeline: render lane idle after flush", RenderOutputWrites.Pending == 0);

        // The PNG encode lane: an encode item writes through the write lane; WaitFor(path) and Flush cover both lanes,
        // and the bytes equal the inline path's.
        var encoded = Path.Combine(root, "encoded");
        Directory.CreateDirectory(encoded);
        using var hold = new ManualResetEventSlim(false);
        var first = payloads[0];
        RenderOutputWrites.Encode(() =>
        {
            hold.Wait();
            RenderOutputWrites.WriteAllBytes(Path.Combine(encoded, first.Name + ".png"), first.Bytes);
            RenderOutputWrites.WriteAllText(Path.Combine(encoded, first.Name + ".png.json"), first.Text);
        }, first.Bytes.LongLength, Path.Combine(encoded, first.Name + ".png"), Path.Combine(encoded, first.Name + ".png.json"));
        var waiting = Task.Run(() => RenderOutputWrites.WaitFor(Path.Combine(encoded, first.Name + ".png")));
        var blocked = !waiting.Wait(150);
        hold.Set();
        var written = waiting.Wait(3000) && File.Exists(Path.Combine(encoded, first.Name + ".png"));
        Case("encode lane: WaitFor waits for the encode and its write", blocked && written, $"{blocked} {written}");
        foreach (var item in payloads.Skip(1))
            RenderOutputWrites.Encode(() =>
            {
                RenderOutputWrites.WriteAllBytes(Path.Combine(encoded, item.Name + ".png"), item.Bytes);
                RenderOutputWrites.WriteAllText(Path.Combine(encoded, item.Name + ".png.json"), item.Text);
            }, item.Bytes.LongLength, Path.Combine(encoded, item.Name + ".png"), Path.Combine(encoded, item.Name + ".png.json"));
        RenderOutputWrites.Flush();
        var sameEncoded = payloads.All(item =>
            File.ReadAllBytes(Path.Combine(inline, item.Name + ".png")).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(encoded, item.Name + ".png"))) &&
            File.ReadAllBytes(Path.Combine(inline, item.Name + ".png.json")).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(encoded, item.Name + ".png.json"))));
        Case("encode lane: flush leaves every output on disk, bytes identical to inline", sameEncoded && RenderOutputWrites.Pending == 0);
        RenderOutputWrites.Encode(() => throw new InvalidDataException("encode failed"), 1, Path.Combine(encoded, "bad.png"));
        Exception? encodeFailure = null;
        try { RenderOutputWrites.Flush(); } catch (Exception ex) { encodeFailure = ex; }
        Case("encode lane: an encode error fails the flush (the job)", encodeFailure is InvalidDataException, encodeFailure?.GetType().Name ?? "none");
    }

    // ---------------------------------------------------------------- coalescing keys
    {
        var a = JobCoalesceCore.Key("library.inspect", J("""{"path":"C:\\x.PcbLib","page":{"limit":5,"offset":0}}"""), false, false, "cli", 3);
        var b = JobCoalesceCore.Key("library.inspect", J("""{"page":{"offset":0,"limit":5},"path":"C:\\x.PcbLib"}"""), false, false, "cli; label=other", 3);
        Case("coalesce: same action and params (any member order) share a key", a is not null && a == b, $"{a} | {b}");
        Case("coalesce: different params never merge",
            a != JobCoalesceCore.Key("library.inspect", J("""{"path":"C:\\y.PcbLib","page":{"limit":5,"offset":0}}"""), false, false, "cli", 3)
            && a != JobCoalesceCore.Key("library.inspect", J("""{"path":"C:\\x.PcbLib","page":{"limit":5,"offset":5}}"""), false, false, "cli", 3)
            && a != JobCoalesceCore.Key("library.inspect", J("""{"path":"C:\\x.PcbLib","page":{"limit":5.0,"offset":0}}"""), false, false, "cli", 3));
        Case("coalesce: different actions never merge", a != JobCoalesceCore.Key("library.state.inspect", J("""{"path":"C:\\x.PcbLib","page":{"limit":5,"offset":0}}"""), false, false, "cli", 3));
        Case("coalesce: writes are never coalesced", JobCoalesceCore.Key("library.apply", J("{}"), true, false, "cli", 3) is null);
        Case("coalesce: self-test jobs are never coalesced", JobCoalesceCore.Key("library.inspect", J("{}"), false, true, "cli", 3) is null);
        Case("coalesce: UI and plugin actions are never coalesced",
            new[] { "system.worker.status", "show.component", "selection.set", "ui.focus", "workspace.open", "document.open" }.All(action => JobCoalesceCore.Key(action, J("{}"), false, false, "cli", 3) is null));
        Case("coalesce: different access mode never merges",
            JobCoalesceCore.Key("pcb.drc", J("{}"), false, false, "mcp; mode=read-only", 1) != JobCoalesceCore.Key("pcb.drc", J("{}"), false, false, "mcp; mode=full", 1)
            && JobCoalesceCore.Key("pcb.drc", J("{}"), false, false, "mcp; mode=full", 1) != JobCoalesceCore.Key("pcb.drc", J("{}"), false, false, "cli", 1));
        Case("coalesce: the free-text client label is not part of the identity",
            JobCoalesceCore.Key("pcb.drc", J("{}"), false, false, "mcp; mode=full; label=a", 1) == JobCoalesceCore.Key("pcb.drc", J("{}"), false, false, "mcp; mode=full; label=b", 1));
        Case("coalesce: never across a document change (epoch)", JobCoalesceCore.Key("pcb.drc", J("{}"), false, false, "cli", 1) != JobCoalesceCore.Key("pcb.drc", J("{}"), false, false, "cli", 2));
    }

    // ---------------------------------------------------------------- batching budget and fairness
    {
        var budget = DrainBudget.Default;
        Case("batch: budget is about 50 ms", budget == TimeSpan.FromMilliseconds(50));
        Case("batch: a read after a read under budget continues", DrainBudget.Continue(1, TimeSpan.FromMilliseconds(5), true, true, budget));
        Case("batch: a write never joins a batch", !DrainBudget.Continue(1, TimeSpan.FromMilliseconds(1), true, false, budget));
        Case("batch: nothing follows a write", !DrainBudget.Continue(1, TimeSpan.FromMilliseconds(1), false, true, budget));
        Case("batch: the visit ends at the budget", !DrainBudget.Continue(3, TimeSpan.FromMilliseconds(50), true, true, budget));
        Case("batch: at most 16 jobs per visit", !DrainBudget.Continue(DrainBudget.MaxJobsPerVisit, TimeSpan.Zero, true, true, budget));
        // Simulated queue: 40 reads of 2 ms, one long read of 400 ms in the middle, then reads; a write at the end.
        var jobs = Enumerable.Range(0, 20).Select(_ => (Read: true, Ms: 2.0)).Append((Read: true, Ms: 400.0))
            .Concat(Enumerable.Range(0, 20).Select(_ => (Read: true, Ms: 2.0))).Append((Read: false, Ms: 5.0)).Append((Read: true, Ms: 2.0)).ToList();
        var visits = new List<List<int>>();
        var position = 0;
        while (position < jobs.Count)
        {
            var visit = new List<int>();
            var elapsed = 0.0;
            var lastRead = false;
            while (position < jobs.Count)
            {
                if (visit.Count > 0 && !DrainBudget.Continue(visit.Count, TimeSpan.FromMilliseconds(elapsed), lastRead, jobs[position].Read, budget))
                    break;
                visit.Add(position);
                elapsed += jobs[position].Ms;
                lastRead = jobs[position].Read;
                position++;
            }
            visits.Add(visit);
        }
        var longVisit = visits.Single(visit => visit.Contains(20));
        Case("batch: a long job still yields (its visit ends right after it)", longVisit[^1] == 20, string.Join(",", longVisit));
        Case("batch: small reads share visits (fewer UI visits than jobs)", visits.Count < jobs.Count / 3, visits.Count.ToString());
        Case("batch: the write runs alone in its visit", visits.Single(visit => visit.Contains(41)).Count == 1);
        Case("batch: every visit stays within budget plus one job", visits.All(visit => visit.Take(visit.Count - 1).Sum(index => jobs[index].Ms) < budget.TotalMilliseconds));
        Case("batch: queue order is kept", visits.SelectMany(visit => visit).SequenceEqual(Enumerable.Range(0, jobs.Count)));
    }

    // ---------------------------------------------------------------- push: change signal and SSE framing
    {
        var signal = new JobChangeSignal();
        var seen = signal.Version;
        var waiter = signal.WaitAsync(seen, TimeSpan.FromSeconds(5));
        var pendingBefore = !waiter.IsCompleted;
        signal.Bump();
        Case("signal: a waiter wakes on the next change", pendingBefore && waiter.Wait(2000) && waiter.Result);
        Case("signal: a version already past returns at once", signal.WaitAsync(seen, TimeSpan.Zero).Result);
        var watch = Stopwatch.StartNew();
        var timedOut = !signal.WaitAsync(signal.Version, TimeSpan.FromMilliseconds(80)).Result;
        Case("signal: no change answers false at the timeout", timedOut && watch.ElapsedMilliseconds >= 60, watch.ElapsedMilliseconds.ToString());
        using var cancel = new CancellationTokenSource(50);
        var canceled = false;
        try { signal.WaitAsync(signal.Version, TimeSpan.FromSeconds(10), cancel.Token).Wait(); }
        catch (AggregateException ex) when (ex.InnerException is OperationCanceledException) { canceled = true; }
        Case("signal: plugin shutdown cancels a waiter", canceled);
        var text = Encoding.UTF8.GetString(SseFormat.Event("progress", 7, "{\"a\":1}"));
        Case("sse: event framing", text == "event: progress\nid: 7\ndata: {\"a\":1}\n\n", text);
        Case("sse: a payload stays on one data line", Encoding.UTF8.GetString(SseFormat.Event("done", 1, "{\n\"a\":1\r\n}")) == "event: done\nid: 1\ndata: {\"a\":1}\n\n");
        Case("sse: heartbeat is a comment", Encoding.UTF8.GetString(SseFormat.Heartbeat()).StartsWith(':'));
        Case("sse: retry hint", Encoding.UTF8.GetString(SseFormat.Retry(1000)) == "retry: 1000\n\n");
        var refused = false;
        try { SseFormat.Event("bad\nname", 1, "{}"); } catch (ArgumentException) { refused = true; }
        Case("sse: multi-line event names are refused", refused);
    }

    // ---------------------------------------------------------------- quiet scope and policy
    {
        var log = new List<string>();
        var errors = new List<string>();
        (string, Action, Action) Step(string name) => (name, () => log.Add("enter " + name), () => log.Add("exit " + name));
        var thrown = false;
        try
        {
            using var scope = new QuietScope([Step("process"), Step("messages")], (step, _) => errors.Add(step));
            throw new InvalidOperationException("action failed");
        }
        catch (InvalidOperationException ex) when (ex.Message == "action failed") { thrown = true; }
        Case("quiet: restored when the action throws (reverse order), the action's error kept",
            thrown && log.SequenceEqual(["enter process", "enter messages", "exit messages", "exit process"]), string.Join(" | ", log));
        log.Clear();
        var scope2 = new QuietScope([Step("process"), ("broken", () => throw new InvalidOperationException("no"), () => log.Add("exit broken")), Step("messages")], (step, _) => errors.Add(step));
        scope2.Dispose();
        Case("quiet: a step that fails to enter is skipped and never exited", !log.Contains("exit broken") && log.Contains("exit process") && log.Contains("exit messages") && scope2.Errors.Count == 1);
        log.Clear();
        var scope3 = new QuietScope([Step("process"), ("flaky", () => log.Add("enter flaky"), () => throw new InvalidOperationException("restore")), Step("messages")]);
        var disposeThrew = false;
        try { scope3.Dispose(); } catch (Exception) { disposeThrew = true; }
        Case("quiet: a restore error never stops the other restores and is never thrown", !disposeThrew && log.Contains("exit process") && log.Contains("exit messages") && scope3.Errors.Count == 1);
        log.Clear();
        scope3.Dispose();
        Case("quiet: restore runs once", log.Count == 0);

        Case("quiet policy: bulk without visual steps is quiet", QuietPolicy.ShouldQuiet("bulk.execute", true, J("""{"operations":[{"action":"pcb.component.move","params":{}},{"action":"pcb.rule.apply"}]}""")));
        Case("quiet policy: bulk with a render step stays loud", !QuietPolicy.ShouldQuiet("bulk.execute", true, J("""{"operations":[{"action":"pcb.component.move"},{"action":"render.library"}]}""")));
        Case("quiet policy: change sets and applies are quiet", QuietPolicy.ShouldQuiet("change_set.apply", true, J("{}")) && QuietPolicy.ShouldQuiet("library.state.apply", true, J("{}")) && QuietPolicy.ShouldQuiet("project.converge", true, J("{}")));
        Case("quiet policy: never for reads", !QuietPolicy.ShouldQuiet("bulk.execute", false, J("{}")));
        Case("quiet policy: never for jobs that render or capture", !QuietPolicy.ShouldQuiet("library.model.preview.apply", true, J("{}")) && !QuietPolicy.ShouldQuiet("render.apply", true, J("{}")) && !QuietPolicy.ShouldQuiet("visual.capture.apply", true, J("{}")));
        Case("quiet policy: single writes outside batches stay as they are", !QuietPolicy.ShouldQuiet("pcb.component.move", true, J("{}")));
        Case("quiet policy: server.json switch off", !QuietPolicy.ShouldQuiet("bulk.execute", true, J("{}"), enabled: false));
    }

    // ---------------------------------------------------------------- quiet gate (capture / dialog restores early)
    {
        var log = new List<string>();
        var scope = new QuietScope([("process", () => log.Add("enter"), () => log.Add("exit"))]);
        QuietGate.Enter(scope);
        var wasActive = QuietGate.Active;
        var restored = QuietGate.BeforeVisualWork();      // a capture or an expected dialog
        var second = QuietGate.BeforeVisualWork();
        QuietGate.Exit();                                 // the job's finally
        Case("quiet gate: a capture or dialog restores screen updates before it runs", wasActive && restored && !QuietGate.Active && log.SequenceEqual(["enter", "exit"]), string.Join(",", log));
        Case("quiet gate: restore happens once (the job's finally is then a no-op)", !second && log.Count(item => item == "exit") == 1);
        var leftover = new QuietScope([("process", () => log.Add("enter2"), () => log.Add("exit2"))]);
        QuietGate.Enter(leftover);
        QuietGate.Enter(null);
        Case("quiet gate: a new job never inherits an open scope", log.Contains("exit2") && !QuietGate.Active);
    }

    // ---------------------------------------------------------------- warm-up
    {
        var at = new DateTimeOffset(2026, 12, 5, 8, 0, 0, TimeSpan.Zero);
        var off = new WarmUpState();
        Case("warm-up: switch off never runs", !off.ShouldRun(false, true, at) && !off.ShouldRun(false, true, at.AddMinutes(1)) && off.Status == "off");
        Case("warm-up: switch off panel line", off.PanelLine(false) == "Warm-up: off (server.json warmUpAtStart)");
        var on = new WarmUpState();
        var early = on.ShouldRun(true, true, at) || on.ShouldRun(true, true, at.AddSeconds(2));
        var busyReset = on.ShouldRun(true, false, at.AddSeconds(3)) || on.ShouldRun(true, true, at.AddSeconds(4)) || on.ShouldRun(true, true, at.AddSeconds(6));
        var runs = on.ShouldRun(true, true, at.AddSeconds(7.5));
        var again = on.ShouldRun(true, true, at.AddSeconds(30));
        Case("warm-up: waits until Altium has been idle for 3 s (busy restarts the wait)", !early && !busyReset && runs, $"{early} {busyReset} {runs}");
        Case("warm-up: one engine per idle window", !again && on.Status == "running" && on.NextServer == "PCB");
        on.Record("PCB", "started", 812.4);
        var secondEarly = on.ShouldRun(true, true, at.AddSeconds(31)) || on.ShouldRun(true, true, at.AddSeconds(32));
        var secondBusy = on.ShouldRun(true, false, at.AddSeconds(33.5));
        var second = on.ShouldRun(true, true, at.AddSeconds(34)) || on.ShouldRun(true, true, at.AddSeconds(37.5));
        Case("warm-up: the next engine waits for a fresh 3 s idle window (no skipped engines)", !secondEarly && !secondBusy && second && on.NextServer == "SCH" && on.Status == "running", $"{secondEarly} {secondBusy} {second} {on.NextServer}");
        on.Record("SCH", "already-running", 0.1);
        on.Record("PCB3D", "not-installed", 0.2);
        var afterDone = on.ShouldRun(true, true, at.AddSeconds(90));
        Case("warm-up: runs once per session", !afterDone && on.NextServer is null);
        var health = JsonSerializer.Serialize(on.Health(true));
        var failing = new WarmUpState();
        failing.Record("PCB", "failed", 5, "boom"); failing.Record("SCH", "started", 1); failing.Record("PCB3D", "started", 1);
        Case("warm-up: a failed engine marks the warm-up failed", failing.Status == "failed" && failing.PanelLine(true).Contains("errors"));
        Case("warm-up: health names each engine", health.Contains("\"status\":\"done\"") && health.Contains("\"server\":\"PCB3D\"") && health.Contains("\"outcome\":\"started\""), health);
        Case("warm-up: panel line when done", on.PanelLine(true) == "Warm-up: engines ready (0.8 s)", on.PanelLine(true));
        Case("warm-up: the engines are PCB, schematic and 3D", WarmUpState.Servers.SequenceEqual(["PCB", "SCH", "PCB3D"]));
        var guarded = new WarmUpState();
        var guardTime = at.AddSeconds(120);
        var beforeGuard = guarded.ShouldRun(true, true, at.AddSeconds(10), guardTime) || guarded.ShouldRun(true, true, at.AddSeconds(119), guardTime);
        var afterGuard = !guarded.ShouldRun(true, true, at.AddSeconds(121), guardTime) && guarded.ShouldRun(true, true, at.AddSeconds(124.5), guardTime);
        Case("warm-up: never inside Altium's 120 s cold-start window (server registry crash)", !beforeGuard && afterGuard && WarmUpState.ColdStartGuard == TimeSpan.FromSeconds(120), $"{beforeGuard} {afterGuard}");
    }
}
finally
{
    try { Directory.Delete(root, true); } catch { }
}
Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
