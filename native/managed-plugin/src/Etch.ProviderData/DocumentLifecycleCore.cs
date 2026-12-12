using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Portable contract for one native job's document ownership and resource-budget reconciliation.</summary>
public static class DocumentLifecycleCore
{
    public const string Schema = "org.etch.document-lifecycle-report";
    public const string Version = "1.2.0";
    private const string DialogsVersion = "1.1.0";
    private const string LegacyVersion = "1.0.0";
    public static readonly string ProviderFingerprint = ProviderDocuments.QualifiedHash(new JsonObject
    {
        ["provider"] = "org.etch.document-lifecycle-core",
        ["version"] = Version,
        ["contract"] = "preflight-budget,native-document-ownership,deterministic-close,retained-operator-document,postflight-actuals,governed-dialogs-observed,blocking-dialogs-fail-closed,baseline-relative-memory-ceiling,portable-primary-hash"
    });
    private static readonly string DialogsProviderFingerprint = ProviderDocuments.QualifiedHash(new JsonObject
    {
        ["provider"] = "org.etch.document-lifecycle-core",
        ["version"] = DialogsVersion,
        ["contract"] = "preflight-budget,native-document-ownership,deterministic-close,retained-operator-document,postflight-actuals,governed-dialogs-observed,blocking-dialogs-fail-closed,portable-primary-hash"
    });
    private static readonly string LegacyProviderFingerprint = ProviderDocuments.QualifiedHash(new JsonObject
    {
        ["provider"] = "org.etch.document-lifecycle-core",
        ["version"] = LegacyVersion,
        ["contract"] = "preflight-budget,native-document-ownership,deterministic-close,retained-operator-document,postflight-actuals,portable-primary-hash"
    });

    public static JsonObject Stamp(JsonObject report)
    {
        report["schema"] = Schema;
        report["version"] = Version;
        report["provider_fingerprint"] = ProviderFingerprint;
        report["content_hash"] = ProviderDocuments.QualifiedHash(CanonicalPayload(report));
        return Verify(report);
    }

    public static JsonObject Verify(JsonObject report)
    {
        var version = Required(report, "version");
        if (Required(report, "schema") != Schema || version is not (Version or DialogsVersion or LegacyVersion))
            throw new InvalidDataException("unsupported document-lifecycle report schema/version");
        var expectedProvider = version switch { Version => ProviderFingerprint, DialogsVersion => DialogsProviderFingerprint, _ => LegacyProviderFingerprint };
        if (Required(report, "provider_fingerprint") != expectedProvider)
            throw new InvalidDataException("document-lifecycle provider fingerprint mismatch");
        var status = Required(report, "status");
        if (status is not ("passed" or "failed"))
            throw new InvalidDataException("document-lifecycle status must be passed or failed");
        var budget = Object(report, "budget");
        var actual = Object(report, "actual");
        Positive(budget, "memory_ceiling_bytes");
        Nonnegative(budget, "expected_document_count");
        Nonnegative(budget, "render_count");
        Nonnegative(budget, "estimated_native_passes");
        Nonnegative(actual, "initial_open_document_count");
        Nonnegative(actual, "job_opened_document_count");
        Nonnegative(actual, "peak_open_document_count_observed");
        Nonnegative(actual, "final_open_document_count");
        Nonnegative(actual, "peak_private_memory_bytes");
        Nonnegative(actual, "render_count");
        Nonnegative(actual, "native_passes");
        Nonnegative(actual, "closed_document_count");
        Nonnegative(actual, "retained_document_count");
        Nonnegative(actual, "unexpected_document_count");
        Nonnegative(actual, "modified_job_owned_count");
        if (version == Version)
            VerifyMemoryCeiling(report, budget, actual);
        Nonnegative(actual, "modal_incident_count");
        if (actual["blocking_modal_incident_count"] is not null)
            Nonnegative(actual, "blocking_modal_incident_count");
        var leases = report["leases"] as JsonArray ?? throw new InvalidDataException("document-lifecycle leases are required");
        foreach (var lease in leases.OfType<JsonObject>())
        {
            _ = Required(lease, "resource_hash");
            var ownership = Required(lease, "ownership");
            if (ownership is not ("operator-inherited" or "operator-released-closed" or "job-owned-closed" or "operator-retained" or "job-retained-native-dependency" or "job-retained-workspace" or "unexpected-closed" or "unexpected-blocked" or "stale" or OpenedModifiedDiscarded or "job-kept-open-for-next-queued-job" or PcbCloseDeferredOwnership))
                throw new InvalidDataException("unknown document ownership: " + ownership);
        }
        if (status == "passed")
        {
            var blockingDialogs = actual["blocking_modal_incident_count"] is null ? Int(actual, "modal_incident_count") : Int(actual, "blocking_modal_incident_count");
            if (Int(actual, "unexpected_document_count") != 0 || Int(actual, "modified_job_owned_count") != 0 || blockingDialogs != 0)
                throw new InvalidDataException("passed lifecycle report contains fail-closed health findings");
            if (leases.OfType<JsonObject>().Any(value => Required(value, "ownership") is "unexpected-blocked" or "stale"))
                throw new InvalidDataException("passed lifecycle report retains an unhealthy document lease");
            if (Long(actual, "peak_private_memory_bytes") > Long(budget, "memory_ceiling_bytes"))
                throw new InvalidDataException("passed lifecycle report exceeded its memory ceiling");
            if (Bool(budget, "large_job") && Long(actual, "job_opened_document_count") > Long(budget, "expected_document_count"))
                throw new InvalidDataException("passed lifecycle report exceeded its document budget");
            if (Bool(budget, "large_job") && (Long(actual, "render_count") != Long(budget, "render_count") || Long(actual, "native_passes") != Long(budget, "estimated_native_passes")))
                throw new InvalidDataException("passed lifecycle report did not reconcile render/native-pass budgets");
        }
        var supplied = Required(report, "content_hash");
        var actualHash = ProviderDocuments.QualifiedHash(CanonicalPayload(report));
        if (supplied != actualHash)
            throw new InvalidDataException($"document-lifecycle content hash mismatch: supplied={supplied} actual={actualHash}");
        return report;
    }

    /// <summary>PS-MEM-PEAK9: the one memory rule of writer and validator. C = min(K, max(cfg, B + H)); without a sampled
    /// open baseline B or with H = 0 (no measured headroom for the action) C = min(K, cfg) = cfg. K below cfg is rejected.</summary>
    public static long EffectiveMemoryCeiling(long configured, long? openBaseline, long headroom, long hardCap)
    {
        if (configured <= 0 || headroom < 0 || hardCap < configured || openBaseline < 0)
            throw new ArgumentOutOfRangeException(nameof(hardCap), "memory ceiling inputs must satisfy cfg > 0, H >= 0, B >= 0 and K >= cfg");
        var ceiling = openBaseline is long baseline && headroom > 0 ? Math.Max(configured, checked(baseline + headroom)) : configured;
        return Math.Min(ceiling, hardCap);
    }

    /// <summary>Over the effective ceiling C the lifecycle report is "failed" (MEMORY_BUDGET_EXCEEDED); at or under C it is not.</summary>
    public static bool MemoryBudgetExceeded(long peakPrivateMemory, long ceiling) => peakPrivateMemory > ceiling;

    /// <summary>PS-MEM-PEAK10 (c): code of the live abort. A private-memory sample over the hard cap K before the final
    /// save aborts the mutating action at its next native-pass boundary (507, byte-exact rollback).</summary>
    public const string HardCapAbortCode = "MEMORY_BUDGET_EXCEEDED_DURING_APPLY";

    /// <summary>PS-MEM-PEAK10 (c): a live sample over K (not over C: C governs the report, K the live abort).</summary>
    public static bool HardCapExceeded(long privateMemorySample, long hardCap) => privateMemorySample > hardCap;

    /// <summary>PS-MEM-PEAK11 (e): private memory at job end over the configured ceiling cfg is reported as an advisory
    /// (restart_policy.memory_restart_required); it does not force a restart and does not refuse the next job.</summary>
    public static bool MemoryRestartRequired(long endPrivateMemory, long configured) => endPrivateMemory > configured;

    /// <summary>PS-MEM-PEAK11 (e): private memory after the closes over the hard cap K arms the sticky refusal: the next
    /// lifecycle preflight refuses (MEMORY_RESTART_REQUIRED) until Altium is restarted, and restart_required is true.</summary>
    public static bool MemoryRestartArmed(long endPrivateMemory, long hardCap) => endPrivateMemory > hardCap;

    private static void VerifyMemoryCeiling(JsonObject report, JsonObject budget, JsonObject actual)
    {
        Positive(budget, "config_ceiling_bytes");
        Nonnegative(budget, "headroom_bytes");
        Positive(budget, "hard_cap_bytes");
        if (!budget.ContainsKey("open_baseline_bytes"))
            throw new InvalidDataException("open_baseline_bytes is required (null when not sampled)");
        var baseline = budget["open_baseline_bytes"] is null ? (long?)null : Long(budget, "open_baseline_bytes");
        long expected;
        try { expected = EffectiveMemoryCeiling(Long(budget, "config_ceiling_bytes"), baseline, Long(budget, "headroom_bytes"), Long(budget, "hard_cap_bytes")); }
        catch (ArgumentOutOfRangeException error) { throw new InvalidDataException("lifecycle memory budget: " + error.Message); }
        if (Long(budget, "memory_ceiling_bytes") != expected)
            throw new InvalidDataException($"memory_ceiling_bytes {Long(budget, "memory_ceiling_bytes")} does not follow from cfg/B/H/K ({expected})");
        var exceeded = MemoryBudgetExceeded(Long(actual, "peak_private_memory_bytes"), expected);
        var finding = (report["findings"] as JsonArray ?? throw new InvalidDataException("findings array is required"))
            .OfType<JsonObject>().Any(value => value["code"]?.GetValue<string>() == "MEMORY_BUDGET_EXCEEDED");
        if (finding != exceeded)
            throw new InvalidDataException($"MEMORY_BUDGET_EXCEEDED finding ({finding}) contradicts peak vs memory ceiling ({exceeded})");
        var hardCap = Long(budget, "hard_cap_bytes");
        foreach (var abort in ((JsonArray)report["findings"]!).OfType<JsonObject>().Where(value => value["code"]?.GetValue<string>() == HardCapAbortCode))
        {
            var sample = Long(abort, "actual");
            if (Long(abort, "maximum") != hardCap || !HardCapExceeded(sample, hardCap) || sample > Long(actual, "peak_private_memory_bytes")
                || report["status"]?.GetValue<string>() != "failed")
                throw new InvalidDataException($"{HardCapAbortCode} finding needs maximum = hard_cap_bytes, actual over it and at most the peak, and status failed");
        }
        var restart = report["restart_policy"] as JsonObject ?? throw new InvalidDataException("restart_policy object is required");
        if (restart["memory_restart_required"] is not JsonValue flag || !flag.TryGetValue<bool>(out var memoryRestart))
            throw new InvalidDataException("restart_policy.memory_restart_required (bool) is required");
        if (memoryRestart != MemoryRestartRequired(Long(restart, "end_private_memory_bytes"), Long(budget, "config_ceiling_bytes")))
            throw new InvalidDataException("restart_policy.memory_restart_required contradicts end_private_memory_bytes vs config_ceiling_bytes");
        if (restart["memory_restart_armed"] is not JsonValue armedFlag || !armedFlag.TryGetValue<bool>(out var armed))
            throw new InvalidDataException("restart_policy.memory_restart_armed (bool) is required");
        if (armed != MemoryRestartArmed(Long(restart, "end_private_memory_bytes"), hardCap))
            throw new InvalidDataException("restart_policy.memory_restart_armed contradicts end_private_memory_bytes vs hard_cap_bytes");
        if (armed && restart["restart_required"]?.GetValue<bool>() != true)
            throw new InvalidDataException("restart_policy.restart_required must be true when memory_restart_armed is");
    }

    /// <summary>Lease ownership of a job document that was modified only by opening and was closed without saving.</summary>
    public const string OpenedModifiedDiscarded = "job-owned-closed-opened-modified-unsaved";

    /// <summary>SCH-REFRESH-TITLE rule. Some sheets come up with Altium's modified flag set by the open itself, during the
    /// open or while Altium finishes loading after the action returned (nothing edited, nothing saved). Such a job
    /// document may be closed WITHOUT saving only when every condition holds: it was not open when the job began; the
    /// job's own open call recorded it (hashAtOpen is null for any other document), with the on-disk hash taken before that open and a read-only in-memory fingerprint taken right after it; the action is
    /// read-only in the catalogue (unknown actions count as mutating); the on-disk hash is still that recorded hash; and
    /// the in-memory fingerprint is unchanged (an operator edit during the job's message pump changes it). Anything else
    /// returns the reason and the document stays open and modified (MODIFIED_JOB_DOCUMENT_NOT_CLOSED).</summary>
    public static string? OpenedModifiedRefusal(bool openAtJobStart, bool? actionMutating, string? hashAtOpen, string? hashNow, string? fingerprintAtOpen = null, string? fingerprintNow = null)
    {
        if (openAtJobStart)
            return "open-at-job-start";
        if (actionMutating is not false)
            return actionMutating is null ? "action-not-in-catalogue" : "mutating-action";
        if (string.IsNullOrWhiteSpace(hashAtOpen))
            return "not-recorded-at-open";
        if (string.IsNullOrWhiteSpace(hashNow) || !string.Equals(hashAtOpen, hashNow, StringComparison.OrdinalIgnoreCase))
            return "file-hash-changed";
        if (string.IsNullOrWhiteSpace(fingerprintAtOpen) || string.IsNullOrWhiteSpace(fingerprintNow))
            return "in-memory-unverifiable";
        if (!string.Equals(fingerprintAtOpen, fingerprintNow, StringComparison.Ordinal))
            return "in-memory-changed";
        return null;
    }

    /// <summary>"sha256:hex" of a file, or null when it is missing, locked or unreadable (the caller then refuses).</summary>
    public static string? TryFileSha256(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>B8 rule. Altium marks an older-format .PrjPcb modified while it loads it (its project-file upgrade):
    /// nothing was edited and nothing was saved. A job that loads such a project may clear that flag WITHOUT saving
    /// only when every condition holds: the project was not loaded when the job's load call began (so no operator edit
    /// can be in memory), the flag is set right after the job's own load/open/compile step, and the file on disk is
    /// still byte-identical to the hash taken before that load. Anything else returns the reason and the flag stays, so
    /// close_project and the job lifecycle keep refusing real unsaved changes.</summary>
    public static string? ProjectLoadTransientRefusal(bool loadedBeforeJob, bool modified, string? hashBeforeLoad, string? hashNow)
    {
        if (!modified)
            return "not-modified";
        if (loadedBeforeJob)
            return "loaded-before-job";
        if (string.IsNullOrWhiteSpace(hashBeforeLoad))
            return "hash-unavailable";
        if (string.IsNullOrWhiteSpace(hashNow) || !string.Equals(hashBeforeLoad, hashNow, StringComparison.OrdinalIgnoreCase))
            return "file-hash-changed";
        return null;
    }

    /// <summary>B8 rule at the end of a job, for a .PrjPcb document the job brought up (it was not open at job start)
    /// that is now modified: close it WITHOUT saving only if ProjectLoadTransientRefusal allows it for the hash taken
    /// when the job resolved the project, and the in-memory project fingerprint (documents, parameters, variants,
    /// options) is unchanged since then, so an action's or operator's unsaved project change is never discarded.</summary>
    public static string? ProjectOpenedModifiedRefusal(string? hashAtLoad, string? hashNow, string? fingerprintAtLoad, string? fingerprintNow)
    {
        var refusal = ProjectLoadTransientRefusal(false, true, hashAtLoad, hashNow);
        if (refusal is not null)
            return refusal;
        if (string.IsNullOrWhiteSpace(fingerprintAtLoad) || string.IsNullOrWhiteSpace(fingerprintNow))
            return "in-memory-unverifiable";
        if (string.Equals(fingerprintAtLoad, fingerprintNow, StringComparison.Ordinal))
            return null;
        var changed = FingerprintChangedParts(fingerprintAtLoad, fingerprintNow);
        return changed.Length == 0 ? "in-memory-changed" : "in-memory-changed:" + string.Join(",", changed);
    }

    /// <summary>Names of the "name=hash" parts (separated by ';') that differ between two fingerprints.</summary>
    public static string[] FingerprintChangedParts(string before, string after)
    {
        static Dictionary<string, string> Parts(string value) => value.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2)).Where(pair => pair.Length == 2).GroupBy(pair => pair[0]).ToDictionary(group => group.Key, group => group.Last()[1]);
        var a = Parts(before);
        var b = Parts(after);
        // Short plain values (counts) are shown as before>after; hashes only by name.
        return a.Keys.Union(b.Keys).Where(key => !a.TryGetValue(key, out var x) || !b.TryGetValue(key, out var y) || x != y).Order(StringComparer.Ordinal)
            .Select(key => a.GetValueOrDefault(key) is { Length: <= 8 } x && b.GetValueOrDefault(key) is { Length: <= 8 } y ? $"{key}:{x}>{y}" : key).ToArray();
    }

    /// <summary>workspace.close_project refusal set: the modified project document itself (not a logical document) plus
    /// every modified open member, sorted; empty means the project may close.</summary>
    public static string[] ProjectCloseModified(string projectPath, bool projectModified, IEnumerable<(string Path, bool Modified)> members) =>
        (projectModified ? new[] { projectPath } : [])
            .Concat(members.Where(member => member.Modified).Select(member => member.Path))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public static JsonObject CanonicalPayload(JsonObject report)
    {
        var value = new JsonObject
        {
            ["schema"] = report["schema"]?.DeepClone(),
            ["version"] = report["version"]?.DeepClone(),
            ["provider_fingerprint"] = report["provider_fingerprint"]?.DeepClone(),
            ["status"] = report["status"]?.DeepClone(),
            ["action"] = report["action"]?.DeepClone(),
            ["worker"] = report["worker"]?.DeepClone(),
            ["budget"] = report["budget"]?.DeepClone(),
            ["actual"] = report["actual"]?.DeepClone(),
            ["leases"] = report["leases"]?.DeepClone(),
            ["findings"] = report["findings"]?.DeepClone(),
            ["restart_policy"] = report["restart_policy"]?.DeepClone()
        };
        RejectLocalMetadata(value, "$");
        return value;
    }

    private static void RejectLocalMetadata(JsonNode? value, string location)
    {
        if (value is JsonObject obj)
            foreach (var pair in obj)
            {
                var key = pair.Key.ToLowerInvariant();
                if (key.Contains("path", StringComparison.Ordinal) || key.Contains("host", StringComparison.Ordinal) || key.Contains("mtime", StringComparison.Ordinal) || key.Contains("process", StringComparison.Ordinal) || key.Contains("session", StringComparison.Ordinal) || key.Contains("address", StringComparison.Ordinal) || key.Contains("timestamp", StringComparison.Ordinal) || key.EndsWith("_utc", StringComparison.Ordinal))
                    throw new InvalidDataException($"machine-local field is forbidden in document-lifecycle canonical payload: {location}.{pair.Key}");
                RejectLocalMetadata(pair.Value, location + "." + pair.Key);
            }
        else if (value is JsonArray array)
            for (var index = 0; index < array.Count; index++)
                RejectLocalMetadata(array[index], location + "[" + index + "]");
    }

    private static JsonObject Object(JsonObject value, string name) => value[name] as JsonObject ?? throw new InvalidDataException(name + " object is required");
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } text ? text : throw new InvalidDataException(name + " is required");
    private static int Int(JsonObject value, string name) => checked((int)Long(value, name));
    private static long Long(JsonObject value, string name)
    {
        var node = value[name] as JsonValue ?? throw new InvalidDataException(name + " integer is required");
        if (node.TryGetValue<long>(out var wide))
            return wide;
        if (node.TryGetValue<int>(out var narrow))
            return narrow;
        throw new InvalidDataException(name + " integer is required");
    }
    private static bool Bool(JsonObject value, string name) => value[name]?.GetValue<bool>() ?? throw new InvalidDataException(name + " boolean is required");
    private static void Nonnegative(JsonObject value, string name)
    {
        if (Long(value, name) < 0)
            throw new InvalidDataException(name + " must be nonnegative");
    }
    private static void Positive(JsonObject value, string name)
    {
        if (Long(value, name) <= 0)
            throw new InvalidDataException(name + " must be positive");
    }

    /// <summary>Lower-case hex of a SHA-256 with an optional "sha256:" prefix stripped (trimmed); null when empty.</summary>
    public static string? NormalizeSha256(string? value)
    {
        var text = value?.Trim().ToLowerInvariant();
        if (text is not null && text.StartsWith("sha256:", StringComparison.Ordinal))
            text = text["sha256:".Length..];
        return string.IsNullOrEmpty(text) ? null : text;
    }

    /// <summary>Two SHA-256 values match after NormalizeSha256 on both sides (prefixed or not); a missing side never matches.</summary>
    public static bool Sha256Equal(string? left, string? right) =>
        NormalizeSha256(left) is { } normalized && normalized == NormalizeSha256(right);

    /// <summary>workspace.project_group.import/export switch the live workspace: the previous .DsnWrk closing and the
    /// new one staying open are expected, but only for the exact .DsnWrk paths the action reports in
    /// resource_actuals.document_paths; any other close/open stays a lifecycle finding.</summary>
    public static bool WorkspaceSwitchExpected(string? action, string? path, IEnumerable<string> reportedPaths) =>
        action is "workspace.project_group.import" or "workspace.project_group.export"
        && !string.IsNullOrWhiteSpace(path) && path.EndsWith(".DsnWrk", StringComparison.OrdinalIgnoreCase)
        && reportedPaths.Contains(path, StringComparer.OrdinalIgnoreCase);

    /// <summary>F17b: workspace.project_group.export's unsaved-document check ignores the current workspace file itself
    /// (open_project dirties it; the export writes it, so it is the export's subject, not an operator document). True only
    /// for a .DsnWrk document whose path equals the current workspace path (rooted: full path; the never-saved default
    /// group: its unrooted name), ordinal, case-insensitive; every other modified document still refuses.</summary>
    public static bool ExportWorkspaceSubject(string? documentPath, string? workspacePath)
    {
        if (string.IsNullOrWhiteSpace(documentPath) || string.IsNullOrWhiteSpace(workspacePath)
            || !documentPath.EndsWith(".DsnWrk", StringComparison.OrdinalIgnoreCase))
            return false;
        static string Normal(string value) => Path.IsPathFullyQualified(value) ? Path.GetFullPath(value) : value.Trim();
        return string.Equals(Normal(documentPath), Normal(workspacePath), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>workspace.project_group.import/export reopen a .DsnWrk with IWSM_Workspace.Import_FromFile, which closes
    /// the member documents open before the switch and the previous (possibly unsaved, unrooted) project group (F17).
    /// The action reports exactly those in resource_actuals.workspace_switch_released_paths; a closed document is an
    /// expected release only when its path is one of them (ordinal, case-insensitive); anything else stays a finding.</summary>
    public static bool WorkspaceSwitchReleased(string? action, string? path, IEnumerable<string> releasedPaths) =>
        action is "workspace.project_group.import" or "workspace.project_group.export"
        && !string.IsNullOrWhiteSpace(path)
        && releasedPaths.Contains(path, StringComparer.OrdinalIgnoreCase);

    /// <summary>Job end, per open document: an owned file-backed document may go to the queued-job handoff unless it is
    /// a recorded job open that is modified now (a recorded open that is still unmodified is kept like any owned one).</summary>
    public static bool HandoffCandidate(bool owned, bool recordedOpen, bool modifiedNow, bool fileBacked) =>
        owned && !(recordedOpen && modifiedNow) && fileBacked;

    /// <summary>Job end: a recorded job open that is modified now goes to the opened-modified rule (OpenedModifiedRefusal),
    /// whatever its flag was at open (Altium can raise the flag after the action returned).</summary>
    public static bool ToOpenedModifiedRule(bool recordedOpen, bool modifiedNow) => recordedOpen && modifiedNow;

    /// <summary>QFAULT4 lease ownership: a PcbDoc the job opened stays loaded because another PcbDoc is loaded.</summary>
    public const string PcbCloseDeferredOwnership = "job-deferred-pcb-close";
    /// <summary>QFAULT4 advisory finding and job-warning prefix for a deferred PcbDoc close (never fails the job).</summary>
    public const string PcbCloseDeferredCode = "PCB_CLOSE_DEFERRED";

    public static bool IsPcbDoc(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase);

    /// <summary>QFAULT4 close plan. Close = PcbDocs to close now; Defer = closing PcbDocs kept loaded; KeepDeferred =
    /// earlier deferred PcbDocs still deferred; DropModified / DropGone = earlier deferred PcbDocs etch forgets (modified
    /// since: never closed, reported; no longer loaded); Staying = the other loaded PcbDocs that force the deferral.</summary>
    public sealed record PcbClosePlan(string[] Close, string[] Defer, string[] KeepDeferred, string[] DropModified, string[] DropGone, string[] Staying);

    /// <summary>QFAULT4 (QFAULTDIAG2: closing a PcbDoc while another PcbDoc is loaded leaves that board stale). The
    /// PcbDocs to close (closing) and the earlier deferred ones that are still loaded and unmodified close together, but
    /// only when no other PcbDoc is loaded (an earlier deferred one modified since counts as another loaded PcbDoc);
    /// otherwise every one of them stays loaded. Other loaded documents are never touched. Paths compare
    /// case-insensitively; non-PcbDoc paths in closing are ignored.</summary>
    public static PcbClosePlan PlanPcbCloses(IEnumerable<string> closing, IEnumerable<string> deferred, IEnumerable<(string Path, bool Modified)> loaded)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var loadedMap = new Dictionary<string, bool>(comparer);
        foreach (var (path, modified) in loaded)
            if (!string.IsNullOrWhiteSpace(path))
                loadedMap[path] = loadedMap.TryGetValue(path, out var seen) ? seen || modified : modified;
        var closingSet = closing.Where(IsPcbDoc).Distinct(comparer).ToArray();
        var deferredSet = deferred.Where(IsPcbDoc).Distinct(comparer).Where(path => !closingSet.Contains(path, comparer)).ToArray();
        var gone = deferredSet.Where(path => !loadedMap.ContainsKey(path)).ToArray();
        var modifiedSince = deferredSet.Where(path => loadedMap.TryGetValue(path, out var modified) && modified).ToArray();
        var live = deferredSet.Where(path => loadedMap.TryGetValue(path, out var modified) && !modified).ToArray();
        var staying = loadedMap.Keys.Where(IsPcbDoc).Where(path => !closingSet.Contains(path, comparer) && !live.Contains(path, comparer))
            .OrderBy(path => path, comparer).ToArray();
        return staying.Length > 0
            ? new([], closingSet, live, modifiedSince, gone, staying)
            : new([.. closingSet, .. live], [], [], modifiedSince, gone, []);
    }
}
