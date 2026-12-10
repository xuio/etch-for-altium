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

// SWAP-COMPILE-FALSE-CHANGE: m3 final compile ran across 1:00 AM; "12:59:55 AM" -> "1:00:55 AM" narrowed the CurrentTime
// parameter's bounds on 46 sheets (raw text "*" unchanged) and annotation_swap.apply rolled back on a clock tick.
var cleanup = JsonNode.Parse("""[{"path":"C:\\w\\mb\\A.SchDoc","permitted_generated_parameter_changes":[{"unique_id":"GRVUSNHK","before":"12:59:55 AM","after":"1:00:55 AM"}]},{"path":"C:\\w\\mb\\B.SchDoc"}]""");
var clockIds = CompileTransientRules.PermittedClockIds(cleanup);
var sheetA = clockIds.GetValueOrDefault("c:\\w\\mb\\a.schdoc");
Case("swap diff: census clock ids read per sheet (path case-insensitive)", sheetA is not null && sheetA.SetEquals(["GRVUSNHK"]) && clockIds["C:\\w\\mb\\B.SchDoc"].Count == 0);
Case("swap diff: permitted clock parameter with bounds-only change is a clock tick", CompileTransientRules.ClockBoundsOnly("parameter", "GRVUSNHK", "s1", "s1", sheetA));
Case("swap diff: permitted clock text string with bounds-only change is a clock tick", CompileTransientRules.ClockBoundsOnly("label", "GRVUSNHK", "s1", "s1", sheetA));
Case("swap diff: clock id not permitted by the census stays a change", !CompileTransientRules.ClockBoundsOnly("parameter", "OTHERID1", "s1", "s1", sheetA));
Case("swap diff: clock id permitted on another sheet stays a change", !CompileTransientRules.ClockBoundsOnly("parameter", "GRVUSNHK", "s1", "s1", clockIds["C:\\w\\mb\\B.SchDoc"]));
Case("swap diff: permitted clock that also moved or changed raw text stays a change", !CompileTransientRules.ClockBoundsOnly("parameter", "GRVUSNHK", "s1", "s2", sheetA));
Case("swap diff: non-text kind stays a change", !CompileTransientRules.ClockBoundsOnly("component", "GRVUSNHK", "s1", "s1", sheetA));
Case("swap diff: missing stable fingerprint stays a change", !CompileTransientRules.ClockBoundsOnly("parameter", "GRVUSNHK", null, null, sheetA) && !CompileTransientRules.ClockBoundsOnly("parameter", "GRVUSNHK", "s1", "s1", null));
Case("swap diff: no cleanup rows -> no permitted clocks", CompileTransientRules.PermittedClockIds(null).Count == 0 && CompileTransientRules.PermittedClockIds(JsonNode.Parse("{}")).Count == 0);
// SWAP-TEMPLATE-REIDENTIFIED (PS-MEM-PEAK7C m4): after the apply's save/reopen Altium re-instantiated the sheet template
// (BFTSCDFI -> FUCAQKWR, same B-6.SchDot) and parameter ADESDJUT (raw text "*") came back with another fingerprint.
var tpl = new Dictionary<string, string>(StringComparer.Ordinal) { ["BFTSCDFI"] = "FUCAQKWR" };
bool Tpb(string kind, string? id, string? id2, string? t1, string? t2, string? o1, string? o2, string? s1, string? s2, IReadOnlyDictionary<string, string>? map) =>
    CompileTransientRules.TemplateParameterBenign(kind, kind, id, id2, t1, t2, o1, o2, s1, s2, map);
Case("swap diff: parameter re-owned by the reidentified template with identical text is benign", Tpb("parameter", "ADESDJUT", "ADESDJUT", "*", "*", "BFTSCDFI", "FUCAQKWR", "n1", "n1", tpl));
Case("swap diff: byte-identical parameter with bounds-only change on a reidentified-template sheet is benign", Tpb("parameter", "ADESDJUT", "ADESDJUT", "*", "*", "SHEETOWN", "SHEETOWN", "n1", "n1", tpl));
Case("swap diff: template parameter with changed raw text stays a change", !Tpb("parameter", "ADESDJUT", "ADESDJUT", "*", "**", "BFTSCDFI", "FUCAQKWR", "n1", "n1", tpl) && !Tpb("parameter", "ADESDJUT", "ADESDJUT", null, null, "BFTSCDFI", "FUCAQKWR", "n1", "n1", tpl));
Case("swap diff: template parameter that moved or was renamed stays a change", !Tpb("parameter", "ADESDJUT", "ADESDJUT", "*", "*", "BFTSCDFI", "FUCAQKWR", "n1", "n2", tpl) && !Tpb("parameter", "ADESDJUT", "ADESDJUT", "*", "*", "BFTSCDFI", "FUCAQKWR", null, null, tpl));
Case("swap diff: parameter re-owned by an unrelated object stays a change", !Tpb("parameter", "ADESDJUT", "ADESDJUT", "*", "*", "BFTSCDFI", "OTHEROWN", "n1", "n1", tpl) && !Tpb("parameter", "ADESDJUT", "ADESDJUT", "*", "*", "OTHEROWN", "FUCAQKWR", "n1", "n1", tpl));
Case("swap diff: no reidentified template on the sheet -> parameter change stays", !Tpb("parameter", "ADESDJUT", "ADESDJUT", "*", "*", "SHEETOWN", "SHEETOWN", "n1", "n1", new Dictionary<string, string>()) && !Tpb("parameter", "ADESDJUT", "ADESDJUT", "*", "*", "SHEETOWN", "SHEETOWN", "n1", "n1", null));
Case("swap diff: non-parameter kind or changed unique id stays a change", !Tpb("label", "ADESDJUT", "ADESDJUT", "*", "*", "BFTSCDFI", "FUCAQKWR", "n1", "n1", tpl) && !Tpb("parameter", "ADESDJUT", "OTHERID1", "*", "*", "BFTSCDFI", "FUCAQKWR", "n1", "n1", tpl) && !Tpb("parameter", null, null, "*", "*", "BFTSCDFI", "FUCAQKWR", "n1", "n1", tpl) && !CompileTransientRules.TemplateParameterBenign("parameter", "label", "ADESDJUT", "ADESDJUT", "*", "*", "BFTSCDFI", "FUCAQKWR", "n1", "n1", tpl));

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

Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
