using System.Text.Json;

namespace Etch.Plugin;

internal sealed record JobRequest(string Action, JsonElement Params, string? IdempotencyKey, SelfTestMarker? SelfTest = null);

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
        SelfTest = request.SelfTest;
    }

    /// <summary>`etch upgrade check` marker of this job (never journaled or replayed).</summary>
    internal SelfTestMarker? SelfTest { get; }

    /// <summary>The submitting request's X-Etch-Client header (access log only; never journaled).</summary>
    internal string? ClientHeader { get; set; }

    /// <summary>The submitting request's remote IP address (access log and the panel's client table only).</summary>
    internal string? RemoteAddress { get; set; }

    /// <summary>Progress of this job while it runs (created when it starts; the last state stays after it ends).</summary>
    internal JobProgressTracker? Progress { get; set; }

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
    private string _status = "queued";
    public string Status
    {
        get => _status;
        internal set
        {
            _status = value;
            Changes.Bump();
        }
    }

    /// <summary>Bumped on every status and progress change; the job stream and long poll wait on it.</summary>
    internal JobChangeSignal Changes { get; } = new();

    /// <summary>Coalescing key while this job is a queued leader other identical reads may join (null otherwise).</summary>
    internal string? CoalesceKey { get; set; }

    /// <summary>The leader whose single run answers this job (a coalesced follower is never queued itself).</summary>
    internal string? CoalescedWith { get; set; }

    /// <summary>Followers that share this job's run (guarded by locking the list).</summary>
    internal List<ManagedJob> Followers { get; } = [];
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
    /// <summary>DIRTYFIX6E: the pre-job held-release ledger walk (ledger files, per-entry outcome); null = no ledger read.</summary>
    public object? HeldRelease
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

/// <summary>An error reply body. <c>http_status</c> (OBS1): the HTTP status the bridge answers this error with on a
/// synchronous reply; on a job record, the status the failing action raised (an <see cref="ApiException"/>), null
/// when the failure carried none (a non-API exception). Omitted when null, so older readers see the same body.</summary>
internal sealed record ApiError(string Code, string Message, object? Details = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("http_status"),
               System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? HttpStatus = null);
internal sealed record EventRecord(long Sequence, DateTimeOffset TimestampUtc, string Kind, string? JobId, object Payload);
