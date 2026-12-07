using System.Text.Json;
using Etch.Plugin;
using static Etch.Plugin.ActiveBomPlan;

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
Desired Parse(string json) => ParseDesired(JsonDocument.Parse(json).RootElement);
Dictionary<string, string?> V(params (string, string?)[] pairs) => pairs.ToDictionary(p => p.Item1, p => p.Item2, StringComparer.OrdinalIgnoreCase);
List<NativeLine> Native(params NativeLine[] lines) => [.. lines];

const string Want = """{"desired":{"custom_columns":["Assembly Note","Stock Code"],"lines":[{"designators":["U1"],"line_number":"10","values":{"Assembly Note":"Reflow side A","Stock Code":"IC-0001"}},{"designators":["C1","C2"],"line_number":"30","values":{"Stock Code":"CAP-0010"}}]}}""";
string[] cols = ["Assembly Note", "Stock Code"];
var fresh = Native(new NativeLine(["C1", "C2"], null, V(), true), new NativeLine(["U1"], null, V(), true), new NativeLine(["R1"], null, V(), true));
var applied = Native(new NativeLine(["C1", "C2"], "30", V(("Stock Code", "CAP-0010")), true), new NativeLine(["U1"], "10", V(("Assembly Note", "Reflow side A"), ("Stock Code", "IC-0001")), true), new NativeLine(["R1"], null, V(), true));

Case("diff_fresh_document", () =>
{
    var changes = Diff(Parse(Want), [], fresh);
    return changes.Count(c => c.Kind == "custom_columns") == 1 && changes.Count(c => c.Kind == "line_number") == 2 && changes.Count(c => c.Kind == "value") == 3;
});
Case("diff_converged_is_empty", () => Diff(Parse(Want), cols, applied).Count == 0);
Case("mismatches_converged_is_empty", () => Mismatches(Parse(Want), cols, applied).Count == 0);
Case("mismatches_detect_value", () => Mismatches(Parse(Want), cols, Native(applied[0], new NativeLine(["U1"], "10", V(("Stock Code", "IC-0001")), true))).Count == 1);
Case("diff_one_value_changed", () =>
{
    var changes = Diff(Parse(Want.Replace("IC-0001", "IC-0009")), cols, applied);
    return changes.Count == 1 && changes[0] is { Kind: "value", Line: "U1", Column: "Stock Code", Before: "IC-0001", After: "IC-0009" };
});
Case("null_clears_and_equals_empty", () =>
{
    var clear = Parse("""{"desired":{"custom_columns":["Stock Code"],"lines":[{"designators":["U1"],"values":{"Stock Code":null}}]}}""");
    return Diff(clear, ["Stock Code"], Native(new NativeLine(["U1"], null, V(("Stock Code", "IC-0001")), true))).Single().After is null
        && Diff(clear, ["Stock Code"], Native(new NativeLine(["U1"], null, V(("Stock Code", "")), true))).Count == 0;
});
Case("unchanged_columns_not_rewritten", () => Diff(Parse(Want), cols, fresh).All(c => c.Kind != "custom_columns"));
Case("line_key_order_case_space_insensitive", () => LineKey(["c2", " C1"]) == LineKey(["C1", "C2"]) && LineKey(["C1", "C2"]) == "C1,C2");
Case("designators_from_native_text", () => Designators("C1, C2").SequenceEqual(["C1", "C2"]) && Designators("").Length == 0);
Case("hash_deterministic_across_input_order", () =>
{
    var reordered = """{"desired":{"lines":[{"designators":["c2","C1"],"values":{"Stock Code":"CAP-0010"},"line_number":"30"},{"designators":["U1"],"line_number":"10","values":{"Stock Code":"IC-0001","Assembly Note":"Reflow side A"}}],"custom_columns":["Assembly Note","Stock Code"]}}""";
    var a = Parse(Want); var b = Parse(reordered);
    return Document("p", "b", new string('a', 64), a, Diff(a, [], fresh)).Hash == Document("p", "b", new string('a', 64), b, Diff(b, [], fresh)).Hash;
});
Case("hash_bound_to_bom_bytes", () =>
{
    var d = Parse(Want);
    return Document("p", "b", new string('a', 64), d, Diff(d, cols, applied)).Hash != Document("p", "b", new string('b', 64), d, Diff(d, cols, applied)).Hash;
});
Case("hash_bound_to_desired", () =>
{
    var a = Parse(Want); var b = Parse(Want.Replace("CAP-0010", "CAP-0011"));
    return Document("p", "b", new string('a', 64), a, Diff(a, cols, applied)).Hash != Document("p", "b", new string('a', 64), b, Diff(b, cols, applied)).Hash;
});
Case("column_order_is_a_change", () => Diff(Parse(Want), ["Stock Code", "Assembly Note"], applied).Single().Kind == "custom_columns");
Case("non_custom_column_refused", () => Code(() => Diff(Parse("""{"desired":{"lines":[{"designators":["U1"],"values":{"Comment":"x"}}]}}"""), cols, applied)) == "ACTIVEBOM_COLUMN_NOT_CUSTOM");
Case("missing_line_refused", () => Code(() => Diff(Parse("""{"desired":{"lines":[{"designators":["Q9"],"line_number":"1"}]}}"""), cols, applied)) == "ACTIVEBOM_LINE_NOT_FOUND");
Case("partial_group_is_not_a_line", () => Code(() => Diff(Parse("""{"desired":{"lines":[{"designators":["C1"],"line_number":"1"}]}}"""), cols, applied)) == "ACTIVEBOM_LINE_NOT_FOUND");
Case("unresolved_catalog_item_refused", () => Code(() => Diff(Parse("""{"desired":{"lines":[{"designators":["R1"],"line_number":"1"}]}}"""), cols, Native(new NativeLine(["R1"], null, V(), false)))) == "ACTIVEBOM_CATALOG_ITEM_UNRESOLVED");
Case("duplicate_line_refused", () => Code(() => Parse("""{"desired":{"lines":[{"designators":["C1","C2"]},{"designators":["C2","C1"]}]}}""")) == "ACTIVEBOM_LINE_DUPLICATE");
Case("invalid_column_names_refused", () => new[] { "A|B", "A=B", "A!B", "%ID%", "" }.All(name => Code(() => Parse("{\"desired\":{\"custom_columns\":[" + JsonSerializer.Serialize(name) + "]}}")) is "ACTIVEBOM_CUSTOM_COLUMN_INVALID" or "EMPTY_STRING"));
Case("duplicate_column_refused", () => Code(() => Parse("""{"desired":{"custom_columns":["Note A","note a"]}}""")) == "ACTIVEBOM_CUSTOM_COLUMN_INVALID");
Case("unknown_field_refused", () => Code(() => Parse("""{"desired":{"lines":[{"designators":["U1"],"supplier":"x"}]}}""")) == "UNKNOWN_FIELD");
Case("desired_required", () => Code(() => Parse("""{}""")) == "ACTIVEBOM_DESIRED_REQUIRED");
Case("non_string_value_refused", () => Code(() => Parse("""{"desired":{"lines":[{"designators":["U1"],"values":{"Stock Code":5}}]}}""")) == "INVALID_PARAMETER_VALUE");
Case("custom_columns_option_keeps_native_entries", () => CustomColumnsOption("Assembly Note=-1", cols) == "Assembly Note=-1|Stock Code=0");
Case("entries_parse_names", () => Entries("Assembly Note=-1|Stock Code=-1").Select(e => e.Name).SequenceEqual(cols) && Entries(null).Count == 0);
Case("visible_with_appends_missing", () => VisibleWith("Line #=100|Comment=100", cols) == "Line #=100|Comment=100|Assembly Note=100|Stock Code=100" && VisibleWith("Stock Code=100|Assembly Note=100", cols) is null);
Case("pairs_parse_native_text", () =>
{
    var pairs = Pairs("Quantity=2|Designator=C1, C2|%CATALOGID%=13|Model:Footprint=a=b|Note=");
    return pairs["Designator"] == "C1, C2" && pairs["%CATALOGID%"] == "13" && pairs["Model:Footprint"] == "a=b" && pairs["Note"] == "";
});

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
