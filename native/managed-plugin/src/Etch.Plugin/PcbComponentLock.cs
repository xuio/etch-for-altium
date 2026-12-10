namespace Etch.Plugin;

/// <summary>Writer-side component lock helpers (position lock and primitive lock) for actions that move components.</summary>
internal static class PcbComponentLock
{
    /// <summary>The component's position lock (Altium "Locked" = not Moveable); the primitive lock is a separate field.</summary>
    internal static bool PositionLocked(PCB.IPCB_Component value) => !((PCB.IPCB_Primitive)value).GetState_Moveable();

    /// <summary>Runs <paramref name="move"/> with the position lock and the primitive lock cleared and restores both after.</summary>
    internal static void MoveUnlocked(PCB.IPCB_Component value, Action move)
    {
        var primitive = (PCB.IPCB_Primitive)value;
        var group = (PCB.IPCB_Group)value;
        var positionLocked = !primitive.GetState_Moveable();
        var primitiveLocked = group.GetState_PrimitiveLock();
        if (positionLocked)
            primitive.SetState_Moveable(true);
        if (primitiveLocked)
            group.SetState_PrimitiveLock(false);
        try { move(); }
        finally
        {
            if (primitiveLocked)
                group.SetState_PrimitiveLock(true);
            if (positionLocked)
                primitive.SetState_Moveable(false);
        }
    }
}
