using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Etch.Plugin;

/// <summary>
/// Text matching for the dialog policy: precompiled linear-time regexes (NonBacktracking), bounded input and a
/// generous time budget. The old per-call static <c>Regex.IsMatch</c> with a 50-100 ms wall-clock budget timed out
/// on a large dialog (the Fanout Options modal) while the lazy DFA was still being built on a loaded machine, and the
/// timeout crashed the monitor before it recorded a fingerprint. Now a deny check fails closed (timeout or oversize
/// input = match: the dialog is blocked without pressing anything) and an allow check fails open to "no match".
/// </summary>
internal static class DialogTextMatch
{
    internal const int MaxInput = 16 * 1024;
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);
    private static readonly ConcurrentDictionary<string, Regex> Compiled = new(StringComparer.Ordinal);

    internal static Regex Compile(string pattern, bool ignoreCase = true) =>
        Compiled.GetOrAdd((ignoreCase ? "i:" : "c:") + pattern, _ => new Regex(pattern,
            (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Budget));

    /// <summary>Compile and run once so the first real dialog does not pay for the DFA construction.</summary>
    internal static void Warm(IEnumerable<string> patterns, bool ignoreCase = true)
    {
        foreach (var pattern in patterns)
            _ = Deny("Warm up: Options OK Cancel Help 0123456789", pattern, ignoreCase);
    }

    /// <summary>Deny-list semantics: a timeout or an input over <see cref="MaxInput"/> counts as a match.</summary>
    internal static bool Deny(string? value, string pattern, bool ignoreCase = true)
    {
        value ??= "";
        if (value.Length > MaxInput)
            return true;
        try { return Compile(pattern, ignoreCase).IsMatch(value); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    /// <summary>Allow-list semantics: a timeout or an oversize input counts as no match.</summary>
    internal static bool Allow(string? value, string pattern, bool ignoreCase = true)
    {
        value ??= "";
        if (value.Length > MaxInput)
            return false;
        try { return Compile(pattern, ignoreCase).IsMatch(value); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}
