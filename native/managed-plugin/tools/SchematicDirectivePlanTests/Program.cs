using System.Text.Json;
using Etch.Plugin;
using static Etch.Plugin.SchematicDirectivePlan;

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

// Re-plan states: (action, exists, matches) -> state.
(string, bool, bool, string)[] states =
[
    ("create", false, false, "pending"), ("create", true, true, "noop"), ("create", true, false, "conflict"),
    ("update", false, false, "missing"), ("update", true, true, "noop"), ("update", true, false, "pending"),
    ("delete", true, false, "pending"), ("delete", false, false, "noop"),
];
Case("operation_state_table", () => states.All(row => OperationState(row.Item1, row.Item2, row.Item3) == row.Item4));
Case("unknown_action_refused", () => Code(() => OperationState("move", true, true)) == "INVALID_OPERATION");
Case("converged_only_when_all_noop", () => Converged(["noop", "noop"]) && !Converged(["noop", "pending"]) && Converged([]));

Case("alignment_round_trip", () => new[] { "left", "center", "right" }.All(name => AlignmentName(AlignmentEnumName(name)) == name));
Case("alignment_native_names", () => AlignmentEnumName("center") == "eHorizontalCentreAlign" && AlignmentEnumName("left") == "eLeftAlign" && AlignmentEnumName("right") == "eRightAlign");
Case("alignment_unknown_refused", () => Code(() => AlignmentEnumName("justify")) == "INVALID_TEXT_ALIGNMENT" && AlignmentName("eOther") == "unknown");

Case("diff_pair_adds_marker", () =>
{
    var result = DifferentialPairParameters(new Dictionary<string, string>());
    return result.Count == 1 && result["DifferentialPair"] == "True";
});
Case("diff_pair_keeps_rule_parameters", () =>
{
    var result = DifferentialPairParameters(new Dictionary<string, string> { ["ClassName"] = "USB", ["differentialpair"] = "true" });
    return result.Count == 2 && result["ClassName"] == "USB" && result["DifferentialPair"] == "True";
});
Case("diff_pair_false_refused", () => Code(() => DifferentialPairParameters(new Dictionary<string, string> { ["DifferentialPair"] = "False" })) == "DIFFERENTIAL_PAIR_PARAMETER_FIXED");

Case("no_erc_suppress_all", () => Code(() => ValidateNoErc(true, "", "")) == "none");
Case("no_erc_subset", () => Code(() => ValidateNoErc(false, "kinds", null)) == "none" && Code(() => ValidateNoErc(false, null, "pairs")) == "none");
Case("no_erc_all_with_subset_refused", () => Code(() => ValidateNoErc(true, "kinds", null)) == "NO_ERC_SUPPRESSION_CONFLICT");
Case("no_erc_empty_subset_refused", () => Code(() => ValidateNoErc(false, "", "")) == "NO_ERC_SUPPRESSION_REQUIRED");
Case("no_erc_symbol_round_trip", () => NoErcSymbols.All(name => NoErcSymbolName(NoErcSymbolEnumName(name)) == name) && NoErcSymbolName("eOther") == "unknown");
Case("no_erc_symbol_unknown_refused", () => Code(() => NoErcSymbolEnumName("star")) == "INVALID_NO_ERC_SYMBOL");
Case("rotation_quarter_turns", () => QuarterTurns(0) == 0 && QuarterTurns(270) == 3 && Code(() => QuarterTurns(45)) == "INVALID_ROTATION");

// Compare reads the open sheet: refuse unsaved edits and a file that moved away from the plan.
Case("compare_gate_clean", () => Code(() => CompareGate(false, "ABC", "abc")) == "none");
Case("compare_gate_unsaved_refused", () => Code(() => CompareGate(true, "abc", "abc")) == "UNSAVED_DOCUMENT_CHANGES");
Case("compare_gate_stale_refused", () => Code(() => CompareGate(false, "def", "abc")) == "NATIVE_STATE_STALE");

// Omitted bool fields: apply writes the table default, compare expects that same default.
Case("omitted_field_non_default_is_pending", () =>
    !BoolFieldMatches("text", "clip_to_rect", null, true) && !BoolFieldMatches("rectangle", "solid", null, true)
    && !BoolFieldMatches("note", "collapsed", null, true) && !BoolFieldMatches("blanket", "collapsed", null, true)
    && !BoolFieldMatches("compile-mask", "collapsed", null, true) && !BoolFieldMatches("image", "keep_aspect", null, false));
Case("omitted_field_default_is_noop", () =>
    BoolFieldMatches("text", "clip_to_rect", null, false) && BoolFieldMatches("text", "word_wrap", null, true) && BoolFieldMatches("note", "collapsed", null, false));
Case("apply_writes_what_compare_expects", () =>
    new[] { ("rectangle", "solid"), ("text", "transparent"), ("text", "word_wrap"), ("text", "show_border"), ("text", "clip_to_rect"),
            ("note", "collapsed"), ("compile-mask", "collapsed"), ("blanket", "collapsed"), ("image", "keep_aspect"), ("image", "embedded") }
    .All(f => BoolFieldMatches(f.Item1, f.Item2, null, WrittenBool(f.Item1, f.Item2, null)) && !BoolFieldMatches(f.Item1, f.Item2, null, !WrittenBool(f.Item1, f.Item2, null))));
Case("requested_field_wins", () => BoolFieldMatches("text", "clip_to_rect", true, true) && !BoolFieldMatches("text", "clip_to_rect", true, false) && WrittenBool("note", "collapsed", true));
Case("note_fill_not_written", () => WrittenBoolDefault("note", "solid") is null && WrittenBoolDefault("note", "transparent") is null
    && Code(() => WrittenBool("note", "solid", null)) == "UNDECLARED_FIELD_DEFAULT");
Case("unwritten_field_not_compared", () => BoolFieldMatches("port", "auto_size", null, true) && BoolFieldMatches("port", "auto_size", null, false));

Case("no_erc_whitespace_subset_is_empty", () => Code(() => ValidateNoErc(false, "   ", " ")) == "NO_ERC_SUPPRESSION_REQUIRED" && Code(() => ValidateNoErc(true, "  ", null)) == "none");
Case("no_erc_kinds_without_suppress_all_conflict", () => Code(() => ValidateNoErc(true, "Floating net labels", null)) == "NO_ERC_SUPPRESSION_CONFLICT");

// Hierarchy blocks (SheetHierarchyPlan): plan states, symbol from ports, ports from entries.
const long M = SheetHierarchyPlan.Mil;
Case("block_instance_states", () => SheetHierarchyPlan.InstanceState(false, false, 0, false) == "create" && SheetHierarchyPlan.InstanceState(true, true, 0, false) == "unchanged"
    && SheetHierarchyPlan.InstanceState(true, true, 2, true) == "update" && SheetHierarchyPlan.InstanceState(true, true, 2, false) == "conflict" && SheetHierarchyPlan.InstanceState(true, false, 0, true) == "conflict");
Case("block_delete_states", () => SheetHierarchyPlan.DeleteState(false, false) == "unchanged" && SheetHierarchyPlan.DeleteState(true, true) == "delete" && SheetHierarchyPlan.DeleteState(true, false) == "conflict");
var derived = SheetHierarchyPlan.SymbolFromPorts("S1", "explicit-instance", "ADC", "ADC.SchDoc", [1000 * M, 5000 * M], [("SDA", 3), ("CLK", 2), ("DOUT", 1), ("CLK", 2)]);
Case("symbol_from_ports_sides_and_grid", () => derived.Entries.Length == 3 && derived.Entries.Single(e => e.Name == "DOUT").Side == "right" && derived.Entries.Single(e => e.Name == "DOUT").AtNm[0] == 1000 * M + derived.SizeNm[0]
    && derived.Entries.Where(e => e.Side == "left").Select(e => e.Name).SequenceEqual(["CLK", "SDA"]) && derived.Entries.All(e => e.AtNm[1] % (100 * M) == 0) && derived.SizeNm.All(v => v % (100 * M) == 0) && derived.SizeNm[1] == 500 * M);
SheetSymbolReadback Readback(InstanceSpec spec) => new(spec.StableId, "hierarchical-sheet", spec.Name, spec.FileName, spec.AtNm[0], spec.AtNm[1], spec.SizeNm[0], spec.SizeNm[1],
    [.. spec.Entries.Select(e => new EntryReadback(e.StableId, e.Name, e.Side == "right" ? 1 : 0, e.IoType, e.AtNm[0], e.AtNm[1], null))], new Dictionary<string, string>());
Case("derived_symbol_readback_is_unchanged", () => SheetHierarchyPlan.Differences(derived, Readback(derived)).Count == 0);
Case("moved_symbol_differs", () => SheetHierarchyPlan.Differences(derived with { AtNm = [1100 * M, 5000 * M] }, Readback(derived)).Count == 1);
var ports = SheetHierarchyPlan.PortsFromEntries(Readback(derived).entries);
Case("ports_from_entries_one_per_name", () => ports.Length == 3 && ports.Single(p => p.Name == "DOUT").AtNm[0] == 6000 * M && ports.Single(p => p.Name == "CLK").IoType == 2 && ports.All(p => p.AtNm[1] <= 7000 * M));
Case("port_diff_equal_missing_extra_io", () => SheetHierarchyPlan.PortDifferences(ports, [("CLK", 2), ("SDA", 3), ("DOUT", 1)]).Count == 0
    && SheetHierarchyPlan.PortDifferences(ports, [("CLK", 3), ("SDA", 3), ("X", 0)]).Count == 3);

Console.WriteLine(string.Join("\n", failed.Select(f => "FAILED " + f)));
Console.WriteLine(JsonSerializer.Serialize(new { passed, failed }));
return failed.Count == 0 ? 0 : 1;

namespace Etch.Plugin
{
    internal sealed class ApiException(int httpStatus, string code, string message, object? details = null) : Exception(message)
    {
        public int HttpStatus { get; } = httpStatus;
        public string Code { get; } = code;
        public object? Details { get; } = details;
    }
}
