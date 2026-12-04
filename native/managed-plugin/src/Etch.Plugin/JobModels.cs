using System.Text.Json;

namespace Etch.Plugin;

internal sealed record JobRequest(string Action, JsonElement Params, string? IdempotencyKey);

internal sealed class ManagedJob
{
    internal ManagedJob(JobRequest request, string? sourceJobId = null)
    {
        Id = Guid.NewGuid().ToString("N");
        Action = request.Action;
        Params = request.Params.Clone();
        IdempotencyKey = request.IdempotencyKey;
        CreatedUtc = DateTimeOffset.UtcNow;
        SourceJobId = sourceJobId;
        RequestSha256 = JobJournal.RequestHash(request.Action, request.Params);
        ResourceBudget = DocumentLifecycle.Estimate(request);
    }

    public string Id
    {
        get;
    }
    public string Action
    {
        get;
    }
    public JsonElement Params
    {
        get;
    }
    public string? IdempotencyKey
    {
        get;
    }
    public string? SourceJobId
    {
        get;
    }
    public string RequestSha256
    {
        get;
    }
    public string Status { get; internal set; } = "queued";
    public DateTimeOffset CreatedUtc
    {
        get;
    }
    public DateTimeOffset? StartedUtc
    {
        get; internal set;
    }
    public DateTimeOffset? CompletedUtc
    {
        get; internal set;
    }
    public object? Result
    {
        get; internal set;
    }
    public long ResultBytes
    {
        get; internal set;
    }
    public ApiError? Error
    {
        get; internal set;
    }
    public JobMessageDiagnostics? Messages
    {
        get; internal set;
    }
    /// <summary>Caller-facing warnings, e.g. an Altium build not yet confirmed by the behavioral canary.</summary>
    public string[]? Warnings
    {
        get; internal set;
    }
    public bool CancellationRequested
    {
        get; internal set;
    }
    public System.Collections.Concurrent.ConcurrentDictionary<string, double> TimingsMs { get; } = new(StringComparer.Ordinal);
    public JobResourceBudget ResourceBudget
    {
        get;
    }
    public object? LifecyclePreflight
    {
        get; internal set;
    }
    public object? LifecycleReport
    {
        get; internal set;
    }
    internal DocumentLease? DocumentLease
    {
        get; set;
    }
}

internal sealed record ApiError(string Code, string Message, object? Details = null);
internal sealed record EventRecord(long Sequence, DateTimeOffset TimestampUtc, string Kind, string? JobId, object Payload);
