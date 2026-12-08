using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.Plugin;

// usage: AltiumSurfaceProbeTests [--manifest <Etch.AltiumSurface.json> ...] [--altium <System dir> ...] [--desktop-ref <dir>]
// Always runs the compatibility-gate core cases. With manifests and Altium folders it also probes each manifest against
// each Altium (metadata only), then mutated copies of the first manifest against the first Altium. Prints "PASS <case>" / "FAIL <case>: <detail>" and "<n> passed, <m> failed".
var manifests = new List<string>();
var altiums = new List<string>();
string? desktopRef = null;
string? nativeUpdate = null;
for (var i = 0; i + 1 < args.Length; i += 2)
{
    if (args[i] == "--manifest") manifests.Add(args[i + 1]);
    else if (args[i] == "--altium") altiums.Add(args[i + 1]);
    else if (args[i] == "--desktop-ref") desktopRef = args[i + 1];
    else if (args[i] == "--native-update") nativeUpdate = args[i + 1];
}
var passed = 0;
var failed = 0;
void Case(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine("PASS " + name); }
    else { failed++; Console.WriteLine("FAIL " + name + ": " + detail); }
}

var contexts = new Dictionary<string, MetadataLoadContext>();
Func<string, Assembly?> Loader(string system)
{
    if (!contexts.TryGetValue(system, out var mlc))
    {
        var core = Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll");
        var desk = desktopRef is not null && Directory.Exists(desktopRef) ? Directory.GetFiles(desktopRef, "*.dll") : [];
        var paths = core.Concat(desk).Concat(Directory.GetFiles(system, "*.dll")).GroupBy(Path.GetFileName).Select(g => g.Last()).ToList();
        contexts[system] = mlc = new MetadataLoadContext(new PathAssemblyResolver(paths));
    }
    return name =>
    {
        var path = Path.Combine(system, name + ".dll");
        return File.Exists(path) ? mlc.LoadFromAssemblyPath(path) : null;
    };
}
string Version(string system) => Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(system).TrimEnd('/'))!);

var loaded = manifests.Select(path => (path, manifest: SurfaceManifest.Parse(File.ReadAllBytes(path)))).ToList();
foreach (var (path, manifest) in loaded)
    foreach (var system in altiums)
    {
        var result = AltiumSurfaceProbe.Run(manifest, Loader(system));
        var counts = result.Actions.Values.GroupBy(v => v.State).ToDictionary(g => g.Key, g => g.Count());
        var bad = result.Actions.Where(a => a.Value.State == "incompatible").Select(a => a.Key + " " + string.Join("; ", a.Value.Reasons.Select(r => $"{r.K} {r.Type}.{r.Name} {r.Why}"))).ToList();
        var label = $"{Path.GetFullPath(path).Split(Path.DirectorySeparatorChar).LastOrDefault(x => x.StartsWith("Etch.", StringComparison.Ordinal) && !x.EndsWith(".json", StringComparison.Ordinal)) ?? "manifest"} manifest vs {Version(system)}";
        Console.WriteLine($"INFO {label}: {result.Actions.Count} actions, " + string.Join(", ", counts.OrderBy(c => c.Key).Select(c => $"{c.Value} {c.Key}")) + $", host {result.Host.State}, {result.DurationMs} ms");
        Case(label + ": 0 incompatible", bad.Count == 0, string.Join(" | ", bad.Take(5)));
        Case(label + ": host compatible", result.Host.State != "incompatible", string.Join("; ", result.Host.Reasons.Select(r => $"{r.Type}.{r.Name} {r.Why}")));
    }

// Mutations of the first manifest against the first Altium: exactly the actions that use a broken item are hidden.
if (loaded.Count > 0 && altiums.Count > 0)
{
    var manifest = loaded[0].manifest;
    var load = Loader(altiums[0]);
    var items = manifest.Items.ToArray();
    int Pick(Func<SurfaceItem, bool> where) => Array.FindIndex(items, x => where(x));
    var method = Pick(x => x.K == "method" && x.Asm == "Altium.Edp.Interfaces");
    var enumName = Pick(x => x.K == "enum-name");
    var qi = Pick(x => x.K == "qi" && !manifest.Host.Contains(Array.IndexOf(items, x)) && x.Iid is not null);
    var field = Pick(x => x.K == "field");
    var mutated = items.ToArray();
    mutated[method] = items[method] with { Name = items[method].Name + "Removed" };
    mutated[enumName] = items[enumName] with { Name = items[enumName].Name + "Renamed" };
    mutated[qi] = items[qi] with { Iid = "00000000-0000-0000-0000-000000000001" };
    mutated[field] = items[field] with { Ret = "System.Decimal" };
    var broken = new[] { method, enumName, qi, field };
    var expected = manifest.Actions.Where(a => a.Value.Intersect(broken).Any()).Select(a => a.Key).OrderBy(x => x, StringComparer.Ordinal).ToArray();
    var result = AltiumSurfaceProbe.Run(manifest with { Items = mutated }, load);
    var hidden = result.Actions.Where(a => a.Value.State == "incompatible").Select(a => a.Key).OrderBy(x => x, StringComparer.Ordinal).ToArray();
    Console.WriteLine($"INFO mutated: {expected.Length} actions use a broken item");
    Case("mutated manifest hides exactly the actions that use a broken item", expected.Length > 0 && hidden.SequenceEqual(expected),
        "expected " + string.Join(",", expected) + " got " + string.Join(",", hidden));
    var whys = result.Actions.Values.SelectMany(v => v.Reasons).Select(r => r.Why).ToHashSet();
    Case("mutation reasons are member-missing, enum-member-missing, iid-changed, signature-changed",
        whys.SetEquals(["member-missing", "enum-member-missing", "iid-changed", "signature-changed"]), string.Join(",", whys));
    Case("unaffected actions keep their state", result.Actions.Where(a => !expected.Contains(a.Key)).All(a => a.Value.State != "incompatible"));
    Case("host stays compatible when only action items break", result.Host.State != "incompatible");

    // An interface etch implements gains a member: drop one IServerModule method from the host list.
    var hostMethod = manifest.Host.First(i => items[i] is { K: "method", Type: "DXP.IServerModule" });
    var reduced = manifest with { Host = manifest.Host.Where(i => i != hostMethod).ToArray() };
    var host = AltiumSurfaceProbe.Run(reduced, load).Host;
    Case("an unimplemented interface member makes the host incompatible", host.State == "incompatible"
        && host.Reasons.Any(r => r.Why == "interface-member-added" && r.Name == items[hostMethod].Name), string.Join("; ", host.Reasons.Select(r => r.Name + " " + r.Why)));

    // A missing Altium assembly hides its actions (type-missing), and an unreadable item is unverified, never hidden.
    var noSch = AltiumSurfaceProbe.Run(manifest, name => name == "Altium.Sch.DataModel" ? null : load(name));
    var typed = new HashSet<string> { "type", "qi", "enum-name", "const", "ctor", "field", "property", "method" };
    var schActions = manifest.Actions.Where(a => a.Value.Any(i => items[i].Asm == "Altium.Sch.DataModel" && typed.Contains(items[i].K) && items[i].Type != "*" && items[i].Name != "*")).Select(a => a.Key).ToHashSet();
    var noSchHidden = noSch.Actions.Where(a => a.Value.State == "incompatible").Select(a => a.Key).ToHashSet();
    Case("a missing Altium assembly hides exactly its actions", schActions.Count > 0 && noSchHidden.SetEquals(schActions),
        "expected " + string.Join(",", schActions.Order()) + " got " + string.Join(",", noSchHidden.Order()));
    var throwing = AltiumSurfaceProbe.Run(manifest, name => name == "Altium.Sch.DataModel" ? throw new BadImageFormatException("x") : load(name));
    Case("an assembly that cannot be loaded counts as missing", throwing.Actions.Where(a => a.Value.State == "incompatible").Select(a => a.Key).ToHashSet().SetEquals(schActions));
    var library = items.First(x => x.K == "pinvoke" && x.Asm is not null).Asm;
    var pinvoke = AltiumSurfaceProbe.Run(manifest, load, (dll, entry) => dll == library ? false : null);
    var camActions = manifest.Actions.Where(a => a.Value.Any(i => items[i].K == "pinvoke" && items[i].Asm == library)).Select(a => a.Key).ToHashSet();
    Case("a missing native export hides its actions (export-missing)", camActions.Count > 0
        && pinvoke.Actions.Where(a => a.Value.State == "incompatible").Select(a => a.Key).ToHashSet().SetEquals(camActions)
        && pinvoke.Actions.Values.SelectMany(v => v.Reasons).All(r => r.Why == "export-missing"));
    Case("probe time is under 300 ms", result.DurationMs < 300, result.DurationMs + " ms");
}
// Compatibility gate core: record matching, preflight decisions, self-test paths, maintainer list, Ed25519.
{
    var running = new Dictionary<string, string> { ["Altium.SDK.dll"] = "aa", ["Altium.Edp.Interfaces.dll"] = "bb" };
    JsonNode Rec(string kind, string version, string families, object? modules = null, string at = "2026-12-05T00:00:00Z") =>
        JsonNode.Parse(JsonSerializer.Serialize(new { kind, altium_version = version, modules_sha256 = modules ?? running, families = families.Split(','), at }))!;
    Case("record applies on exact version and module hashes", AltiumCompatCore.Applies(Rec("manual", "26.12.2.9", "pcb"), "26.12.2.9", running));
    Case("record for another version does not apply", !AltiumCompatCore.Applies(Rec("manual", "26.12.2.8", "pcb"), "26.12.2.9", running));
    Case("record with a different module hash does not apply", !AltiumCompatCore.Applies(Rec("manual", "26.12.2.9", "pcb", new Dictionary<string, string> { ["Altium.SDK.dll"] = "zz" }), "26.12.2.9", running));
    Case("record without module hashes does not apply", !AltiumCompatCore.Applies(Rec("manual", "26.12.2.9", "pcb", new Dictionary<string, string>()), "26.12.2.9", running));
    Case("record hashes compare case-insensitively", AltiumCompatCore.Applies(Rec("manual", "26.12.2.9", "pcb", new Dictionary<string, string> { ["Altium.SDK.dll"] = "AA" }), "26.12.2.9", running));
    var q = AltiumCompatCore.Qualification([Rec("manual", "26.12.2.9", "pcb,schematic"), Rec("selftest", "26.12.2.9", "pcb"), Rec("maintainer", "26.12.2.8", "*")],
        "26.12.2.9", running, ["pcb", "schematic", "library"]);
    Case("qualification: selftest wins over manual, other builds ignored, unknown family unqualified",
        q["pcb"].Kind == "selftest" && q["schematic"].Kind == "manual" && !q.ContainsKey("library"));
    Case("maintainer wildcard qualifies every family", AltiumCompatCore.Qualification([Rec("maintainer", "26.12.2.9", "*")], "26.12.2.9", running, ["pcb", "x"]).Count == 2);
    JsonNode Listed(string kind, string etch) { var r = Rec(kind, "26.12.2.9", "*"); r["etch_version"] = etch; return r; }
    Case("a maintainer record of another etch version qualifies nothing on this etch",
        AltiumCompatCore.Qualification([Listed("maintainer", "1.8.2")], "26.12.2.9", running, ["pcb"], "1.8.4").Count == 0
        && AltiumCompatCore.Qualification([Rec("maintainer", "26.12.2.9", "*")], "26.12.2.9", running, ["pcb"], "1.8.4").Count == 0);
    Case("a maintainer record of this etch version qualifies",
        AltiumCompatCore.Qualification([Listed("maintainer", "1.8.4")], "26.12.2.9", running, ["pcb"], "1.8.4")["pcb"].Kind == "maintainer");
    Case("self-test and manual records of another etch version still qualify the build",
        AltiumCompatCore.Qualification([Listed("selftest", "1.8.2"), Listed("manual", "1.8.0")], "26.12.2.9", running, ["pcb"], "1.8.4")["pcb"].Kind == "selftest");

    var ok = SurfaceVerdict.Compatible;
    var broken = new SurfaceVerdict("incompatible", [new SurfaceReason("method", "PCB.IPCB_Board", "X", "member-missing")], []);
    AltiumCompatCore.Refused? Decide(string action, bool mutating, SurfaceVerdict? verdict, bool qualified, (bool, string)? selfTest = null, SurfaceVerdict? host = null) =>
        AltiumCompatCore.Refusal(action, "pcb", mutating, "26.12.2.9", host ?? ok, verdict, () => qualified, selfTest);
    Case("incompatible read is refused 409 ALTIUM_SURFACE_INCOMPATIBLE with hint", Decide("pcb.inspect", false, broken, true) is { Code: "ALTIUM_SURFACE_INCOMPATIBLE" } r1
        && r1.Details["hint"] is string h1 && h1.Contains("26.12.2.9") && r1.Details["family"] as string == "pcb");
    Case("incompatible write is refused even when qualified", Decide("pcb.grids.apply", true, broken, true)?.Code == "ALTIUM_SURFACE_INCOMPATIBLE");
    Case("read in an unqualified family runs", Decide("pcb.inspect", false, ok, false) is null);
    // 26.10 dropped from 1.8.1 on: writes need 26.12+, even with an old qualification record or a self-test marker.
    AltiumCompatCore.Refused? On(string version, bool mutating, bool qualified, (bool, string)? selfTest = null) =>
        AltiumCompatCore.Refusal("pcb.grids.apply", "pcb", mutating, version, ok, ok, () => qualified, selfTest);
    Case("26.10 write is refused ALTIUM_UNSUPPORTED even when a 26.10 record qualifies it", On("26.10.1.2", true, true) is { Code: "ALTIUM_UNSUPPORTED" } oldRefused
        && oldRefused.Details["hint"] is string oldHint && oldHint.Contains("26.12"));
    Case("26.10 write is refused even with a self-test marker", On("26.10.1.2", true, false, (true, "inside")) is { Code: "ALTIUM_UNSUPPORTED" });
    Case("26.10 read still runs", On("26.10.1.2", false, false) is null);
    Case("26.12 and later qualified writes run", On("26.12.2.9", true, true) is null && On("27.1.0.4", true, true) is null && On("26.13", true, true) is null);
    Case("unreadable Altium version refuses writes", On("", true, true)?.Code == "ALTIUM_UNSUPPORTED" && On("x.y", true, true)?.Code == "ALTIUM_UNSUPPORTED");
    Case("supported boundary", AltiumCompatCore.Supported("26.12") && AltiumCompatCore.Supported("26.12.0.1") && !AltiumCompatCore.Supported("26.11.9.9") && !AltiumCompatCore.Supported("25.99"));
    {
        var oldRecords = new[] { JsonNode.Parse("{\"kind\":\"maintainer\",\"altium_version\":\"26.10.1.2\",\"modules_sha256\":{\"Altium.SDK.dll\":\"aa\"},\"families\":[\"*\"]}") };
        Case("a 26.10 compat record qualifies nothing", AltiumCompatCore.Qualification(oldRecords, "26.10.1.2", new Dictionary<string, string> { ["Altium.SDK.dll"] = "aa" }, ["pcb"]).Count == 0);
    }
    var u = Decide("pcb.grids.apply", true, ok, false);
    Case("write in an unqualified family is refused 409 ALTIUM_FAMILY_UNQUALIFIED with the contract hint", u?.Code == "ALTIUM_FAMILY_UNQUALIFIED"
        && u.Details["hint"] as string == "Altium 26.12.2.9 is new for etch: run `etch upgrade check` (self test) or `etch upgrade qualify --manual --family pcb --reason \"...\"`, or wait for the maintainer list (`etch update check`)");
    Case("write in a qualified family runs", Decide("pcb.grids.apply", true, ok, true) is null);
    Case("self-test write inside its work dir runs", Decide("pcb.grids.apply", true, ok, false, (true, "inside")) is null);
    Case("self-test write outside its work dir is refused", Decide("pcb.grids.apply", true, ok, false, (false, "outside"))?.Details["self_test"] as string == "outside");
    var hostBroken = new SurfaceVerdict("incompatible", [new SurfaceReason("method", "DXP.IServerModule", "New", "interface-member-added")], []);
    Case("incompatible host refuses everything but ping/worker status", Decide("pcb.inspect", false, ok, true, null, hostBroken)?.Code == "ALTIUM_HOST_INCOMPATIBLE"
        && Decide("system.ping", false, ok, true, null, hostBroken) is null);

    JsonElement P(object o) => JsonSerializer.SerializeToElement(o);
    const string wd = @"C:\Etch\canaries\upgrade-check-20261205T101010";
    Case("self test: every path inside the work dir", AltiumCompatCore.SelfTestTargetsInside(P(new { path = wd + @"\pcb\a.PcbDoc", nested = new[] { new { project_path = wd + @"\pcb\a.PrjPcb" } } }), wd, out _));
    Case("self test: forward slashes and case are normalized", AltiumCompatCore.SelfTestTargetsInside(P(new { path = "c:/etch/CANARIES/upgrade-check-20261205T101010/pcb/a.PcbDoc" }), wd, out _));
    Case("self test: one path outside refuses", !AltiumCompatCore.SelfTestTargetsInside(P(new { path = wd + @"\a.PcbDoc", output_path = @"C:\Users\me\design.PcbDoc" }), wd, out var why1) && why1.Contains("outside"));
    Case("self test: a job without a path refuses", !AltiumCompatCore.SelfTestTargetsInside(P(new { setting = "x" }), wd, out _));
    Case("self test: '..' escapes refuse", !AltiumCompatCore.SelfTestTargetsInside(P(new { path = wd + @"\..\..\Users\a.PcbDoc" }), wd, out _));
    Case("self test: UNC paths refuse", !AltiumCompatCore.SelfTestTargetsInside(P(new { path = @"\\server\share\a.PcbDoc" }), wd, out _));
    Case("self test: a sibling prefix is not inside", !AltiumCompatCore.SelfTestTargetsInside(P(new { path = wd + @"-other\a.PcbDoc" }), wd, out _));
    Case("self test: the work dir must be an upgrade-check folder directly under the canary root",
        !AltiumCompatCore.SelfTestTargetsInside(P(new { path = @"C:\Etch\work\a.PcbDoc" }), @"C:\Etch\work", out _)
        && !AltiumCompatCore.SelfTestTargetsInside(P(new { path = wd + @"\x\a.PcbDoc" }), wd + @"\x", out _)
        && AltiumCompatCore.SelfTestWorkDir(@"C:\Etch\canaries") is null && AltiumCompatCore.SelfTestWorkDir(@"C:\Etch\canaries\upgrade-check-") is null);

    var readOnlyDir = Directory.CreateTempSubdirectory("etch-selftest-").FullName;
    Directory.CreateDirectory(Path.Combine(readOnlyDir, "vcs", ".git", "objects", "ab"));
    var gitObject = Path.Combine(readOnlyDir, "vcs", ".git", "objects", "ab", "cdef");
    File.WriteAllText(gitObject, "x");
    File.SetAttributes(gitObject, FileAttributes.ReadOnly);
    var clearedCount = AltiumCompatCore.ClearReadOnly(readOnlyDir);
    var writable = !File.GetAttributes(gitObject).HasFlag(FileAttributes.ReadOnly);
    Directory.Delete(readOnlyDir, true);
    Case("self test: cleanup clears read-only files (git objects) before deleting the work dir", clearedCount == 1 && writable && !Directory.Exists(readOnlyDir));

    const string named = @"C:\Etch\canaries\instances\ma2\upgrade-check-20261205T101010";
    // Self-test canary rule: approval-exempt self-test jobs only on files etch staged into this run's work dir.
    {
        var ledger = new SelfTestCanaryCore.Ledger();
        var board = wd + @"\eco\a.PcbDoc"; var proj = wd + @"\eco\a.PrjPcb";
        Case("canary ledger: records uploads into a self-test work dir only", ledger.Record(board, "AA", "default") && ledger.Record(proj, "bb", "default")
            && !ledger.Record(@"C:\Etch\work\a.PcbDoc", "cc", "default") && !ledger.Record(@"C:\Etch\canaries\other\a.PcbDoc", "cc", "default")
            && ledger.Sha256(board.ToLowerInvariant()) == "aa");
        var disk = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [board] = "aa", [proj] = "bb", [wd + @"\eco\planted.PcbDoc"] = "dd" };
        string? Sha(string p) => disk.TryGetValue(p, out var v) ? v : null;
        bool NoLinks(string p) => false;
        JsonObject? G(string action, object prms, bool allowed = true, string? workDir = wd, Func<string, bool>? links = null, string instance = "default") =>
            SelfTestCanaryCore.Grant(action, P(prms), workDir, allowed, instance, ledger.Sha256, links ?? NoLinks, Sha, out _);
        var grant = G("pcb.eco_from_schematic", new { pcb_path = board, project_path = proj, plan_path = wd + @"\eco\plan.json" });
        Case("canary grant: staged, unchanged files of an allowed self-test ECO job", grant is not null && grant["files"]!.AsArray().Count == 2
            && SelfTestCanaryCore.Covers(grant, board, NoLinks, Sha) && SelfTestCanaryCore.Covers(grant, proj, NoLinks, Sha));
        Case("canary grant: refused for a non-self-test job and a refused marker",
            G("pcb.eco_from_schematic", new { pcb_path = board }, workDir: null) is null && G("pcb.eco_from_schematic", new { pcb_path = board }, allowed: false) is null);
        Case("canary grant: refused for any other action", G("pcb.rules.apply", new { path = board }) is null && G("design.pcb.apply", new { path = board }) is not null);
        Case("canary grant: refused outside the canary root", G("design.pcb.apply", new { path = @"C:\Etch\work\a.PcbDoc" }) is null
            && G("design.pcb.apply", new { path = @"C:\Users\me\design.PcbDoc" }) is null);
        Case("canary grant: '..', forward-slash and sibling-prefix escapes refused", G("design.pcb.apply", new { path = wd + @"\eco\..\..\..\work\a.PcbDoc" }) is null
            && G("design.pcb.apply", new { path = wd + @"-other\a.PcbDoc" }) is null && G("design.pcb.apply", new { path = @"\\server\share\a.PcbDoc" }) is null);
        Case("canary grant: a junction or symlink on the way is refused", G("design.pcb.apply", new { path = board }, links: p => p.EndsWith(@"\eco", StringComparison.OrdinalIgnoreCase)) is null
            && G("design.pcb.apply", new { path = board }, links: p => p == @"C:\Etch\canaries") is null);
        Case("canary grant: a pre-existing file the self test did not stage is refused", G("design.pcb.apply", new { path = wd + @"\eco\planted.PcbDoc" }) is null);
        disk[board] = "changed";
        Case("canary grant: a staged file changed since staging is refused, and the worker re-checks the hash", G("design.pcb.apply", new { path = board }) is null
            && !SelfTestCanaryCore.Covers(grant, board, NoLinks, Sha));
        disk[board] = "aa";
        Case("canary grant: another instance's work dir does not count", G("design.pcb.apply", new { path = board }, instance: "inst2") is null);
        Case("canary covers: only granted paths, never with a forged work dir", !SelfTestCanaryCore.Covers(grant, wd + @"\eco\planted.PcbDoc", NoLinks, Sha)
            && !SelfTestCanaryCore.Covers(new JsonObject { ["work_dir"] = @"C:\Etch\work", ["instance"] = "default", ["files"] = new JsonArray(new JsonObject { ["path"] = @"C:\Etch\work\a.PcbDoc", ["sha256"] = "aa" }) },
                @"C:\Etch\work\a.PcbDoc", NoLinks, p => "aa") && !SelfTestCanaryCore.Covers(null, board, NoLinks, Sha));
        var (clean, split) = SelfTestCanaryCore.Split("{\"path\":\"x\",\"" + SelfTestCanaryCore.ReservedParam + "\":{\"work_dir\":\"w\"}}");
        Case("canary split: the worker strips the reserved key; a client sending it is detectable", clean == "{\"path\":\"x\"}" && split?["work_dir"]?.GetValue<string>() == "w"
            && SelfTestCanaryCore.Split("{\"path\":\"x\"}").Grant is null && SelfTestCanaryCore.HasReserved(P(new Dictionary<string, object> { [SelfTestCanaryCore.ReservedParam] = 1 })));
    }
    Case("self test: a named instance uses its own canary folder", AltiumCompatCore.SelfTestTargetsInside(P(new { path = named + @"\a.PcbDoc" }), named, out _, "ma2")
        && !AltiumCompatCore.SelfTestTargetsInside(P(new { path = named + @"\a.PcbDoc" }), named, out _, "other")
        && !AltiumCompatCore.SelfTestTargetsInside(P(new { path = wd + @"\a.PcbDoc" }), wd, out _, "ma2"));
    byte[] List(params object[] entries) => JsonSerializer.SerializeToUtf8Bytes(new { schema = "org.etch.altium-compat", version = 1, serial = 7, issued_utc = "2026-12-05T00:00:00Z", entries });
    var exact = new { etch_version = "1.8.0", etch_surface_sha256 = "s1", altium_version = "26.12.2.9", altium_modules_sha256 = running, families = new[] { "*" }, selftest_receipt_sha256 = "r" };
    var m = AltiumCompatCore.MaintainerFamilies(List(exact), "1.8.0", "s1", "26.12.2.9", running);
    Case("maintainer list: the exact entry qualifies its families", m is { Serial: 7 } && m.Value.Families.SequenceEqual(["*"]));
    Case("maintainer list: another etch version, surface or a module subset gives nothing",
        AltiumCompatCore.MaintainerFamilies(List(exact), "1.7.0", "s1", "26.12.2.9", running)!.Value.Families.Length == 0
        && AltiumCompatCore.MaintainerFamilies(List(exact), "1.8.0", "s2", "26.12.2.9", running)!.Value.Families.Length == 0
        && AltiumCompatCore.MaintainerFamilies(List(exact with { altium_modules_sha256 = new Dictionary<string, string> { ["Altium.SDK.dll"] = "aa" } }), "1.8.0", "s1", "26.12.2.9", running)!.Value.Families.Length == 0);
    Case("maintainer list: a document of another schema is refused", AltiumCompatCore.MaintainerFamilies("{\"schema\":\"x\"}"u8.ToArray(), "1.8.0", null, "26.12.2.9", running) is null);

    // RFC 8032 section 7.1 test vectors 1 and 2.
    var pk1 = Convert.FromHexString("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
    var sig1 = Convert.FromHexString("e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b");
    var pk2 = Convert.FromHexString("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c");
    var sig2 = Convert.FromHexString("92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00");
    Case("Ed25519 verifies RFC 8032 test vectors 1 and 2", Ed25519Verify.Verify(pk1, [], sig1) && Ed25519Verify.Verify(pk2, [0x72], sig2));
    var tampered = sig2.ToArray(); tampered[5] ^= 1;
    Case("Ed25519 rejects a changed message, signature or key", !Ed25519Verify.Verify(pk2, [0x73], sig2) && !Ed25519Verify.Verify(pk2, [0x72], tampered) && !Ed25519Verify.Verify(pk1, [0x72], sig2));
    var pem = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "update-signing-key.pub"));
    Case("the shipped update key parses as an Ed25519 public key", Ed25519Verify.PublicKeyFromPem(pem).Length == 32);
    var doc = AltiumCompatCore.RecordsDocument([Rec("manual", "26.12.2.9", "pcb")]);
    Case("records document round-trips with sorted keys", AltiumCompatCore.ParseRecords(doc).Count == 1 && doc.IndexOf("\"records\"", StringComparison.Ordinal) < doc.IndexOf("\"schema\"", StringComparison.Ordinal));
}
// New-Altium-version notice: the decision (probe summary + records + shown-state) and the shown-state file.
{
    var running = new Dictionary<string, string> { ["Altium.SDK.dll"] = "aa", ["Altium.Edp.Interfaces.dll"] = "bb" };
    JsonNode Rec(string kind, string version, object? modules = null) =>
        JsonNode.Parse(JsonSerializer.Serialize(new { kind, altium_version = version, modules_sha256 = modules ?? running, families = new[] { "pcb" }, at = "2026-12-05T00:00:00Z" }))!;
    AltiumCompatNotice.Input In(string[]? hidden = null, bool host = false, IReadOnlyDictionary<string, string>? modules = null) =>
        new("26.12.2.9", modules ?? running, host, 285, 285 - (hidden?.Length ?? 0), hidden ?? [], 26);
    var none = new HashSet<string>();
    var n = AltiumCompatNotice.Decide(In(), [], none, true);
    Case("notice: an unqualified new build gets the one line with counts and the three ways to qualify", n is { Kind: "new-build" }
        && n.Message == "etch: Altium 26.12.2.9 is new — API surface compatible for 285/285 actions, 0 hidden; writes in 26 families wait for a check: run `etch upgrade check` (self test), `etch upgrade qualify --manual`, or wait for the maintainer list (`etch update check`)", n?.Message ?? "null");
    Case("notice: none when a record qualifies the build", AltiumCompatNotice.Decide(In(), [Rec("manual", "26.12.2.9")], none, true) is null
        && AltiumCompatNotice.Decide(In(), [Rec("maintainer", "26.12.2.9")], none, true) is null);
    Case("notice: a record for another version or module set does not silence it",
        AltiumCompatNotice.Decide(In(), [Rec("manual", "26.12.2.8"), Rec("manual", "26.12.2.9", new Dictionary<string, string> { ["Altium.SDK.dll"] = "zz", ["Altium.Edp.Interfaces.dll"] = "bb" })], none, true) is not null);
    Case("notice: none without a UI", AltiumCompatNotice.Decide(In(), [], none, false) is null && AltiumCompatNotice.Decide(In(host: true), [], none, false) is null);
    Case("notice: none once shown for this build", AltiumCompatNotice.Decide(In(), [], new HashSet<string> { n!.Key }, true) is null);
    Case("notice: another module hash is another build", AltiumCompatNotice.Decide(In(modules: new Dictionary<string, string> { ["Altium.SDK.dll"] = "cc", ["Altium.Edp.Interfaces.dll"] = "bb" }), [], new HashSet<string> { n.Key }, true) is not null);
    Case("notice: none for an unknown build (no module hashes)", AltiumCompatNotice.Decide(In(modules: new Dictionary<string, string>()), [], none, true) is null
        && AltiumCompatNotice.Decide(In(modules: new Dictionary<string, string> { ["Altium.SDK.dll"] = "missing" }), [], none, true) is null);
    var seven = new[] { "pcb.g", "pcb.a", "pcb.f", "pcb.b", "pcb.e", "pcb.c", "pcb.d" };
    var h = AltiumCompatNotice.Decide(In(seven), [], none, true)?.Message ?? "";
    Case("notice: hidden actions are counted, up to 5 named in order, and point to etch doctor",
        h.Contains("API surface compatible for 278/285 actions, 7 hidden") && h.EndsWith(". Hidden: pcb.a, pcb.b, pcb.c, pcb.d, pcb.e and 2 more; see `etch doctor`", StringComparison.Ordinal), h);
    var floor = AltiumCompatNotice.Decide(In(host: true), [Rec("maintainer", "26.12.2.9")], none, true);
    Case("notice: a failed host floor gets the short update-etch line, even on a qualified build", floor is { Kind: "host-floor" }
        && floor.Message == "etch: Altium 26.12.2.9: this etch does not support this Altium version; update etch (`etch update check`)", floor?.Message ?? "null");
    Case("notice: the host-floor line is remembered apart from the new-build line", floor!.Key != n.Key
        && AltiumCompatNotice.Decide(In(host: true), [], new HashSet<string> { floor.Key }, true) is null
        && AltiumCompatNotice.Decide(In(host: true), [], new HashSet<string> { n.Key }, true) is not null);

    var dir = Directory.CreateTempSubdirectory("etch-notice-");
    try
    {
        var path = Path.Combine(dir.FullName, "upgrade-gate", AltiumCompatNotice.StateFileName);
        Case("notice state: a missing file means nothing shown", AltiumCompatNotice.ShownKeys(path).Count == 0);
        AltiumCompatNotice.MarkShown(path, n, DateTimeOffset.Parse("2026-12-05T10:00:00Z"));
        AltiumCompatNotice.MarkShown(path, floor, DateTimeOffset.Parse("2026-12-05T10:00:01Z"));
        AltiumCompatNotice.MarkShown(path, n, DateTimeOffset.Parse("2026-12-05T10:00:02Z"));
        var keys = AltiumCompatNotice.ShownKeys(path);
        var text = File.ReadAllText(path);
        var doc = JsonNode.Parse(text)!;
        Case("notice state: shown builds persist once each, with schema and build, and the decision honours them",
            keys.SetEquals([n.Key, floor.Key]) && (string?)doc["schema"] == "org.etch.altium-notice-shown" && doc["shown"]!.AsArray().Count == 2
            && text.Contains("\"Altium.SDK.dll\": \"aa\"") && AltiumCompatNotice.Decide(In(), [], keys, true) is null, text);
        Case("notice state: the write is atomic (no stage file left behind)", Directory.GetFiles(Path.GetDirectoryName(path)!).Length == 1);
        File.WriteAllText(path, "{not json");
        Case("notice state: an unreadable file counts as nothing shown and is replaced on the next write", AltiumCompatNotice.ShownKeys(path).Count == 0
            && Record(() => AltiumCompatNotice.MarkShown(path, n, DateTimeOffset.UtcNow)) && AltiumCompatNotice.ShownKeys(path).SetEquals([n.Key]));
    }
    finally { dir.Delete(true); }
}
static bool Record(Action action) { action(); return true; }
// Signed binding update and source precedence (synthetic table; fixtures signed by the pytest with a throwaway key).
if (nativeUpdate is not null)
{
    var known = new Dictionary<string, NativeBindingsCore.Known>(StringComparer.Ordinal);
    using (var table = JsonDocument.Parse(File.ReadAllText(Path.Combine(nativeUpdate, "table.json"))))
    {
        Case("native update: the newest embedded build is the template",
            NativeBindingsCore.NewestBuild(table.RootElement)?.Value.GetProperty("altium_version").GetString() == "26.10.1.5");
        foreach (var op in NativeBindingsCore.NewestBuild(table.RootElement)!.Value.Value.GetProperty("operations").EnumerateObject())
            known[op.Name] = NativeBindingsCore.Describe(op.Name, op.Value);
    }
    var key = Ed25519Verify.PublicKeyFromPem(File.ReadAllText(Path.Combine(nativeUpdate, "test-key.pub")));
    var modules = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(nativeUpdate, "running.json")))!;
    string? Running(string name) => modules.GetValueOrDefault(name);
    byte[] Bytes(string name) => File.ReadAllBytes(Path.Combine(nativeUpdate, name));
    NativeBindingsCore.UpdateVerdict? Parse(string name, byte[]? data = null, byte[]? signingKey = null)
    {
        var signature = Convert.FromBase64String(File.ReadAllText(Path.Combine(nativeUpdate, name + ".json.sig")).Trim());
        try { return NativeBindingsCore.ParseUpdate(data ?? Bytes(name + ".json"), signature, signingKey ?? key, known, "26.12.2.9", Running); }
        catch (InvalidDataException) { return null; }
    }
    var good = Parse("good");
    Case("native update: a signed update supplies the known S4 entry for the exact running build",
        good is { Serial: 3 } && good.Entries.Select(e => e.Operation).SequenceEqual(["demo.s4.call"]) && good.Entries[0].ModuleSha256 == Running("Demo.dll"));
    Case("native update: unknown operations, S1-S3 entries, other modules, verifiers, fields and locators are rejected one by one",
        good is not null && good.Rejected.Count == 6 && new[] { "demo.unknown", "demo.s3.method", "demo.s4.module", "demo.s4.verifier", "demo.s4.fields", "demo.s4.locator" }
            .All(op => good.Rejected.Any(r => r.StartsWith(op + ":", StringComparison.Ordinal))));
    var tampered = Bytes("good.json");
    tampered[^3] ^= 1;
    Case("native update: a changed byte, another key or a bad document is refused as a whole",
        Parse("good", tampered) is null && Parse("good", signingKey: Ed25519Verify.PublicKeyFromPem(File.ReadAllText(Path.Combine(nativeUpdate, "other-key.pub")))) is null
        && Parse("notschema") is null);
    var other = Parse("otherbuild");
    Case("native update: an entry applies only when every listed module hash equals the running Altium",
        other is not null && other.Entries.Count == 0 && other.BuildKey is null);
    Case("native update: an attempt that never completed reads back as failed",
        NativeBindingsCore.Validation.Recovered("attempting") == "failed" && NativeBindingsCore.Validation.Recovered("validated") == "validated"
        && NativeBindingsCore.Validation.Recovered(null) == "failed" && NativeBindingsCore.Validation.Recovered("attempting", inOpenRun: true) == "attempting");
    var cache = JsonNode.Parse("{\"altium_version\":\"26.12.2.9\",\"rules_sha256\":\"r1\",\"modules\":{\"Demo.dll\":\"" + Running("Demo.dll") + "\"}}");
    Case("native update: a discovery cache is used only on the build and rules it was made with",
        NativeBindingsCore.CacheApplies(cache, "26.12.2.9", Running, "r1") && !NativeBindingsCore.CacheApplies(cache, "26.12.2.9", Running, "r2")
        && !NativeBindingsCore.CacheApplies(cache, "26.12.2.9", _ => "0", "r1") && !NativeBindingsCore.CacheApplies(cache, "26.10.1.5", Running, "r1"));
}

Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
