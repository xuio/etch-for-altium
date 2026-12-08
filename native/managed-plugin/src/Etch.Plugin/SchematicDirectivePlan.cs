namespace Etch.Plugin;

// Altium-free rules for schematic directives and annotation graphics (No ERC, differential pair,
// parameter set, blanket, compile mask, note, text frame, image). SchematicActions calls these;
// SchematicDirectivePlanTests runs the same source as a table.
internal static class SchematicDirectivePlan
{
    internal const string DifferentialPairParameter = "DifferentialPair";

    // Re-plan state of one operation against the current sheet: an apply that converged leaves
    // every operation "noop", so a second plan is empty.
    internal static string OperationState(string action, bool exists, bool matches) => action switch
    {
        "create" => !exists ? "pending" : matches ? "noop" : "conflict",
        "update" => !exists ? "missing" : matches ? "noop" : "pending",
        "delete" => exists ? "pending" : "noop",
        _ => throw new ApiException(400, "INVALID_OPERATION", action)
    };

    internal static bool Converged(IEnumerable<string> states) => states.All(state => state == "noop");

    // ISch_TextFrame.Alignment (THorizontalAlign) names.
    internal static string AlignmentEnumName(string alignment) => alignment switch
    {
        "center" => "eHorizontalCentreAlign",
        "left" => "eLeftAlign",
        "right" => "eRightAlign",
        _ => throw new ApiException(400, "INVALID_TEXT_ALIGNMENT", alignment, new { allowed = new[] { "left", "center", "right" } })
    };

    internal static string AlignmentName(string enumName) => enumName switch
    {
        "eHorizontalCentreAlign" => "center",
        "eLeftAlign" => "left",
        "eRightAlign" => "right",
        _ => "unknown"
    };

    // A differential pair directive is a parameter set that carries DifferentialPair=True
    // (what Place > Directives > Differential Pair drops). Callers may add rule parameters.
    internal static SortedDictionary<string, string> DifferentialPairParameters(IReadOnlyDictionary<string, string> parameters)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in parameters)
        {
            if (string.Equals(pair.Key, DifferentialPairParameter, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(pair.Value, "True", StringComparison.OrdinalIgnoreCase))
                    throw new ApiException(400, "DIFFERENTIAL_PAIR_PARAMETER_FIXED", "A differential pair directive always carries DifferentialPair=True.");
                continue;
            }
            result[pair.Key] = pair.Value;
        }
        result[DifferentialPairParameter] = "True";
        return result;
    }

    // No ERC: suppress everything, or a named subset of the native suppressable error kinds.
    internal static void ValidateNoErc(bool suppressAll, string? errorKinds, string? connectionPairs)
    {
        var hasSubset = !string.IsNullOrEmpty(errorKinds) || !string.IsNullOrEmpty(connectionPairs);
        if (suppressAll && hasSubset)
            throw new ApiException(400, "NO_ERC_SUPPRESSION_CONFLICT", "suppress_all=true takes no error_kinds or connection_pairs; set suppress_all=false to suppress a subset.");
        if (!suppressAll && !hasSubset)
            throw new ApiException(400, "NO_ERC_SUPPRESSION_REQUIRED", "suppress_all=false needs error_kinds or connection_pairs.");
    }

    internal static readonly string[] NoErcSymbols = ["cross-thin", "cross-small", "cross-thick", "checkbox", "triangle"];

    internal static string NoErcSymbolEnumName(string symbol) => symbol switch
    {
        "cross-thin" => "eNoERCSymbolCrossThin",
        "cross-small" => "eNoERCSymbolCrossSmall",
        "cross-thick" => "eNoERCSymbolCrossThick",
        "checkbox" => "eNoERCSymbolCheckBox",
        "triangle" => "eNoERCSymbolTriangle",
        _ => throw new ApiException(400, "INVALID_NO_ERC_SYMBOL", symbol, new { allowed = NoErcSymbols })
    };

    internal static string NoErcSymbolName(string enumName) =>
        NoErcSymbols.FirstOrDefault(name => NoErcSymbolEnumName(name) == enumName) ?? "unknown";

    internal static int QuarterTurns(int rotation) => rotation is 0 or 90 or 180 or 270
        ? rotation / 90
        : throw new ApiException(400, "INVALID_ROTATION", rotation.ToString(System.Globalization.CultureInfo.InvariantCulture), new { allowed = new[] { 0, 90, 180, 270 } });
}
