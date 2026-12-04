using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>
/// Deterministic, Altium-free release evidence planning and replay.
/// Native acquisition remains an in-Altium concern; this core selects and
/// verifies the smallest review delta without weakening any producer gate.
/// </summary>
public static class EvidenceCore
{
    public const string Version = "1.0.0";
    public const int DefaultMaximumFiles = 500;
    public const long DefaultMaximumBytes = 12 * 1024 * 1024;
    private const string ReviewManifestHashContract =
        "sha256(canonical JSON of sorted path/sha256/bytes rows; manifest.json excluded; no mtimes or host paths)";

    public static JsonObject Plan(string baselineDirectory, string pcbStatePath,
        string schStatePath, int controlCount)
    {
        if (controlCount < 10)
            throw new InvalidDataException("control-count must be at least 10");
        var baseline = Path.GetFullPath(baselineDirectory);
        var current = new List<ResourceRow>();
        current.AddRange(ReadResources(pcbStatePath, "footprint"));
        current.AddRange(ReadResources(schStatePath, "symbol"));
        var prior = ReadBaselineResources(baseline);
        var currentByAddress = current.ToDictionary(row => row.Address, StringComparer.Ordinal);
        var changed = current.Where(row => !prior.TryGetValue(row.Address, out var before)
                || !string.Equals(before.SemanticHash, row.SemanticHash, StringComparison.Ordinal))
            .Select(row => row with { Reason = prior.ContainsKey(row.Address) ? "changed" : "created" })
            .ToList();
        changed.AddRange(prior.Values.Where(row => !currentByAddress.ContainsKey(row.Address))
            .Select(row => row with { Reason = "deleted", SemanticHash = "" }));

        var pcbDocument = VerifiedDocument(pcbStatePath, "PcbLib state");
        var schDocument = VerifiedDocument(schStatePath, "SchLib state");
        var seedDocument = new JsonObject
        {
            ["pcblib"] = pcbDocument["content_hash"]?.DeepClone()
                ?? ProviderDocuments.QualifiedHash(pcbDocument),
            ["schlib"] = schDocument["content_hash"]?.DeepClone()
                ?? ProviderDocuments.QualifiedHash(schDocument),
        };
        var seed = ProviderDocuments.QualifiedHash(seedDocument);
        var changedAddresses = changed.Select(row => row.Address).ToHashSet(StringComparer.Ordinal);
        var unchanged = current.Where(row => !changedAddresses.Contains(row.Address)).ToList();
        if (unchanged.Count < controlCount)
            throw new InvalidDataException($"Only {unchanged.Count} unchanged resources exist; {controlCount} controls required");
        var controls = unchanged.OrderBy(row => SelectionHash(seed, row.Address), StringComparer.Ordinal)
            .ThenBy(row => row.Address, StringComparer.Ordinal).Take(controlCount)
            .Select(row => row with { Reason = "control" }).ToList();
        var selected = changed.Where(row => row.Reason != "deleted").Concat(controls)
            .OrderBy(row => row.Address, StringComparer.Ordinal).ToArray();
        var skipped = unchanged.Count - controls.Count;

        JsonObject Row(ResourceRow row) => new()
        {
            ["address"] = row.Address,
            ["kind"] = row.Kind,
            ["name"] = row.Name,
            ["reason"] = row.Reason,
            ["current_semantic_hash"] = EmptyToNull(row.SemanticHash),
            ["baseline_semantic_hash"] = prior.TryGetValue(row.Address, out var before)
                ? before.SemanticHash : null,
        };
        var result = new JsonObject
        {
            ["schema"] = "org.etch.evidence-render-plan",
            ["version"] = Version,
            ["baseline_bundle"] = BundleIdentity(baseline),
            ["selection_seed"] = seed,
            ["current"] = new JsonObject
            {
                ["pcblib_state"] = QualifiedFileHash(pcbStatePath),
                ["schlib_state"] = QualifiedFileHash(schStatePath),
            },
            ["changed"] = new JsonArray(changed.OrderBy(row => row.Address, StringComparer.Ordinal)
                .Select(row => (JsonNode?)Row(row)).ToArray()),
            ["controls"] = new JsonArray(controls.OrderBy(row => row.Address, StringComparer.Ordinal)
                .Select(row => (JsonNode?)Row(row)).ToArray()),
            ["selected"] = new JsonArray(selected.Select(row => (JsonNode?)Row(row)).ToArray()),
            ["summary"] = new JsonObject
            {
                ["changed_count"] = changed.Count,
                ["control_count"] = controls.Count,
                ["selected_count"] = selected.Length,
                ["skipped_count"] = skipped,
            },
            ["render_requests"] = new JsonObject
            {
                ["PcbLib"] = new JsonObject
                {
                    ["components"] = new JsonArray(selected.Where(row => row.Kind == "footprint")
                        .Select(row => (JsonNode?)row.Name).ToArray()),
                    ["views"] = new JsonArray("2d", "top", "bottom", "front", "back", "left", "right", "isometric"),
                    ["orthographic"] = true,
                },
                ["SchLib"] = new JsonObject
                {
                    ["components"] = new JsonArray(selected.Where(row => row.Kind == "symbol")
                        .Select(row => (JsonNode?)row.Name).ToArray()),
                },
            },
            ["host_contract"] = new JsonObject
            {
                ["process_priority"] = "low",
                ["maximum_logical_cpus"] = 3,
                ["maximum_parallel_render_workers"] = 1,
                ["receipt_required_fields"] = new JsonArray("process_id", "priority_class", "affinity_mask", "logical_cpu_count"),
            },
        };
        result["content_hash"] = ProviderDocuments.QualifiedHash(result);
        return result;
    }

    public static JsonObject Build(string requestPath, string outputDirectory)
    {
        var request = ProviderDocuments.Read(requestPath);
        var plan = VerifiedDocument(RequiredString(request, "plan_path"), "evidence render plan");
        if (plan["schema"]?.GetValue<string>() != "org.etch.evidence-render-plan")
            throw new InvalidDataException("request plan is not an evidence render plan");
        var output = Path.GetFullPath(outputDirectory);
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
            throw new InvalidDataException($"Refusing to overwrite non-empty candidate evidence: {output}");
        Directory.CreateDirectory(output);
        var review = Path.Combine(output, "review-bundle");
        Directory.CreateDirectory(review);
        var baseline = Path.GetFullPath(RequiredString(request, "baseline_bundle_path"));
        var full = Path.GetFullPath(RequiredString(request, "full_bundle_path"));
        var baselineIdentity = BundleIdentity(baseline);
        var fullIdentity = BundleIdentity(full);
        RequireHash(plan["baseline_bundle"]?["content_hash"]?.GetValue<string>(),
            baselineIdentity["content_hash"]?.GetValue<string>(), "baseline bundle changed after render planning");

        var selected = plan["selected"]?.AsArray().OfType<JsonObject>().ToArray()
            ?? throw new InvalidDataException("render plan selected array is required");
        var changed = plan["changed"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
        var materializedChanges = changed.Where(row => row["reason"]?.GetValue<string>() != "deleted").ToArray();
        var controls = plan["controls"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
        var selectedPrefixes = selected.ToDictionary(
            row => SafeName(RequiredString(row, "name")), row => RequiredString(row, "reason"), StringComparer.Ordinal);

        foreach (var row in selected)
        {
            var kind = RequiredString(row, "kind") == "footprint" ? "footprints" : "symbols";
            var path = Path.Combine(full, "native-ir", kind, SafeName(RequiredString(row, "name")) + ".json");
            var fullResource = ProviderDocuments.Read(path);
            var fullHash = ProviderDocuments.QualifiedHash(fullResource["spec"]
                ?? throw new InvalidDataException($"Full-bundle resource has no spec: {path}"));
            RequireHash(RequiredString(row, "current_semantic_hash"), fullHash,
                $"Full-bundle resource does not match planned current state: {RequiredString(row, "address")}");
        }

        foreach (var row in materializedChanges)
        {
            var kind = RequiredString(row, "kind") == "footprint" ? "footprints" : "symbols";
            var name = SafeName(RequiredString(row, "name"));
            var source = Path.Combine(full, "native-ir", kind, name + ".json");
            ProviderDocuments.WriteCompact(Path.Combine(review, "native-ir", kind, name + ".json"),
                ProviderDocuments.Read(source));
        }

        var copiedRenders = new JsonArray();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(full, "renders"), "*", SearchOption.AllDirectories)
                     .Where(IsVisualRender).Order(StringComparer.Ordinal))
        {
            var file = Path.GetFileName(path);
            var match = selectedPrefixes.Keys.FirstOrDefault(prefix => file.StartsWith(prefix + "--", StringComparison.Ordinal));
            if (match is null)
                continue;
            var relative = Path.GetRelativePath(full, path);
            var destination = Path.Combine(review, relative);
            CopyRequired(path, destination);
            copiedRenders.Add(new JsonObject
            {
                ["path"] = Forward(relative),
                ["sha256"] = QualifiedFileHash(destination),
                ["reason"] = selectedPrefixes[match],
            });
        }
        foreach (var row in selected)
        {
            var prefix = SafeName(RequiredString(row, "name")) + "--";
            if (!copiedRenders.OfType<JsonObject>().Any(render => Path.GetFileName(RequiredString(render, "path")).StartsWith(prefix, StringComparison.Ordinal)))
                throw new InvalidDataException($"No render found for selected resource {RequiredString(row, "address")}");
        }

        var driftRows = new JsonArray();
        foreach (var row in controls)
        {
            var prefix = SafeName(RequiredString(row, "name")) + "--";
            var currentFiles = Directory.EnumerateFiles(Path.Combine(full, "renders"), prefix + "*", SearchOption.AllDirectories)
                .Where(IsVisualRender).Order(StringComparer.Ordinal).ToArray();
            if (currentFiles.Length == 0)
                throw new InvalidDataException($"Control {RequiredString(row, "address")} has no renders");
            var currentRelative = currentFiles.Select(path => Forward(Path.GetRelativePath(full, path))).ToArray();
            var baselineFiles = Directory.EnumerateFiles(Path.Combine(baseline, "renders"), prefix + "*", SearchOption.AllDirectories)
                .Where(IsVisualRender).Order(StringComparer.Ordinal).ToArray();
            var baselineRelative = baselineFiles.Select(path => Forward(Path.GetRelativePath(baseline, path))).ToArray();
            if (!currentRelative.SequenceEqual(baselineRelative, StringComparer.Ordinal))
                throw new InvalidDataException($"Control render set drift: {RequiredString(row, "address")}; " +
                    $"baseline=[{string.Join(',', baselineRelative)}]; current=[{string.Join(',', currentRelative)}]");
            foreach (var currentPath in currentFiles)
            {
                var relative = Path.GetRelativePath(full, currentPath);
                var priorPath = Path.Combine(baseline, relative);
                if (!File.Exists(priorPath))
                    throw new InvalidDataException($"Control baseline render missing: {relative}");
                var currentHash = QualifiedFileHash(currentPath);
                var priorHash = QualifiedFileHash(priorPath);
                driftRows.Add(new JsonObject
                {
                    ["path"] = Forward(relative),
                    ["baseline_sha256"] = priorHash,
                    ["rerender_sha256"] = currentHash,
                    ["match"] = currentHash == priorHash
                });
                if (currentHash != priorHash)
                    throw new InvalidDataException($"Control render drift: {relative}");
            }
        }

        foreach (var artifact in request["artifacts"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var category = RequiredString(artifact, "category");
            if (category is not ("gates" or "governance" or "receipts" or "hashes"))
                throw new InvalidDataException($"Evidence category is not commit-allowlisted: {category}");
            var source = RequiredString(artifact, "path");
            var name = RequiredString(artifact, "name");
            CopyRequired(source, Path.Combine(review, category, name));
        }
        foreach (var approval in request["approvals"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var source = RequiredString(approval, "path");
            var name = RequiredString(approval, "name");
            if (!name.Contains("approvals", StringComparison.OrdinalIgnoreCase)
                || !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(name) != name)
                throw new InvalidDataException($"Approval artifact must be a flat auto-discoverable *approvals*.json name: {name}");
            CopyRequired(source, Path.Combine(output, "operator-plans", name));
        }
        var gatesLockPath = RequiredString(request, "gates_lock_path");
        var gatesLock = VerifiedDocument(gatesLockPath, "gates lock");
        if (gatesLock["schema"]?.GetValue<string>() != "org.etch.evidence-gates-lock")
            throw new InvalidDataException("gates lock has the wrong schema");
        var sourceRevision = RequiredString(request, "source_revision");
        if (!Regex.IsMatch(sourceRevision, "^[0-9a-f]{40}$")
            || sourceRevision != RequiredString(gatesLock, "source_revision"))
            throw new InvalidDataException("build source_revision must be full and match gates lock");
        CopyRequired(gatesLockPath, Path.Combine(review, "gates.lock.json"));
        CopyRequired(RequiredString(request, "release_notes_path"), Path.Combine(output, "RELEASE-NOTES.md"));
        var hostExecution = VerifyHostExecution(request["host_execution"] as JsonObject
            ?? throw new InvalidDataException("host_execution is required"));

        var unchangedReferences = BaselineRenderReferences(baseline, selectedPrefixes.Keys.ToHashSet(StringComparer.Ordinal));
        var incremental = new JsonObject
        {
            ["schema"] = "org.etch.incremental-render-receipt",
            ["version"] = Version,
            ["plan_hash"] = plan["content_hash"]?.DeepClone(),
            ["baseline_bundle"] = baselineIdentity.DeepClone(),
            ["full_bundle"] = fullIdentity.DeepClone(),
            ["changed_count"] = changed.Length,
            ["deleted_count"] = changed.Count(row => row["reason"]?.GetValue<string>() == "deleted"),
            ["control_count"] = controls.Length,
            ["skipped_count"] = plan["summary"]?["skipped_count"]?.DeepClone(),
            ["copied_render_count"] = copiedRenders.Count,
            ["control_drift"] = driftRows,
            ["control_drift_clean"] = true,
            ["host_execution"] = hostExecution,
        };
        incremental["content_hash"] = ProviderDocuments.QualifiedHash(incremental);
        ProviderDocuments.Write(Path.Combine(review, "receipts", "incremental-renders.receipt.json"), incremental);

        var index = new JsonObject
        {
            ["schema"] = "org.etch.evidence-lean-index",
            ["version"] = Version,
            ["source_revision"] = sourceRevision,
            ["baseline_bundle"] = baselineIdentity.DeepClone(),
            ["full_bundle"] = fullIdentity.DeepClone(),
            ["full_bundle_uri"] = "etch-bundle://" + BareHash(RequiredString(fullIdentity, "content_hash")),
            ["changed_resources"] = new JsonArray(changed.Select(row => (JsonNode?)row.DeepClone()).ToArray()),
            ["control_resources"] = new JsonArray(controls.Select(row => (JsonNode?)row.DeepClone()).ToArray()),
            ["committed_renders"] = copiedRenders,
            ["unchanged_render_references"] = unchangedReferences,
        };
        index["content_hash"] = ProviderDocuments.QualifiedHash(index);
        ProviderDocuments.Write(Path.Combine(review, "index.json"), index);
        File.WriteAllText(Path.Combine(review, "overview.html"), Overview(index), new UTF8Encoding(false));

        var maximumFiles = request["budget"]?["maximum_files"]?.GetValue<int>() ?? DefaultMaximumFiles;
        var maximumBytes = request["budget"]?["maximum_bytes"]?.GetValue<long>() ?? DefaultMaximumBytes;
        var manifest = DirectoryManifest(review, ["manifest.json"]);
        manifest["baseline_bundle"] = baselineIdentity.DeepClone();
        manifest["full_bundle"] = fullIdentity.DeepClone();
        ProviderDocuments.Write(Path.Combine(review, "manifest.json"), manifest);
        var budget = BudgetReport(output, maximumFiles, maximumBytes);
        ProviderDocuments.Write(Path.Combine(output, "gates", "evidence-budget.json"), budget);
        if (budget["status"]?.GetValue<string>() != "passed")
            throw new InvalidDataException($"Committed evidence exceeds budget: {budget.ToJsonString()}");
        return manifest;
    }

    public static JsonObject BuildLock(string requestPath, string repoRoot)
    {
        var request = ProviderDocuments.Read(requestPath);
        var root = Path.GetFullPath(repoRoot);
        var sourceRevision = RequiredString(request, "source_revision");
        if (!Regex.IsMatch(sourceRevision, "^[0-9a-f]{40}$"))
            throw new InvalidDataException("source_revision must be a full lowercase git commit");
        var commands = new JsonArray();
        var independent = 0;
        var commandIds = new HashSet<string>(StringComparer.Ordinal);
        // Decision C: a lock names an allowed command template plus validated parameters, never a raw argv.
        var templates = EvidenceCommandTemplates.Load(root);
        foreach (var item in request["commands"]?.AsArray().OfType<JsonObject>()
                     ?? throw new InvalidDataException("commands array is required"))
        {
            var id = RequiredString(item, "id");
            if (!commandIds.Add(id))
                throw new InvalidDataException($"duplicate gate command id: {id}");
            var kind = RequiredString(item, "kind");
            if (kind == "independent-suite")
                independent++;
            JsonObject invocation;
            if (item["template"] is not null)
            {
                var templateId = item["template"]?.GetValue<string>() ?? throw new InvalidDataException("template must be a string");
                var parameters = item["parameters"] as JsonObject ?? new JsonObject();
                _ = EvidenceCommandTemplates.Build(templates, templateId, parameters);
                invocation = new JsonObject { ["template"] = templateId, ["parameters"] = parameters.DeepClone() };
            }
            else
            {
                var argv = item["argv"]?.AsArray().Select(node => node?.GetValue<string>()
                    ?? throw new InvalidDataException("argv strings are required")).ToArray()
                    ?? throw new InvalidDataException("argv or template is required");
                if (argv.Length == 0)
                    throw new InvalidDataException("argv cannot be empty");
                invocation = EvidenceCommandTemplates.Match(templates, argv);
            }
            var cwd = item["cwd"]?.GetValue<string>() ?? ".";
            if (cwd != ".")
                RejectUnsafeRelative(cwd);
            var inputs = new JsonArray();
            foreach (var input in item["inputs"]?.AsArray().Select(node => node!.GetValue<string>()) ?? [])
            {
                RejectUnsafeRelative(input);
                var path = Path.Combine(root, input);
                if (!File.Exists(path))
                    throw new FileNotFoundException("Lock input missing", path);
                inputs.Add(new JsonObject { ["path"] = Forward(input), ["sha256"] = QualifiedFileHash(path) });
            }
            var outputs = new JsonArray();
            foreach (var output in item["outputs"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                var actual = RequiredString(output, "actual");
                var expected = RequiredString(output, "expected");
                if (!actual.StartsWith("{output}/", StringComparison.Ordinal))
                    throw new InvalidDataException($"gate output must be rooted at {{output}}/: {actual}");
                RejectUnsafeRelative(expected);
                outputs.Add(new JsonObject { ["actual"] = actual, ["expected"] = Forward(expected) });
            }
            commands.Add(new JsonObject
            {
                ["id"] = id,
                ["kind"] = kind,
                ["template"] = invocation["template"]!.DeepClone(),
                ["parameters"] = invocation["parameters"]!.DeepClone(),
                ["cwd"] = cwd,
                ["inputs"] = inputs,
                ["outputs"] = outputs,
            });
        }
        if (independent != 1)
            throw new InvalidDataException("lock requires exactly one independent-suite command");
        var result = new JsonObject
        {
            ["schema"] = "org.etch.evidence-gates-lock",
            ["version"] = Version,
            ["source_revision"] = sourceRevision,
            ["commands"] = commands,
            ["tool_versions"] = new JsonObject
            {
                ["provider_data"] = typeof(EvidenceCore).Assembly.GetName().Version?.ToString() ?? "unknown",
                ["provider_data_sha256"] = QualifiedFileHash(typeof(EvidenceCore).Assembly.Location),
                ["dotnet"] = Environment.Version.ToString(),
                ["git"] = ToolVersion("git", "--version"),
                ["python"] = ToolVersion("python3", "--version"),
                ["declared"] = request["tool_versions"]?.DeepClone() ?? new JsonObject(),
            },
            ["contract"] = new JsonObject
            {
                ["shell"] = false,
                ["side_arguments"] = false,
                ["command_templates"] = true,
                ["fresh_clone"] = true,
                ["producer_output_diff"] = "byte-exact",
            },
        };
        result["content_hash"] = ProviderDocuments.QualifiedHash(result);
        return result;
    }

    /// <summary>
    /// The replay plan: verifies the lock, rebuilds every command from an allowed template (decision C) and
    /// returns the exact argv it would run. Nothing is cloned or executed.
    /// </summary>
    /// <summary>
    /// SEC-002 (accepted limit): the python-script and python-module templates run code from a fresh clone of the
    /// candidate's own repository; reproducing its evidence needs exactly that. The templates fix the program and
    /// the argv shape, not what the candidate's scripts do, so --execute is only safe on candidates you trust.
    /// </summary>
    public static string ReplayWarning(string repository) =>
        $"evidence replay --execute runs scripts from the candidate's own repository ({repository}); run it only on candidates you trust.";

    public static JsonObject PlanReplay(string candidateDirectory)
    {
        var context = PrepareReplay(candidateDirectory);
        return new JsonObject
        {
            ["schema"] = "org.etch.evidence-replay-plan",
            ["version"] = Version,
            ["status"] = "planned",
            ["executed"] = false,
            ["source_revision"] = context.SourceRevision,
            ["lock_hash"] = context.Lock["content_hash"]?.DeepClone(),
            ["repository"] = context.Repository,
            ["warning"] = ReplayWarning(context.Repository),
            ["commands"] = new JsonArray(context.Commands.Select(command => (JsonNode?)new JsonObject
            {
                ["id"] = command.Id,
                ["template"] = command.Template,
                ["argv"] = new JsonArray(command.Argv.Select(value => (JsonNode?)value).ToArray()),
                ["cwd"] = command.Cwd,
                ["display"] = EvidenceCommandTemplates.Describe(command.Argv)
            }).ToArray())
        };
    }

    private sealed record ReplayCommand(string Id, string Template, string[] Argv, string[] ScriptPaths, string Cwd, JsonObject Source);
    private sealed record ReplayContext(string Candidate, JsonObject Lock, string Repository, string SourceRevision, string Bundle,
        string Work, string ClonePath, string Generated, IReadOnlyList<ReplayCommand> Commands);

    private static ReplayContext PrepareReplay(string candidateDirectory)
    {
        var candidate = Path.GetFullPath(candidateDirectory);
        var lockPath = Path.Combine(candidate, "review-bundle", "gates.lock.json");
        if (!File.Exists(lockPath))
            lockPath = Path.Combine(candidate, "gates.lock.json");
        var gateLock = VerifiedDocument(lockPath, "gates lock");
        if (gateLock["schema"]?.GetValue<string>() != "org.etch.evidence-gates-lock")
            throw new InvalidDataException("candidate gates.lock.json has the wrong schema");
        var repository = GitTopLevel(candidate);
        _ = BundleIdentity(Path.Combine(candidate, "review-bundle"));
        var budget = BudgetReport(candidate, DefaultMaximumFiles, DefaultMaximumBytes);
        if (budget["status"]?.GetValue<string>() != "passed")
            throw new InvalidDataException("candidate evidence budget is not valid before replay");
        var sourceRevision = RequiredString(gateLock, "source_revision");
        if (!Regex.IsMatch(sourceRevision, "^[0-9a-f]{40}$"))
            throw new InvalidDataException("source_revision must be a full lowercase git commit");
        var bundle = ResolveReplayBundle(candidate);
        var lockHash = BareHash(RequiredString(gateLock, "content_hash"));
        var work = Path.Combine(Path.GetTempPath(), "etch-evidence-replay-" + lockHash[..16]);
        var clone = Path.Combine(work, "fresh-clone");
        var generated = Path.Combine(work, "outputs");
        if (!IsBelow(work, Path.GetFullPath(Path.GetTempPath()))
            || !Path.GetFileName(work).StartsWith("etch-evidence-replay-", StringComparison.Ordinal))
            throw new InvalidDataException($"Replay work path is outside the governed temporary root: {work}");
        var templates = EvidenceCommandTemplates.Load(candidate, repository);
        var roots = new Dictionary<string, string> { ["repo"] = clone, ["output"] = generated, ["candidate"] = candidate, ["bundle"] = bundle };
        var commands = new List<ReplayCommand>();
        foreach (var command in gateLock["commands"]!.AsArray().OfType<JsonObject>())
        {
            JsonObject invocation;
            if (command["template"] is not null)
                invocation = new JsonObject { ["template"] = command["template"]!.DeepClone(), ["parameters"] = (command["parameters"] as JsonObject ?? new JsonObject()).DeepClone() };
            else
                // A pre-template lock: its argv must match an allowed template, or replay refuses.
                invocation = EvidenceCommandTemplates.Match(templates, command["argv"]?.AsArray().Select(node => node?.GetValue<string>()
                    ?? throw new InvalidDataException("argv strings are required")).ToArray() ?? []);
            var templateId = invocation["template"]!.GetValue<string>();
            var raw = EvidenceCommandTemplates.Build(templates, templateId, invocation["parameters"]!.AsObject());
            var argv = raw.Select(value => Expand(value, clone, generated, candidate, bundle)).ToArray();
            for (var index = 0; index < raw.Length; index++)
                EvidenceCommandTemplates.RequireExpandedBelow(raw[index], argv[index], roots);
            var scripts = raw.Zip(argv).Where(pair => pair.First.StartsWith("{repo}/", StringComparison.Ordinal)).Select(pair => pair.Second).ToArray();
            var cwdText = RequiredString(command, "cwd");
            if (cwdText != ".")
                RejectUnsafeRelative(cwdText);
            var cwd = Path.GetFullPath(Path.Combine(clone, cwdText));
            if (!IsBelow(cwd, clone) && cwd != Path.GetFullPath(clone))
                throw new InvalidDataException($"replay cwd escaped the clone: {cwdText}");
            commands.Add(new ReplayCommand(RequiredString(command, "id"), templateId, argv, scripts, cwd, command));
        }
        return new ReplayContext(candidate, gateLock, repository, sourceRevision, bundle, work, clone, generated, commands);
    }

    public static JsonObject Replay(string candidateDirectory)
    {
        var context = PrepareReplay(candidateDirectory);
        var (candidate, gateLock, repository, sourceRevision, bundle) = (context.Candidate, context.Lock, context.Repository, context.SourceRevision, context.Bundle);
        var (work, clone, generated) = (context.Work, context.ClonePath, context.Generated);
        if (Directory.Exists(work))
            Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        var results = new JsonArray();
        var differences = new JsonArray();
        try
        {
            Run("git", ["clone", "--no-local", "--no-checkout", repository, clone], work,
                new Dictionary<string, string> { ["GIT_LFS_SKIP_SMUDGE"] = "1" });
            // Replay consumes repository source, never LFS payloads.  Disable
            // the filter-process explicitly as well as setting
            // GIT_LFS_SKIP_SMUDGE: an installed git-lfs can otherwise keep the
            // checkout blocked in its long-lived filter process even though
            // every payload is meant to remain a pointer.
            Run("git", ["-c", "filter.lfs.process=", "-c", "filter.lfs.smudge=",
                    "-c", "filter.lfs.required=false", "checkout", "--detach", sourceRevision], clone,
                new Dictionary<string, string> { ["GIT_LFS_SKIP_SMUDGE"] = "1" });
            foreach (var planned in context.Commands)
            {
                var command = planned.Source;
                foreach (var input in command["inputs"]!.AsArray().OfType<JsonObject>())
                {
                    var relative = RequiredString(input, "path");
                    RejectUnsafeRelative(relative);
                    var actual = QualifiedFileHash(Path.Combine(clone, relative));
                    RequireHash(RequiredString(input, "sha256"), actual, $"replay input changed: {relative}");
                }
                var argv = planned.Argv;
                var cwd = planned.Cwd;
                foreach (var script in planned.ScriptPaths)
                    if (File.Exists(script) && new FileInfo(script).LinkTarget is not null)
                        throw new InvalidDataException($"{EvidenceCommandTemplates.Code}: replay path is a link: {script}");
                var started = Stopwatch.StartNew();
                var process = Run(argv[0], argv.Skip(1).ToArray(), cwd,
                    new Dictionary<string, string> { ["PYTHONPATH"] = Path.Combine(clone, "tools", "altium-automation", "src") });
                var outputRows = new JsonArray();
                foreach (var output in command["outputs"]!.AsArray().OfType<JsonObject>())
                {
                    var actualPath = Path.GetFullPath(Expand(RequiredString(output, "actual"), clone, generated, candidate, bundle));
                    if (!IsBelow(actualPath, generated))
                        throw new InvalidDataException($"replay output escaped output root: {actualPath}");
                    var expectedRelative = RequiredString(output, "expected");
                    RejectUnsafeRelative(expectedRelative);
                    var expectedPath = Path.GetFullPath(Path.Combine(candidate, expectedRelative));
                    if (!IsBelow(expectedPath, candidate))
                        throw new InvalidDataException($"expected output escaped candidate: {expectedPath}");
                    var same = File.Exists(actualPath) && File.Exists(expectedPath)
                        && QualifiedFileHash(actualPath) == QualifiedFileHash(expectedPath);
                    outputRows.Add(new JsonObject { ["actual"] = actualPath, ["expected"] = expectedPath, ["match"] = same });
                    if (!same)
                        differences.Add(new JsonObject
                        {
                            ["command"] = RequiredString(command, "id"),
                            ["actual"] = actualPath,
                            ["expected"] = expectedPath
                        });
                }
                results.Add(new JsonObject
                {
                    ["id"] = RequiredString(command, "id"),
                    ["exit_code"] = process.ExitCode,
                    ["elapsed_ms"] = started.ElapsedMilliseconds,
                    ["outputs"] = outputRows
                });
            }
            var core = new JsonObject
            {
                ["schema"] = "org.etch.evidence-replay-receipt",
                ["version"] = Version,
                ["status"] = differences.Count == 0 ? "passed" : "failed",
                ["source_revision"] = sourceRevision,
                ["lock_hash"] = gateLock["content_hash"]?.DeepClone(),
                ["fresh_clone"] = true,
                ["output_diff_empty"] = differences.Count == 0,
                ["commands"] = results,
                ["differences"] = differences,
            };
            core["content_hash"] = ProviderDocuments.QualifiedHash(core);
            core["advisory"] = new JsonObject { ["clone_path"] = clone, ["generated_output_path"] = generated };
            var receiptPath = Path.Combine(candidate, "receipts", "fresh-clone-replay.receipt.json");
            ProviderDocuments.Write(receiptPath, core);
            return core;
        }
        finally
        {
            // Keep the deterministic clone for the receipt's operator audit.
            // The next replay of this exact lock replaces only this same
            // content-addressed temporary path.
        }
    }

    public static JsonObject VerifyBudget(string candidateDirectory, int maximumFiles, long maximumBytes)
        => BudgetReport(Path.GetFullPath(candidateDirectory), maximumFiles, maximumBytes);

    public static JsonObject NormalizeReplayPaths(string inputPath, string repoRoot, string outputRoot)
    {
        var input = ProviderDocuments.Read(inputPath);
        var replacements = new List<(string Value, string Token)>();
        AddReplayRoot(replacements, repoRoot, "{repo}");
        AddReplayRoot(replacements, outputRoot, "{output}");
        var normalized = NormalizeReplayNode(input, replacements
            .DistinctBy(item => item.Value, StringComparer.Ordinal)
            .OrderByDescending(item => item.Value.Length).ToArray());
        return normalized as JsonObject
            ?? throw new InvalidDataException("Replay normalization requires a JSON object");
    }

    public static JsonObject RehydrateReview(string bundleDirectory, string outputDirectory)
    {
        var bundle = Path.GetFullPath(bundleDirectory);
        var identity = BundleIdentity(bundle);
        var source = Path.Combine(bundle, "replay-source");
        if (!Directory.Exists(source))
            throw new InvalidDataException("Full evidence bundle has no replay-source directory");
        var output = Path.GetFullPath(outputDirectory);
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
            throw new InvalidDataException($"Refusing to overwrite non-empty replay source: {output}");
        CopyDirectory(source, output);
        var review = Path.Combine(output, "review-bundle");
        if (!File.Exists(Path.Combine(review, "index.json")) || !Directory.Exists(Path.Combine(review, "native-ir")))
            throw new InvalidDataException("Rehydrated review source lacks index.json or native-ir");
        var receipt = new JsonObject
        {
            ["schema"] = "org.etch.evidence-review-rehydration",
            ["version"] = Version,
            ["status"] = "passed",
            ["bundle"] = identity.DeepClone(),
            ["review_file_count"] = Directory.EnumerateFiles(review, "*", SearchOption.AllDirectories).Count(),
            ["footprint_count"] = Directory.EnumerateFiles(Path.Combine(review, "native-ir", "footprints"), "*.json").Count(),
            ["symbol_count"] = Directory.EnumerateFiles(Path.Combine(review, "native-ir", "symbols"), "*.json").Count(),
        };
        receipt["content_hash"] = ProviderDocuments.QualifiedHash(receipt);
        ProviderDocuments.Write(Path.Combine(output, "rehydrate.receipt.json"), receipt);
        return receipt;
    }

    public static JsonObject RegisterBundle(string directory, string? pcbStatePath = null,
        string? schStatePath = null)
    {
        var root = Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        if (pcbStatePath is not null)
            MaterializeStateResources(pcbStatePath, root, "footprints", "PcbLib");
        if (schStatePath is not null)
            MaterializeStateResources(schStatePath, root, "symbols", "SchLib");
        var manifest = DirectoryManifest(root, ["manifest.json"]);
        ProviderDocuments.Write(Path.Combine(root, "manifest.json"), manifest);
        return manifest;
    }

    public static JsonObject MaterializeRenderRequests(string planPath, string baselineDirectory, string schStatePath,
        string pcbLibraryPath, string schLibraryPath, string outputDirectory,
        string parametersDirectory, int width = 1920, int height = 1200)
    {
        var plan = VerifiedDocument(planPath, "evidence render plan");
        if (plan["schema"]?.GetValue<string>() != "org.etch.evidence-render-plan")
            throw new InvalidDataException("Expected org.etch.evidence-render-plan");
        var baseline = Path.GetFullPath(baselineDirectory);
        RequireHash(plan["baseline_bundle"]?["content_hash"]?.GetValue<string>(),
            BundleIdentity(baseline)["content_hash"]?.GetValue<string>(), "render-request baseline changed after planning");
        var changedRows = plan["changed"]?.AsArray().OfType<JsonObject>().ToArray()
            ?? throw new InvalidDataException("Render plan has no changed array");
        var controlRows = plan["controls"]?.AsArray().OfType<JsonObject>().ToArray()
            ?? throw new InvalidDataException("Render plan has no controls array");
        var selectedRows = plan["selected"]?.AsArray().OfType<JsonObject>().ToArray()
            ?? throw new InvalidDataException("Render plan has no selected array");
        var changedPcbNames = changedRows.Where(row => RequiredString(row, "kind") == "footprint"
                && RequiredString(row, "reason") != "deleted")
            .Select(row => RequiredString(row, "name")).Order(StringComparer.Ordinal).ToList();
        var controlPcbNames = controlRows.Where(row => RequiredString(row, "kind") == "footprint")
            .Select(row => RequiredString(row, "name")).Order(StringComparer.Ordinal).ToList();
        var schNames = selectedRows.Where(row => RequiredString(row, "kind") == "symbol")
            .Select(row => RequiredString(row, "name")).Order(StringComparer.Ordinal).ToList();
        var state = VerifiedDocument(schStatePath, "SchLib state");
        var partCounts = (state["resources"]?.AsArray().OfType<JsonObject>()
                ?? throw new InvalidDataException("SchLib state has no resources array"))
            .ToDictionary(resource => RequiredString(resource, "name"),
                resource => resource["spec"]?["part_count"]?.GetValue<int>() ?? 1,
                StringComparer.Ordinal);
        var symbols = new JsonArray();
        foreach (var name in schNames)
        {
            if (!partCounts.TryGetValue(name, out var parts))
                throw new InvalidDataException($"Selected symbol is absent from SchLib state: {name}");
            symbols.Add(new JsonObject { ["name"] = name, ["parts"] = parts });
        }

        var root = Path.GetFullPath(outputDirectory);
        var parameters = Path.GetFullPath(parametersDirectory);
        Directory.CreateDirectory(parameters);
        var pcbOutput = Path.Combine(root, "footprints");
        var schOutput = Path.Combine(root, "symbols");
        Directory.CreateDirectory(pcbOutput);
        Directory.CreateDirectory(schOutput);
        var jobs = new List<(string Id, JsonObject Parameters)>();
        void AddPcbJobs(string id, IReadOnlyList<string> names, IReadOnlyList<string> views)
        {
            if (names.Count == 0)
                return;
            if (views.Contains("2d", StringComparer.Ordinal))
                jobs.Add((id + "-2d", new JsonObject
                {
                    ["path"] = Path.GetFullPath(pcbLibraryPath),
                    ["output_directory"] = pcbOutput,
                    ["views"] = new JsonArray("2d"),
                    ["components"] = ToArray(names),
                    ["width"] = width,
                    ["height"] = height,
                    ["force"] = true,
                    ["formats"] = new JsonArray("png", "ir")
                }));
            var threeDimensional = views.Where(view => view != "2d").ToList();
            if (threeDimensional.Count != 0)
                jobs.Add((id + "-3d", new JsonObject
                {
                    ["path"] = Path.GetFullPath(pcbLibraryPath),
                    ["output_directory"] = pcbOutput,
                    ["views"] = ToArray(threeDimensional),
                    ["components"] = ToArray(names),
                    ["width"] = width,
                    ["height"] = height,
                    ["force"] = true,
                    ["formats"] = new JsonArray("png")
                }));
        }
        AddPcbJobs("pcblib-changed", changedPcbNames,
            ["2d", "top", "bottom", "front", "back", "left", "right", "isometric"]);
        var viewOrder = new[] { "2d", "top", "bottom", "front", "back", "left", "right", "isometric" };
        var controlProfiles = controlPcbNames.GroupBy(name => string.Join('\n', BaselineViews(baseline, name, viewOrder)),
            StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal).ToArray();
        for (var index = 0; index < controlProfiles.Length; index++)
            AddPcbJobs("pcblib-controls-" + (index + 1), controlProfiles[index].Order(StringComparer.Ordinal).ToList(),
                controlProfiles[index].Key.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        jobs.Add(("schlib", new JsonObject
        {
            ["path"] = Path.GetFullPath(schLibraryPath),
            ["output_directory"] = schOutput,
            ["symbols"] = symbols,
            ["width"] = width,
            ["height"] = height,
            ["force"] = true,
            ["formats"] = new JsonArray("png", "emf")
        }));
        var rows = new JsonArray();
        foreach (var job in jobs)
        {
            var path = Path.Combine(parameters, job.Id + ".params.json");
            ProviderDocuments.Write(path, job.Parameters);
            rows.Add(new JsonObject
            {
                ["id"] = job.Id,
                ["action"] = "render.library",
                ["parameters_path"] = path,
                ["parameters_sha256"] = QualifiedFileHash(path)
            });
        }
        var result = new JsonObject
        {
            ["schema"] = "org.etch.evidence-render-requests",
            ["version"] = "1.0.0",
            ["plan_hash"] = plan["content_hash"]!.DeepClone(),
            ["pcblib_component_count"] = changedPcbNames.Count + controlPcbNames.Count,
            ["schlib_component_count"] = schNames.Count,
            ["jobs"] = rows
        };
        result["content_hash"] = ProviderDocuments.QualifiedHash(result);
        return result;
    }

    private static IReadOnlyList<string> BaselineViews(string baseline, string name,
        IReadOnlyList<string> viewOrder)
    {
        var prefix = SafeName(name) + "--";
        var filenames = Directory.EnumerateFiles(Path.Combine(baseline, "renders"), prefix + "*", SearchOption.AllDirectories)
            .Where(IsVisualRender).Select(Path.GetFileNameWithoutExtension).ToArray();
        var views = viewOrder.Where(view => filenames.Any(filename => filename == prefix + view)).ToArray();
        if (views.Length == 0)
            throw new InvalidDataException($"Control footprint has no baseline native renders: {name}");
        return views;
    }

    private static JsonArray ToArray(IEnumerable<string> values)
    {
        var result = new JsonArray();
        foreach (var value in values)
            result.Add(value);
        return result;
    }

    private static void MaterializeStateResources(string statePath, string root, string subdirectory,
        string expectedKind)
    {
        var state = VerifiedDocument(statePath, expectedKind + " state");
        if (state["library_kind"]?.GetValue<string>() is string actualKind && actualKind != expectedKind)
            throw new InvalidDataException($"Expected {expectedKind} state, received {actualKind}");
        var target = Path.Combine(root, "native-ir", subdirectory);
        Directory.CreateDirectory(target);
        var expectedFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resource in state["resources"]?.AsArray().OfType<JsonObject>()
                     ?? throw new InvalidDataException($"State has no resources array: {statePath}"))
        {
            var name = SafeName(RequiredString(resource, "name")) + ".json";
            if (!expectedFiles.Add(name))
                throw new InvalidDataException($"Resource filename collision: {name}");
            ProviderDocuments.Write(Path.Combine(target, name), resource);
        }
        var extras = Directory.EnumerateFiles(target, "*.json")
            .Select(Path.GetFileName).Where(name => name is not null && !expectedFiles.Contains(name))
            .Order(StringComparer.Ordinal).ToArray();
        if (extras.Length != 0)
            throw new InvalidDataException($"Bundle resource directory contains stale files: {string.Join(',', extras)}");
    }

    private static JsonObject BudgetReport(string root, int maximumFiles, long maximumBytes)
    {
        var allowedTop = new HashSet<string>(StringComparer.Ordinal)
        { "gates", "governance", "receipts", "hashes", "native-ir", "renders", "operator-plans",
          "RELEASE-NOTES.md", "index.json", "overview.html", "manifest.json", "review-bundle" };
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => Forward(Path.GetRelativePath(root, path)) != "gates/evidence-budget.json").ToArray();
        var disallowed = files.Select(path => Forward(Path.GetRelativePath(root, path)))
            .Where(path => !allowedTop.Contains(path.Split('/')[0])).Order(StringComparer.Ordinal).ToArray();
        var bytes = files.Sum(path => new FileInfo(path).Length);
        var passed = files.Length <= maximumFiles && bytes <= maximumBytes && disallowed.Length == 0;
        var result = new JsonObject
        {
            ["schema"] = "org.etch.evidence-budget-gate",
            ["version"] = Version,
            ["status"] = passed ? "passed" : "failed",
            ["file_count"] = files.Length,
            ["total_bytes"] = bytes,
            ["maximum_files"] = maximumFiles,
            ["maximum_bytes"] = maximumBytes,
            ["disallowed_paths"] = new JsonArray(disallowed.Select(value => (JsonNode?)value).ToArray()),
        };
        result["content_hash"] = ProviderDocuments.QualifiedHash(result);
        return result;
    }

    private static JsonObject DirectoryManifest(string root, IReadOnlyCollection<string> excluded)
    {
        var rows = new JsonArray();
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .Order(StringComparer.Ordinal))
        {
            var relative = Forward(Path.GetRelativePath(root, path));
            if (excluded.Contains(relative))
                continue;
            rows.Add(new JsonObject
            {
                ["path"] = relative,
                ["sha256"] = BareHash(QualifiedFileHash(path)),
                ["bytes"] = new FileInfo(path).Length
            });
        }
        return new JsonObject
        {
            ["schema"] = "org.etch.evidence-lean-manifest",
            ["version"] = Version,
            ["file_count"] = rows.Count,
            ["total_bytes"] = rows.OfType<JsonObject>().Sum(row => row["bytes"]!.GetValue<long>()),
            ["files"] = rows,
            ["hash_contract"] = ReviewManifestHashContract,
            ["content_hash"] = ProviderDocuments.QualifiedHash(rows)
        };
    }

    private static JsonArray BaselineRenderReferences(string baseline, HashSet<string> selectedPrefixes)
    {
        var manifest = ProviderDocuments.Read(Path.Combine(baseline, "manifest.json"));
        var result = new JsonArray();
        foreach (var row in manifest["files"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var path = RequiredString(row, "path");
            if (!path.StartsWith("renders/", StringComparison.Ordinal))
                continue;
            if (!IsVisualRender(path))
                continue;
            var file = Path.GetFileName(path);
            if (selectedPrefixes.Any(prefix => file.StartsWith(prefix + "--", StringComparison.Ordinal)))
                continue;
            result.Add(new JsonObject
            {
                ["baseline_bundle_hash"] = manifest["content_hash"]?.DeepClone(),
                ["path"] = path,
                ["sha256"] = row["sha256"]?.DeepClone(),
                ["bytes"] = row["bytes"]?.DeepClone()
            });
        }
        return result;
    }

    private static Dictionary<string, ResourceRow> ReadBaselineResources(string baseline)
    {
        var result = new Dictionary<string, ResourceRow>(StringComparer.Ordinal);
        foreach (var pair in new[] { (Directory: "footprints", Kind: "footprint"), (Directory: "symbols", Kind: "symbol") })
        {
            var directory = Path.Combine(baseline, "native-ir", pair.Directory);
            if (!Directory.Exists(directory))
                continue;
            foreach (var path in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
            {
                var resource = ProviderDocuments.Read(path);
                var row = Resource(resource, pair.Kind);
                if (!result.TryAdd(row.Address, row))
                    throw new InvalidDataException($"Duplicate baseline address: {row.Address}");
            }
        }
        return result;
    }

    private static IEnumerable<ResourceRow> ReadResources(string path, string kind)
    {
        var document = ProviderDocuments.Read(path);
        return document["resources"]?.AsArray().OfType<JsonObject>().Select(resource => Resource(resource, kind)).ToArray()
            ?? throw new InvalidDataException($"State has no resources array: {path}");
    }

    private static ResourceRow Resource(JsonObject resource, string fallbackKind)
    {
        var address = RequiredString(resource, "address");
        var kind = resource["kind"]?.GetValue<string>() ?? fallbackKind;
        var name = RequiredString(resource, "name");
        var spec = resource["spec"] ?? throw new InvalidDataException($"Resource has no spec: {address}");
        return new ResourceRow(address, kind, name, ProviderDocuments.QualifiedHash(spec), "unchanged");
    }

    private static JsonObject BundleIdentity(string directory)
    {
        var manifestPath = Path.Combine(directory, "manifest.json");
        var manifest = ProviderDocuments.Read(manifestPath);
        var declaredHash = manifest["content_hash"]?.GetValue<string>()
            ?? throw new InvalidDataException($"Bundle manifest lacks content_hash: {manifestPath}");
        var actualManifestHash = manifest["hash_contract"]?.GetValue<string>() == ReviewManifestHashContract
            ? ProviderDocuments.QualifiedHash(manifest["files"]!)
            : ProviderDocuments.QualifiedHash(manifest);
        RequireHash(declaredHash, actualManifestHash,
            $"Bundle manifest hash is stale: {manifestPath}");
        var files = manifest["files"]?.AsArray().OfType<JsonObject>().ToArray()
            ?? throw new InvalidDataException($"Bundle manifest lacks files: {manifestPath}");
        foreach (var row in files)
        {
            var relative = RequiredString(row, "path");
            RejectUnsafeRelative(relative);
            var path = Path.Combine(directory, relative);
            if (!File.Exists(path))
                throw new FileNotFoundException("Bundle file missing", path);
            var expected = row["sha256"]?.GetValue<string>() ?? throw new InvalidDataException("Bundle file sha256 missing");
            RequireHash(expected, QualifiedFileHash(path), $"Bundle file changed: {relative}");
            if (row["bytes"]?.GetValue<long>() != new FileInfo(path).Length)
                throw new InvalidDataException($"Bundle file length changed: {relative}");
        }
        return new JsonObject
        {
            ["content_hash"] = manifest["content_hash"]?.DeepClone(),
            ["file_count"] = manifest["file_count"]?.DeepClone(),
            ["total_bytes"] = manifest["total_bytes"]?.DeepClone()
        };
    }

    private static JsonObject VerifiedDocument(string path, string label)
    {
        var document = ProviderDocuments.Read(path);
        var expected = document["content_hash"]?.GetValue<string>()
            ?? throw new InvalidDataException($"{label} lacks content_hash");
        var actual = ProviderDocuments.QualifiedHash(document);
        RequireHash(expected, actual, $"{label} hash is stale");
        return document;
    }

    private static Process Run(string executable, IReadOnlyList<string> arguments, string cwd,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        foreach (var pair in environment ?? new Dictionary<string, string>())
            start.Environment[pair.Key] = pair.Value;
        var process = Process.Start(start) ?? throw new InvalidOperationException($"Failed to start {executable}");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidDataException($"Command failed ({process.ExitCode}): {executable} {string.Join(' ', arguments)}\n{stdout}\n{stderr}");
        return process;
    }

    private static string ToolVersion(string executable, string argument)
    {
        try
        {
            var start = new ProcessStartInfo(executable, argument)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(start);
            if (process is null)
                return "unavailable";
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (stdout.Length > 0 ? stdout : stderr).Trim();
        }
        catch { return "unavailable"; }
    }

    private static string Expand(string value, string repo, string output, string candidate, string bundle)
        => value.Replace("{repo}", repo, StringComparison.Ordinal)
            .Replace("{output}", output, StringComparison.Ordinal)
            .Replace("{candidate}", candidate, StringComparison.Ordinal)
            .Replace("{bundle}", bundle, StringComparison.Ordinal);
    private static void AddReplayRoot(List<(string Value, string Token)> replacements, string path, string token)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        replacements.Add((full, token));
        if (full.StartsWith("/var/", StringComparison.Ordinal) || full.StartsWith("/tmp/", StringComparison.Ordinal))
            replacements.Add(("/private" + full, token));
        else if (full.StartsWith("/private/var/", StringComparison.Ordinal) || full.StartsWith("/private/tmp/", StringComparison.Ordinal))
            replacements.Add((full["/private".Length..], token));
    }
    private static JsonNode NormalizeReplayNode(JsonNode? node, IReadOnlyList<(string Value, string Token)> replacements)
    {
        if (node is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var pair in obj)
                result[pair.Key] = NormalizeReplayNode(pair.Value, replacements);
            return result;
        }
        if (node is JsonArray array)
            return new JsonArray(array.Select(value => NormalizeReplayNode(value, replacements)).ToArray());
        if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text))
        {
            foreach (var (value, token) in replacements)
                text = text.Replace(value, token, StringComparison.Ordinal);
            if ((text.StartsWith("/", StringComparison.Ordinal) || Regex.IsMatch(text, "^[A-Za-z]:[\\\\/]"))
                && Regex.IsMatch(Path.GetFileName(text), "^python(?:3(?:\\.\\d+)?)?(?:\\.exe)?$", RegexOptions.IgnoreCase))
                text = "{python}";
            return JsonValue.Create(text)!;
        }
        return node?.DeepClone() ?? JsonValue.Create((string?)null)!;
    }
    private static string ResolveReplayBundle(string candidate)
    {
        var index = VerifiedDocument(Path.Combine(candidate, "review-bundle", "index.json"), "evidence index");
        var uri = RequiredString(index, "full_bundle_uri");
        if (!uri.StartsWith("etch-bundle://", StringComparison.Ordinal))
            throw new InvalidDataException("Evidence index full_bundle_uri is not content-addressed");
        var hash = uri["etch-bundle://".Length..];
        if (!Regex.IsMatch(hash, "^[0-9a-f]{64}$"))
            throw new InvalidDataException("Evidence bundle hash is invalid");
        var candidates = new List<string>();
        for (var directory = new DirectoryInfo(candidate); directory is not null; directory = directory.Parent)
        {
            candidates.Add(Path.Combine(directory.FullName, ".etch-bundles", hash));
            candidates.Add(Path.Combine(directory.FullName, "bundles", hash));
        }
        if (OperatingSystem.IsWindows())
            candidates.Add(Path.Combine(EtchPaths.AutomationRootNew, "bundles", hash));
        foreach (var path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(path))
                continue;
            var identity = BundleIdentity(path);
            RequireHash("sha256:" + hash, identity["content_hash"]?.GetValue<string>(), "Replay bundle identity mismatch");
            return path;
        }
        throw new DirectoryNotFoundException($"Content-addressed replay bundle is unavailable: etch-bundle://{hash}");
    }
    private static bool IsBelow(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }
    private static string GitTopLevel(string cwd)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("rev-parse");
        start.ArgumentList.Add("--show-toplevel");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git unavailable");
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        if (process.ExitCode != 0 || output.Length == 0)
            throw new InvalidDataException("candidate is not inside a git repository");
        return output;
    }

    private static string Overview(JsonObject index)
    {
        var changed = index["changed_resources"]?.AsArray().Count ?? 0;
        var controls = index["control_resources"]?.AsArray().Count ?? 0;
        var full = index["full_bundle_uri"]?.GetValue<string>() ?? "";
        return "<!doctype html><meta charset=\"utf-8\"><title>Etch evidence delta</title>" +
            "<style>body{font:15px system-ui;max-width:72rem;margin:2rem auto;padding:0 1rem}code{background:#eee;padding:.15rem .3rem}</style>" +
            $"<h1>Etch evidence delta</h1><p>{changed} changed resources; {controls} deterministic controls.</p>" +
            $"<p>Full content-addressed bundle: <code>{System.Net.WebUtility.HtmlEncode(full)}</code></p>" +
            "<p>Machine-readable details: <a href=\"index.json\">index.json</a>; <a href=\"manifest.json\">manifest.json</a>.</p>";
    }

    private static void CopyRequired(string source, string destination)
    {
        if (!File.Exists(source))
            throw new FileNotFoundException("Evidence input missing", source);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        File.Copy(source, destination, true);
    }
    private static void CopyDirectory(string source, string destination)
    {
        foreach (var path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(source, path);
            CopyRequired(path, Path.Combine(destination, relative));
        }
    }
    private static JsonObject VerifyHostExecution(JsonObject value)
    {
        var priority = RequiredString(value, "priority_class");
        var affinity = RequiredString(value, "affinity_mask");
        var pid = value["process_id"]?.GetValue<int>() ?? throw new InvalidDataException("host_execution.process_id is required");
        var logical = value["logical_cpu_count"]?.GetValue<int>()
            ?? throw new InvalidDataException("host_execution.logical_cpu_count is required");
        var workers = value["render_worker_count"]?.GetValue<int>()
            ?? throw new InvalidDataException("host_execution.render_worker_count is required");
        if (!priority.Equals("low", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("render process priority must be LOW");
        if (pid <= 0 || logical is < 1 or > 3 || workers != 1 || !Regex.IsMatch(affinity, "^0x[0-9a-fA-F]+$"))
            throw new InvalidDataException("host execution violates PID/affinity/CPU/worker contract");
        return (JsonObject)value.DeepClone();
    }
    private static bool IsVisualRender(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".png" or ".svg" or ".emf";
    private static string SafeName(string value) => Regex.Replace(value, "[^A-Za-z0-9_.-]+", "_").Trim('.', '_') is { Length: > 0 } safe ? safe : "unnamed";
    private static string SelectionHash(string seed, string address) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed + "\n" + address))).ToLowerInvariant();
    private static string QualifiedFileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string RequiredString(JsonObject value, string key) => value[key]?.GetValue<string>() is { Length: > 0 } result ? result : throw new InvalidDataException("Missing string: " + key);
    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;
    private static string BareHash(string value) => value.StartsWith("sha256:", StringComparison.Ordinal) ? value[7..] : value;
    private static string Forward(string value) => value.Replace(Path.DirectorySeparatorChar, '/');
    private static void RequireHash(string? expected, string? actual, string message)
    {
        if (expected is null || actual is null || !BareHash(expected).Equals(BareHash(actual), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{message}; expected={expected}; actual={actual}");
    }
    private static void RejectUnsafeRelative(string value)
    {
        if (Path.IsPathRooted(value) || value.Split('/', '\\').Any(part => part == ".."))
            throw new InvalidDataException($"Path must be repository-relative: {value}");
    }

    private sealed record ResourceRow(string Address, string Kind, string Name, string SemanticHash, string Reason);
}
