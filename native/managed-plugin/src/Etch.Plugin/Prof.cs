namespace Etch.Plugin;

/// <summary>
/// Profiler hooks for action code (docs/PROFILING.md). Compiled into the plugin and the reloadable worker; both bind
/// to the host's <c>ProfilerCore</c> through a BCL-only bridge in AppDomain data, so worker spans nest in the host's
/// job spans. While profiling is off a hook costs one flag read and returns a no-op scope (no allocation).
///
/// Usage: <c>using var _ = Prof.Span("render.capture");</c>. Details must never carry design data: use a string
/// literal, an enumerated word (view, process name), <see cref="SpanN"/> for a number or <see cref="SpanPath"/> for a
/// hashed path tag (tests/test_etch_profile.py checks every call site).
/// </summary>
internal static class Prof
{
    private const string BridgeKey = "Etch.Profiler.v1";
    private static int[]? s_flags;
    private static Func<string, string?, int>? s_begin;
    private static Action<int>? s_end;
    private static Action<string, long>? s_count;
    private static Action<string, long>? s_phase;
    private static Action? s_step;

    /// <summary>True while a profiling session records.</summary>
    internal static bool On
    {
        get
        {
            var flags = s_flags ?? Bind();
            return flags is not null && Volatile.Read(ref flags[0]) != 0;
        }
    }

    private static int[]? Bind()
    {
        if (AppDomain.CurrentDomain.GetData(BridgeKey) is not object[] { Length: >= 6 } bridge || bridge[0] is not int[] flags)
            return null;
        s_begin = bridge[1] as Func<string, string?, int>;
        s_end = bridge[2] as Action<int>;
        s_count = bridge[3] as Action<string, long>;
        s_phase = bridge[4] as Action<string, long>;
        s_step = bridge[5] as Action;
        if (s_begin is null || s_end is null || s_count is null || s_phase is null || s_step is null)
            return null;
        s_flags = flags;
        return flags;
    }

    /// <summary>Installs the bridge (host only) and rebinds this copy.</summary>
    internal static void Install(object[] bridge)
    {
        AppDomain.CurrentDomain.SetData(BridgeKey, bridge);
        s_flags = null;
        Bind();
    }

    internal static Scope Span(string name) => On ? new Scope(s_begin!(name, null)) : default;

    /// <summary><paramref name="detail"/>: a literal or an enumerated word, never design data.</summary>
    internal static Scope Span(string name, string? detail) => On ? new Scope(s_begin!(name, detail)) : default;

    /// <summary>A span whose detail is a number (count, size, index); formatted only while profiling.</summary>
    internal static Scope SpanN(string name, long value) => On ? new Scope(s_begin!(name, value.ToString(System.Globalization.CultureInfo.InvariantCulture))) : default;

    /// <summary>A span whose detail is a hashed tag of a file path (extension + 8 hex); hashed only while profiling.</summary>
    internal static Scope SpanPath(string name, string? path) => On ? new Scope(s_begin!(name, PathTag(path))) : default;

    /// <summary>Adds to a counter on the innermost open span (rolls up into the enclosing spans).</summary>
    internal static void Count(string counter, long amount = 1)
    {
        if (On)
            s_count!(counter, amount);
    }

    /// <summary>A phase its caller timed itself (JobPhases.Mark), in Stopwatch ticks.</summary>
    internal static void Phase(string name, long elapsedTicks)
    {
        if (On)
            s_phase!(name, elapsedTicks);
    }

    /// <summary>A progress step boundary (JobProgress.Phase): the previous step becomes a "progress.step" segment on the
    /// phase track, numbered; its label is never recorded.</summary>
    internal static void Step()
    {
        if (On)
            s_step!();
    }

    internal static string PathTag(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return "-";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path.Replace('/', '\\').ToLowerInvariant()));
        var extension = System.IO.Path.GetExtension(path);
        if (extension.Length > 12)
            extension = extension[..12];
        return extension.ToLowerInvariant() + "#" + Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    internal readonly struct Scope(int token) : IDisposable
    {
        public void Dispose()
        {
            if (token > 0)
                s_end?.Invoke(token);
        }
    }
}
