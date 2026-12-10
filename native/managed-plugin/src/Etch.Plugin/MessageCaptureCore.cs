using System.Text.Json.Serialization;

namespace Etch.Plugin;

internal sealed record NativeMessage(
    int Index,
    string Severity,
    string SeveritySource,
    string MessageClass,
    string Text,
    string Source,
    string Document,
    int ImageIndex,
    string CallbackProcess,
    string CallbackParameters,
    IReadOnlyDictionary<string, string> ParsedCallbackParameters)
{
    internal string Signature => string.Join("\u001f", MessageClass, Text, Source, Document, ImageIndex, CallbackProcess, CallbackParameters);
}

/// <summary>One read of the Messages panel. <c>Capture</c> says how it was obtained: <c>full</c> (every row up to the
/// 5000-row window read), <c>reused</c> (the panel was unchanged: the previous read is returned), <c>appended</c>
/// (only the rows added since the previous read were read) or <c>skipped</c> (host-only action, Altium not touched).</summary>
internal sealed record MessagePanelSnapshot(
    int TotalCount,
    int CapturedFromIndex,
    int CapturedCount,
    bool Truncated,
    int MaxErrorLevel,
    [property: JsonIgnore] IReadOnlyList<NativeMessage> Messages,
    IReadOnlyList<NativeMessage> Sample,
    string? CaptureError = null,
    string Capture = "full");

internal sealed record MessageDelta(
    int AddedCount,
    int AddedCapturedCount,
    bool AddedTruncated,
    int RemovedCount,
    bool PanelResetDetected,
    IReadOnlyDictionary<string, int> AddedBySeverity,
    bool SeverityCountsTruncated,
    IReadOnlyList<NativeMessage> Added,
    int NewErrorCount,
    int NewWarningCount,
    int CurrentErrorCapturedCount,
    int CurrentWarningCapturedCount,
    bool CurrentCountsTruncated,
    IReadOnlyList<NativeMessage> NewErrors,
    IReadOnlyList<NativeMessage> NewWarnings,
    IReadOnlyList<NativeMessage> CurrentErrors,
    IReadOnlyList<NativeMessage> CurrentWarnings,
    bool RequiresAttention,
    string Authority,
    // Every captured new error row (NewErrors is only the inline sample of the last InlineDeltaSample rows). Not
    // serialized: the validation findings judge all captured rows, so a complete capture of more rows than the
    // sample holds is not read as incomplete (O03 footprint-comparison run: 67 rows, the fatal one outside the sample).
    [property: JsonIgnore] IReadOnlyList<NativeMessage> CapturedNewErrors);

internal sealed record MessageArtifact(string Path, long Bytes, string Sha256, string MediaType);
internal sealed record JobMessageDiagnostics(MessagePanelSnapshot Before, MessagePanelSnapshot After, MessageDelta Delta, MessageArtifact? Artifact);

/// <summary>The Messages panel as rows by index (the plugin reads Altium's IDXPMessagesManager; tests use a list).</summary>
internal interface IMessageRowSource
{
    int Count();
    int MaxErrorLevel();
    NativeMessage? Row(int index);
}

internal sealed class DelegateMessageRowSource(Func<int> count, Func<int> maxErrorLevel, Func<int, NativeMessage?> row) : IMessageRowSource
{
    public int Count() => count();
    public int MaxErrorLevel() => maxErrorLevel();
    public NativeMessage? Row(int index) => row(index);
}

/// <summary>
/// Altium-free part of the job-boundary Messages capture: full and incremental reads, the multiset delta and the
/// artifact rule. The incremental read is only a shortcut to the snapshot a full read would return: it reuses the
/// previous snapshot when the count, the max error level and the probed rows (the first rows, a few rows spread
/// through the window and the last rows) are unchanged, reads only the new rows when the count grew and the probed
/// old rows still match, and does a full read in every other case (fail closed).
/// </summary>
internal static class MessageCaptureCore
{
    internal const int MaximumCapturedMessages = 5000;
    internal const int InlinePanelSample = 16;
    internal const int InlineDeltaSample = 64;
    private const int HeadProbes = 3;
    private const int TailProbes = 3;
    private const int InteriorProbes = 4;

    /// <summary>Actions the host answers itself (the dispatcher's own switch); they never call into Altium, so the
    /// job boundary does not read the Messages panel for them.</summary>
    internal static readonly string[] HostOnlyActions = ["system.worker.status", "system.worker.reload", "sync.mutation_guard.probe"];

    internal static bool IsHostOnly(string action) => Array.IndexOf(HostOnlyActions, action) >= 0;

    internal static MessagePanelSnapshot ReadFull(IMessageRowSource source)
    {
        var total = source.Count();
        var count = Math.Min(total, MaximumCapturedMessages);
        var start = Math.Max(0, total - count);
        var rows = new List<NativeMessage>(count);
        for (var index = start; index < total; index++)
            if (source.Row(index) is { } row)
                rows.Add(row);
        return new(total, start, rows.Count, total > count, source.MaxErrorLevel(), rows, Sample(rows, InlinePanelSample));
    }

    /// <summary>Same snapshot as <see cref="ReadFull"/> (rows, counts, window, max error level), read incrementally
    /// from <paramref name="previous"/> when that is provably safe.</summary>
    internal static MessagePanelSnapshot ReadIncremental(IMessageRowSource source, MessagePanelSnapshot? previous)
    {
        if (previous is null || previous.CaptureError is not null || previous.Capture == "skipped"
            // A row that read null last time: the old window is not a plain copy of the panel, read it all.
            || previous.CapturedCount != previous.TotalCount - previous.CapturedFromIndex)
            return ReadFull(source);
        var total = source.Count();
        if (total < previous.TotalCount)
            return ReadFull(source);
        // Same count: the level must be the same. More rows may raise it, never lower it (a lower level means a reset).
        var maxErrorLevel = source.MaxErrorLevel();
        if (total == previous.TotalCount ? maxErrorLevel != previous.MaxErrorLevel : maxErrorLevel < previous.MaxErrorLevel)
            return ReadFull(source);
        foreach (var probe in Probes(previous.Messages))
            if (source.Row(probe.Index) is not { } row || !string.Equals(row.Signature, probe.Signature, StringComparison.Ordinal))
                return ReadFull(source);
        if (total == previous.TotalCount)
            return previous with { Capture = "reused" };
        var start = Math.Max(0, total - MaximumCapturedMessages);
        var rows = new List<NativeMessage>(total - start);
        foreach (var kept in previous.Messages)
            if (kept.Index >= start)
                rows.Add(kept);
        for (var index = Math.Max(previous.TotalCount, start); index < total; index++)
        {
            if (source.Row(index) is not { } row)
                return ReadFull(source);
            rows.Add(row);
        }
        return new(total, start, rows.Count, total > MaximumCapturedMessages, source.MaxErrorLevel(), rows, Sample(rows, InlinePanelSample), Capture: "appended");
    }

    /// <summary>The rows checked before a reuse or an append: the first rows, evenly spread interior rows and the
    /// last rows of the previous window (each at most once).</summary>
    internal static IReadOnlyList<NativeMessage> Probes(IReadOnlyList<NativeMessage> rows)
    {
        var picked = new SortedSet<int>();
        for (var index = 0; index < Math.Min(HeadProbes, rows.Count); index++)
            picked.Add(index);
        for (var index = Math.Max(0, rows.Count - TailProbes); index < rows.Count; index++)
            picked.Add(index);
        for (var step = 1; step <= InteriorProbes && rows.Count > 0; step++)
            picked.Add((int)((long)rows.Count * step / (InteriorProbes + 1)));
        return picked.Where(index => index < rows.Count).Select(index => rows[index]).ToArray();
    }

    /// <summary>A host-only job: no Altium read. The last snapshot read is shown as before and after.</summary>
    internal static MessagePanelSnapshot Skipped(MessagePanelSnapshot? last) =>
        last is null ? new(0, 0, 0, false, 0, [], [], Capture: "skipped") : last with { Capture = "skipped" };

    /// <summary>True only when <paramref name="after"/> is the reused snapshot of <paramref name="before"/>: the
    /// incremental read found the panel unchanged and returned the very same rows (same list object, same counts,
    /// window and max error level, no capture error, no null row). Any other case is not provably unchanged.</summary>
    internal static bool Unchanged(MessagePanelSnapshot before, MessagePanelSnapshot after) =>
        after.Capture == "reused" && ReferenceEquals(before.Messages, after.Messages)
        && before.CaptureError is null && after.CaptureError is null
        && before.TotalCount == after.TotalCount && before.CapturedFromIndex == after.CapturedFromIndex
        && before.CapturedCount == after.CapturedCount && after.CapturedCount == after.Messages.Count
        && before.Truncated == after.Truncated && before.MaxErrorLevel == after.MaxErrorLevel;

    /// <summary>The multiset delta of two snapshots. When the panel is provably unchanged (<see cref="Unchanged"/>)
    /// the row comparison is skipped: nothing was added or removed, so the result is the one the comparison would
    /// give. Any doubt runs the full comparison.</summary>
    internal static (MessageDelta Delta, IReadOnlyList<NativeMessage> Added) Delta(MessagePanelSnapshot before, MessagePanelSnapshot after) =>
        Unchanged(before, after) ? (Build(before, after, [], 0), []) : Compare(before, after);

    internal static (MessageDelta Delta, IReadOnlyList<NativeMessage> Added) Compare(MessagePanelSnapshot before, MessagePanelSnapshot after)
    {
        var remaining = before.Messages.GroupBy(value => value.Signature, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var added = new List<NativeMessage>();
        foreach (var value in after.Messages)
        {
            if (remaining.TryGetValue(value.Signature, out var count) && count > 0)
                remaining[value.Signature] = count - 1;
            else
                added.Add(value);
        }
        return (Build(before, after, added, remaining.Values.Sum()), added);
    }

    private static MessageDelta Build(MessagePanelSnapshot before, MessagePanelSnapshot after, IReadOnlyList<NativeMessage> added, int removed)
    {
        var panelReset = removed > 0 && after.TotalCount <= before.TotalCount;
        var addedCount = panelReset ? added.Count : Math.Max(added.Count, Math.Max(0, after.TotalCount - before.TotalCount));
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { { "error", 0 }, { "warning", 0 }, { "info", 0 }, { "unknown", 0 } };
        foreach (var value in added)
            counts[value.Severity] = counts.GetValueOrDefault(value.Severity) + 1;
        var currentErrors = after.Messages.Where(value => value.Severity == "error").ToArray();
        var currentWarnings = after.Messages.Where(value => value.Severity == "warning").ToArray();
        var newErrors = added.Where(value => value.Severity == "error").ToArray();
        var newWarnings = added.Where(value => value.Severity == "warning").ToArray();
        return new MessageDelta(addedCount, added.Count, addedCount > added.Count || added.Count > InlineDeltaSample, removed, panelReset, counts,
            addedCount > added.Count || after.Truncated, Sample(added, InlineDeltaSample), newErrors.Length, newWarnings.Length, currentErrors.Length, currentWarnings.Length, after.Truncated,
            Sample(newErrors, InlineDeltaSample), Sample(newWarnings, InlineDeltaSample), Sample(currentErrors, InlineDeltaSample), Sample(currentWarnings, InlineDeltaSample),
            after.MaxErrorLevel > 0 || currentErrors.Length > 0 || newErrors.Length > 0,
            "AD26 typed IDXPMessagesManager snapshots (incremental when provably unchanged or appended, else full); multiset delta; bounded inline samples; full captured diagnostics spill to a job artifact when messages changed; severity parsed from raw class/text/image metadata", newErrors);
    }

    /// <summary>The delta of a host-only job: nothing was read, nothing changed.</summary>
    internal static MessageDelta SkippedDelta() => new(0, 0, false, 0, false,
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { { "error", 0 }, { "warning", 0 }, { "info", 0 }, { "unknown", 0 } }, false, [], 0, 0, 0, 0, false, [], [], [], [], false,
        "Host-only action: Altium was not called, so the Messages panel was not read.", []);

    /// <summary>The job message artifact is written only when the panel changed during the job (messages added or
    /// removed, a panel reset or new errors) and the inline samples cannot hold it (the size conditions).</summary>
    internal static bool ShouldWriteArtifact(string? jobId, MessagePanelSnapshot before, MessagePanelSnapshot after, int addedCaptured, MessageDelta delta)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            return false;
        var changed = delta.AddedCount > 0 || delta.RemovedCount > 0 || delta.PanelResetDetected || delta.NewErrorCount > 0;
        var large = before.Messages.Count > InlinePanelSample || after.Messages.Count > InlinePanelSample || addedCaptured > InlineDeltaSample || delta.AddedTruncated;
        return changed && large;
    }

    /// <summary>True when the job's messages were not all captured: added rows beyond the read window, or severity/current
    /// counts from a truncated panel read. <see cref="MessageDelta.AddedTruncated"/> is not used: it is also set when every
    /// added row was captured but more than <c>InlineDeltaSample</c> rows were added (only the inline sample is cut).</summary>
    internal static bool CaptureIncomplete(MessageDelta delta) =>
        delta.AddedCount > delta.AddedCapturedCount || delta.SeverityCountsTruncated || delta.CurrentCountsTruncated;

    internal static NativeMessage[] Sample(IEnumerable<NativeMessage> values, int limit) => values.TakeLast(limit).ToArray();

    internal static NativeMessage Message(int index, string messageClass, string text, string source, string document, int imageIndex, string callbackProcess, string callbackParameters)
    {
        var severity = Severity(messageClass, text, imageIndex);
        return new(index, severity.Value, severity.Source, messageClass, text, source, document, imageIndex, callbackProcess, callbackParameters, ParseParameters(callbackParameters));
    }

    internal static (string Value, string Source) Severity(string messageClass, string text, int imageIndex)
    {
        var declared = messageClass.ToUpperInvariant();
        if (declared.Contains("FATAL") || declared.Contains("ERROR") || declared.Contains("VIOLATION") || declared.Contains("COLLISION"))
            return ("error", "message_class");
        if (declared.Contains("WARN"))
            return ("warning", "message_class");
        if (declared.Contains("INFO") || declared.Contains("NOTE") || declared.Contains("HINT") || declared.Contains("SUCCESS"))
            return ("info", "message_class");
        var probe = text.ToUpperInvariant();
        if (probe.Contains("NO ERRORS") || probe.Contains("COMPILE SUCCESSFUL"))
            return ("info", "text");
        if (probe.Contains("FATAL") || probe.Contains("ERROR") || probe.Contains("VIOLATION") || probe.Contains("COLLISION"))
            return ("error", "message_class/text");
        if (probe.Contains("WARN"))
            return ("warning", "message_class/text");
        if (probe.Contains("INFO") || probe.Contains("NOTE") || probe.Contains("HINT") || probe.Contains("SUCCESS"))
            return ("info", "message_class/text");
        // Image indices are UI-theme/version dependent; expose them but do not
        // manufacture an authoritative severity from an undocumented number.
        return ("unknown", imageIndex >= 0 ? "unclassified-image-index" : "unclassified");
    }

    internal static IReadOnlyDictionary<string, string> ParseParameters(string value)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(value))
            return result;
        foreach (var token in value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var split = token.IndexOf('=');
            if (split <= 0)
                continue;
            var key = token[..split].Trim();
            if (key.Length == 0)
                continue;
            var field = token[(split + 1)..].Trim();
            result[key] = field;
            if (key.StartsWith("CrossProbe", StringComparison.OrdinalIgnoreCase))
            {
                var nested = field.IndexOf('=');
                if (nested > 0)
                    result[field[..nested].Trim()] = field[(nested + 1)..].Trim();
            }
        }
        return result;
    }
}
