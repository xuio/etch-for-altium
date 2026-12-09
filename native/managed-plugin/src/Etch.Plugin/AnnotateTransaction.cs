using System.IO;
using System.Text.Json;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Shared transaction steps of schematic.annotate.apply and pcb.reannotate.apply: the candidate-target gate,
/// backups, the test fault hook, rollback (discard the in-memory edit without a save prompt, restore the backup
/// byte-exactly, reopen the documents the operator had open) and closing job-opened documents with close failures
/// reported as warnings.</summary>
internal static class AnnotateTransaction
{
    internal static ApiException Refused(AnnotateRefusal refusal) => new(refusal.Status, refusal.Code, refusal.Message, refusal.Details);

    /// <summary>Runs a core decision and maps its refusal to the API error unchanged.</summary>
    internal static void Core(Action decision)
    {
        try { decision(); }
        catch (AnnotateRefusal refusal) { throw Refused(refusal); }
    }

    internal static T Core<T>(Func<T> decision)
    {
        try { return decision(); }
        catch (AnnotateRefusal refusal) { throw Refused(refusal); }
    }

    /// <summary>Same rule as design.annotation_swap.apply (AnnotateApply.RequireCandidateTargets), with the server's
    /// candidate-target test and the composite flag.</summary>
    internal static void RequireCandidateTargets(IEnumerable<string> files, [ErrorStatus(403)] string code) =>
        Core(() => AnnotateApply.RequireCandidateTargets(files, ServerConfig.IsCandidateOrDaily, ApprovalAttributionActions.InComposite, code));

    /// <summary>The scope documents already open before the job; one with unsaved changes is refused.</summary>
    internal static HashSet<string> OpenBefore(IClient client, IEnumerable<string> files, string message) =>
        Core(() => AnnotateApply.OpenBefore(files.Select(file => IClientHelper.GetDocumentByPath(client, file) is { } document ? (file, true, document.GetModified()) : (file, false, false)), message));

    /// <summary>Runs the apply on the opened documents and closes the job-opened ones afterwards, on success and on
    /// error; close failures are warnings on the result or on the error's details.</summary>
    internal static object Run(IClient client, IReadOnlyList<string> files, ISet<string> openBefore, Func<AnnotateApply.Warnings, object> apply)
    {
        var warnings = new AnnotateApply.Warnings();
        object result;
        try
        {
            foreach (var file in files)
                _ = Open(client, file);
            result = apply(warnings);
        }
        catch (ApiException error)
        {
            CloseJobOpened(client, files, openBefore, warnings);
            throw warnings.Count == 0 ? error : new ApiException(error.HttpStatus, error.Code, error.Message, warnings.AttachTo(error.Details), error.InnerException);
        }
        catch
        {
            CloseJobOpened(client, files, openBefore, warnings);
            throw;
        }
        CloseJobOpened(client, files, openBefore, warnings);
        return warnings.AttachTo(result)!;
    }

    internal static string? FaultAfter(JsonElement parameters, params string[] phases)
    {
        var fault = JsonFields.String(parameters, "fault_after");
        if (fault is not null && Array.IndexOf(phases, fault) < 0)
            throw new ApiException(400, "INVALID_FIELD_VALUE", $"fault_after must be one of {string.Join(", ", phases)}.");
        return fault;
    }

    internal static void Fault(string? fault, string phase)
    {
        if (fault == phase)
            throw new ApiException(500, "INJECTED_FAULT", "Injected fault after phase " + phase + ".");
    }

    internal static IServerDocument Open(IClient client, string path) =>
        IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) ? "PCB" : "SCH", path)
        ?? throw new ApiException(422, path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) ? "PCBDOC_OPEN_FAILED" : "SCHDOC_OPEN_FAILED", path);

    internal static void Close(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (IClientHelper.GetDocumentByPath(client, path) is not { } document)
                return;
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
    }

    internal static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, $"{Path.GetFileName(path)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }

    /// <summary>Restores every written file from its backup. The in-memory copy is marked unmodified first (its content
    /// is replaced by the backup right after), so Close never meets a save prompt. Documents the operator had open
    /// are reopened from the restored file, also on ROLLBACK_FAILED (the files that were restored; details list them). Throws ROLLBACK_FAILED when a file cannot be restored byte-exactly; otherwise returns the *_ROLLED_BACK error for the caller to throw.</summary>
    internal static ApiException Rollback(IClient client, IReadOnlyList<string> written, IReadOnlyDictionary<string, string> backups, IReadOnlyDictionary<string, string> hashes, ISet<string> openBefore, string phase, Exception error, [ErrorStatus(422)] string rolledBackCode, string message)
    {
        List<string> restored;
        try
        {
            // Every file is tried; a failed Close marks the edited in-memory copy modified again, so it never looks clean.
            restored = ReannotateCore.Restore(written, backups, hashes, file =>
            {
                var document = IClientHelper.GetDocumentByPath(client, file);
                var wasModified = document is not null && document.GetModified();
                if (wasModified)
                    document!.SetModified(false);
                try { Close(client, file); }
                catch
                {
                    if (wasModified && IClientHelper.GetDocumentByPath(client, file) is { } still)
                        still.SetModified(true);
                    throw;
                }
            });
        }
        catch (Exception rollback)
        {
            // The files that were restored are reopened for the operator too; the failed ones stay as they are.
            var partial = rollback.Data["restored"] as string[] ?? [];
            var (reopenedPartial, reopenFailedPartial) = AnnotateApply.ReopenRestored(written, partial, openBefore, file => Open(client, file));
            throw new ApiException(500, "ROLLBACK_FAILED", "The apply failed and rollback could not be verified.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, restored = partial, failed = rollback.Data["failed"], reopened = reopenedPartial, reopen_failed = ReopenDetails(reopenFailedPartial), backups });
        }
        var (reopened, reopenFailed) = AnnotateApply.ReopenRestored(written, restored, openBefore, file => Open(client, file));
        return new ApiException(422, rolledBackCode, message, new { phase, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, restored, reopened, reopen_failed = ReopenDetails(reopenFailed) });
    }

    private static object[] ReopenDetails(IEnumerable<AnnotateApply.ReopenFailure> failed) =>
        [.. failed.Select(item => (object)new { path = item.Path, error = item.Error })];

    /// <summary>Closes the unmodified documents this job opened; a close failure is a warning, never an error (the
    /// result or the original error is kept). A modified one is left for the job lifecycle to report.</summary>
    internal static void CloseJobOpened(IClient client, IEnumerable<string> files, ISet<string> openBefore, AnnotateApply.Warnings warnings)
    {
        foreach (var file in files.Where(file => !openBefore.Contains(file) && !warnings.Has("DOCUMENT_CLOSE_FAILED", file)))
            try
            {
                if (IClientHelper.GetDocumentByPath(client, file) is { } document && !document.GetModified())
                    Close(client, file);
            }
            catch (Exception error) { warnings.Add("DOCUMENT_CLOSE_FAILED", file, error.Message); }
    }
}
