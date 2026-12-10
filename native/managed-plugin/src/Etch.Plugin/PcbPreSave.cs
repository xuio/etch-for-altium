using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;

namespace Etch.Plugin;

/// <summary>The one pre-save step of every etch document save (DRC-MARKERS-SAVE, B29). <c>pcb.drc</c> leaves its violation
/// objects in the board's memory on purpose (design.show reads them); a later native save would write them into the PcbDoc,
/// where every view draws them as stale markers. Every <c>DoSafeFileSave</c>/<c>DoSafeChangeFileNameAndSave</c> call site
/// runs <see cref="Clear"/> on the same document right before the save (static check: tests/test_drc_markers_save.py).
/// On a PCB document it removes the violation objects (<see cref="PcbActions.ClearTransientViolations"/>); on any other
/// document kind it does nothing. The worker adds <c>cleared_violation_count</c> to the reply of a job that saved a PCB.</summary>
internal static class PcbPreSave
{
    /// <summary>Violation objects removed before PCB saves in the running job; null: the job saved no PCB document.</summary>
    [ThreadStatic] private static int? cleared;

    /// <summary>Violation objects still on a board after its pre-save clear in the running job (0: all gone).</summary>
    [ThreadStatic] private static int remainingAfterClear;

    /// <summary>One line per PCB save whose board still held violation objects after the clear.</summary>
    [ThreadStatic] private static List<string>? warnings;

    /// <summary>Start of a job (worker dispatch): no PCB save seen yet.</summary>
    internal static void Reset()
    {
        cleared = null;
        remainingAfterClear = 0;
        warnings = null;
    }

    /// <summary>Removes the violation objects of <paramref name="document"/> when it is a PCB document and returns the
    /// number actually removed (count before minus count after; 0 for other kinds, a board that is not loaded or a board
    /// without violations). Call it right before the native save. MARKERS-FIX: the same sequence as
    /// <c>pcb.maintenance.run reset-error-markers</c> (live proven, BENCH1-UNMARK2): <c>IPCB_Board.RemovePCBObject</c> for
    /// every violation, then the native <c>PCB:ResetAllErrorMarkers</c>; RemovePCBObject alone left them on the board the
    /// save writes (MARKERS-LIVE2 A1/A2). The count after is re-read from a fresh board handle; when it is not 0 the
    /// reply carries <c>pre_save_remaining_violation_count</c> and a <c>pre_save_warnings</c> line.</summary>
    internal static int Clear(IServerDocument? document)
    {
        if (document is null || !string.Equals(document.GetKind(), "PCB", StringComparison.OrdinalIgnoreCase))
            return 0;
        cleared ??= 0;
        var path = document.GetFileName();
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var violationKind = AltiumEnum.Value<PCB.TObjectId>("eViolationObject");
        var board = string.IsNullOrEmpty(path) ? null : PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path);
        var before = board is null ? 0 : PcbRuleActions.ObjectsOfKind(board, violationKind).Length;
        if (before == 0)
            return 0;
        var client = DXP.GlobalVars.Client ?? throw new ApiException(503, "CLIENT_UNAVAILABLE", "Altium client is unavailable.");
        PcbActions.ClearTransientViolations(path);
        PcbActions.ResetErrorMarkers(client, path);
        var boardAfter = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path);
        var remaining = boardAfter is null ? 0 : PcbRuleActions.ObjectsOfKind(boardAfter, violationKind).Length;
        var removed = Math.Max(0, before - remaining);
        cleared += removed;
        if (remaining > 0)
        {
            remainingAfterClear += remaining;
            (warnings ??= []).Add($"{System.IO.Path.GetFileName(path)}: {remaining} of {before} violation objects remain after the pre-save clear and are saved with the PcbDoc.");
        }
        return removed;
    }

    /// <summary>The job's reply with <c>cleared_violation_count</c> added when the job saved a PCB document; any other
    /// reply (no PCB save, or a reply that is not a JSON object) is returned unchanged.</summary>
    internal static object Annotate(object result)
    {
        var count = cleared;
        var remaining = remainingAfterClear;
        var lines = warnings ?? [];
        Reset();
        if (count is null)
            return result;
        if (JsonSerializer.SerializeToNode(result, JsonOptions.Default) is not JsonObject reply)
            return result;
        reply["cleared_violation_count"] ??= count.Value;
        if (remaining > 0)
        {
            reply["pre_save_remaining_violation_count"] ??= remaining;
            reply["pre_save_warnings"] ??= new JsonArray(lines.Select(line => (JsonNode?)line).ToArray());
        }
        return reply;
    }
}
