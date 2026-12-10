using System.Text.Json;
using Etch.Plugin;

// usage: PipeTests: incremental Messages capture, keep-open hand-off for queued jobs, DRC collision block from the main pass.
var passed = 0;
var failed = 0;
void Case(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine("PASS " + name); }
    else { failed++; Console.WriteLine("FAIL " + name + ": " + detail); }
}

NativeMessage Row(int index, string text, string messageClass = "[Info]") => MessageCaptureCore.Message(index, messageClass, text, "Compiler", "Board.PcbDoc", 3, "PCB:Jump", "Object=" + text);
List<NativeMessage?> Panel(IEnumerable<string> texts) => texts.Select((text, index) => (NativeMessage?)Row(index, text, text.StartsWith("E", StringComparison.Ordinal) ? "[Error]" : "[Info]")).ToList();
string Json(object value) => JsonSerializer.Serialize(value);
string SnapshotKey(MessagePanelSnapshot value) => Json(new { value.TotalCount, value.CapturedFromIndex, value.CapturedCount, value.Truncated, value.MaxErrorLevel, rows = value.Messages.Select(row => row.Index + ":" + row.Signature) });
string DeltaKey(MessagePanelSnapshot before, MessagePanelSnapshot after) => Json(MessageCaptureCore.Delta(before, after).Delta);

var root = Path.Combine(Path.GetTempPath(), "etch-pipe-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    // ---------------------------------------------------------------- capture truncation vs the inline sample
    {
        var panel = new FakePanel(Panel(Enumerable.Range(0, 100).Select(index => "I" + index)), 0);
        var before = MessageCaptureCore.ReadFull(panel);
        panel.Append(Panel(Enumerable.Range(0, 67).Select(index => (index == 66 ? "E" : "W") + "fpc" + index)).Select(row => row!), 2);
        var delta = MessageCaptureCore.Delta(before, MessageCaptureCore.ReadFull(panel)).Delta;
        Case("messages: more than 64 added rows with every row captured are not a capture truncation",
            delta.AddedTruncated && !MessageCaptureCore.CaptureIncomplete(delta) && delta.NewErrorCount == 1 && delta.NewErrors.Count == 1, Json(delta));
    }
    {
        // O03-MSGTRUNC1: a footprint-comparison run adds more new error rows than the inline sample holds; every row
        // is captured, so the validation findings get all of them (the fatal row included), not the 64-row sample.
        var panel = new FakePanel(Panel(Enumerable.Range(0, 100).Select(index => "I" + index)), 0);
        var before = MessageCaptureCore.ReadFull(panel);
        panel.Append(Panel(Enumerable.Range(0, 67).Select(index => "Efpc" + index)).Select(row => row!), 2);
        var delta = MessageCaptureCore.Delta(before, MessageCaptureCore.ReadFull(panel)).Delta;
        Case("messages: more than 64 new errors with every row captured are all handed to the validation findings",
            !MessageCaptureCore.CaptureIncomplete(delta) && delta.NewErrorCount == 67 && delta.NewErrors.Count == MessageCaptureCore.InlineDeltaSample
            && delta.CapturedNewErrors.Count == 67 && delta.CapturedNewErrors[0].Text == "Efpc0" && !Json(delta).Contains("CapturedNewErrors", StringComparison.Ordinal), Json(delta));
    }
    {
        var panel = new FakePanel(Panel(Enumerable.Range(0, 10).Select(index => "I" + index)), 0);
        var before = MessageCaptureCore.ReadFull(panel);
        panel.Append(Panel(Enumerable.Range(0, 5100).Select(index => "Ewin" + index)).Select(row => row!), 2);
        var delta = MessageCaptureCore.Delta(before, MessageCaptureCore.ReadFull(panel)).Delta;
        Case("messages: added rows past the 5000-row window are a capture truncation", MessageCaptureCore.CaptureIncomplete(delta), Json(delta));
    }
    // ---------------------------------------------------------------- incremental Messages capture
    {
        var panel = new FakePanel(Panel(Enumerable.Range(0, 3600).Select(index => "I" + index)), 0);
        var first = MessageCaptureCore.ReadFull(panel);
        panel.Reads = 0;
        var again = MessageCaptureCore.ReadIncremental(panel, first);
        Case("messages: an unchanged panel reuses the snapshot (a few probe rows, no full read)",
            again.Capture == "reused" && panel.Reads <= 12 && SnapshotKey(again) == SnapshotKey(first), $"capture={again.Capture} reads={panel.Reads}");
    }
    {
        var panel = new FakePanel(Panel(Enumerable.Range(0, 3600).Select(index => "I" + index)), 1);
        var before = MessageCaptureCore.ReadFull(panel);
        panel.Append(Panel(Enumerable.Range(0, 40).Select(index => (index % 7 == 0 ? "E" : "W") + index)).Select(row => row!), 2);
        panel.Reads = 0;
        var incremental = MessageCaptureCore.ReadIncremental(panel, before);
        var appendedReads = panel.Reads;
        var full = MessageCaptureCore.ReadFull(panel);
        Case("messages: appended rows read only the new rows and give the full read's snapshot",
            incremental.Capture == "appended" && appendedReads <= 12 + 40 && SnapshotKey(incremental) == SnapshotKey(full), $"capture={incremental.Capture} reads={appendedReads}");
        Case("messages: incremental and full delta are equal (new errors for Messages-judged actions too)",
            DeltaKey(before, incremental) == DeltaKey(before, full) && MessageCaptureCore.Delta(before, incremental).Delta.NewErrorCount == 6);
    }
    {
        var panel = new FakePanel(Panel(Enumerable.Range(0, 500).Select(index => "I" + index)), 0);
        var before = MessageCaptureCore.ReadFull(panel);
        panel.Replace(Panel(Enumerable.Range(0, 500).Select(index => "R" + index)), 0);
        var incremental = MessageCaptureCore.ReadIncremental(panel, before);
        var full = MessageCaptureCore.ReadFull(panel);
        var delta = MessageCaptureCore.Delta(before, incremental).Delta;
        Case("messages: a panel reset to the same count is a full read with the full read's delta",
            incremental.Capture == "full" && DeltaKey(before, incremental) == DeltaKey(before, full) && delta.PanelResetDetected && delta.RemovedCount == 500, $"capture={incremental.Capture}");
    }
    {
        var panel = new FakePanel(Panel(Enumerable.Range(0, 4990).Select(index => "I" + index)), 0);
        var before = MessageCaptureCore.ReadFull(panel);
        panel.Append(Panel(Enumerable.Range(0, 50).Select(index => "N" + index)).Select(row => row!), 0);
        var incremental = MessageCaptureCore.ReadIncremental(panel, before);
        var full = MessageCaptureCore.ReadFull(panel);
        Case("messages: truncation at 5000 (the window slides) equals a full read",
            incremental.Capture == "appended" && incremental.Truncated && incremental.CapturedFromIndex == 40 && incremental.CapturedCount == 5000
            && SnapshotKey(incremental) == SnapshotKey(full) && DeltaKey(before, incremental) == DeltaKey(before, full), $"capture={incremental.Capture} from={incremental.CapturedFromIndex}");
        var bigger = new FakePanel(Panel(Enumerable.Range(0, 6000).Select(index => "I" + index)), 0);
        var start = MessageCaptureCore.ReadFull(bigger);
        bigger.Append(Panel(Enumerable.Range(0, 6000).Select(index => "M" + index)).Select(row => row!), 0);
        var jump = MessageCaptureCore.ReadIncremental(bigger, start);
        Case("messages: more than 5000 new rows read only the new window",
            SnapshotKey(jump) == SnapshotKey(MessageCaptureCore.ReadFull(bigger)) && jump.CapturedFromIndex == 7000 && DeltaKey(start, jump) == DeltaKey(start, MessageCaptureCore.ReadFull(bigger)));
    }
    {
        var panel = new FakePanel(Panel(Enumerable.Range(0, 100).Select(index => "E" + index)), 3);
        var before = MessageCaptureCore.ReadFull(panel);
        panel.MaxError = 0;
        var lower = MessageCaptureCore.ReadIncremental(panel, before);
        panel.MaxError = 3;
        panel.Truncate(80);
        var shorter = MessageCaptureCore.ReadIncremental(panel, before);
        var nullRows = new FakePanel(Panel(Enumerable.Range(0, 20).Select(index => "I" + index)), 0);
        nullRows.Rows[5] = null;
        var gap = MessageCaptureCore.ReadFull(nullRows);
        var afterGap = MessageCaptureCore.ReadIncremental(nullRows, gap);
        Case("messages: a lower max level, a shorter panel or an earlier null row force a full read",
            lower.Capture == "full" && shorter.Capture == "full" && afterGap.Capture == "full", $"{lower.Capture} {shorter.Capture} {afterGap.Capture}");
    }
    {
        // Random histories: an incremental chain and a full-read chain give the same snapshots and deltas at every step.
        var random = new Random(1234);
        var mismatches = 0;
        var modes = new HashSet<string>();
        for (var run = 0; run < 60; run++)
        {
            var panel = new FakePanel(Panel(Enumerable.Range(0, random.Next(0, 6200)).Select(index => "S" + run + "-" + index)), 0);
            var previousIncremental = MessageCaptureCore.ReadIncremental(panel, null);
            var previousFull = MessageCaptureCore.ReadFull(panel);
            for (var step = 0; step < 12; step++)
            {
                switch (random.Next(4))
                {
                    case 0: break;
                    case 1: panel.Append(Panel(Enumerable.Range(0, random.Next(1, 300)).Select(index => (random.Next(5) == 0 ? "E" : "I") + run + "-" + step + "-" + index)).Select(row => row!), random.Next(0, 4)); break;
                    case 2: panel.Replace(Panel(Enumerable.Range(0, random.Next(0, 5500)).Select(index => "C" + run + "-" + step + "-" + index)), random.Next(0, 4)); break;
                    default: panel.Truncate(random.Next(0, panel.Rows.Count + 1)); break;
                }
                var incremental = MessageCaptureCore.ReadIncremental(panel, previousIncremental);
                var full = MessageCaptureCore.ReadFull(panel);
                modes.Add(incremental.Capture);
                if (SnapshotKey(incremental) != SnapshotKey(full) || DeltaKey(previousIncremental, incremental) != DeltaKey(previousFull, full))
                    mismatches++;
                previousIncremental = incremental;
                previousFull = full;
            }
        }
        Case("messages: random histories: incremental snapshots and deltas equal full reads", mismatches == 0 && modes.SetEquals(["full", "reused", "appended"]), $"mismatches={mismatches} modes={string.Join(",", modes)}");
    }
    {
        var hostOnly = MessageCaptureCore.HostOnlyActions.All(MessageCaptureCore.IsHostOnly) && !MessageCaptureCore.IsHostOnly("pcb.drc") && !MessageCaptureCore.IsHostOnly("outjob.run");
        var last = MessageCaptureCore.ReadFull(new FakePanel(Panel(["E1", "I2"]), 2));
        var skipped = MessageCaptureCore.Skipped(last);
        var delta = MessageCaptureCore.SkippedDelta();
        Case("messages: host-only actions skip the read (no delta, nothing needs attention)",
            hostOnly && MessageCaptureCore.HostOnlyActions.Length == 3 && skipped.Capture == "skipped" && skipped.TotalCount == 2 && MessageCaptureCore.Skipped(null).TotalCount == 0
            && delta.AddedCount == 0 && !delta.RequiresAttention && MessageCaptureCore.ReadIncremental(new FakePanel(Panel(["E1", "I2"]), 2), skipped).Capture == "full");
    }
    {
        var big = MessageCaptureCore.ReadFull(new FakePanel(Panel(Enumerable.Range(0, 100).Select(index => "I" + index)), 0));
        var bigPanel = new FakePanel(Panel(Enumerable.Range(0, 100).Select(index => "I" + index)), 0);
        var unchanged = MessageCaptureCore.ReadIncremental(bigPanel, big);
        var (sameDelta, sameAdded) = MessageCaptureCore.Delta(big, unchanged);
        bigPanel.Append([Row(100, "W100", "[Warning]")], 0);
        var grown = MessageCaptureCore.ReadIncremental(bigPanel, unchanged);
        var (grownDelta, grownAdded) = MessageCaptureCore.Delta(unchanged, grown);
        var reset = MessageCaptureCore.ReadFull(new FakePanel(Panel(["X"]), 0));
        var (resetDelta, resetAdded) = MessageCaptureCore.Delta(big, reset);
        var small = MessageCaptureCore.ReadFull(new FakePanel(Panel(["I0"]), 0));
        var smallAfter = MessageCaptureCore.ReadFull(new FakePanel(Panel(["I0", "E1"]), 1));
        var (smallDelta, smallAdded) = MessageCaptureCore.Delta(small, smallAfter);
        Case("messages: the artifact is written only when messages changed (and the inline samples cannot hold it)",
            !MessageCaptureCore.ShouldWriteArtifact("job", big, unchanged, sameAdded.Count, sameDelta)
            && MessageCaptureCore.ShouldWriteArtifact("job", unchanged, grown, grownAdded.Count, grownDelta)
            && MessageCaptureCore.ShouldWriteArtifact("job", big, reset, resetAdded.Count, resetDelta) && resetDelta.PanelResetDetected
            && !MessageCaptureCore.ShouldWriteArtifact("job", small, smallAfter, smallAdded.Count, smallDelta)
            && !MessageCaptureCore.ShouldWriteArtifact(null, unchanged, grown, grownAdded.Count, grownDelta));
    }

    // ---------------------------------------------------------------- keep a document open for a queued job
    {
        var board = Path.Combine(root, "Board.PcbDoc");
        var other = Path.Combine(root, "Other.PcbDoc");
        QueuedDocumentJob Read(string action, string path, bool drc = false) => new(action, false, drc, [path]);
        QueuedDocumentJob Write(string action, string path) => new(action, true, false, [path]);
        Case("handoff: kept only when a job for the same document is queued",
            DocumentHandoffCore.Keep(true, false, true, false, board, [Read("render.document", other), Read("render.document", board)])
            && !DocumentHandoffCore.Keep(true, false, true, false, board, [Read("render.document", other)])
            && !DocumentHandoffCore.Keep(true, false, true, false, board, []));
        Case("handoff: the first queued job naming the document decides (a write next closes it)",
            !DocumentHandoffCore.Keep(true, false, true, false, board, [Write("pcb.place_component", board), Read("render.document", board)])
            && !DocumentHandoffCore.Keep(true, false, true, false, board, [Read("pcb.inspect", board)])
            && DocumentHandoffCore.Keep(true, false, true, false, board, [Read("pcb.drc", board), Write("pcb.place_component", board)]));
        Case("handoff: a failed job, a modified document or a job that is not an eligible read closes it",
            !DocumentHandoffCore.Keep(false, false, true, false, board, [Read("render.document", board)])
            && !DocumentHandoffCore.Keep(true, true, true, false, board, [Read("render.document", board)])
            && !DocumentHandoffCore.Keep(true, false, false, false, board, [Read("render.document", board)])
            && !DocumentHandoffCore.Eligible("render.document", mutating: true) && DocumentHandoffCore.Eligible("pcb.drc", mutating: false));
        Case("handoff: a board with DRC violations goes only to a job that clears them first",
            !DocumentHandoffCore.Keep(true, false, true, DocumentHandoffCore.ViolationsAfter(false, "pcb.drc", false), board, [Read("render.document", board)])
            && DocumentHandoffCore.Keep(true, false, true, DocumentHandoffCore.ViolationsAfter(false, "pcb.drc", false), board, [Read("render.document", board, drc: true)])
            && DocumentHandoffCore.Keep(true, false, true, true, board, [Read("pcb.drc", board)])
            && !DocumentHandoffCore.ViolationsAfter(true, "render.document", true) && DocumentHandoffCore.ViolationsAfter(true, "render.document", false)
            && !DocumentHandoffCore.ViolationsAfter(false, "render.library", false));
        Case("handoff: paths compare normalized and case-insensitively",
            DocumentHandoffCore.NextFor(board.ToUpperInvariant(), [Read("render.document", Path.Combine(root, ".", "board.pcbdoc"))]) is not null);
    }
    {
        var board = Path.Combine(root, "Kept.PcbDoc");
        File.WriteAllText(board, "AAAA-board-content");
        var store = new DocumentHandoffStore();
        var now = DateTimeOffset.UtcNow;
        var kept = store.Keep(board, false, now);
        var fresh = !store.Stale(board, now);
        var stamp = File.GetLastWriteTimeUtc(board);
        File.WriteAllText(board, "BBBB-board-content");   // same length
        File.SetLastWriteTimeUtc(board, stamp);           // same time
        var sameLengthAndTime = new FileInfo(board).Length == "AAAA-board-content".Length && File.GetLastWriteTimeUtc(board) == stamp;
        Case("handoff: staleness is the file's content hash, not its length or time", kept && fresh && sameLengthAndTime && store.Stale(board, now));
        store.Keep(board, false, now);
        var aged = store.Stale(board, now + DocumentHandoffCore.MaximumAge) && !store.Stale(board, now + TimeSpan.FromMinutes(29));
        File.Delete(board);
        Case("handoff: a kept document goes stale after 30 minutes or when its file is gone", aged && store.Stale(board, now) && !store.Keep(Path.Combine(root, "gone.PcbDoc"), false, now));
        store.Keep(Path.Combine(root, "missing.PcbDoc"), false, now);
        var other = Path.Combine(root, "Two.PcbDoc");
        File.WriteAllText(other, "two");
        store.Keep(other, true, now);
        var drained = store.Entries.Where(entry => DocumentHandoffCore.NextFor(entry.Path, []) is null).Select(entry => entry.Path).ToArray();
        foreach (var path in drained)
            store.Forget(path);
        Case("handoff: nothing stays kept once the queue for the document is empty", store.Count == 0 && drained.Length == 2, $"count={store.Count} drained={drained.Length}");
    }

    // ---------------------------------------------------------------- DRC collision block from the main pass
    {
        const string text = "Warnings|Total|0\nRule Violations|Clearance Constraint (Gap=7mil) (All),(All)|5\nRule Violations|Component Clearance Constraint ( Horizontal Gap = 10mil, Vertical Gap = 10mil ) (All),(All) |3\r\nRule Violations|Component Clearance Constraint ( Horizontal Gap = 0mil ) (InComponent('J1')),(All)|2\nRule Violations|Total|10\n";
        const string html = "<table><tr><th class=\"column1\">Rule Violations</th><th class=\"column2\">Count</th></tr>\n<tr class=\"onmouseout_odd\"><td class=\"column1\"><a href=\"#IDA\">Clearance Constraint (Gap=7mil) (All),(All)</a></td>\n<td class=\"column2\">5</td>\n</tr><tr><td class=\"column1\"><a href=\"#IDB\">Component Clearance Constraint ( Horizontal Gap = 10mil ) (InComponent(&#39;J1&#39;)),(All)</a></td>\n<td class=\"column2\">4</td></tr><tr><td class=\"column1\">Total</td><td class=\"column2\">9</td></tr></table>";
        Case("drc: kind-24 rows of a text report are summed (electrical clearance rows are not)", DrcCollisionCore.Kind24ReportCount(text, html: false) == 5);
        Case("drc: kind-24 rows of an HTML report are summed", DrcCollisionCore.Kind24ReportCount(html, html: true) == 4);
        Case("drc: a report without a kind-24 row gives no count", DrcCollisionCore.Kind24ReportCount("Warnings|Total|0\nRule Violations|Total|0\n", false) is null
            && DrcCollisionCore.Kind24ReportCount("<table></table>", true) is null);
        int[] withKind24 = [3, 24, 41];
        Case("drc: the main pass may stand in only for as-authored rules, kind 24 in its set, violation objects on and an enabled rule",
            DrcCollisionCore.MainPassMayCover(true, "as-authored", withKind24, true, true)
            && !DrcCollisionCore.MainPassMayCover(false, "as-authored", withKind24, true, true)
            && !DrcCollisionCore.MainPassMayCover(true, "enforce-body", withKind24, true, true)
            && !DrcCollisionCore.MainPassMayCover(true, "as-authored", [3, 41], true, true)
            && !DrcCollisionCore.MainPassMayCover(true, "as-authored", withKind24, false, true)
            && !DrcCollisionCore.MainPassMayCover(true, "as-authored", withKind24, true, false));
        Case("drc: the main pass covered it only when not truncated, under the collision limit and both counts agree",
            DrcCollisionCore.MainPassCovered(120, 500, 7, 10000, 7)
            && !DrcCollisionCore.MainPassCovered(500, 500, 7, 10000, 7)
            && !DrcCollisionCore.MainPassCovered(120, 500, 7, 7, 7)
            && !DrcCollisionCore.MainPassCovered(120, 500, 7, 10000, 6)
            && !DrcCollisionCore.MainPassCovered(120, 500, 7, 10000, null));
    }
    {
        // Panel unchanged: the after-job read is the reused snapshot, so the delta skips the row comparison.
        var panel = new FakePanel(Panel(Enumerable.Range(0, 3674).Select(index => (index % 9 == 0 ? "E" : index % 5 == 0 ? "W" : "I") + index)), 2);
        var before = MessageCaptureCore.ReadFull(panel);
        var after = MessageCaptureCore.ReadIncremental(panel, before);
        var fast = MessageCaptureCore.Delta(before, after);
        var compared = MessageCaptureCore.Compare(before, after);
        Case("messages: an unchanged panel skips the row comparison and gives the comparison's empty delta",
            after.Capture == "reused" && MessageCaptureCore.Unchanged(before, after) && fast.Added.Count == 0 && fast.Delta.AddedCount == 0
            && fast.Delta.RemovedCount == 0 && fast.Delta.CurrentErrorCapturedCount == compared.Delta.CurrentErrorCapturedCount
            && fast.Delta.RequiresAttention && Json(fast.Delta) == Json(compared.Delta), $"capture={after.Capture}");
        // Any doubt is not "unchanged": a full read, a copied row list, a different level, count or window, a capture error.
        var doubts = new[]
        {
            MessageCaptureCore.ReadFull(panel),
            after with { Messages = after.Messages.ToList() },
            after with { Capture = "full" },
            after with { MaxErrorLevel = 3 },
            after with { TotalCount = after.TotalCount + 1 },
            after with { CapturedFromIndex = 1 },
            after with { CapturedCount = after.CapturedCount - 1 },
            after with { Truncated = true },
            after with { CaptureError = "read failed" },
        };
        var failedBefore = before with { CaptureError = "read failed" };
        Case("messages: any doubt about an unchanged panel runs the full comparison",
            doubts.All(doubt => !MessageCaptureCore.Unchanged(before, doubt) && Json(MessageCaptureCore.Delta(before, doubt).Delta) == Json(MessageCaptureCore.Compare(before, doubt).Delta))
            && !MessageCaptureCore.Unchanged(failedBefore, failedBefore with { Capture = "reused" })
            && !MessageCaptureCore.Unchanged(after, before));
    }
    // ---------------------------------------------------------------- stable DRC violation order
    {
        // The same violations as two runs (separate pass and main pass) report them: shuffled, with per-run names
        // ("0007: ...") and per-run violation ids. The stable order must not depend on either.
        var identities = new List<(string? Rule, string? RuleId, string? First, string? Second, string? Descriptor, string? Description)>();
        for (var index = 0; index < 60; index++)
            identities.Add(("Rule" + index % 3, "R" + index % 3, index % 11 == 0 ? null : "P" + index % 7, "Q" + index % 5, "Component / Component", "gap " + index));
        IEnumerable<(string Name, string Uid, int Identity)> Run(int seed)
        {
            var random = new Random(seed);
            return identities.Select((_, index) => index).OrderBy(_ => random.Next()).Select((identity, row) => ($"{row + 1:0000}: Component / Component", Guid.NewGuid().ToString("N")[..8], identity)).ToArray();
        }
        string?[] Key((string Name, string Uid, int Identity) value)
        {
            var id = identities[value.Identity];
            return DrcCollisionCore.ViolationKey(id.Rule, id.RuleId, id.First, id.Second, id.Descriptor, id.Description);
        }
        var separate = DrcCollisionCore.Ordered(Run(1), Key).Select(value => value.Identity).ToArray();
        var main = DrcCollisionCore.Ordered(Run(2), Key).Select(value => value.Identity).ToArray();
        var again = DrcCollisionCore.Ordered(Run(3), Key).Select(value => value.Identity).ToArray();
        var keys = separate.Select(identity => Key(("", "", identity))).ToArray();
        var sorted = keys.Zip(keys.Skip(1)).All(pair => string.CompareOrdinal(string.Join("|", pair.First.Select(part => part is null ? "" : "~" + part)), string.Join("|", pair.Second.Select(part => part is null ? "" : "~" + part))) <= 0);
        Case("drc: violations sort by rule, object ids, descriptor and description, the same in every run and both collision paths",
            separate.SequenceEqual(main) && main.SequenceEqual(again) && separate.Distinct().Count() == 60 && sorted && keys[0][2] is null,
            $"separate={string.Join(",", separate.Take(8))} main={string.Join(",", main.Take(8))}");
        var tied = DrcCollisionCore.Ordered(new[] { ("b", 1), ("a", 2), ("b", 3), ("a", 4) }, value => new string?[] { value.Item1 }).Select(value => value.Item2);
        var nameOnly = DrcCollisionCore.ViolationKey("Rule", "R", "P", "Q", "d", "x");
        Case("drc: the order key leaves out the per-run name and id; equal keys keep their incoming order",
            tied.SequenceEqual([2, 4, 1, 3]) && nameOnly.Length == 6 && !nameOnly.Any(part => part is not null && part.Contains(':')));
    }
    {
        // H187: designators hidden by default; opt-in shows; hide/show rows round-trip; new-component diff.
        Case("designators: placed components are hidden unless the call opts in",
            !DesignatorVisibilityCore.PlacedVisible(null) && !DesignatorVisibilityCore.PlacedVisible(false) && DesignatorVisibilityCore.PlacedVisible(true));
        Case("designators: design.pcb overlay hides the designator by default, keeps the comment",
            !DesignatorVisibilityCore.OverlayDefault("designator", null) && DesignatorVisibilityCore.OverlayDefault("comment", null));
        Case("designators: show_designators (H188 profile default) shows the overlay designator; false keeps it hidden",
            DesignatorVisibilityCore.OverlayDefault("designator", true) && !DesignatorVisibilityCore.OverlayDefault("designator", false)
            && DesignatorVisibilityCore.OverlayDefault("comment", false));
        var parsed = new[] { DesignatorVisibilityCore.Parse(null), DesignatorVisibilityCore.Parse("hidden"), DesignatorVisibilityCore.Parse("shown"), DesignatorVisibilityCore.Parse("off") };
        Case("designators: visibility parses hidden/shown and refuses anything else",
            parsed[0] == (null, true) && parsed[1] == (false, true) && parsed[2] == (true, true) && !parsed[3].Valid);
        var board = new[] { ("R2", true), ("C1", false), ("R10", true) };
        var hide = DesignatorVisibilityCore.Plan(board, null, false, out var none);
        var hidden = board.Select(value => (value.Item1, false)).ToArray();
        var again = DesignatorVisibilityCore.Plan(hidden, null, false, out _);
        var show = DesignatorVisibilityCore.Plan(hidden, ["r10"], true, out var missingNone);
        _ = DesignatorVisibilityCore.Plan(board, ["R10", "X9"], true, out var missing);
        Case("designators: bulk hide plans hide/noop rows, re-plans to noop after apply, per-designator show and missing names",
            string.Join(",", hide.Select(row => $"{row.Designator}:{row.Op}")) == "C1:noop,R10:hide,R2:hide" && none.Length == 0
            && again.All(row => row.Op == "noop") && show.Length == 1 && show[0].Op == "show" && missingNone.Length == 0
            && missing.SequenceEqual(["X9"]),
            string.Join(",", hide.Select(row => $"{row.Designator}:{row.Op}")));
        Case("designators: only components a native create added are new",
            DesignatorVisibilityCore.Added(["uid:A", "uid:B"], ["uid:a", "uid:C", "uid:B", "uid:C"]).SequenceEqual(["uid:C"]));
    }
}
finally { try { Directory.Delete(root, true); } catch { } }

Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

/// <summary>A Messages panel as a list; counts row reads.</summary>
internal sealed class FakePanel(List<NativeMessage?> rows, int maxError) : IMessageRowSource
{
    internal List<NativeMessage?> Rows { get; private set; } = rows;
    internal int MaxError { get; set; } = maxError;
    internal int Reads { get; set; }
    public int Count() => Rows.Count;
    public int MaxErrorLevel() => MaxError;
    public NativeMessage? Row(int index)
    {
        Reads++;
        return index >= 0 && index < Rows.Count && Rows[index] is { } row ? row with { Index = index } : null;
    }
    internal void Append(IEnumerable<NativeMessage> added, int maxError)
    {
        Rows.AddRange(added);
        MaxError = Math.Max(MaxError, maxError);
    }
    internal void Replace(List<NativeMessage?> replaced, int maxError)
    {
        Rows = replaced;
        MaxError = maxError;
    }
    internal void Truncate(int count) => Rows = Rows.Take(count).ToList();
}
