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
    private static readonly Dictionary<string, (string Category, string Kind)> Kinds = new(StringComparer.Ordinal)
    {
        ["Clearance"] = ("Electrical", "Clearance"),
        ["ShortCircuit"] = ("Electrical", "Short-Circuit"),
        ["UnRoutedNet"] = ("Electrical", "Un-Routed Net"),
        ["UnpouredPolygon"] = ("Electrical", "Modified Polygon"),
        ["Width"] = ("Routing", "Width"),
        ["RoutingTopology"] = ("Routing", "Routing Topology"),
        ["RoutingPriority"] = ("Routing", "Routing Priority"),
        ["RoutingLayers"] = ("Routing", "Routing Layers"),
        ["RoutingCorners"] = ("Routing", "Routing Corners"),
        ["RoutingVias"] = ("Routing", "Routing Via Style"),
        ["FanoutControl"] = ("Routing", "Fanout Control"),
        ["DiffPairsRouting"] = ("Routing", "Differential Pairs Routing"),
        ["SolderMaskExpansion"] = ("Mask", "Solder Mask Expansion"),
        ["PasteMaskExpansion"] = ("Mask", "Paste Mask Expansion"),
        ["PlaneConnect"] = ("Plane", "Power Plane Connect Style"),
        ["PlaneClearance"] = ("Plane", "Power Plane Clearance"),
        ["PolygonConnect"] = ("Plane", "Polygon Connect Style"),
        ["FabricationTestpoint"] = ("Testpoint", "Fabrication Testpoint Style"),
        ["FabricationTestPointUsage"] = ("Testpoint", "Fabrication Testpoint Usage"),
        ["AssemblyTestpoint"] = ("Testpoint", "Assembly Testpoint Style"),
        ["AssemblyTestPointUsage"] = ("Testpoint", "Assembly Testpoint Usage"),
        ["HoleSize"] = ("Manufacturing", "Hole Size"),
        ["LayerPairs"] = ("Manufacturing", "Layer Pairs"),
        ["HoleToHoleClearance"] = ("Manufacturing", "Hole To Hole Clearance"),
        ["MinimumSolderMaskSliver"] = ("Manufacturing", "Minimum Solder Mask Sliver"),
        ["SilkToSolderMaskClearance"] = ("Manufacturing", "Silk To Solder Mask Clearance"),
        ["SilkToSilkClearance"] = ("Manufacturing", "Silk To Silk Clearance"),
        ["NetAntennae"] = ("Manufacturing", "Net Antennae"),
        ["MinimumAnnularRing"] = ("Manufacturing", "Minimum Annular Ring"),
        ["BoardOutlineClearance"] = ("Manufacturing", "Board Outline Clearance"),
        ["MatchedLengths"] = ("High Speed", "Matched Lengths"),
        ["RoomDefinition"] = ("Placement", "Room Definition"),
        ["ComponentClearance"] = ("Placement", "Component Clearance"),
        ["Height"] = ("Placement", "Height"),
        ["SupplyNets"] = ("Signal Integrity", "Supply Nets"),
    };

    internal static Result Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length is < 1 or > 1048576) throw new ApiException(409, "RULES_FILE_FILE_BOUND", path);
        var lines = Encoding.Latin1.GetString(bytes).Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length is < 1 or > 512) throw new ApiException(409, "RULES_FILE_RECORD_BOUND", path);
        var records = new List<(string Set, string Kind, string Name)>();
        var supplements = 0; var ignored = 0; var silkRegion = new List<string>();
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
            if (!Kinds.ContainsKey(kind)) throw new ApiException(409, "RULES_FILE_KIND_UNQUALIFIED", kind);
            var set = fields.TryGetValue("CUSTOMRULESETNAME", out var value) ? value : "Default Rule Set";
            if (string.IsNullOrEmpty(set) || string.IsNullOrEmpty(name) || set.Concat(name).Any(c => c is < ' ' or > '~'))
                throw new ApiException(409, "RULES_FILE_LABEL_ENCODING_UNQUALIFIED", path);
            records.Add((set, kind, name));
        }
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
