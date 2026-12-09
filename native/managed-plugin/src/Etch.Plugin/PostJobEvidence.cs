using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Host side of <see cref="PostJobOutcomeCore"/>: the declared target files of a writing job when it starts
/// (stat only), and the error details of a post-job check failure that keep the action's own result.</summary>
internal static class PostJobEvidence
{
    /// <summary>Length and write time of every declared target file (the document lease's paths). Never throws.</summary>
    internal static PostJobOutcomeCore.FileAtStart[] Snapshot(JsonElement parameters, string? action = null)
    {
        try
        {
            return DocumentLease.Paths(parameters, action).Distinct(StringComparer.OrdinalIgnoreCase).Where(IsFile).Select(path =>
            {
                var info = new FileInfo(path);
                return info.Exists ? new PostJobOutcomeCore.FileAtStart(path, true, info.Length, info.LastWriteTimeUtc) : new PostJobOutcomeCore.FileAtStart(path, false, 0, default);
            }).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ApiException or ArgumentException or NotSupportedException) { return []; }
    }

    private static bool IsFile(string path) => !Directory.Exists(path);

    private static PostJobOutcomeCore.FileNow Now(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new(path, true, info.Length, info.LastWriteTimeUtc, DocumentLifecycleCore.TryFileSha256(path)) : new(path, false, 0, default, null);
    }

    /// <summary>The post-job error details with the preserved action result (spilled to a job result file when it is
    /// over <paramref name="maxInlineBytes"/>), its evidence paths, the declared files and the rollback decision.</summary>
    internal static JsonObject Details(ManagedJob job, ApiError error, object preservedResult, PostJobOutcomeCore.FileAtStart[] starts, long maxInlineBytes)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(preservedResult);
        var resultNode = JsonNode.Parse(bytes);
        var spilled = bytes.LongLength > maxInlineBytes;
        var reported = spilled ? JsonSerializer.SerializeToNode(InspectionArtifacts.SpillJobResult(job.Id, bytes)) : resultNode;
        var checkDetails = error.Details is null ? null : error.Details as JsonNode ?? JsonSerializer.SerializeToNode(error.Details);
        var journalFiles = JournalFiles(PostJobOutcomeCore.EvidencePaths(resultNode));
        var paths = starts.Select(start => start.Path).Concat(journalFiles.Select(file => file.Path)).Distinct(StringComparer.OrdinalIgnoreCase);
        return PostJobOutcomeCore.Details(job.Action, checkDetails, reported, spilled, resultNode, starts, paths.Select(Now).ToArray(), journalFiles);
    }

    /// <summary>Largest journal read for its backed-up file list; a bigger one is skipped (the list then stays param-declared).</summary>
    private const long MaxJournalBytes = 16L * 1024 * 1024;

    /// <summary>The files every journal the result names backed up. Unreadable or oversized journals are skipped. Never throws.</summary>
    private static PostJobOutcomeCore.JournalFile[] JournalFiles(JsonArray evidence)
    {
        var found = new List<PostJobOutcomeCore.JournalFile>();
        foreach (var item in evidence.OfType<JsonObject>())
        {
            if (item["field"]?.GetValue<string>() is not { } field || !field.Contains("journal", StringComparison.OrdinalIgnoreCase) || item["path"]?.GetValue<string>() is not { } path)
                continue;
            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length <= MaxJournalBytes)
                    found.AddRange(PostJobOutcomeCore.JournalFiles(JsonNode.Parse(File.ReadAllBytes(path))));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or InvalidOperationException) { }
        }
        return found.ToArray();
    }

    /// <summary>When the full details cannot be built: still mark the outcome, never success.</summary>
    internal static JsonObject Minimal(ApiError error, string reason)
    {
        JsonObject details;
        try { details = (error.Details is null ? null : error.Details as JsonNode ?? JsonSerializer.SerializeToNode(error.Details)) as JsonObject ?? new JsonObject(); }
        catch (Exception exception) when (exception is NotSupportedException or JsonException or InvalidOperationException) { details = new JsonObject(); }
        details["action_ran"] = true;
        details["action_outcome"] = PostJobOutcomeCore.CommittedUnverified;
        details["result_preserved"] = false;
        details["result_preservation_error"] = reason;
        return details;
    }
}
