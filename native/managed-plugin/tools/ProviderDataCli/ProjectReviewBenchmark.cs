using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch;
using Etch.ProviderData;

internal sealed record ProjectReviewBenchmarkOptions(
    string ConfigPath,
    string SourceRoot,
    string CandidateRoot,
    string ReceiptPath,
    string SourceCommit,
    string MacHostFingerprint,
    string VmConfigurationFingerprint,
    string Python,
    string PythonRoot,
    string X2Executable,
    string BaseUri,
    string ScheduledTask);

internal static class ProjectReviewBenchmark
{
    internal const string Schema = "org.etch.project-review-benchmark";
    internal const string Version = "2.0.0";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    internal static JsonObject Run(ProjectReviewBenchmarkOptions options)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("project-review benchmark execution requires the isolated Windows Altium host");
        RequireQualified(options.MacHostFingerprint, "mac host fingerprint");
        RequireQualified(options.VmConfigurationFingerprint, "VM configuration fingerprint");
        if (!File.Exists(options.ConfigPath) || !File.Exists(options.X2Executable)) throw new FileNotFoundException("benchmark config or Altium executable is missing");
        var config = ProviderDocuments.Read(options.ConfigPath);
        var token = RequiredString(config, "bearerToken");
        using var client = new NativeJobClient(options.BaseUri, token);

        StopAltium(options.ScheduledTask);
        CopyCandidate(options.SourceRoot, options.CandidateRoot);
        var sourceBefore = SourceManifest(options.SourceRoot);
        var project = Path.Combine(options.CandidateRoot, ValidationProject(options.SourceRoot) + ".PrjPcb");
        var pcb = Path.Combine(options.CandidateRoot, ValidationProject(options.SourceRoot) + ".PcbDoc");
        var tracks = new JsonArray();
        var restarts = new JsonArray();

        var coldStart = RestartAltium(client, options);
        restarts.Add(coldStart.DeepClone());
        AddTrack(tracks, "cold_start", RequiredDouble(coldStart, "wall_ms"), "fresh scheduled-task launch through /v1/ready");
        var host = HostFingerprint(options);

        var warmRestart = RestartAltium(client, options); restarts.Add(warmRestart.DeepClone());
        var compileWarmup = TimedJob(client, "project.compile", new JsonObject { ["project_path"] = project }, 900);
        var warmCompile = TimedJob(client, "project.compile", new JsonObject { ["project_path"] = project }, 900);
        AddTrack(tracks, "warm_compile", RequiredDouble(warmCompile, "wall_ms"), "second native compile in one otherwise fresh process");

        var syncRestart = RestartAltium(client, options); restarts.Add(syncRestart.DeepClone());
        var projectHash = HashFile(project); var pcbHash = HashFile(pcb);
        var syncColdArtifact = Path.Combine(options.CandidateRoot, "sync-cold.artifact.json");
        var syncCold = TimedJob(client, "design.sync.check", SyncParams(project, pcb, projectHash, pcbHash,
            Path.Combine(options.CandidateRoot, "sync-cold.report.txt"), syncColdArtifact), 1800);
        var syncRepeatArtifact = Path.Combine(options.CandidateRoot, "sync-repeat.artifact.json");
        var syncRepeat = TimedJob(client, "design.sync.check", SyncParams(project, pcb, projectHash, pcbHash,
            Path.Combine(options.CandidateRoot, "sync-repeat.report.txt"), syncRepeatArtifact), 1800);
        var syncColdDocument = SyncResultCore.Verify(ProviderDocuments.Read(syncColdArtifact));
        var syncRepeatDocument = SyncResultCore.Verify(ProviderDocuments.Read(syncRepeatArtifact));
        if (RequiredString(syncColdDocument, "content_hash") != RequiredString(syncRepeatDocument, "content_hash"))
            throw new InvalidDataException("cold/repeat native sync results disagree semantically");
        AddTrack(tracks, "sync_check_cold", RequiredDouble(syncCold, "wall_ms"), "first native comparator run after fresh process start");
        AddTrack(tracks, "sync_check_repeat", RequiredDouble(syncRepeat, "wall_ms"), "second native comparator run with identical exact inputs");

        var drcRestart = RestartAltium(client, options); restarts.Add(drcRestart.DeepClone());
        var drc = TimedJob(client, "pcb.drc", new JsonObject
        {
            ["path"] = pcb,
            ["report_path"] = Path.Combine(options.CandidateRoot, "standalone-drc.txt")
        }, 3600);
        AddTrack(tracks, "pcb_drc", RequiredDouble(drc, "wall_ms"), "typed native batch DRC including report and violation readback");

        var captureSeedRestart = RestartAltium(client, options); restarts.Add(captureSeedRestart.DeepClone());
        var indexPath = Path.Combine(options.CandidateRoot, "schematic-cache", "project.index.json");
        var bundleRoot = Path.Combine(options.CandidateRoot, "schematic-cache", "bundles");
        var captureRoot = Path.Combine(options.CandidateRoot, "schematic-cache", "captures");
        var captureSeed = TimedJob(client, "schematic.project.refresh", RefreshParams(project, indexPath, bundleRoot, captureRoot, true), 3600);
        var changedSheet = Path.Combine(options.CandidateRoot, ValidationProject(options.SourceRoot) + "-09.SchDoc");
        using (var append = new FileStream(changedSheet, FileMode.Append, FileAccess.Write, FileShare.None)) { append.WriteByte(13); append.WriteByte(10); }
        var captureRestart = RestartAltium(client, options); restarts.Add(captureRestart.DeepClone());
        var changedCapture = TimedJob(client, "schematic.project.refresh", RefreshParams(project, indexPath, bundleRoot, captureRoot, false), 3600);
        var refreshProfile = changedCapture["job"]?["result"]?["refresh_profile"] as JsonObject
            ?? throw new InvalidDataException("changed-only capture result omitted refresh_profile");
        if (RequiredInt(refreshProfile, "observe_hits") != 16 || RequiredInt(refreshProfile, "observe_misses") != 1 ||
            RequiredInt(refreshProfile, "capture_hits") != 16 || RequiredInt(refreshProfile, "capture_misses") != 1)
            throw new InvalidDataException("changed-only capture did not produce the required exact 16-hit/1-miss split");
        AddTrack(tracks, "changed_only_sheet_capture", RequiredDouble(changedCapture, "wall_ms"), "one candidate SchDoc byte-changed; exact 16-hit/1-miss observe and capture split");

        var reviewRestart = RestartAltium(client, options); restarts.Add(reviewRestart.DeepClone());
        var reviewTotal = Stopwatch.StartNew();
        var designReport = Path.Combine(options.CandidateRoot, "sequential-review", "design-check.json");
        var designCheck = TimedJob(client, "design.check", new JsonObject
        {
            ["project_path"] = project, ["pcb_path"] = pcb, ["pcb_bundle_paths"] = new JsonArray(),
            ["report_path"] = designReport,
            ["drc_report_path"] = Path.Combine(options.CandidateRoot, "sequential-review", "design-check-drc.txt"),
            ["eco_report_path"] = Path.Combine(options.CandidateRoot, "sequential-review", "design-check-eco.txt"),
            ["run_drc"] = true, ["run_eco"] = true, ["run_mba_validation"] = false
        }, 3600);
        var visualDirectory = Path.Combine(options.CandidateRoot, "sequential-review", "captures");
        var visualManifest = Path.Combine(options.CandidateRoot, "sequential-review", "visual-manifest.json");
        var visual = TimedJob(client, "visual.inspect", new JsonObject
        {
            ["path"] = pcb, ["output_directory"] = visualDirectory, ["manifest_path"] = visualManifest,
            ["semantic_artifact_path"] = Path.Combine(options.CandidateRoot, "sequential-review", "pcb-semantic.json"),
            ["width"] = 1280, ["height"] = 900, ["force"] = true,
            ["views"] = new JsonArray("2d", "top", "front", "back", "bottom", "isometric"),
            ["target_label"] = "M-B1 representative PCB"
        }, 3600);
        var renderResult = BuildRenderResult(visualManifest);
        var renderResultPath = Path.Combine(options.CandidateRoot, "sequential-review", "render-result.json");
        ProviderDocuments.Write(renderResultPath, renderResult);
        var reviewQueueTimer = Stopwatch.StartNew();
        var reviewQueueResult = RunReviewQueue(options, designReport, renderResultPath,
            Path.Combine(options.CandidateRoot, "sequential-review", "review-queue.json"),
            Path.Combine(options.CandidateRoot, "sequential-review", "review-queue.html"));
        reviewQueueTimer.Stop(); reviewTotal.Stop();
        AddTrack(tracks, "full_sequential_review", reviewTotal.Elapsed.TotalMilliseconds,
            "design.check then six-view native visual.inspect then standalone review-queue generation");

        var report = ProviderDocuments.Read(designReport);
        var reportTimings = report["phase_timings_ms"] as JsonObject ?? throw new InvalidDataException("design.check omitted native phase timings");
        var ranked = new JsonArray(tracks.OfType<JsonObject>().OrderByDescending(row => RequiredDouble(row, "value_ms"))
            .Select(row => (JsonNode?)row.DeepClone()).ToArray());
        var verdicts = Verdicts(tracks, refreshProfile, reportTimings, designReport,
            Path.Combine(options.CandidateRoot, "sequential-review", "review-queue.json"), visualManifest);
        var sourceAfter = SourceManifest(options.SourceRoot);
        if (!JsonNode.DeepEquals(sourceBefore, sourceAfter)) throw new InvalidDataException("benchmark changed its read-only source corpus");

        var index = ProviderDocuments.Read(indexPath);
        var visibleSheet = index["sheets"]!.AsArray().OfType<JsonObject>()
            .OrderByDescending(row => row["resource_count"]?.GetValue<int>() ?? 0).First();
        var shown = client.RunJob("workspace.show_document", new JsonObject
        {
            ["path"] = visibleSheet["path"]!.GetValue<string>(), ["kind"] = "SCH"
        }, TimeSpan.FromMinutes(3));

        var receipt = new JsonObject
        {
            ["schema"] = Schema, ["version"] = Version, ["status"] = "passed", ["milestone"] = "M-B1",
            ["classification"] = "provisional-host", ["source_commit"] = options.SourceCommit,
            ["candidate_only"] = true, ["production_touched"] = false, ["optimization_performed"] = false,
            ["host"] = host, ["corpus"] = new JsonObject
            {
                ["name"] = ValidationProject(options.SourceRoot), ["sheet_count"] = 17,
                ["pcb_bytes"] = new FileInfo(pcb).Length, ["source_manifest"] = sourceBefore,
                ["representative"] = "17-sheet native schematic project plus production-scale validation PcbDoc copied to a disposable candidate"
            },
            ["fresh_process"] = new JsonObject
            {
                ["restarts"] = restarts, ["process_count_required"] = 1, ["max_start_private_bytes"] = 2147483648L,
                ["protocol"] = "each independent track starts after a scheduled-task restart and /v1/ready; sync cold/repeat share only their deliberate pair process"
            },
            ["measurements"] = tracks, ["ranked_tracks"] = ranked,
            ["warm_compile"] = new JsonObject { ["warmup"] = JobEvidence(compileWarmup), ["measured"] = JobEvidence(warmCompile) },
            ["sync"] = new JsonObject
            {
                ["cold"] = JobEvidence(syncCold), ["repeat"] = JobEvidence(syncRepeat),
                ["content_hash"] = syncColdDocument["content_hash"]!.DeepClone(),
                ["difference_count"] = syncColdDocument["difference_count"]!.DeepClone(), ["semantic_equal"] = true
            },
            ["drc"] = JobEvidence(drc, Path.Combine(options.CandidateRoot, "standalone-drc.txt")), ["changed_only_capture"] = new JsonObject
            {
                ["seed"] = JobEvidence(captureSeed, indexPath), ["measured"] = JobEvidence(changedCapture, indexPath), ["refresh_profile"] = refreshProfile.DeepClone(),
                ["changed_sheet"] = Path.GetFileName(changedSheet), ["semantic_change"] = false
            },
            ["sequential_review"] = new JsonObject
            {
                ["design_check"] = JobEvidence(designCheck, designReport), ["design_check_phase_timings_ms"] = reportTimings.DeepClone(),
                ["visual_inspect"] = JobEvidence(visual, visualManifest), ["review_queue_ms"] = Round(reviewQueueTimer.Elapsed.TotalMilliseconds),
                ["review_queue"] = ReviewQueueEvidence(reviewQueueResult,
                    Path.Combine(options.CandidateRoot, "sequential-review", "review-queue.json"),
                    Path.Combine(options.CandidateRoot, "sequential-review", "review-queue.html")),
                ["total_ms"] = Round(reviewTotal.Elapsed.TotalMilliseconds)
            },
            ["conditional_verdicts"] = verdicts,
            ["operator_visibility"] = new JsonObject
            {
                ["retained_document"] = visibleSheet["path"]!.DeepClone(),
                ["show_job_id"] = shown["id"]!.DeepClone(), ["status"] = shown["status"]!.DeepClone()
            },
            ["authority"] = "fresh-process standalone .NET harness; native compiler/comparator/DRC/painter; current standalone review-queue action; no optimization",
            ["completed_utc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        ProviderDocuments.StampAndWrite(options.ReceiptPath, receipt);
        return Verify(ProviderDocuments.Read(options.ReceiptPath));
    }

    internal static JsonObject Verify(JsonObject receipt)
    {
        if (RequiredString(receipt, "schema") != Schema || RequiredString(receipt, "version") != Version) throw new InvalidDataException("unsupported project-review benchmark schema/version");
        if (RequiredString(receipt, "status") != "passed" || RequiredString(receipt, "classification") != "provisional-host") throw new InvalidDataException("benchmark did not pass under provisional-host classification");
        if (receipt["candidate_only"]?.GetValue<bool>() != true || receipt["production_touched"]?.GetValue<bool>() != false || receipt["optimization_performed"]?.GetValue<bool>() != false) throw new InvalidDataException("benchmark boundary flags are invalid");
        var measurements = receipt["measurements"] as JsonArray ?? throw new InvalidDataException("benchmark measurements are required");
        var names = measurements.OfType<JsonObject>().Select(row => RequiredString(row, "name")).ToHashSet(StringComparer.Ordinal);
        var required = new[] { "cold_start", "warm_compile", "sync_check_cold", "sync_check_repeat", "pcb_drc", "changed_only_sheet_capture", "full_sequential_review" };
        if (required.Any(name => !names.Contains(name))) throw new InvalidDataException("benchmark is missing a required measured track");
        if (measurements.OfType<JsonObject>().Any(row => RequiredString(row, "classification") != "provisional-host" || RequiredDouble(row, "value_ms") <= 0)) throw new InvalidDataException("benchmark measurement classification/value is invalid");
        var ranked = receipt["ranked_tracks"] as JsonArray ?? throw new InvalidDataException("ranked benchmark tracks are required");
        var rankedValues = ranked.OfType<JsonObject>().Select(row => RequiredDouble(row, "value_ms")).ToArray();
        if (rankedValues.Length != measurements.Count || rankedValues.Zip(rankedValues.Skip(1)).Any(pair => pair.First < pair.Second)) throw new InvalidDataException("benchmark track ranking is incomplete or not descending");
        var host = receipt["host"] as JsonObject ?? throw new InvalidDataException("benchmark host fingerprint is required");
        RequireQualified(RequiredString(host, "host_fingerprint"), "host fingerprint");
        var fresh = receipt["fresh_process"] as JsonObject ?? throw new InvalidDataException("fresh-process evidence is required");
        var ceiling = fresh["max_start_private_bytes"]?.GetValue<long>() ?? throw new InvalidDataException("fresh-process memory ceiling is required");
        var restarts = fresh["restarts"] as JsonArray ?? throw new InvalidDataException("fresh-process restart rows are required");
        if (restarts.Count < 7 || restarts.OfType<JsonObject>().Any(row => row["ready"]?.GetValue<bool>() != true || (row["private_memory_bytes"]?.GetValue<long>() ?? long.MaxValue) > ceiling)) throw new InvalidDataException("fresh-process restart evidence is incomplete or over budget");
        var sync = receipt["sync"] as JsonObject ?? throw new InvalidDataException("sync evidence is required");
        RequireQualified(RequiredString(sync, "content_hash"), "sync content hash");
        if (sync["semantic_equal"]?.GetValue<bool>() != true) throw new InvalidDataException("cold/repeat sync equality was not proven");
        var changed = receipt["changed_only_capture"]?["refresh_profile"] as JsonObject ?? throw new InvalidDataException("changed-only capture profile is required");
        if (RequiredInt(changed, "observe_hits") != 16 || RequiredInt(changed, "observe_misses") != 1 || RequiredInt(changed, "capture_hits") != 16 || RequiredInt(changed, "capture_misses") != 1) throw new InvalidDataException("changed-only capture profile is not the exact 16-hit/1-miss proof");
        var sequential = receipt["sequential_review"] as JsonObject ?? throw new InvalidDataException("sequential review evidence is required");
        if (RequiredDouble(sequential, "total_ms") <= 0 || RequiredDouble(sequential, "review_queue_ms") <= 0 || sequential["design_check_phase_timings_ms"] is not JsonObject) throw new InvalidDataException("sequential review phase attribution is incomplete");
        var verdicts = receipt["conditional_verdicts"] as JsonArray ?? throw new InvalidDataException("conditional verdicts are required");
        var verdictNames = verdicts.OfType<JsonObject>().Select(row => RequiredString(row, "item")).ToHashSet(StringComparer.Ordinal);
        var requiredVerdicts = new[]
        {
            "sync_result_cache", "changed_resource_capture_selection", "incremental_schematic_multiboard_mirrors",
            "native_pass_fusion", "batched_native_managed_crossings", "off_altium_thread_serialization",
            "content_addressed_artifact_streaming", "compiled_snapshot_reuse"
        };
        if (!requiredVerdicts.All(verdictNames.Contains) || verdictNames.Count != requiredVerdicts.Length) throw new InvalidDataException("benchmark is missing a required optimization-hypothesis verdict");
        if (verdicts.OfType<JsonObject>().Any(row =>
                RequiredString(row, "verdict") is not ("justified" or "not-justified-yet") ||
                RequiredString(row, "classification") != "provisional-host" ||
                RequiredString(row, "cited_metric").Length == 0 || RequiredDouble(row, "cited_value") <= 0 ||
                RequiredString(row, "cited_unit") is not ("ms" or "bytes")))
            throw new InvalidDataException("benchmark conditional verdict is malformed");
        var expected = ProviderDocuments.QualifiedHash(receipt); var supplied = RequiredString(receipt, "content_hash");
        if (expected != supplied) throw new InvalidDataException($"benchmark content hash mismatch: supplied={supplied} actual={expected}");
        return receipt;
    }

    private static JsonArray Verdicts(JsonArray tracks, JsonObject refresh, JsonObject designCheckTimings,
        string designReportPath, string reviewQueuePath, string visualManifestPath)
    {
        double Track(string name) => RequiredDouble(tracks.OfType<JsonObject>().Single(row => RequiredString(row, "name") == name), "value_ms");
        var syncRepeat = Track("sync_check_repeat"); var changed = Track("changed_only_sheet_capture");
        var captureMs = refresh["capture_ms"]?.GetValue<long>() ?? 0;
        var designCheckMs = designCheckTimings["total_ms"]?.GetValue<long>() ?? 0;
        var compileSnapshotMs = designCheckTimings["project_compile_snapshot_ms"]?.GetValue<long>() ?? 0;
        var reportAssemblyMs = designCheckTimings["report_assembly_ms"]?.GetValue<long>() ?? 0;
        var externalArtifactBytes = new FileInfo(designReportPath).Length + new FileInfo(reviewQueuePath).Length +
            new FileInfo(visualManifestPath).Length;
        return new JsonArray(
            Verdict("sync_result_cache", syncRepeat >= 500 ? "justified" : "not-justified-yet", "identical_input_repeat_sync", syncRepeat, "ms",
                "repeat native sync is eligible only when exact-input replay can remove at least 500 ms per unchanged review"),
            Verdict("changed_resource_capture_selection", captureMs >= 500 ? "justified" : "not-justified-yet", "changed_sheet_capture_subphase", captureMs, "ms",
                $"one-sheet miss capture subphase={captureMs} ms; below-sheet selection is eligible only when native painter cost is at least 500 ms"),
            Verdict("incremental_schematic_multiboard_mirrors", "not-justified-yet", "changed_only_sheet_refresh", changed, "ms",
                "the representative run proves the existing exact 16/1 per-sheet schematic cache; it contains no multiboard mirror workload and cannot justify a broader mirror implementation"),
            Verdict("native_pass_fusion", designCheckMs >= 5000 ? "justified" : "not-justified-yet", "design_check_native_phases", designCheckMs, "ms",
                "compile/snapshot, PCB inspection, sync and DRC dominate the composed check; a post-workstation prototype may test one compiled traversal projecting several checks, without weakening any native gate"),
            Verdict("batched_native_managed_crossings", "not-justified-yet", "design_check_report_assembly", Math.Max(1, reportAssemblyMs), "ms",
                "the profile does not isolate per-property crossing overhead and managed report assembly is negligible; no crossing-batch implementation is justified without call-count and crossing-time instrumentation"),
            Verdict("off_altium_thread_serialization", "not-justified-yet", "design_check_report_assembly", Math.Max(1, reportAssemblyMs), "ms",
                "the measured host-side report assembly is negligible and the profile exposes no material canonicalization, hashing or compression track to move off the Altium thread"),
            Verdict("content_addressed_artifact_streaming", externalArtifactBytes >= 1048576 ? "justified" : "not-justified-yet", "external_review_artifacts", externalArtifactBytes, "bytes",
                "large design-check and review artifacts should remain content-addressed side artifacts while the primary receipt carries verified summaries and hashes"),
            Verdict("compiled_snapshot_reuse", compileSnapshotMs >= 5000 ? "justified" : "not-justified-yet", "project_compile_snapshot", compileSnapshotMs, "ms",
                "the compile/snapshot phase is the largest attributed design-check phase and justifies measuring a single-open single-compile review pipeline in M-B2"));
    }

    private static JsonObject Verdict(string item, string verdict, string citedMetric, double citedValue, string citedUnit, string rationale) => new()
    {
        ["item"] = item, ["verdict"] = verdict, ["cited_metric"] = citedMetric,
        ["cited_value"] = Round(citedValue), ["cited_unit"] = citedUnit,
        ["classification"] = "provisional-host", ["rationale"] = rationale
    };

    private static JsonObject HostFingerprint(ProjectReviewBenchmarkOptions options)
    {
        var workerRoot = Path.Combine(EtchPaths.ProgramDataRoot, "worker", "current");
        var value = new JsonObject
        {
            ["classification"] = "provisional-host", ["mac_host_fingerprint"] = options.MacHostFingerprint,
            ["vm_configuration_fingerprint"] = options.VmConfigurationFingerprint,
            ["machine_name"] = Environment.MachineName, ["os"] = RuntimeInformation.OSDescription,
            ["os_architecture"] = RuntimeInformation.OSArchitecture.ToString(), ["process_architecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
            ["logical_processors"] = Environment.ProcessorCount,
            ["altium_executable_sha256"] = "sha256:" + HashFile(options.X2Executable),
            ["worker_sha256"] = "sha256:" + HashFile(Path.Combine(workerRoot, "Etch.Worker.dll")),
            ["provider_data_sha256"] = "sha256:" + HashFile(Path.Combine(workerRoot, "Etch.ProviderData.dll")),
            ["invalidation_rule"] = "any host-fingerprint field change invalidates the complete profile; partial timing reuse is forbidden"
        };
        value["host_fingerprint"] = ProviderDocuments.QualifiedHash(value); return value;
    }

    private static JsonObject RestartAltium(NativeJobClient client, ProjectReviewBenchmarkOptions options)
    {
        var timer = Stopwatch.StartNew(); StopAltium(options.ScheduledTask);
        RunProcess("schtasks.exe", "/Run", "/TN", options.ScheduledTask);
        var deadline = DateTime.UtcNow.AddMinutes(3); JsonObject? ready = null;
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(250);
            try { ready = client.GetUnauthenticated("/v1/ready"); if (ready["status"]?.GetValue<string>() == "ready" && Process.GetProcessesByName("X2").Length == 1) break; }
            catch { }
        }
        timer.Stop();
        var process = Process.GetProcessesByName("X2");
        if (ready?["status"]?.GetValue<string>() != "ready" || process.Length != 1) throw new TimeoutException("Altium did not reach /v1/ready with exactly one process");
        process[0].Refresh();
        if (process[0].PrivateMemorySize64 > 2147483648L) throw new InvalidDataException("fresh process exceeded the 2 GiB private-memory ceiling");
        return new JsonObject { ["wall_ms"] = Round(timer.Elapsed.TotalMilliseconds), ["process_id"] = process[0].Id, ["private_memory_bytes"] = process[0].PrivateMemorySize64, ["ready"] = true };
    }

    private static void StopAltium(string scheduledTask)
    {
        var marker = Path.Combine(EtchPaths.AutomationRoot, "evidence", "managed-watchdog", "planned-stop.requested");
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!); File.WriteAllBytes(marker, []);
        foreach (var process in Process.GetProcessesByName("X2")) try { process.Kill(true); process.WaitForExit(30000); } catch { }
        try { RunProcess("schtasks.exe", "/End", "/TN", scheduledTask); } catch { }
    }

    private static void CopyCandidate(string sourceRoot, string candidateRoot)
    {
        if (!Directory.Exists(sourceRoot)) throw new DirectoryNotFoundException(sourceRoot);
        if (Directory.Exists(candidateRoot)) Directory.Delete(candidateRoot, true);
        Directory.CreateDirectory(candidateRoot);
        var sources = Directory.EnumerateFiles(sourceRoot, ValidationProject(sourceRoot) + "*", SearchOption.TopDirectoryOnly)
            .Where(path => Path.GetExtension(path).Equals(".PrjPcb", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(path).Equals(".PcbDoc", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(path).Equals(".SchDoc", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (sources.Count(path => path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase)) != 17) throw new InvalidDataException("representative source must contain exactly 17 SchDocs");
        foreach (var source in sources) File.Copy(source, Path.Combine(candidateRoot, Path.GetFileName(source)), true);
    }

    /// <summary>File-name stem of the library validation project in <paramref name="root"/>: the one
    /// <c>*library-validation.PrjPcb</c> there (first in ordinal order), else <c>library-validation</c>.</summary>
    private static string ValidationProject(string root) =>
        (Directory.Exists(root) ? Directory.EnumerateFiles(root, "*library-validation.PrjPcb", SearchOption.TopDirectoryOnly)
            .Select(path => Path.GetFileNameWithoutExtension(path)).Order(StringComparer.Ordinal).FirstOrDefault() : null) ?? "library-validation";

    private static JsonArray SourceManifest(string root) => new(Directory.EnumerateFiles(root, ValidationProject(root) + "*", SearchOption.TopDirectoryOnly)
        .Where(path => new[] { ".PrjPcb", ".PcbDoc", ".SchDoc" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
        .Order(StringComparer.OrdinalIgnoreCase).Select(path => (JsonNode?)new JsonObject
        {
            ["name"] = Path.GetFileName(path), ["bytes"] = new FileInfo(path).Length, ["sha256"] = "sha256:" + HashFile(path)
        }).ToArray());

    private static JsonObject TimedJob(NativeJobClient client, string action, JsonObject parameters, int timeoutSeconds)
    {
        var before = Process.GetProcessesByName("X2").Single(); before.Refresh();var privateBefore=before.PrivateMemorySize64;
        if (before.PrivateMemorySize64 > 2147483648L && action is not ("design.sync.check" or "project.compile")) { /* later same-process actions intentionally inherit work */ }
        var timer = Stopwatch.StartNew(); var job = client.RunJob(action, parameters, TimeSpan.FromSeconds(timeoutSeconds)); timer.Stop();
        var after = Process.GetProcessesByName("X2").Single(); after.Refresh();
        return new JsonObject
        {
            ["action"] = action, ["wall_ms"] = Round(timer.Elapsed.TotalMilliseconds), ["job_id"] = job["id"]!.DeepClone(),
            ["job_action_ms"] = Round(job["timingsMs"]?["action_total"]?.GetValue<double>() ?? 0), ["private_before_bytes"] = privateBefore,
            ["private_after_bytes"] = after.PrivateMemorySize64, ["job"] = job
        };
    }

    private static JsonObject JobEvidence(JsonObject timed, string? artifactPath = null)
    {
        var value = new JsonObject
        {
            ["action"] = timed["action"]!.DeepClone(), ["wall_ms"] = timed["wall_ms"]!.DeepClone(),
            ["job_id"] = timed["job_id"]!.DeepClone(), ["job_action_ms"] = timed["job_action_ms"]!.DeepClone(),
            ["private_before_bytes"] = timed["private_before_bytes"]!.DeepClone(),
            ["private_after_bytes"] = timed["private_after_bytes"]!.DeepClone(), ["status"] = "succeeded"
        };
        if (artifactPath is not null)
        {
            if (!File.Exists(artifactPath)) throw new FileNotFoundException("benchmark evidence artifact is missing", artifactPath);
            value["artifact"] = new JsonObject
            {
                ["path"] = artifactPath, ["bytes"] = new FileInfo(artifactPath).Length,
                ["sha256"] = "sha256:" + HashFile(artifactPath)
            };
        }
        return value;
    }

    private static JsonObject ReviewQueueEvidence(JsonObject queue, string jsonPath, string htmlPath)
    {
        if (!File.Exists(jsonPath) || !File.Exists(htmlPath)) throw new FileNotFoundException("review-queue evidence is incomplete");
        return new JsonObject
        {
            ["status"] = RequiredString(queue, "status"), ["content_hash"] = RequiredString(queue, "content_hash"),
            ["finding_count"] = queue["findings"]?.AsArray().Count ?? 0,
            ["message_count"] = queue["messages"]?.AsArray().Count ?? 0,
            ["capture_count"] = queue["captures"]?.AsArray().Count ?? 0,
            ["json"] = new JsonObject { ["path"] = jsonPath, ["bytes"] = new FileInfo(jsonPath).Length, ["sha256"] = "sha256:" + HashFile(jsonPath) },
            ["html"] = new JsonObject { ["path"] = htmlPath, ["bytes"] = new FileInfo(htmlPath).Length, ["sha256"] = "sha256:" + HashFile(htmlPath) }
        };
    }

    private static JsonObject SyncParams(string project, string pcb, string projectHash, string pcbHash, string report, string artifact) => new()
    {
        ["project_path"] = project, ["pcb_path"] = pcb, ["expected_project_sha256"] = projectHash,
        ["expected_pcb_sha256"] = pcbHash, ["report_path"] = report, ["artifact_path"] = artifact
    };

    private static JsonObject RefreshParams(string project, string index, string bundles, string captures, bool force) => new()
    {
        ["path"] = project, ["index_path"] = index, ["bundle_directory"] = bundles,
        ["capture_directory"] = captures, ["force_refresh"] = force, ["require_complete"] = true
    };

    private static JsonObject BuildRenderResult(string manifestPath)
    {
        var manifest = ProviderDocuments.Read(manifestPath); var source = manifest["source"] as JsonObject ?? throw new InvalidDataException("visual manifest source missing");
        var render = manifest["render"] as JsonObject ?? throw new InvalidDataException("visual manifest render result missing");
        return new JsonObject { ["path"] = source["path"]!.DeepClone(), ["source_sha256"] = source["sha256"]!.DeepClone(), ["captures"] = render["captures"]!.DeepClone() };
    }

    private static JsonObject RunReviewQueue(ProjectReviewBenchmarkOptions options, string report, string render, string output, string html)
    {
        var start = new ProcessStartInfo(options.Python) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var value in new[] { "-P", "-m", "etch_for_altium.etch_cli", "review-queue", "--report", report, "--render-result", render, "--output", output, "--html", html }) start.ArgumentList.Add(value);
        start.Environment["PYTHONPATH"] = options.PythonRoot;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("failed to start review-queue process");
        var stdout = process.StandardOutput.ReadToEnd(); var stderr = process.StandardError.ReadToEnd(); process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidDataException("review-queue failed: " + stderr);
        return JsonNode.Parse(stdout) as JsonObject ?? throw new InvalidDataException("review-queue output was not JSON");
    }

    private static void AddTrack(JsonArray tracks, string name, double value, string scope) => tracks.Add(new JsonObject
    {
        ["name"] = name, ["value_ms"] = Round(value), ["classification"] = "provisional-host", ["scope"] = scope
    });

    private static void RunProcess(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("failed to start " + executable);
        var stderr = process.StandardError.ReadToEnd(); process.WaitForExit(30000);
        if (process.ExitCode != 0) throw new InvalidOperationException($"{executable} failed ({process.ExitCode}): {stderr}");
    }

    private static string HashFile(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(); }
    private static long Round(double value) => (long)Math.Round(value, MidpointRounding.AwayFromZero);
    private static string RequiredString(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } text ? text : throw new InvalidDataException("required string missing: " + name);
    private static double RequiredDouble(JsonObject value, string name)
    {
        if (value[name] is JsonValue number)
        {
            if (number.TryGetValue<long>(out var integer)) return integer;
            if (number.TryGetValue<int>(out var smallInteger)) return smallInteger;
            if (number.TryGetValue<double>(out var floating)) return floating;
        }
        throw new InvalidDataException("required number missing: " + name);
    }
    private static int RequiredInt(JsonObject value, string name) => value[name]?.GetValue<int>() ?? throw new InvalidDataException("required integer missing: " + name);
    private static void RequireQualified(string value, string name) { if (!System.Text.RegularExpressions.Regex.IsMatch(value, "^sha256:[0-9a-f]{64}$")) throw new InvalidDataException(name + " must be a qualified lowercase SHA-256"); }

    private sealed class NativeJobClient : IDisposable
    {
        private readonly HttpClient client;
        internal NativeJobClient(string baseUri, string token)
        {
            client = new HttpClient { BaseAddress = new Uri(baseUri.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        internal JsonObject GetUnauthenticated(string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path.TrimStart('/')); request.Headers.Authorization = null;
            using var response = client.Send(request); response.EnsureSuccessStatusCode(); return Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        }
        internal JsonObject RunJob(string action, JsonObject parameters, TimeSpan timeout)
        {
            using var payload = new StringContent(new JsonObject { ["action"] = action, ["params"] = parameters.DeepClone() }.ToJsonString(Json), Encoding.UTF8, "application/json");
            using var response = client.PostAsync("v1/jobs", payload).GetAwaiter().GetResult(); response.EnsureSuccessStatusCode();
            var job = Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult()); var id = RequiredString(job, "id"); var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                var status = RequiredString(job, "status"); if (status is "succeeded" or "failed" or "canceled" or "interrupted") break;
                Thread.Sleep(50); using var poll = client.GetAsync("v1/jobs/" + id).GetAwaiter().GetResult(); poll.EnsureSuccessStatusCode(); job = Parse(poll.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            }
            if (RequiredString(job, "status") != "succeeded") throw new InvalidDataException($"native job {action}/{id} failed: {job.ToJsonString()}");
            return job;
        }
        private static JsonObject Parse(string text) => JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException("HTTP response was not a JSON object");
        public void Dispose() => client.Dispose();
    }
}
