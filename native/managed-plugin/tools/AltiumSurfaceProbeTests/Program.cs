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
for (var i = 0; i + 1 < args.Length; i += 2)
{
    if (args[i] == "--manifest") manifests.Add(args[i + 1]);
    else if (args[i] == "--altium") altiums.Add(args[i + 1]);
    else if (args[i] == "--desktop-ref") desktopRef = args[i + 1];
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

    var ok = SurfaceVerdict.Compatible;
    var broken = new SurfaceVerdict("incompatible", [new SurfaceReason("method", "PCB.IPCB_Board", "X", "member-missing")], []);
    AltiumCompatCore.Refused? Decide(string action, bool mutating, SurfaceVerdict? verdict, bool qualified, (bool, string)? selfTest = null, SurfaceVerdict? host = null) =>
        AltiumCompatCore.Refusal(action, "pcb", mutating, "26.12.2.9", host ?? ok, verdict, () => qualified, selfTest);
    Case("incompatible read is refused 409 ALTIUM_SURFACE_INCOMPATIBLE with hint", Decide("pcb.inspect", false, broken, true) is { Code: "ALTIUM_SURFACE_INCOMPATIBLE" } r1
        && r1.Details["hint"] is string h1 && h1.Contains("26.12.2.9") && r1.Details["family"] as string == "pcb");
    Case("incompatible write is refused even when qualified", Decide("pcb.grids.apply", true, broken, true)?.Code == "ALTIUM_SURFACE_INCOMPATIBLE");
    Case("read in an unqualified family runs", Decide("pcb.inspect", false, ok, false) is null);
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
        && n.Message == "etch: Altium 26.12.2.9 is new — 285/285 actions compatible, 0 hidden; writes in 26 families wait for a check: run `etch upgrade check` (self test), `etch upgrade qualify --manual`, or wait for the maintainer list (`etch update check`)", n?.Message ?? "null");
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
        h.Contains("278/285 actions compatible, 7 hidden") && h.EndsWith(". Hidden: pcb.a, pcb.b, pcb.c, pcb.d, pcb.e and 2 more; see `etch doctor`", StringComparison.Ordinal), h);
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
Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
