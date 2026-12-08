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

Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
