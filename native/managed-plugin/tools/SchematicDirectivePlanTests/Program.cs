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

Case("port_cross_ref_process_parameters", () => PortCrossRefProcessParameters("add") == "Action=AddToProject" && PortCrossRefProcessParameters("remove") == "Action=RemoveFromProject"
    && Code(() => PortCrossRefProcessParameters("toggle")) == "INVALID_PORT_CROSS_REF_MODE");
Case("sheet_set_digest_order_and_case_free", () => SheetSetDigest([("C:\\a.SchDoc", "AB"), ("C:\\b.SchDoc", "cd")]) == SheetSetDigest([("c:\\B.schdoc", "CD"), ("c:\\A.schdoc", "ab")])
    && SheetSetDigest([("C:\\a.SchDoc", "ab")]) != SheetSetDigest([("C:\\a.SchDoc", "ac")]));
Case("port_cross_ref_readback_table", () =>
    PortCrossRefReadback("add", [("s1", "CLK", "[2A3]"), ("s2", "clk", "[1B2]"), ("s1", "LONE", "")]) == "ok"
    && PortCrossRefReadback("add", [("s1", "CLK", "[2A3]"), ("s2", "CLK", " ")]) == "PORT_CROSS_REF_MISSING"
    && PortCrossRefReadback("add", [("s1", "CLK", ""), ("s1", "CLK", "")]) == "ok"
    && PortCrossRefReadback("remove", [("s1", "CLK", ""), ("s2", "CLK", "")]) == "ok"
    && PortCrossRefReadback("remove", [("s1", "CLK", "[2A3]")]) == "PORT_CROSS_REF_NOT_REMOVED"
    && Code(() => PortCrossRefReadback("toggle", [])) == "INVALID_PORT_CROSS_REF_MODE");

Case("changed_port_count_table", () =>
    ChangedPortCount([("s1", "A", ""), ("s2", "B", "")], [("s2", "B", ""), ("s1", "A", "")]) == 0
    && ChangedPortCount([("s1", "A", ""), ("s2", "B", "")], [("s1", "A", "x[1A]"), ("s2", "B", "")]) == 1
    && ChangedPortCount([("s1", "A", "x[1A]")], [("s1", "A", " x[1A] ")]) == 0
    && ChangedPortCount([("s1", "A", ""), ("s1", "A", "")], [("s1", "A", "")]) == 1);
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
