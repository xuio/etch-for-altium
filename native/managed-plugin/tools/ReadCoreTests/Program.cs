// usage: ReadCoreTests — library content-hash bases and compile-transient rules, accept and refuse cases.
using System.Text.Json.Nodes;
using Etch.Plugin;
using Etch.ProviderData;

var passed = 0;
var failed = 0;
void Case(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine("PASS " + name); }
    else { failed++; Console.WriteLine("FAIL " + name + ": " + detail); }
}
JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

// ------------------------------------------------------------ library hash bases
// A bundle stamped the way library.refresh stamps it (ProviderDocuments.QualifiedHash over the whole document).
JsonObject Bundle() => Obj("""
{"schema":"org.etch.library-bundle","version":"1.0.0","library_kind":"pcblib","library_name":"made",
 "coordinate_system":{"unit":"internal"},"layer_profile":{"top":1},"loss_report":{"complete":true,"blockers":[]},"assets":[],
 "resources":[
  {"address":"footprint/R0603","spec":{"pads":[{"name":"1","x_internal":-300000,"y_internal":0},{"name":"2","x_internal":300000,"y_internal":0}],"model_path":"C:/lib/r0603.step","unique_id":"AAAA"}},
  {"address":"footprint/C0402","spec":{"pads":[{"name":"1","x_internal":-200000,"y_internal":0}],"native_path":"C:/lib/made.PcbLib"}}]}
""");
JsonObject Stamped(JsonObject value) { value["content_hash"] = ProviderDocuments.QualifiedHash(value); return value; }

var bundle = Stamped(Bundle());
Case("bundle: refresh-stamped bundle accepted", LibraryIrCanonical.StaleHash(bundle) is null, bundle.ToJsonString());
var pad = Stamped(Bundle());
pad["resources"]![0]!["spec"]!["pads"]![1]!["x_internal"] = 310000;
var padStale = LibraryIrCanonical.StaleHash(pad);
Case("bundle: one changed pad refused (stale hash)", padStale is not null && padStale.Value.Supplied == (string?)bundle["content_hash"], padStale?.ToString() ?? "accepted");
var reordered = Stamped(Bundle());
var resources = reordered["resources"]!.AsArray();
var first = resources[0]!.DeepClone();
resources.RemoveAt(0);
resources.Add(first);
Case("bundle: resource order is not part of the provider hash (by design)", LibraryIrCanonical.StaleHash(reordered) is null && (string?)reordered["content_hash"] == (string?)bundle["content_hash"]);
var volatileOnly = Stamped(Bundle());
volatileOnly["resources"]![0]!["spec"]!["model_path"] = "D:/elsewhere/r0603.step";
volatileOnly["resources"]![0]!["spec"]!["unique_id"] = "BBBB";
Case("bundle: model_path/unique_id are not part of the provider hash (by design)", LibraryIrCanonical.StaleHash(volatileOnly) is null && (string?)volatileOnly["content_hash"] == (string?)bundle["content_hash"]);
var restamped = JsonNode.Parse(LibraryIrCanonical.Document(bundle))!.AsObject();
Case("bundle: canonical output keeps the provider hash", (string?)restamped["content_hash"] == (string?)bundle["content_hash"]);

var state = Stamped(Obj("""{"schema":"org.etch.library-state","version":"1.0.0","lineage":"l","serial":3,"library_kind":"pcblib","source_observation_hash":"sha256:00","resources":[]}"""));
Case("state: provider-stamped library state accepted", LibraryIrCanonical.StaleHash(state) is null);

JsonObject Component() => Obj("""
{"schema":"org.etch.component","version":"0.1.0","id":"r-10k","name":"R 10k","manufacturer":"M","mpn":"P","designator_prefix":"R",
 "footprints":[{"id":"b"},{"id":"a"}],"pin_map":[{"pin":"1"}],"sourcing":[{"id":"s"}]}
""");
var component = JsonNode.Parse(LibraryIrCanonical.Document(Component()))!.AsObject();
Case("component IR: IR-stamped document accepted", LibraryIrCanonical.StaleHash(component) is null, component.ToJsonString());
var componentEdit = component.DeepClone().AsObject();
componentEdit["mpn"] = "Q";
Case("component IR: changed field refused (stale hash)", LibraryIrCanonical.StaleHash(componentEdit) is not null);
var componentProvider = Stamped(Component());
Case("component IR: provider-basis stamp refused (bases are not interchangeable)", LibraryIrCanonical.StaleHash(componentProvider) is not null);
var fraction = Component();
fraction["parameters"] = Obj("""{"tolerance":0.5}""");
string? fractionCode = null;
try { LibraryIrCanonical.Document(fraction); } catch (LibraryIrCanonicalException refusal) { fractionCode = refusal.Code; }
Case("component IR: non-integral number refused", fractionCode == "NON_INTEGRAL_LIBRARY_NUMBER", fractionCode ?? "accepted");

// ------------------------------------------------------------ compile-transient rules
JsonObject Prim(int objectId, string prefix, string text, string uniqueId = "NNPYDQTT", int x = 58500000) => Obj(
    $$"""{"object_id":{{objectId}},"identifier":"{{text}}","description":"{{prefix}}{{text}}","unique_id":"{{uniqueId}}","location":{"x":{{x}},"y":3000000},"color":8388608}""");
bool Permitted(JsonObject before, JsonObject after) => CompileTransientRules.PermittedChange(before, after);

Case("compile: parameter clock text change accepted", Permitted(Prim(27, "Parameter ", "4:17:21 PM"), Prim(27, "Parameter ", "4:17:22 PM")));
Case("compile: text string clock change accepted (SpiritLevel)", Permitted(Prim(22, "Text String ", "10:12:58 PM"), Prim(22, "Text String ", "10:13:00 PM")));
Case("compile: 24-hour clock text accepted", Permitted(Prim(22, "Text String ", "22:12:58"), Prim(22, "Text String ", "22:13:00")));
Case("compile: non-clock text change refused", !Permitted(Prim(22, "Text String ", "Rev A"), Prim(22, "Text String ", "Rev B")));
Case("compile: clock to non-clock text refused", !Permitted(Prim(22, "Text String ", "10:12:58 PM"), Prim(22, "Text String ", "Rev B")));
Case("compile: text string with a different unique id refused", !Permitted(Prim(22, "Text String ", "10:12:58 PM"), Prim(22, "Text String ", "10:13:00 PM", "OTHERID1")));
Case("compile: object id change refused", !Permitted(Prim(22, "Text String ", "10:12:58 PM"), Prim(27, "Parameter ", "10:13:00 PM")));
Case("compile: designator change refused", !Permitted(Prim(34, "Designator ", "R1"), Prim(34, "Designator ", "R2")));
Case("compile: designator with clock-like text refused", !Permitted(Prim(34, "Designator ", "10:12:58 PM"), Prim(34, "Designator ", "10:13:00 PM")));
Case("compile: 'Free Documents' cleared on a parameter accepted", Permitted(Prim(27, "Parameter ", "Free Documents"), Prim(27, "Parameter ", "")));
Case("compile: 'Free Documents' cleared on a text string refused", !Permitted(Prim(22, "Text String ", "Free Documents"), Prim(22, "Text String ", "")));
Case("compile: clock change with a moved location refused", !Permitted(Prim(22, "Text String ", "10:12:58 PM"), Prim(22, "Text String ", "10:13:00 PM", x: 58600000)));
Case("compile: description not bound to the text refused", !Permitted(Prim(22, "Text String ", "10:12:58 PM"), Prim(22, "Parameter ", "10:13:00 PM")));
Case("compile: invalid 24-hour value refused", !Permitted(Prim(22, "Text String ", "22:12:58"), Prim(22, "Text String ", "25:13:00")));

// Raw special-string text (SCHIR-FOLLOW, CLOCK-SNAPSHOT-RACE): identifier and description are read separately and are
// both evaluated (=Time ticks between the two reads); with the raw text unchanged the record is unchanged.
JsonObject RawPrim(int objectId, string identifier, string description, string raw, string uniqueId = "NNPYDQTT")
{
    var row = Obj($$"""{"object_id":{{objectId}},"identifier":"{{identifier}}","description":"{{description}}","unique_id":"{{uniqueId}}","location":{"x":58500000,"y":3000000},"color":8388608}""");
    row["raw_text"] = raw;
    return row;
}
Case("compile: =Time ticked between identifier and description reads accepted (CLOCK-SNAPSHOT-RACE)",
    Permitted(RawPrim(22, "3:48:44 PM", "Text String 3:48:44 PM", "=Time"), RawPrim(22, "3:48:44 PM", "Text String 3:48:45 PM", "=Time")));
Case("compile: =CurrentTime parameter ticked between reads accepted",
    Permitted(RawPrim(27, "9:31:58 AM", "Parameter 9:31:59 AM", "*"), RawPrim(27, "9:32:02 AM", "Parameter 9:32:02 AM", "*")));
Case("compile: raw text change refused even with clock-like evaluated text",
    !Permitted(RawPrim(22, "3:48:44 PM", "Text String 3:48:44 PM", "=Time"), RawPrim(22, "3:48:45 PM", "Text String 3:48:45 PM", "=Date")));
Case("compile: raw text equal but moved refused", !Permitted(RawPrim(22, "1", "Text String 1", "=Time"), RawPrim(22, "1", "Text String 1", "=Time", "OTHERID1")));

// SCH IR spec: two refreshes of an unchanged sheet (CurrentTime evaluated differently) -> same spec and address.
JsonObject ParamSpec(string evaluated) => Obj($$"""{"kind":"parameter","name":"CurrentTime","value":"*","object_id":41,"object_kind":"parameter","identifier":"{{evaluated}}","description":"Parameter {{evaluated}}","unique_id":"ABCDEFGH","x_internal":100,"y_internal":200}""");
var specA = SchTextIdentity.Stabilize(ParamSpec("9:31:58 AM"), "*");
var specB = SchTextIdentity.Stabilize(ParamSpec("9:32:02 AM"), "*");
Case("sch ir: evaluated CurrentTime identifier does not change the spec", JsonNode.DeepEquals(specA, specB), specA.ToJsonString() + " vs " + specB.ToJsonString());
var addressA = SchTextIdentity.ParameterUniqueId((JsonObject)specA.DeepClone());
var addressB = SchTextIdentity.ParameterUniqueId((JsonObject)specB.DeepClone());
Case("sch ir: evaluated CurrentTime identifier keeps the parameter address", addressA == addressB, addressA + " vs " + addressB);
var specC = SchTextIdentity.Stabilize(ParamSpec("9:31:58 AM"), "=Date");
Case("sch ir: raw text edit changes the parameter address", SchTextIdentity.ParameterUniqueId((JsonObject)specC.DeepClone()) != addressA);
Case("sch ir: non-text record keeps its identifier", SchTextIdentity.Stabilize(Obj("""{"identifier":"Wire","description":"Wire"}"""), null)["identifier"]?.GetValue<string>() == "Wire");
// SCHIR-FOLLOW3: Altium COM objects answer every type test with yes, so the text rule is chosen by object kind.
foreach (var kind in new[] { "eWire", "eRectangle", "ePin", "eJunction" })
{
    var kept = SchTextIdentity.StabilizeKind(Obj("""{"identifier":"Wire 12","description":"Wire from 1 to 2"}"""), kind, "raw");
    Case($"sch ir: non-text kind {kind} keeps identifier and description",
        kept["identifier"]?.GetValue<string>() == "Wire 12" && kept["description"]?.GetValue<string>() == "Wire from 1 to 2", kept.ToJsonString());
}
// SchTextIdentity and ScriptReceiptCore.SchKey share one raw-text rule; old callers get identical results.
Case("sch key: raw text key unchanged", ScriptReceiptCore.SchKey("eLabel", "AB12", 10, -20, "9:31:58 AM", "=CurrentTime") == "eLabel|AB12|10,-20|=CurrentTime");
Case("sch key: identifier key unchanged", ScriptReceiptCore.SchKey("eWire", "CD34", 0, 5, "Wire 12", null, "v=0,5;10,5") == "eWire|CD34|0,5|Wire 12|v=0,5;10,5");
Case("sch key: null text and identifier unchanged", ScriptReceiptCore.SchKey("eJunction", "EF56", 1, 2, null, null) == "eJunction|EF56|1,2|");
foreach (var (identifier, raw) in new (string?, string?)[] { ("9:31:58 AM", "=CurrentTime"), ("Wire", null), ("x", ""), (null, "*") })
{
    var seeded = Obj("""{"identifier":"seed","description":"d"}""");
    seeded["identifier"] = identifier;
    var spec = SchTextIdentity.Stabilize(seeded, raw);
    var key = ScriptReceiptCore.SchKey("eLabel", "U", 0, 0, identifier, raw);
    Case($"sch key and sch ir agree on identity ({identifier ?? "null"}/{raw ?? "null"})",
        spec["identifier"]?.ToString() == ScriptReceiptCore.SchIdentity(identifier, raw) && key == "eLabel|U|0,0|" + (raw ?? identifier), spec.ToJsonString() + " / " + key);
}
Case("sch key: receipt raw-text kinds are the old RawTextKinds set",
    SchTextIdentity.KeyKinds.Order(StringComparer.Ordinal).SequenceEqual(new[] { "eLabel", "eNetLabel", "ePowerObject", "eParameter", "eDesignator", "eCrossSheetConnector", "eTextFrame", "eNote" }.Order(StringComparer.Ordinal)),
    string.Join(",", SchTextIdentity.KeyKinds));
foreach (var kind in SchTextIdentity.TextKinds)
{
    var text = SchTextIdentity.StabilizeKind(Obj("""{"identifier":"9:31:58 AM","description":"Label 9:31:58 AM"}"""), kind, "=CurrentTime");
    Case($"sch ir: text kind {kind} carries raw text, no description",
        text["identifier"]?.GetValue<string>() == "=CurrentTime" && !text.ContainsKey("description"), text.ToJsonString());
}

// ------------------------------------------------------------ pcb.inspect report=<name> (PCB Reports menu data)
JsonObject Report(string name, params PcbReportItem[] items) =>
    System.Text.Json.JsonSerializer.SerializeToNode(PcbReportCore.Build(name, items))!.AsObject();
PcbReportItem[] Board() =>
[
    new("net", "GND"), new("net", "VCC"), new("net", "NC_SPARE"),
    new("component", null, Side: "top"), new("component", null, Side: "top"), new("component", null, Side: "bottom"),
    new("pad", "GND", HoleNm: 1_000_000), new("pad", "VCC", HoleNm: 1_000_000), new("pad", "GND"), new("pad", "VCC"),
    new("pad", null, HoleNm: 3_200_000, Plated: false),
    new("via", "GND", HoleNm: 300_000), new("via", "GND", HoleNm: 300_000), new("via", "VCC", HoleNm: 1_000_000),
    new("track", "GND"), new("track", "GND"), new("arc", "VCC"), new("track", null),
    new("connection", "VCC"), new("connection", "VCC"),
];
Case("pcb report: known names only", PcbReportCore.Known("board_information") && PcbReportCore.Known("netlist_status")
    && !PcbReportCore.Known("bom") && !PcbReportCore.Known("") && !PcbReportCore.Known("Board_Information"));
{
    var info = Report("board_information", Board());
    var counts = info["primitive_counts"]!.AsObject();
    Case("pcb report: board information counts by family", info["report"]!.GetValue<string>() == "board_information"
        && counts["pad"]!.GetValue<int>() == 5 && counts["via"]!.GetValue<int>() == 3 && counts["track"]!.GetValue<int>() == 3
        && counts["connection"]!.GetValue<int>() == 2 && string.Join(",", counts.Select(kv => kv.Key)) == "arc,component,connection,net,pad,track,via", info.ToJsonString());
    var parts = info["components"]!.AsObject();
    Case("pcb report: components split top/bottom", parts["total"]!.GetValue<int>() == 3 && parts["top"]!.GetValue<int>() == 2
        && parts["bottom"]!.GetValue<int>() == 1, parts.ToJsonString());
    var pads = info["pads"]!.AsObject();
    var drills = info["drill_table"]!.AsArray().Select(row => row!.ToJsonString()).ToArray();
    Case("pcb report: drill table by size and plating, smd pads excluded", pads["total"]!.GetValue<int>() == 5
        && pads["surface_mount"]!.GetValue<int>() == 2 && pads["through_hole"]!.GetValue<int>() == 3
        && info["drill_hole_count"]!.GetValue<int>() == 6 && drills.Length == 3
        && drills[0] == "{\"hole_size_nm\":300000,\"plated\":true,\"pads\":0,\"vias\":2,\"total\":2}"
        && drills[1] == "{\"hole_size_nm\":1000000,\"plated\":true,\"pads\":2,\"vias\":1,\"total\":3}"
        && drills[2] == "{\"hole_size_nm\":3200000,\"plated\":false,\"pads\":1,\"vias\":0,\"total\":1}", string.Join(" ", drills));
    Case("pcb report: board information net and unrouted totals", info["net_count"]!.GetValue<int>() == 3
        && info["unrouted_connection_count"]!.GetValue<int>() == 2, info.ToJsonString());
}
{
    var status = Report("netlist_status", Board());
    var nets = status["nets"]!.AsArray().Select(row => row!.AsObject()).ToArray();
    Case("pcb report: netlist status rows sorted with node and unrouted counts", status["net_count"]!.GetValue<int>() == 3
        && status["unrouted_connection_count"]!.GetValue<int>() == 2 && status["nets_with_unrouted"]!.GetValue<int>() == 1
        && string.Join(",", nets.Select(n => n["name"]!.GetValue<string>())) == "GND,NC_SPARE,VCC"
        && nets[0].ToJsonString() == "{\"name\":\"GND\",\"node_count\":2,\"vias\":2,\"tracks\":2,\"arcs\":0,\"unrouted_connections\":0,\"fully_routed\":true}"
        && nets[2]["unrouted_connections"]!.GetValue<int>() == 2 && !nets[2]["fully_routed"]!.GetValue<bool>(), status.ToJsonString());
    Case("pcb report: net without primitives listed with zero nodes",
        nets[1].ToJsonString() == "{\"name\":\"NC_SPARE\",\"node_count\":0,\"vias\":0,\"tracks\":0,\"arcs\":0,\"unrouted_connections\":0,\"fully_routed\":true}", nets[1].ToJsonString());
    var reversed = Report("netlist_status", Board().Reverse().ToArray());
    Case("pcb report: output independent of iteration order", reversed.ToJsonString() == status.ToJsonString()
        && Report("board_information", Board().Reverse().ToArray()).ToJsonString() == Report("board_information", Board()).ToJsonString());
}
{
    // B16-UNROUTED1 (live SL1 canary: net CCLK unrouted to 0 tracks, 2 pads, no connection object in the walk -> reported
    // unrouted 0 / fully_routed true). Pads of one net on different copper islands are unrouted connections (islands - 1)
    // even when the board holds no connection (ratsnest) object; connection objects still count when they say more.
    PcbReportItem[] split =
    [
        new("net", "CCLK"), new("net", "GND"), new("net", "VCC"),
        new("pad", "CCLK", Island: 7), new("pad", "CCLK", Island: 9),
        new("pad", "GND", Island: 1), new("pad", "GND", Island: 1), new("pad", "GND", Island: 1), new("track", "GND"),
        new("pad", "VCC", Island: 4), new("pad", "VCC", Island: 4), new("connection", "VCC"),
    ];
    var status = Report("netlist_status", split);
    var rows = status["nets"]!.AsArray().Select(row => row!.AsObject()).ToDictionary(row => row["name"]!.GetValue<string>());
    Case("pcb report: pads on separate copper islands are unrouted without connection objects",
        rows["CCLK"]["unrouted_connections"]!.GetValue<int>() == 1 && !rows["CCLK"]["fully_routed"]!.GetValue<bool>()
        && rows["GND"]["unrouted_connections"]!.GetValue<int>() == 0 && rows["GND"]["fully_routed"]!.GetValue<bool>()
        && rows["VCC"]["unrouted_connections"]!.GetValue<int>() == 1 && !rows["VCC"]["fully_routed"]!.GetValue<bool>()
        && status["unrouted_connection_count"]!.GetValue<int>() == 2 && status["nets_with_unrouted"]!.GetValue<int>() == 2, status.ToJsonString());
    var info = Report("board_information", split);
    Case("pcb report: board information unrouted total matches netlist status",
        info["unrouted_connection_count"]!.GetValue<int>() == 2, info.ToJsonString());
    Case("pcb report: both reports state via and unrouted definitions",
        (info["definitions"]?.ToJsonString() ?? "").Contains("testpoint") && (status["definitions"]?.ToJsonString() ?? "").Contains("island"),
        (info["definitions"]?.ToJsonString() ?? "none"));
}
{
    // B16-VIAS1 (live SL1: board_information vias 223, holes 225): a via with a testpoint flag is census family
    // "testpoint"; AD26's Board Information and Netlist Status count it as a via (and its hole in the drill table).
    var withTestpoint = Board().Append(new("testpoint", "GND", HoleNm: 300_000)).ToArray();
    var info = Report("board_information", withTestpoint);
    var drill = info["drill_table"]!.AsArray()[0]!.ToJsonString();
    var gnd = Report("netlist_status", withTestpoint)["nets"]!.AsArray()[0]!.AsObject();
    Case("pcb report: testpoint vias counted as vias", info["vias"]!.GetValue<int>() == 4
        && info["primitive_counts"]!.AsObject()["testpoint"]!.GetValue<int>() == 1 && info["drill_hole_count"]!.GetValue<int>() == 7
        && drill == "{\"hole_size_nm\":300000,\"plated\":true,\"pads\":0,\"vias\":3,\"total\":3}"
        && gnd["vias"]!.GetValue<int>() == 3, info.ToJsonString() + " " + gnd.ToJsonString());
}

Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
