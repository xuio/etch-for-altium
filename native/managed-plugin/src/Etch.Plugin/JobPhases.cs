using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>Accumulated per-phase wall time for the current job (jobs run one at a time on
/// Altium's main thread). Actions call <see cref="Mark"/> after each phase; the top-level
/// action reports <see cref="Take"/> in its result.</summary>
internal static class JobPhases
{
    [ThreadStatic] private static JsonObject? _phases;
    [ThreadStatic] private static Stopwatch? _watch;

    internal static void Begin()
    {
        _phases = new JsonObject();
        _watch = Stopwatch.StartNew();
    }

    /// <summary>Restart the clock without recording (start of a nested action).</summary>
    internal static void Restart() => _watch?.Restart();

    internal static void Mark(string name)
    {
        if (_phases is null || _watch is null)
            return;
        _phases[name] = (_phases[name]?.GetValue<long>() ?? 0) + _watch.ElapsedMilliseconds;
        Prof.Phase(name, _watch.ElapsedTicks);
        _watch.Restart();
    }

    internal static void Count(string name)
    {
        if (_phases is not null)
            _phases[name] = (_phases[name]?.GetValue<long>() ?? 0) + 1;
    }

    internal static JsonObject? Take()
    {
        var phases = _phases;
        _phases = null;
        _watch = null;
        return phases;
    }
}
