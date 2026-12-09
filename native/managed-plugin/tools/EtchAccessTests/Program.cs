using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.Plugin;

// usage: EtchAccessTests — pause policy, pause state file, access-log writer/reader/redaction/rotation.
var passed = 0;
var failed = 0;
void Case(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine("PASS " + name); }
    else { failed++; Console.WriteLine("FAIL " + name + ": " + detail); }
}
var root = Path.Combine(Path.GetTempPath(), "etch-access-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    // ---------------------------------------------------------------- pause policy
    Case("paused: a mutating job is refused", EtchPauseCore.RefusesJob(true, mutating: true, selfTest: false));
    Case("paused: a self-test job is refused", EtchPauseCore.RefusesJob(true, mutating: false, selfTest: true));
    Case("paused: a read job runs", !EtchPauseCore.RefusesJob(true, mutating: false, selfTest: false));
    Case("not paused: every job runs", !EtchPauseCore.RefusesJob(false, true, true));
    Case("paused: changing routes are refused", EtchPauseCore.ChangingRoutes.All(route => EtchPauseCore.RefusesRoute(true, "POST", route)));
    Case("paused: reads, job cancel and the dialog-latch clear pass",
        !EtchPauseCore.RefusesRoute(true, "GET", "/v1/artifacts/content") && !EtchPauseCore.RefusesRoute(true, "POST", "/v1/artifacts/batch/hashes")
        && !EtchPauseCore.RefusesRoute(true, "POST", "/v1/artifacts/batch/read") && !EtchPauseCore.RefusesRoute(true, "POST", "/v1/jobs/abc/cancel")
        && !EtchPauseCore.RefusesRoute(true, "POST", "/v1/dialog-policy/clear") && !EtchPauseCore.RefusesRoute(true, "GET", "/v1/access-log"));
    Case("paused: a batch write is refused like a single-file write",
        EtchPauseCore.RefusesRoute(true, "POST", "/v1/artifacts/batch/write") && EtchPauseCore.RefusesRoute(true, "POST", "/v1/artifacts/content"));
    Case("not paused: no route is refused", EtchPauseCore.ChangingRoutes.All(route => !EtchPauseCore.RefusesRoute(false, "POST", route)));
    Case("code and hint", EtchPauseCore.Code == "ETCH_PAUSED" && EtchPauseCore.Hint == "etch changes are paused by the user in Altium's etch panel; reads still work");
    Case("no route can clear the pause", !EtchPauseCore.ChangingRoutes.Any(route => route.Contains("pause", StringComparison.OrdinalIgnoreCase)));

    // ---------------------------------------------------------------- pause state file
    var state = Path.Combine(root, "cfg", EtchPauseCore.FileName);
    Case("missing state file: not paused", EtchPauseCore.Read(state) is { Paused: false, Error: null });
    var at = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
    EtchPauseCore.Write(state, true, at, "mouse");
    var read = EtchPauseCore.Read(state);
    Case("pause persists (restart reads it back)", read.Paused && read.ChangedUtc == at && read.Error is null, read.ToString());
    EtchPauseCore.Write(state, false, at.AddMinutes(1), "mouse");
    Case("unpause persists", EtchPauseCore.Read(state) is { Paused: false });
    Case("atomic write leaves no temp file", Directory.GetFiles(Path.GetDirectoryName(state)!).Length == 1, string.Join(",", Directory.GetFiles(Path.GetDirectoryName(state)!)));
    File.WriteAllText(state, "{not json");
    Case("malformed state file: paused (fail closed) with an error", EtchPauseCore.Read(state) is { Paused: true, Error: not null });
    File.WriteAllText(state, "{\"paused\":\"no\"}");
    Case("non-boolean paused: paused (fail closed)", EtchPauseCore.Read(state) is { Paused: true, Error: not null });
    EtchPauseCore.Write(state, true, at, "mouse");
    var written = JsonNode.Parse(File.ReadAllText(state))!.AsObject();
    Case("state file fields", (string?)written["schema"] == EtchPauseCore.Schema && (bool?)written["paused"] == true && (string?)written["changed_by"] == "etch panel"
        && (string?)written["changed_via"] == "mouse", written.ToJsonString());
    Case("pause source read back", EtchPauseCore.Read(state).ChangedVia == "mouse");
    var before_ = File.ReadAllText(state);
    var refused = new[] { "selection", "", "http" }.All(via =>
    {
        try { EtchPauseCore.Write(state, false, at.AddMinutes(2), via); return false; }
        catch (ArgumentException) { return true; }
    });
    Case("pause: an unknown change source is refused (state unchanged)", refused && File.ReadAllText(state) == before_);
    EtchPauseCore.Write(state, true, at, "keyboard");
    Case("pause: keyboard and code sources are recorded", EtchPauseCore.Read(state).ChangedVia == "keyboard"
        && EtchPauseCore.ChangeSources.SequenceEqual(new[] { "mouse", "keyboard", "code" }));

    // ---------------------------------------------------------------- client header
    Case("no header: other", AccessLogCore.ParseClient(null) == ("other", null, null));
    Case("cli", AccessLogCore.ParseClient("cli") == ("cli", null, null));
    Case("mcp with mode and label (label cleaned)", AccessLogCore.ParseClient("mcp; mode=restricted; label=my agent<script>") == ("mcp", "my agentscript", "restricted"),
        AccessLogCore.ParseClient("mcp; mode=restricted; label=my agent<script>").ToString());
    Case("unknown mode dropped", AccessLogCore.ParseClient("mcp; mode=root") == ("mcp", null, null));
    Case("mode only for mcp", AccessLogCore.ParseClient("cli; mode=full") == ("cli", null, null));
    Case("unknown kind: other", AccessLogCore.ParseClient("curl/8.0").Kind == "other");
    Case("label at most 64 characters", AccessLogCore.ParseClient("cli; label=" + new string('a', 200)).Label?.Length == AccessLogCore.MaxLabelLength);

    // ---------------------------------------------------------------- targets (redaction)
    var parameters = JsonSerializer.SerializeToElement(new
    {
        path = @"C:\work\board.PcbDoc",
        paths = new[] { @"C:\work\a.SchDoc", @"C:\work\a.SchDoc" },
        token = "secret-token-value",
        designator = "R1",
        value = "10k",
        nested = new { output_folder = @"C:\work\out", password = "hunter2", file_name = "no path here" },
        note = @"C:\not\a\path\property.txt"
    });
    var targets = AccessLogCore.Targets(parameters);
    Case("targets: file paths under path/file/folder/document names only, deduplicated",
        targets.SequenceEqual([@"C:\work\board.PcbDoc", @"C:\work\a.SchDoc", @"C:\work\out"]), string.Join(" | ", targets));
    var line = AccessLogCore.ToJson(new AccessEntry(at, "mcp", null, "restricted", "pcb.rules.apply", "change", targets, "ok", 200, 12.34, "job1")).ToJsonString();
    Case("row never carries other parameter values", !line.Contains("secret-token-value") && !line.Contains("hunter2") && !line.Contains("R1") && !line.Contains("10k"), line);
    Case("row keys", JsonNode.Parse(line)!.AsObject().Select(p => p.Key).Order().SequenceEqual(
        new[] { "action", "client", "client_label", "duration_ms", "http_status", "job_id", "kind", "mcp_access", "remote", "result", "targets", "time_utc" }.Order()), line);
    var many = JsonSerializer.SerializeToElement(new { paths = Enumerable.Range(0, 40).Select(i => $@"C:\w\f{i}.PcbDoc").ToArray() });
    Case("at most 16 targets", AccessLogCore.Targets(many).Length == AccessLogCore.MaxTargets);

    // ---------------------------------------------------------------- writer / reader
    var logs = Path.Combine(root, "logs", "access");
    AccessEntry Row(DateTimeOffset utc, string action, string result = "ok", string kind = "read") => new(utc, "cli", null, null, action, kind, [], result, 200, 1, null);
    var day1 = new DateTimeOffset(2026, 12, 4, 23, 59, 0, TimeSpan.Zero);
    var day2 = day1.AddMinutes(2);
    Case("append", AccessLogCore.Append(logs, Row(day1, "a")) && AccessLogCore.Append(logs, Row(day2, "b", "ETCH_PAUSED", "change")) && AccessLogCore.Append(logs, Row(day2.AddSeconds(1), "c")));
    Case("one file per UTC day", Directory.GetFiles(logs).Select(Path.GetFileName).Order().SequenceEqual(["access-20261204.jsonl", "access-20261205.jsonl"]),
        string.Join(",", Directory.GetFiles(logs).Select(Path.GetFileName)));
    var all = AccessLogCore.Read(logs, 100, null);
    Case("read: newest first across days", all.Select(r => r.Action).SequenceEqual(["c", "b", "a"]), string.Join(",", all.Select(r => r.Action)));
    Case("read: limit", AccessLogCore.Read(logs, 2, null).Select(r => r.Action).SequenceEqual(["c", "b"]));
    Case("read: since", AccessLogCore.Read(logs, 100, day2).Select(r => r.Action).SequenceEqual(["c", "b"]));
    File.AppendAllText(Path.Combine(logs, "access-20261205.jsonl"), "garbage\n{\"x\":1}\n");
    Case("read skips malformed lines", AccessLogCore.Read(logs, 100, null).Count == 3);
    Case("filter: changes only / errors", all.Count(r => AccessLogCore.Matches("changes", r)) == 1 && all.Count(r => AccessLogCore.Matches("errors", r)) == 1 && all.Count(r => AccessLogCore.Matches("all", r)) == 3);
    var blocker = Path.Combine(root, "blocker");
    File.WriteAllText(blocker, "a file where the folder should be");
    var threw = false;
    var appended = true;
    try { appended = AccessLogCore.Append(Path.Combine(blocker, "access"), Row(day1, "x")); }
    catch (Exception) { threw = true; }
    Case("append never throws (returns false)", !threw && !appended);
    Case("read of a missing folder is empty, never throws", AccessLogCore.Read(Path.Combine(root, "missing"), 10, null).Count == 0);

    // ---------------------------------------------------------------- retention
    var rotate = Path.Combine(root, "rotate");
    Directory.CreateDirectory(rotate);
    var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
    for (var i = 0; i < 35; i++)
    {
        var file = Path.Combine(rotate, AccessLogCore.FileNameFor(new DateTimeOffset(now.AddDays(-i))));
        File.WriteAllText(file, "");
        File.SetLastWriteTimeUtc(file, now.AddDays(-i));
    }
    File.WriteAllText(Path.Combine(rotate, "keep-me.txt"), "");
    var deleted = AccessLogCore.Prune(rotate, now);
    var left = Directory.GetFiles(rotate, "access-*.jsonl").Length;
    Case("retention keeps the newest 30 day files", deleted == 5 && left == 30, $"deleted {deleted}, left {left}");
    Case("retention never touches other files", File.Exists(Path.Combine(rotate, "keep-me.txt")));
    var stale = Path.Combine(rotate, AccessLogCore.FileNameFor(new DateTimeOffset(now)));
    File.SetLastWriteTimeUtc(stale, now.AddDays(-40));
    Case("retention drops files older than 30 days", AccessLogCore.Prune(rotate, now) == 1 && !File.Exists(stale));
    Case("prune of a missing folder never throws", AccessLogCore.Prune(Path.Combine(root, "missing"), now) == 0);

    // ---------------------------------------------------------------- panel ring
    var ring = new AccessLogRing(500);
    var before = ring.Version;
    for (var i = 0; i < 600; i++) ring.Add(Row(day1.AddSeconds(i), "r" + i));
    var snapshot = ring.Snapshot();
    Case("panel ring keeps the newest 500, newest first", snapshot.Length == 500 && snapshot[0].Action == "r599" && snapshot[^1].Action == "r100");
    Case("panel ring version moves on every row", ring.Version == before + 600);

    Case("probe: a GET for a missing artifact is not logged; other refusals are",
        AccessLogCore.IsExpectedProbe("GET", "ARTIFACT_NOT_FOUND") && !AccessLogCore.IsExpectedProbe("POST", "ARTIFACT_NOT_FOUND")
        && !AccessLogCore.IsExpectedProbe("GET", "UNAUTHORIZED") && !AccessLogCore.IsExpectedProbe("GET", "ETCH_PAUSED"));

    // ---------------------------------------------------------------- connected clients
    Case("clients: loopback is local (IPv4 127/8, IPv6 ::1, IPv4-mapped)", !EtchClientsCore.IsRemote("127.0.0.1") && !EtchClientsCore.IsRemote("127.10.0.3")
        && !EtchClientsCore.IsRemote("::1") && !EtchClientsCore.IsRemote("[::1]") && !EtchClientsCore.IsRemote("::ffff:127.0.0.1"));
    Case("clients: LAN, public, IPv6 and unknown addresses are remote", EtchClientsCore.IsRemote("192.0.2.1") && EtchClientsCore.IsRemote("10.0.0.5")
        && EtchClientsCore.IsRemote("fe80::1") && EtchClientsCore.IsRemote("::ffff:192.0.2.2") && EtchClientsCore.IsRemote(null) && EtchClientsCore.IsRemote("garbage"));
    var hostTable = new EtchClientsCore { OwnAddresses = new HashSet<string> { "192.0.2.10" } };
    Case("clients: a request from the host's own LAN address is local", !hostTable.IsRemoteHere("192.0.2.10") && !hostTable.IsRemoteHere("::ffff:192.0.2.10")
        && hostTable.IsRemoteHere("198.51.100.15"));
    var table = new EtchClientsCore();
    var t0 = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    table.Seen(t0, "127.0.0.1", "cli", false, null);
    table.Seen(t0.AddSeconds(5), "127.0.0.1", "cli", false, null);
    table.Seen(t0.AddSeconds(6), "192.0.2.1", "mcp; mode=restricted; label=night agent", false, null);
    table.Changed("192.0.2.1", "mcp", "night agent", "restricted");
    table.Seen(t0.AddSeconds(7), "192.0.2.9", "Bearer abc123secret", true, "UNAUTHORIZED");
    table.Seen(t0.AddSeconds(8), "192.0.2.9", "cli", true, "UNAUTHORIZED");
    var clients = table.Snapshot(t0.AddSeconds(10));
    Case("clients: one row per address + client, remote first", clients.Length == 3 && clients[0].IsRemote && clients[1].IsRemote && !clients[2].IsRemote,
        string.Join(" | ", clients.Select(c => c.ToString())));
    var mcpClient = clients.Single(c => c.Kind == "mcp");
    Case("clients: kind, mode, label, counts and changes", mcpClient.Mode == "restricted" && mcpClient.Label == "night agent" && mcpClient.Requests == 1 && mcpClient.Changes == 1
        && clients.Single(c => !c.IsRemote).Requests == 2);
    var knock = clients.Single(c => c.Refused);
    Case("clients: 401s are one separate refused row that never trusts the header", knock.Requests == 2 && knock.Kind == "other" && knock.Label is null && knock.LastRefusal == "UNAUTHORIZED");
    Case("clients: no token or header text in any field", clients.All(c => !c.ToString().Contains("secret") && !c.ToString().Contains("Bearer")));
    Case("clients: summary", EtchClientsCore.Summary(clients, t0.AddSeconds(10)) == "2 clients (1 remote), 1 refused", EtchClientsCore.Summary(clients, t0.AddSeconds(10)));
    Case("clients: rows", EtchClientsCore.Row(mcpClient, t0.AddSeconds(10), TimeSpan.Zero) == "remote  192.0.2.1 · mcp restricted · night agent · 12:00:06 · 1 request · 1 change"
        && EtchClientsCore.Row(knock, t0.AddSeconds(10), TimeSpan.Zero).StartsWith("refused  192.0.2.9 · 2× UNAUTHORIZED"), EtchClientsCore.Row(mcpClient, t0.AddSeconds(10), TimeSpan.Zero));
    var later = table.Snapshot(t0.AddMinutes(6));
    Case("clients: idle after 5 minutes, still listed", later.Length == 3 && later.All(c => !c.IsActive(t0.AddMinutes(6))) && EtchClientsCore.Summary(later, t0.AddMinutes(6)) == "0 clients"
        && EtchClientsCore.Row(later[0], t0.AddMinutes(6), TimeSpan.Zero).EndsWith(" · idle"));
    Case("clients: dropped 30 minutes after going idle", table.Snapshot(t0.AddMinutes(36)).Length == 0);
    var flood = new EtchClientsCore();
    for (var i = 0; i < 200; i++) flood.Seen(t0.AddSeconds(i), "10.0.0." + (i % 250), "cli", false, null);
    Case("clients: the table is bounded", flood.Snapshot(t0.AddSeconds(200)).Length == EtchClientsCore.MaxClients);
    Case("clients: remote address in access-log rows", (string?)AccessLogCore.ToJson(Row(t0, "x") with { Remote = "192.0.2.1" })["remote"] == "192.0.2.1"
        && AccessLogCore.FromJson(AccessLogCore.ToJson(Row(t0, "x") with { Remote = "::1" }))?.Remote == "::1");

    // ---------------------------------------------------------------- panel look (theme palette)
    System.Drawing.Color C(int rgb) => System.Drawing.Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
    Func<string, System.Drawing.Color?> ThemeOf(Dictionary<string, int> colours) => name => colours.TryGetValue(name, out var v) ? C(v) : null;
    var noTheme = EtchPanelLookCore.Build(_ => null);
    Case("look: no theme gives the light fallback", noTheme == EtchPanelLookCore.Light, noTheme.ToString());
    var throwing = EtchPanelLookCore.Build(_ => throw new InvalidOperationException("theme gone"));
    Case("look: a throwing theme lookup gives the light fallback", throwing == EtchPanelLookCore.Light);
    var darkTheme = EtchPanelLookCore.Build(ThemeOf(new() { ["PanelBackgroundColor"] = 0x2D2D30, ["TextColor"] = 0xDCDCDC, ["HeaderBackgroundColor"] = 0x2D2D30 }));
    Case("look: dark theme body makes a dark palette with the theme's own colours",
        darkTheme.IsDark && darkTheme.Body == C(0x2D2D30) && darkTheme.Text == C(0xDCDCDC), darkTheme.ToString());
    Case("look: missing hover/selection/border in a dark theme stay dark (no light patches)",
        EtchPanelLookCore.IsDark(darkTheme.Hover) && EtchPanelLookCore.IsDark(darkTheme.Selection) && EtchPanelLookCore.IsDark(darkTheme.Border)
        && EtchPanelLookCore.IsDark(darkTheme.Field) && EtchPanelLookCore.IsDark(darkTheme.Header), darkTheme.ToString());
    Case("look: a header colour equal to the body is replaced by a visible one", darkTheme.Header != darkTheme.Body);
    var lightTheme = EtchPanelLookCore.Build(ThemeOf(new() { ["PanelBackgroundColor"] = 0xF0F0F0, ["TextColor"] = 0x202020, ["ListItemBackgroundSelectedColor"] = 0x99C9EF }));
    Case("look: light theme uses its selection colour", !lightTheme.IsDark && lightTheme.Selection == C(0x99C9EF), lightTheme.ToString());
    var unreadable = EtchPanelLookCore.Build(ThemeOf(new() { ["PanelBackgroundColor"] = 0x2D2D30, ["TextColor"] = 0x303030 }));
    Case("look: unreadable theme text (contrast < 3) falls back to the dark default text", unreadable.Text == EtchPanelLookCore.Dark.Text);
    Case("look: theme colours arrive as COLORREF (0x00BBGGRR)", EtchPanelLookCore.FromColorRef(0x00332211) == C(0x112233));
    Case("look: every palette slot has a first theme name Altium's own theme manager reads",
        EtchPanelLookCore.ThemeNames.Values.All(names => names.Length > 0) && EtchPanelLookCore.ThemeNames["Body"][0] == "PanelBackgroundColor"
        && EtchPanelLookCore.ThemeNames["Selection"][0] == "ListItemBackgroundSelectedColor");
    Case("look: fallback palettes are readable", EtchPanelLookCore.Contrast(EtchPanelLookCore.Light.Text, EtchPanelLookCore.Light.Body) >= 7
        && EtchPanelLookCore.Contrast(EtchPanelLookCore.Dark.Text, EtchPanelLookCore.Dark.Body) >= 7);

    // ---------------------------------------------------------------- panel look (status dots, search)
    Case("tone: plugin listening + worker ready = ok, worker not ready = warning, not listening = error",
        EtchPanelLookCore.PluginTone("listening", true) == EtchTone.Ok && EtchPanelLookCore.PluginTone("listening", false) == EtchTone.Warning
        && EtchPanelLookCore.PluginTone("stopped", true) == EtchTone.Error);
    Case("tone: compatibility", EtchPanelLookCore.CompatTone(true, 0, false) == EtchTone.Error && EtchPanelLookCore.CompatTone(false, 2, false) == EtchTone.Warning
        && EtchPanelLookCore.CompatTone(false, 0, true) == EtchTone.Warning && EtchPanelLookCore.CompatTone(false, 0, false) == EtchTone.Ok);
    Case("tone: access-log results", EtchPanelLookCore.ResultTone("succeeded", false) == EtchTone.Ok && EtchPanelLookCore.ResultTone("409 ETCH_PAUSED", true) == EtchTone.Error
        && EtchPanelLookCore.ResultTone("canceled", false) == EtchTone.Warning);
    Case("tone: documents", EtchPanelLookCore.DocumentTone("fresh") == EtchTone.Ok && EtchPanelLookCore.DocumentTone("failed") == EtchTone.Error
        && EtchPanelLookCore.DocumentTone("stale") == EtchTone.Warning && EtchPanelLookCore.DocumentTone("idle") == EtchTone.Idle);
    Case("search: empty matches every row", EtchPanelLookCore.MatchesSearch("  ", "a") && EtchPanelLookCore.MatchesSearch(null));
    Case("search: every word must match some field, case-insensitive",
        EtchPanelLookCore.MatchesSearch("MCP pcb", "mcp", "pcb.state.apply") && !EtchPanelLookCore.MatchesSearch("mcp sch", "mcp", "pcb.state.apply")
        && EtchPanelLookCore.MatchesSearch("board.pcbdoc", "cli", null, "C:/x/Board.PcbDoc"));

    // ---------------------------------------------------------------- first-open placement marker
    var marker = Path.Combine(root, "placement", EtchPanelPlacementCore.FileName);
    Case("placement: first open owed without a marker", EtchPanelPlacementCore.FirstOpenOwed(marker));
    EtchPanelPlacementCore.WriteMarker(marker, at, "opened");
    Case("placement: marker written once means never again", !EtchPanelPlacementCore.FirstOpenOwed(marker));
    var placed = JsonNode.Parse(File.ReadAllText(marker))!.AsObject();
    Case("placement: marker fields", (string?)placed["schema"] == EtchPanelPlacementCore.Schema && (string?)placed["outcome"] == "opened"
        && (string?)placed["first_open_utc"] == at.ToString("O"), placed.ToJsonString());
    Case("placement: atomic marker write leaves no temp file", Directory.GetFiles(Path.GetDirectoryName(marker)!).Length == 1);
    File.WriteAllText(marker, "{garbage");
    Case("placement: an unreadable marker still counts as done (never reopen)", !EtchPanelPlacementCore.FirstOpenOwed(marker));

    // ---------------------------------------------------------------- job progress (JobProgressCore.cs, JobProgress.cs)
    {
        double clock = 0;
        JobProgressTracker Steady(double rate, double total, double seconds, double step = 0.5)
        {
            clock = 0;
            var tracker = new JobProgressTracker(() => clock);
            for (var t = 0.0; t <= seconds + 1e-9; t += step) { clock = t; tracker.Report(Math.Floor(rate * t), total, "Reading footprints"); }
            return tracker;
        }
        var early = new JobProgressTracker(() => clock);
        clock = 0; early.Report(0, 100, "x"); clock = 0.3; early.Report(1, 100, "x"); clock = 0.6; early.Report(2, 100, "x");
        var earlySnap = early.Snapshot();
        Case("progress: no ETA before 3 samples over 2 s", earlySnap.EtaSeconds is null && earlySnap.Done == 2, earlySnap.ToString());
        for (var t = 1.0; t <= 2.6; t += 0.5) { clock = t; early.Report(Math.Floor(t * 3), 100, "x"); }
        Case("progress: ETA once there are 3 samples over 2 s", early.Snapshot().EtaSeconds is > 0, early.Snapshot().ToString());

        var steady = Steady(10, 1000, 10);
        var steadySnap = steady.Snapshot();
        Case("progress: steady rate gives a sane ETA", steadySnap.EtaSeconds is { } eta && Math.Abs(eta - 90) < 9 && steadySnap.Rate is > 9 and < 11, steadySnap.ToString());

        var burst = Steady(10, 1000, 10);
        clock = 10.5; burst.Report(150, 1000, "x");
        var burstSnap = burst.Snapshot();
        Case("progress: smoothing damps a one-sample burst", burstSnap.Rate is > 10 and < 25, burstSnap.ToString());

        var unknown = new JobProgressTracker(() => clock);
        clock = 0; unknown.Report(0, null, "Reading symbols");
        for (var t = 0.5; t <= 5; t += 0.5) { clock = t; unknown.Report(t * 4, null, "Reading symbols"); }
        var unknownSnap = unknown.Snapshot();
        Case("progress: unknown total shows the count, an indeterminate bar and no ETA",
            unknownSnap.Total is null && unknownSnap.EtaSeconds is null && unknownSnap.Done == 20 && JobProgressText.Fraction(unknownSnap) is null
            && JobProgressText.Count(unknownSnap.Done, unknownSnap.Total) == "20 done" && unknownSnap.Rate is > 0, unknownSnap.ToString());

        var stall = Steady(10, 1000, 10);
        clock = 40;
        var stallSnap = stall.Snapshot();
        Case("progress: a stalled count drops the ETA and flags it", stallSnap.Stalled && stallSnap.EtaSeconds is null && stallSnap.Rate is < 5,
            stallSnap.ToString());
        clock = 10.8;
        var notYet = Steady(10, 1000, 10);
        clock = 11.2;
        Case("progress: a short pause is not a stall", !notYet.Snapshot().Stalled && notYet.Snapshot().EtaSeconds is not null, notYet.Snapshot().ToString());

        var back = Steady(10, 1000, 10);
        clock = -100; back.Report(110, 1000, "x");
        var backSnap = back.Snapshot();
        var backOk = backSnap.Rate is null or (>= 0 and < 1e6) && backSnap.EtaSeconds is null or >= 0;
        for (var t = -99.5; t <= -95; t += 0.5) { clock = t; back.Report(110 + (t + 100) * 10, 1000, "x"); }
        var backAfter = back.Snapshot();
        Case("progress: a clock jump backwards never gives NaN or a negative ETA, and estimating continues",
            backOk && backAfter.EtaSeconds is > 0 && !double.IsNaN(backAfter.EtaSeconds!.Value), backSnap + " / " + backAfter);
        var forward = Steady(10, 1000, 10);
        clock = 3610; forward.Report(101, 1000, "x");
        var forwardSnap = forward.Snapshot();
        Case("progress: a clock jump forwards stays finite", forwardSnap.Rate is { } fr && !double.IsNaN(fr) && !double.IsInfinity(fr)
            && (forwardSnap.EtaSeconds is null || !double.IsInfinity(forwardSnap.EtaSeconds.Value)), forwardSnap.ToString());

        var limited = new JobProgressTracker(() => clock);
        var publishes = 0;
        limited.Published = () => publishes++;
        clock = 0;
        for (var i = 0; i < 10_000; i++) { clock = i / 10_000.0; limited.Report(i, 10_000, "x"); }
        Case("progress: reports are published at most ~4 times per second", publishes <= 5 && limited.Snapshot().Version <= 5, $"{publishes}");
        clock = 2;
        Case("progress: the last report becomes visible once the window has passed", limited.Snapshot().Done == 9_999, limited.Snapshot().ToString());

        var phase = Steady(10, 100, 3);
        phase.Phase("Compiling");
        clock += 1;
        var phaseSnap = phase.Snapshot();
        Case("progress: a phase without a count resets to indeterminate", phaseSnap.Label == "Compiling" && phaseSnap.Done is null && phaseSnap.Total is null
            && phaseSnap.Rate is null && phaseSnap.EtaSeconds is null, phaseSnap.ToString());
        var done = Steady(10, 30, 4);
        Case("progress: a finished count gives ETA 0", done.Snapshot().EtaSeconds == 0, done.Snapshot().ToString());

        var faulty = new JobProgressTracker(() => throw new InvalidOperationException("clock"));
        faulty.Published = () => throw new InvalidOperationException("callback");
        var neverThrows = true;
        try { faulty.Report(1, 2, "x"); faulty.Report(double.NaN, double.PositiveInfinity, null); faulty.Phase(null); faulty.Label(null); _ = faulty.Snapshot(); }
        catch (Exception) { neverThrows = false; }
        Case("progress: reporting never throws (throwing clock, NaN, throwing callback)", neverThrows);

        var shared = new JobProgressTracker();
        var stop = false;
        var readerError = (Exception?)null;
        var reader = new Thread(() => { try { while (!Volatile.Read(ref stop)) _ = shared.Snapshot(); } catch (Exception e) { readerError = e; } });
        reader.Start();
        var writers = Enumerable.Range(0, 4).Select(w => new Thread(() => { for (var i = 0; i < 200_000; i++) shared.Report(i, 200_000, "w" + w); })).ToArray();
        foreach (var w in writers) w.Start();
        foreach (var w in writers) w.Join();
        Volatile.Write(ref stop, true);
        reader.Join();
        var final = shared.Snapshot();
        Case("progress: concurrent reporters and a reader are safe", readerError is null && final.Done is >= 0 and < 200_000 && final.Total == 200_000, readerError?.ToString() ?? final.ToString());

        var cost = new JobProgressTracker();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 1_000_000; i++) cost.Report(i, 1_000_000, "Reading footprints");
        watch.Stop();
        Case("progress: a report costs well under a microsecond on average", watch.Elapsed.TotalMilliseconds / 1_000_000 < 0.002, $"{watch.Elapsed.TotalMilliseconds} ms per 1M");

        Case("progress text: count, ETA and elapsed",
            JobProgressText.Count(123, 456) == "123 / 456" && JobProgressText.Count(null, 5) == ""
            && JobProgressText.Eta(3) == "almost done" && JobProgressText.Eta(31) == "about 35 s left" && JobProgressText.Eta(130) == "about 2 min left"
            && JobProgressText.Eta(3700) == "about 1 h 2 min left" && JobProgressText.Eta(null) == "" && JobProgressText.Eta(-1) == ""
            && JobProgressText.Elapsed(65) == "1:05" && JobProgressText.Elapsed(3725) == "1:02:05" && JobProgressText.Queued(2) == "queued (2 ahead)",
            JobProgressText.Eta(31) + "|" + JobProgressText.Eta(3700));
        Case("progress text: timing shows waiting while stalled",
            JobProgressText.Timing(new JobProgressSnapshot("x", 1, 10, 1, 120, 65, false, 1)) == "1:05 · about 2 min left"
            && JobProgressText.Timing(new JobProgressSnapshot("x", 1, 10, 1, null, 65, true, 1)) == "1:05 · waiting");

        var running = JobProgressApi.View("running", new JobProgressSnapshot("Reading footprints", 12, 40, 2.5, 11.2, 4.8, false, 7), null)!;
        Case("progress api: running job fields", string.Join(",", running.Select(pair => pair.Key)) == string.Join(",", JobProgressApi.Fields)
            && (string?)running["label"] == "Reading footprints" && (double?)running["done"] == 12 && (double?)running["total"] == 40
            && (double?)running["rate"] == 2.5 && (double?)running["eta_s"] == 11.2 && (bool?)running["stalled"] == false, running.ToJsonString());
        var queuedView = JobProgressApi.View("queued", null, 2)!;
        Case("progress api: queued job shows its place", (string?)queuedView["label"] == "queued (2 ahead)" && (int?)queuedView["queue_ahead"] == 2
            && queuedView["eta_s"] is null, queuedView.ToJsonString());
        Case("progress api: finished jobs carry no progress", JobProgressApi.View("succeeded", null, null) is null && JobProgressApi.View("failed", null, null) is null);
        Case("progress api: a running job before its first report", (string?)JobProgressApi.View("running", null, null)!["label"] == "running");

        var trailLines = new List<string>();
        var trailClock = 10.0;
        var trail = new JobActivityTrail(trailLines.Add, () => trailClock, () => new DateTimeOffset(2026, 12, 9, 14, 0, 0, TimeSpan.Zero));
        var trailed = new JobProgressTracker(() => trailClock) { Trail = trail };
        trailed.Sink(JobProgressTracker.KindPhase, "Draftsman: opening the drawing", 0, double.NaN);
        trailClock = 11;
        trailed.Sink(JobProgressTracker.KindCount, "op 1/2: add_item", 0, 2);
        trailed.Sink(JobProgressTracker.KindCount, "op 1/2: add_item", 0.5, 2);   // same step: no line
        trailed.Sink(JobProgressTracker.KindCount, "op 2/2: add_item", 1, 2);
        trailClock = 12.5;
        trailed.Sink(JobProgressTracker.KindPhase, "Draftsman: UpdateBoard", 0, double.NaN);
        trailed.Sink(JobProgressTracker.KindPhase, "Draftsman: UpdateBoard", 0, double.NaN);   // repeated: no line
        trail.End("succeeded");
        trailed.Sink(JobProgressTracker.KindPhase, "after the end", 0, double.NaN);
        var trailRows = trailLines.Select(line => System.Text.Json.Nodes.JsonNode.Parse(line)!.AsObject()).ToList();
        Case("activity trail: one line per step change, then the end",
            string.Join("|", trailRows.Select(row => (string?)row["kind"] + ":" + (string?)row["label"]))
                == "phase:Draftsman: opening the drawing|count:op 1/2: add_item|count:op 2/2: add_item|phase:Draftsman: UpdateBoard|end:succeeded",
            string.Join("\n", trailLines));
        Case("activity trail: time, elapsed and count fields",
            (string?)trailRows[0]["t"] == "2026-12-09T14:00:00.000Z" && (double?)trailRows[0]["s"] == 0 && trailRows[0]["done"] is null
            && (double?)trailRows[2]["done"] == 1 && (double?)trailRows[2]["total"] == 2 && (double?)trailRows[3]["s"] == 2.5,
            string.Join("\n", trailLines));
        var boundedLines = new List<string>();
        var bounded = new JobActivityTrail(boundedLines.Add);
        for (var step = 0; step < JobActivityTrail.MaxLines + 50; step++)
            bounded.Observe(JobProgressTracker.KindPhase, new string('x', 300) + step, 0, double.NaN);
        bounded.End("failed");
        Case("activity trail: bounded lines and labels, end always written",
            boundedLines.Count == JobActivityTrail.MaxLines + 2 && boundedLines[^2].Contains("\"truncated\"") && boundedLines[^1].Contains("\"end\"")
            && boundedLines.All(line => line.Length < JobActivityTrail.MaxLabelChars + 120), boundedLines.Count.ToString());
        var throwingTrail = new JobActivityTrail(_ => throw new IOException("disk"));
        throwingTrail.Observe(JobProgressTracker.KindPhase, "x", 0, double.NaN);
        throwingTrail.End("succeeded");
        Case("activity trail: a failing writer never throws into the job", true);

        var batchTracker = new JobProgressTracker(() => clock);
        clock = 100;
        JobProgress.Report(1, 2, "no job attached");   // no sink: a no-op
        JobProgress.Attach(batchTracker.Sink);
        using (var batch = JobProgress.Batch())
        {
            batch.Step(0, 3, "render.library");
            JobProgress.Report(5, 10, "Rendering R1");
            clock = 101;
        }
        var batchSnap = batchTracker.Snapshot();
        JobProgress.FromActivity("idle", null, null, null);
        clock = 102;
        var afterIdle = batchTracker.Snapshot();
        JobProgress.Attach((_, _, _, _) => throw new InvalidOperationException("sink"));
        var facadeSafe = true;
        try { JobProgress.Report(1, 2, "x"); JobProgress.Phase("y"); } catch (Exception) { facadeSafe = false; }
        JobProgress.Attach(null);
        Case("progress facade: a batch keeps its own count; nested reports become the detail",
            batchSnap.Label == "render.library — Rendering R1" && batchSnap.Done == 0 && batchSnap.Total == 3, batchSnap.ToString());
        Case("progress facade: dispatch/idle activity is ignored", afterIdle.Label == batchSnap.Label, afterIdle.ToString());
        Case("progress facade: a throwing sink never reaches the action", facadeSafe);

        Case("progress rows: client text", JobProgressRows.ClientText("cli", null, false) == "cli · local" && JobProgressRows.ClientText("mcp", "agent-1", true) == "mcp (agent-1) · remote");
        Case("progress rows: fade and blend", JobProgressRows.FadeAlpha(0, 1.5) == 1 && JobProgressRows.FadeAlpha(3, 1.5) == 0
            && JobProgressRows.Blend(System.Drawing.Color.White, System.Drawing.Color.Black, 0.5).R == 128);
        var block = JobProgressRows.IndeterminateBlock(new DateTime(2026, 12, 5, 12, 0, 0, 700, DateTimeKind.Utc), 200);
        Case("progress rows: the indeterminate block stays inside the bar", block.Start >= 0 && block.Start + block.Length <= 200 && block.Length == 50, block.ToString());
    }

    // ---------------------------------------------------------------- owner look changes: columns, details, lists, remote colour
    {
        int[] designed = [62, 64, 160, 56, 120, 110, 44], minimum = [56, 56, 90, 52, 90, 70, 40], hide = [3, 6, 4, 1];
        var wide = EtchPanelLookCore.FitColumns(designed, minimum, hide, 4, 2, 800);
        Case("columns: wide panel shows all, Targets takes the spare", wide.All(w => w > 0) && wide[4] == 120 + 800 - designed.Sum() && wide.Sum() == 800, string.Join(",", wide));
        var readable = true;
        var noStub = true;
        for (var width = 160; width <= 800; width += 7)
        {
            var w = EtchPanelLookCore.FitColumns(designed, minimum, hide, 4, 2, width);
            foreach (var h in hide) { if (w[h] != 0 && w[h] < minimum[h]) readable = false; }
            if (w[4] == 0 && w[2] < 160 && width >= designed.Sum() - 120) noStub = false;   // spare width went nowhere
        }
        Case("columns: no hideable column is ever shown narrower than readable (dropped instead)", readable);
        var mid = EtchPanelLookCore.FitColumns(designed, minimum, hide, 4, 2, 420);
        Case("columns: a hidden Targets column gets no spare width; Action takes it", mid[4] == 0 && mid[3] == 0 && mid[6] == 0 && mid[2] > 160 && mid.Sum() == 420 && noStub, string.Join(",", mid));
        var tiny = EtchPanelLookCore.FitColumns(designed, minimum, hide, 4, 2, 200);
        Case("columns: very narrow keeps Time, Action, Result only", tiny[1] == 0 && tiny[3] == 0 && tiny[4] == 0 && tiny[6] == 0 && tiny[0] > 0 && tiny[2] > 0 && tiny[5] > 0, string.Join(",", tiny));
        Case("details: shown only for a selected row", EtchPanelLookCore.RowDetailsVisible(0, 3) && !EtchPanelLookCore.RowDetailsVisible(-1, 3) && !EtchPanelLookCore.RowDetailsVisible(3, 3) && !EtchPanelLookCore.RowDetailsVisible(0, 0));
        var items = new System.Collections.ArrayList { "a", "b", "c" };
        var tones = new List<EtchTone?> { EtchTone.Ok, null, EtchTone.Error };
        var same = new List<(string, EtchTone?)> { ("a", EtchTone.Ok), ("b", null), ("c", EtchTone.Error) };
        Case("lists: an unchanged refresh touches no row", EtchListSync.Same(items, tones, same) && EtchListSync.Apply(items, tones, same) == 0);
        var changed = new List<(string, EtchTone?)> { ("a", EtchTone.Ok), ("B", null), ("c", EtchTone.Warning), ("d", null) };
        var touched = EtchListSync.Apply(items, tones, changed);
        Case("lists: only changed rows are touched, in place", touched == 3 && (string)items[1]! == "B" && tones[2] == EtchTone.Warning && items.Count == 4 && tones.Count == 4, touched.ToString());
        Case("lists: shorter list removes from the end", EtchListSync.Apply(items, tones, [("a", EtchTone.Ok)]) == 3 && items.Count == 1 && tones.Count == 1);
        var dark = EtchPanelLookCore.Dark;
        Case("remote: amber (the theme's warning colour), local green, refused red", EtchPanelLookCore.ToneColor(dark, EtchTone.Remote) == dark.Warning
            && EtchPanelLookCore.ToneColor(dark, EtchPanelLookCore.ClientTone(false, true, true)) == dark.Warning
            && EtchPanelLookCore.ClientTone(false, false, true) == EtchTone.Ok && EtchPanelLookCore.ClientTone(true, true, true) == EtchTone.Error);
    }
}
finally
{
    try { Directory.Delete(root, true); } catch (IOException) { }
}
Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
