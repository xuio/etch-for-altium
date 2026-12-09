// PinSwapSheetCheck tests: a changed pin passes the "pin" update method's sheet check only when it is exactly a
// declared swap. Prints one JSON line {"passed":[...],"failed":[...]} (tests/test_pin_swap_sheet_check.py reads it).
using System.Text.Json;
using Etch.Plugin;
using static Etch.Plugin.PinSwapSheetCheck;

var passed = new List<string>();
var failed = new List<string>();
void Case(string name, Func<bool> body)
{
    try { (body() ? passed : failed).Add(name); }
    catch (Exception error) { failed.Add(name + ": " + error.GetType().Name + ": " + error.Message); }
}

PinFacts P(string number, string name, string geometry, string owner = "CMP1", int part = 1, string electrical = "eElectricPassive") => new(owner, part, number, name, electrical, geometry);
var before = new Dictionary<string, PinFacts> { ["A"] = P("2", "TX+", "g2"), ["B"] = P("5", "RX+", "g5"), ["C"] = P("3", "TX-", "g3"), ["D"] = P("6", "RX-", "g6"), ["E"] = P("1", "GND", "g1") };
var pairs = new[] { new DeclaredPair("CMP1", 1, "2", "5"), new DeclaredPair("CMP1", 1, "3", "6") };
Dictionary<string, PinFacts> With(params (string Id, PinFacts Pin)[] changes) { var d = new Dictionary<string, PinFacts>(before); foreach (var (id, pin) in changes) d[id] = pin; return d; }

Case("relabel_in_place_is_the_swap", () => Evaluate(before, With(("A", P("5", "RX+", "g2")), ("B", P("2", "TX+", "g5")), ("C", P("6", "RX-", "g3")), ("D", P("3", "TX-", "g6"))), pairs).Allowed.SetEquals(["A", "B", "C", "D"]));
Case("moved_objects_is_the_swap", () => Evaluate(before, With(("A", P("2", "TX+", "g5")), ("B", P("5", "RX+", "g2"))), pairs).Allowed.SetEquals(["A", "B"]));
Case("number_only_relabel_refused", () => Evaluate(before, With(("A", P("5", "TX+", "g2")), ("B", P("2", "RX+", "g5"))), pairs).Allowed.Count == 0);
Case("undeclared_pin_refused", () => !Evaluate(before, With(("E", P("1", "GND", "g9"))), pairs).Allowed.Contains("E"));
Case("other_component_refused", () => Evaluate(before.ToDictionary(e => e.Key, e => e.Value with { OwnerUid = "OTHER" }), before.ToDictionary(e => e.Key, e => e.Value with { OwnerUid = "OTHER" }), pairs).Allowed.Count == 0);
Case("swap_plus_geometry_change_refused", () => Evaluate(before, With(("A", P("5", "RX+", "g2x")), ("B", P("2", "TX+", "g5"))), pairs).Allowed.Count == 0);
Case("electrical_not_exchanged_refused", () => Evaluate(before, With(("A", P("5", "RX+", "g2", electrical: "eElectricIO")), ("B", P("2", "TX+", "g5"))), pairs).Allowed.Count == 0);
Case("wrong_part_refused", () => Evaluate(before, With(("A", P("5", "RX+", "g2")), ("B", P("2", "TX+", "g5"))), [new DeclaredPair("CMP1", 2, "2", "5")]).Allowed.Count == 0);
Case("removed_pin_refused", () => { var after = With(("B", P("2", "TX+", "g5"))); after.Remove("A"); return Evaluate(before, after, pairs).Allowed.Count == 0; });

Console.WriteLine(JsonSerializer.Serialize(new { passed, failed }));
