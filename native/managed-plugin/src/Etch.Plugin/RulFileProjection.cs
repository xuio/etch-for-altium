using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Etch.Plugin;

/// <summary>Read-only projection of an Altium-authored .RUL file onto the rows Altium's Select Design
/// Rules dialog shows for it (rule set, category, kind and rule labels; <see cref="Result.Names"/>)
/// plus its primary rule names. Bounded to the ASCII records and kinds whose selector rows were
/// captured live; anything else fails closed. Altium remains the only .RUL writer: this never
/// edits, normalizes or serializes rule files.</summary>
internal static class RulFileProjection
{
    internal sealed record Result(string InputSha256, string[] Names, string[] RuleNames, int PrimaryRecords, int SupplementRecords, int IgnoredKind59Records)
    {
        internal int Count => Names.Length;
        internal string NamesSha256 => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", Names)))).ToLowerInvariant();
    }
    /// <summary>The one kind table (B19): .RUL RULEKIND -> the AD26 rule kind the board pull reports and the selector
    /// rows (category, kind label). Every kind of PcbRuleActions.Kinds and DesignPlanCore's rule kinds is in it
    /// (tests/test_rules_roundtrip.py).</summary>
    private static readonly Dictionary<string, (string Native, (string Category, string Kind) Row)> Table = new(StringComparer.Ordinal)
    {
        ["Clearance"] = ("eRule_Clearance", ("Electrical", "Clearance")),
        ["ShortCircuit"] = ("eRule_ShortCircuit", ("Electrical", "Short-Circuit")),
        ["UnRoutedNet"] = ("eRule_BrokenNets", ("Electrical", "Un-Routed Net")),
        ["UnpouredPolygon"] = ("eRule_UnpouredPolygon", ("Electrical", "Modified Polygon")),
        ["Width"] = ("eRule_MaxMinWidth", ("Routing", "Width")),
        ["RoutingTopology"] = ("eRule_RoutingTopology", ("Routing", "Routing Topology")),
        ["RoutingPriority"] = ("eRule_RoutingPriority", ("Routing", "Routing Priority")),
        ["RoutingLayers"] = ("eRule_RoutingLayers", ("Routing", "Routing Layers")),
        ["RoutingCorners"] = ("eRule_RoutingCorners", ("Routing", "Routing Corners")),
        ["RoutingVias"] = ("eRule_RoutingViaStyle", ("Routing", "Routing Via Style")),
        ["FanoutControl"] = ("eRule_FanoutControl", ("Routing", "Fanout Control")),
        ["DiffPairsRouting"] = ("eRule_DifferentialPairsRouting", ("Routing", "Differential Pairs Routing")),
        ["SolderMaskExpansion"] = ("eRule_SolderMaskExpansion", ("Mask", "Solder Mask Expansion")),
        ["PasteMaskExpansion"] = ("eRule_PasteMaskExpansion", ("Mask", "Paste Mask Expansion")),
        ["PlaneConnect"] = ("eRule_PowerPlaneConnectStyle", ("Plane", "Power Plane Connect Style")),
        ["PlaneClearance"] = ("eRule_PowerPlaneClearance", ("Plane", "Power Plane Clearance")),
        ["PolygonConnect"] = ("eRule_PolygonConnectStyle", ("Plane", "Polygon Connect Style")),
        ["FabricationTestpoint"] = ("eRule_TestPointStyle", ("Testpoint", "Fabrication Testpoint Style")),
        ["FabricationTestPointUsage"] = ("eRule_TestPointUsage", ("Testpoint", "Fabrication Testpoint Usage")),
        ["AssemblyTestpoint"] = ("eRule_AssyTestPointStyle", ("Testpoint", "Assembly Testpoint Style")),
        ["AssemblyTestPointUsage"] = ("eRule_AssyTestPointUsage", ("Testpoint", "Assembly Testpoint Usage")),
        ["HoleSize"] = ("eRule_MaxMinHoleSize", ("Manufacturing", "Hole Size")),
        ["LayerPairs"] = ("eRule_LayerPairs", ("Manufacturing", "Layer Pairs")),
        ["HoleToHoleClearance"] = ("eRule_HoleToHoleClearance", ("Manufacturing", "Hole To Hole Clearance")),
        ["MinimumSolderMaskSliver"] = ("eRule_MinimumSolderMaskSliver", ("Manufacturing", "Minimum Solder Mask Sliver")),
        ["SilkToSolderMaskClearance"] = ("eRule_SilkToSolderMaskClearance", ("Manufacturing", "Silk To Solder Mask Clearance")),
        ["SilkToSilkClearance"] = ("eRule_SilkToSilkClearance", ("Manufacturing", "Silk To Silk Clearance")),
        ["NetAntennae"] = ("eRule_NetAntennae", ("Manufacturing", "Net Antennae")),
        ["MinimumAnnularRing"] = ("eRule_MinimumAnnularRing", ("Manufacturing", "Minimum Annular Ring")),
        ["BoardOutlineClearance"] = ("eRule_BoardOutlineClearance", ("Manufacturing", "Board Outline Clearance")),
        ["MatchedLengths"] = ("eRule_MatchedLengths", ("High Speed", "Matched Lengths")),
        ["RoomDefinition"] = ("eRule_ConfinementConstraint", ("Placement", "Room Definition")),
        ["ComponentClearance"] = ("eRule_ComponentClearance", ("Placement", "Component Clearance")),
        ["Height"] = ("eRule_MaxMinHeight", ("Placement", "Height")),
        ["SupplyNets"] = ("eRule_SupplyNets", ("Signal Integrity", "Supply Nets")),
        // B19 (RULES-RT): the rest of the kinds the board pull knows (PcbRuleActions.Kinds, DesignPlanCore). Only
        // ViasUnderSMD's file kind is seen live (Bench1 export); the other file kinds and the selector labels below are
        // not captured yet: a wrong file kind still fails as RULES_FILE_KIND_UNQUALIFIED naming the kind, a wrong label
        // makes pcb.rules.import refuse RULES_SELECTOR_ROWS_UNEXPECTED (both fail closed; export checks rule names only).
        ["ViasUnderSMD"] = ("eRule_ViasUnderSMD", ("High Speed", "Vias Under SMD")),
        ["ParallelSegment"] = ("eRule_ParallelSegment", ("High Speed", "Parallel Segment")),
        ["Length"] = ("eRule_MaxMinLength", ("High Speed", "Length")),
        ["DaisyChainStubLength"] = ("eRule_DaisyChainStubLength", ("High Speed", "Daisy Chain Stub Length")),
        ["BackDrilling"] = ("eRule_BackDrilling", ("High Speed", "Max Via Stub Length (Back Drilling)")),
        ["MaxMinImpedance"] = ("eRule_MaxMinImpedance", ("Signal Integrity", "Impedance")),
        ["SMDToCorner"] = ("eRule_SMDToCorner", ("SMT", "SMD To Corner")),
        ["SMDToPlane"] = ("eRule_SMDToPlane", ("SMT", "SMD To Plane")),
        // RULESKINDSMD1: SMD Entry (CALIB19: the S export refused it). File kind SMDEntry seen live (job ec8a688a);
        // native kind eRule_SMDPADEntry and the label "SMD Entry" from the AD26 interop/Advpcb strings, selector row not captured.
        ["SMDEntry"] = ("eRule_SMDPADEntry", ("SMT", "SMD Entry")),
        ["AcuteAngle"] = ("eRule_AcuteAngle", ("Manufacturing", "Acute Angle")),
    };
    private static readonly Dictionary<string, (string Category, string Kind)> Kinds = Table.ToDictionary(pair => pair.Key, pair => pair.Value.Row, StringComparer.Ordinal);

    internal static Result Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length is < 1 or > 1048576) throw new ApiException(409, "RULES_FILE_FILE_BOUND", path);
        var lines = Encoding.Latin1.GetString(bytes).Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length is < 1 or > 512) throw new ApiException(409, "RULES_FILE_RECORD_BOUND", path);
        var records = new List<(string Set, string Kind, string Name)>();
        var supplements = 0; var ignored = 0; var silkRegion = new List<string>(); var unknown = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            // AD26's native record terminator is byte B6. No generic text normalization.
            var fields = line.TrimEnd('\u00b6').Split('|', StringSplitOptions.RemoveEmptyEntries)
                .Select(token => token.Split('=', 2)).Where(pair => pair.Length == 2)
                .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
            if (!fields.TryGetValue("RULEKIND", out var kind) || !fields.TryGetValue("NAME", out var name))
                throw new ApiException(409, "RULES_FILE_RECORD_UNQUALIFIED", path);
            if (fields.TryGetValue("SOURCERULEID", out var source) && !string.IsNullOrWhiteSpace(source)) { supplements++; continue; }
            // Existing complete Cancel captures prove this kind is not shown by this selector.
            if (kind == "SilkToBoardRegionClearance") { ignored++; silkRegion.Add(name); continue; }
            if (!Kinds.ContainsKey(kind)) { unknown.Add(kind); continue; }
            var set = fields.TryGetValue("CUSTOMRULESETNAME", out var value) ? value : "Default Rule Set";
            if (string.IsNullOrEmpty(set) || string.IsNullOrEmpty(name) || set.Concat(name).Any(c => c is < ' ' or > '~'))
                throw new ApiException(409, "RULES_FILE_LABEL_ENCODING_UNQUALIFIED", path);
            records.Add((set, kind, name));
        }
        if (unknown.Count > 0)
            throw new ApiException(409, "RULES_FILE_KIND_UNQUALIFIED", "Rule kinds not in the kind table: " + string.Join(", ", unknown), new { kinds = unknown.ToArray() });
        if (records.Count == 0) throw new ApiException(409, "RULES_FILE_EMPTY", path);
        var names = new List<string> { "All Rules" };
        foreach (var set in records.GroupBy(record => record.Set, StringComparer.Ordinal))
        {
            names.Add(set.Key);
            foreach (var category in set.GroupBy(record => Kinds[record.Kind].Category, StringComparer.Ordinal))
            {
                names.Add(category.Key);
                names.AddRange(category.Select(record => Kinds[record.Kind].Kind).Distinct(StringComparer.Ordinal));
                names.AddRange(category.Select(record => record.Name));
            }
        }
        return new(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), names.Order(StringComparer.Ordinal).ToArray(),
            records.Select(record => record.Name).Concat(silkRegion).Order(StringComparer.Ordinal).ToArray(), records.Count, supplements, ignored);
    }
}
