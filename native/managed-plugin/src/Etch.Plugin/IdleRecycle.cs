using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Optional nightly Altium restart (off unless server.json sets idleRecycleEnabled): a long-running
/// X2 grows its heap and etch gets measurably slower (canonical hashing 3.3 s fresh vs 4.4 s later).
/// Once a minute, from the UI timer, it asks the watchdog for a planned recycle (the existing
/// recycle-after-job marker) only when all of these hold: inside idleRecycleWindow (local time),
/// X2 up for at least idleRecycleMinimumUptimeHours, no etch job for idleRecycleIdleMinutes, no
/// keyboard/mouse input in this session for idleRecycleIdleMinutes, and no document open with
/// unsaved changes. The watchdog stops X2 and starts it again.
/// </summary>
internal static class IdleRecycle
{
    private static long _lastCheck = Environment.TickCount64;
    private static DateTimeOffset _lastBusyUtc = DateTimeOffset.UtcNow;
    private static DateTimeOffset? _requestedUtc;
    private static string _lastDecision = "not evaluated";

    internal static void Tick(MainThreadDispatcher dispatcher, IClient client)
    {
        if (!dispatcher.IsReady)
            _lastBusyUtc = DateTimeOffset.UtcNow;
        if (Environment.TickCount64 - _lastCheck < 60_000)
            return;
        _lastCheck = Environment.TickCount64;
        // Last valid config: never recycle on, or throw from, an invalid server.json.
        var config = ServerConfig.LastGood(null!);
        if (config is null || !config.IdleRecycleEnabled)
        {
            _lastDecision = "disabled";
            return;
        }
        if (_requestedUtc is not null)
            return;
        _lastDecision = Blocker(config, client) ?? "requested";
        if (_lastDecision != "requested")
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(LibraryStateActions.WorkerRecycleMarkerPath)!);
        File.WriteAllText(LibraryStateActions.WorkerRecycleMarkerPath, JsonSerializer.Serialize(new
        {
            schema = "org.etch.worker-recycle-request",
            reason = "idle-recycle",
            requested_utc = DateTimeOffset.UtcNow,
            uptime_hours = Math.Round(Uptime().TotalHours, 1)
        }, JsonOptions.Indented));
        _requestedUtc = DateTimeOffset.UtcNow;
        AutomationModule.WriteDiagnostic("idle-recycle-requested", _lastDecision);
    }

    internal static object Health()
    {
        // Part of /v1/health, which answers while server.json is invalid: report the last valid config.
        var config = ServerConfig.LastGood(null!);
        return new
        {
            enabled = config?.IdleRecycleEnabled ?? false,
            window = config?.IdleRecycleWindow,
            minimum_uptime_hours = config?.IdleRecycleMinimumUptimeHours,
            idle_minutes = config?.IdleRecycleIdleMinutes,
            uptime_hours = Math.Round(Uptime().TotalHours, 1),
            last_decision = _lastDecision,
            requested_utc = _requestedUtc
        };
    }

    /// <summary>Why a recycle must not happen now, or null when it may.</summary>
    private static string? Blocker(ServerConfig config, IClient client)
    {
        var (start, end) = ServerConfig.ParseWindow(config.IdleRecycleWindow);
        var now = DateTime.Now.TimeOfDay;
        var inside = start <= end ? now >= start && now < end : now >= start || now < end;
        if (!inside)
            return $"outside window {config.IdleRecycleWindow}";
        if (Uptime() < TimeSpan.FromHours(config.IdleRecycleMinimumUptimeHours))
            return $"uptime {Uptime().TotalHours:0.0} h < {config.IdleRecycleMinimumUptimeHours} h";
        var idle = TimeSpan.FromMinutes(config.IdleRecycleIdleMinutes);
        if (DateTimeOffset.UtcNow - _lastBusyUtc < idle)
            return "etch job activity within the idle period";
        if (UserIdle() < idle)
            return "keyboard/mouse input within the idle period";
        for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            if (module is null)
                continue;
            for (var documentIndex = 0; documentIndex < module.GetDocumentCount(); documentIndex++)
                if (module.GetDocuments(documentIndex) is { } document && document.GetModified())
                    return $"unsaved changes in {document.GetFileName()}";
        }
        return null;
    }

    private static TimeSpan Uptime()
    {
        using var process = Process.GetCurrentProcess();
        return DateTime.Now - process.StartTime;
    }

    internal static TimeSpan UserIdle()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time)) : TimeSpan.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);
}
