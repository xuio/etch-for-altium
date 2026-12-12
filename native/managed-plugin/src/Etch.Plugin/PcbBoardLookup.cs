using System.IO;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// QFAULT2: shared fresh PCB board lookup and native-failure diagnostics. QFAULT1 showed that a pcb.query of a
/// PcbDoc held by no open project (opened hidden as a free document) left every later expression evaluation of a
/// document loaded before it failing with a bare "Catastrophic failure" (E_UNEXPECTED) and no step. The board is
/// therefore resolved per call from the target path (never a handle kept across a document open), checked
/// against the target path, and every native failure names the step that raised and its HRESULT.
/// </summary>
internal static class PcbBoardLookup
{
    /// <summary>The board of <paramref name="path"/>, resolved now. A native fault is ALTIUM_OPERATION_FAILED with
    /// step <c>board_lookup</c>; a board whose file is not <paramref name="path"/> is PCB_BOARD_PATH_MISMATCH.</summary>
    internal static PCB.IPCB_Board Resolve(string path, string action)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        PCB.IPCB_Board? board;
        string? fileName;
        try
        {
            board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path);
            fileName = board?.GetState_FileName();
        }
        catch (Exception error) when (error is not ApiException) { throw NativeFailed(action, "board_lookup", path, error); }
        if (board is null)
            throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        if (!SamePath(fileName, path))
            throw new ApiException(409, "PCB_BOARD_PATH_MISMATCH", $"{action}: the PCB server returned the board of another document.", new { action, path, board_file_name = fileName });
        return board;
    }

    /// <summary>Full-path, case-insensitive match (Windows); empty never matches.</summary>
    internal static bool SamePath(string? left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        try { return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>A native (non-ApiException) failure with the step that raised it, the exception type and the HRESULT
    /// (and the inner exception's). Code stays ALTIUM_OPERATION_FAILED, as before, so callers keep matching it.</summary>
    internal static ApiException NativeFailed(string action, string step, string path, Exception error, object? context = null) =>
        new(500, "ALTIUM_OPERATION_FAILED", $"{action} failed at step '{step}': {error.Message}", new
        {
            action,
            step,
            path,
            exception_type = error.GetType().FullName,
            hresult = Hresult(error.HResult),
            inner_exception_type = error.InnerException?.GetType().FullName,
            inner_hresult = error.InnerException is null ? null : Hresult(error.InnerException.HResult),
            context
        }, error);

    internal static string Hresult(int value) => $"0x{value:X8}";

    /// <summary>QFAULT2B (ruling 12:36, Flag 4): the rule-scope check (PcbRuleActions.PrepareScopes, AD26
    /// IsExpressionValid) runs on the same expression manager pcb.query broke on. Before the first write of
    /// pcb.rules.apply, design.pcb.apply and pcb.mcad.apply: show the target (operator tabs kept), require its view to
    /// be current, resolve the board fresh by path and probe the expression manager. A stale handle refuses here with
    /// a named step (ALTIUM_OPERATION_FAILED / DOCUMENT_FOCUS_MISMATCH / PCB_BOARD_PATH_MISMATCH), never mid-write.
    /// Dispose hands the focus back to the operator's view (no open/show/hide).</summary>
    internal sealed class ScopeFocus : IDisposable
    {
        private readonly IClient _client;
        private readonly string? _viewBefore;
        internal PCB.IPCB_Board Board { get; }
        internal string Path { get; }
        internal bool? ViewRestored { get; private set; }

        private ScopeFocus(IClient client, string path, string? viewBefore, PCB.IPCB_Board board)
        {
            _client = client;
            Path = path;
            _viewBefore = viewBefore;
            Board = board;
        }

        internal static ScopeFocus Begin(IClient client, string path, string action)
        {
            var step = "open";
            var viewBefore = WorkspaceActions.CurrentViewDocumentPath(client);
            var restore = true;
            try
            {
                WorkspaceActions.OpenShownDocument(client, "PCB", path, hideOthers: false);
                step = "focus";
                WorkspaceActions.RequireCurrentView(client, path);
                step = "board_lookup";
                var board = Resolve(path, action);
                step = "expression_manager";
                var manager = ((RT_PCB.IPCB_BoardEx)(object)board).GetExpressionManager()
                    ?? throw new ApiException(422, "PCB_EXPRESSION_MANAGER_UNAVAILABLE", path);
                step = "expression_probe";
                if (!manager.IsExpressionValid("All", (RT_PCB.IPCB_Board)(object)board, out _, out _, out var message))
                    throw new ApiException(422, "PCB_EXPRESSION_MANAGER_UNAVAILABLE", $"{action}: the expression manager rejects 'All': {message}", new { action, path, step });
                restore = false;
                return new ScopeFocus(client, path, viewBefore, board);
            }
            catch (Exception error) when (error is not ApiException) { throw NativeFailed(action, step, path, error, new { view_before = viewBefore }); }
            finally
            {
                if (restore)
                    Restore(client, viewBefore, path);
            }
        }

        public void Dispose()
        {
            if (ViewRestored is null)
                ViewRestored = Restore(_client, _viewBefore, Path);
        }

        private static bool? Restore(IClient client, string? viewBefore, string path)
        {
            if (viewBefore is null || SamePath(viewBefore, path))
                return null;
            try { return WorkspaceActions.RestoreCurrentView(client, viewBefore); }
            catch (Exception error) when (error is not ApiException) { return false; }
        }
    }
}
