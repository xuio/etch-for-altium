using System.Diagnostics;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>Engine warm-up at Altium start (WarmUpState): starts the PCB, schematic and 3D servers once Altium is idle,
/// without opening a document. server.json "warmUpAtStart": false turns it off.</summary>
internal static class EngineWarmUp
{
    internal static readonly WarmUpState State = new();
    private static readonly DateTimeOffset NotBeforeUtc = new DateTimeOffset(Process.GetCurrentProcess().StartTime.ToUniversalTime()) + WarmUpState.ColdStartGuard;

    internal static bool Enabled
    {
        get
        {
            try { return ServerConfig.Load().WarmUpAtStart; }
            catch (Exception) { return false; }
        }
    }

    internal static object Health() => State.Health(Enabled);

    internal static string PanelLine() => State.PanelLine(Enabled);

    /// <summary>Dispatcher tick (UI thread), after the queue was drained: starts at most one engine.</summary>
    internal static void Tick(IClient client, MainThreadDispatcher dispatcher)
    {
        if (State.Status is not ("pending" or "running"))
            return;                        // ran (or is off) for this Altium session: no config read per tick
        var idle = dispatcher.IsReady && !AutomationModule.HasExclusiveOperation && !ReloadableWorkerHost.HasExclusiveOperation;
        if (!State.ShouldRun(Enabled, idle, DateTimeOffset.UtcNow, NotBeforeUtc) || State.NextServer is not { } server)
            return;
        var watch = Stopwatch.StartNew();
        try
        {
            using var serverSpan = Prof.Span("warmup.start_server", server);
            if (IClientHelper.GetServerModuleByName(client, server) is not null)
                State.Record(server, "already-running", watch.Elapsed.TotalMilliseconds);
            else if (client.GetServerRecordByName(server) is null)
                State.Record(server, "not-installed", watch.Elapsed.TotalMilliseconds);
            else
            {
                client.StartServer(server);
                State.Record(server, "started", watch.Elapsed.TotalMilliseconds);
            }
        }
        catch (Exception ex)
        {
            State.Record(server, "failed", watch.Elapsed.TotalMilliseconds, ex.Message);
        }
        if (State.Status is "pending" or "running")
            return;
        try { AutomationModule.WriteDiagnostic("engine-warm-up", JsonSerializer.Serialize(State.Health(true), JsonOptions.Indented)); }
        catch (Exception) { }
    }
}
