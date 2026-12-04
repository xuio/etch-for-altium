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
            return Envelope(() => Etch.Plugin.ManagedActions.Execute(typedClient, action, Parse(parametersJson)));
        }
        finally
        {
            Etch.Plugin.ForegroundLease.Release();
            Etch.Plugin.AutomationModule.EndInvocation();
        }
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
            try
            {
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    error = new
                    {
                        http_status = api?.HttpStatus ?? 500,
                        code = api?.Code ?? "ALTIUM_OPERATION_FAILED",
                        message = ex.Message,
                        details = api?.Details,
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
