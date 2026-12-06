using System.IO;

namespace Etch.Plugin;

/// <summary>The plugin side of the pause switch (policy and file format: <see cref="EtchPauseCore"/>). The state is
/// loaded once from &lt;config root&gt;\etch-pause.json and changed only by <see cref="SetFromPanel"/>, which runs on the
/// Altium UI thread from the etch panel's checkbox. There is deliberately no HTTP, MCP or CLI route to it.</summary>
internal static class EtchPause
{
    private static readonly object Gate = new();
    private static EtchPauseCore.State? _state;

    internal static string StatePath => Path.Combine(ServerConfig.Root, EtchPauseCore.FileName);

    private static EtchPauseCore.State Current
    {
        get
        {
            lock (Gate)
                return _state ??= EtchPauseCore.Read(StatePath);
        }
    }

    internal static bool IsPaused => Current.Paused;

    /// <summary>Turns the pause on or off. UI thread only (the panel); <paramref name="via"/> is the input that did it
    /// (mouse, keyboard or code). Throws when called from any other thread or when the state file cannot be written
    /// (the previous state stays). Every change also writes an access-log row (client "panel").</summary>
    internal static void SetFromPanel(bool paused, string via)
    {
        if (!AutomationModule.IsUiThread)
            throw new InvalidOperationException("The etch pause can be changed only in Altium's etch panel.");
        lock (Gate)
        {
            var now = DateTimeOffset.UtcNow;
            EtchPauseCore.Write(StatePath, paused, now, via);
            _state = new EtchPauseCore.State(paused, now, null, via);
        }
        // Who flipped it and how, in the same audit trail as the agents' requests.
        AccessLog.Record(new AccessEntry(DateTimeOffset.UtcNow, "panel", null, null, paused ? "panel.pause.on" : "panel.pause.off", "change", [],
            "ok (" + via + ")", 0, 0, null));
    }

    /// <summary>Refuses a job with 409 ETCH_PAUSED while paused when it changes something or is a self-test job.</summary>
    internal static void RequireJobAllowed(string action, bool mutating, bool selfTest)
    {
        if (EtchPauseCore.RefusesJob(IsPaused, mutating, selfTest))
            throw new ApiException(409, EtchPauseCore.Code, EtchPauseCore.Hint, EtchPauseCore.Details(action, null));
    }

    /// <summary>Refuses a changing HTTP route with 409 ETCH_PAUSED while paused.</summary>
    internal static void RequireRouteAllowed(string method, string path)
    {
        if (EtchPauseCore.RefusesRoute(IsPaused, method, path))
            throw new ApiException(409, EtchPauseCore.Code, EtchPauseCore.Hint, EtchPauseCore.Details(null, path));
    }

    internal static object Health()
    {
        var state = Current;
        return new
        {
            paused = state.Paused,
            changed_utc = state.ChangedUtc,
            changed_via = state.ChangedVia,
            error = state.Error,
            hint = state.Paused ? EtchPauseCore.Hint : null
        };
    }
}
