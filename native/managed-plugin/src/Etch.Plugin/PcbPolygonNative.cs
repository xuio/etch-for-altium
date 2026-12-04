namespace Etch.Plugin;

internal static class PcbPolygonNative
{
    internal static string NetName(PCB.IPCB_Polygon polygon)
    {
        var active = RoomActions.NetName(polygon);
        if (!string.IsNullOrWhiteSpace(active))
            return active;
        var native = Native(polygon, "PCBInterfaces.IPCB_Polygon2.GetState_RestoreNetName");
        return native.GetState_RestoreNetName() ?? "";
    }

    internal static bool IsShelved(PCB.IPCB_Polygon polygon)
    {
        var native = Native(polygon, "PCBInterfaces.IPCB_Polygon2.GetState_Shelved");
        return native.GetState_Shelved();
    }

    internal static void SetShelved(PCB.IPCB_Polygon polygon, bool shelved)
    {
        if (IsShelved(polygon) == shelved)
            return;
        var native = Native(polygon, "PCBInterfaces.IPCB_Polygon2.Shelve/UnShelve");
        try
        {
            if (shelved)
                native.Shelve();
            else
                native.UnShelve();
        }
        catch (Exception error) { throw new ApiException(422, "POLYGON_NATIVE_SHELVING_OPERATION_FAILED", error.Message, new { requested = shelved, exception = error.GetType().FullName }); }
        if (IsShelved(polygon) != shelved)
            throw new ApiException(422, "POLYGON_NATIVE_SHELVING_READBACK_MISMATCH", polygon.GetState_Name() ?? "", new
            {
                requested = shelved
            });
    }

    private static PCBInterfaces.IPCB_Polygon2 Native(PCB.IPCB_Polygon polygon, string authority)
    {
        return polygon as PCBInterfaces.IPCB_Polygon2
            ?? throw new ApiException(422, "POLYGON_NATIVE_STATE_UNAVAILABLE", polygon.GetState_Name() ?? "", new
            {
                runtime_type = polygon.GetType().FullName,
                authority
            });
    }
}
