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
    internal static string[] ReanalyzeNetsOf(PCB.IPCB_Board board, Func<PCB.IPCB_Component, bool> changed, List<JsonObject> geometry)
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
    internal static string[] ReanalyzeNetsNamed(PCB.IPCB_Board board, IEnumerable<string> names, List<JsonObject> geometry)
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
    /// fails the next read-only inspection). Returns the analysed net names, sorted; the guard's report goes into
    /// <paramref name="geometry"/> (required: the caller's reply carries it).</summary>
    internal static string[] ValidateNetsForSave(PCB.IPCB_Board board, IEnumerable<string> touchedNets, List<JsonObject> geometry)
    {
        board.ConnectivelyValidateNets();
        return ReanalyzeNetsNamed(board, touchedNets.Concat(NetsWithConnectionLines(board)), geometry);
    }

    /// <summary>pcb.maintenance.run reanalyze-nets (REANALYZE1B): every net on the board, through the same geometry guard
    /// as every write, so re-analysing never moves copper as a side effect. Returns the analysed net names, sorted.</summary>
    internal static string[] ReanalyzeAllNets(PCB.IPCB_Board board, List<JsonObject> geometry)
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

    /// <summary>The reply's <c>reanalyze_geometry</c> array (copies of the entries). Every writer that runs the guard puts
    /// this and <see cref="Warnings"/> into its reply (REANALYZE1D H1), so unrestored copper is never silent.</summary>
    internal static JsonArray GeometryJson(IEnumerable<JsonObject> geometry) =>
        new(geometry.Select(value => (JsonNode?)value.DeepClone()).ToArray());

    /// <summary>ReanalyzeNetsOf for the components with these designators (none: nothing analysed).</summary>
    internal static string[] ReanalyzeNetsOfDesignators(PCB.IPCB_Board board, IEnumerable<string> designators, List<JsonObject> geometry)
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
    /// after (AnalyzeNetGeometryCore pairs them, by unique id first): changed ones get their old state, pieces AnalyzeNet
    /// added are removed, tracks/arcs it removed are created again with their old unique id, union and lock. The copper
    /// is then read again and AnalyzeNetGeometryCore.Report compares it with the snapshot: counts are verified results,
    /// and anything not back (vias AnalyzeNet removed, failed re-creations, a setter Altium re-normalised) is listed as
    /// unrestored with REANALYZE_COPPER_NOT_RESTORED. One object per call goes into <paramref name="geometry"/>, which
    /// every caller must pass and put into its reply (REANALYZE1D H1). The connection lines AnalyzeNet built stay.</summary>
    private static void AnalyzeKeepingGeometry(PCB.IPCB_Board board, SortedDictionary<string, PCB.IPCB_Net> nets, List<JsonObject> geometry)
    {
        if (nets.Count == 0)
            return;
        var before = Copper(board, nets);
        var snapshot = before.Select(entry => entry.Row).ToArray();
        foreach (var net in nets.Values)
            board.AnalyzeNet(net);
        var after = Copper(board, nets);
        var plan = AnalyzeNetGeometryCore.Match(snapshot, [.. after.Select(entry => entry.Row)]);
        var notRecreated = new HashSet<int>();
        var entry = new JsonObject { ["nets"] = new JsonArray(nets.Keys.Select(value => (JsonNode?)value).ToArray()), ["copper_checked"] = snapshot.Length };
        try
        {
            foreach (var (a, b) in plan.Restore)
                Restore(after[a].Primitive, snapshot[b]);
            foreach (var a in plan.Remove)
                board.RemovePCBObject(after[a].Primitive);
            foreach (var b in plan.Recreate)
                if (!Recreate(board, before[b]))
                    notRecreated.Add(b);
        }
        catch (Exception error)
        {
            // Review L2: the caller rolls back (nothing half-restored is saved); the partial entry says how far it got.
            entry["error"] = error.Message;
            entry["warning"] = AnalyzeNetGeometryCore.UnrestoredWarning;
            geometry.Add(entry);
            throw;
        }
        // REANALYZE1D M3: verify against a fresh read, never count actions.
        var outcome = AnalyzeNetGeometryCore.Report(snapshot, plan, notRecreated, [.. Copper(board, nets).Select(value => value.Row)]);
        entry["restored"] = outcome.Restored;
        entry["removed_added"] = outcome.RemovedAdded;
        entry["recreated"] = outcome.Recreated;
        entry["unrestored"] = new JsonArray(outcome.Lost.Select(lost => (JsonNode?)new JsonObject { ["kind"] = lost.Kind, ["net"] = lost.Net, ["layer"] = lost.Layer, ["x"] = lost.X, ["y"] = lost.Y, ["reason"] = lost.Reason }).ToArray());
        entry["warning"] = outcome.Warning;
        geometry.Add(entry);
    }

    /// <summary>One copper primitive with what a re-creation needs, read while the object is alive (review M1: a removed
    /// object is never touched again): layer, unique id, union index, lock and keepout.</summary>
    private sealed record CopperEntry(PCB.IPCB_Primitive Primitive, PCB.IPCB_Net Net, int Layer, int Union, bool Moveable, bool Keepout, AnalyzeNetGeometryCore.Row Row);

    /// <summary>Tracks, arcs and vias on the given nets, in board-iterator order, with their exact state (fresh walk).</summary>
    private static CopperEntry[] Copper(PCB.IPCB_Board board, SortedDictionary<string, PCB.IPCB_Net> nets)
    {
        var rows = new List<CopperEntry>();
        foreach (var primitive in PcbRuleActions.Objects(board))
        {
            if (RoomActions.NetName(primitive) is not { Length: > 0 } name || !nets.TryGetValue(name, out var net))
                continue;
            (string Kind, double[] State)? row = AltiumCast.Pcb<PCB.IPCB_Track>(primitive, "eTrackObject") is { } t
                    ? ("track", [t.GetState_X1(), t.GetState_Y1(), t.GetState_X2(), t.GetState_Y2(), t.GetState_Width()])
                : AltiumCast.Pcb<PCB.IPCB_Arc>(primitive, "eArcObject") is { } a
                    ? ("arc", [a.GetState_CenterX(), a.GetState_CenterY(), a.GetState_Radius(), a.GetState_LineWidth(), a.GetState_StartAngle(), a.GetState_EndAngle()])
                : AltiumCast.Pcb<PCB.IPCB_Via>(primitive, "eViaObject") is { } v
                    ? ("via", [v.GetState_XLocation(), v.GetState_YLocation(), v.GetState_Size(), v.GetState_HoleSize()])
                : null;
            if (row is not { } value)
                continue;
            var layer = primitive.Internal_GetState_Layer();
            rows.Add(new(primitive, net, layer, primitive.GetState_UnionIndex(), primitive.GetState_Moveable(), primitive.GetState_IsKeepout(),
                new(value.Kind, value.Kind + "|" + name + "|" + layer, value.State, primitive.GetState_UniqueId())));
        }
        return [.. rows];
    }

    private static void SetState(PCB.IPCB_Primitive primitive, AnalyzeNetGeometryCore.Row row)
    {
        var s = row.State;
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
    }

    private static void Restore(PCB.IPCB_Primitive primitive, AnalyzeNetGeometryCore.Row row)
    {
        primitive.BeginModify();
        try
        {
            SetState(primitive, row);
        }
        finally
        {
            primitive.EndModify();
        }
        primitive.GraphicallyInvalidate();
    }

    /// <summary>A track or arc AnalyzeNet removed: a new object built like RoomActions.CreateGeometry (review M4: unique id,
    /// layer, geometry and net set before AddPCBObject, union after), all from the snapshot (M1, M2). Vias: not created
    /// again (false; reported as unrestored).</summary>
    private static bool Recreate(PCB.IPCB_Board board, CopperEntry old)
    {
        if (!AnalyzeNetGeometryCore.Recreatable(old.Row))
            return false;
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var value = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, old.Row.Kind == "track" ? AltiumEnum.Value<PCB.TObjectId>("eTrackObject") : AltiumEnum.Value<PCB.TObjectId>("eArcObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default"));
        if (value is null)
            return false;
        if (old.Row.Id is { Length: > 0 } id)
            value.SetState_UniqueID(id);
        value.SetState_Layer(old.Layer);
        SetState(value, old.Row);
        value.SetState_Net(old.Net);
        value.SetState_Moveable(old.Moveable);
        value.SetState_IsKeepout(old.Keepout);
        board.AddPCBObject(value);
        value.SetState_UnionIndex(old.Union);
        return true;
    }
}
