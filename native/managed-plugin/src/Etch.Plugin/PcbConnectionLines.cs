using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Connection lines (ratsnest) of components a write action moved, turned, flipped or re-footprinted.
/// A component changed through its typed state keeps its nets' connection lines at the old pad positions, and the save
/// writes them. On every later open the first connectivity refresh rebuilds the stale lines and sets the document's
/// modified flag, so a read-only inspection of the saved board fails its guard. Analysing the changed components' nets
/// before the save writes the current lines.</summary>
internal static class PcbConnectionLines
{
    /// <summary>IPCB_Board.AnalyzeNet (what pcb.maintenance.run reanalyze-nets does for every net) for each net on a pad
    /// of a changed component; returns the analysed net names, sorted.</summary>
    internal static string[] ReanalyzeNetsOf(PCB.IPCB_Board board, Func<PCB.IPCB_Component, bool> changed, List<JsonObject>? geometry = null)
    {
        var nets = new SortedDictionary<string, PCB.IPCB_Net>(StringComparer.Ordinal);
        foreach (var primitive in PcbRuleActions.Objects(board))
        {
            if (primitive.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
                continue;
            var owner = PCB.IPCB_PrimitiveHelper.GetState_Component(primitive);
            if (owner is null || !changed(owner))
                continue;
            if (((PCB.IPCB_Pad)primitive).GetState_Net() is { } net && net.GetState_Name() is { Length: > 0 } name)
                nets.TryAdd(name, net);
        }
        AnalyzeKeepingGeometry(board, nets, geometry);
        return nets.Keys.ToArray();
    }

    /// <summary>IPCB_Board.AnalyzeNet for each named net that is on the board (names not found are skipped); returns the
    /// analysed net names, sorted. For writes that move a primitive from one net to another without moving a component.</summary>
    internal static string[] ReanalyzeNetsNamed(PCB.IPCB_Board board, IEnumerable<string> names, List<JsonObject>? geometry = null)
    {
        var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0)
            return [];
        var nets = new SortedDictionary<string, PCB.IPCB_Net>(StringComparer.Ordinal);
        foreach (var primitive in PcbRuleActions.Objects(board))
            if (AltiumCast.Pcb<PCB.IPCB_Net>(primitive, "eNetObject") is { } net && net.GetState_Name() is { Length: > 0 } name && wanted.Contains(name))
                nets.TryAdd(name, net);
        AnalyzeKeepingGeometry(board, nets, geometry);
        return nets.Keys.ToArray();
    }

    /// <summary>Names of the nets that own a connection (ratsnest) object on the board, sorted. IPCB_Board.ConnectivelyValidateNets
    /// materialises a connection object for every unrouted connection and the save writes it; on the next open the first
    /// connectivity refresh replaces the saved objects and sets the modified flag, so the next read-only inspection fails its
    /// guard (live: one unrouted SDA stub; every pcb.connectivity.apply kind left the next open modified). AnalyzeNet on these
    /// nets before the save re-derives them the way a fresh open does, and the file then opens clean.</summary>
    internal static string[] NetsWithConnectionLines(PCB.IPCB_Board board)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var primitive in PcbRuleActions.Objects(board))
            if (primitive.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eConnectionObject") && RoomActions.NetName(primitive) is { Length: > 0 } name)
                names.Add(name);
        return names.ToArray();
    }

    /// <summary>The only way a PcbDoc writer may call IPCB_Board.ConnectivelyValidateNets before its save: validates, then
    /// runs AnalyzeNet on the touched nets plus every net that owns a connection object (NetsWithConnectionLines), so the
    /// saved file holds no connection object that the next open's refresh would replace (which sets the modified flag and
    /// fails the next read-only inspection). Returns the analysed net names, sorted. The read-only refresh in
    /// ConnectivityActions.RefreshConnectivity never saves and is the one other caller.</summary>
    internal static string[] ValidateNetsForSave(PCB.IPCB_Board board, IEnumerable<string> touchedNets, List<JsonObject>? geometry = null)
    {
        board.ConnectivelyValidateNets();
        return ReanalyzeNetsNamed(board, touchedNets.Concat(NetsWithConnectionLines(board)), geometry);
    }

    /// <summary>pcb.maintenance.run reanalyze-nets (REANALYZE1B): every net on the board, through the same geometry guard
    /// as every write, so re-analysing never moves copper as a side effect. Returns the analysed net names, sorted.</summary>
    internal static string[] ReanalyzeAllNets(PCB.IPCB_Board board, List<JsonObject>? geometry = null)
    {
        var nets = new SortedDictionary<string, PCB.IPCB_Net>(StringComparer.Ordinal);
        foreach (var primitive in PcbRuleActions.Objects(board))
            if (AltiumCast.Pcb<PCB.IPCB_Net>(primitive, "eNetObject") is { } net && net.GetState_Name() is { Length: > 0 } name)
                nets.TryAdd(name, net);
        AnalyzeKeepingGeometry(board, nets, geometry);
        return nets.Keys.ToArray();
    }

    /// <summary>Warning codes of a reply from its reanalyze_geometry entries (empty when every primitive was put back).</summary>
    internal static string[] Warnings(IEnumerable<JsonObject> geometry) =>
        geometry.Select(entry => entry["warning"]?.GetValue<string>()).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>ReanalyzeNetsOf for the components with these designators (none: nothing analysed).</summary>
    internal static string[] ReanalyzeNetsOfDesignators(PCB.IPCB_Board board, IEnumerable<string> designators, List<JsonObject>? geometry = null)
    {
        var listed = new HashSet<string>(designators, StringComparer.OrdinalIgnoreCase);
        return listed.Count == 0
            ? []
            : ReanalyzeNetsOf(board, owner => listed.Contains(PCB.IPCB_ComponentHelper.GetState_Name(owner)?.GetState_Text() ?? owner.GetState_SourceDesignator() ?? ""), geometry);
    }

    /// <summary>The one place a write calls IPCB_Board.AnalyzeNet (REANALYZE1). AnalyzeNet rebuilds the connection lines
    /// but also re-fits track/arc joints across the whole net and splits tracks at T-junctions (DRAGPROBE2: LED_G track
    /// ends moved ~142 nm next to R10, +3V3 arc angles changed 21 mm from C1). A write leaves every primitive it does not
    /// own unchanged, so the tracks, arcs and vias of the analysed nets are read before AnalyzeNet and put back exactly
    /// after (AnalyzeNetGeometryCore pairs them): changed ones get their old state, pieces AnalyzeNet added are removed,
    /// tracks/arcs it removed are created again. The connection lines AnalyzeNet built stay. Every restore is logged
    /// into <paramref name="geometry"/> (one object per call) when the caller reports it.</summary>
    private static void AnalyzeKeepingGeometry(PCB.IPCB_Board board, SortedDictionary<string, PCB.IPCB_Net> nets, List<JsonObject>? geometry)
    {
        if (nets.Count == 0)
            return;
        var (_, before) = Copper(board, nets);
        var snapshot = before.Select(entry => entry.Row).ToArray();
        foreach (var net in nets.Values)
            board.AnalyzeNet(net);
        var (afterObjects, after) = Copper(board, nets);
        var plan = AnalyzeNetGeometryCore.Match(snapshot, [.. after.Select(entry => entry.Row)]);
        var unrestored = new JsonArray();
        foreach (var (a, b) in plan.Restore)
            Restore(afterObjects[a], snapshot[b]);
        foreach (var a in plan.Remove)
            board.RemovePCBObject(afterObjects[a]);
        var recreated = 0;
        foreach (var b in plan.Recreate)
        {
            if (Recreate(board, before[b].Primitive, before[b].Net, snapshot[b]))
                recreated++;
            else
            {
                // Vias AnalyzeNet removed are reported by net + location, not created again (ruling REANALYZE1B).
                var lost = AnalyzeNetGeometryCore.Describe(snapshot[b]);
                unrestored.Add(new JsonObject { ["kind"] = lost.Kind, ["net"] = lost.Net, ["layer"] = lost.Layer, ["x"] = lost.X, ["y"] = lost.Y });
            }
        }
        geometry?.Add(new JsonObject
        {
            ["nets"] = new JsonArray(nets.Keys.Select(value => (JsonNode?)value).ToArray()),
            ["copper_checked"] = snapshot.Length,
            ["restored"] = plan.Restore.Length,
            ["removed_added"] = plan.Remove.Length,
            ["recreated"] = recreated,
            ["unrestored"] = unrestored,
            ["warning"] = unrestored.Count > 0 ? AnalyzeNetGeometryCore.UnrestoredWarning : null
        });
    }

    private sealed record CopperEntry(PCB.IPCB_Primitive Primitive, PCB.IPCB_Net Net, AnalyzeNetGeometryCore.Row Row);

    /// <summary>Tracks, arcs and vias on the given nets, in board-iterator order, with their exact state (fresh walk).</summary>
    private static (PCB.IPCB_Primitive[] Objects, CopperEntry[] Rows) Copper(PCB.IPCB_Board board, SortedDictionary<string, PCB.IPCB_Net> nets)
    {
        var rows = new List<CopperEntry>();
        foreach (var primitive in PcbRuleActions.Objects(board))
        {
            if (RoomActions.NetName(primitive) is not { Length: > 0 } name || !nets.TryGetValue(name, out var net))
                continue;
            var id = primitive.Internal_GetState_ObjectID();
            var layer = primitive.Internal_GetState_Layer().ToString();
            (string Kind, double[] State)? row = id == (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject") && primitive is PCB.IPCB_Track t
                    ? ("track", [t.GetState_X1(), t.GetState_Y1(), t.GetState_X2(), t.GetState_Y2(), t.GetState_Width()])
                : id == (int)AltiumEnum.Value<PCB.TObjectId>("eArcObject") && primitive is PCB.IPCB_Arc a
                    ? ("arc", [a.GetState_CenterX(), a.GetState_CenterY(), a.GetState_Radius(), a.GetState_LineWidth(), a.GetState_StartAngle(), a.GetState_EndAngle()])
                : id == (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject") && primitive is PCB.IPCB_Via v
                    ? ("via", [v.GetState_XLocation(), v.GetState_YLocation(), v.GetState_Size(), v.GetState_HoleSize()])
                : null;
            if (row is { } value)
                rows.Add(new(primitive, net, new(value.Kind, value.Kind + "|" + name + "|" + layer, value.State)));
        }
        return ([.. rows.Select(entry => entry.Primitive)], [.. rows]);
    }

    private static void Restore(PCB.IPCB_Primitive primitive, AnalyzeNetGeometryCore.Row row)
    {
        var s = row.State;
        primitive.BeginModify();
        switch (row.Kind)
        {
            case "track":
                var t = (PCB.IPCB_Track)primitive;
                t.SetState_X1((int)s[0]); t.SetState_Y1((int)s[1]); t.SetState_X2((int)s[2]); t.SetState_Y2((int)s[3]); t.SetState_Width((int)s[4]);
                break;
            case "arc":
                var a = (PCB.IPCB_Arc)primitive;
                a.SetState_CenterX((int)s[0]); a.SetState_CenterY((int)s[1]); a.SetState_Radius((int)s[2]); a.SetState_LineWidth((int)s[3]);
                a.SetState_StartAngle(s[4]); a.SetState_EndAngle(s[5]);
                break;
            case "via":
                var v = (PCB.IPCB_Via)primitive;
                v.SetState_XLocation((int)s[0]); v.SetState_YLocation((int)s[1]); v.SetState_Size((int)s[2]); v.SetState_HoleSize((int)s[3]);
                break;
        }
        primitive.EndModify();
        primitive.GraphicallyInvalidate();
    }

    /// <summary>A track or arc AnalyzeNet removed: a new object with the old layer, net and state (vias: not recreated,
    /// reported as unrestored).</summary>
    private static bool Recreate(PCB.IPCB_Board board, PCB.IPCB_Primitive old, PCB.IPCB_Net net, AnalyzeNetGeometryCore.Row row)
    {
        if (!AnalyzeNetGeometryCore.Recreatable(row))
            return false;
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var value = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, row.Kind == "track" ? AltiumEnum.Value<PCB.TObjectId>("eTrackObject") : AltiumEnum.Value<PCB.TObjectId>("eArcObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default"));
        if (value is null)
            return false;
        value.SetState_Layer(old.Internal_GetState_Layer());
        board.AddPCBObject(value);
        Restore(value, row);
        value.SetState_Net(net);
        return true;
    }
}
