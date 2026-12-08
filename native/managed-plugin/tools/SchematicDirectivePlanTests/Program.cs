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
