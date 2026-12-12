using System.Text.Json;
using System.IO;
using System.Windows.Threading;
using DXP;

namespace Etch.Worker;

/// <summary>Reflection-only ABI between the stable host and collectible worker.</summary>
public sealed class WorkerEntry
{
    public bool HasExclusiveOperation => Etch.Plugin.AutomationModule.HasExclusiveOperation;
    public void Shutdown() => Etch.Plugin.AutomationModule.ShutdownWorker();
    public string ProtocolProbe() => Etch.ProviderData.PcbMirrorCodec.ProviderFingerprint.StartsWith("sha256:", StringComparison.Ordinal)
        ? "ok" : throw new InvalidDataException("Provider data-plane protocol probe failed.");
    public string Capabilities() => JsonSerializer.Serialize(Etch.Plugin.CapabilityCatalog.Runtime, Etch.Plugin.JsonOptions.Default);
    public string ActivityStatus() => JsonSerializer.Serialize(Etch.Plugin.AutomationModule.ActivityStatus(), Etch.Plugin.JsonOptions.Default);
    public string Execute(object client, object dispatcher, object documentLeaseRegistrar, object nativeDependencyRetentionRegistrar, string action, string parametersJson)
    {
        var typedClient = client as IClient ?? throw new ArgumentException("Worker client does not implement AD26 IClient.", nameof(client));
        var typedDispatcher = dispatcher as Dispatcher ?? throw new ArgumentException("Worker dispatcher is invalid.", nameof(dispatcher));
        var typedLeaseRegistrar = documentLeaseRegistrar as Action<string[]> ?? throw new ArgumentException("Worker document lease registrar is invalid.", nameof(documentLeaseRegistrar));
        var typedRetentionRegistrar = nativeDependencyRetentionRegistrar as Action<string[]> ?? throw new ArgumentException("Worker native dependency retention registrar is invalid.", nameof(nativeDependencyRetentionRegistrar));
        Etch.Plugin.AutomationModule.BeginInvocation(typedClient, typedDispatcher, typedLeaseRegistrar, typedRetentionRegistrar);
        try
        {
            return Envelope(() =>
            {
                // The host's self-test canary grant travels under a reserved key; split it off.
                var (cleanJson, grant) = Etch.Plugin.SelfTestCanaryCore.Split(parametersJson);
                Etch.Plugin.SelfTestCanaryCore.Current = grant;
                // DIRTYFIX6D: the job id the host put in the params (pending-release ledger entries record it); without
                // it the AttachJobId value stays (older host).
                var (jobJson, jobId) = Etch.ProviderData.HeldReleaseLedger.SplitJobId(cleanJson);
                if (jobId is not null)
                    Etch.ProviderData.HeldReleaseLedger.CurrentJobId = () => jobId;
                var parameters = Parse(jobJson);
                // Quiet Altium for mutating batch jobs; restored before the job answers, or earlier by QuietGate
                // before a capture or an expected dialog.
                Etch.Plugin.QuietAltium.Begin(typedClient, action, Etch.Plugin.CapabilityCatalog.Find(action)?.Mutating == true, parameters,
                    (step, error) => Etch.Plugin.AutomationModule.WriteDiagnostic("quiet-" + step, error.ToString()));
                try
                {
                    Etch.Plugin.PcbPreSave.Reset();   // DRC-MARKERS-SAVE: count violations cleared before PCB saves
                    var result = Etch.Plugin.PcbPreSave.Annotate(Etch.Plugin.ManagedActions.Execute(typedClient, action, parameters));
                    Etch.ProviderData.RestartRollbackCore.SealSaved();   // saves not sealed at their call site (restart rollback)
                    using (Etch.Plugin.Prof.SpanN("render.write_flush", Etch.Plugin.RenderOutputWrites.Pending))
                        Etch.Plugin.RenderOutputWrites.Flush();   // a job answers only after its output files are on disk
                    return result;
                }
                finally { Etch.Plugin.QuietGate.Exit(); Etch.Plugin.SelfTestCanaryCore.Current = null; }
            });
        }
        finally
        {
            try { Etch.Plugin.RenderOutputWrites.Flush(); }   // a failed job still leaves no write behind
            catch (Exception) { }
            Etch.Plugin.ForegroundLease.Release();
            Etch.Plugin.AutomationModule.EndInvocation();
        }
    }
    /// <summary>Attach (null: detach) the running job's progress sink before <see cref="Execute"/>; an older host never
    /// calls it, and an older worker without it simply reports no progress.</summary>
    public void AttachProgress(object? sink) => Etch.Plugin.JobProgress.Attach(sink as Action<int, string?, double, double>);
    /// <summary>Attach (null: detach) the running job's restart-rollback recorder (JOURNAL-NO-RESTART-ROLLBACK); an older host
    /// never calls it and the worker then records nothing.</summary>
    public void AttachRollback(object? recorder) => Etch.ProviderData.RestartRollbackCore.Attach(recorder as Action<string, string, string?, string>);
    /// <summary>DIRTYFIX6C: attach (null: detach) the running job's id for this worker's copy of the pending-release
    /// ledger (DIRTYFIXLIVE7: the rollback recorded job "unknown", the host's session id never reached the worker copy);
    /// an older host never calls it.</summary>
    public void AttachJobId(object? jobId)
    {
        var id = jobId as string;
        Etch.ProviderData.HeldReleaseLedger.CurrentJobId = () => id;
    }
    public string SessionSummary(string id) => Envelope(() => Etch.Plugin.IpcFootprintActions.SessionSummary(id));
    public string CancelSession(string id) => Envelope(() => Etch.Plugin.IpcFootprintActions.CancelSession(id));

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
    private static string Envelope(Func<object> operation)
    {
        try
        {
            return JsonSerializer.Serialize(new
            {
                ok = true,
                result = operation()
            }, Etch.Plugin.JsonOptions.Default);
        }
        catch (Exception ex)
        {
            var api = ex as Etch.Plugin.ApiException;
            var missing = api is null ? Etch.Plugin.AltiumEnum.FindMissing(ex) : null;
            try
            {
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    error = new
                    {
                        http_status = api?.HttpStatus ?? (missing is null ? 500 : Etch.Plugin.AltiumEnumMemberMissingException.HttpStatus),
                        code = api?.Code ?? (missing is null ? "ALTIUM_OPERATION_FAILED" : Etch.Plugin.AltiumEnumMemberMissingException.Code),
                        message = missing?.Message ?? ex.Message,
                        details = api?.Details ?? missing?.Details,
                        exception_type = ex.GetType().FullName
                    }
                }, Etch.Plugin.JsonOptions.Default);
            }
            catch (Exception serializationError)
            {
                // Never let an exotic native details object erase the real
                // operation failure at the collectible-worker ABI boundary.
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    error = new
                    {
                        http_status = api?.HttpStatus ?? 500,
                        code = api?.Code ?? "ALTIUM_OPERATION_FAILED",
                        message = ex.Message,
                        details = new
                        {
                            detail_serialization_failed = true,
                            original_exception_type = ex.GetType().FullName,
                            serialization_exception_type = serializationError.GetType().FullName,
                            serialization_message = serializationError.Message
                        },
                        exception_type = ex.GetType().FullName
                    }
                }, Etch.Plugin.JsonOptions.Default);
            }
        }
    }
}
