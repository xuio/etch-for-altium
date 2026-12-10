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
    internal static string[] ReanalyzeNetsOf(PCB.IPCB_Board board, Func<PCB.IPCB_Component, bool> changed)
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
        foreach (var net in nets.Values)
            board.AnalyzeNet(net);
        return nets.Keys.ToArray();
    }

    /// <summary>IPCB_Board.AnalyzeNet for each named net that is on the board (names not found are skipped); returns the
    /// analysed net names, sorted. For writes that move a primitive from one net to another without moving a component.</summary>
    internal static string[] ReanalyzeNetsNamed(PCB.IPCB_Board board, IEnumerable<string> names)
    {
        var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0)
            return [];
        var nets = new SortedDictionary<string, PCB.IPCB_Net>(StringComparer.Ordinal);
        foreach (var primitive in PcbRuleActions.Objects(board))
            if (AltiumCast.Pcb<PCB.IPCB_Net>(primitive, "eNetObject") is { } net && net.GetState_Name() is { Length: > 0 } name && wanted.Contains(name))
                nets.TryAdd(name, net);
        foreach (var net in nets.Values)
            board.AnalyzeNet(net);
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
    internal static string[] ValidateNetsForSave(PCB.IPCB_Board board, IEnumerable<string> touchedNets)
    {
        board.ConnectivelyValidateNets();
        return ReanalyzeNetsNamed(board, touchedNets.Concat(NetsWithConnectionLines(board)));
    }

    /// <summary>ReanalyzeNetsOf for the components with these designators (none: nothing analysed).</summary>
    internal static string[] ReanalyzeNetsOfDesignators(PCB.IPCB_Board board, IEnumerable<string> designators)
    {
        var listed = new HashSet<string>(designators, StringComparer.OrdinalIgnoreCase);
        return listed.Count == 0
            ? []
            : ReanalyzeNetsOf(board, owner => listed.Contains(PCB.IPCB_ComponentHelper.GetState_Name(owner)?.GetState_Text() ?? owner.GetState_SourceDesignator() ?? ""));
    }
}
