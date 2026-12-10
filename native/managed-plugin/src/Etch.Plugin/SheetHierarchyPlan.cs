namespace Etch.Plugin;

internal sealed record EntrySpec(string StableId, string Name, string Side, int IoType, long[] AtNm, string? HarnessType);
internal sealed record InstanceSpec(string StableId, string Mode, string Name, string FileName, long[] AtNm, long[] SizeNm, Dictionary<string, string> Parameters, EntrySpec[] Entries);
internal sealed record EntryReadback(string stable_id, string name, int side, int io_type, long x_nm, long y_nm, string? harness_type);
internal sealed record SheetSymbolReadback(string stable_id, string mode, string name, string file_name, long x_nm, long y_nm, long width_nm, long height_nm, EntryReadback[] entries, Dictionary<string, string> parameters);
internal sealed record PortSpec(string Name, int IoType, long[] AtNm);
internal sealed record PortReadback(string Name, int IoType, long X, long Y);
internal sealed record SyncRename(string Entry, string Port, string Keep);
internal sealed record SyncOperation(string op, string name, string? to = null, int? io_type = null, string? side = null, long[]? at_nm = null);
internal sealed record SyncResult(string state, string direction, string? io_from, SyncOperation[] operations, object[] conflicts, string[] unmatched_entries, string[] unmatched_ports, long? new_height_nm);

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

    internal static string ExpectedMode(string mode) => mode switch
    {
        "reusable-sheet" => "reusable-sheet",
        "device-sheet" => "device-sheet",
        _ => "hierarchical-sheet",
    };

    /// <summary>Readback mode of a native sheet symbol: the object kind (eReuseSheetSymbol) and, for an eSheetSymbol,
    /// the SDK symbol type (SCH.ISch_SheetSymbol.Internal_GetState_SymbolType, SCH.TSheetSymbolType).</summary>
    internal static string ReadbackMode(bool reuse, int symbolType, int deviceSheet, int designItem) =>
        reuse ? "reusable-sheet" : symbolType == deviceSheet ? "device-sheet" : symbolType == designItem ? "design-item" : "hierarchical-sheet";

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

    internal static readonly string[] SyncDirections = ["both", "to_sheet", "to_symbol"];

    /// <summary>Synchronize one sheet symbol's entries with its existing child sheet's ports (the Altium "synchronize
    /// sheet entries and ports" job): explicit entry/port renames first, then I/O types of matched names (entry wins
    /// for to_sheet, port wins for to_symbol, both needs io_from), then entries without a port get a port (both,
    /// to_sheet) and ports without an entry get an entry (both, to_symbol). Nothing is ever deleted. New ports go
    /// below the lowest port (left entries at 1000 mil, right entries at 6000 mil); new entries go 100 mil below
    /// the lowest entry of their side (outputs right) and the symbol grows when they pass its bottom edge.</summary>
    internal static SyncResult SyncPlan(SheetSymbolReadback symbol, PortReadback[] ports, string direction, string? ioFrom, SyncRename[] renames)
    {
        if (!SyncDirections.Contains(direction))
            throw new ApiException(400, "INVALID_SYNC_DIRECTION", direction);
        ioFrom ??= direction == "to_sheet" ? "entry" : direction == "to_symbol" ? "port" : null;
        if (ioFrom is not (null or "entry" or "port"))
            throw new ApiException(400, "INVALID_SYNC_IO_FROM", ioFrom);
        var cmp = StringComparer.OrdinalIgnoreCase;
        // Working name sets: renames change them before the match so one plan covers rename + re-sync.
        var entryNames = symbol.entries.GroupBy(entry => entry.name, cmp).ToDictionary(group => group.Key, group => group.First(), cmp);
        var portNames = ports.GroupBy(port => port.Name, cmp).ToDictionary(group => group.Key, group => group.First(), cmp);
        var operations = new List<SyncOperation>();
        var conflicts = new List<object>();
        foreach (var rename in renames)
        {
            if (rename.Keep is not ("entry" or "port"))
                throw new ApiException(400, "INVALID_SYNC_RENAME_KEEP", rename.Keep);
            var hasEntry = entryNames.TryGetValue(rename.Entry, out var entry);
            var hasPort = portNames.TryGetValue(rename.Port, out var port);
            var target = rename.Keep == "entry" ? rename.Entry : rename.Port;
            if (cmp.Equals(rename.Entry, rename.Port) || hasEntry && hasPort && entry!.name == port!.Name)
                continue;
            // Re-plan after an applied rename: the old name is gone and the kept name is matched on both sides.
            if (!(rename.Keep == "entry" ? hasPort : hasEntry) && entryNames.ContainsKey(target) && portNames.ContainsKey(target))
                continue;
            if (!hasEntry || !hasPort)
            {
                conflicts.Add(new { code = "rename_source_missing", entry = rename.Entry, port = rename.Port, entry_found = hasEntry, port_found = hasPort });
                continue;
            }
            if (rename.Keep == "entry")
            {
                if (portNames.ContainsKey(target))
                {
                    conflicts.Add(new { code = "rename_target_exists", side = "port", name = target });
                    continue;
                }
                operations.Add(new("rename_port", port!.Name, to: entry!.name));
                portNames.Remove(port.Name);
                portNames[target] = port with { Name = entry.name };
            }
            else
            {
                if (entryNames.ContainsKey(target))
                {
                    conflicts.Add(new { code = "rename_target_exists", side = "entry", name = target });
                    continue;
                }
                operations.Add(new("rename_entry", entry!.name, to: port!.Name));
                entryNames.Remove(entry.name);
                entryNames[target] = entry with { name = port.Name };
            }
        }
        foreach (var (name, entry) in entryNames.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!portNames.TryGetValue(name, out var port) || port.IoType == entry.io_type)
                continue;
            if (ioFrom == "entry")
                operations.Add(new("set_port_io", port.Name, io_type: entry.io_type));
            else if (ioFrom == "port")
                operations.Add(new("set_entry_io", entry.name, io_type: port.IoType));
            else
                conflicts.Add(new { code = "io_type_mismatch", name, entry_io = entry.io_type, port_io = port.IoType });
        }
        var unmatchedEntries = entryNames.Values.Where(entry => !portNames.ContainsKey(entry.name)).OrderByDescending(entry => entry.y_nm).ThenBy(entry => entry.name, StringComparer.Ordinal).ToArray();
        var unmatchedPorts = portNames.Values.Where(port => !entryNames.ContainsKey(port.Name)).OrderBy(port => port.Name, StringComparer.Ordinal).ToArray();
        long? newHeight = null;
        if (direction != "to_symbol" && unmatchedEntries.Length > 0)
        {
            var y = (ports.Length > 0 ? ports.Min(port => port.Y) : 7200 * Mil) - PortPitchNm;
            foreach (var entry in unmatchedEntries)
            {
                if (y < 200 * Mil)
                {
                    conflicts.Add(new { code = "no_room_for_port", name = entry.name });
                    continue;
                }
                operations.Add(new("add_port", entry.name, io_type: entry.io_type, at_nm: [entry.side == 1 ? 6000 * Mil : 1000 * Mil, y]));
                y -= PortPitchNm;
            }
        }
        if (direction != "to_sheet" && unmatchedPorts.Length > 0)
        {
            var bottom = symbol.y_nm - symbol.height_nm;
            foreach (var side in new[] { 0, 1 })
            {
                var existing = symbol.entries.Where(entry => entry.side == side).Select(entry => entry.y_nm).ToArray();
                var y = existing.Length > 0 ? existing.Min() : symbol.y_nm;
                foreach (var port in unmatchedPorts.Where(port => (port.IoType == 1 ? 1 : 0) == side))
                {
                    y -= EntryPitchNm;
                    operations.Add(new("add_entry", port.Name, io_type: port.IoType, side: side == 1 ? "right" : "left", at_nm: [side == 1 ? symbol.x_nm + symbol.width_nm : symbol.x_nm, y]));
                    if (y - EntryPitchNm < bottom)
                        bottom = y - EntryPitchNm;
                }
            }
            if (bottom < symbol.y_nm - symbol.height_nm)
                newHeight = symbol.y_nm - bottom;
        }
        var state = conflicts.Count > 0 ? "conflict" : operations.Count == 0 && newHeight is null ? "unchanged" : "sync";
        return new(state, direction, ioFrom, [.. operations], [.. conflicts],
            [.. unmatchedEntries.Select(entry => entry.name)], [.. unmatchedPorts.Select(port => port.Name)], newHeight);
    }

    private static int RoundUp100(int mil) => (mil + 99) / 100 * 100;
}
