using DXP;
using EDP;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.IO;

namespace Etch.Plugin;

/// <summary>
/// Reads the native AD Messages panel on Altium's UI thread.  The job boundary
/// owns this capture so callers cannot accidentally omit diagnostics from a new
/// action. Severity is deliberately labelled as parsed; raw Altium fields and
/// the panel's authoritative MaxErrorLevel are always preserved.
/// </summary>
internal static class AltiumMessageCapture
{
    // The last snapshot the job boundary read (Altium's UI thread only): the base of the next incremental read.
    private static MessagePanelSnapshot? s_last;

    /// <summary>A full read of the panel (diagnostic actions and the Messages-judged jobs use this).</summary>
    internal static MessagePanelSnapshot Capture() => Read(full: true);

    /// <summary>The job boundary's read: incremental unless <paramref name="full"/> (MessageCaptureCore.ReadIncremental
    /// returns exactly what a full read would). Every read becomes the base of the next one.</summary>
    internal static MessagePanelSnapshot CaptureForJob(bool full) => Read(full, boundary: true);

    /// <summary>A host-only job: nothing is read; the last snapshot stands for before and after.</summary>
    internal static JobMessageDiagnostics Skipped()
    {
        var snapshot = MessageCaptureCore.Skipped(s_last);
        return new(snapshot, snapshot, MessageCaptureCore.SkippedDelta(), null);
    }

    private static MessagePanelSnapshot Read(bool full, bool boundary = false)
    {
        try
        {
            var workspace = (IWorkspace?)(object?)DXP.GlobalVars.DXPWorkSpace;
            var manager = workspace is null ? null : IWorkspaceHelper.DM_MessagesManager(workspace);
            if (manager is null)
                return Remember(new(0, 0, 0, false, 0, [], [], "Altium Messages manager is unavailable."), boundary);
            var source = new DelegateMessageRowSource(
                () => manager.MessagesCount(),
                () => (int)IDXPMessagesManagerHelper.GetMaxErrorLevel(manager),
                index => IDXPMessagesManagerHelper.Messages(manager, index) is { } value
                    ? MessageCaptureCore.Message(index, value.GetMsgClass() ?? "", value.GetText() ?? "", value.GetSource() ?? "", value.GetDocument() ?? "",
                        value.GetImageIndex(), value.GetCallBackProcess() ?? "", value.GetCallBackParameters() ?? "")
                    : null);
            var snapshot = full || !boundary ? MessageCaptureCore.ReadFull(source) : MessageCaptureCore.ReadIncremental(source, s_last);
            Prof.Count(snapshot.Capture switch { "reused" => "messages.capture_reused", "appended" => "messages.capture_appended", _ => "messages.capture_full" });
            return Remember(snapshot, boundary);
        }
        catch (Exception ex) { return Remember(new(0, 0, 0, false, 0, [], [], ex.Message), boundary); }
    }

    private static MessagePanelSnapshot Remember(MessagePanelSnapshot snapshot, bool boundary)
    {
        if (boundary)
            s_last = snapshot;
        return snapshot;
    }

    internal static JobMessageDiagnostics Diff(MessagePanelSnapshot before, MessagePanelSnapshot after, string? jobId = null)
    {
        if (MessageCaptureCore.Unchanged(before, after))
            Prof.Count("messages.delta_unchanged");
        var (delta, added) = MessageCaptureCore.Delta(before, after);
        var artifact = MessageCaptureCore.ShouldWriteArtifact(jobId, before, after, added.Count, delta) ? WriteArtifact(jobId!, before, after, added, delta) : null;
        return new(before, after, delta, artifact);
    }

    private static MessageArtifact WriteArtifact(string jobId, MessagePanelSnapshot before, MessagePanelSnapshot after, IReadOnlyList<NativeMessage> added, MessageDelta delta)
    {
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

    internal static (string Value, string Source) Severity(string messageClass, string text, int imageIndex) => MessageCaptureCore.Severity(messageClass, text, imageIndex);

    internal static IReadOnlyDictionary<string, string> ParseParameters(string value) => MessageCaptureCore.ParseParameters(value);
}
