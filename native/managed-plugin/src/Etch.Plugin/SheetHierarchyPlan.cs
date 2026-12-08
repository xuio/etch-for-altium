namespace Etch.Plugin;

internal sealed record EntrySpec(string StableId, string Name, string Side, int IoType, long[] AtNm, string? HarnessType);
internal sealed record InstanceSpec(string StableId, string Mode, string Name, string FileName, long[] AtNm, long[] SizeNm, Dictionary<string, string> Parameters, EntrySpec[] Entries);
internal sealed record EntryReadback(string stable_id, string name, int side, int io_type, long x_nm, long y_nm, string? harness_type);
internal sealed record SheetSymbolReadback(string stable_id, string mode, string name, string file_name, long x_nm, long y_nm, long width_nm, long height_nm, EntryReadback[] entries, Dictionary<string, string> parameters);
internal sealed record PortSpec(string Name, int IoType, long[] AtNm);

// Altium-free rules for hierarchy blocks: the desired-vs-native diff behind schematic.block.plan/apply,
// the sheet symbol derived from a child sheet's ports (schematic.block.from_sheet) and the ports placed
// on a new child sheet (schematic.block.sheet_from_symbol). SchematicDirectivePlanTests runs the same source.
internal static class SheetHierarchyPlan
{
    internal const long Mil = 25_400;
    internal const long EntryPitchNm = 100 * Mil;
    internal const long PortPitchNm = 200 * Mil;
    // Native TPortIO order, shared by ISch_Port and ISch_SheetEntry.
    internal static readonly string[] IoTypeNames = ["unspecified", "output", "input", "bidirectional"];

    internal static bool Near(long expected, long observed) => Math.Abs(expected - observed) <= 10;

    internal static string ExpectedMode(string mode) => mode == "reusable-sheet" ? "reusable-sheet" : "hierarchical-sheet";

    /// <summary>Every field where the native sheet symbol differs from the spec; empty = unchanged.</summary>
    internal static List<object> Differences(InstanceSpec spec, SheetSymbolReadback actual)
    {
        var differences = new List<object>();
        var expectedMode = ExpectedMode(spec.Mode);
        if (!actual.mode.Equals(expectedMode, StringComparison.Ordinal))
            differences.Add(new { field = "mode", expected = expectedMode, observed = actual.mode });
        if (!actual.name.Equals(spec.Name, StringComparison.Ordinal))
            differences.Add(new { field = "name", expected = spec.Name, observed = actual.name });
        if (!actual.file_name.Equals(spec.FileName, StringComparison.OrdinalIgnoreCase))
            differences.Add(new { field = "file_name", expected = spec.FileName, observed = actual.file_name });
        if (!Near(spec.AtNm[0], actual.x_nm) || !Near(spec.AtNm[1], actual.y_nm))
            differences.Add(new { field = "at_nm", expected = spec.AtNm, observed = new[] { actual.x_nm, actual.y_nm } });
        if (!Near(spec.SizeNm[0], actual.width_nm) || !Near(spec.SizeNm[1], actual.height_nm))
            differences.Add(new { field = "size_nm", expected = spec.SizeNm, observed = new[] { actual.width_nm, actual.height_nm } });
        if (spec.Parameters.Count != actual.parameters.Count || spec.Parameters.Any(pair => !actual.parameters.TryGetValue(pair.Key, out var value) || value != pair.Value))
            differences.Add(new { field = "parameters", expected = spec.Parameters, observed = actual.parameters });
        foreach (var entry in spec.Entries)
        {
            var observed = actual.entries.FirstOrDefault(value => value.stable_id.Equals(entry.StableId, StringComparison.OrdinalIgnoreCase));
            if (observed is null)
            {
                differences.Add(new { field = "entry", stable_id = entry.StableId, code = "missing" });
                continue;
            }
            var expectedSide = entry.Side == "right" ? 1 : 0;
            if (observed.name != entry.Name || observed.side != expectedSide || observed.io_type != entry.IoType || !Near(entry.AtNm[0], observed.x_nm) || !Near(entry.AtNm[1], observed.y_nm) || entry.HarnessType is not null && !string.Equals(entry.HarnessType, observed.harness_type, StringComparison.Ordinal))
                differences.Add(new { field = "entry", stable_id = entry.StableId, expected = entry, observed });
        }
        if (actual.entries.Length != spec.Entries.Length)
            differences.Add(new { field = "entry_count", expected = spec.Entries.Length, observed = actual.entries.Length });
        return differences;
    }

    /// <summary>Plan state of one instance: create (absent), unchanged (equal), update (differs, needs allow_update),
    /// conflict (differs without allow_update, or the stable id names a non-sheet-symbol object).</summary>
    internal static string InstanceState(bool exists, bool isSheetSymbol, int differenceCount, bool allowUpdate) =>
        !exists ? "create" : !isSheetSymbol ? "conflict" : differenceCount == 0 ? "unchanged" : allowUpdate ? "update" : "conflict";

    internal static string DeleteState(bool exists, bool isSheetSymbol) => !exists ? "unchanged" : isSheetSymbol ? "delete" : "conflict";

    /// <summary>Sheet symbol for a child sheet's ports: output ports on the right edge, every other I/O type on the
    /// left, one entry per 100 mil from the top, in port-name order; size on the 100 mil grid.</summary>
    internal static InstanceSpec SymbolFromPorts(string stableId, string mode, string name, string fileName, long[] atNm, IEnumerable<(string Name, int IoType)> ports)
    {
        var unique = ports.GroupBy(port => port.Name, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).OrderBy(port => port.Name, StringComparer.Ordinal).ToArray();
        var left = unique.Where(port => port.IoType != 1).ToArray();
        var right = unique.Where(port => port.IoType == 1).ToArray();
        static int Longest((string Name, int IoType)[] side) => side.Length == 0 ? 0 : side.Max(port => port.Name.Length);
        var widthMil = Math.Max(1000, RoundUp100((Longest(left) + Longest(right)) * 70 + 400));
        var heightMil = Math.Max(500, (Math.Max(left.Length, right.Length) + 1) * 100);
        var width = widthMil * Mil;
        var entries = new List<EntrySpec>();
        void Add((string Name, int IoType)[] side, string sideName, long x)
        {
            for (var index = 0; index < side.Length; index++)
                entries.Add(new(stableId + ":entry:" + side[index].Name, side[index].Name, sideName, side[index].IoType, [x, atNm[1] - (index + 1) * EntryPitchNm], null));
        }
        Add(left, "left", atNm[0]);
        Add(right, "right", atNm[0] + width);
        return new(stableId, mode, name, fileName, atNm, [width, heightMil * Mil], new Dictionary<string, string>(StringComparer.Ordinal), [.. entries]);
    }

    /// <summary>Ports for a new child sheet: one per distinct entry name, left-edge entries in a column at 1000 mil,
    /// right-edge entries at 6000 mil, from 7000 mil down every 200 mil (fits the default A4 sheet for 30 per side).</summary>
    internal static PortSpec[] PortsFromEntries(IEnumerable<EntryReadback> entries)
    {
        var unique = entries.GroupBy(entry => entry.name, StringComparer.OrdinalIgnoreCase).Select(group => group.OrderBy(entry => entry.y_nm).Last()).ToArray();
        var ports = new List<PortSpec>();
        foreach (var (side, x) in new[] { (0, 1000 * Mil), (1, 6000 * Mil) })
        {
            var column = unique.Where(entry => (entry.side == 1 ? 1 : 0) == side).OrderByDescending(entry => entry.y_nm).ThenBy(entry => entry.name, StringComparer.Ordinal).ToArray();
            for (var index = 0; index < column.Length; index++)
                ports.Add(new(column[index].name, column[index].io_type, [x, 7000 * Mil - index * PortPitchNm]));
        }
        return [.. ports];
    }

    /// <summary>Child-sheet port diff for a repeat sheet_from_symbol: names and I/O types must match exactly.</summary>
    internal static List<object> PortDifferences(PortSpec[] expected, IEnumerable<(string Name, int IoType)> observed)
    {
        var actual = observed.GroupBy(port => port.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First().IoType, StringComparer.OrdinalIgnoreCase);
        var differences = new List<object>();
        foreach (var port in expected)
            if (!actual.TryGetValue(port.Name, out var io))
                differences.Add(new { port = port.Name, code = "missing" });
            else if (io != port.IoType)
                differences.Add(new { port = port.Name, code = "io_type", expected = port.IoType, observed = io });
        foreach (var name in actual.Keys.Where(name => expected.All(port => !port.Name.Equals(name, StringComparison.OrdinalIgnoreCase))).OrderBy(name => name, StringComparer.Ordinal))
            differences.Add(new { port = name, code = "extra" });
        return differences;
    }

    private static int RoundUp100(int mil) => (mil + 99) / 100 * 100;
}
