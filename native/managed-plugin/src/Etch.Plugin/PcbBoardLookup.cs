using System.IO;
using System.Text.Json;
using EDP;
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
    internal static ApiException NativeFailed(string action, string step, string path, Exception error, object? context = null, object? recovery = null) =>
        new(500, "ALTIUM_OPERATION_FAILED", $"{action} failed at step '{step}': {error.Message}", new
        {
            action,
            step,
            path,
            exception_type = error.GetType().FullName,
            hresult = Hresult(error.HResult),
            inner_exception_type = error.InnerException?.GetType().FullName,
            inner_hresult = error.InnerException is null ? null : Hresult(error.InnerException.HResult),
            context,
            recovery
        }, error);

    // ---------------------------------------------------------------- QFAULT3: stale-board recovery

    /// <summary>QFAULT3 (QFAULTDIAG1 try c): the stale-board fault is E_UNEXPECTED (0x8000FFFF) at the expression
    /// manager's first call, pcb.query step <c>validate</c> or ScopeFocus step <c>expression_probe</c>. Only
    /// close_project + open_project of the owning project revived the board (close of the free doc, re-open while
    /// open and show_document did not).</summary>
    internal const int StaleBoardHresult = unchecked((int)0x8000FFFF);
    internal const string RecoveryKind = "project_reopen";
    internal static readonly string[] StaleBoardSteps = ["validate", "expression_probe"];

    internal static bool IsStaleBoardFault(string step, Exception error) =>
        Array.IndexOf(StaleBoardSteps, step) >= 0
        && (error.HResult == StaleBoardHresult || error.InnerException?.HResult == StaleBoardHresult);

    /// <summary>A recoverable stale-board fault in flight: carries the original refusal's arguments so the refusal is
    /// rebuilt unchanged (plus the recovery outcome) when the recovery is skipped or fails.</summary>
    internal sealed class StaleBoardFault(string action, string step, string path, Exception error, object? context) : Exception(error.Message, error)
    {
        internal string Action { get; } = action;
        internal string Step { get; } = step;
        internal string Path { get; } = path;
        private readonly Exception _error = error;
        private readonly object? _context = context;
        internal ApiException Refusal(object? recovery) => NativeFailed(Action, Step, Path, _error, _context, recovery);
    }

    /// <summary>The native failure of <paramref name="step"/>: a <see cref="StaleBoardFault"/> when the stale-board
    /// signature matches and this attempt may still recover (never on the retry), else the plain refusal.</summary>
    internal static Exception Fault(string action, string step, string path, Exception error, object? context, bool recoverable) =>
        recoverable && IsStaleBoardFault(step, error)
            ? new StaleBoardFault(action, step, path, error, context)
            : NativeFailed(action, step, path, error, context);

    /// <summary>The successful recovery reported on the reply (recovered=true, recovery="project_reopen").</summary>
    internal sealed record Recovery(string Kind, string Project, string Step, string Hresult);

    /// <summary>Why the recovery did not run (null = it may run): the job document is modified (user edits are never
    /// discarded) or no loaded project owns it (a free document has no project to reopen).</summary>
    internal static string? RecoverySkipReason(bool modified, string? project) =>
        modified ? "document_modified" : string.IsNullOrWhiteSpace(project) ? "no_owning_project" : null;

    /// <summary>QFAULT3: one recovery per job. Unmodified job document only: close the owning project and open it
    /// again through the same native routes as workspace.close_project / workspace.open_project (close refuses
    /// UNSAVED_DOCUMENT_CHANGES itself when any project document is modified). The caller re-acquires the board and
    /// retries the step ONCE. Skipped or failed: the original refusal plus recovery_skipped / recovery_failed.</summary>
    internal static Recovery ProjectReopen(IClient client, StaleBoardFault fault)
    {
        var modified = DocumentModified(client, fault.Path);
        var project = OwningLoadedProject(fault.Path);
        var skip = RecoverySkipReason(modified, project);
        if (skip is not null)
            throw fault.Refusal(new { recovered = false, recovery = (string?)null, recovery_skipped = skip, modified, project });
        AutomationModule.ReportActivity(fault.Action + ".recovery", $"{fault.Action}: stale board at step '{fault.Step}' (0x8000FFFF); closing and reopening the project.");
        var stage = "close_project";
        try
        {
            var parameters = JsonSerializer.SerializeToElement(new { project_path = project }, JsonOptions.Default);
            _ = WorkspaceActions.CloseProject(client, parameters);
            stage = "open_project";
            _ = WorkspaceActions.OpenProject(client, parameters);
        }
        catch (Exception error)
        {
            throw fault.Refusal(new { recovered = false, recovery = RecoveryKind, recovery_failed = RecoveryFailure(stage, error), modified, project });
        }
        return new Recovery(RecoveryKind, project!, fault.Step, Hresult(StaleBoardHresult));
    }

    /// <summary>The retry after a project reopen failed: the ORIGINAL refusal plus recovery_failed (stage retry).</summary>
    internal static ApiException RetryFailed(StaleBoardFault fault, Recovery recovery, Exception retry) =>
        fault.Refusal(new { recovered = false, recovery = recovery.Kind, recovery_failed = RecoveryFailure("retry", retry), project = recovery.Project });

    private static object RecoveryFailure(string stage, Exception error) => error is ApiException api
        ? new { stage, code = api.Code, message = api.Message, details = api.Details }
        : new { stage, code = "ALTIUM_OPERATION_FAILED", message = error.Message, details = (object?)new { exception_type = error.GetType().FullName, hresult = Hresult(error.HResult) } };

    internal static bool DocumentModified(IClient client, string path)
    {
        try { return IClientHelper.GetDocumentByPath(client, path)?.GetModified() ?? false; }
        catch (Exception error) when (error is not ApiException) { return true; } // unknown = treat as modified: never reopen
    }

    /// <summary>The loaded project whose logical documents include <paramref name="path"/>; null for a free document.</summary>
    internal static string? OwningLoadedProject(string path)
    {
        if (DXP.GlobalVars.DXPWorkSpace is not { } raw)
            return null;
        var workspace = (IWorkspace)(object)raw;
        for (var index = 0; index < workspace.DM_ProjectCount(); index++)
        {
            var project = IWorkspaceHelper.DM_Projects(workspace, index);
            if (project is null)
                continue;
            for (var doc = 0; doc < project.DM_LogicalDocumentCount(); doc++)
                if (SamePath(IProjectHelper.DM_LogicalDocuments(project, doc)?.DM_FullPath(), path))
                    return project.DM_ProjectFullPath();
        }
        return null;
    }

    /// <summary>QFAULT3 view report: after the restore, is the focus on the operator's original view? null only when
    /// there was no view to restore (no current view at job start).</summary>
    internal static bool? ViewBack(string? viewBefore, string? viewNow) =>
        viewBefore is null ? null : SamePath(viewNow, viewBefore);

    internal static string? ViewNow(IClient client)
    {
        try { return WorkspaceActions.CurrentViewDocumentPath(client); }
        catch (Exception error) when (error is not ApiException) { return null; }
    }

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
        /// <summary>QFAULT3: the project reopen that revived the board, or null (no recovery needed).</summary>
        internal Recovery? Recovery { get; }
        internal bool Recovered => Recovery is not null;

        private ScopeFocus(IClient client, string path, string? viewBefore, PCB.IPCB_Board board, Recovery? recovery)
        {
            _client = client;
            Path = path;
            _viewBefore = viewBefore;
            Board = board;
            Recovery = recovery;
        }

        /// <summary>QFAULT3: a stale board at expression_probe (0x8000FFFF) on an unmodified document reopens the
        /// owning project and retries ONCE (never more than one recovery per job); see PcbBoardLookup.ProjectReopen.</summary>
        internal static ScopeFocus Begin(IClient client, string path, string action)
        {
            var viewBefore = WorkspaceActions.CurrentViewDocumentPath(client);
            try { return BeginOnce(client, path, action, viewBefore, recoverable: true, recovery: null); }
            catch (StaleBoardFault fault)
            {
                var recovery = ProjectReopen(client, fault);
                try { return BeginOnce(client, path, action, viewBefore, recoverable: false, recovery); }
                catch (Exception retry) { throw RetryFailed(fault, recovery, retry); }
            }
        }

        private static ScopeFocus BeginOnce(IClient client, string path, string action, string? viewBefore, bool recoverable, Recovery? recovery)
        {
            var step = "open";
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
                return new ScopeFocus(client, path, viewBefore, board, recovery);
            }
            catch (Exception error) when (error is not ApiException and not StaleBoardFault)
            {
                Restore(client, viewBefore, path);
                restore = false;
                throw Fault(action, step, path, error, new { view_before = viewBefore, view_now = ViewNow(client), modified = DocumentModified(client, path) }, recoverable);
            }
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

        /// <summary>QFAULT3: true when the focus is back on the operator's view (view_before vs view_now, whatever
        /// RestoreCurrentView returned); null only when there was no view at job start.</summary>
        // QFAULT4B: when SetCurrentView alone leaves the focus on the queried doc (free-doc pcb.query, jobs
        // d4a94a46/c7f68017: view_restored false), show the operator's doc once through the foreground lease (the
        // lifecycle's retained-doc path) and check again.
        internal static bool? Restore(IClient client, string? viewBefore, string path)
        {
            if (viewBefore is null)
                return null;
            if (!SamePath(viewBefore, path))
            {
                try { _ = WorkspaceActions.RestoreCurrentView(client, viewBefore); }
                catch (Exception error) when (error is not ApiException) { }
                if (ViewBack(viewBefore, ViewNow(client)) == false)
                {
                    try
                    {
                        var before = IClientHelper.GetDocumentByPath(client, viewBefore);
                        if (before is not null)
                        {
                            before.SetIsShown(true);
                            ForegroundLease.ShowDocument(client, before);
                            _ = WorkspaceActions.RestoreCurrentView(client, viewBefore);
                        }
                    }
                    catch (Exception error) when (error is not ApiException) { }
                }
            }
            return ViewBack(viewBefore, ViewNow(client));
        }
    }
}
