using DXP;
using EDP;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.IO;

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

internal sealed record MessagePanelSnapshot(
    int TotalCount,
    int CapturedFromIndex,
    int CapturedCount,
    bool Truncated,
    int MaxErrorLevel,
    [property: JsonIgnore] IReadOnlyList<NativeMessage> Messages,
    IReadOnlyList<NativeMessage> Sample,
    string? CaptureError = null);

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
    string Authority);

internal sealed record MessageArtifact(string Path, long Bytes, string Sha256, string MediaType);
internal sealed record JobMessageDiagnostics(MessagePanelSnapshot Before, MessagePanelSnapshot After, MessageDelta Delta, MessageArtifact? Artifact);

/// <summary>
/// Reads the native AD Messages panel on Altium's UI thread.  The job boundary
/// owns this capture so callers cannot accidentally omit diagnostics from a new
/// action. Severity is deliberately labelled as parsed; raw Altium fields and
/// the panel's authoritative MaxErrorLevel are always preserved.
/// </summary>
internal static class AltiumMessageCapture
{
    private const int MaximumCapturedMessages = 5000;
    private const int InlinePanelSample = 16;
    private const int InlineDeltaSample = 64;

    internal static MessagePanelSnapshot Capture()
    {
        try
        {
            var workspace = (IWorkspace?)(object?)DXP.GlobalVars.DXPWorkSpace;
            var manager = workspace is null ? null : IWorkspaceHelper.DM_MessagesManager(workspace);
            if (manager is null)
                return new(0, 0, 0, false, 0, [], [], "Altium Messages manager is unavailable.");
            var total = manager.MessagesCount();
            var count = Math.Min(total, MaximumCapturedMessages);
            var start = Math.Max(0, total - count);
            var rows = new List<NativeMessage>(count);
            for (var index = start; index < total; index++)
            {
                var value = IDXPMessagesManagerHelper.Messages(manager, index);
                if (value is null)
                    continue;
                var messageClass = value.GetMsgClass() ?? "";
                var text = value.GetText() ?? "";
                var source = value.GetSource() ?? "";
                var document = value.GetDocument() ?? "";
                var callback = value.GetCallBackParameters() ?? "";
                var severity = Severity(messageClass, text, value.GetImageIndex());
                rows.Add(new(index, severity.Value, severity.Source, messageClass, text, source, document, value.GetImageIndex(),
                    value.GetCallBackProcess() ?? "", callback, ParseParameters(callback)));
            }
            return new(total, start, rows.Count, total > count, (int)IDXPMessagesManagerHelper.GetMaxErrorLevel(manager), rows, Sample(rows, InlinePanelSample));
        }
        catch (Exception ex) { return new(0, 0, 0, false, 0, [], [], ex.Message); }
    }

    internal static JobMessageDiagnostics Diff(MessagePanelSnapshot before, MessagePanelSnapshot after, string? jobId = null)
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
        var removed = remaining.Values.Sum();
        var panelReset = removed > 0 && after.TotalCount <= before.TotalCount;
        var addedCount = panelReset ? added.Count : Math.Max(added.Count, Math.Max(0, after.TotalCount - before.TotalCount));
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { { "error", 0 }, { "warning", 0 }, { "info", 0 }, { "unknown", 0 } };
        foreach (var value in added)
            counts[value.Severity] = counts.GetValueOrDefault(value.Severity) + 1;
        var currentErrors = after.Messages.Where(value => value.Severity == "error").ToArray();
        var currentWarnings = after.Messages.Where(value => value.Severity == "warning").ToArray();
        var newErrors = added.Where(value => value.Severity == "error").ToArray();
        var newWarnings = added.Where(value => value.Severity == "warning").ToArray();
        var delta = new MessageDelta(addedCount, added.Count, addedCount > added.Count || added.Count > InlineDeltaSample, removed, panelReset, counts,
            addedCount > added.Count || after.Truncated, Sample(added, InlineDeltaSample), newErrors.Length, newWarnings.Length, currentErrors.Length, currentWarnings.Length, after.Truncated,
            Sample(newErrors, InlineDeltaSample), Sample(newWarnings, InlineDeltaSample), Sample(currentErrors, InlineDeltaSample), Sample(currentWarnings, InlineDeltaSample),
            after.MaxErrorLevel > 0 || currentErrors.Length > 0 || newErrors.Length > 0,
            "AD26 typed IDXPMessagesManager snapshots; multiset delta; bounded inline samples; full captured diagnostics spill to a job artifact; severity parsed from raw class/text/image metadata");
        return new(before, after, delta, WriteArtifact(jobId, before, after, added, delta));
    }

    private static NativeMessage[] Sample(IEnumerable<NativeMessage> values, int limit) => values.TakeLast(limit).ToArray();

    private static MessageArtifact? WriteArtifact(string? jobId, MessagePanelSnapshot before, MessagePanelSnapshot after, IReadOnlyList<NativeMessage> added, MessageDelta delta)
    {
        if (string.IsNullOrWhiteSpace(jobId) || (before.Messages.Count <= InlinePanelSample && after.Messages.Count <= InlinePanelSample && added.Count <= InlineDeltaSample))
            return null;
        var root = Path.Combine(ServerConfig.Root, "message-artifacts");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, jobId + ".json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var body = new
        {
            schema = "org.etch.altium-job-message-artifact",
            version = "1.0.0",
            job_id = jobId,
            before = new
            {
                before.TotalCount,
                before.CapturedFromIndex,
                before.CapturedCount,
                before.Truncated,
                before.MaxErrorLevel,
                messages = before.Messages
            },
            after = new
            {
                after.TotalCount,
                after.CapturedFromIndex,
                after.CapturedCount,
                after.Truncated,
                after.MaxErrorLevel,
                messages = after.Messages
            },
            added,
            delta = new
            {
                delta.AddedCount,
                delta.AddedCapturedCount,
                delta.AddedTruncated,
                delta.RemovedCount,
                delta.PanelResetDetected,
                delta.AddedBySeverity,
                delta.SeverityCountsTruncated
            }
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, JsonOptions.Default);
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        PruneArtifacts(root, 256);
        return new(path, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), "application/json");
    }

    private static void PruneArtifacts(string root, int retained)
    {
        try
        {
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*.json").OrderByDescending(value => value.LastWriteTimeUtc).Skip(retained))
                file.Delete();
        }
        catch { }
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
