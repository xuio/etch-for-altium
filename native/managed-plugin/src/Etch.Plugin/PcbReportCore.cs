namespace Etch.Plugin;

/// <summary>One board object as the PCB Reports data sees it: census family (pad, via, track, arc, component, net,
/// connection, ...), net name (null when unconnected; for a net object its own name), drill hole size in nm (0 = no
/// hole), plating, and component side (top | bottom, components only).</summary>
internal sealed record PcbReportItem(string Family, string? Net, long HoleNm = 0, bool Plated = true, string? Side = null);

/// <summary>Pure core of pcb.inspect report=&lt;name&gt;: the typed data behind AD26's PCB Reports menu commands
/// Board Information (PCB:ReportBoardSpecs) and Netlist Status (PCB:ReportNetlistStatus). Output is ordinal-sorted and
/// independent of iteration order. Unrouted connections are the board's connection (ratsnest) objects as they stand;
/// the caller does not refresh connectivity (read-only).</summary>
internal static class PcbReportCore
{
    internal static readonly string[] Names = ["board_information", "netlist_status"];

    internal static bool Known(string? name) => name is not null && Array.IndexOf(Names, name) >= 0;

    /// <summary>True for a via object: census family "via", or "testpoint" (RoomActions.Family names a via with a
    /// fabrication/assembly testpoint flag "testpoint"). AD26's Board Information and Netlist Status count both as vias
    /// (B16-VIAS1: SL1 has 223 + 2 testpoint vias = 225, as pcb.holes.inspect and connectivity report).</summary>
    internal static bool IsVia(string family) => family is "via" or "testpoint";

    internal static Dictionary<string, object?> Build(string report, IReadOnlyList<PcbReportItem> items) => report switch
    {
        "board_information" => BoardInformation(items),
        "netlist_status" => NetlistStatus(items),
        _ => throw new ArgumentException("unknown report " + report, nameof(report))
    };

    private static SortedSet<string> NetNames(IReadOnlyList<PcbReportItem> items)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
            if (item.Net is { Length: > 0 } net)
                names.Add(net);
        return names;
    }

    private static Dictionary<string, object?> BoardInformation(IReadOnlyList<PcbReportItem> items)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in items)
            counts[item.Family] = counts.GetValueOrDefault(item.Family) + 1;
        var components = items.Where(item => item.Family == "component").ToArray();
        var pads = items.Where(item => item.Family == "pad").ToArray();
        var drills = items.Where(item => (item.Family == "pad" || IsVia(item.Family)) && item.HoleNm > 0)
            .GroupBy(item => (item.HoleNm, Plated: IsVia(item.Family) || item.Plated))
            .OrderBy(group => group.Key.HoleNm).ThenByDescending(group => group.Key.Plated)
            .Select(group => new Dictionary<string, object?>
            {
                ["hole_size_nm"] = group.Key.HoleNm,
                ["plated"] = group.Key.Plated,
                ["pads"] = group.Count(item => item.Family == "pad"),
                ["vias"] = group.Count(item => IsVia(item.Family)),
                ["total"] = group.Count()
            }).ToArray();
        return new Dictionary<string, object?>
        {
            ["report"] = "board_information",
            ["primitive_counts"] = counts,
            ["components"] = new Dictionary<string, object?>
            {
                ["total"] = components.Length,
                ["top"] = components.Count(item => item.Side == "top"),
                ["bottom"] = components.Count(item => item.Side == "bottom")
            },
            ["pads"] = new Dictionary<string, object?>
            {
                ["total"] = pads.Length,
                ["surface_mount"] = pads.Count(item => item.HoleNm <= 0),
                ["through_hole"] = pads.Count(item => item.HoleNm > 0)
            },
            ["vias"] = items.Count(item => IsVia(item.Family)),
            ["drill_table"] = drills,
            ["drill_hole_count"] = drills.Sum(row => (int)row["total"]!),
            ["net_count"] = NetNames(items).Count,
            ["unrouted_connection_count"] = counts.GetValueOrDefault("connection")
        };
    }

    private static Dictionary<string, object?> NetlistStatus(IReadOnlyList<PcbReportItem> items)
    {
        var byNet = items.Where(item => item.Net is { Length: > 0 }).ToLookup(item => item.Net!, StringComparer.Ordinal);
        var rows = NetNames(items).Select(name =>
        {
            var own = byNet[name].ToArray();
            var unrouted = own.Count(item => item.Family == "connection");
            return new Dictionary<string, object?>
            {
                ["name"] = name,
                ["node_count"] = own.Count(item => item.Family == "pad"),
                ["vias"] = own.Count(item => IsVia(item.Family)),
                ["tracks"] = own.Count(item => item.Family == "track"),
                ["arcs"] = own.Count(item => item.Family == "arc"),
                ["unrouted_connections"] = unrouted,
                ["fully_routed"] = unrouted == 0
            };
        }).ToArray();
        return new Dictionary<string, object?>
        {
            ["report"] = "netlist_status",
            ["net_count"] = rows.Length,
            ["unrouted_connection_count"] = rows.Sum(row => (int)row["unrouted_connections"]!),
            ["nets_with_unrouted"] = rows.Count(row => !(bool)row["fully_routed"]!),
            ["nets"] = rows
        };
    }
}
