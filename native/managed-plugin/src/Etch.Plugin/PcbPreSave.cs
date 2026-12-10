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

    /// <summary>Start of a job (worker dispatch): no PCB save seen yet.</summary>
    internal static void Reset() => cleared = null;

    /// <summary>Removes the violation objects of <paramref name="document"/> when it is a PCB document and returns their
    /// number (0 for other kinds or a board that is not loaded). Call it right before the native save.</summary>
    internal static int Clear(IServerDocument? document)
    {
        if (document is null || !string.Equals(document.GetKind(), "PCB", StringComparison.OrdinalIgnoreCase))
            return 0;
        var path = document.GetFileName();
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var count = string.IsNullOrEmpty(path) || PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) is null
            ? 0
            : PcbActions.ClearTransientViolations(path);
        cleared = (cleared ?? 0) + count;
        return count;
    }

    /// <summary>The job's reply with <c>cleared_violation_count</c> added when the job saved a PCB document; any other
    /// reply (no PCB save, or a reply that is not a JSON object) is returned unchanged.</summary>
    internal static object Annotate(object result)
    {
        var count = cleared;
        cleared = null;
        if (count is null)
            return result;
        if (JsonSerializer.SerializeToNode(result, JsonOptions.Default) is not JsonObject reply)
            return result;
        reply["cleared_violation_count"] ??= count.Value;
        return reply;
    }
}
