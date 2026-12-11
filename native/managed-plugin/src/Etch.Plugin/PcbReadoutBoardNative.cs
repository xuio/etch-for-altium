using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>pcb.readouts.inspect board section (H243 RO-BOARD): the native reads behind ReadoutsBoardCore. Read-only and
/// focus-free (object API on an open board, same route as copper.inspect / connectivity.inspect). Every value is its own
/// native read in its own try/catch; a failure is recorded as <c>&lt;field&gt;_error</c> and becomes null + reason in the
/// core, never a zero. The caller opens the board read-only and refreshes connectivity first (unrouted connections are
/// the board's eConnectionObject ratsnest lines), then passes <see cref="ReadRaw"/> to <see cref="ReadoutsBoardCore.Build"/>.</summary>
internal static class PcbReadoutBoardNative
{
    internal const string ProviderMissing =
        "board does not expose IPCB_ManufacturingInfoProvider (SDK has no factory; census READOUT-CENSUS: factory unknown)";

    /// <summary>Raw native values for ReadoutsBoardCore: {totals, holes, polygons}.</summary>
    internal static JsonObject ReadRaw(PCB.IPCB_Board board) => new()
    {
        ["totals"] = Totals(board),
        ["holes"] = Holes(board),
        ["polygons"] = Polygons(board)
    };

    internal static JsonObject Totals(PCB.IPCB_Board board)
    {
        var raw = new JsonObject();
        Read(raw, "pad_count", () => Count(board, AltiumEnum.Value<PCB.TObjectId>("ePadObject")));
        Read(raw, "via_count", () => Count(board, AltiumEnum.Value<PCB.TObjectId>("eViaObject")));
        Read(raw, "component_count", () => Count(board, AltiumEnum.Value<PCB.TObjectId>("eComponentObject")));
        Read(raw, "net_count", () => Count(board, AltiumEnum.Value<PCB.TObjectId>("eNetObject")));
        Read(raw, "unrouted_connection_count", () => Count(board, AltiumEnum.Value<PCB.TObjectId>("eConnectionObject")));
        return raw;
    }

    /// <summary>Board Information hole figures from Altium's manufacturing info (IPCB_ManufacturingInfo_Holes). The provider
    /// is the board itself when it implements IPCB_ManufacturingInfoProvider (COM QueryInterface); otherwise every hole
    /// field is unavailable with <see cref="ProviderMissing"/>.</summary>
    internal static JsonObject Holes(PCB.IPCB_Board board)
    {
        var raw = new JsonObject();
        PCB.IPCB_ManufacturingInfo_Holes? holes;
        try
        {
            if (board is not PCB.IPCB_ManufacturingInfoProvider provider)
            {
                raw["provider_error"] = ProviderMissing;
                return raw;
            }
            var info = PCB.IPCB_ManufacturingInfoProviderHelper.GetManufacturingInfo(provider);
            holes = info is null ? null : PCB.IPCB_ManufacturingInfoHelper.GetHolesInfo(info);
        }
        catch (Exception error)
        {
            raw["provider_error"] = error.GetType().Name + ": " + error.Message;
            return raw;
        }
        if (holes is null)
        {
            raw["provider_error"] = "GetManufacturingInfo/GetHolesInfo returned null";
            return raw;
        }
        Read(raw, "plated_through_hole_count", () => holes.GetPlatedThroughHoleCount());
        Read(raw, "plated_through_hole_present", () => holes.GetIsPlatedThroughHolePresent());
        Read(raw, "min_plated_through_hole_diameter_coord", () => holes.GetMinPlatedThroughHoleDiameter(), "min_plated_through_hole_diameter");
        Read(raw, "non_plated_through_hole_count", () => holes.GetNonPlatedThroughHoleCount());
        Read(raw, "non_plated_through_hole_present", () => holes.GetIsNonPlatedThroughHolePresent());
        Read(raw, "min_non_plated_through_hole_diameter_coord", () => holes.GetMinNonPlatedThroughHoleDiameter(), "min_non_plated_through_hole_diameter");
        Read(raw, "mechanical_drill_hole_count", () => holes.GetMechanicalDrillHoleCount());
        Read(raw, "mechanical_drill_present", () => holes.GetIsMechanicalDrillPresent());
        Read(raw, "min_mechanical_drill_diameter_coord", () => holes.GetMinMechanicalDrillHoleDiameter(), "min_mechanical_drill_diameter");
        Read(raw, "laser_drill_hole_count", () => holes.GetLaserDrillHoleCount());
        Read(raw, "laser_drill_present", () => holes.GetIsLaserDrillPresent());
        Read(raw, "min_laser_drill_diameter_coord", () => holes.GetMinLaserDrillHoleDiameter(), "min_laser_drill_diameter");
        return raw;
    }

    internal static JsonArray Polygons(PCB.IPCB_Board board)
    {
        var rows = new JsonArray();
        PCB.IPCB_Primitive[] polygons;
        try { polygons = PcbRuleActions.ObjectsOfKind(board, AltiumEnum.Value<PCB.TObjectId>("ePolyObject")); }
        catch (Exception error)
        {
            rows.Add(new JsonObject { ["name"] = null, ["area_error"] = "polygon iteration failed: " + error.GetType().Name + ": " + error.Message });
            return rows;
        }
        foreach (var primitive in polygons)
        {
            var raw = new JsonObject();
            if (AltiumCast.Pcb<PCB.IPCB_Polygon>(primitive, "ePolyObject") is not { } polygon)
            {
                raw["area_error"] = "ePolyObject is not an IPCB_Polygon";
                rows.Add(raw);
                continue;
            }
            Read(raw, "name", () => polygon.GetState_Name());
            Read(raw, "unique_id", () => polygon.GetState_UniqueId());
            Read(raw, "layer", () => RoomActions.LayerName(board, polygon));
            Read(raw, "net", () => PcbPolygonNative.NetName(polygon));
            Read(raw, "area_native", () => polygon.GetState_AreaSize(), "area");
            rows.Add(raw);
        }
        return rows;
    }

    static int Count(PCB.IPCB_Board board, PCB.TObjectId kind) =>
        PcbRuleActions.ObjectsOfKind(board, kind).Length;

    /// <summary>One native read in its own try/catch: the value under <paramref name="field"/>, or
    /// <c>&lt;errorField ?? field&gt;_error</c> with the exception type and message.</summary>
    static void Read<T>(JsonObject raw, string field, Func<T> read, string? errorField = null)
    {
        try { raw[field] = JsonValue.Create(read()); }
        catch (Exception error) { raw[(errorField ?? field) + "_error"] = error.GetType().Name + ": " + error.Message; }
    }
}
