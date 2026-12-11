using System.Text.Json;
using Etch.Plugin;
using static Etch.Plugin.MultiBoardSystemPlan;

var passed = new List<string>();
var failed = new List<string>();
void Case(string name, Func<bool> check)
{
    try { (check() ? passed : failed).Add(name); }
    catch (Exception error) { failed.Add(name + ": " + error.Message); }
}
string Code(Action action)
{
    try { action(); return "none"; }
    catch (ApiException error) { return error.Code; }
}
Desired P(string json) => Parse(JsonDocument.Parse(json).RootElement);
string Full(string value) => value.StartsWith("C:", StringComparison.Ordinal) ? value : @"C:\w\sys\" + value;

const string Supply = @"C:\w\sup\Supply.PrjPcb";
const string Audio = @"C:\w\aud\Audio.PrjPcb";
const string Want = """
{"modules":[{"designator":"M1","title":"USB Supply","child_project":"C:\\w\\sup\\Supply.PrjPcb","x":150,"y":250,"width":250,"height":300},
            {"designator":"M2","title":"Audio 4ch","child_project":"C:\\w\\aud\\Audio.PrjPcb","x":650,"y":250,"width":300,"height":300}],
 "connections":[{"from":"M1.X2","to":"M2.X1","kind":"cable"},{"from":"M2.X3A","to":"M2.X2B"},{"from":"M2.X3B","to":"M2.X2C","kind":"wire"}]}
""";
var connectors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
{
    [Supply] = ["X2", "X3"],
    [Audio] = ["X1", "X2", "X2A", "X2B", "X2C", "X2D", "X3", "X3A", "X3B", "X3C", "X3D"]
};
ExistingModule[] Applied() =>
[
    new("M1", "USB Supply", @"..\sup\Supply.PrjPcb", ["X2", "X3"]),
    new("M2", "Audio 4ch", Audio, ["X1", "X2A", "X2B", "X2C", "X2D", "X3A", "X3B", "X3C", "X3D"])
];
ExistingConnection[] AppliedConnections() =>
[
    new("C1", ["M2.X1", "M1.X2"], "cable"),
    new("C2", ["M2.X3A", "M2.X2B"], "wire"),
    new("C3", ["M2.X3B", "M2.X2C"], "wire")
];
string FullRel(string value) => value.StartsWith(@"..\", StringComparison.Ordinal) ? @"C:\w\" + value[3..] : Full(value);

Case("fresh_document_plans_every_object", () =>
{
    var r = Diff(P(Want), [], [], Full, connectors);
    return r.Changes.Count(c => c.Object == "module" && c.Action == "create") == 2 && r.Changes.Count(c => c.Object == "connection") == 3 && r.Conflicts.Length == 0;
});
Case("connection_kind_defaults_to_wire", () => P(Want).Connections[1].Kind == "wire" && P(Want).Connections[0].Kind == "cable");
Case("modules_first_then_connections_in_request_order", () =>
{
    var keys = Diff(P(Want), [], [], Full, connectors).Changes.Select(c => c.Key).ToArray();
    return keys[0] == "M1" && keys[1] == "M2" && keys[2] == PairKey("M1.X2", "M2.X1");
});
Case("applied_state_replans_empty", () =>
{
    var r = Diff(P(Want), Applied(), AppliedConnections(), FullRel, connectors);
    return r.Changes.Length == 0 && r.Conflicts.Length == 0 && r.Kept.Length == 5;
});
Case("shared_entry_is_a_warning_not_a_conflict", () =>
{
    var r = Diff(P(Want.Replace("\"connections\":[", "\"connections\":[{\"from\":\"M1.X2\",\"to\":\"M2.X2D\",\"kind\":\"direct\"},")), Applied(), AppliedConnections(), FullRel, connectors);
    return r.Conflicts.Length == 0 && r.Changes.Length == 1 && r.Warnings.Single().StartsWith("Entry M1.X2 would be used by 2 connections");
});
Case("applied_state_has_no_shared_entry_warning", () => Diff(P(Want), Applied(), AppliedConnections(), FullRel, connectors).Warnings.Length == 0);
Case("connection_direction_does_not_matter", () => PairKey("M2.X1", "M1.X2") == PairKey("M1.X2", "M2.X1")
    && Diff(P(Want), Applied(), [new("C1", ["M1.X2", "M2.X1"], null)], FullRel, connectors).Changes.Count(c => c.Object == "connection") == 2);
Case("existing_module_bound_elsewhere_is_a_conflict", () =>
{
    var r = Diff(P(Want), [new("M1", "USB Supply", Audio, ["X1"])], [], FullRel, connectors);
    return r.Conflicts.Any(c => c.Code == "MULTIBOARD_SYSTEM_MODULE_CONFLICT" && c.Key == "M1") && r.Changes.All(c => c.Key != "M1");
});
Case("existing_module_other_title_is_a_conflict", () =>
    Diff(P(Want), [new("M1", "Power", Supply, ["X2", "X3"])], [], FullRel, connectors).Conflicts.Any(c => c.Code == "MULTIBOARD_SYSTEM_MODULE_CONFLICT"));
Case("existing_connection_other_kind_is_a_conflict", () =>
    Diff(P(Want), Applied(), [new("C1", ["M1.X2", "M2.X1"], "harness")], FullRel, connectors).Conflicts.Any(c => c.Code == "MULTIBOARD_SYSTEM_CONNECTION_CONFLICT"));
Case("entry_not_a_connector_of_new_module", () =>
{
    var r = Diff(P(Want.Replace("M1.X2", "M1.X1")), [], [], Full, connectors);
    return r.Conflicts.Single().Code == "MULTIBOARD_SYSTEM_ENTRY_NOT_A_CONNECTOR" && r.Conflicts.Single().Message.Contains("System=Connector") && r.Conflicts.Single().Key == PairKey("M1.X1", "M2.X1");
});
Case("child_without_connectors_names_the_rule", () =>
    Diff(P(Want), [], [], Full, new Dictionary<string, string[]>()) is var r0 && r0.Conflicts.Length == 3
    && r0.Conflicts.All(c => c.Code == "MULTIBOARD_SYSTEM_ENTRY_NOT_A_CONNECTOR" && c.Message.Contains("found: none")));
Case("entry_missing_on_existing_module", () =>
    Diff(P(Want), [new("M1", "USB Supply", Supply, ["X3"]), Applied()[1]], [], FullRel, connectors).Conflicts.Single().Code == "MULTIBOARD_SYSTEM_ENTRY_NOT_FOUND");
Case("endpoint_on_unknown_module", () =>
    Diff(P("""{"connections":[{"from":"M9.X1","to":"M2.X1"}]}"""), Applied(), [], FullRel, connectors).Conflicts.Single().Code == "MULTIBOARD_SYSTEM_MODULE_UNKNOWN");
Case("connections_only_request_on_existing_modules", () =>
{
    var r = Diff(P("""{"connections":[{"from":"M1.X3","to":"M2.X2D","kind":"harness"}]}"""), Applied(), AppliedConnections(), FullRel, connectors);
    return r.Changes.Single().Object == "connection" && r.Unmanaged.Length == 5;
});
Case("unlisted_objects_are_left_alone", () =>
    Diff(P(Want), [.. Applied(), new("M7", "Other", @"C:\w\x\X.PrjPcb", [])], AppliedConnections(), FullRel, connectors).Unmanaged.SequenceEqual(["M7"]));
Case("relative_child_path_resolves_against_the_mbsdoc", () =>
    Diff(P(Want.Replace(@"C:\\w\\sup\\Supply.PrjPcb", @"..\\sup\\Supply.PrjPcb")), Applied(), AppliedConnections(), FullRel, connectors).Changes.Length == 0);
Case("hash_deterministic_and_bound", () =>
{
    var d = P(Want);
    var r = Diff(d, [], [], Full, connectors);
    var h = Hash("ABC", d, r, Full);
    var reordered = P(Want.Replace("""{"from":"M1.X2","to":"M2.X1","kind":"cable"}""", """{"to":"M1.X2","from":"M2.X1","kind":"cable"}"""));
    return h == Hash("abc", d, r, Full) && h == Hash("abc", reordered, Diff(reordered, [], [], Full, connectors), Full)
        && h != Hash("abd", d, r, Full)
        && h != Hash("abc", P(Want.Replace("\"x\":150", "\"x\":151")), r, Full)
        && h != Hash("abc", P(Want.Replace("\"kind\":\"cable\"", "\"kind\":\"wire\"")), r, Full);
});
Case("readback_clean_after_apply", () =>
    Mismatches(P(Want), Diff(P(Want), [], [], Full, connectors), [], [], Applied(), AppliedConnections(), FullRel, connectors).Length == 0);
Case("readback_missing_connection", () =>
    Mismatches(P(Want), Diff(P(Want), [], [], Full, connectors), [], [], Applied(), AppliedConnections()[..2], FullRel, connectors).Any(m => m.Contains("did not read back")));
Case("readback_module_without_entries", () =>
    Mismatches(P("""{"modules":[{"designator":"M1","child_project":"C:\\w\\sup\\Supply.PrjPcb","x":0,"y":0,"width":10,"height":10}]}"""),
        Diff(P("""{"modules":[{"designator":"M1","child_project":"C:\\w\\sup\\Supply.PrjPcb","x":0,"y":0,"width":10,"height":10}]}"""), [], [], Full, connectors),
        [], [], [new("M1", null, Supply, [])], [], FullRel, connectors).Any(m => m.Contains("no entries")));
Case("module_of_child_without_connectors_may_have_no_entries", () =>
    Mismatches(P("""{"modules":[{"designator":"M1","child_project":"C:\\w\\sup\\Supply.PrjPcb","x":0,"y":0,"width":10,"height":10}]}"""),
        Diff(P("""{"modules":[{"designator":"M1","child_project":"C:\\w\\sup\\Supply.PrjPcb","x":0,"y":0,"width":10,"height":10}]}"""), [], [], Full, new Dictionary<string, string[]>()),
        [], [], [new("M1", null, Supply, [])], [], FullRel, new Dictionary<string, string[]>()).Length == 0);
Case("readback_extra_object_is_a_mismatch", () =>
    Mismatches(P(Want), Diff(P(Want), [], [], Full, connectors), [], [], Applied(), [.. AppliedConnections(), new("C4", ["M1.X3", "M2.X2D"], "wire")], FullRel, connectors).Any(m => m.Contains("connection count 4")));
Case("readback_lost_module_is_a_mismatch", () =>
    Mismatches(P("""{"connections":[{"from":"M1.X3","to":"M2.X2D"}]}"""), Diff(P("""{"connections":[{"from":"M1.X3","to":"M2.X2D"}]}"""), Applied(), [], FullRel, connectors),
        Applied(), [], [Applied()[0]], [new("C1", ["M1.X3", "M2.X2D"], "wire")], FullRel, connectors).Any(m => m.Contains("disappeared")));
const string Lone = """{"modules":[{"designator":"M3","child_project":"C:\\w\\sup\\Supply.PrjPcb","board_file":"C:\\w\\sup\\Other.PcbDoc","x":2000,"y":0,"width":10,"height":10}]}""";
Case("new_module_of_child_without_connectors_warns", () =>
    Diff(P(Lone), [], [], Full, new Dictionary<string, string[]>()) is var r1 && r1.Conflicts.Length == 0 && r1.Warnings.Single().Contains("System=Connector"));
Case("kept_module_other_board_warns", () =>
    Diff(P(Lone), [new("M3", null, Supply, ["X2", "X3"], @"C:\w\sup\Supply.PcbDoc")], [], Full, connectors) is var r2 && r2.Changes.Length == 0
    && r2.Warnings.Single().Contains("Other.PcbDoc") && Diff(P(Lone), [new("M3", null, Supply, ["X2", "X3"], @"C:\w\sup\Other.PcbDoc")], [], Full, connectors).Warnings.Length == 0);
Case("existing_module_entries_changed_is_a_mismatch", () =>
{
    var want = P("""{"modules":[{"designator":"M3","child_project":"C:\\w\\sup\\Supply.PrjPcb","x":2000,"y":0,"width":10,"height":10}],"connections":[{"from":"M1.X3","to":"M2.X2D"}]}""");
    var plan = Diff(want, Applied(), [], FullRel, connectors);
    var after = new List<ExistingModule> { new("M1", "USB Supply", Supply, ["X2", "X3", "X4"]), Applied()[1], new("M3", null, Supply, ["X2", "X3"]) };
    var clean = new List<ExistingModule> { Applied()[0], Applied()[1], new("M3", null, Supply, ["X3", "X2"]) };
    List<ExistingConnection> conn = [new("C1", ["M1.X3", "M2.X2D"], "wire")];
    return Mismatches(want, plan, Applied(), [], after, conn, FullRel, connectors).Any(m => m.Contains("existing module M1 changed its entries"))
        && Mismatches(want, plan, Applied(), [], clean, conn, FullRel, connectors).Length == 0;
});
Case("hash_binds_child_connectors_and_pending_import", () =>
{
    var d = P(Want); var r = Diff(d, [], [], Full, connectors);
    var a = Hash("AB", d, r, Full, connectors, ["x"]);
    var fewer = new Dictionary<string, string[]>(connectors) { [Supply] = ["X2"] };
    return a == Hash("ab", d, r, Full, connectors, ["x"]) && a != Hash("ab", d, r, Full, fewer, ["x"]) && a != Hash("ab", d, r, Full, connectors, ["x", "y"]);
});
Case("overlap_with_unlisted_existing_module_warns", () =>
    OverlapWarnings(P(Lone), Diff(P(Lone), [], [], Full, connectors), [("M9", [2005d, 5, 10, 10]), ("M?", [0d, 0, 10, 10]), ("M?", [9000d, 0, 1, 1])]).Single().Contains("M9"));
Case("missing_connection_kind_name_is_reported", () =>
    MissingKindNames(["sdctUnassigned", "sdctDirect", "sdctWire", "sdctWireGroup", "sdctCable"]).SequenceEqual(["sdctharness"])
    && MissingKindNames(["sdctUnassigned", "sdctDirect", "sdctWire", "sdctWireGroup", "sdctCable", "sdctHarness"]).Length == 0);
Case("import_selection_takes_only_new_differences", () =>
{
    JsonElement D(string id, string designator, string unique) => JsonSerializer.SerializeToElement(new { difference_id = id, kind = "eDifference_ExtraSystemDesignModuleConnector", tree_descriptor = "Extra", semantic_fields = new { object2_designator = designator, object2_unique_id = unique } });
    var before = new[] { D("a", "X4", "\\X4") };
    var (ids, ambiguous) = ImportSelection(before, [D("a", "X4", "\\X4"), D("b", "X2", "\\X2"), D("c", "X1", "\\4CH\\X1")]);
    var (_, clash) = ImportSelection(before, [D("a", "X4", "\\X4"), D("d", "X4", "\\X4")]);
    return ids.SequenceEqual(["b", "c"]) && ambiguous.Length == 0 && clash.SequenceEqual(["d"]);
});
Case("refusals", () =>
    Code(() => P("""{"modules":[]}""")) == "MULTIBOARD_SYSTEM_EMPTY"
    && Code(() => P("""{"modules":[{"designator":"M1","child_project":"a.PrjMbd","x":0,"y":0,"width":1,"height":1}]}""")) == "MULTIBOARD_SYSTEM_CHILD_NOT_PRJPCB"
    && Code(() => P("""{"modules":[{"designator":"M1","child_project":"a.PrjPcb","board_file":"a.SchDoc","x":0,"y":0,"width":1,"height":1}]}""")) == "MULTIBOARD_SYSTEM_BOARD_NOT_PCBDOC"
    && Code(() => P("""{"modules":[{"designator":"M.1","child_project":"a.PrjPcb","x":0,"y":0,"width":1,"height":1}]}""")) == "MULTIBOARD_SYSTEM_DESIGNATOR_INVALID"
    && Code(() => P("""{"modules":[{"designator":"M1","child_project":"a.PrjPcb","x":0,"y":0,"width":0,"height":1}]}""")) == "MULTIBOARD_SYSTEM_MODULE_SIZE_INVALID"
    && Code(() => P("""{"modules":[{"designator":"M1","child_project":"a.PrjPcb","y":0,"width":1,"height":1}]}""")) == "FIELD_REQUIRED"
    && Code(() => P("""{"modules":[{"designator":"M1","child_project":"a.PrjPcb","x":0,"y":0,"width":5,"height":5},{"designator":"M2","child_project":"b.PrjPcb","x":4,"y":4,"width":5,"height":5}]}""")) == "MULTIBOARD_SYSTEM_MODULES_OVERLAP"
    && Code(() => P("""{"modules":[{"designator":"M1","child_project":"a.PrjPcb","x":0,"y":0,"width":1,"height":1},{"designator":"M1","child_project":"b.PrjPcb","x":9,"y":9,"width":1,"height":1}]}""")) == "MULTIBOARD_SYSTEM_DUPLICATE_MODULE"
    && Code(() => P("""{"connections":[{"from":"M1","to":"M2.X1"}]}""")) == "MULTIBOARD_SYSTEM_ENDPOINT_INVALID"
    && Code(() => P("""{"connections":[{"from":"M1.X1","to":"M1.X1"}]}""")) == "MULTIBOARD_SYSTEM_CONNECTION_SELF"
    && Code(() => P("""{"connections":[{"from":"M1.X1","to":"M2.X1","kind":"rope"}]}""")) == "MULTIBOARD_SYSTEM_CONNECTION_KIND_UNKNOWN"
    && Code(() => P("""{"connections":[{"from":"M1.X1","to":"M2.X1"},{"from":"M2.X1","to":"M1.X1"}]}""")) == "MULTIBOARD_SYSTEM_DUPLICATE_CONNECTION"
    && Code(() => P("""{"modules":[{"designator":"M1","child_project":"a.PrjPcb","x":0,"y":0,"width":1,"height":1,"rotation":90}]}""")) == "UNKNOWN_FIELD");

// SIGNIN-PRE3: preflights before multiboard.erc.check (fake file system + fake sign-in state reads).
const string Mbd = @"C:\w\lsweep\mb\Audio4System.PrjMbd";
const string MbdText = "[Design]\r\nVersion=1.0\r\nVaultGUID=\r\n[Document1]\r\nDocumentPath=Audio4System.MbsDoc\r\n[Document2]\r\nDocumentPath=..\\EtchAudio4\\EtchAudio4.PrjPcb\r\n[Document3]\r\nDocumentPath=..\\..\\a4sup\\EtchDemoUsbLdo\\EtchDemoUsbLdo.PrjPcb\r\n[Document4]\r\nDocumentPath=Audio4System.MbaDoc\r\n[GeneratedDocument1]\r\nDocumentPath=Out\\x.PrjPcb\r\n";
const string ChildA = @"C:\w\lsweep\EtchAudio4\EtchAudio4.PrjPcb";
const string ChildB = @"C:\w\a4sup\EtchDemoUsbLdo\EtchDemoUsbLdo.PrjPcb";
Func<string, bool> Fs(params string[] files) => path => files.Contains(path, StringComparer.OrdinalIgnoreCase);
ApiException? Refusal(Action action) { try { action(); return null; } catch (ApiException error) { return error; } }
string Json(object? value) => JsonSerializer.Serialize(value);
const string Linked = "[Design]\r\nManagedProjectGUID={5B1C7E2A-0000-4000-8000-000000000001}\r\nContentTypeGUID=CB6F2064-E317-11DF-B822-12313F0024A2\r\n";
const string Offline = "[Design]\r\nManagedProjectGUID=\r\nVaultGUID=\r\nRevisionGUID=\r\nContentTypeGUID=CB6F2064-E317-11DF-B822-12313F0024A2\r\nWORKSPACECOLOR=123\r\n";
var reads = 0;
Func<SignInRead> State(SignInReadState state, bool connected = false, bool loggedIn = false) => () => { reads++; return new SignInRead(state, connected, loggedIn); };
string GateCode(string text, Func<SignInRead> read) => Refusal(() => MultiBoardPreflightCore.RequireSignInForLinkedProjects("multiboard.erc.check", [(Mbd, text)], read))?.Code ?? "none";

Case("preflight_child_paths_only_prjpcb_document_sections", () =>
    MultiBoardPreflightCore.ChildProjectPaths(MbdText).SequenceEqual([@"..\EtchAudio4\EtchAudio4.PrjPcb", @"..\..\a4sup\EtchDemoUsbLdo\EtchDemoUsbLdo.PrjPcb"]));
Case("preflight_child_path_resolves_against_the_prjmbd", () =>
    MultiBoardPreflightCore.ResolveWindowsPath(Mbd, @"..\..\a4sup\EtchDemoUsbLdo\EtchDemoUsbLdo.PrjPcb") == ChildB
    && MultiBoardPreflightCore.ResolveWindowsPath(Mbd, @".\sub/x.PrjPcb") == @"C:\w\lsweep\mb\sub\x.PrjPcb"
    && MultiBoardPreflightCore.ResolveWindowsPath(Mbd, @"D:\abs\y.PrjPcb") == @"D:\abs\y.PrjPcb");
Case("preflight_child_missing_refuses_naming_the_paths", () =>
    Refusal(() => MultiBoardPreflightCore.RequireChildProjects("multiboard.erc.check", Mbd, MbdText, Fs(ChildA))) is { } e
    && e.Code == "MULTIBOARD_CHILD_PROJECT_MISSING" && Json(e.Details).Contains(Json(ChildB)) && !Json(e.Details).Contains(Json(ChildA)));
Case("preflight_complete_project_passes", () =>
    Refusal(() => MultiBoardPreflightCore.RequireChildProjects("multiboard.erc.check", Mbd, MbdText, Fs(ChildA, ChildB))) is null);
Case("preflight_offline_project_not_gated_and_not_read", () =>
{
    reads = 0;
    return GateCode(Offline, State(SignInReadState.NoSingleton)) == "none" && reads == 0
        && MultiBoardPreflightCore.WorkspaceLinkFields(Offline).Length == 0;
});
Case("preflight_linked_fields_detected", () => MultiBoardPreflightCore.WorkspaceLinkFields(Linked).SequenceEqual(["ManagedProjectGUID"]));
Case("preflight_linked_nil_singleton_refuses", () => GateCode(Linked, State(SignInReadState.NoSingleton)) == "ALTIUM_SIGN_IN_REQUIRED");
Case("preflight_linked_offline_state_refuses", () => GateCode(Linked, State(SignInReadState.Read, false, false)) == "ALTIUM_SIGN_IN_REQUIRED");
Case("preflight_linked_connected_signed_out_refuses", () => GateCode(Linked, State(SignInReadState.Read, true, false)) == "ALTIUM_SIGN_IN_REQUIRED");
Case("preflight_linked_signed_in_passes", () => GateCode(Linked, State(SignInReadState.Read, true, true)) == "none");
Case("preflight_linked_no_reader_or_unverified_refuses", () =>
    GateCode(Linked, State(SignInReadState.Unavailable, true, true)) == "ALTIUM_SIGN_IN_REQUIRED"
    && GateCode(Linked, State(SignInReadState.Unverified, true, true)) == "ALTIUM_SIGN_IN_REQUIRED"
    && GateCode(Linked, State(SignInReadState.ModuleNotLoaded)) == "ALTIUM_SIGN_IN_REQUIRED"
    && GateCode(Linked, () => throw new InvalidOperationException("read")) == "ALTIUM_SIGN_IN_REQUIRED");
Case("preflight_sign_in_refusal_is_a_preflight_with_the_hint", () =>
    Refusal(() => MultiBoardPreflightCore.RequireSignInForLinkedProjects("multiboard.erc.check", [(Mbd, Offline), (ChildA, Linked)], State(SignInReadState.NoSingleton))) is { } e
    && e.Message.Contains("Sign in to Altium yourself") && Json(e.Details).Contains("\"subtype\":\"preflight\"") && Json(e.Details).Contains(Json(ChildA)) && !Json(e.Details).Contains(Json(Mbd)));
// SIGNIN-PRE3B: the one shared preflight (both checks, file reads only) and the owning-PrjMbd lookup for MbsDoc/MbaDoc paths.
string Texts(string path) => path.Equals(Mbd, StringComparison.OrdinalIgnoreCase) ? MbdText : path.Equals(ChildB, StringComparison.OrdinalIgnoreCase) ? Linked : Offline;
Case("preflight_run_child_missing_before_any_state_read", () =>
{
    reads = 0;
    return Refusal(() => MultiBoardPreflightCore.Run("multiboard.inspect", Mbd, Fs(ChildA), Texts, State(SignInReadState.Read, true, true)))?.Code == "MULTIBOARD_CHILD_PROJECT_MISSING" && reads == 0;
});
Case("preflight_run_linked_child_refuses_without_reader", () =>
    Refusal(() => MultiBoardPreflightCore.Run("multiboard.system.plan", Mbd, Fs(ChildA, ChildB), Texts, State(SignInReadState.Unavailable)))?.Code == "ALTIUM_SIGN_IN_REQUIRED");
Case("preflight_run_offline_complete_passes_without_read", () =>
{
    reads = 0;
    return Refusal(() => MultiBoardPreflightCore.Run("multiboard.erc.check", Mbd, Fs(ChildA, ChildB), _ => Offline, State(SignInReadState.Unavailable))) is null && reads == 0;
});
Case("preflight_owning_projects_match_listed_documents_only", () =>
    MultiBoardPreflightCore.OwningProjects(@"C:\w\lsweep\mb\audio4system.mbadoc", [Mbd, @"C:\w\lsweep\mb\Other.PrjMbd"], p => p == Mbd ? MbdText : "[Document1]\r\nDocumentPath=Else.MbaDoc\r\n").SequenceEqual([Mbd])
    && MultiBoardPreflightCore.OwningProjects(@"C:\w\lsweep\mb\Loose.MbsDoc", [Mbd], _ => MbdText).Length == 0);

Console.WriteLine(string.Join("\n", failed.Select(f => "FAILED " + f)));
Console.WriteLine(JsonSerializer.Serialize(new { passed, failed }));
return failed.Count == 0 ? 0 : 1;

namespace Etch.Plugin
{
    // Same options as ServerConfig.cs JsonOptions (the canonical hash serialises through them).
    internal static class JsonOptions
    {
        internal static readonly JsonSerializerOptions Default = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = false };
        internal static readonly JsonSerializerOptions Indented = new(Default) { WriteIndented = true };
    }

    internal sealed class ApiException(int httpStatus, string code, string message, object? details = null) : Exception(message)
    {
        public int HttpStatus { get; } = httpStatus;
        public string Code { get; } = code;
        public object? Details { get; } = details;
    }
}
