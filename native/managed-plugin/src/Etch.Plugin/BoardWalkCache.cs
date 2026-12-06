using System.IO;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// One whole-board object walk shared by the pure PCB reads of one job (a bulk of reads used to walk the board twice
/// per read). The cache lives only while the running action is one of <see cref="SharedReaders"/>: any other action
/// (a write, or a read that may refresh native state such as connectivity) empties it when it starts, and the job's
/// outermost action empties it when it ends, so nothing is shared across jobs. An entry is used only while its
/// change stamp still matches: the board's file name, the file's size and write time, and the document not
/// modified in memory.
/// </summary>
internal static class BoardWalkCache
{
    /// <summary>Reads that only walk the board and read objects; none of them changes a board.</summary>
    internal static readonly HashSet<string> SharedReaders = new(StringComparer.Ordinal)
    {
        "pcb.components.inspect", "pcb.rooms.inspect", "pcb.planes.inspect", "pcb.board_setup.inspect", "pcb.mcad.inspect"
    };

    private sealed record Entry(PCB.IPCB_Board Board, string Stamp, PCB.IPCB_Primitive[] Objects);

    [ThreadStatic] private static bool _enabled;
    [ThreadStatic] private static List<Entry>? _entries;

    /// <summary>Start of an action (nested actions included); returns the state <see cref="Exit"/> restores.</summary>
    internal static bool Enter(string action)
    {
        var previous = _enabled;
        _enabled = SharedReaders.Contains(action);
        if (!_enabled)
            _entries = null;
        return previous;
    }

    internal static void Exit(bool previous, bool outermost)
    {
        _enabled = previous;
        if (outermost)
            _entries = null;
    }

    /// <summary>Every top-level board object in board-iterator order: from this job's cache when a shared read already
    /// walked the unchanged board, else one walk (span <c>pcb.board_walk</c>).</summary>
    internal static PCB.IPCB_Primitive[] Walk(PCB.IPCB_Board board, string failureCode = "PCB_ITERATOR_UNAVAILABLE")
    {
        if (Get(board) is { } cached)
            return cached;
        using var profWalk = Prof.Span("pcb.board_walk");
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, failureCode, "");
        var values = new List<PCB.IPCB_Primitive>();
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                values.Add(value);
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        var result = values.ToArray();
        Put(board, result);
        return result;
    }

    /// <summary>The walk of <paramref name="board"/> from this job's cache, or null (cache off, no entry, stale stamp).</summary>
    internal static PCB.IPCB_Primitive[]? Get(PCB.IPCB_Board board)
    {
        if (!_enabled || _entries is null)
            return null;
        var entry = _entries.Find(item => ReferenceEquals(item.Board, board));
        if (entry is null)
            return null;
        if (Stamp(board) is not { } stamp || stamp != entry.Stamp)
        {
            _entries.Remove(entry);
            return null;
        }
        Prof.Count("pcb.board_walk_shared");
        return (PCB.IPCB_Primitive[])entry.Objects.Clone();
    }

    internal static void Put(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects)
    {
        if (!_enabled || Stamp(board) is not { } stamp)
            return;
        (_entries ??= []).RemoveAll(item => ReferenceEquals(item.Board, board));
        _entries.Add(new(board, stamp, (PCB.IPCB_Primitive[])objects.Clone()));
    }

    /// <summary>File name, size and write time of the board's file; null (never cached) when the document is modified
    /// in memory, not found, or the file cannot be read.</summary>
    private static string? Stamp(PCB.IPCB_Board board)
    {
        try
        {
            var path = board.GetState_FileName();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return null;
            if (GlobalVars.Client is not { } client || IClientHelper.GetDocumentByPath(client, path) is not { } document || document.GetModified())
                return null;
            var info = new FileInfo(path);
            return path + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}
