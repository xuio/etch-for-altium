using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Etch.ProviderData;

return Run(args);

static JsonObject NativeTarget(string project, string archive)
{
    Etch.ProviderData.ProjectPackageCore.CheckNativeTarget(project, archive);
    return new JsonObject { ["ok"] = true };
}

static JsonArray BrokenExporterChecks(JsonArray? rows)
{
    var results = new JsonArray();
    foreach (var row in rows ?? [])
    {
        var failure = OutputerFailureSamples.Make(row!["exception"]?.GetValue<string>());
        if (failure is not null && row["wrapped"]?.GetValue<bool>() == true)
            failure = new System.Reflection.TargetInvocationException(failure);
        results.Add((JsonNode?)OutputerGenerationCore.IsBrokenIpc2581Exporter(row["generator"]?.GetValue<string>(), failure));
    }
    return results;
}

static JsonObject GerberCheck(string record, long[] copper)
{
    var result = OutputerGenerationCore.GerberRecordWithCopper(record, copper);
    var plotted = new JsonArray();
    foreach (var id in result is null ? [] : OutputerGenerationCore.GerberPlottedLayers(result))
        plotted.Add((JsonNode?)id);
    return new JsonObject { ["record"] = result, ["plotted"] = plotted };
}

static int Run(string[] args)
{
    try
    {
        if (args.Length == 0 || args[0] is "-h" or "--help") return Usage(0);
        var options = Parse(args.Skip(1).ToArray());
        if (OleStreamCommands.TryRun(args[0], options, out var oleExit)) return oleExit;
        switch (args[0])
        {
            case "plan-handle":
            {
                // PlanHandleCore (plan_id handles of the IR plan/apply triads) for one JSON spec {op, ...}.
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                JsonNode? output;
                try
                {
                    output = spec["op"]!.GetValue<string>() switch
                    {
                        "families" => new JsonArray(PlanHandleCore.Families.Select(f => (JsonNode?)new JsonObject
                        {
                            ["prefix"] = f.Prefix, ["plan"] = f.PlanAction, ["apply"] = f.ApplyAction, ["pull"] = f.PullAction,
                            ["path_key"] = f.PathKey, ["bundles"] = f.Bundles,
                            ["apply_keys"] = new JsonArray(f.ApplyKeys.Select(k => (JsonNode?)k).ToArray())
                        }).ToArray()),
                        "id" => new JsonObject
                        {
                            ["plan_id"] = PlanHandleCore.NewId(PlanHandleCore.ForPlan(spec["plan_action"]!.GetValue<string>())!,
                                DateTime.Parse(spec["utc"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal),
                                Convert.FromHexString(spec["random_hex"]!.GetValue<string>()))
                        },
                        "family_of" => new JsonObject { ["apply"] = PlanHandleCore.FamilyOf(spec["plan_id"]!.GetValue<string>()).ApplyAction },
                        "summary" => PlanHandleCore.Summary(spec["plan"]!.AsObject(), spec["plan_hash"]?.GetValue<string>()),
                        "scope" => ScopeOutput(spec),
                        "resolve" => PlanHandleCore.ResolveApply(PlanHandleCore.ForApply(spec["apply_action"]!.GetValue<string>())!,
                            spec["handle"]!.AsObject(), spec["explicit"]?.AsObject() ?? [], spec["handle_dir"]!.GetValue<string>(),
                            path => (spec["existing"]?.AsArray() ?? []).Any(e => e!.GetValue<string>() == path)),
                        var other => throw new ArgumentException($"unknown plan-handle op {other}")
                    };
                }
                catch (PlanHandleCore.HandleException error)
                {
                    output = new JsonObject { ["error"] = error.Code, ["details"] = error.Details?.DeepClone() };
                }
                Console.WriteLine(output!.ToJsonString()); return 0;

                static JsonObject ScopeOutput(JsonObject spec)
                {
                    var plan = spec["plan"]!.AsObject();
                    var scope = PlanHandleCore.ScopeAddresses(plan, spec["desired"] as JsonObject);
                    return new JsonObject
                    {
                        ["addresses"] = new JsonArray(scope.Select(a => (JsonNode?)a).ToArray()),
                        ["scope_hash"] = PlanHandleCore.ScopeHash(scope, spec["observed"] as JsonObject),
                        ["operations_hash"] = PlanHandleCore.OperationsHash(plan)
                    };
                }
            }
            case "schematic-unions-plan":
            {
                // SchematicUnionPlanCore (schematic.unions.plan/apply) for a JSON array of specs; one plan or {error, code} each.
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                    results.Add((JsonNode?)SchematicUnionPlanCore.Run(item!.AsObject()));
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "analyze-net-geometry":
            {
                // AnalyzeNetGeometryCore (REANALYZE1/1D) over {before, after, final?, recreate_failed?}: rows {kind, group,
                // state, id?}. The report is the plugin's own step (Report): final = the plugin's re-read, here the
                // simulated guard result (Simulate) unless given; not re-created = vias + recreate_failed indices.
                using var spec = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Required(options, "input")));
                static AnalyzeNetGeometryCore.Row[] Rows(System.Text.Json.JsonElement list) => [.. list.EnumerateArray().Select(row => new AnalyzeNetGeometryCore.Row(
                    row.GetProperty("kind").GetString()!, row.GetProperty("group").GetString()!, [.. row.GetProperty("state").EnumerateArray().Select(v => v.GetDouble())],
                    row.TryGetProperty("id", out var id) ? id.GetString() : null))];
                var before = Rows(spec.RootElement.GetProperty("before"));
                var after = Rows(spec.RootElement.GetProperty("after"));
                var plan = AnalyzeNetGeometryCore.Match(before, after);
                var notRecreated = new HashSet<int>(plan.Recreate.Where(i => !AnalyzeNetGeometryCore.Recreatable(before[i])));
                if (spec.RootElement.TryGetProperty("recreate_failed", out var failed))
                    notRecreated.UnionWith(failed.EnumerateArray().Select(v => v.GetInt32()));
                var final = spec.RootElement.TryGetProperty("final", out var given) ? Rows(given) : AnalyzeNetGeometryCore.Simulate(before, after, plan, notRecreated);
                var outcome = AnalyzeNetGeometryCore.Report(before, plan, notRecreated, final);
                Console.WriteLine(new JsonObject
                {
                    ["restore"] = new JsonArray([.. plan.Restore.Select(p => (JsonNode?)new JsonArray(p.After, p.Before))]),
                    ["remove"] = new JsonArray([.. plan.Remove.Select(v => (JsonNode?)v)]),
                    ["recreate"] = new JsonArray([.. plan.Recreate.Select(v => (JsonNode?)v)]),
                    ["unchanged"] = plan.Unchanged,
                    ["copper_checked"] = outcome.Checked,
                    ["restored"] = outcome.Restored,
                    ["removed_added"] = outcome.RemovedAdded,
                    ["recreated"] = outcome.Recreated,
                    ["unrestored"] = new JsonArray([.. outcome.Lost.Select(u => (JsonNode?)new JsonObject { ["kind"] = u.Kind, ["net"] = u.Net, ["layer"] = u.Layer, ["x"] = u.X, ["y"] = u.Y, ["reason"] = u.Reason })]),
                    ["warning"] = outcome.Warning
                }.ToJsonString()); return 0;
            }
            case "copper-nets-hash":
            {
                // CopperNetsHash (COPPER-PLANHASH1) over a JSON array of {nets, nets_hash}: {nets_hash, code} each.
                var results = new JsonArray();
                using var spec = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Required(options, "spec")));
                foreach (var item in spec.RootElement.EnumerateArray())
                {
                    var (actual, code) = CopperNetsHash.Check(item.GetProperty("nets"), item.GetProperty("nets_hash").GetString()!);
                    results.Add(new JsonObject { ["nets_hash"] = actual, ["code"] = code });
                }
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "mirror-bundle-target":
            {
                // MirrorBundleTarget (PULL-SAFE1) over a JSON array of {output, source, kind}: {code, reason, found_document_kind} each.
                var results = new JsonArray();
                using var spec = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Required(options, "spec")));
                foreach (var item in spec.RootElement.EnumerateArray())
                {
                    var refusal = MirrorBundleTarget.Check(item.GetProperty("output").GetString()!, item.GetProperty("source").GetString()!, item.GetProperty("kind").GetString()!);
                    results.Add(refusal is null ? new JsonObject { ["code"] = null } : new JsonObject
                    {
                        ["code"] = MirrorBundleTarget.Code, ["reason"] = refusal.Reason, ["found_document_kind"] = refusal.FoundKind
                    });
                }
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "length-vectors":
            {
                // LengthCore (H170) over the shared vectors tests/data/length_vectors.json: {result} or {code} per case.
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "vectors")))!["cases"]!.AsArray())
                {
                    var c = item!.AsObject();
                    var value = c["value"];
                    var strict = c["strict"]?.GetValue<bool>() ?? false;
                    try
                    {
                        JsonNode? result = c["op"]!.GetValue<string>() switch
                        {
                            "parse" => LengthCore.ParseLength(value),
                            "field" => LengthCore.ParseLengthField(c["field"]!.GetValue<string>(), value),
                            "format" => LengthCore.FormatLength(value!.GetValue<long>(), c["unit"]!.GetValue<string>()),
                            "altium" => LengthCore.FormatForAltium(value!.GetValue<long>(), c["unit"]!.GetValue<string>(), strict) is var a
                                ? new JsonObject { ["text"] = a.Text, ["coord"] = a.Coord, ["rounding_nm"] = a.RoundingNm } : null,
                            "readback" => LengthCore.ParseAltiumLength(value),
                            "to_coord" => LengthCore.NmToCoord(value!.GetValue<long>(), strict),
                            "from_coord" => LengthCore.CoordToNm(value!.GetValue<long>(), strict),
                            var op => throw new InvalidDataException("unknown op " + op),
                        };
                        results.Add((JsonNode?)new JsonObject { ["result"] = result });
                    }
                    catch (LengthException e)
                    {
                        results.Add((JsonNode?)new JsonObject { ["code"] = e.Code });
                    }
                }
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "diff-pairs-plan":
            {
                // DiffPairCore.Compute (pcb.diff_pairs.plan) for a JSON array of requests; one plan object per request.
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                    results.Add((JsonNode?)DiffPairCore.ToJson(DiffPairCore.Compute(DiffPairCore.FromJson(item!.AsObject()))));
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "parameter-bulk":
            {
                // ParameterBulkCore (bom.plan bulk rules) for {rules, components:[{source_path, unique_id, designator,
                // library_reference, parameters}]}: expanded edits with changed rows, or {error, code}.
                using var spec = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Required(options, "spec")));
                try
                {
                    var rules = ParameterBulkCore.ParseRules(spec.RootElement.GetProperty("rules"));
                    var components = spec.RootElement.GetProperty("components").EnumerateArray().Select(c => new ParameterBulkCore.Component(
                        c.GetProperty("source_path").GetString()!, c.GetProperty("unique_id").GetString()!, c.GetProperty("designator").GetString()!,
                        c.GetProperty("library_reference").GetString()!,
                        new SortedDictionary<string, string>(c.GetProperty("parameters").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!), StringComparer.OrdinalIgnoreCase))).ToArray();
                    var edits = new JsonArray();
                    foreach (var edit in ParameterBulkCore.Expand(rules, components))
                    {
                        var (effective, rows) = ParameterBulkCore.Diff(edit, components.First(c => c.UniqueId == edit.UniqueId).Parameters);
                        edits.Add(new JsonObject
                        {
                            ["unique_id"] = effective.UniqueId, ["designator"] = effective.Designator, ["changed"] = ParameterBulkCore.HasChanges(effective),
                            ["rows"] = new JsonArray(rows.Select(r => (JsonNode)new JsonObject { ["sheet"] = r.Sheet, ["op"] = r.Op, ["parameter"] = r.Parameter, ["old"] = r.Old, ["new"] = r.New }).ToArray())
                        });
                    }
                    Console.WriteLine(new JsonObject { ["edits"] = edits }.ToJsonString());
                }
                catch (ParameterBulkCore.BulkError error) { Console.WriteLine(new JsonObject { ["code"] = error.Code, ["error"] = error.Message }.ToJsonString()); }
                return 0;
            }
            case "template-resolve":
            {
                // TemplatePathCore.Resolve over --spec {template_root, allowed_roots[], values[]} (allowed = prefix check):
                // per value {resolved, template_root} or {code: SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS, reason, resolved}.
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                var templateRoot = spec["template_root"]!.GetValue<string>();
                var allowedRoots = (spec["allowed_roots"] as JsonArray ?? []).Select(item => item!.GetValue<string>()).ToArray();
                var results = new JsonArray();
                foreach (var item in spec["values"] as JsonArray ?? [])
                {
                    try
                    {
                        var resolved = TemplatePathCore.Resolve(item!.GetValue<string>(), templateRoot,
                            candidate => allowedRoots.Any(root => candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase)));
                        results.Add(resolved is null ? new JsonObject { ["resolved"] = null }
                            : new JsonObject { ["resolved"] = resolved.Path, ["template_root"] = resolved.InTemplateRoot });
                    }
                    catch (TemplatePathCore.Refused refused)
                    {
                        results.Add(new JsonObject { ["code"] = "SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS", ["reason"] = refused.Message, ["resolved"] = refused.Resolved });
                    }
                }
                Console.WriteLine(new JsonObject { ["results"] = results }.ToJsonString());
                return 0;
            }
            case "stale-documents":
            {
                // StaleDocumentCore.ListedButMissing over --spec {listed[], target, existing[]} -> {stale[]} (HARNESS-STALE-PREVENT).
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                var existing = (spec["existing"] as JsonArray ?? []).Select(item => item!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var listed = (spec["listed"] as JsonArray ?? []).Select(item => item?.GetValue<string>());
                var stale = StaleDocumentCore.ListedButMissing(listed, spec["target"]!.GetValue<string>(), existing.Contains);
                Console.WriteLine(new JsonObject { ["stale"] = new JsonArray(stale.Select(path => (JsonNode?)path).ToArray()) }.ToJsonString());
                return 0;
            }
            case "created-documents":
            {
                // CreatedDocumentRegistryCore over --spec {recorded[], target, process_id, process_started_ticks, files[]}
                // -> {created, harness, key, file_name, obsolete[]} (HARNESS-RECREATE).
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                var target = spec["target"]!.GetValue<string>();
                var recorded = (spec["recorded"] as JsonArray ?? []).Select(item => item?.GetValue<string>());
                var fileName = CreatedDocumentRegistryCore.FileName(spec["process_id"]!.GetValue<int>(), spec["process_started_ticks"]!.GetValue<long>());
                var files = (spec["files"] as JsonArray ?? []).Select(item => item?.GetValue<string>());
                Console.WriteLine(new JsonObject
                {
                    ["created"] = CreatedDocumentRegistryCore.WasCreated(recorded, target),
                    ["harness"] = CreatedDocumentRegistryCore.IsHarnessPath(target),
                    ["key"] = CreatedDocumentRegistryCore.Key(target),
                    ["file_name"] = fileName,
                    ["obsolete"] = new JsonArray(CreatedDocumentRegistryCore.Obsolete(files, fileName).Select(name => (JsonNode?)name).ToArray()),
                }.ToJsonString());
                return 0;
            }
            case "declared-path-guard":
            {
                // DeclaredPathKeys.GuardedPaths (host document lease) over --params with a prefix root check (--root):
                // the checked paths, or the first refusal as PATH_NOT_ALLOWED.
                using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Required(options, "params")));
                var root = Required(options, "root");
                var action = Values(options, "action").FirstOrDefault();
                try
                {
                    var paths = new JsonArray();
                    // --walk lifecycle: the job lifecycle's start-snapshot walk (DeclaredPathKeys.LifecycleDocumentPaths).
                    Func<string, string> check = supplied =>
                        supplied.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? supplied : throw new InvalidOperationException(supplied);
                    var walked = Values(options, "walk").FirstOrDefault() == "lifecycle"
                        ? DeclaredPathKeys.LifecycleDocumentPaths(document.RootElement, action, null, check)
                        : DeclaredPathKeys.GuardedPaths(document.RootElement, action, null, check);
                    foreach (var path in walked)
                        paths.Add((JsonNode?)path);
                    Console.WriteLine(new JsonObject { ["paths"] = paths }.ToJsonString());
                }
                catch (InvalidOperationException refused)
                {
                    Console.WriteLine(new JsonObject { ["error"] = "PATH_NOT_ALLOWED", ["path"] = refused.Message }.ToJsonString());
                }
                return 0;
            }
            case "pcb-rule-priority-order":
            {
                // PcbRulePriorityCore.Order for every row of spec [{"current": [names], "wanted": {name: priority}}] -> [{order, failure}].
                var rows = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray();
                var results = new JsonArray();
                foreach (var row in rows)
                {
                    var current = row!["current"]!.AsArray().Select(value => value!.GetValue<string>()).ToArray();
                    var wanted = row["wanted"]!.AsObject().ToDictionary(pair => pair.Key, pair => pair.Value!.GetValue<int>(), StringComparer.OrdinalIgnoreCase);
                    var result = PcbRulePriorityCore.Order(current, wanted);
                    results.Add(new JsonObject
                    {
                        ["order"] = result.Order is null ? null : new JsonArray([.. result.Order.Select(name => (JsonNode?)JsonValue.Create(name))]),
                        ["failure"] = result.Failure is not { } failure ? null : new JsonObject { ["code"] = failure.Code, ["message"] = failure.Message },
                    });
                }
                Console.WriteLine(results.ToJsonString());
                return 0;
            }
            case "pcb-rule-scope-normalize":
            {
                // PcbRuleScopeCore.Normalize for every row of spec [{"scope", "board_unit"}] -> [{stored, failure}].
                var rows = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray();
                var results = new JsonArray();
                foreach (var row in rows)
                {
                    // "pull": true reads the scope as stored (bare mil) and returns the pull form as display (B24).
                    var pull = row?["pull"]?.GetValue<bool>() == true;
                    var result = PcbRuleScopeCore.Normalize(row?["scope"]?.GetValue<string>(), row?["board_unit"]?.GetValue<string>(), bareIsMil: pull, pull: pull);
                    results.Add(new JsonObject
                    {
                        ["stored"] = result.Stored, ["display"] = result.Display, ["rounding_nm"] = result.RoundingNm,
                        ["warning"] = result.Warning is not { } warning ? null : new JsonObject { ["code"] = warning.Code, ["message"] = warning.Message },
                        ["failure"] = result.Failure is not { } failure ? null : new JsonObject
                        {
                            ["code"] = failure.Code, ["position"] = failure.Position, ["token"] = failure.Token, ["message"] = failure.Message,
                        },
                    });
                }
                Console.WriteLine(results.ToJsonString());
                return 0;
            }
            case "pcb-rule-scope-same":
            {
                // DesignPlanCore.SameRuleScope for every row [{"path", "before", "after", "board_unit"}] -> [bool] (B17FIX2 drift).
                var rows = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray();
                var results = new JsonArray();
                foreach (var row in rows)
                    results.Add(DesignPlanCore.SameRuleScope(row!["path"]!.GetValue<string>(), row["before"], row["after"], row["board_unit"]?.GetValue<string>()));
                Console.WriteLine(results.ToJsonString());
                return 0;
            }
            case "pcb-query-precheck":
            {
                // PcbQueryPrecheckCore.Check for every string of spec {"expressions": [...]}; null = passes.
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                var results = new JsonArray();
                foreach (var item in spec["expressions"]!.AsArray())
                {
                    var failure = PcbQueryPrecheckCore.Check(item?.GetValue<string>());
                    results.Add(failure is null ? null : new JsonObject
                    {
                        ["reason"] = failure.Reason, ["position"] = failure.Position, ["token"] = failure.Token,
                        ["message"] = failure.Message, ["suggestion"] = failure.Suggestion,
                    });
                }
                Console.WriteLine(new JsonObject { ["results"] = results }.ToJsonString());
                return 0;
            }
            case "close-decision":
            {
                // LifecycleRecovery.CloseDecision for --modified, --stale, --force (true/false).
                bool B(string name) => Required(options, name) == "true";
                Console.WriteLine(new JsonObject { ["decision"] = LifecycleRecovery.CloseDecision(B("modified"), B("stale"), B("force")) }.ToJsonString());
                return 0;
            }
            case "rollback-verified":
            {
                // LifecycleRecovery.RollbackVerified: --reloaded, --was-open (true/false), --client absent|clean|modified, --held true|false (repeat).
                bool B(string name) => Required(options, name) == "true";
                bool? client = Required(options, "client") switch { "absent" => null, "clean" => false, "modified" => true, var other => throw new ArgumentException("client: " + other) };
                var held = Values(options, "held").Select(value => value == "true").ToArray();
                // DIRTYFIX3: --reopen clean|modified|none (optional) = the closed-case reopen probe.
                var reopenGiven = options.ContainsKey("reopen");
                bool? reopen = !reopenGiven ? null : Required(options, "reopen") switch { "none" => null, "clean" => false, "modified" => true, var other => throw new ArgumentException("reopen: " + other) };
                var verdict = reopenGiven ? LifecycleRecovery.RollbackVerified(B("reloaded"), B("was-open"), client, held, reopen) : LifecycleRecovery.RollbackVerified(B("reloaded"), B("was-open"), client, held);
                Console.WriteLine(new JsonObject { ["rollback_verified"] = verdict }.ToJsonString());
                return 0;
            }
            case "rollback-backup-cleanup":
            {
                // CLOSEAUDIT6D: RollbackBackupCleanup.AfterRollback for --verified true|false and --backup <path> (repeat; file or folder).
                var cleanup = RollbackBackupCleanup.AfterRollback(Required(options, "verified") == "true", Values(options, "backup"));
                var kept = RollbackBackupCleanup.KeptPath(cleanup);
                cleanup["backup_path"] = kept switch { null => null, string one => one, string[] many => new JsonArray(many.Select(path => (JsonNode?)path).ToArray()), _ => null };
                Console.WriteLine(cleanup.ToJsonString());
                return 0;
            }
            case "reopen-probe":
            {
                // DIRTYFIX4: LifecycleRecovery.ReopenProbe on a fake sheet. --initial modified|clean (each reopen shows it),
                // --force-clears true|false (a force close makes the next reopen clean), --force-note <text> (the force
                // close fails), --open-fails (every reopen fails).
                var modified = Required(options, "initial") switch { "modified" => true, "clean" => false, var other => throw new ArgumentException("initial: " + other) };
                var clears = options.ContainsKey("force-clears") && Required(options, "force-clears") == "true";
                var forceNote = options.ContainsKey("force-note") ? Required(options, "force-note") : null;
                var openFails = options.ContainsKey("open-fails");
                int reopens = 0, forceCloses = 0;
                var trace = new List<string>();
                var verified = LifecycleRecovery.ReopenProbe(
                    _ => { if (openFails) return null; reopens++; return modified; },
                    _ => { forceCloses++; if (forceNote is not null) return forceNote; if (clears) modified = false; return null; },
                    _ => true, trace, out var reopenModified);
                Console.WriteLine(new JsonObject
                {
                    ["verified"] = verified,
                    ["reopen_modified"] = reopenModified,
                    ["reopens"] = reopens,
                    ["force_closes"] = forceCloses,
                    ["trace"] = new JsonArray([.. trace.Select(step => (JsonNode?)JsonValue.Create(step))])
                }.ToJsonString());
                return 0;
            }
            case "held-release-decision":
            {
                // DIRTYFIX4B: LifecycleRecovery.HeldReleaseDecision. --doc-open, --project (an open project holds the path),
                // --project-modified (true|false), --member true|false (each other open member's modified flag, repeatable).
                bool Flag(string name) => Required(options, name) switch { "true" => true, "false" => false, var other => throw new ArgumentException(name + ": " + other) };
                var membersModified = Values(options, "member").Select(value => value switch { "true" => true, "false" => false, var other => throw new ArgumentException("member: " + other) }).ToArray();
                Console.WriteLine(new JsonObject
                {
                    ["held_release"] = LifecycleRecovery.HeldReleaseDecision(Flag("doc-open"), Flag("project"), Flag("project-modified"), membersModified)
                }.ToJsonString());
                return 0;
            }
            case "held-sheet-release":
            {
                // DIRTYFIX6: LifecycleRecovery.HeldSheetCheck (single check, no project cycle). --check true|false (optional,
                // the sheet's raw modified flag; absent = not checked).
                var checks = Values(options, "check");
                bool? check = checks.Count == 0 ? null : checks[0] switch { "true" => true, "false" => false, var other => throw new ArgumentException("check: " + other) };
                Console.WriteLine(new JsonObject { ["step"] = "single-check", ["failed"] = LifecycleRecovery.HeldSheetCheck(check), ["pending"] = check == true }.ToJsonString());
                return 0;
            }
            case "held-release-ledger":
            {
                // DIRTYFIX6: HeldReleaseLedger + LifecycleRecovery.HeldReleaseMatch on a fresh ledger. --entry path|sha|job|project
                // (repeatable, recorded in order), --consume path|sha (repeatable: match, remove the entry on "consume"),
                // optional --close-fails true (a consume's project close fails: the entry stays).
                // DIRTYFIX6C: --file-backed true uses the shared ledger files (<project dir>/.etch/held-releases.json); each
                // run is a separate ledger instance (process), so a 2nd run sees what a 1st one wrote. --scope path
                // (repeatable) names the files read; --ledger-file prints the project's file path.
                var fileBacked = BoolOption(options, "file-backed");
                var ledger = new HeldReleaseLedger(fileBacked);
                var scope = Values(options, "scope").Select(value => (string?)value).ToList();
                var written = new JsonArray();   // DIRTYFIX6E: the ledger file each Record wrote (in-memory: none)
                foreach (var value in Values(options, "entry"))
                {
                    var p = value.Split('|');
                    if (ledger.Record(new HeldReleaseEntry(p[0], p[1], p[2], p.Length > 3 && p[3].Length > 0 ? p[3] : null)) is { } file)
                        written.Add((JsonNode)file);
                    scope.Add(p.Length > 3 && p[3].Length > 0 ? p[3] : p[0]);
                }
                var closeFails = BoolOption(options, "close-fails");
                var matches = new JsonArray();
                foreach (var value in Values(options, "consume"))
                {
                    var p = value.Split('|');
                    var match = LifecycleRecovery.HeldReleaseMatch(ledger.EntriesIn([p[0], .. scope]), p[0], p.Length > 1 && p[1].Length > 0 ? p[1] : null);
                    var removed = match == "consume" && !closeFails && ledger.Remove(p[0], scope);
                    matches.Add((JsonNode)new JsonObject { ["path"] = p[0], ["match"] = match, ["removed"] = removed });
                }
                var remaining = new JsonArray([.. ledger.EntriesIn(scope).Select(entry => (JsonNode?)new JsonObject
                {
                    ["path"] = entry.SheetPath, ["sha256"] = entry.Sha256, ["job"] = entry.JobId, ["project"] = entry.Project
                })]);
                Console.WriteLine(new JsonObject { ["written"] = written, ["matches"] = matches, ["remaining"] = remaining, ["files"] = new JsonArray([.. HeldReleaseLedger.ScopeFiles(scope).Select(file => (JsonNode?)file)]) }.ToJsonString());
                return 0;
            }
            case "held-release-candidates":
            {
                // DIRTYFIX6C: LifecycleRecovery.HeldReleaseCandidates. --modified path (repeatable, census-modified),
                // --entry path|true/false (repeatable: a ledger entry and its direct modified check).
                var entries = Values(options, "entry").Select(value => value.Split('|')).Select(p => (p[0], p.Length > 1 && p[1] == "true"));
                Console.WriteLine(new JsonObject { ["candidates"] = new JsonArray([.. LifecycleRecovery.HeldReleaseCandidates(Values(options, "modified"), entries).Select(path => (JsonNode?)path)]) }.ToJsonString());
                return 0;
            }
            case "held-release-entry-step":
            {
                // DIRTYFIX6E: LifecycleRecovery.HeldReleaseEntryStep. --entry-sha, --disk-sha (absent = unreadable),
                // --looked true/false (the sheet's direct modified check), --sheet-exists true/false (default true).
                // --probe is accepted and ignored (DIRTYFIX6D's load-then-check is gone: a sha match is released anyway).
                static string? One(Dictionary<string, List<string>> o, string n) => Values(o, n).LastOrDefault();
                var entrySha = One(options, "entry-sha") ?? "";
                var diskSha = One(options, "disk-sha");
                var looked = One(options, "looked") == "true";
                var exists = One(options, "sheet-exists") != "false";
                Console.WriteLine(new JsonObject { ["step"] = LifecycleRecovery.HeldReleaseEntryStep(entrySha, diskSha, looked, exists) }.ToJsonString());
                return 0;
            }
            case "held-entry-kept":
            {
                // HELDREPLY1: LifecycleRecovery.HeldEntryKept. --reason (hash-mismatch, hash-unreadable, still-modified, ...).
                var (outcome, code) = LifecycleRecovery.HeldEntryKept(Values(options, "reason").LastOrDefault() ?? "");
                Console.WriteLine(new JsonObject { ["outcome"] = outcome, ["code"] = code }.ToJsonString());
                return 0;
            }
            case "held-release-merge":
            {
                // HELDREPLY1: LifecycleRecovery.MergeHeldReleaseReply. --reply <json object>, --preflight <json> (absent = none).
                var reply = JsonNode.Parse(Values(options, "reply").LastOrDefault() ?? "{}")!.AsObject();
                var pre = Values(options, "preflight").LastOrDefault();
                Console.WriteLine(LifecycleRecovery.MergeHeldReleaseReply(reply, pre is null ? null : JsonNode.Parse(pre)).ToJsonString());
                return 0;
            }
            case "held-release-reopen-transient":
            {
                // DIRTYFIX6F: LifecycleRecovery.HeldReleaseReopenTransient. --modified, --clean-before true/false,
                // --sha-before, --sha-now (absent = unreadable).
                static string? One(Dictionary<string, List<string>> o, string n) => Values(o, n).LastOrDefault();
                var clear = LifecycleRecovery.HeldReleaseReopenTransient(One(options, "modified") == "true", One(options, "clean-before") != "false", One(options, "sha-before"), One(options, "sha-now"));
                Console.WriteLine(new JsonObject { ["clear"] = clear }.ToJsonString());
                return 0;
            }
            case "held-release-job-id":
            {
                // DIRTYFIX6D: HeldReleaseLedger.WithJobId (host) then SplitJobId (worker). --params json, --job id.
                var sent = HeldReleaseLedger.WithJobId(Values(options, "params").LastOrDefault() ?? "{}", Values(options, "job").LastOrDefault());
                var (clean, id) = HeldReleaseLedger.SplitJobId(sent);
                Console.WriteLine(new JsonObject { ["sent"] = sent, ["params"] = clean, ["job_id"] = id }.ToJsonString());
                return 0;
            }
            case "drill-pair-removal":
            {
                // DrillPairRemovalCore.UsedRemovals: --existing start|stop|kind|platform, --requested start|stop|kind, --used start|stop|count (each repeatable).
                var existing = Values(options, "existing").Select(value => value.Split('|')).Select(p => new DrillPairRemovalCore.Pair(p[0], p[1], p[2], p[3] == "true"));
                var requested = Values(options, "requested").Select(value => value.Split('|')).Select(p => (p[0], p[1], p[2]));
                var used = Values(options, "used").Select(value => value.Split('|')).ToDictionary(p => p[0] + "~" + p[1], p => int.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture));
                var blocked = new JsonArray(DrillPairRemovalCore.UsedRemovals(existing, requested, used).Select(item => (JsonNode)new JsonObject
                {
                    ["start_layer"] = item.StartLayer, ["stop_layer"] = item.StopLayer, ["kind"] = item.Kind, ["via_count"] = item.ViaCount
                }).ToArray());
                Console.WriteLine(new JsonObject { ["blocked"] = blocked }.ToJsonString());
                return 0;
            }
            case "via-type-creates":
            {
                // ViaTypePlanCore.Creates: --existing start|stop|kind, --requested start|stop|kind, --layer alias=board-name (each repeatable).
                static (string, string, string) Triple(string value) { var p = value.Split('|'); return (p[0], p[1], p[2]); }
                var names = Values(options, "layer").Select(value => value.Split('=', 2)).ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase);
                var creates = new JsonArray(ViaTypePlanCore.Creates(Values(options, "existing").Select(Triple), Values(options, "requested").Select(Triple),
                    name => names.TryGetValue(name, out var board) ? board : name).Select(item => (JsonNode)new JsonObject
                {
                    ["start_layer"] = item.StartLayer, ["stop_layer"] = item.StopLayer, ["kind"] = item.Kind, ["key"] = item.Key
                }).ToArray());
                Console.WriteLine(new JsonObject { ["creates"] = creates }.ToJsonString());
                return 0;
            }
            case "job-admission":
            {
                // JobAdmission.Check (submit and replay): --action --maturity [--mutating true] [--multiboard-writes true] [--canary a..] [--owner a..].
                bool Flag(string key) => options.TryGetValue(key, out var values) && values.Contains("true");
                var refusal = JobAdmission.Check(Required(options, "action"), Flag("mutating"), Required(options, "maturity"),
                    Flag("multiboard-writes"), options.TryGetValue("canary", out var canary) ? canary : [],
                    options.TryGetValue("owner", out var owner) ? owner : []);
                Console.WriteLine(new JsonObject { ["status"] = refusal?.Status, ["code"] = refusal?.Code }.ToJsonString());
                return 0;
            }
            case "review-rules":
            {
                // Pure rules behind finalize_focused (FocusedLibrarySource), close_documents (LifecycleRecovery.CloseDecision) and
                // design.show (ShowTargetKinds): --focused/--library, --stale/--modified/--force (true|false), --path.
                string? One(string key) => options.TryGetValue(key, out var values) && values.Count > 0 ? values[0] : null;
                var kind = One("path") is { } showPath ? ShowTargetKinds.DocumentKind(showPath) : null;
                var allowed = new JsonArray();
                foreach (var item in kind is null ? [] : ShowTargetKinds.Allowed(kind)) allowed.Add((JsonNode?)item);
                Console.WriteLine(new JsonObject
                {
                    ["library_problem"] = options.ContainsKey("focused") || options.ContainsKey("library") ? FocusedLibrarySource.Problem(One("focused"), One("library")) : null,
                    ["close"] = options.ContainsKey("modified") ? LifecycleRecovery.CloseDecision(One("modified") == "true", One("stale") == "true", One("force") == "true") : null,
                    ["show_kind"] = kind,
                    ["show_allowed"] = allowed,
                    ["show_document_native_kind"] = One("path") is { } nativePath ? ShowTargetKinds.ShowDocumentNativeKind(nativePath) : null,
                }.ToJsonString());
                return 0;
            }
            case "lifecycle-recovery":
            {
                // LifecycleRecovery.Blocks: does the preflight --finding refuse --action?
                Console.WriteLine(new JsonObject { ["blocks"] = LifecycleRecovery.Blocks(Required(options, "finding"), Required(options, "action")) }.ToJsonString());
                return 0;
            }
            case "collision-waiver-ids":
            {
                // CollisionWaiverIds: --record (ids from a validation) then --request (waiver ids) for --root/--hash.
                var root = Required(options, "root"); var hash = Required(options, "hash");
                if (options.TryGetValue("record", out var recorded)) CollisionWaiverIds.Record(root, hash, recorded);
                var unknown = CollisionWaiverIds.UnknownIndexes(root, hash, options.TryGetValue("request", out var requested) ? requested : []);
                var indexes = new JsonArray();
                foreach (var index in unknown ?? []) indexes.Add((JsonNode?)index);
                Console.WriteLine(new JsonObject { ["validated"] = unknown is not null, ["unknown"] = indexes }.ToJsonString());
                return 0;
            }
            case "owner-approved-action":
            {
                // OwnerApprovedActions: the host refusal for --action against server.json ownerApprovedActions (--enabled ...).
                var enabled = options.TryGetValue("enabled", out var on) ? on : [];
                var action = Required(options, "action");
                Console.WriteLine(new JsonObject
                {
                    ["guarded"] = OwnerApprovedActions.IsGuarded(action),
                    ["refusal"] = OwnerApprovedActions.Refusal(action, enabled),
                    ["config_problem"] = OwnerApprovedActions.ConfigProblem(enabled),
                    ["code"] = OwnerApprovedActions.Code,
                }.ToJsonString());
                return 0;
            }
            case "work-root-contains":
            {
                // EtchPaths.IsInWorkRoot: which --path entries lie below one of the --root entries (workspace.inspect filter).
                var roots = options.TryGetValue("root", out var containRoots) ? containRoots : [];
                var inside = new JsonObject();
                foreach (var path in options.TryGetValue("path", out var paths) ? paths : [])
                    inside[path] = Etch.EtchPaths.IsInWorkRoot(path, roots);
                Console.WriteLine(new JsonObject { ["inside"] = inside }.ToJsonString());
                return 0;
            }
            case "outside-project-handle":
            {
                // OutsideProjectHandle.Of: the opaque workspace.inspect handle of a project outside the work roots.
                var salt = Convert.FromHexString(options["salt-hex"][0]);
                var handle = Etch.OutsideProjectHandle.Of(int.Parse(options["ordinal"][0]), options["path"][0], salt);
                Console.WriteLine(new JsonObject { ["handle"] = handle }.ToJsonString());
                return 0;
            }
            case "outside-receipt-path":
            {
                // OutsideProjectHandle.ReceiptPath: inside the --root(s) the path, else outside:<salted hash>.
                var salt = Convert.FromHexString(options["salt-hex"][0]);
                var paths = new JsonObject();
                foreach (var path in options.TryGetValue("path", out var values) ? values : [])
                    paths[path] = Etch.OutsideProjectHandle.ReceiptPath(path, options["root"], salt);
                Console.WriteLine(new JsonObject { ["paths"] = paths }.ToJsonString());
                return 0;
            }
            case "outside-project-handle-parse":
            {
                // OutsideProjectHandle.TryParse: the hash part of a well-formed handle, else null.
                var parsed = new JsonObject();
                foreach (var handle in options.TryGetValue("handle", out var handles) ? handles : [])
                    parsed[handle] = Etch.OutsideProjectHandle.TryParse(handle);
                Console.WriteLine(new JsonObject { ["parsed"] = parsed }.ToJsonString());
                return 0;
            }
            case "work-roots-partition":
            {
                // server.json additionalWorkRoots against allowedRoots (EtchPaths.PartitionWorkRoots): kept + ignored.
                var (kept, ignored) = Etch.EtchPaths.PartitionWorkRoots(
                    options.TryGetValue("root", out var workRoots) ? workRoots : [],
                    options.TryGetValue("allowed", out var allowedRoots) ? allowedRoots : []);
                var keptJson = new JsonArray();
                foreach (var root in kept) keptJson.Add((JsonNode?)root);
                var ignoredJson = new JsonArray();
                foreach (var (root, reason) in ignored) ignoredJson.Add((JsonNode?)new JsonObject { ["root"] = root, ["reason"] = reason });
                Console.WriteLine(new JsonObject { ["kept"] = keptJson, ["ignored"] = ignoredJson }.ToJsonString());
                return 0;
            }
            case "etch-path-check":
            {
                // Path-guard facts for one path (anchored root guards).
                var path = Required(options, "path");
                var result = new System.Text.Json.Nodes.JsonObject
                {
                    ["path"] = path,
                    ["canaries"] = Etch.EtchPaths.HasRootSegment(path, "canaries"),
                    ["candidates"] = Etch.EtchPaths.HasRootSegment(path, "candidates"),
                    ["test_host_canary"] = TestHostApprovalCore.IsCanaryPath(path),
                    // Governed interactive candidate below the caller's own <work root>\canaries; --own-work-root
                    // is the calling instance's work root, --reparse-at simulates a junction/symlink segment.
                    ["own_instance_canary"] = Etch.EtchPaths.IsOwnInstanceCanary(path,
                        options.TryGetValue("own-work-root", out var ownRoots) && ownRoots.Count == 1 ? ownRoots[0] : null,
                        segment => options.TryGetValue("reparse-at", out var ownLinks) && ownLinks.Any(l => string.Equals(l, segment, StringComparison.OrdinalIgnoreCase))
                            ? FileAttributes.Directory | FileAttributes.ReparsePoint : FileAttributes.Directory),
                    ["design_file"] = OutputFolderCore.IsDesignFile(path),
                    // Candidate-target rule (sheet book, sheet plan, design.pcb.apply without approval).
                    ["candidate_target"] = Etch.EtchPaths.IsCandidateTarget(path,
                        options.TryGetValue("daily-work-root", out var dailyRoots) && dailyRoots.Count == 1 ? dailyRoots[0] : @"C:\Etch\work",
                        options.TryGetValue("release-root", out var releaseRoots) ? releaseRoots : null),
                    // No-follow half of the runtime rule against a simulated file system: --reparse-at marks a segment as a
                    // junction/symlink, --unreadable-at makes its attribute read throw (both repeatable).
                    ["reparse_segment"] = Etch.EtchPaths.HasReparseSegment(path, segment =>
                        options.TryGetValue("unreadable-at", out var unreadable) && unreadable.Any(u => string.Equals(u, segment, StringComparison.OrdinalIgnoreCase))
                            ? throw new UnauthorizedAccessException(segment)
                            : options.TryGetValue("reparse-at", out var links) && links.Any(l => string.Equals(l, segment, StringComparison.OrdinalIgnoreCase))
                                ? FileAttributes.Directory | FileAttributes.ReparsePoint
                                : FileAttributes.Directory),
                    ["root_for"] = Etch.EtchPaths.RootFor(path),
                    ["default_release_roots"] = new System.Text.Json.Nodes.JsonArray(Etch.EtchPaths.DefaultReleaseRoots.Select(r => (System.Text.Json.Nodes.JsonNode?)r).ToArray())
                };
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "request-signature-check":
            {
                // HTTP request signing as the in-process host checks it (RequestSignatureCore). --spec is a JSON array of
                // {secret, method, path, raw_url, headers{}, body_sha256 | action, idempotency_key, params_raw, self_test_raw}.
                // A job result also carries "version" (2 = etch-job-v2, 1 = the untagged form, 0 = neither matched).
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                    results.Add(SignatureCheck(item!.AsObject()));
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "remote-signing-check":
            {
                // server.json rule RemoteWithoutSigningProblem for a JSON array of {allowed: [..], signed: bool}.
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                    results.Add((JsonNode?)Etch.RequestSignatureCore.RemoteWithoutSigningProblem(
                        item!["allowed"]?.AsArray().Select(value => value?.GetValue<string>()) ?? [], item["signed"]?.GetValue<bool>() ?? false));
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "client-entry-check":
            {
                // allowedClientAddresses entry rules for a JSON array of {entry, address}: does the entry admit the address,
                // and does it admit loopback only (RequestSignatureCore.ClientEntryMatches / IsLoopbackOnlyEntry).
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                {
                    var entry = item!["entry"]?.GetValue<string>();
                    var address = System.Net.IPAddress.Parse(item["address"]!.GetValue<string>());
                    results.Add(new JsonObject
                    {
                        ["matches"] = Etch.RequestSignatureCore.ClientEntryMatches(entry, address),
                        ["loopback_only"] = Etch.RequestSignatureCore.IsLoopbackOnlyEntry(entry)
                    });
                }
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "draftsman-drawing-plan":
            {
                // DraftsmanDrawingCore for a JSON array of cases {desired, observed?, native_sha256?, project_path?, pcb_path?, converged?}
                // -> the plan, or {error} when the spec is invalid.
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                {
                    try
                    {
                        var desired = Etch.ProviderData.DraftsmanDrawingCore.Normalize(item!["desired"]!.AsObject());
                        if (item["converged"]?.GetValue<bool>() == true)
                            desired = Etch.ProviderData.DraftsmanDrawingCore.Converged(desired);
                        results.Add(Etch.ProviderData.DraftsmanDrawingCore.Plan("C:\\work\\Drawing.PcbDwf", desired, Etch.ProviderData.ProviderDocuments.QualifiedHash(desired),
                            item["native_sha256"]?.GetValue<string>(), item["observed"]?.DeepClone() as JsonObject, item["project_path"]?.GetValue<string>(), item["pcb_path"]?.GetValue<string>()));
                    }
                    catch (Etch.ProviderData.DraftsmanDrawingRefusal refusal) { results.Add(new JsonObject { ["error"] = refusal.Message, ["code"] = refusal.Code }); }
                    catch (InvalidDataException error) { results.Add(new JsonObject { ["error"] = error.Message }); }
                }
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "schlib-placeholder-check":
            {
                // SchLibPlaceholderCore for a JSON array of cases: {initialized: [{name, spec}]} -> {initialized, placeholder};
                // {replace: {have, before?, native_count, desired_creates}} -> bool.
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                {
                    if (item!["initialized"] is JsonArray components)
                    {
                        var (initialized, placeholder) = Etch.SchLibPlaceholderCore.Initialized(components);
                        results.Add(new JsonObject { ["initialized"] = initialized, ["placeholder"] = placeholder });
                    }
                    else
                    {
                        var replace = item["replace"]!.AsObject();
                        results.Add((JsonNode?)Etch.SchLibPlaceholderCore.ReplaceOnApply(replace["have"]!.AsObject(), replace["before"] as JsonObject,
                            replace["native_count"]!.GetValue<int>(), replace["desired_creates"]!.GetValue<bool>()));
                    }
                }
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "library-compare":
            {
                // LibraryCompare for a JSON array of {rotation: [a, b]} -> {equivalent, normalized_a}, {changes: [before, after]} -> [row] or {pad: expected, readback} -> bool.
                static string Hash(JsonNode spec) => spec.ToJsonString();
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                {
                    if (item!["changes"] is JsonArray change)
                        results.Add(Etch.LibraryCompare.PropertyChanges(change[0], change[1]));
                    else if (item["rotation"] is JsonArray pair)
                        results.Add(new JsonObject { ["equivalent"] = Etch.LibraryCompare.CompareEquivalent(pair[0]!, pair[1]!, Hash), ["normalized_a"] = Etch.LibraryCompare.CompareNormalized(pair[0]!) });
                    else
                        results.Add((JsonNode?)Etch.LibraryCompare.CustomShapesMatch(System.Text.Json.JsonDocument.Parse(item["pad"]!.ToJsonString()).RootElement, System.Text.Json.JsonDocument.Parse(item["readback"]!.ToJsonString()).RootElement));
                }
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "primitive-kind-diff":
            {
                // PrimitiveKindDiff for a JSON array of {expected: [kind], actual: [kind]} -> {rows, expected (counts)}.
                static IEnumerable<string?> Kinds(JsonNode? list) => list!.AsArray().Select(value => value?.GetValue<string>());
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                {
                    var expected = Etch.PrimitiveKindDiff.Count(Kinds(item!["expected"]));
                    var counts = new JsonObject();
                    foreach (var pair in expected) counts[pair.Key] = pair.Value;
                    results.Add(new JsonObject { ["rows"] = Etch.PrimitiveKindDiff.Diff(expected, Etch.PrimitiveKindDiff.Count(Kinds(item["actual"]))), ["expected"] = counts });
                }
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "library-untouched-guard":
            {
                // LibraryApplyGuards.UntouchedChanges for a JSON array of {before: [resource], after: [resource], changes: [plan op]};
                // both hashes are SHA-256 of the compact spec JSON here (the plugin passes its canonical/effective hashes).
                static string Hash(JsonNode spec) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(spec.ToJsonString()))).ToLowerInvariant();
                static Dictionary<string, JsonObject> Index(JsonNode? list) => list!.AsArray().OfType<JsonObject>().ToDictionary(value => value["address"]!.GetValue<string>(), value => value, StringComparer.Ordinal);
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                    results.Add(Etch.LibraryApplyGuards.UntouchedChanges(Index(item!["before"]), Index(item["after"]), item["changes"]!.AsArray(),
                        (before, _) => Hash(before["spec"]!), Hash));
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "work-result-slot":
            {
                // ArtifactDownloadLimitCore.IsResultSlot for a JSON array of {path, work_root} -> bool.
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                    results.Add((JsonNode?)Etch.ArtifactDownloadLimitCore.IsResultSlot(item!["path"]!.GetValue<string>(),
                        item["work_root"]?.GetValue<string>()));
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "artifact-download-limit":
            {
                // ArtifactDownloadLimitCore for a JSON array of {path, work_root} or {path, roots: [...]} -> maximum bytes.
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                    results.Add((JsonNode?)(item!["roots"] is JsonArray roots
                        ? Etch.ArtifactDownloadLimitCore.MaximumFor(item["path"]!.GetValue<string>(),
                            roots.Select(root => root?.GetValue<string>()).ToArray())
                        : Etch.ArtifactDownloadLimitCore.MaximumFor(item["path"]!.GetValue<string>(),
                            item["work_root"]?.GetValue<string>())));
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "project-package":
            {
                // ProjectPackageCore for the release-bundle tests: a JSON array of {op, ...} steps, one result per step
                // ({"error": code} for a refusal).
                var results = new JsonArray();
                foreach (var step in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                {
                    try
                    {
                        results.Add((JsonNode?)(step!["op"]!.GetValue<string>() switch
                        {
                            "build" => Etch.ProviderData.ProjectPackageCore.Build(step["project"]!.GetValue<string>(),
                                step["members"]!.AsArray().Select(m => new Etch.ProviderData.ProjectPackageMember(m!["path"]!.GetValue<string>(), m["role"]!.GetValue<string>(), m["kind"]!.GetValue<string>())).ToArray(),
                                step["outputs"]?.GetValue<string>(), step["archive"]!.GetValue<string>()),
                            "verify" => Etch.ProviderData.ProjectPackageCore.Verify(step["archive"]!.GetValue<string>()),
                            "unpack" => Etch.ProviderData.ProjectPackageCore.Unpack(step["archive"]!.GetValue<string>(), step["destination"]!.GetValue<string>()),
                            "entry" => JsonValue.Create(Etch.ProviderData.ProjectPackageCore.EntryName(step["name"]!.GetValue<string>())),
                            "native-inspect" => Etch.ProviderData.ProjectPackageCore.InspectNative(step["archive"]!.GetValue<string>(), step["project"]!.GetValue<string>(),
                                step["members"]!.AsArray().Select(m => m!.GetValue<string>()).ToArray()),
                            "release-ledger" => Etch.ProviderData.Domain4State.BuildArtifactLedger(step["request"]!.AsObject()),
                            "verify-ledger" => Etch.ProviderData.Domain4State.VerifyArtifactLedger(step["ledger"]!.AsObject(), true),
                            "native-target" => NativeTarget(step["project"]!.GetValue<string>(), step["archive"]!.GetValue<string>()),
                            var other => throw new ArgumentException(other)
                        }));
                    }
                    catch (Etch.ProviderData.ProjectPackageException error) { results.Add((JsonNode?)new JsonObject { ["error"] = error.Code }); }
                    catch (InvalidDataException error) { results.Add((JsonNode?)new JsonObject { ["error"] = error.Message }); }
                }
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "node-hash":
            {
                // ProviderDocuments.QualifiedNodeHash (per-family before/after hashes of a settings plan) for a JSON
                // array of nodes; tests pin that objects and arrays hash (project.options.plan with a changed family).
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                    results.Add((JsonNode?)Etch.ProviderData.ProviderDocuments.QualifiedNodeHash(item ?? JsonValue.Create((string?)null)!));
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "step-semantic-hash":
            {
                // StepSemanticIdentity.HashFile (the provider's STEP model identity) for a JSON array of file paths;
                // tests cross-check the client port library_state.semantic_step_hash against it.
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                    results.Add((JsonNode?)Etch.Plugin.StepSemanticIdentity.HashFile(item!.GetValue<string>()));
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "channel-plan":
            {
                // ChannelPlanCore (schematic.channels.plan) for {"desired":{...},"observed":{...},"parse":[designators]}.
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                var (operations, blockers) = Etch.ProviderData.ChannelPlanCore.Diff(spec["desired"]!.AsObject(), spec["observed"]!.AsObject());
                var parsed = new JsonArray((spec["parse"] as JsonArray ?? []).Select(item => Etch.ProviderData.ChannelPlanCore.ParseRepeat(item?.GetValue<string>()) is { } repeat
                    ? (JsonNode?)new JsonObject { { "name", repeat.Name }, { "first", repeat.First }, { "last", repeat.Last }, { "count", repeat.Count }, { "text", repeat.Text } } : null).ToArray());
                Console.WriteLine(new JsonObject { { "operations", operations }, { "blockers", blockers }, { "parsed", parsed } }.ToJsonString()); return 0;
            }
            case "output-family-check":
            {
                // OutputFamilyCore (OutJob output families: members, typed settings to record fields, record patch and
                // drift) and OutputFolderCore.ResolveBase (container output folders) for the tests.
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                var members = new JsonArray(OutputFamilyCore.Members.Select(member => (JsonNode?)new JsonObject
                {
                    ["family"] = member.Family, ["type"] = member.Type, ["category"] = member.Category, ["generator"] = member.Generator, ["view"] = member.View,
                    ["source"] = member.Source, ["medium_kind"] = member.MediumKind, ["medium"] = member.Medium, ["record"] = member.Record,
                    ["aliases"] = new JsonArray((member.Aliases ?? []).Select(alias => (JsonNode?)alias).ToArray()),
                    ["writes"] = new JsonArray((member.Writes ?? []).Select(ext => (JsonNode?)ext).ToArray()),
                    ["untyped"] = member.Untyped, ["readback_parameters"] = member.ReadbackParameters,
                    ["settings"] = new JsonArray((member.Settings ?? []).Select(setting => (JsonNode?)new JsonObject { ["name"] = setting.Name, ["multi"] = setting.Multi, ["values"] = new JsonArray(setting.Values.Keys.Select(key => (JsonNode?)key).ToArray()) }).ToArray()),
                }).ToArray());
                var cases = new JsonArray();
                foreach (var item in spec["cases"] as JsonArray ?? [])
                {
                    var (member, error, supported) = OutputFamilyCore.Resolve(item!["family"]!.GetValue<string>(), item["type"]?.GetValue<string>());
                    var row = new JsonObject { ["error"] = error, ["supported"] = new JsonArray(supported.Select(value => (JsonNode?)value).ToArray()),
                        ["message"] = OutputFamilyCore.NotRunnableMessage(item["family"]!.GetValue<string>(), item["type"]?.GetValue<string>()) };
                    if (member is not null)
                    {
                        var settings = new Dictionary<string, object>(StringComparer.Ordinal);
                        foreach (var (name, value) in item["settings"] as JsonObject ?? [])
                            settings[name] = value is JsonArray list ? list.Select(entry => entry!.GetValue<string>()).ToArray() : value!.GetValue<string>();
                        var (fields, fieldError, message) = OutputFamilyCore.Fields(member, settings);
                        row["error"] = fieldError;
                        row["message"] = message;
                        row["fields"] = new JsonObject(fields.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value)));
                        if (fieldError is null && member.Record is { } record)
                        {
                            var patched = OutputFamilyCore.Patch(item["record"]?.GetValue<string>() ?? record, fields);
                            row["record"] = patched;
                            row["drift_before"] = OutputFamilyCore.Drift(item["record"]?.GetValue<string>() ?? record, fields).Length;
                            row["drift_after"] = OutputFamilyCore.Drift(patched, fields).Length;
                        }
                        row["same_generator"] = new JsonArray((item["natives"] as JsonArray ?? []).Select(native => (JsonNode?)OutputFamilyCore.SameGenerator(member, native!.GetValue<string>())).ToArray());
                    }
                    cases.Add(row);
                }
                var folders = new JsonArray((spec["folders"] as JsonArray ?? []).Select(item =>
                {
                    try { return (JsonNode?)OutputFolderCore.ResolveBase(item!["project_folder"]!.GetValue<string>(), item["requested"]!.GetValue<string>()); }
                    catch (ApprovalInputException error)
                    {
                        var refused = new JsonObject { ["error"] = error.Code };
                        if (error.Details is JsonObject details && details["project_folder"] is { } folder)
                        {
                            refused["project_folder"] = folder.DeepClone();
                            if (details["reason"] is { } reason) refused["reason"] = reason.DeepClone();
                        }
                        return refused;
                    }
                }).ToArray());
                // OutputFamilyCore.BlockedInMedium: the not-runnable outputs a container of a saved OutJob text holds.
                var blocked = new JsonArray((spec["blocked"] as JsonArray ?? []).Select(item => (JsonNode?)new JsonArray(
                    OutputFamilyCore.BlockedInMedium(item!["text"]!.GetValue<string>(), item["medium"]!.GetValue<string>())
                        .Select(found => (JsonNode?)new JsonObject { ["index"] = found.Index, ["name"] = found.Name, ["native_type"] = found.NativeType, ["type"] = found.Type, ["reason"] = found.Reason }).ToArray())).ToArray());
                // OutputFolderCore.LeftToAction: which (action, field, value) the host's declared-path walk leaves to the action.
                var leftToAction = new JsonArray((spec["left_to_action"] as JsonArray ?? []).Select(item =>
                    (JsonNode?)OutputFolderCore.LeftToAction(item!["action"]!.GetValue<string>(), item["key"]!.GetValue<string>(), item["value"]!.GetValue<string>())).ToArray());
                // OutputFolderCore.StoredBase: what a container's OutputBasePath stores for a resolved folder.
                var stored = new JsonArray((spec["stored"] as JsonArray ?? []).Select(item =>
                    (JsonNode?)OutputFolderCore.StoredBase(item!["project_folder"]!.GetValue<string>(), item["resolved"]!.GetValue<string>())).ToArray());
                // OutputFamilyCore.StoredParameters: an outputer's stored parameters as the apply readback reports them.
                var parameters = new JsonArray((spec["parameters"] as JsonArray ?? []).Select(item => (JsonNode?)new JsonArray(
                    OutputFamilyCore.StoredParameters((item as JsonArray ?? []).Select(pair => (pair![0]!.GetValue<string>(), pair[1]!.GetValue<string>())))
                        .Select(row => (JsonNode?)new JsonObject
                        {
                            ["name"] = row.Name, ["length"] = row.Length,
                            ["fields"] = new JsonObject(row.Fields.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value))),
                            ["text"] = row.Text, ["truncated"] = row.Truncated,
                        }).ToArray())).ToArray());
                Console.WriteLine(new JsonObject { ["members"] = members, ["cases"] = cases, ["folders"] = folders, ["left_to_action"] = leftToAction, ["blocked"] = blocked, ["stored"] = stored, ["parameters"] = parameters }.ToJsonString()); return 0;
            }
            case "library-output-rules-check":
            {
                // BomReportCore (report parameters, drift and patch of an existing report) and SchLibNameRules
                // (storage keys, record values, IEEE glyph numbers, alias conflicts) for the tests.
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                var result = new JsonObject();
                if (spec["bom"] is JsonArray bom)
                {
                    var rows = new JsonArray();
                    foreach (var item in bom)
                    {
                        var batch = item!["batch_mode"]!.GetValue<int>();
                        var general = item["general"]?.GetValue<string>();
                        var parameters = new JsonObject();
                        foreach (var (name, value) in BomReportCore.Parameters(batch)) parameters[name] = value;
                        var drift = new JsonArray();
                        foreach (var (field, expected, actual) in BomReportCore.GeneralDrift(general, batch))
                            drift.Add(new JsonObject { ["field"] = field, ["expected"] = expected, ["actual"] = actual });
                        var patched = BomReportCore.PatchGeneral(general, batch);
                        rows.Add(new JsonObject { ["parameters"] = parameters, ["drift"] = drift, ["patched"] = patched, ["patched_drift"] = BomReportCore.GeneralDrift(patched, batch).Length });
                    }
                    result["bom"] = rows;
                }
                if (spec["names"] is JsonArray names)
                {
                    var rows = new JsonArray();
                    foreach (var item in names)
                    {
                        var value = item!.GetValue<string>();
                        rows.Add(new JsonObject { ["value"] = value, ["storage_key"] = SchLibNameRules.IsStorageKey(value), ["record_text"] = SchLibNameRules.IsRecordText(value) });
                    }
                    result["names"] = rows;
                }
                if (spec["glyphs"] is JsonArray glyphs)
                    result["glyphs"] = new JsonArray(glyphs.Select(item => (JsonNode?)SchLibNameRules.IsIeeeSymbol(item!.GetValue<int>())).ToArray());
                if (spec["aliases"] is JsonArray aliasCases)
                {
                    var rows = new JsonArray();
                    foreach (var item in aliasCases)
                    {
                        var conflicts = SchLibNameRules.AliasConflicts(item!["name"]!.GetValue<string>(),
                            item["aliases"]!.AsArray().Select(value => value!.GetValue<string>()).ToArray(),
                            (item["others"]?.AsArray() ?? []).Select(value => value!.GetValue<string>()));
                        rows.Add(new JsonArray(conflicts.Select(row => (JsonNode?)new JsonObject { ["alias"] = row.Alias, ["code"] = row.Code }).ToArray()));
                    }
                    result["aliases"] = rows;
                }
                Console.WriteLine(result.ToJsonString());
                return 0;
            }
            case "outputer-generation-check":
            {
                // OutputerGenerationCore: generation member per sample outputer interface (26.10 shape, 26.12 shape, a
                // same-named member of another shape) and the ExportSTEP pad-hole override of each configured record.
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                var records = new JsonArray();
                foreach (var item in spec["records"]!.AsArray())
                {
                    var value = item!.GetValue<string>();
                    records.Add(new JsonObject
                    {
                        ["step_record"] = OutputerGenerationCore.StepConfigurationRecord([value]),
                        ["override"] = OutputerGenerationCore.AllPadHolesOverride(value)
                    });
                }
                Console.WriteLine(new JsonObject
                {
                    ["routes"] = new JsonObject
                    {
                        ["legacy_only"] = OutputerGenerationCore.Route(typeof(ILegacyOutputerSample)),
                        ["wide"] = OutputerGenerationCore.Route(typeof(IWideOutputerSample)),
                        ["wide_other_shape"] = OutputerGenerationCore.Route(typeof(IWideOtherShapeOutputerSample))
                    },
                    ["records"] = records,
                    ["broken_exporter"] = BrokenExporterChecks(spec["failures"]?.AsArray()),
                    ["gerber"] = spec["gerber"] is JsonObject gerber
                        ? GerberCheck(gerber["record"]!.GetValue<string>(), gerber["copper"]!.AsArray().Select(value => value!.GetValue<long>()).ToArray())
                        : null,
                    ["odb_empty_by_design"] = new JsonArray((spec["odb_paths"]?.AsArray() ?? []).Select(value => (JsonNode?)OutputerGenerationCore.IsOdbEmptyByDesign(value!.GetValue<string>())).ToArray()),
                    ["gerber_layer_ids"] = new JsonArray((spec["v6_layers"]?.AsArray() ?? []).Select(value => (JsonNode?)OutputerGenerationCore.GerberLayerId(value!["v6"]!.GetValue<int>(), 1, 32, 39, value["native"]?.GetValue<long>())).ToArray())
                }.ToJsonString()); return 0;
            }
            case "process-parameter-check":
            {
                // pcb.export/pcb.import command_parameters names refused as file/folder parameters (JSON array of names).
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                    results.Add((JsonNode?)OutputFolderCore.IsPathProcessParameter(item!.GetValue<string>()));
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "ir-numbers":
            {
                // DesignMerkle.IrNumbers projection of a native result (floats -> exact literal strings) and its IR v2 hash.
                var projected = DesignMerkle.IrNumbers(JsonNode.Parse(File.ReadAllText(Required(options, "spec"))));
                Console.WriteLine(new JsonObject { ["value"] = projected, ["content_hash"] = DesignMerkle.QualifiedHash(projected!) }.ToJsonString()); return 0;
            }
            case "board-sweep-core":
            {
                // BoardSweepCore rules for {"op": "key-match"|"fresh-dxf"|"dxf-content"|"native-teardrops", ...}.
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                JsonNode result = spec["op"]!.GetValue<string>() switch
                {
                    "key-match" => KeyMatch(spec),
                    "fresh-dxf" => new JsonArray(BoardSweepCore.FreshDxfFiles(
                        spec["before"]!.AsObject().ToDictionary(pair => pair.Key, pair => (pair.Value!["sha256"]!.GetValue<string>(), pair.Value!["ticks"]!.GetValue<long>()), StringComparer.OrdinalIgnoreCase),
                        spec["after"]!.AsArray().Select(file => (file!["path"]!.GetValue<string>(), file!["sha256"]!.GetValue<string>(), file!["ticks"]!.GetValue<long>())))
                        .Select(path => (JsonNode?)JsonValue.Create(path)).ToArray()),
                    "dxf-content" => JsonValue.Create(BoardSweepCore.DxfHasContent(spec["layers"]!.AsArray().Select(layer => layer!.GetValue<string>()).ToArray(), spec["entities"]!.GetValue<int>())),
                    "native-teardrops" => new JsonArray(BoardSweepCore.NativeTeardrops(spec["flags"]!.AsArray().Select(flag => flag!.GetValue<bool>()).ToArray(),
                        spec["managed"]!.AsArray().Select(index => index!.GetValue<int>()).ToHashSet()).Select(index => (JsonNode?)JsonValue.Create(index)).ToArray()),
                    var op => throw new InvalidDataException("unknown op " + op)
                };
                Console.WriteLine(new JsonObject { ["result"] = result }.ToJsonString()); return 0;

                static JsonNode KeyMatch(JsonObject spec)
                {
                    var matches = BoardSweepCore.KeyMatches(spec["candidates"]!.AsArray().Select(item => (item!["kind"]!.GetValue<string>(), item!["fingerprint"]!.GetValue<string>())).ToArray(),
                        spec["kind"]?.GetValue<string>(), spec["key"]!.GetValue<string>());
                    return new JsonObject { ["outcome"] = BoardSweepCore.KeyMatchOutcome(matches.Length), ["matches"] = new JsonArray(matches.Select(index => (JsonNode?)JsonValue.Create(index)).ToArray()) };
                }
            }
            case "panel-layout":
            {
                // PanelLayoutCore for {"panel": {...}, "board_size_nm": [w, h]}; layout errors print {"error": code}.
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                var size = spec["board_size_nm"]!.AsArray();
                // Optional "parts": [{"designator", "rect_nm": [x1, y1, x2, y2]}] adds the part overhang report.
                try
                {
                    var computed = PanelLayoutCore.Compute(spec["panel"]!.AsObject(), size[0]!.GetValue<long>(), size[1]!.GetValue<long>());
                    var json = PanelLayoutCore.ToJson(computed);
                    if (spec["parts"] is JsonArray parts)
                        json["part_overhang"] = PanelLayoutCore.OverhangReport(computed, parts.Select(part =>
                        {
                            var rect = part!["rect_nm"]!.AsArray().Select(value => value!.GetValue<long>()).ToArray();
                            return new PanelLayoutCore.PartExtent(part["designator"]!.GetValue<string>(), rect[0], rect[1], rect[2], rect[3]);
                        }));
                    Console.WriteLine(json.ToJsonString());
                }
                catch (PanelLayoutException error) { Console.WriteLine(new JsonObject { ["error"] = error.Code, ["message"] = error.Message }.ToJsonString()); }
                return 0;
            }
            case "maintenance-selection":
            {
                // MaintenanceSelection policy for {"operation","requested":[ids],"found":[ids]}.
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                var found = spec["found"]!.AsArray().Select(item => item!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
                var missing = MaintenanceSelection.Missing(spec["requested"]!.AsArray().Select(item => item!.GetValue<string>()), found);
                Console.WriteLine(new JsonObject { ["needed"] = MaintenanceSelection.Needed(spec["operation"]!.GetValue<string>()), ["missing"] = new JsonArray(missing.Select(value => (JsonNode?)value).ToArray()) }.ToJsonString()); return 0;
            }
            case "fpga-pins-compare":
            {
                // FpgaPinCompareCore: --constraint FILE [--format F] --spec {"designator","pins":[...],"net_map":{}}; --spec omitted prints the parse.
                var constraintPath = Required(options, "constraint");
                var format = FpgaPinCompareCore.FormatFor(constraintPath, options.TryGetValue("format", out var formats) ? formats[0] : null)
                    ?? throw new ArgumentException("Unknown constraint format.");
                var parsed = FpgaPinCompareCore.Parse(File.ReadAllText(constraintPath), format);
                if (!options.ContainsKey("spec")) { Console.WriteLine(parsed.ToJsonString()); return 0; }
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                Console.WriteLine(FpgaPinCompareCore.Compare(spec["designator"]!.GetValue<string>(), parsed, spec["pins"]!.AsArray(), spec["net_map"] as JsonObject).ToJsonString()); return 0;
            }
            case "script-wrapper":
                // system.script.apply temporary single-member .PrjScr (ScriptReceiptCore.WrapperProject) for --script-file <name>.
                Console.WriteLine(new JsonObject { ["text"] = Etch.ProviderData.ScriptReceiptCore.WrapperProject(Required(options, "script-file")) }.ToJsonString());
                return 0;
            case "script-receipt-diff":
            {
                // system.script.apply Pull rows + Diff (ScriptReceiptCore) for {before|after: [{path, sha256, modified, primitives?: [key] | sch_objects?: [{object_id, unique_id, x, y, identifier, raw_text, vertices?: [[x, y]], scalars?: [n]}]}]}.
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                JsonArray Rows(string side) => new(spec[side]!.AsArray().Select(r => (JsonNode?)Etch.ProviderData.ScriptReceiptCore.Row(
                    r!["path"]!.GetValue<string>(), r["sha256"]?.GetValue<string>(), r["modified"]?.GetValue<bool>() == true,
                    r["primitives"] is JsonArray keys ? keys.Select(k => k!.GetValue<string>()).ToArray()
                    : r["sch_objects"] is JsonArray objects ? objects.Select(o => Etch.ProviderData.ScriptReceiptCore.SchKey(o!["object_id"]!.GetValue<string>(),
                        o["unique_id"]!.GetValue<string>(), o["x"]!.GetValue<int>(), o["y"]!.GetValue<int>(), o["identifier"]?.GetValue<string>(), o["raw_text"]?.GetValue<string>(),
                        o["vertices"] is JsonArray vs ? Etch.ProviderData.ScriptReceiptCore.SchGeometry(vs.Select(v => (v![0]!.GetValue<int>(), v[1]!.GetValue<int>())),
                            o["scalars"] is JsonArray ss ? ss.Select(s => s!.GetValue<double>()).ToArray() : []) : null)).ToArray()
                    : null)).ToArray());
                Console.WriteLine(Etch.ProviderData.ScriptReceiptCore.Diff(Rows("before"), Rows("after")).ToJsonString()); return 0;
            }
            case "config-fingerprint":
            {
                // Secret-free server.json fingerprint (ConfigFileCache.Fingerprint) for a JSON array of texts.
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                    results.Add((JsonNode?)Etch.ConfigFileCache<object>.Fingerprint(item!.GetValue<string>()));
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "config-cache-check":
            {
                // Scripted ConfigFileCache run: {seed?: text, steps: [{exists, write, length, text, read_errors}]}; the parser
                // accepts {"valid": true} and otherwise throws a validation error that names a path (must not leak).
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                JsonObject step = new();
                var failuresLeft = 0;
                var cache = new Etch.ConfigFileCache<object>(
                    () => (step["exists"]?.GetValue<bool>() ?? true, new DateTime(2026, 1, 1).AddSeconds(step["write"]?.GetValue<int>() ?? 0), step["length"]?.GetValue<int>() ?? 1),
                    () => failuresLeft-- > 0 ? throw new IOException("sharing violation") : Encoding.UTF8.GetBytes(step["text"]?.GetValue<string>() ?? ""),
                    text => JsonNode.Parse(text)?["valid"]?.GetValue<bool>() == true ? new object() : throw new InvalidDataException(@"Allowed root C:\private\path overlaps C:\ProgramData"),
                    sleep: _ => { });
                if (spec["seed"]?.GetValue<string>() is { } seed)
                    cache.Seed(new object(), Encoding.UTF8.GetBytes(seed));
                var results = new JsonArray();
                foreach (var item in spec["steps"]!.AsArray())
                {
                    step = item!.AsObject();
                    failuresLeft = step["read_errors"]?.GetValue<int>() ?? 0;
                    var snapshot = cache.Refresh();
                    results.Add(new JsonObject
                    {
                        ["present"] = snapshot?.Config is not null, ["error_code"] = snapshot?.ErrorCode, ["error"] = snapshot?.ErrorMessage,
                        ["generation"] = snapshot?.Generation ?? 0, ["fingerprint"] = snapshot?.Fingerprint
                    });
                }
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "allowed-root-check":
            {
                // allowedRoots rules (AllowedRootRules) for a JSON array of {root, protected[]}; Windows final-path step is a no-op off Windows.
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                {
                    var guards = item!["protected"]!.AsArray().Select(value => value!.GetValue<string>()).ToArray();
                    results.Add((JsonNode?)Etch.AllowedRootRules.Problem(item["root"]?.GetValue<string>(), guards));
                }
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "etch-sidecar-check":
            {
                // Sidecar folder names: writers and readers use the etch names.
                var directory = Required(options, "dir");
                var result = new System.Text.Json.Nodes.JsonObject
                {
                    ["backup_write_root"] = Etch.EtchSidecars.BackupRoot(directory),
                    ["journal_write_root"] = Etch.EtchSidecars.LibraryTransactionRootFor(Path.Combine(directory, "x.SchLib")),
                    ["backup_read_roots"] = new System.Text.Json.Nodes.JsonArray(Etch.EtchSidecars.ReadRoots(directory, Etch.EtchSidecars.Backups).Select(r => (System.Text.Json.Nodes.JsonNode?)r).ToArray()),
                    ["journal_read_roots"] = new System.Text.Json.Nodes.JsonArray(Etch.EtchSidecars.ReadRoots(directory, Etch.EtchSidecars.LibraryTransactions).Select(r => (System.Text.Json.Nodes.JsonNode?)r).ToArray()),
                    ["inside_backups"] = new System.Text.Json.Nodes.JsonArray(new[] { "a/.etch-backups/b.pdf", "a/backups/b.pdf" }.Select(p => (System.Text.Json.Nodes.JsonNode?)Etch.EtchSidecars.IsInsideBackups(p.Replace('/', Path.DirectorySeparatorChar))).ToArray()),
                    ["is_sidecar"] = new System.Text.Json.Nodes.JsonArray(new[] { ".etch-staging", ".etch-sheet-backups" }.Select(n => (System.Text.Json.Nodes.JsonNode?)Etch.EtchSidecars.IsSidecarName(n)).ToArray()),
                };
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "etch-schema-id-check":
            {
                // Schema-id read check: only the exact org.etch.* id matches.
                var id = Required(options, "id");
                var expected = Required(options, "expected");
                var result = new System.Text.Json.Nodes.JsonObject
                {
                    ["matches"] = Etch.SchemaIds.Matches(id, expected),
                };
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "evidence-plan":
            {
                var result = EvidenceCore.Plan(
                    Required(options, "baseline"),
                    Required(options, "pcblib-state"),
                    Required(options, "schlib-state"),
                    int.Parse(Required(options, "control-count"), System.Globalization.CultureInfo.InvariantCulture));
                ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "evidence-build":
            {
                var result = EvidenceCore.Build(Required(options, "request"), Required(options, "output"));
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "evidence-lock-build":
            {
                var result = EvidenceCore.BuildLock(Required(options, "request"), Required(options, "repo-root"));
                ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "evidence-replay":
            {
                // Decision C: without --execute only the plan (the exact commands) is printed; with --execute the
                // plan goes to stderr first, then the commands run.
                var plan = EvidenceCore.PlanReplay(Required(options, "candidate"));
                if (!options.ContainsKey("execute"))
                {
                    Console.WriteLine(plan.ToJsonString());
                    return 0;
                }
                Console.Error.WriteLine("WARNING: " + plan["warning"]!.GetValue<string>());
                foreach (var command in plan["commands"]!.AsArray())
                    Console.Error.WriteLine("evidence replay will run: " + command!["display"]!.GetValue<string>());
                var result = EvidenceCore.Replay(Required(options, "candidate"));
                Console.WriteLine(result.ToJsonString());
                return result["status"]?.GetValue<string>() == "passed" ? 0 : 3;
            }
            case "evidence-normalize-paths":
            {
                var result = EvidenceCore.NormalizeReplayPaths(
                    Required(options, "input"), Required(options, "repo-root"), Required(options, "output-root"));
                ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "evidence-budget-verify":
            {
                var result = EvidenceCore.VerifyBudget(
                    Required(options, "candidate"),
                    int.Parse(Required(options, "maximum-files"), System.Globalization.CultureInfo.InvariantCulture),
                    long.Parse(Required(options, "maximum-bytes"), System.Globalization.CultureInfo.InvariantCulture));
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString());
                return result["status"]?.GetValue<string>() == "passed" ? 0 : 3;
            }
            case "evidence-bundle-register":
            {
                var result = EvidenceCore.RegisterBundle(
                    Required(options, "directory"),
                    options.TryGetValue("pcblib-state", out var pcbValues) && pcbValues.Count == 1 ? pcbValues[0] : null,
                    options.TryGetValue("schlib-state", out var schValues) && schValues.Count == 1 ? schValues[0] : null);
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "evidence-rehydrate-review":
            {
                var result = EvidenceCore.RehydrateReview(
                    Required(options, "bundle"), Required(options, "output"));
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "evidence-render-requests":
            {
                var result = EvidenceCore.MaterializeRenderRequests(
                    Required(options, "plan"), Required(options, "baseline"), Required(options, "schlib-state"),
                    Required(options, "pcblib"), Required(options, "schlib"),
                    Required(options, "output-directory"), Required(options, "parameters-directory"),
                    options.ContainsKey("width") ? int.Parse(Required(options, "width"), System.Globalization.CultureInfo.InvariantCulture) : 1920,
                    options.ContainsKey("height") ? int.Parse(Required(options, "height"), System.Globalization.CultureInfo.InvariantCulture) : 1200);
                ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "convergence-compose":
            {
                var request=ProviderDocuments.Read(Required(options,"request"));var index=ProviderDocuments.Read(Required(options,"members"));
                var plans=new Dictionary<string,JsonObject>(StringComparer.Ordinal);foreach(var pair in index["plans"]?.AsObject()??throw new InvalidDataException("members.plans object is required"))plans[pair.Key]=ProviderDocuments.Read(pair.Value?.GetValue<string>()??throw new InvalidDataException("member plan path is required"));
                var result=ProjectConvergenceCore.Build(request,plans);ProviderDocuments.Write(Required(options,"output"),result);Console.WriteLine(result.ToJsonString());return result["blockers"]!.AsArray().Count==0?0:4;
            }
            case "convergence-verify":
            {
                var result=ProjectConvergenceCore.Verify(ProviderDocuments.Read(Required(options,"input")));Console.WriteLine(new JsonObject{{"status","verified"},{"content_hash",result["content_hash"]?.DeepClone()},{"required_tier",result["required_tier"]?.DeepClone()},{"active_member_count",result["summary"]?["active_member_count"]?.DeepClone()},{"altium_required",false}}.ToJsonString());return 0;
            }
            case "convergence-receipt-verify":
            {
                var result=ProjectConvergenceCore.VerifyReceipt(ProviderDocuments.Read(Required(options,"input")));Console.WriteLine(new JsonObject{{"status","verified"},{"content_hash",result["content_hash"]?.DeepClone()},{"plan_hash",result["plan_hash"]?.DeepClone()},{"apply_status",result["status"]?.DeepClone()},{"altium_required",false}}.ToJsonString());return 0;
            }
            case "read-only-guard":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                bool Flag(string name)=>raw[name]?.GetValue<bool>()??throw new ArgumentException(name+" required");
                string Text(string name)=>raw[name]?.GetValue<string>()??throw new ArgumentException(name+" required");
                var verdict=ReadOnlyGuardCore.Evaluate(Flag("initially_modified"),Flag("modified_after"),Text("hash_before"),Text("hash_after"));
                var result=new JsonObject{{"mutated",verdict.Mutated},{"hash_changed",verdict.HashChanged},{"flag_set_during_call",verdict.FlagSetDuringCall},{"read_only_unchanged",verdict.Mutated?null:verdict.ReadOnlyUnchanged.DeepClone()}};
                if(verdict.Mutated){result["message"]=ReadOnlyGuardCore.MutationMessage(raw["action"]?.GetValue<string>()??"inspection",raw["path"]?.GetValue<string>()??"");result["details"]=ReadOnlyGuardCore.MutationDetails(Text("hash_before"),Text("hash_after"),Flag("initially_modified"),Flag("modified_after"));}
                Console.WriteLine(result.ToJsonString());return verdict.Mutated?5:0;
            }
            case "export-on-save-replay":
            {
                // Export-on-save as EtchLibrarySync runs it: the server.json setting, an optional panel write, then a timed
                // event script through ExportOnSaveCore.Route and SyncDebounceQueue.Take. Ops: save | command (path, hash,
                // self_write) | setting (enabled) | tick (busy: reason, modified: [paths]) | finish (path).
                var raw = ProviderDocuments.Read(Required(options, "input"));
                var serverJson = raw["server_json"]?.GetValue<string>();
                string? written = null, writeError = null;
                if (raw["set"] is JsonNode set && serverJson is not null)
                    try { written = ExportOnSaveCore.Write(serverJson, set.GetValue<bool>()); }
                    catch (InvalidDataException exception) { writeError = exception.Message; }
                var setting = ExportOnSaveCore.Read(written ?? serverJson);
                var enabled = setting.Enabled;
                var queue = new SyncDebounceQueue<string>();
                var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var log = new JsonArray();
                var origin = DateTimeOffset.UnixEpoch;
                foreach (var item in raw["events"]?.AsArray() ?? new JsonArray())
                {
                    var at = origin.AddMilliseconds(item!["t"]!.GetValue<long>());
                    var op = item["op"]!.GetValue<string>();
                    var path = item["path"]?.GetValue<string>() ?? "";
                    var entry = new JsonObject { ["t"] = item["t"]!.GetValue<long>(), ["op"] = op, ["path"] = path };
                    if (op is "save" or "command")
                    {
                        var route = ExportOnSaveCore.Route(item["self_write"]?.GetValue<bool>() ?? false, enabled, op == "command");
                        entry["route"] = route;
                        if (route is ExportOnSaveCore.PullNow or ExportOnSaveCore.PullDebounced)
                            entry["coalesced"] = queue.Request(path, item["hash"]?.GetValue<string>() ?? "", path,
                                route == ExportOnSaveCore.PullNow ? at : at.AddMilliseconds(ExportOnSaveCore.DebounceMs), route == ExportOnSaveCore.PullDebounced);
                        else if (route == ExportOnSaveCore.MarkStale)
                            entry["dropped_pending"] = queue.RemoveAutomatic(path);
                    }
                    else if (op == "setting")
                        enabled = item["enabled"]!.GetValue<bool>();
                    else if (op == "tick")
                    {
                        var busy = item["busy"]?.GetValue<string>();
                        var modified = new HashSet<string>((item["modified"]?.AsArray() ?? new JsonArray()).Select(value => value!.GetValue<string>()), StringComparer.OrdinalIgnoreCase);
                        var (run, dropped, wait) = queue.Take(at, pull =>
                            running.Contains(pull.Path) ? (PullHold.Wait, "previous pull running")
                            : pull.Automatic && modified.Contains(pull.Path) ? (PullHold.Drop, "unsaved edits")
                            : pull.Automatic && busy is not null ? (PullHold.Wait, busy)
                            : (PullHold.Run, null));
                        foreach (var pull in run)
                            running.Add(pull.Path);
                        entry["started"] = new JsonArray(run.Select(pull => (JsonNode?)new JsonObject { ["path"] = pull.Path, ["key"] = pull.Key, ["automatic"] = pull.Automatic, ["coalesced"] = pull.Coalesced }).ToArray());
                        entry["dropped"] = new JsonArray(dropped.Select(pair => (JsonNode?)new JsonObject { ["path"] = pair.Item.Path, ["reason"] = pair.Reason }).ToArray());
                        entry["waiting_reason"] = wait;
                    }
                    else if (op == "finish")
                        running.Remove(path);
                    else
                        throw new ArgumentException("op must be save, command, setting, tick or finish: " + op);
                    entry["pending"] = queue.Count;
                    log.Add(entry);
                }
                Console.WriteLine(new JsonObject { ["enabled"] = setting.Enabled, ["source"] = setting.Source, ["fallback"] = ExportOnSaveCore.IsFallback(setting.Source), ["written"] = written, ["write_error"] = writeError, ["log"] = log }.ToJsonString()); return 0;
            }
            case "schematic-annotate-plan":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var parts=(raw["parts"] as JsonArray??throw new ArgumentException("parts required")).Select(v=>new SchematicAnnotationCore.Part(v!["stable_id"]!.GetValue<string>(),v["sheet"]?.GetValue<int>()??0,v["designator"]!.GetValue<string>(),v["locked"]?.GetValue<bool>()??false,v["x"]?.GetValue<long>()??0,v["y"]?.GetValue<long>()??0,v["part_id"]?.GetValue<int>()??1,v["part_count"]?.GetValue<int>()??1,v["lib_reference"]?.GetValue<string>()??"")).ToList();
                try
                {
                    var plan=SchematicAnnotationCore.Plan(parts,raw["mode"]?.GetValue<string>()??"annotate",raw["order"]?.GetValue<string>()??"across-then-down",raw["start_index"]?.GetValue<int>()??1,raw["renumber"]?.GetValue<bool>()??true);
                    Console.WriteLine(new JsonObject{{"changes",new JsonArray(plan.Changes.Select(c=>(JsonNode?)new JsonObject{{"stable_id",c.StableId},{"before",c.Before},{"after",c.After}}).ToArray())},{"skipped",new JsonArray(plan.Skipped.Select(c=>(JsonNode?)new JsonObject{{"stable_id",c.StableId},{"reason",c.Reason}}).ToArray())},{"duplicates_before",plan.DuplicatesBefore},{"duplicates_after",plan.DuplicatesAfter}}.ToJsonString());return 0;
                }
                catch (AnnotateRefusal refusal) { Console.WriteLine(new JsonObject{{"refusal",refusal.Code},{"status",refusal.Status},{"details",System.Text.Json.JsonSerializer.SerializeToNode(refusal.Details)}}.ToJsonString()); }
                return 0;
            }
            case "pcb-reannotate-plan":
            {
                // Input: {"pcb":[{stable_id,designator,side?,x?,y?,source_unique_id?}],"schematic":[{stable_id,designator,sheet?,part_id?,part_count?,lib_reference?}]|null,"order"?,"start_index"?}
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var pcb=(raw["pcb"] as JsonArray??throw new ArgumentException("pcb required")).Select(v=>new ReannotateCore.PcbPart(v!["stable_id"]!.GetValue<string>(),v["side"]?.GetValue<int>()??0,v["designator"]!.GetValue<string>(),v["x"]?.GetValue<long>()??0,v["y"]?.GetValue<long>()??0,v["source_unique_id"]?.GetValue<string>()??"")).ToList();
                var sch=(raw["schematic"] as JsonArray)?.Select(v=>new ReannotateCore.SchPart(v!["stable_id"]!.GetValue<string>(),v["sheet"]?.GetValue<int>()??0,v["designator"]!.GetValue<string>(),v["part_id"]?.GetValue<int>()??1,v["part_count"]?.GetValue<int>()??1,v["lib_reference"]?.GetValue<string>()??"")).ToList();
                try
                {
                    var plan=ReannotateCore.Plan(pcb,sch,raw["order"]?.GetValue<string>()??"across-then-down",raw["start_index"]?.GetValue<int>()??1);
                    Console.WriteLine(new JsonObject{{"changes",new JsonArray(plan.Pcb.Changes.Select(c=>(JsonNode?)new JsonObject{{"stable_id",c.StableId},{"before",c.Before},{"after",c.After}}).ToArray())},{"schematic_changes",new JsonArray(plan.Schematic.Select(c=>(JsonNode?)new JsonObject{{"stable_id",c.StableId},{"before",c.Before},{"after",c.After},{"link",c.Link}}).ToArray())},{"unmatched",new JsonArray(plan.Unmatched.Select(u=>(JsonNode?)u).ToArray())}}.ToJsonString());
                }
                catch (AnnotateRefusal refusal) { Console.WriteLine(new JsonObject{{"refusal",refusal.Code},{"status",refusal.Status},{"details",System.Text.Json.JsonSerializer.SerializeToNode(refusal.Details)}}.ToJsonString()); }
                return 0;
            }
            case "annotate-scope":
            {
                // Input: {"paths":[...]} or {"project_path":"..."}; prints the validated sheets or the refusal code.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                try { Console.WriteLine(new JsonObject{{"sheets",new JsonArray(ReannotateCore.Sheets((raw["paths"] as JsonArray)?.Select(v=>v!.GetValue<string>()).ToList(),raw["project_path"]?.GetValue<string>()).Select(v=>(JsonNode?)v).ToArray())}}.ToJsonString()); }
                catch (AnnotateRefusal refusal) { Console.WriteLine(new JsonObject{{"refusal",refusal.Code},{"status",refusal.Status}}.ToJsonString()); }
                return 0;
            }
            case "reannotate-project":
            {
                // Input: {"project_path":"..."}; prints the project's SchDocs or the refusal code.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var project=raw["project_path"]!.GetValue<string>();
                try { Console.WriteLine(new JsonObject{{"sheets",new JsonArray(ReannotateCore.ReannotateProjectSheets(project).Select(v=>(JsonNode?)v).ToArray())}}.ToJsonString()); }
                catch (AnnotateRefusal refusal) { Console.WriteLine(new JsonObject{{"refusal",refusal.Code},{"status",refusal.Status}}.ToJsonString()); }
                return 0;
            }
            case "annotate-readback":
            {
                // Input: {"planned":{"id":"after"},"now":{"id":"designator"}}
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var now=(raw["now"] as JsonObject??[]).ToDictionary(p=>p.Key,p=>p.Value!.GetValue<string>(),StringComparer.OrdinalIgnoreCase);
                var mismatches=ReannotateCore.ReadbackMismatches((raw["planned"] as JsonObject??[]).Select(p=>(p.Key,p.Value!.GetValue<string>())),now);
                Console.WriteLine(new JsonObject{{"mismatches",new JsonArray(mismatches.Select(m=>(JsonNode?)new JsonObject{{"stable_id",m.StableId},{"expected",m.Expected},{"actual",m.Actual}}).ToArray())}}.ToJsonString());return 0;
            }
            case "annotate-restore":
            {
                // Input: {"files":[...],"backups":{"file":"backup"},"hashes":{"file":"sha256"}}; restores byte-exactly or reports the failure.
                // Optional "open_before":[...] and "open_fail":[...]: then the rollback's reopen step runs (open_fail files fail to open).
                var raw=ProviderDocuments.Read(Required(options,"input"));
                List<string> List(string name)=>(raw[name] as JsonArray??[]).Select(v=>v!.GetValue<string>()).ToList();
                var files=List("files");
                Dictionary<string,string> Map(string name)=>(raw[name] as JsonObject??[]).ToDictionary(p=>p.Key,p=>p.Value!.GetValue<string>(),StringComparer.OrdinalIgnoreCase);
                JsonObject output;
                List<string> restored;
                try { restored=ReannotateCore.Restore(files,Map("backups"),Map("hashes")); output=new JsonObject(); }
                catch (IOException error) { restored=[.. (string[])error.Data["restored"]!]; output=new JsonObject{{"error",error.Message},{"failed",System.Text.Json.JsonSerializer.SerializeToNode(error.Data["failed"])}}; }
                output["restored"]=new JsonArray(restored.Select(v=>(JsonNode?)v).ToArray());
                if (raw["open_before"] is not null)
                {
                    var openFail=List("open_fail").ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var (reopened,reopenFailed)=AnnotateApply.ReopenRestored(files,restored,List("open_before").ToHashSet(StringComparer.OrdinalIgnoreCase),file=>{ if (openFail.Contains(file)) throw new IOException("open failed: "+file); });
                    output["reopened"]=new JsonArray(reopened.Select(v=>(JsonNode?)v).ToArray());
                    output["reopen_failed"]=new JsonArray(reopenFailed.Select(v=>(JsonNode?)v.Path).ToArray());
                }
                Console.WriteLine(output.ToJsonString());
                return 0;
            }
            case "pcb-reannotate-apply-report":
            {
                // Same input as pcb-reannotate-plan. Plans, writes the planned designators into the input (the apply's
                // write), re-plans and prints what the apply reports (ReannotateCore.ApplyReport).
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var pcb=(raw["pcb"] as JsonArray??throw new ArgumentException("pcb required")).Select(v=>new ReannotateCore.PcbPart(v!["stable_id"]!.GetValue<string>(),v["side"]?.GetValue<int>()??0,v["designator"]!.GetValue<string>(),v["x"]?.GetValue<long>()??0,v["y"]?.GetValue<long>()??0,v["source_unique_id"]?.GetValue<string>()??"")).ToList();
                var sch=(raw["schematic"] as JsonArray)?.Select(v=>new ReannotateCore.SchPart(v!["stable_id"]!.GetValue<string>(),v["sheet"]?.GetValue<int>()??0,v["designator"]!.GetValue<string>(),v["part_id"]?.GetValue<int>()??1,v["part_count"]?.GetValue<int>()??1,v["lib_reference"]?.GetValue<string>()??"")).ToList();
                var order=raw["order"]?.GetValue<string>()??"across-then-down"; var start=raw["start_index"]?.GetValue<int>()??1;
                try
                {
                    var planned=ReannotateCore.Plan(pcb,sch,order,start);
                    var pcbAfter=planned.Pcb.Changes.ToDictionary(c=>c.StableId,c=>c.After,StringComparer.Ordinal);
                    var schAfter=planned.Schematic.ToDictionary(c=>(c.StableId,c.Sheet),c=>c.After);
                    var second=ReannotateCore.Plan([.. pcb.Select(p=>pcbAfter.TryGetValue(p.StableId,out var a)?p with{Designator=a}:p)],sch?.Select(p=>schAfter.TryGetValue((p.StableId,p.Sheet),out var a)?p with{Designator=a}:p).ToList(),order,start);
                    var report=ReannotateCore.ApplyReport(planned,second);
                    Console.WriteLine(new JsonObject{{"applied_count",planned.Pcb.Changes.Count},{"schematic_applied_count",planned.Schematic.Count},{"schematic_unmatched",new JsonArray(report.SchematicUnmatched.Select(u=>(JsonNode?)u).ToArray())},{"second_plan_empty",report.SecondPlanEmpty},{"second_unmatched",new JsonArray(second.Unmatched.Select(u=>(JsonNode?)u).ToArray())}}.ToJsonString());
                }
                catch (AnnotateRefusal refusal) { Console.WriteLine(new JsonObject{{"refusal",refusal.Code},{"status",refusal.Status}}.ToJsonString()); }
                return 0;
            }
            case "annotate-apply-step":
            {
                // The shared apply decisions (AnnotateApply). Input: {"step":"candidate-gate","files":[...],"candidates":[...],"in_composite"?,"code"}
                // | {"step":"open-before","documents":[{path,open,modified}]} | {"step":"plan-hash","expected","actual","code"}
                // | {"step":"warnings","add":[{code,path,error}],"details"?}. Prints the result or the refusal (code, status, details).
                var raw=ProviderDocuments.Read(Required(options,"input"));
                List<string> Strings(string name)=>(raw[name] as JsonArray??[]).Select(v=>v!.GetValue<string>()).ToList();
                try
                {
                    switch (raw["step"]!.GetValue<string>())
                    {
                        case "candidate-gate":
                            var candidates=Strings("candidates").ToHashSet(StringComparer.OrdinalIgnoreCase);
                            AnnotateApply.RequireCandidateTargets(Strings("files"),candidates.Contains,raw["in_composite"]?.GetValue<bool>()??false,raw["code"]!.GetValue<string>());
                            Console.WriteLine(new JsonObject{{"allowed",true}}.ToJsonString()); break;
                        case "open-before":
                            var open=AnnotateApply.OpenBefore((raw["documents"] as JsonArray??[]).Select(v=>(v!["path"]!.GetValue<string>(),v["open"]?.GetValue<bool>()??false,v["modified"]?.GetValue<bool>()??false)),"unsaved changes");
                            Console.WriteLine(new JsonObject{{"open_before",new JsonArray(open.Order(StringComparer.Ordinal).Select(v=>(JsonNode?)v).ToArray())}}.ToJsonString()); break;
                        case "plan-hash":
                            AnnotateApply.RequirePlanHash(raw["expected"]!.GetValue<string>(),raw["actual"]!.GetValue<string>(),raw["code"]!.GetValue<string>(),"stale plan");
                            Console.WriteLine(new JsonObject{{"allowed",true}}.ToJsonString()); break;
                        case "warnings":
                            var warnings=new AnnotateApply.Warnings();
                            foreach (var item in raw["add"] as JsonArray??[]) warnings.Add(item!["code"]!.GetValue<string>(),item["path"]!.GetValue<string>(),item["error"]!.GetValue<string>());
                            Console.WriteLine(new JsonObject{{"value",System.Text.Json.JsonSerializer.SerializeToNode(warnings.AttachTo(raw["details"]?.DeepClone()))}}.ToJsonString()); break;
                        default: throw new ArgumentException("unknown step");
                    }
                }
                catch (AnnotateRefusal refusal) { Console.WriteLine(new JsonObject{{"refusal",refusal.Code},{"status",refusal.Status},{"details",System.Text.Json.JsonSerializer.SerializeToNode(refusal.Details)}}.ToJsonString()); }
                return 0;
            }
            case "sha256-equal":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                Console.WriteLine(new JsonObject{{"equal",DocumentLifecycleCore.Sha256Equal(raw["left"]?.GetValue<string>(),raw["right"]?.GetValue<string>())}}.ToJsonString());return 0;
            }
            case "lifecycle-pcb-close-plan":
            {
                // QFAULT4: defer a PcbDoc close while another PcbDoc is loaded (DocumentLifecycleCore.PlanPcbCloses).
                var raw=ProviderDocuments.Read(Required(options,"input"));
                static string[] PcbPaths(JsonNode? node)=>(node as JsonArray ?? []).Select(value=>value?.GetValue<string>()).OfType<string>().ToArray();
                var loaded=(raw["loaded"] as JsonArray ?? []).OfType<JsonObject>().Select(value=>(value["path"]?.GetValue<string>() ?? "",value["modified"]?.GetValue<bool>() ?? false)).ToArray();
                var plan=DocumentLifecycleCore.PlanPcbCloses(PcbPaths(raw["closing"]),PcbPaths(raw["deferred"]),loaded);
                static JsonArray PcbArr(string[] values)=>new(values.Select(value=>(JsonNode?)value).ToArray());
                Console.WriteLine(new JsonObject{{"close",PcbArr(plan.Close)},{"defer",PcbArr(plan.Defer)},{"keep_deferred",PcbArr(plan.KeepDeferred)},{"drop_modified",PcbArr(plan.DropModified)},{"drop_gone",PcbArr(plan.DropGone)},{"staying",PcbArr(plan.Staying)}}.ToJsonString());return 0;
            }
            case "lifecycle-workspace-switch":
            {
                // P10-WSOPEN3: is a closed/opened document the expected workspace switch of project_group.import/export?
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var reported=(raw["document_paths"] as JsonArray ?? []).Select(value=>value?.GetValue<string>()).OfType<string>().ToArray();
                Console.WriteLine(new JsonObject{{"expected",DocumentLifecycleCore.WorkspaceSwitchExpected(raw["action"]?.GetValue<string>(),raw["path"]?.GetValue<string>(),reported)}}.ToJsonString());return 0;
            }
            case "export-workspace-subject":
            {
                // F17b: is a modified document the export's own current workspace file (ignored by its unsaved check)?
                var raw=ProviderDocuments.Read(Required(options,"input"));
                Console.WriteLine(new JsonObject{{"subject",DocumentLifecycleCore.ExportWorkspaceSubject(raw["document"]?.GetValue<string>(),raw["workspace"]?.GetValue<string>())}}.ToJsonString());return 0;
            }
            case "lifecycle-workspace-released":
            {
                // F17: is a closed document one the import/export switch reported as released?
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var released=(raw["released_paths"] as JsonArray ?? []).Select(value=>value?.GetValue<string>()).OfType<string>().ToArray();
                Console.WriteLine(new JsonObject{{"released",DocumentLifecycleCore.WorkspaceSwitchReleased(raw["action"]?.GetValue<string>(),raw["path"]?.GetValue<string>(),released)}}.ToJsonString());return 0;
            }
            case "lifecycle-job-end":
            {
                // The job-end route of one open document: queued-job handoff candidate, opened-modified rule (with its verdict) or neither.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                bool Flag(string name)=>raw[name]?.GetValue<bool>()??throw new ArgumentException(name+" required");
                var recorded=Flag("recorded_open"); var modified=Flag("modified_now");
                var rule=DocumentLifecycleCore.ToOpenedModifiedRule(recorded,modified);
                var refusal=rule?DocumentLifecycleCore.OpenedModifiedRefusal(false,raw["action_mutating"]?.GetValue<bool?>(),raw["hash_at_open"]?.GetValue<string>(),raw["hash_now"]?.GetValue<string>(),raw["fingerprint_at_open"]?.GetValue<string>(),raw["fingerprint_now"]?.GetValue<string>()):null;
                Console.WriteLine(new JsonObject{{"handoff_candidate",DocumentLifecycleCore.HandoffCandidate(Flag("owned"),recorded,modified,Flag("file_backed"))},{"opened_modified_rule",rule},{"close_without_saving",rule&&refusal is null},{"refusal",refusal}}.ToJsonString());return 0;
            }
            case "lifecycle-opened-modified":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var refusal=DocumentLifecycleCore.OpenedModifiedRefusal(raw["open_at_job_start"]?.GetValue<bool>()??throw new ArgumentException("open_at_job_start required"),raw["action_mutating"]?.GetValue<bool?>(),raw["hash_at_open"]?.GetValue<string>(),raw["hash_now"]?.GetValue<string>(),raw["fingerprint_at_open"]?.GetValue<string>(),raw["fingerprint_now"]?.GetValue<string>());
                Console.WriteLine(new JsonObject{{"close_without_saving",refusal is null},{"refusal",refusal},{"ownership",refusal is null?DocumentLifecycleCore.OpenedModifiedDiscarded:null}}.ToJsonString());return 0;
            }
            case "validation-findings":
            {
                // Input: {action, action_result, new_error_count, truncated, new_errors:[{message_class,source,text,document,callback_process?}],
                // project_text (the .PrjPcb text), project_path (its full path)}. Output: {run_fails, reason, result (with validation_findings when kept)}.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var errors=(raw["new_errors"] as JsonArray??[]).OfType<JsonObject>().Select(item=>new ValidationFindingsCore.NativeError(item["message_class"]?.GetValue<string>()??"",item["source"]?.GetValue<string>()??"",item["text"]?.GetValue<string>()??"",item["document"]?.GetValue<string>()??"",item["callback_process"]?.GetValue<string>()??"")).ToArray();
                var capture=new ValidationFindingsCore.Capture(raw["new_error_count"]?.GetValue<int>()??0,raw["truncated"]?.GetValue<bool>()??false,errors);
                var result=raw["action_result"]?.DeepClone() as JsonObject;
                var reason=ValidationFindingsCore.Apply(raw["action"]?.GetValue<string>()??"",result,capture,ValidationFindingsCore.ProjectDocuments(raw["project_text"]?.GetValue<string>()??"",raw["project_path"]?.GetValue<string>()??""));
                Console.WriteLine(new JsonObject{{"run_fails",reason is not null},{"reason",reason},{"result",result}}.ToJsonString());return 0;
            }
            case "reported-outputs":
            {
                // Input: {status_report_text, existing:[paths relative to the output folder]}. Output: {reported, missing}.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var text=raw["status_report_text"]?.GetValue<string>()??"";
                var existing=(raw["existing"] as JsonArray??[]).Select(item=>item?.GetValue<string>()??"").ToArray();
                var reported=new JsonArray(ValidationFindingsCore.ReportedFiles(text).Select(value=>(JsonNode?)value).ToArray());
                var missing=new JsonArray(ValidationFindingsCore.MissingReportedFiles(text,existing).Select(value=>(JsonNode?)value).ToArray());
                Console.WriteLine(new JsonObject{{"reported",reported},{"missing",missing}}.ToJsonString());return 0;
            }
            case "outjob-plan-rules":
            {
                // --spec: {existing:[container], wanted:[container], validation:[{container, output, identity?}], files:[...]}.
                var raw=ProviderDocuments.Read(Required(options,"spec"));
                static string[] Names(JsonNode? node)=>(node as JsonArray??[]).Select(item=>item!.GetValue<string>()).ToArray();
                var add=OutJobOutputPlanCore.ContainersToAdd(Names(raw["existing"]),Names(raw["wanted"]));
                var shared=OutJobOutputPlanCore.SharedValidationContainers((raw["validation"] as JsonArray??[]).OfType<JsonObject>().Select(item=>(item["container"]!.GetValue<string>(),item["output"]!.GetValue<string>(),item["identity"]?.GetValue<string>())));
                var sharedNode=new JsonObject();foreach(var (key,value) in shared) sharedNode[key]=new JsonArray(value.Select(name=>(JsonNode?)name).ToArray());
                // files:[{container, output, identity?, writes:[ext]}] -> shared_output_files {container:{EXT:[output]}}.
                var files=OutJobOutputPlanCore.SharedOutputFiles((raw["files"] as JsonArray??[]).OfType<JsonObject>().Select(item=>(item["container"]!.GetValue<string>(),item["output"]!.GetValue<string>(),item["identity"]?.GetValue<string>(),(IReadOnlyList<string>)Names(item["writes"]))));
                var filesNode=new JsonObject();foreach(var (key,value) in files){var exts=new JsonObject();foreach(var (ext,names) in value) exts[ext]=new JsonArray(names.Select(name=>(JsonNode?)name).ToArray());filesNode[key]=exts;}
                Console.WriteLine(new JsonObject{{"add_containers",new JsonArray(add.Select(name=>(JsonNode?)name).ToArray())},{"shared_validation_containers",sharedNode},{"shared_output_files",filesNode}}.ToJsonString());return 0;
            }
            case "restart-rollback":
            {
                // Input: {ledger, records:[{path,backup,pre_sha256,post_sha256}]}: append the records, then run the host's restart restore.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var ledger=raw["ledger"]!.GetValue<string>();
                foreach(var item in (raw["records"] as JsonArray??[]).OfType<JsonObject>())
                    RestartRollbackCore.Append(ledger,new RestartRollbackCore.Entry(item["path"]!.GetValue<string>(),item["backup"]!.GetValue<string>(),item["pre_sha256"]?.GetValue<string>(),item["post_sha256"]!.GetValue<string>()));
                Console.WriteLine(RestartRollbackCore.Restore(ledger).ToJsonString());return 0;
            }
            case "project-folder-snapshot":
            {
                // Input: {project, ignore?:[abs paths], before?:{relative path: sha256}}: without "before" print the capture,
                // with it print the native-save comparison (declared allowed files + unrelated changed/created/removed);
                // with "rollback":[steps] capture, replay the steps, restore and print restored/deleted, pre/post captures and equal.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var project=raw["project"]!.GetValue<string>();
                var ignore=(raw["ignore"] as JsonArray??[]).Select(value=>value!.GetValue<string>()).ToArray();
                if(raw["rollback"] is JsonArray steps)
                {
                    // Rollback mode: capture, replay the steps ({op:"write",path,text}|{op:"delete",path}) as the native save, then restore.
                    var pre=ProjectFolderSnapshot.Capture(project,ignore);
                    foreach(var step in steps.OfType<JsonObject>())
                    {
                        var target=step["path"]!.GetValue<string>();
                        if(step["op"]!.GetValue<string>()=="delete") File.Delete(target); else { Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.WriteAllText(target,step["text"]!.GetValue<string>()); }
                    }
                    var restore=ProjectFolderSnapshot.Restore(pre,project,ignore);
                    var post=ProjectFolderSnapshot.Capture(project,ignore);
                    JsonObject Json(IEnumerable<KeyValuePair<string,string>> pairs){var value=new JsonObject();foreach(var (path,hash) in pairs.OrderBy(pair=>pair.Key,StringComparer.Ordinal)) value[path]=hash;return value;}
                    var report=restore.ToJson();
                    report["pre"]=Json(pre);report["post"]=Json(post);
                    JsonArray Dirs(ProjectFolderSnapshot.Snapshot value)=>new(value.Directories.Order(StringComparer.Ordinal).Select(name=>(JsonNode?)name).ToArray());
                    report["pre_directories"]=Dirs(pre);report["post_directories"]=Dirs(post);
                    report["equal"]=pre.Count==post.Count&&pre.All(pair=>post.TryGetValue(pair.Key,out var hash)&&hash==pair.Value)&&pre.Directories.SetEquals(post.Directories);
                    report["outcome"]=new JsonObject{["changed"]=new JsonArray(restore.Outcome.Changed.Select(value=>(JsonNode?)value).ToArray()),["created"]=new JsonArray(restore.Outcome.Created.Select(value=>(JsonNode?)value).ToArray()),["removed"]=new JsonArray(restore.Outcome.Removed.Select(value=>(JsonNode?)value).ToArray())};
                    Console.WriteLine(report.ToJsonString());return 0;
                }
                if(raw["before"] is not JsonObject before)
                {
                    var capture=new JsonObject();
                    foreach(var (path,hash) in ProjectFolderSnapshot.Capture(project,ignore).OrderBy(pair=>pair.Key,StringComparer.Ordinal)) capture[path]=hash;
                    Console.WriteLine(capture.ToJsonString());return 0;
                }
                var outcome=ProjectFolderSnapshot.Compare(before.ToDictionary(pair=>pair.Key,pair=>pair.Value!.GetValue<string>()),project,ignore);
                Console.WriteLine(new JsonObject{["clean"]=outcome.Clean,["declared"]=outcome.DeclaredJson(),["changed"]=new JsonArray(outcome.Changed.Select(value=>(JsonNode?)value).ToArray()),["created"]=new JsonArray(outcome.Created.Select(value=>(JsonNode?)value).ToArray()),["removed"]=new JsonArray(outcome.Removed.Select(value=>(JsonNode?)value).ToArray())}.ToJsonString());return 0;
            }
            case "input-folder-guard":
            {
                // BATCH-FIX17 F23. Input: {root, steps:[{op:"write",path,text}|{op:"delete",path}]}: capture, replay the
                // steps (the faulted transaction), restore and print the restore report and whether the folder is unchanged.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var guard=InputFolderGuard.Capture(raw["root"]!.GetValue<string>());
                foreach(var step in (raw["steps"] as JsonArray??[]).OfType<JsonObject>())
                {
                    var target=step["path"]!.GetValue<string>();
                    if(step["op"]!.GetValue<string>()=="delete") File.Delete(target); else { Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.WriteAllText(target,step["text"]!.GetValue<string>()); }
                }
                var changedBefore=!guard.Unchanged();
                var restore=guard.Restore();
                Console.WriteLine(new JsonObject{["unchanged_before_restore"]=!changedBefore,["restore"]=restore.ToJson(),["unchanged"]=guard.Unchanged()}.ToJsonString());return 0;
            }
            case "sheet-parent-check":
            {
                // BATCH-FIX17 F24. Input: {project, target}: print the advisory sheet_plan.plan warning (or null).
                var raw=ProviderDocuments.Read(Required(options,"input"));
                Console.WriteLine(new JsonObject{["warning"]=SheetParentCheck.Warning(raw["project"]!.GetValue<string>(),raw["target"]!.GetValue<string>())}.ToJsonString());return 0;
            }
            case "library-identity-resolve":
            {
                // BATCH-FIX22 F30. Input: {library_hashes, library_path, library_key?}: the ledger key sheet_plan/sheet_book use
                // for the bound SchLib (hashing library_path as plan/apply do), how it matched, and the advisory warning.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var ledger=ProviderDocuments.Read(raw["library_hashes"]!.GetValue<string>());
                var library=raw["library_path"]!.GetValue<string>();
                var explicitKey=raw["library_key"]?.GetValue<string>();
                var (key,matchedBy)=SheetDrawingPlanCore.ResolvePublicationKey(ledger,library,explicitKey,explicitKey is null&&File.Exists(library)?FileSha256.Hex(library):null);
                Console.WriteLine(new JsonObject{["key"]=key,["matched_by"]=matchedBy,["warning"]=SheetDrawingPlanCore.RelocatedLibraryWarning(library,key,matchedBy)}.ToJsonString());return 0;
            }
            case "job-stage-timing":
            {
                // BATCH-FIX22 F31. Input: {timings:{stage:ms}, elapsed_ms}: what the dispatcher books when the job throws now.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var timings=new Dictionary<string,double>(StringComparer.Ordinal);
                foreach(var pair in raw["timings"]!.AsObject()) timings[pair.Key]=pair.Value!.GetValue<double>();
                var stage=JobStageTiming.RecordFailure(timings,raw["elapsed_ms"]!.GetValue<double>());
                var output=new JsonObject();
                foreach(var pair in timings) output[pair.Key]=pair.Value;
                Console.WriteLine(new JsonObject{["stage"]=stage,["timings"]=output}.ToJsonString());return 0;
            }
            case "restart-rollback-summary":
                Console.WriteLine(RestartRollbackCore.Summary(ProviderDocuments.Read(Required(options,"input"))).ToJsonString());return 0;
            case "restart-rollback-track":
            {
                // Input: {ledger, steps:[{op:"track",path,backup}|{op:"write",path,text}|{op:"seal"}|{op:"sealed",saved}]}: replay an action's
                // backup-then-save sequence through Track/SealSaved with a ledger recorder attached, then run the restart restore.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var ledger=raw["ledger"]!.GetValue<string>();
                RestartRollbackCore.Attach((path,backup,pre,post)=>RestartRollbackCore.Append(ledger,new RestartRollbackCore.Entry(path,backup,pre,post)));
                try
                {
                    foreach(var step in (raw["steps"] as JsonArray??[]).OfType<JsonObject>())
                    {
                        switch(step["op"]!.GetValue<string>())
                        {
                            case "track": File.Copy(step["path"]!.GetValue<string>(),step["backup"]!.GetValue<string>(),false);RestartRollbackCore.Track(step["path"]!.GetValue<string>(),step["backup"]!.GetValue<string>());break;
                            case "write": File.WriteAllText(step["path"]!.GetValue<string>(),step["text"]!.GetValue<string>());break;
                            case "seal": RestartRollbackCore.SealSaved();break;
                            case "sealed": RestartRollbackCore.Sealed(step["saved"]!.GetValue<bool>());break;
                            default: throw new ArgumentException("unknown op");
                        }
                    }
                }
                finally { RestartRollbackCore.Attach(null); }
                Console.WriteLine(RestartRollbackCore.Restore(ledger).ToJsonString());return 0;
            }
            case "post-job-outcome":
            {
                // Input: {action, check_details, action_result, result_spilled, starts:[{path,existed,length,last_write_utc}],
                // nows:[{path,exists,length,last_write_utc,sha256}], mutating, action_returned, journal:{resources:[{path,existed,sha256}]}}.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var starts=(raw["starts"] as JsonArray??[]).OfType<JsonObject>().Select(item=>new PostJobOutcomeCore.FileAtStart(item["path"]!.GetValue<string>(),item["existed"]!.GetValue<bool>(),item["length"]?.GetValue<long>()??0,item["last_write_utc"]?.GetValue<DateTime>()??default)).ToArray();
                var nows=(raw["nows"] as JsonArray??[]).OfType<JsonObject>().Select(item=>new PostJobOutcomeCore.FileNow(item["path"]!.GetValue<string>(),item["exists"]!.GetValue<bool>(),item["length"]?.GetValue<long>()??0,item["last_write_utc"]?.GetValue<DateTime>()??default,item["sha256"]?.GetValue<string>())).ToArray();
                var applies=PostJobOutcomeCore.Applies(raw["mutating"]?.GetValue<bool?>(),raw["action_returned"]?.GetValue<bool>()??false);
                var result=raw["action_result"];
                Console.WriteLine(new JsonObject{{"applies",applies},{"details",applies?PostJobOutcomeCore.Details(raw["action"]?.GetValue<string>()??"",raw["check_details"],result,raw["result_spilled"]?.GetValue<bool>()??false,result,starts,nows,PostJobOutcomeCore.JournalFiles(raw["journal"])):null}}.ToJsonString());return 0;
            }
            case "host-pin-resolve":
            {
                // Input: {instance_id, pin_root, build_root} -> {state:"none"} | {state:"pinned", release_id, folder} | {error}:
                // the pin + build checks (links, missing files, SHA-256) the registered build runs before loading a pinned build.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                string Text(string key)=>raw[key]?.GetValue<string>()??"";
                try{var resolved=HostPinCore.Resolve(Text("instance_id"),Text("pin_root"),Text("build_root"));
                    Console.WriteLine((resolved is null?new JsonObject{{"state","none"}}:new JsonObject{{"state","pinned"},{"release_id",resolved.Pin.ReleaseId},{"folder",resolved.Folder}}).ToJsonString());}
                catch(Exception ex) when(ex is InvalidDataException or IOException or UnauthorizedAccessException){Console.WriteLine(new JsonObject{{"error",ex.Message}}.ToJsonString());}
                return 0;
            }
            case "host-pin-context":
            {
                // Input: {context, is_default} -> {redirect, source}: only the etch-host-pin context is the pinned copy (HOSTPIN-NONDEFAULT).
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var context=raw["context"]?.GetValue<string>();
                Console.WriteLine(new JsonObject{{"redirect",HostPinCore.ShouldRedirect(context)},{"source",HostPinCore.HostSource(context)}}.ToJsonString());
                return 0;
            }
            case "host-pin-worker-resolve":
            {
                // Input: {name, host_context, host_is_default} -> {source}: shadow | default | host (HOSTPIN-FIX3 worker context rule).
                var raw=ProviderDocuments.Read(Required(options,"input"));
                Console.WriteLine(new JsonObject{{"source",HostPinCore.WorkerResolve(raw["name"]?.GetValue<string>(),raw["host_is_default"]?.GetValue<bool>()??false)}}.ToJsonString());
                return 0;
            }
            case "host-pin-state":
            {
                // Input: {own_pin, loaded_release, context, error} -> {loaded, error}: host_build.pin, never not-loaded without an error.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                string? Value(string key)=>raw[key]?.GetValue<string>();
                var (loaded,error)=HostPinCore.PinState(Value("own_pin"),Value("loaded_release"),Value("context"),Value("error"));
                Console.WriteLine(new JsonObject{{"loaded",loaded},{"error",error}}.ToJsonString());
                return 0;
            }
            case "host-pin-parse":
            {
                // Input: {instance_id, pin:{...}} -> {release_id} or {error}; the rule the registered build applies at Altium start.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                try{var pin=HostPinCore.Parse(raw["instance_id"]?.GetValue<string>()??"",System.Text.Encoding.UTF8.GetBytes(raw["pin"]?.ToJsonString()??"null"));
                    Console.WriteLine(new JsonObject{{"release_id",pin.ReleaseId},{"host_sha256",pin.HostSha256}}.ToJsonString());}
                catch(InvalidDataException ex){Console.WriteLine(new JsonObject{{"error",ex.Message}}.ToJsonString());}
                return 0;
            }
            case "dialog-registry-locate":
            {
                // Input: {loaded:[{name,location,context?}], existing:[paths], refused_roots?:[paths], pin_active?} -> {path}.
                // context = the assembly load context name; a host-pin copy wins only when pin_active (its start succeeded), else it never counts.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var rows=(raw["loaded"] as JsonArray??[]).OfType<JsonObject>().Select(item=>(Name:item["name"]?.GetValue<string>(),Location:item["location"]?.GetValue<string>(),Context:item["context"]?.GetValue<string>())).ToArray();
                var hosts=HostPinCore.ActiveHosts(rows,item=>item.Name,item=>item.Context,raw["pin_active"]?.GetValue<bool>()??false);
                var loaded=rows.Where(item=>item.Name!=DialogRegistryLocator.HostAssemblyName||hosts.Contains(item)).Select(item=>(item.Name,item.Location)).ToArray();
                var existing=new HashSet<string>((raw["existing"] as JsonArray??[]).Select(item=>item!.GetValue<string>()),StringComparer.OrdinalIgnoreCase);
                var refused=raw["refused_roots"] is JsonArray roots?roots.Select(item=>item!.GetValue<string>()).ToArray():null;
                Console.WriteLine(new JsonObject{{"path",DialogRegistryLocator.Resolve(loaded,existing.Contains,refused)}}.ToJsonString());return 0;
            }
            case "lifecycle-try-hash":
            {
                var hash=DocumentLifecycleCore.TryFileSha256(Required(options,"path"));
                Console.WriteLine(new JsonObject{{"sha256",hash},{"refusal",DocumentLifecycleCore.OpenedModifiedRefusal(false,false,"sha256:x",hash,"f","f")}}.ToJsonString());return 0;
            }
            case "project-close-modified":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var members=(raw["members"] as JsonArray??new JsonArray()).Select(m=>(m!["path"]!.GetValue<string>(),m["modified"]!.GetValue<bool>()));
                var modified=DocumentLifecycleCore.ProjectCloseModified(raw["project_path"]!.GetValue<string>(),raw["project_modified"]!.GetValue<bool>(),members);
                Console.WriteLine(new JsonObject{{"modified",new JsonArray(modified.Select(v=>(JsonNode?)v).ToArray())},{"may_close",modified.Length==0}}.ToJsonString());return 0;
            }
            case "project-load-transient":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var refusal=DocumentLifecycleCore.ProjectLoadTransientRefusal(raw["loaded_before_job"]?.GetValue<bool>()??throw new ArgumentException("loaded_before_job required"),raw["modified"]?.GetValue<bool>()??throw new ArgumentException("modified required"),raw["hash_before_load"]?.GetValue<string>(),raw["hash_now"]?.GetValue<string>());
                Console.WriteLine(new JsonObject{{"clear_without_saving",refusal is null},{"refusal",refusal}}.ToJsonString());return 0;
            }
            case "project-opened-modified":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var refusal=DocumentLifecycleCore.ProjectOpenedModifiedRefusal(raw["hash_at_load"]?.GetValue<string>(),raw["hash_now"]?.GetValue<string>(),raw["fingerprint_at_load"]?.GetValue<string>(),raw["fingerprint_now"]?.GetValue<string>());
                Console.WriteLine(new JsonObject{{"close_without_saving",refusal is null},{"refusal",refusal}}.ToJsonString());return 0;
            }
            case "capability-promoted":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var rows=(raw["actions"] as JsonArray??new JsonArray()).OfType<JsonObject>().ToArray();
                JsonArray Pick(Func<string,bool> rule)=>new(rows.Where(r=>rule(r["maturity"]!.GetValue<string>())).Select(r=>(JsonNode?)r["action"]!.GetValue<string>()).ToArray());
                Console.WriteLine(new JsonObject{{"promoted",Pick(CapabilityMaturityCore.Promoted)},{"admitted",Pick(CapabilityMaturityCore.Admitted)}}.ToJsonString());return 0;
            }
            case "read-only-violation":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var violation=ReadOnlyGuardCore.IsReadOnlyViolation(raw["code"]?.GetValue<string>()??throw new ArgumentException("code required"),raw["details"]);
                Console.WriteLine(new JsonObject{{"violation",violation}}.ToJsonString());return 0;
            }
            case "render-frame":
            {
                // F9 zone + D9 region-frame checks (pure); input {"zone": {...}} and/or {"region_frame": {...}}
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var output=new JsonObject();
                if(raw["zone"] is JsonObject z){var (zone,reason)=SchZoneMath.Zone(z["x_mils"]!.GetValue<double>(),z["y_mils"]!.GetValue<double>(),z["width_mils"]!.GetValue<double>(),z["height_mils"]!.GetValue<double>(),z["columns"]!.GetValue<int>(),z["rows"]!.GetValue<int>(),z["margin_mils"]!.GetValue<double>());output["zone"]=zone;output["zone_reason"]=reason;}
                if(raw["region_frame"] is JsonObject f){long[] L(string k)=>f[k]!.AsArray().Select(v=>v!.GetValue<long>()).ToArray();output["looks_absolute"]=RegionFrameCore.LooksAbsolute(L("region_nm"),L("origin_nm"),L("board_bounds_nm"));}
                Console.WriteLine(output.ToJsonString());return 0;
            }
            case "pcb-primitives":
            {
                // AssemblyDesignatorFit + PrimitiveKeyLedger (pure): {"op": "fit"|"ledger", ...}
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var output=new JsonObject();
                switch(raw["op"]?.GetValue<string>())
                {
                    case "fit":
                    {
                        long N(string k)=>raw[k]!.GetValue<long>();
                        var h=AssemblyDesignatorFit.Height(N("long_nm"),N("short_nm"),raw["chars"]!.GetValue<int>());
                        output["height_nm"]=h;output["stroke_nm"]=AssemblyDesignatorFit.Stroke(h);
                        if(raw["expected"] is JsonArray e&&raw["actual"] is JsonArray a)
                            output["matches"]=AssemblyDesignatorFit.Matches(e[0]!.GetValue<long>(),e[1]!.GetValue<long>(),e[2]!.GetValue<long>(),e[3]!.GetValue<double>(),a[0]!.GetValue<long>(),a[1]!.GetValue<long>(),a[2]!.GetValue<long>(),a[3]!.GetValue<double>());
                        break;
                    }
                    case "ledger":
                    {
                        // Sequence of runs against one ledger file: each run {"place":[{index,key,kind}], "remove":[index], "existing":{index:count}} -> decisions, ledger written on success only.
                        var ledgerFile=PrimitiveKeyLedger.PathFor(Required(options,"board"));
                        var runs=new JsonArray();
                        foreach(var run in raw["runs"]!.AsArray())
                        {
                            var ledger=PrimitiveKeyLedger.Parse(File.Exists(ledgerFile)?File.ReadAllText(ledgerFile):null);
                            var existing=run!["existing"] as JsonObject??new JsonObject();
                            var decisions=new JsonArray();var ok=true;
                            var placed=new List<(int,string,string)>();
                            foreach(var item in run["place"]?.AsArray()??[])
                            {
                                var index=item!["index"]!.GetValue<int>();var key=item["key"]!.GetValue<string>();
                                var d=PrimitiveKeyLedger.Check(ledger,index,key,existing[index.ToString(System.Globalization.CultureInfo.InvariantCulture)]?.GetValue<int>()??0);
                                decisions.Add(d);ok&=d is "free" or "proven";placed.Add((index,key,item["kind"]?.GetValue<string>()??""));
                            }
                            if(ok)
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(ledgerFile)!);
                                File.WriteAllText(ledgerFile,PrimitiveKeyLedger.Serialize(PrimitiveKeyLedger.Update(ledger,placed,(run["remove"]?.AsArray()??[]).Select(n=>n!.GetValue<int>()))));
                            }
                            runs.Add(new JsonObject{{"decisions",decisions},{"written",ok}});
                        }
                        output["runs"]=runs;output["ledger_path"]=ledgerFile;output["sidecar"]=Etch.EtchSidecars.IsSidecarName(Etch.EtchSidecars.PrimitiveKeys);
                        break;
                    }
                    case var op: throw new ArgumentException("unknown op "+op);
                }
                Console.WriteLine(output.ToJsonString());return 0;
            }
            case "dfm-fix":
            {
                // DfmFixCore (pure): {"op": "plan"|"gate"|"simulate", "snapshot": {...}, "plan": {...}, ...}
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var snapshot=raw["snapshot"] as JsonObject??new JsonObject();
                string[]? Ids(string k)=>raw[k] is JsonArray a?a.Select(n=>n!.GetValue<string>()).ToArray():null;
                JsonObject output=(raw["op"]?.GetValue<string>()) switch
                {
                    "plan"=>DfmFixCore.Plan(snapshot),
                    "gate"=>DfmFixCore.ApplyGate(raw["allow_copper_changes"]?.GetValue<bool>(),raw["expected_plan_sha256"]?.GetValue<string>(),DfmFixCore.Plan(snapshot),Ids("fixes")) is var g?new JsonObject{{"status",g.Status},{"code",g.Code},{"selected",new JsonArray(g.Selected.Select(x=>(JsonNode?)x).ToArray())}}:new JsonObject(),
                    "simulate"=>DfmFixCore.Simulate(snapshot,DfmFixCore.Plan(snapshot),Ids("fixes")??[]),
                    var op=>throw new ArgumentException("unknown op "+op)
                };
                Console.WriteLine(output.ToJsonString());return 0;
            }
            case "plugin-reliability":
            {
                // PluginReliabilityCore, FileSha256 and AtomicDiagnosticFile; input {"op": "...", ...}
                var raw=ProviderDocuments.Read(Required(options,"input"));
                string? S(string k)=>raw[k]?.GetValue<string>();
                JsonObject output=(raw["op"]?.GetValue<string>()) switch
                {
                    "readback-fallback"=>new JsonObject{{"falls_back",PluginReliabilityCore.ApplyReadbackFallsBack(S("code"))}},
                    "bom-template"=>new JsonObject{{"resolved",PluginReliabilityCore.ResolveBomTemplate(S("project")!,S("template"))}},
                    "track-length"=>PluginReliabilityCore.TrackLength(raw["mm"]!.GetValue<double>(),raw["unreadable"]!.GetValue<int>()) is var (mm,why)?new JsonObject{{"mm",mm},{"reason",why}}:new JsonObject(),
                    "file-sha256"=>new JsonObject{{"hex",FileSha256.Hex(S("path")!)},{"prefixed",FileSha256.Prefixed(S("path")!)}},
                    "sha256-matches"=>new JsonObject{{"matches",FileSha256.Matches(S("expected"),S("actual"))}},
                    "diagnostic-write"=>new JsonObject{{"written",AtomicDiagnosticFile.Write(S("folder")!,S("name")!,S("content")!)}},
                    var op=>throw new ArgumentException("unknown op "+op)
                };
                Console.WriteLine(output.ToJsonString());return 0;
            }
            case "schematic-readback-report":
            {
                // SchematicReadbackReportCore (pure); input {"mismatches": [{id, kind, action, expected, found_by_id}], "readback": [primitive]}
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var mismatches=raw["mismatches"]!.AsArray().Select(m=>new SchematicReadbackReportCore.Mismatch(m!["id"]!.GetValue<string>(),m["kind"]!.GetValue<string>(),m["action"]!.GetValue<string>(),m["expected"],m["found_by_id"])).ToList();
                Console.WriteLine(SchematicReadbackReportCore.Report(mismatches,raw["readback"]!.AsArray().ToList()).ToJsonString());return 0;
            }
            case "recheck-math":
            {
                // RecheckMathCore (pure); input {"op": "...", ...}
                var raw=ProviderDocuments.Read(Required(options,"input"));
                double D(string k)=>raw[k]!.GetValue<double>();int I(string k)=>raw[k]!.GetValue<int>();
                double[] A()=>raw["affine"]!.AsArray().Select(v=>v!.GetValue<double>()).ToArray();
                JsonObject output=(raw["op"]?.GetValue<string>()) switch
                {
                    "arc-length"=>new JsonObject{{"length",RecheckMathCore.ArcLength(D("radius"),D("start_deg"),D("end_deg"))}},
                    "routed-length"=>RecheckMathCore.RoutedLength(D("native_mm"),I("tracks"),I("arcs"),I("pours"),raw["have_copper"]!.GetValue<bool>(),raw["unreadable"]?.GetValue<int>()??0) is var (mm,why)?new JsonObject{{"mm",mm},{"reason",why}}:new JsonObject(),
                    "stable-id"=>new JsonObject{{"id",RecheckMathCore.StableId(raw["parts"]!.AsArray().Select(v=>v!.GetValue<string>()))},{"num",RecheckMathCore.Num(D("number"))}},
                    "viewport"=>RecheckMathCore.ViewportSuggestion(I("width"),I("height"),I("actual_width"),I("actual_height")) is { } s?new JsonObject{{"width",s.Width},{"height",s.Height}}:new JsonObject{{"suggested",null}},
                    "pixel-arc"=>RecheckMathCore.PixelArc(A(),D("cx"),D("cy"),D("radius"),D("start_deg"),D("end_deg")) is var (x,y,r,a,w)?new JsonObject{{"cx",x},{"cy",y},{"r",r},{"start_deg",a},{"sweep_deg",w}}:new JsonObject(),
                    "main-window-ready"=>new JsonObject{{"ready",AltiumStartupCore.MainWindowReady(raw["windows"]!.AsArray().Select(v=>(v![0]!.GetValue<string>(),v[1]!.GetValue<int>(),v[2]!.GetValue<int>())))}},
                    var op=>throw new ArgumentException("unknown op "+op)
                };
                Console.WriteLine(output.ToJsonString());return 0;
            }
            case "copper-net-flood":
            {
                // CopperNetFloodCore (pure); input {"shapes": [{id, kind, layer, multi, net, x1, y1, x2, y2, hw, rect}], "only": [nets]?}
                var raw=ProviderDocuments.Read(Required(options,"input"));
                var shapes=raw["shapes"]!.AsArray().Select(v=>new CopperNetFloodCore.Shape(v!["id"]!.GetValue<string>(),v["kind"]!.GetValue<string>(),v["layer"]!.GetValue<int>(),v["multi"]?.GetValue<bool>()??false,v["net"]?.GetValue<string>(),v["x1"]!.GetValue<double>(),v["y1"]!.GetValue<double>(),v["x2"]!.GetValue<double>(),v["y2"]!.GetValue<double>(),v["hw"]?.GetValue<double>()??0,v["rect"]?.GetValue<bool>()??false)).ToArray();
                var only=raw["only"]?.AsArray().Select(v=>v!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var result=CopperNetFloodCore.Flood(shapes,only);
                var output=new JsonObject{{"assignments",new JsonArray(result.Assignments.Select(v=>(JsonNode)new JsonArray(v.Id,v.Net)).ToArray())},{"conflicts",new JsonArray(result.Conflicts.Select(v=>(JsonNode)new JsonObject{{"ids",new JsonArray(v.Ids.Select(i=>(JsonNode)i).ToArray())},{"nets",new JsonArray(v.Nets.Select(i=>(JsonNode)i).ToArray())}}).ToArray())},{"free_unreached",result.FreeUnreached}};
                Console.WriteLine(output.ToJsonString());return 0;
            }
            case "net-edit-rules":
            {
                // NetEditRulesCore (pure); input {"op": "source", "unique_id"?, "guid"?} | {"op": "member-key", ...}
                //   | {"op": "replan", "from_present", "into", "former_members"?, "nets": {key: net}}
                //   | {"op": "convert-replan", "applied_geometry"?, "replacement_object_id", "matches"}
                //   | {"op": "via-mask", "mode", "expansion_nm"?, "tenting_top", "tenting_bottom", "from_hole_edge"?}
                //   | {"op": "no-change", "kind", "already_applied"?, "assignment_count"?, "net_count"?}
                //   | {"op": "assign-supported", "family"}
                //   | {"op": "explode-source", "kind", "family", "locked"?, "children"} | {"op": "explode-missing", "planned", "before", "after"}
                var raw=ProviderDocuments.Read(Required(options,"input"));
                string? S(string k)=>raw[k]?.GetValue<string>();
                Dictionary<string,int> C(string k)=>raw[k]!.AsObject().ToDictionary(v=>v.Key,v=>v.Value!.GetValue<int>(),StringComparer.Ordinal);
                JsonObject output;
                try
                {
                    output=(raw["op"]?.GetValue<string>()) switch
                    {
                        "source"=>NetEditRulesCore.Source(S("unique_id"),S("guid"),S("fingerprint")) is var s?new JsonObject{{"field",s.Field},{"value",s.Value},{"key",s.Key}}:new JsonObject(),
                        "member-key"=>new JsonObject{{"key",NetEditRulesCore.MemberKey(S("unique_id"),S("geometry_key"))}},
                        "replan"=>new JsonObject{{"decision",NetEditRulesCore.Replan(raw["from_present"]!.GetValue<bool>(),S("into")!,raw["former_members"]?.AsArray().Select(v=>v!.GetValue<string>()).ToArray(),k=>raw["nets"]?[k]?.GetValue<string>()).ToString()}},
                        "convert-replan"=>new JsonObject{{"decision",NetEditRulesCore.ConvertReplanDecision(S("applied_geometry"),raw["replacement_object_id"]!.GetValue<int>(),raw["matches"]!.GetValue<int>()).ToString()}},
                        "via-mask"=>NetEditRulesCore.ParseViaMask(S("mode"),raw["expansion_nm"]?.GetValue<long>(),raw["tenting_top"]?.GetValue<bool>(),raw["tenting_bottom"]?.GetValue<bool>(),raw["from_hole_edge"]?.GetValue<bool>()) is var m?new JsonObject{{"mode",m.Mode},{"expansion_nm",m.ExpansionNm},{"tenting_top",m.TentingTop},{"tenting_bottom",m.TentingBottom},{"from_hole_edge",m.FromHoleEdge}}:new JsonObject(),
                        "shape-match"=>NetEditRulesCore.ShapeGeometry(S("id")!) is { } g?new JsonObject{{"family",g.Family},{"layer",g.Layer},{"matches",NetEditRulesCore.ShapeMatches(g,S("family")!,raw["layer"]!.GetValue<int>(),raw["x1"]!.GetValue<long>(),raw["y1"]!.GetValue<long>(),raw["x2"]!.GetValue<long>(),raw["y2"]!.GetValue<long>())}}:new JsonObject{{"geometry",false}},
                        "net-member-add"=>new JsonObject{{"add",NetEditRulesCore.AddToNetMembers(raw["has_unique_id"]!.GetValue<bool>(),raw["in_component"]!.GetValue<bool>(),raw["member"]!.GetValue<bool>())}},
                        "split-pieces"=>new JsonObject{{"pieces",NetEditRulesCore.ShapeGeometry(S("id")!) is { } sk&&NetEditRulesCore.SplitPieces(sk,raw["rects"]!.AsArray().Select(r=>r!.AsArray().Select(v=>v!.GetValue<long>()).ToArray()).ToList()) is { } sp?new JsonArray(sp.Select(v=>(JsonNode)v).ToArray()):null}},
                        "net-member-recreate"=>new JsonObject{{"recreate",NetEditRulesCore.RecreateForNet(raw["has_unique_id"]!.GetValue<bool>(),raw["in_component"]!.GetValue<bool>())}},
                        "assign-supported"=>new JsonObject{{"supported",NetEditRulesCore.AssignSupported(S("family")!)}},
                        "explode-source"=>new JsonObject{{"group",NetEditRulesCore.ExplodeSource(S("kind")!,S("family")!,raw["locked"]?.GetValue<bool>()??false,raw["children"]!.GetValue<int>())}},
                        "explode-missing"=>new JsonObject{{"missing",new JsonArray(NetEditRulesCore.ExplodeMissing(raw["planned"]!.AsArray().Select(v=>v!.GetValue<string>()),C("before"),C("after")).Select(v=>(JsonNode)v).ToArray())}},
                        "no-change"=>new JsonObject{{"no_change",NetEditRulesCore.NoChange(S("kind")!,raw["already_applied"]?.GetValue<bool>()??false,raw["assignment_count"]?.GetValue<int>(),raw["net_count"]?.GetValue<int>())}},
                        var op=>throw new ArgumentException("unknown op "+op)
                    };
                }
                catch(NetEditRulesCore.RuleException error){output=new JsonObject{{"error",error.Code}};}
                Console.WriteLine(output.ToJsonString());return 0;
            }
            case "pad-copper-contact":
            {
                // PadCopperContactCore (pure); input {"op": "track"|"via"|"rects"|"layers"|"summary", ...}
                var raw=ProviderDocuments.Read(Required(options,"input"));
                double D(string k)=>raw[k]!.GetValue<double>();int I(string k)=>raw[k]!.GetValue<int>();
                double[] R(string k)=>raw[k]!.AsArray().Select(v=>v!.GetValue<double>()).ToArray();
                JsonObject output=(raw["op"]?.GetValue<string>()) switch
                {
                    "track"=>R("pad") is var p?new JsonObject{{"touches",PadCopperContactCore.TrackTouches(D("ax"),D("ay"),D("bx"),D("by"),D("width"),p[0],p[1],p[2],p[3])},{"distance",PadCopperContactCore.SegmentRectDistance(D("ax"),D("ay"),D("bx"),D("by"),p[0],p[1],p[2],p[3])}}:new JsonObject(),
                    "via"=>R("pad") is var p?new JsonObject{{"touches",PadCopperContactCore.ViaTouches(D("cx"),D("cy"),D("diameter"),p[0],p[1],p[2],p[3])}}:new JsonObject(),
                    "rects"=>(R("a"),R("b")) is var (a,b)?new JsonObject{{"touches",PadCopperContactCore.RectsTouch(a[0],a[1],a[2],a[3],b[0],b[1],b[2],b[3])}}:new JsonObject(),
                    "layers"=>new JsonObject{{"share",PadCopperContactCore.LayersShare(I("pad"),I("copper"),I("multi"))}},
                    "summary"=>PadCopperContactCore.Summary(raw["hits"]!.AsArray().Select(v=>(v![0]!.GetValue<string>(),v[1]?.GetValue<string>()))),
                    var op=>throw new ArgumentException("unknown op "+op)
                };
                Console.WriteLine(output.ToJsonString());return 0;
            }
            case "design-churn":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                Dictionary<string,JsonObject> Map(string key)=>(raw[key]?.AsObject()??new JsonObject()).ToDictionary(pair=>pair.Key,pair=>pair.Value!.AsObject(),StringComparer.Ordinal);
                var before=Map("before");var after=Map("after");
                var operations=(raw["operations"]?.AsArray()??[]).Select(v=>v!.GetValue<string>()).ToArray();
                var affected=operations.ToHashSet(StringComparer.Ordinal);
                var keys=DesignChurnCore.OperationComponentKeys(before,operations);
                var pads=(raw["pads"]?.AsArray()??[]).Select(v=>DesignChurnCore.PadArea.FromJson(v!.AsObject())).ToArray();
                var failedChecks=new Dictionary<string,string>(StringComparer.Ordinal);
                var (expected,unrelated,padNet)=DesignChurnCore.Classify(before,after,affected,keys,pads,DesignMerkle.QualifiedHash,failedChecks);
                Console.WriteLine(new JsonObject{
                    ["component_keys"]=new JsonArray(keys.Order(StringComparer.Ordinal).Select(v=>(JsonNode?)v).ToArray()),
                    ["expected"]=new JsonArray(expected.Select(v=>(JsonNode?)v).ToArray()),
                    ["unrelated"]=new JsonArray(unrelated.Select(v=>(JsonNode?)v).ToArray()),
                    ["pad_net_changes"]=new JsonArray(padNet.Select(v=>(JsonNode?)v.ToJson()).ToArray()),
                    ["dependent_changes"]=new JsonArray(padNet.Select(v=>(JsonNode?)v.DependentJson()).ToArray()),
                    ["lock_only"]=new JsonArray(operations.Where(a=>a.StartsWith("pcb/component/",StringComparison.Ordinal)
                        &&raw["desired"]?[a]?["spec"] is JsonObject d&&before.TryGetValue(a,out var o)
                        &&DesignChurnCore.PlacementUnchanged(d,o["spec"] as JsonObject)).Order(StringComparer.Ordinal).Select(v=>(JsonNode?)v).ToArray()),
                    ["detail"]=DesignChurnCore.Describe(unrelated,before,after,DesignMerkle.QualifiedHash,failedChecks)}.ToJsonString());
                return 0;
            }
            case "meander-plan":
            {
                // MeanderCore.Plan (pcb.routing.tuning geometry) for a JSON array of requests; one result object per request.
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                    results.Add((JsonNode?)MeanderCore.ToJson(MeanderCore.Plan(MeanderCore.FromJson(item!.AsObject()))));
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "copper-shape":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                try{var result=CopperGeometryCore.Build(raw,CopperGeometryCore.ParseFilter(raw["filter"]?.AsObject()??new JsonObject()));Console.WriteLine(result.ToJsonString());return 0;}
                catch(CopperGeometryCore.FilterException error){Console.Error.WriteLine(error.Code+": "+error.Message);return 2;}
            }
            case "silk-place":
            case "silk-check":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                try{JsonNode result=args[0]=="silk-place"?SilkPlacementCore.Place(raw):SilkPlacementCore.Check(raw);Console.WriteLine(result.ToJsonString());return 0;}
                catch(SilkPlacementCore.InputException error){Console.Error.WriteLine(error.Code+": "+error.Message);return 2;}
            }
            case "read-flags-check":
            {
                // ReadOnlyFlagsCore / PadModeCore / SilkPlacementCore.SizeClasses for a JSON array of {kind, ...} cases.
                var results = new JsonArray();
                foreach (var item in JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray())
                {
                    var c = item!.AsObject();
                    string? S(string name) => c[name]?.GetValue<string>();
                    System.Text.Json.JsonElement E(string name) => System.Text.Json.JsonDocument.Parse(c[name]!.ToJsonString()).RootElement;
                    results.Add(S("kind") switch
                    {
                        "refusal" => (JsonNode?)ReadOnlyFlagsCore.Refusal(S("hash_before"), S("hash_after"), S("fingerprint_before"), S("fingerprint_after")),
                        "restore_allowed" => ReadOnlyFlagsCore.RestoreAllowed(S("action")),
                        "restored_paths" => new JsonArray(ReadOnlyFlagsCore.RestoredPaths(c["guard"]!.AsArray().Select(n => n!.GetValue<string>()).ToList(), c["report"] as JsonObject).Select(path => (JsonNode?)path).ToArray()),
                        "flag_probe" => FlagProbeSamples.FlagProbeCase(c),
                        "harness_record_type" => Etch.ProviderData.SignalHarnessRecord.StoredType(S("record")) is var h
                            ? new JsonObject { ["type"] = h.Type, ["source"] = h.Source, ["absent"] = h.Absent } : null,
                        "without_derived_extent" => ReadOnlyFlagsCore.WithoutDerivedExtent(S("line")!),
                        "drc_read_flag" => ReadOnlyFlagsCore.DrcReadFlagOutcome(c["initially_modified"]!.GetValue<bool>(), c["modified_now"]!.GetValue<bool>(),
                            c["opened_by_action"]!.GetValue<bool>(), S("refusal")),
                        "failed_read" => ReadOnlyFlagsCore.FailedReadOutcome(c["opened_by_action"]!.GetValue<bool>(), c["still_open"]!.GetValue<bool>(), S("hash_at_start"), S("hash_now")),
                        "quoted_path" => ReadOnlyFlagsCore.QuotedPath(S("message")!),
                        "declared_paths" => new JsonArray(ReadOnlyFlagsCore.DeclaredPaths(E("params"), (c["extensions"] as JsonArray ?? []).Select(v => v!.GetValue<string>()).ToArray()).Select(v => (JsonNode?)v).ToArray()),
                        "missing_declared" => ReadOnlyFlagsCore.MissingIsDeclared(c["read"]!.GetValue<bool>(), S("missing"), c["declared"]!.AsArray().Select(v => v!.GetValue<string>())),
                        "pad_simple" => PadModeCore.SwitchBackToSimple(E("item")),
                        "change_set_decide" => ChangeSetEndCore.Decide(c["open_before"]!.GetValue<bool>(), S("resource_kind")!, c["rolled_back"]!.GetValue<bool>()) is var d
                            ? new JsonObject { ["reopen"] = d.Reopen, ["close"] = d.Close, ["open_kind"] = d.OpenKind, ["unavailable_state"] = d.UnavailableState, ["keep_open_through_verify"] = ChangeSetEndCore.KeepOpenThroughVerify(c["open_before"]!.GetValue<bool>(), S("resource_kind")!) } : null,
                        "change_set_end" => ChangeSetEndCore.State(c["open_before"]!.GetValue<bool>(), c["open_now"]!.GetValue<bool>(), c["modified_now"]!.GetValue<bool>()),
                        "silk_size_classes" => new JsonArray(SilkPlacementCore.SizeClasses(c["parts"]!.AsArray().Select(v => (v![0]!.GetValue<string>(), v[1]!.GetValue<long>(), v[2]!.GetValue<long>())))
                            .Select(v => (JsonNode?)new JsonObject { ["text_height_nm"] = v.TextHeightNm, ["stroke_width_nm"] = v.StrokeWidthNm, ["designators"] = new JsonArray(v.Designators.Select(d => (JsonNode?)d).ToArray()), ["changes"] = new JsonArray(v.Changes.Select(x => (JsonNode?)x.DeepClone()).ToArray()) }).ToArray()),
                        var other => throw new InvalidDataException("unknown kind " + other)
                    });
                }
                Console.WriteLine(results.ToJsonString()); return 0;
            }
            case "components-rotation-plan":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                try{Console.WriteLine(RotationCore.Plan(raw).ToJsonString());return 0;}
                catch(RotationCore.RotationException error){Console.Error.WriteLine(error.Code+": "+error.Message);return 2;}
            }
            case "groups-derive":
            case "groups-plan":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                try{Console.WriteLine((args[0]=="groups-derive"?GroupsCore.Derive(raw):GroupsCore.Plan(raw)).ToJsonString());return 0;}
                catch(GroupsCore.GroupsException error){Console.Error.WriteLine(error.Code+": "+error.Message);return 2;}
            }
            case "room-plan":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                try{Console.WriteLine(RoomPlanCore.Build(raw).ToJsonString());return 0;}
                catch(RoomPlanCore.PlanException error){Console.Error.WriteLine(error.Code+": "+error.Message);return 2;}
            }
            case "placement-plan":
            {
                var raw=ProviderDocuments.Read(Required(options,"input"));
                try{Console.WriteLine(PlacementPlanCore.Build(raw).ToJsonString());return 0;}
                catch(PlacementPlanCore.PlanException error){Console.Error.WriteLine(error.Code+": "+error.Message);return 2;}
            }
            case "status":
            {
                var result=ProjectStatusCore.Build(ProviderDocuments.Read(Required(options,"input")),BoolOption(options,"cached-only"));
                if(options.ContainsKey("output"))ProviderDocuments.Write(Required(options,"output"),result);
                Console.WriteLine(result.ToJsonString());return result["status"]?.GetValue<string>() is "clean" ? 0 : 4;
            }
            case "status-verify":
            {
                var result=ProjectStatusCore.Verify(ProviderDocuments.Read(Required(options,"input")));
                Console.WriteLine(new JsonObject{{"status","verified"},{"content_hash",result["content_hash"]?.DeepClone()},{"project_status",result["status"]?.DeepClone()},{"altium_required",false}}.ToJsonString());return 0;
            }
            case "artifact-store-put":
            {
                var result=ArtifactStoreCore.Put(Required(options,"store"),Required(options,"input"),Required(options,"media-type"),Required(options,"kind"));
                if(options.ContainsKey("output"))ProviderDocuments.Write(Required(options,"output"),result);
                Console.WriteLine(result.ToJsonString());return 0;
            }
            case "artifact-store-verify":
            {
                var reference=ProviderDocuments.Read(Required(options,"reference"));var path=ArtifactStoreCore.Resolve(Required(options,"store"),reference);
                Console.WriteLine(new JsonObject{{"status","verified"},{"sha256",reference["sha256"]?.DeepClone()},{"bytes",reference["bytes"]?.DeepClone()},{"resolved_path",path},{"altium_required",false}}.ToJsonString());return 0;
            }
            case "artifact-store-verify-set":
            {
                var set=ArtifactStoreCore.VerifySet(Required(options,"store"),ProviderDocuments.Read(Required(options,"input")));
                Console.WriteLine(new JsonObject{{"status","verified"},{"content_hash",set["content_hash"]?.DeepClone()},{"artifact_count",set["artifact_count"]?.DeepClone()},{"unique_object_count",set["unique_object_count"]?.DeepClone()},{"altium_required",false}}.ToJsonString());return 0;
            }
            case "artifact-store-build-set":
            {
                var request=ProviderDocuments.Read(Required(options,"input"));var rows=request["artifacts"]?.AsArray().OfType<JsonObject>()??throw new InvalidDataException("artifacts array is required");
                var result=ArtifactStoreCore.BuildSet(Required(options,"store"),rows.Select(row=>(RequiredString(row,"path"),RequiredString(row,"media_type"),RequiredString(row,"logical_kind"))));
                ProviderDocuments.Write(Required(options,"output"),result);Console.WriteLine(result.ToJsonString());return 0;
            }
            case "verify-project-review":
            {
                var result = ProjectReviewCore.VerifyReport(ProviderDocuments.Read(Required(options, "input")));
                JsonObject? artifactSet=null;
                if(options.ContainsKey("store"))
                {
                    artifactSet=result["artifact_set"] as JsonObject??throw new ArtifactStoreException("PROJECT_REVIEW_ARTIFACT_SET_MISSING","project-review report has no content-addressed artifact set");
                    ArtifactStoreCore.VerifySet(Required(options,"store"),artifactSet);
                }
                var response=new JsonObject { ["status"] = "verified", ["content_hash"] = result["content_hash"]!.DeepClone(), ["altium_required"] = false };
                if(artifactSet is not null){response["artifact_set_content_hash"]=artifactSet["content_hash"]?.DeepClone();response["artifact_count"]=artifactSet["artifact_count"]?.DeepClone();}
                Console.WriteLine(response.ToJsonString()); return 0;
            }
            case "lifecycle-memory-ceiling":
            {
                // PS-MEM-PEAK9: effective lifecycle memory ceiling C = min(K, max(cfg, B + H)) and the status it implies for a peak.
                var raw=ProviderDocuments.Read(Required(options,"input"));
                long Num(string name)=>raw[name]?.GetValue<long>()??throw new ArgumentException(name+" required");
                var ceiling=DocumentLifecycleCore.EffectiveMemoryCeiling(Num("configured"),raw["open_baseline"]?.GetValue<long>(),Num("headroom"),Num("hard_cap"));
                var exceeded=DocumentLifecycleCore.MemoryBudgetExceeded(Num("peak"),ceiling);
                var output=new JsonObject{{"ceiling_bytes",ceiling},{"exceeded",exceeded},{"status",exceeded?"failed":"passed"},{"hard_cap_abort",DocumentLifecycleCore.HardCapExceeded(Num("peak"),Num("hard_cap"))}};
                // PS-MEM-PEAK11: restart rules only when the job-end private memory is given: over cfg advisory, over K sticky.
                if(raw["end_private"] is not null)
                {
                    var armed=DocumentLifecycleCore.MemoryRestartArmed(Num("end_private"),Num("hard_cap"));
                    output["memory_restart_required"]=DocumentLifecycleCore.MemoryRestartRequired(Num("end_private"),Num("configured"));
                    output["memory_restart_armed"]=armed;
                    output["restart_required"]=armed;
                }
                Console.WriteLine(output.ToJsonString());return 0;
            }
            case "verify-document-lifecycle":
            {
                var result=DocumentLifecycleCore.Verify(ProviderDocuments.Read(Required(options,"input")));
                Console.WriteLine(new JsonObject { ["status"]="verified",["content_hash"]=result["content_hash"]!.DeepClone(),["report_status"]=result["status"]!.DeepClone(),["altium_required"]=false }.ToJsonString());return 0;
            }
            case "benchmark-project-review":
            {
                var result = ProjectReviewBenchmark.Run(new ProjectReviewBenchmarkOptions(
                    Required(options, "config"), Required(options, "source-root"), Required(options, "candidate-root"),
                    Required(options, "receipt"), Required(options, "source-commit"), Required(options, "mac-host-fingerprint"),
                    Required(options, "vm-configuration-fingerprint"), Required(options, "python"), Required(options, "python-root"),
                    Required(options, "x2-exe"), options.TryGetValue("base-uri", out var baseUris) && baseUris.Count == 1 ? baseUris[0] : "http://127.0.0.1:8766",
                    options.TryGetValue("scheduled-task", out var tasks) && tasks.Count == 1 ? tasks[0] : "EtchPluginLaunch"));
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "verify-project-review-benchmark":
            {
                var result = ProjectReviewBenchmark.Verify(ProviderDocuments.Read(Required(options, "input")));
                Console.WriteLine(new JsonObject { ["status"] = "verified", ["content_hash"] = result["content_hash"]!.DeepClone(), ["altium_required"] = false }.ToJsonString()); return 0;
            }
            case "verify-sync-result":
            {
                var artifact = SyncResultCore.Verify(ProviderDocuments.Read(Required(options, "input")));
                var result = new JsonObject
                {
                    ["status"] = "verified",
                    ["content_hash"] = artifact["content_hash"]!.DeepClone(),
                    ["in_sync"] = artifact["in_sync"]!.DeepClone(),
                    ["difference_count"] = artifact["difference_count"]!.DeepClone(),
                    ["altium_required"] = false
                };
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "replay-sync-result":
            {
                var result = SyncResultCore.Replay(ProviderDocuments.Read(Required(options, "input")));
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "sync-cache-store":
            {
                var result = SyncResultCache.Store(Required(options, "cache-directory"), Required(options, "project"),
                    Required(options, "pcb"), Required(options, "report"), ProviderDocuments.Read(Required(options, "input")));
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "sync-cache-replay":
            {
                var result = SyncResultCache.TryReplay(Required(options, "cache-directory"), Required(options, "project"),
                    Required(options, "pcb"), Required(options, "project-sha256"), Required(options, "pcb-sha256"), Required(options, "report"));
                if (result is null) { Console.WriteLine(new JsonObject { ["status"] = "miss", ["altium_required"] = true }.ToJsonString()); return 3; }
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), result);
                var replay = SyncResultCore.Replay(result); replay["input_key"] = SyncResultCache.InputKey(result);
                Console.WriteLine(replay.ToJsonString()); return 0;
            }
            case "verify-operations-integrated-gate":
            {
                var inputPath = Required(options, "input");
                var result = OperationsIntegratedGate.Verify(ProviderDocuments.Read(inputPath), inputPath);
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString());
                return result["status"]?.GetValue<string>() == "passed" ? 0 : 3;
            }
            case "approval-decision":
            {
                var plan = ProviderDocuments.Read(Required(options, "plan"));
                var decision = ApprovalDecisionCore.Create(
                    plan,
                    Required(options, "principal"),
                    Required(options, "principal-kind"),
                    Required(options, "channel"),
                    Required(options, "mode"),
                    Required(options, "tier"),
                    options.TryGetValue("directive-ref", out var directives) && directives.Count == 1 ? directives[0] : null,
                    long.Parse(Required(options, "decision-unix-ms"), System.Globalization.CultureInfo.InvariantCulture),
                    Required(options,"assertion-hash"));
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), decision);
                Console.WriteLine(decision.ToJsonString());
                return 0;
            }
            case "verify-approval-decision":
            {
                var decision = ApprovalDecisionCore.Verify(ProviderDocuments.Read(Required(options, "decision")));
                Console.WriteLine(new JsonObject
                {
                    ["status"] = "verified",
                    ["decision_hash"] = decision["content_hash"]?.DeepClone(),
                    ["plan_hash"] = decision["plan_hash"]?.DeepClone(),
                    ["principal"] = decision["principal"]?.DeepClone(),
                    ["channel"] = decision["channel"]?.DeepClone(),
                    ["tier"] = decision["tier"]?.DeepClone()
                }.ToJsonString());
                return 0;
            }
            case "release-approval-artifact":
            {
                var artifact = ReleaseApprovalArtifact.Create(
                    ProviderDocuments.Read(Required(options, "plan")),
                    ProviderDocuments.Read(Required(options, "decision")));
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), artifact);
                Console.WriteLine(artifact.ToJsonString());
                return 0;
            }
            case "verify-release-approval-artifact":
            {
                var result = ReleaseApprovalArtifact.Verify(ProviderDocuments.Read(Required(options, "input")));
                Console.WriteLine(result.ToJsonString());
                return 0;
            }
            case "sync-document-contract":
            {
                var path = options.TryGetValue("path", out var paths) && paths.Count == 1 ? paths[0] : null;
                var result = ManagedDocumentSyncContract.Describe(path);
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString());
                return result["classification"]?["managed"]?.GetValue<bool>() == false ? 3 : 0;
            }
            case "validate-sheet-plan":
            {
                var plan = ProviderDocuments.Read(Required(options, "plan"));
                JsonObject? publication = options.ContainsKey("library-hashes") ? ProviderDocuments.Read(Required(options, "library-hashes")) : null;
                JsonObject? bundle = options.ContainsKey("schlib-bundle") ? ProviderDocuments.Read(Required(options, "schlib-bundle")) : null;
                var key = options.ContainsKey("library-key") ? Required(options, "library-key") : null;
                var result = SheetDrawingPlanCore.Validate(plan, publication, key, bundle);
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString());
                return result["violation_count"]?.GetValue<int>() == 0 ? 0 : 3;
            }
            case "component-link-path":
            {
                var field = Required(options, "field");
                var normalised = ComponentLinkPathCore.Normalise(Required(options, "path"));
                var reply = new JsonObject { ["field"] = field, ["normalised"] = normalised };
                if (options.ContainsKey("stored"))
                    reply["same"] = ComponentLinkPathCore.Same(Required(options, "stored"), normalised);
                if (ComponentLinkPathCore.KindError(field, normalised) is { } message)
                {
                    reply["error_code"] = ComponentLinkPathCore.KindInvalid;
                    reply["message"] = message;
                    Console.WriteLine(reply.ToJsonString());
                    return 3;
                }
                Console.WriteLine(reply.ToJsonString());
                return 0;
            }
            case "resolve-component-selectors":
            {
                var components = JsonNode.Parse(File.ReadAllText(Required(options, "components")))!.AsArray()
                    .Select(node => new ComponentSelectorCore.Candidate(node!["stable_id"]!.GetValue<string>(), node["designator"]!.GetValue<string>())).ToArray();
                var operations = new JsonArray();
                var resolved = new JsonArray();
                foreach (var node in JsonNode.Parse(File.ReadAllText(Required(options, "operations")))!.AsArray())
                {
                    var resolution = ComponentSelectorCore.Resolve(node!.AsObject(), components);
                    if (resolution.ErrorCode is not null)
                    {
                        Console.WriteLine(new JsonObject { ["error_code"] = resolution.ErrorCode, ["message"] = resolution.Message,
                            ["candidates"] = new JsonArray(resolution.Candidates.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()) }.ToJsonString());
                        return 3;
                    }
                    operations.Add(resolution.Operation!.DeepClone());
                    resolved.Add(ComponentSelectorCore.Resolved(resolution));
                }
                Console.WriteLine(new JsonObject { ["operations"] = operations, ["resolved"] = resolved }.ToJsonString());
                return 0;
            }
            case "plan-sheet-book":
            {
                var desired = ProviderDocuments.Read(Required(options, "desired"));
                var validation = SheetDrawingPlanCore.Validate(desired);
                if (validation["violation_count"]?.GetValue<int>() != 0)
                {
                    Console.WriteLine(validation.ToJsonString());
                    return 3;
                }
                var prior = options.ContainsKey("prior") ? ProviderDocuments.Read(Required(options, "prior")) : null;
                if (prior is not null && SheetDrawingPlanCore.Validate(prior)["violation_count"]?.GetValue<int>() != 0)
                    throw new InvalidDataException("Prior sheet book is invalid.");
                var result = SheetDrawingBookPlanCore.Build(desired, prior);
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString());
                return 0;
            }
            case "verify-sheet-book-netlist":
            {
                var plan = ProviderDocuments.Read(Required(options, "plan"));
                var validation = SheetDrawingPlanCore.Validate(plan);
                if (validation["violation_count"]?.GetValue<int>() != 0)
                {
                    Console.WriteLine(validation.ToJsonString());
                    return 3;
                }
                var compiled = ProviderDocuments.Read(Required(options, "compiled"));
                var result = SheetDrawingBookNetlistCore.Verify(plan, compiled);
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString());
                return result["match"]!.GetValue<bool>() ? 0 : 3;
            }
            case "publish-library-hash":
            {
                var output = Required(options, "output");
                var publication = File.Exists(output) ? ProviderDocuments.Read(output) : new JsonObject();
                SheetDrawingPlanCore.PublishLibraryHash(publication, Required(options, "library-key"), Required(options, "bundle-content-hash"), Required(options, "native-sha256"));
                ProviderDocuments.Write(output, publication);
                Console.WriteLine(publication.ToJsonString());
                return 0;
            }
            case "bind-sheet-plan":
            {
                var source = ProviderDocuments.Read(Required(options, "plan"));
                var replace = options.TryGetValue("replace-local-ports-with-labels", out var values) && values.Count == 1 && bool.Parse(values[0]);
                var prior = options.TryGetValue("prior-sheet-state", out var priorValues) && priorValues.Count == 1 ? priorValues[0] : "new";
                var result = SheetDrawingPlanCore.BindCandidate(source, Required(options, "schlib-content-hash"), replace, prior);
                ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString());
                return 0;
            }
            case "pull-sheet-plan":
            {
                var source = ProviderDocuments.Read(Required(options, "plan"));
                var state = options.TryGetValue("sheet-state-hash", out var stateValues) && stateValues.Count == 1 ? stateValues[0] : SheetDrawingPlanCore.SheetStateHash(source);
                var result = SheetDrawingPlanCore.PulledPlan(source, state);
                ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(new JsonObject { ["sheet_state_hash"] = state, ["prior_sheet_state"] = result["bindings"]!["prior_sheet_state"]!.DeepClone() }.ToJsonString());
                return 0;
            }
            case "build-design-bundle":
            {
                var input = ProviderDocuments.Read(Required(options, "input"));
                var result = DesignMerkle.BuildBundle(input, Required(options, "output"));
                Console.WriteLine(result.ToJsonString());
                return 0;
            }
            case "verify-design-bundle":
            {
                var result = DesignMerkle.VerifyBundle(Required(options, "manifest"), Required(options, "objects"));
                Console.WriteLine(result.ToJsonString());
                return 0;
            }
            case "project-pcb-snapshot":
            {
                var snapshot = ProviderDocuments.Read(Required(options, "snapshot"));
                JsonObject? prior = null;
                if (options.ContainsKey("prior-manifest") || options.ContainsKey("prior-objects"))
                    prior = DesignMerkle.ReadCollections(Required(options, "prior-manifest"), Required(options, "prior-objects"));
                var projection = PcbMirrorCodec.Project(snapshot, prior, options.TryGetValue("policy-hash", out var policies) && policies.Count == 1 ? policies[0] : PcbMirrorCodec.DefaultPolicyHash);
                var output = Required(options, "output");
                var built = DesignMerkle.BuildBundle(projection.BundleInput, output);
                var verified = DesignMerkle.VerifyBundle(Path.Combine(output, "manifest.json"), output);
                Console.WriteLine(new JsonObject
                {
                    ["status"] = "projected", ["dirty_count"] = projection.DirtyAddresses.Length,
                    ["reused_count"] = projection.ReusedAddresses.Length, ["removed_count"] = projection.RemovedAddresses.Length,
                    ["object_count"] = built["object_count"]?.DeepClone(), ["verified"] = verified
                }.ToJsonString());
                return 0;
            }
            case "compiled-identity-census":
            {
                // VariantMirrorCodec.CompiledIdentities over {variant_names, rows} (the H4 multipart guard in design.variant.pull).
                var census = ProviderDocuments.Read(Required(options, "census"));
                var names = census["variant_names"]!.AsArray().Select(value => value!.GetValue<string>());
                var rows = census["rows"]!.AsArray().Select(value => value!.AsObject());
                var identities = new JsonArray();
                foreach (var identity in VariantMirrorCodec.CompiledIdentities(rows, names))
                    identities.Add(identity);
                Console.WriteLine(new JsonObject { ["identities"] = identities }.ToJsonString());
                return 0;
            }
            case "project-variant-snapshot":
            {
                // Altium-free projection of a design.variant.pull native snapshot; prints the loss blockers.
                var projection = VariantMirrorCodec.Project(ProviderDocuments.Read(Required(options, "snapshot")));
                var loss = projection.BundleInput["loss_report"]!.AsObject();
                if (options.ContainsKey("output"))
                    _ = DesignMerkle.BuildBundle(projection.BundleInput, Required(options, "output"));
                Console.WriteLine(new JsonObject { ["status"] = "projected", ["complete"] = loss["complete"]?.DeepClone(),
                    ["blockers"] = loss["blockers"]?.DeepClone(), ["resources"] = projection.BundleInput["collections"]?["resources"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "project-mba-snapshot":
            {
                var snapshot = ProviderDocuments.Read(Required(options, "snapshot"));
                var bindings = ProviderDocuments.Read(Required(options, "bindings"));
                JsonObject? prior = null;
                if (options.ContainsKey("prior-manifest") || options.ContainsKey("prior-objects"))
                    prior = DesignMerkle.ReadCollections(Required(options, "prior-manifest"), Required(options, "prior-objects"));
                var projection = MbaMirrorCodec.Project(snapshot, bindings, prior);
                var output = Required(options, "output");
                var built = DesignMerkle.BuildBundle(projection.BundleInput, output);
                var verified = DesignMerkle.VerifyBundle(Path.Combine(output, "manifest.json"), output);
                Console.WriteLine(new JsonObject { ["status"]="projected",["dirty_count"]=projection.DirtyAddresses.Length,
                    ["reused_count"]=projection.ReusedAddresses.Length,["removed_count"]=projection.RemovedAddresses.Length,
                    ["object_count"]=built["object_count"]?.DeepClone(),["verified"]=verified }.ToJsonString());
                return 0;
            }
            case "workspace-query":
            {
                var result=WorkspaceMirrorCodec.Query(Required(options,"manifest"),Required(options,"objects"));if(options.ContainsKey("output"))ProviderDocuments.Write(Required(options,"output"),result);Console.WriteLine(result.ToJsonString());return 0;
            }
            case "workspace-native-input":
            {
                var root=Required(options,"objects");var value=WorkspaceMirrorCodec.NativeInput(DesignMerkle.ReadCollections(Required(options,"manifest"),root),Required(options,"target"));File.WriteAllText(Required(options,"output"),value,new UTF8Encoding(false));Console.WriteLine(new JsonObject{{"status","written"},{"bytes",Encoding.UTF8.GetByteCount(value)},{"sha256","sha256:"+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()}}.ToJsonString());return 0;
            }
            case "diff-design-bundles":
            {
                var result = DesignMerkle.DiffBundles(Required(options, "before-manifest"), Required(options, "before-objects"), Required(options, "after-manifest"), Required(options, "after-objects"));
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString());
                return 0;
            }
            case "plan-variants":
            {
                // Altium-free project-variants plan (the same core design.variant.plan and the post-apply convergence check use).
                var plan = VariantPlanCore.Build(Required(options, "desired-manifest"), Required(options, "desired-objects"),
                    Required(options, "observed-manifest"), Required(options, "observed-objects"));
                Console.WriteLine(new JsonObject { ["status"] = "planned", ["operations"] = plan["operations"]?.DeepClone(),
                    ["blockers"] = plan["blockers"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "approve-variant-plan":
            {
                var ledger = VariantPlanCore.ApprovalLedger(ProviderDocuments.Read(Required(options, "request")), Required(options, "approved-by")); DesignMerkle.WriteBomFree(Required(options, "output"), ledger, true);
                Console.WriteLine(new JsonObject { ["status"] = "approved", ["request_hash"] = ledger["request_hash"]?.DeepClone(), ["approval_count"] = ledger["approvals"]?.AsArray().Count, ["ledger_hash"] = ledger["content_hash"]?.DeepClone() }.ToJsonString()); return 0;
            }
            case "variant-approval-subject":
            {
                // N3: the document etch release approve seals for a variant plan, exactly as design.variant.plan/delete_plan write it.
                var subject = VariantPlanCore.ApprovalSubject(ProviderDocuments.Read(Required(options, "plan")));
                ProviderDocuments.Write(Required(options, "output"), subject);
                Console.WriteLine(new JsonObject { ["status"] = "subject", ["subject_hash"] = subject["content_hash"]?.DeepClone(), ["variant_plan_hash"] = subject["variant_plan_hash"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "plan-variant-delete":
            {
                var observation = ProviderDocuments.Read(Required(options, "observation"));
                var unapproved = VariantPlanCore.BuildDelete(observation);
                var request = VariantPlanCore.ApprovalRequest(unapproved);
                JsonArray? approvals = options.ContainsKey("approval-ledger")
                    ? VariantPlanCore.RequireApprovalLedger(ProviderDocuments.Read(Required(options, "approval-ledger")), request)
                    : null;
                var plan = approvals is null ? unapproved : VariantPlanCore.BuildDelete(observation, approvals);
                DesignMerkle.WriteBomFree(Required(options, "output"), plan, true);
                if (options.ContainsKey("approval-request"))
                    DesignMerkle.WriteBomFree(Required(options, "approval-request"), request, true);
                Console.WriteLine(new JsonObject { ["status"] = plan["blockers"]?.AsArray().Count == 0 ? "planned" : "blocked", ["plan_hash"] = plan["content_hash"]?.DeepClone(), ["approval_request_hash"] = request["content_hash"]?.DeepClone(), ["summary"] = plan["summary"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "design-plan-converged":
            {
                // Second-plan convergence check of design.pcb.apply (DesignPlanCore.ConvergedAfterCreate).
                var first = JsonNode.Parse(File.ReadAllText(Required(options, "first-plan")))!.AsObject();
                var second = JsonNode.Parse(File.ReadAllText(Required(options, "second-plan")))!.AsObject();
                Console.WriteLine(new JsonObject { ["converged"] = DesignPlanCore.ConvergedAfterCreate(first, second) }.ToJsonString());
                return 0;
            }
            case "plan-design-pcb":
            {
                // --state FILE: the project state file (a missing file is the empty state); --import-state true: the
                // explicit import of in-memory "etch:" marker ownership (design.pcb.apply import_state).
                var state = options.ContainsKey("state") ? ProjectStateCore.Load(Required(options, "state")) : null;
                var importState = options.ContainsKey("import-state") && Required(options, "import-state") == "true";
                var unapproved = DesignPlanCore.BuildPcbPlan(
                    Required(options, "desired-manifest"), Required(options, "desired-objects"),
                    Required(options, "observed-manifest"), Required(options, "observed-objects"),
                    Required(options, "migration-fingerprint"), null, state, importState);
                var request = DesignPlanCore.ApprovalRequest(unapproved);
                // Same ledger read and mapping as design.pcb.plan/apply (APPROVAL_INPUT_INVALID).
                JsonArray? approvals = options.ContainsKey("approval-ledger")
                    ? DesignPlanCore.RequireApprovalLedgerFile(Required(options, "approval-ledger"), request)
                    : null;
                var plan = approvals is null ? unapproved : ApprovalInputs.Core(() => DesignPlanCore.BuildPcbPlan(
                    Required(options, "desired-manifest"), Required(options, "desired-objects"),
                    Required(options, "observed-manifest"), Required(options, "observed-objects"),
                    Required(options, "migration-fingerprint"), approvals, state, importState));
                DesignMerkle.WriteBomFree(Required(options, "output"), plan, true);
                if (options.ContainsKey("approval-request"))
                    DesignMerkle.WriteBomFree(Required(options, "approval-request"), request, true);
                Console.WriteLine(new JsonObject { ["status"] = plan["blockers"]?.AsArray().Count == 0 ? "planned" : "blocked", ["plan_hash"] = plan["content_hash"]?.DeepClone(), ["summary"] = plan["summary"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "polygon-apply-target":
            {
                // PolygonApplyTarget (POUR-MOVED4) for a JSON list of {desired, observed}.
                var specs = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsArray();
                var output = new JsonArray(specs.Select(item =>
                {
                    var (uniqueId, name) = PolygonApplyTarget.Resolve(item!["desired"]!.AsObject(), item["observed"] as JsonObject);
                    return (JsonNode?)new JsonObject { ["unique_id"] = uniqueId, ["name"] = name };
                }).ToArray());
                Console.WriteLine(output.ToJsonString());
                return 0;
            }
            case "apply-step-trace":
            {
                // ApplyStepTrace (POURCONV5): {steps: [[phase, address, native_call]...], error, setters} -> the failed step.
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                var trace = new ApplyStepTrace();
                foreach (var step in spec["steps"]!.AsArray())
                    trace.Step(step![0]!.GetValue<string>(), step[1]?.GetValue<string>(), step[2]!.GetValue<string>());
                var error = spec["error"]!.GetValue<string>();
                Console.WriteLine(new JsonObject { ["failed_step"] = trace.Failure(spec["setters"]!.GetValue<int>()), ["error"] = trace.Describe(error) }.ToJsonString());
                return 0;
            }
            case "project-state-after-apply":
            {
                // The project state after an apply (ProjectStateCore.AfterApply over the read-back bundle).
                var state = ProjectStateCore.Load(Required(options, "state"));
                var plan = JsonNode.Parse(File.ReadAllText(Required(options, "plan"))) as JsonObject
                    ?? throw new InvalidDataException("Invalid design plan.");
                var after = DesignPlanCore.ReadIndex(Required(options, "observed-manifest"), Required(options, "observed-objects"));
                var desired = options.ContainsKey("desired-manifest")
                    ? DesignPlanCore.ReadIndex(Required(options, "desired-manifest"), Required(options, "desired-objects")) : null;
                var before = options.ContainsKey("before-manifest")
                    ? DesignPlanCore.ReadIndex(Required(options, "before-manifest"), Required(options, "before-objects")) : null;
                var hash = ProjectStateCore.Write(Required(options, "output"), ProjectStateCore.AfterApply(state, plan, after, desired, before, out var rekeyed));
                Console.WriteLine(new JsonObject { ["status"] = "written", ["state_hash"] = hash, ["rekeyed_rows"] = rekeyed }.ToJsonString());
                return 0;
            }
            case "project-state-board-rules":
            {
                // The project state after `etch board apply` wrote rules (ProjectStateCore.WithBoardRules, AUTH2):
                // --changes is {"created": [rule, ...], "removed": [name, ...]}.
                var state = ProjectStateCore.Load(Required(options, "state"));
                var changes = JsonNode.Parse(File.ReadAllText(Required(options, "changes"))) as JsonObject
                    ?? throw new InvalidDataException("Invalid board rule changes.");
                var created = (changes["created"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                var removed = (changes["removed"] as JsonArray ?? []).Select(node => node!.GetValue<string>()).ToList();
                var hash = ProjectStateCore.Write(Required(options, "output"),
                    ProjectStateCore.WithBoardRules(state, Required(options, "pcb"), created, removed));
                Console.WriteLine(new JsonObject { ["status"] = "written", ["state_hash"] = hash }.ToJsonString());
                return 0;
            }
            case "verify-approval-inputs":
            {
                // The generic approval_path channel exactly as every attributed apply runs it:
                // plan-independent preflight, then (with --plan) the plan-bound checks and replay guard.
                var (approval, decision) = ApprovalInputs.ReadApproval(Required(options, "approval"));
                var ledger = ApprovalInputs.ReadAttributionLedger(Required(options, "ledger"));
                if (options.ContainsKey("plan"))
                {
                    ApprovalInputs.Bind(approval, decision, ApprovalInputs.Read(Required(options, "plan")));
                    ApprovalInputs.RequireNotReplayed(ledger, decision["content_hash"]!.GetValue<string>());
                }
                Console.WriteLine(new JsonObject { ["status"] = options.ContainsKey("plan") ? "bound" : "preflighted", ["decision_hash"] = decision["content_hash"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "approval-mint":
            {
                // plan.approve's minting exactly as the plugin runs it (ApprovalAuthority.Mint) with the key in
                // --authority-dir (the plugin uses its instance folder). The output is stamped like the plugin's.
                var planPath = Required(options, "plan");
                var reviewPath = Required(options, "review");
                var plan = ApprovalInputs.ReadPlan(planPath);
                var review = ApprovalInputs.ReadReview(reviewPath, plan);
                var approval = ApprovalAuthority.Mint(plan, planPath, review, reviewPath, ApprovalInputs.Read(Required(options, "assertion")),
                    Allowlist(options), Required(options, "tier"), options.TryGetValue("directive-ref", out var mintDirective) && mintDirective.Count == 1 ? mintDirective[0] : null,
                    long.Parse(Required(options, "decision-unix-ms"), System.Globalization.CultureInfo.InvariantCulture),
                    ApprovalKeyStore.LoadOrCreate(Required(options, "authority-dir")));
                approval["content_hash"] = ProviderDocuments.QualifiedHash(approval);
                DesignMerkle.WriteBomFree(Required(options, "output"), approval, true);
                Console.WriteLine(new JsonObject { ["status"] = "approved", ["decision_hash"] = approval["decision_hash"]?.DeepClone(), ["approval_hash"] = approval["content_hash"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "verify-approval-authority":
            {
                // The attributed-apply checks exactly as the plugin runs them: structural read, host seal and pinned
                // assertion (ApprovalAuthority.RequireSealed), plan binding, caller ledger (audit), plugin-owned ledger;
                // --consume records consumption in the plugin-owned ledger under --authority-dir like a committed apply.
                var authority = Required(options, "authority-dir");
                var (approval, decision) = ApprovalInputs.ReadApproval(Required(options, "approval"));
                ApprovalAuthority.RequireSealed(approval, decision, ApprovalKeyStore.LoadOrCreate(authority), Allowlist(options));
                var ledger = ApprovalInputs.ReadAttributionLedger(Required(options, "ledger"));
                ApprovalInputs.Bind(approval, decision, ApprovalInputs.Read(Required(options, "plan")));
                var decisionHash = decision["content_hash"]!.GetValue<string>();
                ApprovalInputs.RequireNotReplayed(ledger, decisionHash);
                ApprovalLedgerStore.RequireUnused(authority, decisionHash);
                if (options.ContainsKey("consume"))
                    ApprovalLedgerStore.Consume(authority, decisionHash, new JsonObject { ["decision_hash"] = decisionHash, ["plan_hash"] = decision["plan_hash"]?.DeepClone() });
                Console.WriteLine(new JsonObject { ["status"] = options.ContainsKey("consume") ? "consumed" : "bound", ["decision_hash"] = decisionHash }.ToJsonString());
                return 0;
            }
#if ETCH_TEST_HOST_APPROVALS
            case "test-host-approval-gate":
            {
                // TEST-ONLY host gate exactly as the plugin runs it. Without --host-flag the flag reader throws,
                // proving the gate refuses the primary/non-host instances before reading host configuration.
                var paths = (options.TryGetValue("path", out var supplied) ? supplied : []).Select(value =>
                {
                    var split = value.IndexOf('=');
                    return split < 0 ? throw new ArgumentException("--path must be field=value") : (value[..split], (string?)value[(split + 1)..]);
                }).ToArray();
                TestHostApprovalCore.RequirePermitted(Required(options, "instance"), () => options.ContainsKey("host-flag") ? BoolOption(options, "host-flag") : throw new InvalidOperationException("host configuration was read"), paths);
                Console.WriteLine(new JsonObject { ["status"] = "permitted", ["test_only"] = true }.ToJsonString());
                return 0;
            }
#endif
            case "annotation-swap-pad-owner-selftest":
            {
                // AnnotationSwapPadOwnerCore: single-walk pad ownership rows vs the former per-component scan on a synthetic board.
                var result = AnnotationSwapPadOwnerCore.SelfTest(int.Parse(Required(options, "components")), int.Parse(Required(options, "pads-per-component")), int.Parse(Required(options, "seed")));
                Console.WriteLine(result.ToJsonString());
                return result["identical"]!.GetValue<bool>() && result["eligible"]!.GetValue<bool>() ? 0 : 3;
            }
            case "annotation-link-sibling":
            {
                // The plugin's LinkState multipart check: --uid <schematic UID> --part uid=designator,part_id,max_part_count ...
                // --pcb <schematic-key UID>=<PCB designator> ...
                var parts = (options.TryGetValue("part", out var partValues) ? partValues : []).Select(value =>
                {
                    var split = value.IndexOf('=');
                    var fields = split < 0 ? [] : value[(split + 1)..].Split(',');
                    return fields.Length == 3 ? new AnnotationLinkCore.SchematicPart(value[..split], fields[0], int.Parse(fields[1]), int.Parse(fields[2])) : throw new ArgumentException("--part must be uid=designator,part_id,max_part_count");
                }).ToArray();
                var pcb = (options.TryGetValue("pcb", out var pcbRows) ? pcbRows : []).Select(value =>
                {
                    var split = value.IndexOf('=');
                    return split < 0 ? throw new ArgumentException("--pcb must be uid=designator") : (Uid: value[..split], Designator: value[(split + 1)..]);
                }).ToDictionary(row => row.Uid, row => row.Designator, StringComparer.OrdinalIgnoreCase);
                Console.WriteLine(new JsonObject { ["status"] = "ok", ["linked"] = AnnotationLinkCore.LinkedThroughSibling(Required(options, "uid"), parts, pcb) }.ToJsonString());
                return 0;
            }
            case "annotation-link-keys":
            {
                // The plugin's PCB-to-schematic UID mapping: --pcb <PCB source UID> ... --schematic <schematic UID> ...
                var keys = AnnotationLinkCore.SchematicKeys(options.TryGetValue("pcb", out var pcbValues) ? pcbValues : [], options.TryGetValue("schematic", out var schematicValues) ? schematicValues : []);
                var body = new JsonObject();
                foreach (var pair in keys.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    body[pair.Key] = pair.Value;
                Console.WriteLine(new JsonObject { ["status"] = "ok", ["keys"] = body }.ToJsonString());
                return 0;
            }
            case "annotation-link-target":
            {
                // The plugin's CompiledNetTopology target test: --target <schematic UID> --pin <compiled pin part UID> ... --schematic <schematic UID> ...
                var pins = (options.TryGetValue("pin", out var pinValues) ? pinValues : []).ToArray();
                var flags = AnnotationLinkCore.TargetPins(pins, Required(options, "target"), options.TryGetValue("schematic", out var schematicUids) ? schematicUids : []);
                Console.WriteLine(new JsonObject { ["status"] = "ok", ["target"] = new JsonArray(flags.Select(flag => (JsonNode?)flag).ToArray()) }.ToJsonString());
                return 0;
            }
            case "reverse-sync-blocking":
            {
                // The plugin's Update Schematics refusal under keep-unrelated: --row id,unsupported,connectivity ... --preflight id,valid_update_source ...
                static bool Flag(string value) => value.Trim() == "1";
                var rows = (options.TryGetValue("row", out var rowValues) ? rowValues : []).Select(value => value.Split(',')).Select(parts => new ReverseSyncKeepCore.Row(parts[0], Flag(parts[1]), Flag(parts[2]))).ToArray();
                var preexisting = ReverseSyncKeepCore.PreexistingTargetOnly((options.TryGetValue("preflight", out var preflightValues) ? preflightValues : []).Select(value => value.Split(',')).Select(parts => (parts[0], Flag(parts[1]))));
                Console.WriteLine(new JsonObject { ["status"] = "ok", ["blocking"] = new JsonArray(ReverseSyncKeepCore.Blocking(rows, preexisting).Select(index => (JsonNode?)index).ToArray()) }.ToJsonString());
                return 0;
            }
            case "annotation-link-verify":
            {
                // The plugin's VerifyLinks comparison: --before/--after uid=schematic,pcb and --annotate uid=from,to.
                Dictionary<string, (string A, string B)> Pairs(string name) => (options.TryGetValue(name, out var values) ? values : []).Select(value =>
                {
                    var split = value.IndexOf('=');
                    var parts = split < 0 ? [] : value[(split + 1)..].Split(',');
                    return parts.Length == 2 ? (value[..split], (parts[0], parts[1])) : throw new ArgumentException($"--{name} must be uid=a,b");
                }).ToDictionary(row => row.Item1, row => row.Item2, StringComparer.OrdinalIgnoreCase);
                var mismatch = AnnotationLinkCore.FirstMismatch(
                    Pairs("before").ToDictionary(pair => pair.Key, pair => new AnnotationLinkCore.Link(pair.Value.A, pair.Value.B), StringComparer.OrdinalIgnoreCase),
                    Pairs("after").ToDictionary(pair => pair.Key, pair => new AnnotationLinkCore.Link(pair.Value.A, pair.Value.B), StringComparer.OrdinalIgnoreCase),
                    Pairs("annotate").ToDictionary(pair => pair.Key, pair => (pair.Value.A, pair.Value.B), StringComparer.OrdinalIgnoreCase));
                if (mismatch is null) { Console.WriteLine(new JsonObject { ["status"] = "match" }.ToJsonString()); return 0; }
                Console.WriteLine(new JsonObject { ["status"] = "mismatch", ["code"] = "COMPONENT_LINK_MISMATCH", ["uid"] = mismatch.Uid, ["expected"] = mismatch.ExpectedSchematic,
                    ["expected_pcb"] = mismatch.ExpectedPcb, ["schematic"] = mismatch.Schematic, ["pcb"] = mismatch.Pcb }.ToJsonString());
                return 3;
            }
            case "output-folders-prepare":
            {
                // The plugin's OutputFolders core with a single allowed root standing in for ServerConfig.
                var root = Path.GetFullPath(Required(options, "root")).TrimEnd(Path.DirectorySeparatorChar);
                string Allowed(string supplied)
                {
                    var full = Path.GetFullPath(supplied);
                    return full.Equals(root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        ? full : throw new ApprovalInputException(403, "PATH_NOT_ALLOWED", "Path is outside the allowed roots.", full);
                }
                var fields = (options.TryGetValue("field", out var supplied) ? supplied : []).Select(value =>
                {
                    var split = value.IndexOf('=');
                    return split < 0 ? throw new ArgumentException("--field must be name=value") : (value[..split], (string?)value[(split + 1)..]);
                }).ToArray();
                var created = OutputFolderCore.Prepare(fields, Allowed);
                Console.WriteLine(new JsonObject { ["status"] = "prepared", ["created"] = new JsonArray(created.Select(value => (JsonNode?)value).ToArray()) }.ToJsonString());
                return 0;
            }
#if ETCH_TEST_HOST_APPROVALS
            case "test-host-approval":
            {
                var plan = ApprovalInputs.ReadPlan(Required(options, "plan"));
                var review = ApprovalInputs.ReadReview(Required(options, "review"), plan);
                var approval = TestHostApprovalCore.CreateApproval(plan, review, Required(options, "plan"), Required(options, "review"), Required(options, "instance"), Required(options, "tier"), long.Parse(Required(options, "decision-unix-ms"), System.Globalization.CultureInfo.InvariantCulture));
                DesignMerkle.WriteBomFree(Required(options, "output"), approval, true);
                Console.WriteLine(new JsonObject { ["status"] = "approved", ["test_only"] = true, ["decision_hash"] = approval["decision_hash"]?.DeepClone(), ["approval_hash"] = approval["content_hash"]?.DeepClone() }.ToJsonString());
                return 0;
            }
#endif
            case "verify-test-host-approval":
            {
                // The test-only apply channel: plan-independent verify, then (with --plan) binding and replay guard.
                var (approval, decision) = TestHostApprovalCore.VerifyApproval(ApprovalInputs.Read(Required(options, "approval")), Required(options, "instance"), Required(options, "approval"));
                var ledger = ApprovalInputs.ReadAttributionLedger(Required(options, "ledger"));
                if (options.ContainsKey("plan"))
                {
                    ApprovalInputs.Bind(approval, decision, ApprovalInputs.Read(Required(options, "plan")));
                    ApprovalInputs.RequireNotReplayed(ledger, decision["content_hash"]!.GetValue<string>());
                }
                Console.WriteLine(new JsonObject { ["status"] = options.ContainsKey("plan") ? "bound" : "preflighted", ["test_only"] = true, ["decision_hash"] = decision["content_hash"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "verify-plan-input":
            {
                // The saved-plan channel exactly as each apply action runs it (SavedPlanInputs, PLAN_INPUT_INVALID).
                var kind = Required(options, "kind");
                if (!SavedPlanInputs.Kinds.Contains(kind))
                    return Usage(2);
                var plan = SavedPlanInputs.Read(kind, Required(options, "plan"), options.ContainsKey("expected-hash") ? Required(options, "expected-hash") : null);
                Console.WriteLine(new JsonObject { ["status"] = "verified", ["kind"] = kind, ["plan_hash"] = plan["content_hash"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "verify-plan-review":
            {
                // plan.review/approve/reject plan and review reads.
                var plan = ApprovalInputs.ReadPlan(Required(options, "plan"));
                var review = options.ContainsKey("review") ? ApprovalInputs.ReadReview(Required(options, "review"), plan) : null;
                Console.WriteLine(new JsonObject { ["status"] = "verified", ["plan_hash"] = plan["content_hash"]?.DeepClone(), ["review_hash"] = review?["content_hash"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "approve-design-plan":
            {
                var request = ProviderDocuments.Read(Required(options, "request"));
                var ledger = DesignPlanCore.ApprovalLedger(request, Required(options, "approved-by"));
                DesignMerkle.WriteBomFree(Required(options, "output"), ledger, true);
                Console.WriteLine(new JsonObject { ["status"] = "approved", ["request_hash"] = ledger["request_hash"]?.DeepClone(), ["approval_count"] = ledger["approvals"]?.AsArray().Count, ["ledger_hash"] = ledger["content_hash"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "declared-moves-capabilities":
            {
                var result = DeclaredMoveCore.Capabilities();
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "plan-declared-moves":
            {
                var result = DeclaredMoveCore.Build(
                    ProviderDocuments.Read(Required(options, "observed")),
                    ProviderDocuments.Read(Required(options, "desired")),
                    ProviderDocuments.Read(Required(options, "moves")));
                ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString());
                return result["blockers"]?.AsArray().Count == 0 ? 0 : 3;
            }
            case "verify-declared-moves":
            {
                var result = DeclaredMoveCore.Verify(
                    ProviderDocuments.Read(Required(options, "plan")),
                    ProviderDocuments.Read(Required(options, "observed-after")));
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString());
                return result["status"]?.GetValue<string>() == "passed" ? 0 : 3;
            }
            case "commit-declared-move-continuity":
            {
                var result = DeclaredMoveCore.CommitContinuity(
                    ProviderDocuments.Read(Required(options, "state")),
                    ProviderDocuments.Read(Required(options, "plan")),
                    ProviderDocuments.Read(Required(options, "verification")));
                ProviderDocuments.Write(Required(options, "output"), result);
                Console.WriteLine(result.ToJsonString()); return 0;
            }
            case "schema-inspect":
            {
                var result=SchemaMigrationCore.Inspect(SchemaMigrationCore.ReadDocument(Required(options,"input")));
                if(options.ContainsKey("output"))ProviderDocuments.Write(Required(options,"output"),result);
                Console.WriteLine(result.ToJsonString());return 0;
            }
            case "schema-migration-preview":
            {
                var input=Required(options,"input");var result=SchemaMigrationCore.Preview(SchemaMigrationCore.ReadDocument(input),QualifiedFileHash(input),options.TryGetValue("target-version",out var targets)&&targets.Count==1?targets[0]:null);
                ProviderDocuments.Write(Required(options,"output"),result);Console.WriteLine(result.ToJsonString());return 0;
            }
            case "schema-migration-compatibility":
            {
                var sourcePath=Required(options,"source");var planPath=Required(options,"plan");var output=Required(options,"output");
                RequireDifferentPath(sourcePath,output,"Compatibility proof cannot overwrite source.");RequireDifferentPath(planPath,output,"Compatibility proof cannot overwrite plan.");
                var result=SchemaMigrationCore.VerifyCompatibility(SchemaMigrationCore.ReadDocument(sourcePath),SchemaMigrationCore.ReadDocument(planPath));
                ProviderDocuments.Write(output,result);Console.WriteLine(result.ToJsonString());return 0;
            }
            case "schema-migration-apply":
            {
                var sourcePath=Required(options,"source");var planPath=Required(options,"plan");var compatibilityPath=Required(options,"compatibility");
                var plan=SchemaMigrationCore.ReadDocument(planPath);var compatibility=SchemaMigrationCore.ReadDocument(compatibilityPath);
                SchemaMigrationCore.RequirePlan(plan);var source=SchemaMigrationCore.ReadDocument(sourcePath);var verified=SchemaMigrationCore.VerifyCompatibility(source,plan);
                if(plan["source_native_sha256"]?.GetValue<string>() is {Length:>0} plannedSource)RequireSameHash(QualifiedFileHash(sourcePath),plannedSource,"Migration source bytes changed after preview.");
                RequireSameHash(RequiredString(compatibility,"content_hash"),RequiredString(verified,"content_hash"),"Compatibility proof is stale.");
                var output=Required(options,"output");RequireDifferentPath(output,sourcePath,"Migrations never overwrite their source.");RequireDifferentPath(output,planPath,"Migration destination cannot overwrite its plan.");RequireDifferentPath(output,compatibilityPath,"Migration destination cannot overwrite its compatibility proof.");
                var existed=File.Exists(output);var before=existed?File.ReadAllBytes(output):null;var beforeHash=existed?QualifiedFileHash(output):null;
                if(existed){if(!options.ContainsKey("expected-output-sha256"))throw new InvalidDataException("Replacing output requires --expected-output-sha256.");RequireSameHash(beforeHash!,Required(options,"expected-output-sha256"),"Migration output is stale.");}
                var receiptPath=Required(options,"receipt");RequireDifferentPath(receiptPath,sourcePath,"Receipt cannot overwrite source.");RequireDifferentPath(receiptPath,planPath,"Receipt cannot overwrite migration plan.");RequireDifferentPath(receiptPath,compatibilityPath,"Receipt cannot overwrite compatibility proof.");RequireDifferentPath(receiptPath,output,"Receipt cannot overwrite destination.");var receiptBefore=GuardCliReplacement(receiptPath,options,"expected-receipt-sha256");
                var backup=existed?output+".pre-migration-"+BareHash(RequiredString(plan,"content_hash"))[..16]+".bak":null;
                if(backup is not null){RequireDifferentPath(backup,receiptPath,"Receipt cannot overwrite migration backup.");RequireDifferentPath(backup,planPath,"Migration backup cannot overwrite plan.");RequireDifferentPath(backup,compatibilityPath,"Migration backup cannot overwrite compatibility proof.");}
                var backupCreated=false;
                try
                {
                    if(backup is not null){if(File.Exists(backup))throw new IOException("Migration backup collision: "+backup);File.WriteAllBytes(backup,before!);backupCreated=true;}
                    ProviderDocuments.Write(output,plan["migrated_document"]!.DeepClone());var readback=SchemaMigrationCore.ReadDocument(output);_=SchemaMigrationCore.Inspect(readback);
                    RequireSameHash(DesignMerkle.QualifiedHash(readback),RequiredString(plan,"migrated_semantic_hash"),"Migration readback mismatch.");
                    var receipt=SchemaMigrationCore.Receipt(plan,sourcePath,output,QualifiedFileHash(sourcePath),QualifiedFileHash(output),existed,backup,backup is null?null:QualifiedFileHash(backup));
                    ProviderDocuments.Write(receiptPath,receipt);Console.WriteLine(receipt.ToJsonString());return 0;
                }
                catch{if(before is null){if(File.Exists(output))File.Delete(output);}else File.WriteAllBytes(output,before);if(backupCreated&&backup is not null&&File.Exists(backup))File.Delete(backup);RestoreOptional(receiptPath,receiptBefore);throw;}
            }
            case "schema-migration-rollback":
            {
                var receipt=ProviderDocuments.Read(Required(options,"receipt"));if(RequiredString(receipt,"content_hash")!=DesignMerkle.QualifiedHash(receipt))throw new InvalidDataException("Migration receipt hash mismatch.");
                var destination=RequiredString(receipt,"destination_path");var current=QualifiedFileHash(destination);RequireSameHash(current,RequiredString(receipt,"destination_native_sha256"),"Migrated output changed after apply.");
                var output=Required(options,"output");RequireDifferentPath(output,destination,"Rollback receipt cannot overwrite migration destination.");RequireDifferentPath(output,Required(options,"receipt"),"Rollback receipt cannot overwrite apply receipt.");var outputBefore=GuardCliReplacement(output,options,"expected-output-sha256");var migratedBytes=File.ReadAllBytes(destination);
                var existed=receipt["destination_existed"]!.GetValue<bool>();var backup=existed?RequiredString(receipt,"backup_path"):null;var backupBytes=backup is null?null:File.ReadAllBytes(backup);
                if(backup is not null){RequireDifferentPath(output,backup,"Rollback receipt cannot overwrite migration backup.");RequireSameHash(QualifiedFileHash(backup),RequiredString(receipt,"backup_sha256"),"Migration backup is stale.");}
                try{string? restored=null;if(existed){File.Move(backup!,destination,true);restored=QualifiedFileHash(destination);}else File.Delete(destination);var result=SchemaMigrationCore.RollbackReceipt(receipt,current,restored);ProviderDocuments.Write(output,result);Console.WriteLine(result.ToJsonString());return 0;}
                catch{File.WriteAllBytes(destination,migratedBytes);if(backup is not null&&backupBytes is not null)File.WriteAllBytes(backup,backupBytes);RestoreOptional(output,outputBefore);throw;}
            }
            case "migrate":
            case "wrap-v1-resource":
            {
                var source = ProviderDocuments.Read(Required(options, "input"));
                var wrapped = V1DesignMigration.Wrap(source, Required(options, "address"));
                ProviderDocuments.Write(Required(options, "output"), wrapped);
                if (options.ContainsKey("receipt"))
                    ProviderDocuments.Write(Required(options, "receipt"), V1DesignMigration.CreateReceipt(source, wrapped));
                Console.WriteLine(new JsonObject
                {
                    ["status"] = "wrapped",
                    ["address"] = wrapped["address"]?.DeepClone(),
                    ["content_hash"] = wrapped["content_hash"]?.DeepClone(),
                    ["registry_fingerprint"] = V1DesignMigration.RegistryFingerprint,
                    ["dry_run"] = true,
                    ["native_mutation_performed"] = false
                }.ToJsonString());
                return 0;
            }
            case "verify-v1-resource":
            {
                var source = ProviderDocuments.Read(Required(options, "source"));
                var wrapped = ProviderDocuments.Read(Required(options, "wrapped"));
                var result = V1DesignMigration.Verify(source, wrapped);
                if (options.ContainsKey("receipt"))
                    ProviderDocuments.Write(Required(options, "receipt"), V1DesignMigration.CreateReceipt(source, wrapped));
                Console.WriteLine(result.ToJsonString());
                return 0;
            }
            case "summarize-plan":
            {
                var plan = ProviderDocuments.Read(Required(options, "plan"));
                var summary = ProviderDocuments.CreatePlanSummary(plan);
                ProviderDocuments.Write(Required(options, "summary"), summary);
                if (options.ContainsKey("approvals")) ProviderDocuments.Write(Required(options, "approvals"), ProviderDocuments.CreateApprovalLedger(plan));
                Console.WriteLine(summary.ToJsonString());
                return 0;
            }
            case "stamp-document":
            {
                var document = ProviderDocuments.Read(Required(options, "input"));
                document.Remove("content_hash");
                ProviderDocuments.StampAndWrite(Required(options, "output"), document);
                Console.WriteLine(new JsonObject { ["status"] = "stamped", ["content_hash"] = document["content_hash"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "stamp-design-manifest":
            {
                var manifest=ProviderDocuments.Read(Required(options,"input"));
                if(manifest["schema"]?.GetValue<string>()!="org.etch.design-manifest"||manifest["version"]?.GetValue<string>()!=DesignMerkle.Version)
                    throw new InvalidDataException("Unsupported design manifest.");
                manifest["content_hash"]=DesignMerkle.ManifestHash(manifest);
                DesignMerkle.WriteBomFree(Required(options,"output"),manifest,true);
                Console.WriteLine(new JsonObject{{"status","stamped"},{"content_hash",manifest["content_hash"]?.DeepClone()},{"native_path_excluded",true}}.ToJsonString());
                return 0;
            }
            case "verify-plan":
            {
                var plan = ProviderDocuments.Read(Required(options, "plan"));
                var summary = ProviderDocuments.Read(Required(options, "summary"));
                ProviderDocuments.VerifySummary(plan, summary);
                if (options.ContainsKey("approvals")) _ = ProviderDocuments.ReadApprovalLedger(Required(options, "approvals"), plan);
                if (options.ContainsKey("expected-hash") && summary["plan_hash"]?.GetValue<string>() != Required(options, "expected-hash"))
                    throw new InvalidDataException($"Plan hash {summary["plan_hash"]} does not match --expected-hash.");
                if (options.ContainsKey("require-empty") && bool.TryParse(Required(options, "require-empty"), out var requireEmpty) && requireEmpty
                    && (summary["change_count"]?.GetValue<int>() != 0 || summary["blocker_count"]?.GetValue<int>() != 0))
                    throw new InvalidDataException("Plan is not empty and blocker-free.");
                Console.WriteLine(summary.ToJsonString());
                return 0;
            }
            case "verify-artifacts":
            {
                foreach (var path in Values(options, "document")) ProviderDocuments.RequireStamped(ProviderDocuments.Read(path));
                foreach (var path in Values(options, "summary"))
                {
                    var summary = ProviderDocuments.Read(path);
                    ProviderDocuments.RequireStamped(summary, ProviderDocuments.SummarySchema);
                }
                Console.WriteLine($"verified {Values(options, "document").Count + Values(options, "summary").Count} provider artifacts");
                return 0;
            }
            case "verify-behavioral-canary":
            {
                var result=BehavioralCanaryCore.Validate(ProviderDocuments.Read(Required(options,"input")),Required(options,"provider-fingerprint"));
                result["altium_required"]=false;Console.WriteLine(result.ToJsonString());return 0;
            }
            case "verify-artifact-ledger":
            {
                var ledger = ProviderDocuments.Read(Required(options, "ledger"));
                var rehash = !options.ContainsKey("rehash-files") || bool.Parse(Required(options, "rehash-files"));
                Console.WriteLine(Domain4State.VerifyArtifactLedger(ledger, rehash).ToJsonString());
                return 0;
            }
            case "verify-compile":
            {
                var job = ProviderDocuments.Read(Required(options, "job"));
                if (job["status"]?.GetValue<string>() != "succeeded") throw new InvalidDataException("Compile job did not succeed.");
                var result = job["result"] as JsonObject ?? throw new InvalidDataException("Compile job has no result.");
                if (result["status"]?.GetValue<string>() != "compiled" || result["bytes"]?.GetValue<long>() <= 0) throw new InvalidDataException("Compile result is not a nonempty IntLib.");
                var delta = job["messages"]?["delta"] as JsonObject ?? throw new InvalidDataException("Compile job has no Messages delta.");
                if (delta["newErrorCount"]?.GetValue<int>() != 0 || delta["requiresAttention"]?.GetValue<bool>() != false) throw new InvalidDataException("Compile Messages require attention.");
                var sources = result["source_documents"]?.AsArray() ?? throw new InvalidDataException("Compile result has no source documents.");
                foreach (var kind in new[] { "PcbLib", "SchLib" })
                {
                    var expected = Required(options, kind == "PcbLib" ? "pcblib-sha256" : "schlib-sha256");
                    var matches = sources.OfType<JsonObject>().Where(item => item["kind"]?.GetValue<string>() == kind).ToArray();
                    if (matches.Length != 1 || matches[0]["sha256"]?.GetValue<string>() != expected) throw new InvalidDataException($"Compile source hash mismatch for {kind}.");
                }
                Console.WriteLine(new JsonObject { ["status"] = "verified", ["intlib_sha256"] = result["sha256"]?.DeepClone(), ["bytes"] = result["bytes"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "state-set-prevent-destroy":
            {
                var state = ProviderDocuments.Read(Required(options, "state"));
                if (!IrNamespace.Matches(state["schema"]?.GetValue<string>(), "org.etch.library-state")) throw new InvalidDataException("Expected a provider library-state document.");
                var address = Required(options, "address");
                if (!bool.TryParse(Required(options, "value"), out var value)) throw new ArgumentException("--value must be true or false.");
                var resources = state["resources"]?.AsArray() ?? throw new InvalidDataException("State has no resources array.");
                var matches = resources.OfType<JsonObject>().Where(item => item["address"]?.GetValue<string>() == address).ToArray();
                if (matches.Length != 1) throw new InvalidDataException($"Expected exactly one state resource at {address}; found {matches.Length}.");
                var lifecycle = matches[0]["lifecycle"] as JsonObject ?? new JsonObject();
                lifecycle["prevent_destroy"] = value;
                matches[0]["lifecycle"] = lifecycle;
                state.Remove("content_hash");
                ProviderDocuments.StampAndWrite(Required(options, "output"), state);
                Console.WriteLine(new JsonObject { ["status"] = "updated", ["address"] = address, ["prevent_destroy"] = value, ["state_hash"] = state["content_hash"]?.DeepClone() }.ToJsonString());
                return 0;
            }
            case "verify-closure":
            {
                var closurePath = Required(options, "closure");
                var closure = ProviderDocuments.Read(closurePath);
                if (closure["status"]?.GetValue<string>() != "pass" || closure["candidate_only"]?.GetValue<bool>() != true || closure["production_library_mutated"]?.GetValue<bool>() != false)
                    throw new InvalidDataException("Closure is not a passing candidate-only, production-immutable receipt.");
                var before = closure["production_hashes_before"] as JsonObject ?? throw new InvalidDataException("Closure has no production_hashes_before.");
                var after = closure["production_hashes_after"] as JsonObject ?? throw new InvalidDataException("Closure has no production_hashes_after.");
                if (!JsonNode.DeepEquals(before, after)) throw new InvalidDataException("Production library hashes changed during candidate closure.");
                var expectedCommit = closure["source_snapshot"]?["commit"]?.GetValue<string>() ?? throw new InvalidDataException("Closure has no source commit.");
                var expectedPlans = closure["plan_hashes"] as JsonObject ?? throw new InvalidDataException("Closure has no plan hashes.");
                var summaries = Values(options, "summary").Select(ProviderDocuments.Read).ToArray();
                if (summaries.Length != 2) throw new InvalidDataException("Exactly two --summary sidecars are required.");
                foreach (var summary in summaries)
                {
                    ProviderDocuments.RequireStamped(summary, ProviderDocuments.SummarySchema);
                    var kind = summary["library_kind"]?.GetValue<string>() ?? throw new InvalidDataException("Summary has no library_kind.");
                    if (expectedPlans[kind]?.GetValue<string>() != summary["plan_hash"]?.GetValue<string>()) throw new InvalidDataException($"{kind} summary is not bound to the closure plan hash.");
                    if (summary["source_snapshot"]?["commit"]?.GetValue<string>() != expectedCommit) throw new InvalidDataException($"{kind} summary uses a different source snapshot.");
                    if (summary["blocker_count"]?.GetValue<int>() != 0) throw new InvalidDataException($"{kind} closure plan has blockers.");
                }
                var secondSummaries = Values(options, "second-summary").Select(ProviderDocuments.Read).ToArray();
                if (secondSummaries.Length != 2) throw new InvalidDataException("Exactly two --second-summary sidecars are required.");
                foreach (var summary in secondSummaries)
                {
                    ProviderDocuments.RequireStamped(summary, ProviderDocuments.SummarySchema);
                    if (summary["change_count"]?.GetValue<int>() != 0 || summary["blocker_count"]?.GetValue<int>() != 0) throw new InvalidDataException("A second plan is not empty.");
                    if (summary["source_snapshot"]?["commit"]?.GetValue<string>() != expectedCommit) throw new InvalidDataException("A second plan uses a different source snapshot.");
                }
                var receipt = new JsonObject
                {
                    ["schema"] = "org.etch.provider-closure-verification",
                    ["version"] = ProviderDocuments.Version,
                    ["status"] = "pass",
                    ["closure_path"] = Path.GetFullPath(closurePath),
                    ["source_snapshot"] = closure["source_snapshot"]?.DeepClone(),
                    ["plan_hashes"] = expectedPlans.DeepClone(),
                    ["summary_hashes"] = new JsonArray(summaries.OrderBy(item => item["library_kind"]?.GetValue<string>(), StringComparer.Ordinal).Select(item => (JsonNode?)item["content_hash"]?.DeepClone()).ToArray()),
                    ["second_plan_hashes"] = new JsonArray(secondSummaries.OrderBy(item => item["library_kind"]?.GetValue<string>(), StringComparer.Ordinal).Select(item => (JsonNode?)item["plan_hash"]?.DeepClone()).ToArray()),
                    ["production_hashes_unchanged"] = true,
                    ["altium_required"] = false
                };
                receipt["content_hash"] = ProviderDocuments.QualifiedHash(receipt);
                if (options.ContainsKey("output")) ProviderDocuments.Write(Required(options, "output"), receipt);
                Console.WriteLine(receipt.ToJsonString());
                return 0;
            }
            case "migrate-ir":
            {
                var input = Required(options, "input");
                var output = Required(options, "output");
                var document = ProviderDocuments.Read(input);
                var beforeHash = document.ContainsKey("content_hash") ? document["content_hash"]?.GetValue<string>() : null;
                var rewrites = IrNamespace.Rewrite(document);
                if (options.ContainsKey("desired-hash")) document["desired_hash"] = Required(options, "desired-hash");
                if (options.ContainsKey("prior-state-hash")) document["prior_state_hash"] = Required(options, "prior-state-hash");
                var stamped = document.ContainsKey("content_hash");
                if (stamped)
                {
                    document.Remove("content_hash");
                    ProviderDocuments.StampAndWrite(output, document);
                }
                else ProviderDocuments.Write(output, document);
                Console.WriteLine(new JsonObject
                {
                    ["status"] = "migrated",
                    ["rewrites"] = rewrites,
                    ["legacy_content_hash"] = beforeHash,
                    ["content_hash"] = document["content_hash"]?.DeepClone(),
                    ["schema"] = document["schema"]?.DeepClone()
                }.ToJsonString());
                return 0;
            }
            case "patch-bundle-description":
            {
                var input = Required(options, "input");
                var output = Required(options, "output");
                var name = Required(options, "name");
                var hasDescription = options.ContainsKey("description");
                var hasSuffix = options.ContainsKey("suffix");
                if (hasDescription == hasSuffix) throw new ArgumentException("Exactly one of --description or --suffix is required.");
                var document = ProviderDocuments.Read(input);
                var resources = document["resources"] as JsonArray ?? throw new InvalidDataException("Bundle has no resources array.");
                var matches = resources.OfType<JsonObject>()
                    .Where(item => string.Equals(item["name"]?.GetValue<string>(), name, StringComparison.Ordinal))
                    .ToArray();
                if (matches.Length != 1) throw new InvalidDataException($"Expected exactly one resource named {name}; found {matches.Length}.");
                var spec = matches[0]["spec"] as JsonObject ?? throw new InvalidDataException("Resource has no spec object.");
                var previous = spec["description"]?.GetValue<string>() ?? "";
                var next = hasDescription ? Required(options, "description") : previous + Required(options, "suffix");
                if (string.Equals(previous, next, StringComparison.Ordinal)) throw new InvalidDataException("Description is unchanged.");
                spec["description"] = next;
                document.Remove("content_hash");
                ProviderDocuments.StampAndWrite(output, document);
                Console.WriteLine(new JsonObject
                {
                    ["status"] = "patched",
                    ["name"] = name,
                    ["address"] = matches[0]["address"]?.DeepClone(),
                    ["previous_description"] = previous,
                    ["description"] = next,
                    ["content_hash"] = document["content_hash"]?.DeepClone(),
                    ["production_library_mutated"] = false
                }.ToJsonString());
                return 0;
            }
            case "assemble-bundle":
            {
                var output = Required(options, "output");
                var fields = ProviderDocuments.Read(Required(options, "fields"));
                var resources = Values(options, "resource").Select(path =>
                {
                    var node = ProviderDocuments.Read(path);
                    return (node["address"]?.GetValue<string>() ?? throw new InvalidDataException(path + " has no address"), path);
                }).ToArray();
                var hash = ProviderDocuments.HashAndWriteBundleFromParts(output, fields, resources);
                Console.WriteLine(new JsonObject { ["status"] = "assembled", ["content_hash"] = "sha256:" + hash, ["resource_count"] = resources.Length }.ToJsonString());
                return 0;
            }
            case "round-coords-plan":
            {
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                Console.WriteLine(SchCoordRoundCore.Plan(spec).ToJsonString());
                return 0;
            }
            case "round-coords-decide":
            {
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                Console.WriteLine(SchCoordRoundCore.Decide(spec).ToJsonString());
                return 0;
            }
            case "round-coords-verify":
            {
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                Console.WriteLine(SchCoordRoundCore.Verify(spec).ToJsonString());
                return 0;
            }
            case "round-coords-restore":
            {
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                try { Console.WriteLine(new JsonObject { ["sha256"] = SchCoordRoundCore.Restore(spec["path"]!.GetValue<string>(), spec["backup"]!.GetValue<string>(), spec["sha256"]!.GetValue<string>()) }.ToJsonString()); }
                catch (IOException error) { Console.WriteLine(new JsonObject { ["code"] = "ROLLBACK_FAILED", ["error"] = error.Message }.ToJsonString()); }
                return 0;
            }
            case "readouts-nets":
            {
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                Console.WriteLine(ReadoutsCore.Build(spec).ToJsonString());
                return 0;
            }
            case "readouts-stack":
            {
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                Console.WriteLine(ReadoutsStackCore.Build(spec).ToJsonString());
                return 0;
            }
            case "cross-junctions-plan":
            {
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                Console.WriteLine(SchCrossJunctionCore.Plan(spec).ToJsonString());
                return 0;
            }
            case "cross-junctions-decide":
            {
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                Console.WriteLine(SchCrossJunctionCore.Decide(spec).ToJsonString());
                return 0;
            }
            case "cross-junctions-verify":
            {
                var spec = JsonNode.Parse(File.ReadAllText(Required(options, "spec")))!.AsObject();
                Console.WriteLine(SchCrossJunctionCore.Verify(spec).ToJsonString());
                return 0;
            }
            case "hash-document":
            {
                var path = Required(options, "input");
                var mode = options.TryGetValue("mode", out var modes) && modes.Count == 1 ? modes[0] : "stream";
                if (mode is not "stream" and not "legacy") throw new ArgumentException("--mode must be stream or legacy.");
                var compareLegacy = options.ContainsKey("compare-legacy") && bool.TryParse(Required(options, "compare-legacy"), out var flag) && flag;
                var libraryNumbers = options.ContainsKey("library-numbers") && bool.TryParse(Required(options, "library-numbers"), out var numbersFlag) && numbersFlag;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
                var process = Process.GetCurrentProcess();
                var timer = Stopwatch.StartNew();
                var document = ProviderDocuments.Read(path);
                if (libraryNumbers)
                    ProviderDocuments.NormalizeIntegralNumbers(document); // the library.state read path (F05G)
                var parseMs = timer.ElapsedMilliseconds;
                process.Refresh();
                var afterParse = process.WorkingSet64;
                var afterParseGc = GC.GetTotalMemory(false);
                timer.Restart();
                var hash = mode == "legacy" ? "sha256:" + ProviderDocuments.LegacyMaterializingHash(document) : ProviderDocuments.QualifiedHash(document);
                var hashMs = timer.ElapsedMilliseconds;
                string? legacyHash = null;
                long? legacyMs = null;
                if (compareLegacy)
                {
                    timer.Restart();
                    legacyHash = "sha256:" + ProviderDocuments.LegacyMaterializingHash(document);
                    legacyMs = timer.ElapsedMilliseconds;
                    if (!string.Equals(legacyHash, hash, StringComparison.Ordinal))
                        throw new InvalidDataException($"Stream hash {hash} does not match materializing hash {legacyHash}.");
                }
                process.Refresh();
                Console.WriteLine(new JsonObject
                {
                    ["status"] = "hashed",
                    ["path"] = Path.GetFullPath(path),
                    ["mode"] = mode,
                    ["content_hash"] = hash,
                    ["parse_ms"] = parseMs,
                    ["hash_ms"] = hashMs,
                    ["file_bytes"] = new FileInfo(path).Length,
                    ["working_set_bytes"] = process.WorkingSet64,
                    ["peak_working_set_bytes"] = process.PeakWorkingSet64,
                    ["gc_total_memory_bytes"] = GC.GetTotalMemory(false),
                    ["working_set_after_parse_bytes"] = afterParse,
                    ["gc_total_memory_after_parse_bytes"] = afterParseGc,
                    ["legacy_content_hash"] = legacyHash,
                    ["legacy_hash_ms"] = legacyMs,
                    ["hashes_match"] = legacyHash is null ? null : true
                }.ToJsonString());
                return 0;
            }
            default: return Usage(2);
        }
    }
    catch (ApprovalContractException error)
    {
        Console.Error.WriteLine(new JsonObject { ["error"] = new JsonObject { ["code"] = error.Code, ["message"] = error.Message } }.ToJsonString());
        return 3;
    }
    catch (ApprovalInputException error)
    {
        var body = new JsonObject { ["status"] = error.Status, ["code"] = error.Code, ["message"] = error.Message };
        if (error.Details is not null) body["details"] = error.Details.DeepClone();
        else if (error.Path is not null) body["details"] = new JsonObject { ["path"] = error.Path };
        Console.Error.WriteLine(new JsonObject { ["error"] = body }.ToJsonString());
        return 3;
    }
    catch (SchemaMigrationException error)
    {
        Console.Error.WriteLine(new JsonObject { ["error"] = new JsonObject { ["code"] = error.Code, ["message"] = error.Message } }.ToJsonString());
        return 3;
    }
    catch (ArtifactStoreException error)
    {
        Console.Error.WriteLine(new JsonObject { ["error"] = new JsonObject { ["code"] = error.Code, ["message"] = error.Message } }.ToJsonString());
        return 3;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

static Dictionary<string, List<string>> Parse(string[] args)
{
    var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    for (var index = 0; index < args.Length; index += 2)
    {
        if (!args[index].StartsWith("--", StringComparison.Ordinal) || index + 1 >= args.Length) throw new ArgumentException("Options must be --name value pairs.");
        var key = args[index][2..];
        if (!result.TryGetValue(key, out var values)) result[key] = values = [];
        values.Add(args[index + 1]);
    }
    return result;
}
static JsonObject SignatureCheck(JsonObject spec)
{
    string? Field(string name) => spec[name]?.GetValue<string>();
    string? Header(string name) => spec["headers"]?[name]?.GetValue<string>();
    var method = Field("method") ?? "GET";
    var path = Field("absolute_path") is { } absolute ? Etch.RequestSignatureCore.RoutePath(absolute, Field("route_base") ?? "") : Field("path") ?? "";
    if (path is null)
        return new JsonObject { ["kind"] = "outside-route-base", ["accepted"] = false, ["code"] = "INSTANCE_ROUTE_NOT_FOUND" };
    if (Etch.RequestSignatureCore.Needed(Field("require_signed") != "false", method, path) == Etch.RequestSignatureCore.Kind.None && Field("require_signed") == "false")
        return new JsonObject { ["kind"] = "none", ["accepted"] = true, ["skipped"] = true };
    var kind = Etch.RequestSignatureCore.Classify(method, path);
    var result = new JsonObject { ["kind"] = kind.ToString().ToLowerInvariant(), ["accepted"] = true };
    if (kind == Etch.RequestSignatureCore.Kind.None)
        return result;
    if (Etch.RequestSignatureCore.HeaderProblem(Header("X-Etch-Timestamp"), Header("X-Etch-Nonce"), Header("X-Etch-Signature"), out var unix) is { } problem)
    {
        result["accepted"] = false; result["code"] = "REQUEST_SIGNATURE_REQUIRED"; result["message"] = problem;
        return result;
    }
    var nonce = Header("X-Etch-Nonce")!;
    if (kind == Etch.RequestSignatureCore.Kind.Job)
    {
        var jobProblem = Etch.RequestSignatureCore.JobSignatureProblem(Field("secret") ?? "", unix, nonce, Field("action") ?? "",
            Field("idempotency_key"), Field("params_raw") ?? "{}", Field("self_test_raw"), Header("X-Etch-Signature")!, out var version);
        result["version"] = version;
        if (jobProblem is { } refused)
        {
            result["accepted"] = false; result["code"] = refused.Code; result["message"] = refused.Message;
        }
        return result;
    }
    var canonical = Etch.RequestSignatureCore.RouteCanonical(unix, nonce, Header("X-Etch-Instance") ?? "", method, path,
            Etch.RequestSignatureCore.RawQuery(Field("raw_url")), Field("body_sha256") ?? Etch.RequestSignatureCore.EmptySha256);
    if (!Etch.RequestSignatureCore.SignatureMatches(Field("secret") ?? "", canonical, Header("X-Etch-Signature")!))
    {
        result["accepted"] = false; result["code"] = "REQUEST_SIGNATURE_INVALID";
    }
    return result;
}

static HashSet<string> Allowlist(Dictionary<string, List<string>> options) => options.TryGetValue("allowlist", out var values) && values.Count > 0 ? values.ToHashSet(StringComparer.Ordinal) : throw new ArgumentException("At least one --allowlist pin is required.");
static string Required(Dictionary<string, List<string>> options, string name) => options.TryGetValue(name, out var values) && values.Count == 1 ? values[0] : throw new ArgumentException($"Exactly one --{name} is required.");
static bool BoolOption(Dictionary<string,List<string>> options,string name,bool fallback=false)=>!options.TryGetValue(name,out var values)?fallback:values.Count==1&&bool.TryParse(values[0],out var parsed)?parsed:throw new ArgumentException($"--{name} must be true or false.");
static List<string> Values(Dictionary<string, List<string>> options, string name) => options.TryGetValue(name, out var values) ? values : [];
static string RequiredString(JsonObject value,string key)=>value[key]?.GetValue<string>() is {Length:>0} result?result:throw new InvalidDataException("Missing string: "+key);
static string QualifiedFileHash(string path){using var stream=File.OpenRead(path);return "sha256:"+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();}
static string BareHash(string value)=>value.StartsWith("sha256:",StringComparison.Ordinal)?value[7..]:value;
static void RequireSameHash(string actual,string expected,string message){if(!string.Equals(BareHash(actual),BareHash(expected),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException(message+$" expected={expected} actual={actual}");}
static void RequireDifferentPath(string left,string right,string message){if(Path.GetFullPath(left).Equals(Path.GetFullPath(right),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException(message);}
static byte[]? GuardCliReplacement(string path,Dictionary<string,List<string>> options,string expectedOption){if(!File.Exists(path)){if(options.ContainsKey(expectedOption))throw new InvalidDataException($"--{expectedOption} was supplied but output does not exist.");return null;}if(!options.ContainsKey(expectedOption))throw new InvalidDataException($"Replacing {path} requires --{expectedOption}.");RequireSameHash(QualifiedFileHash(path),Required(options,expectedOption),"Output changed after inspection.");return File.ReadAllBytes(path);}
static void RestoreOptional(string path,byte[]? before){if(before is null){if(File.Exists(path))File.Delete(path);}else File.WriteAllBytes(path,before);}
static int Usage(int code)
{
    foreach (var line in OleStreamCommands.UsageLines) Console.Error.WriteLine(line);
    Console.Error.WriteLine("etch work-root-contains [--path PATH ...] [--root DIR ...]");
    Console.Error.WriteLine("etch length-vectors --vectors JSON");
    Console.Error.WriteLine("etch work-roots-partition [--root DIR ...] [--allowed DIR ...]");
    Console.Error.WriteLine("etch library-output-rules-check --spec JSON");
    Console.Error.WriteLine("etch output-family-check --spec JSON");
    Console.Error.WriteLine("etch evidence-plan --baseline DIR --pcblib-state JSON --schlib-state JSON --control-count N --output JSON");
    Console.Error.WriteLine("etch evidence-build --request JSON --output DIR");
    Console.Error.WriteLine("etch evidence-lock-build --request JSON --repo-root DIR --output JSON");
    Console.Error.WriteLine("etch evidence-replay --candidate DIR [--execute 1]   (without --execute: print the commands only; --execute runs scripts from the candidate's own repository: only on candidates you trust)");
    Console.Error.WriteLine("etch evidence-normalize-paths --input JSON --output JSON --repo-root DIR --output-root DIR");
    Console.Error.WriteLine("etch evidence-budget-verify --candidate DIR --maximum-files N --maximum-bytes N [--output JSON]");
    Console.Error.WriteLine("etch convergence-compose --request REQUEST --members MEMBER_INDEX --output PLAN");
    Console.Error.WriteLine("etch convergence-verify --input PLAN");
    Console.Error.WriteLine("etch convergence-receipt-verify --input RECEIPT");
    Console.Error.WriteLine("etch drift --input PROJECT_STATUS_INPUT [--output REPORT] [--cached-only true|false]");
    Console.Error.WriteLine("etch status-verify --input REPORT");
    Console.Error.WriteLine("etch verify-project-review --input REPORT [--store DIR]");
    Console.Error.WriteLine("etch artifact-store-put --store DIR --input FILE --media-type TYPE --kind KIND [--output REFERENCE]");
    Console.Error.WriteLine("etch artifact-store-verify --store DIR --reference REFERENCE");
    Console.Error.WriteLine("etch artifact-store-verify-set --store DIR --input ARTIFACT_SET");
    Console.Error.WriteLine("etch artifact-store-build-set --store DIR --input MANIFEST --output ARTIFACT_SET");
    Console.Error.WriteLine("etch verify-document-lifecycle --input REPORT");
    Console.Error.WriteLine("etch benchmark-project-review --config JSON --source-root DIR --candidate-root DIR --receipt JSON --source-commit HASH --mac-host-fingerprint HASH --vm-configuration-fingerprint HASH --python EXE --python-root DIR --x2-exe EXE [--base-uri URI --scheduled-task NAME]");
    Console.Error.WriteLine("etch verify-project-review-benchmark --input RECEIPT");
    Console.Error.WriteLine("etch verify-sync-result --input ARTIFACT");
    Console.Error.WriteLine("etch replay-sync-result --input ARTIFACT [--output REPLAY]");
    Console.Error.WriteLine("etch sync-cache-store --input ARTIFACT --cache-directory DIR --project FILE --pcb FILE --report FILE");
    Console.Error.WriteLine("etch sync-cache-replay --cache-directory DIR --project FILE --pcb FILE --project-sha256 HASH --pcb-sha256 HASH --report FILE [--output ARTIFACT]");
    Console.Error.WriteLine("etch verify-operations-integrated-gate --input MANIFEST [--output RECEIPT]");
    Console.Error.WriteLine("etch approval-decision --plan PLAN --principal ID --principal-kind operator|llm --channel cli|mcp|dashboard|panel|agent --mode operator-directed|autonomous --tier low|elevated|top --decision-unix-ms N [--directive-ref REF] [--output JSON]");
    Console.Error.WriteLine("etch verify-approval-decision --decision JSON");
    Console.Error.WriteLine("etch release-approval-artifact --plan PLAN --decision DECISION [--output JSON]");
    Console.Error.WriteLine("etch verify-release-approval-artifact --input JSON");
    Console.Error.WriteLine("etch sync-document-contract [--path DOCUMENT] [--output JSON]");
    Console.Error.WriteLine("etch validate-sheet-plan --plan JSON [--library-hashes JSON --library-key KEY] [--schlib-bundle JSON] [--output JSON]");
    Console.Error.WriteLine("etch plan-sheet-book --desired JSON [--prior JSON] [--output JSON]");
    Console.Error.WriteLine("etch component-link-path --field library_path|footprint_library_path --path P [--stored S]");
    Console.Error.WriteLine("etch resolve-component-selectors --components JSON --operations JSON");
    Console.Error.WriteLine("etch verify-sheet-book-netlist --plan JSON --compiled JSON [--output JSON]");
    Console.Error.WriteLine("etch publish-library-hash --output JSON --library-key KEY --bundle-content-hash HASH --native-sha256 HASH");
    Console.Error.WriteLine("etch bind-sheet-plan --plan JSON --output JSON --schlib-content-hash HASH [--prior-sheet-state new|HASH] [--replace-local-ports-with-labels true]");
    Console.Error.WriteLine("etch build-design-bundle --input JSON --output DIRECTORY");
    Console.Error.WriteLine("etch verify-design-bundle --manifest MANIFEST --objects DIRECTORY");
    Console.Error.WriteLine("etch project-pcb-snapshot --snapshot JSON --output DIRECTORY [--prior-manifest MANIFEST --prior-objects DIRECTORY] [--policy-hash HASH]");
    Console.Error.WriteLine("etch project-mba-snapshot --snapshot JSON --bindings JSON --output DIRECTORY [--prior-manifest MANIFEST --prior-objects DIRECTORY]");
    Console.Error.WriteLine("etch diff-design-bundles --before-manifest MANIFEST --before-objects DIRECTORY --after-manifest MANIFEST --after-objects DIRECTORY [--output JSON]");
    Console.Error.WriteLine("etch approve-variant-plan --request JSON --approved-by IDENTITY --output JSON");
    Console.Error.WriteLine("etch variant-approval-subject --plan VARIANT_PLAN --output JSON   (the document etch release approve seals for design.variant.apply/delete)");
    Console.Error.WriteLine("etch plan-variant-delete --observation JSON --output JSON [--approval-request JSON] [--approval-ledger JSON]");
    Console.Error.WriteLine("etch plan-design-pcb --desired-manifest MANIFEST --desired-objects DIR --observed-manifest MANIFEST --observed-objects DIR --migration-fingerprint HASH --output PLAN [--approval-request JSON] [--approval-ledger JSON] [--state STATE] [--import-state true]");
    Console.Error.WriteLine("etch project-state-after-apply --state STATE --plan PLAN --observed-manifest MANIFEST --observed-objects DIR [--desired-manifest MANIFEST --desired-objects DIR] [--before-manifest MANIFEST --before-objects DIR] --output STATE");
    Console.Error.WriteLine("etch project-state-board-rules --state STATE --pcb PCBDOC --changes CHANGES --output STATE");
    Console.Error.WriteLine("etch approve-design-plan --request JSON --approved-by IDENTITY --output LEDGER");
    Console.Error.WriteLine("etch verify-approval-inputs --approval JSON --ledger JSON [--plan JSON]");
    Console.Error.WriteLine("etch verify-plan-input --kind " + string.Join("|", SavedPlanInputs.Kinds) + " --plan JSON [--expected-hash HASH]");
    Console.Error.WriteLine("etch verify-plan-review --plan JSON [--review JSON]");
    Console.Error.WriteLine("etch schema-inspect --input JSON [--output RESULT]");
    Console.Error.WriteLine("etch schema-migration-preview --input JSON --output PLAN [--target-version VERSION]");
    Console.Error.WriteLine("etch schema-migration-compatibility --source JSON --plan PLAN --output PROOF");
    Console.Error.WriteLine("etch schema-migration-apply --source JSON --plan PLAN --compatibility PROOF --output JSON --receipt JSON [--expected-output-sha256 HASH --expected-receipt-sha256 HASH]");
    Console.Error.WriteLine("etch schema-migration-rollback --receipt RECEIPT --output ROLLBACK_RECEIPT [--expected-output-sha256 HASH]");
    Console.Error.WriteLine("etch migrate --input V1_JSON --address ADDRESS --output V2_JSON [--receipt JSON]");
    Console.Error.WriteLine("etch wrap-v1-resource --input JSON --address ADDRESS --output JSON [--receipt JSON]");
    Console.Error.WriteLine("etch verify-v1-resource --source JSON --wrapped JSON [--receipt JSON]");
    Console.Error.WriteLine("etch summarize-plan --plan PLAN --summary SUMMARY [--approvals LEDGER]");
    Console.Error.WriteLine("etch stamp-document --input JSON --output JSON");
    Console.Error.WriteLine("etch stamp-design-manifest --input MANIFEST --output MANIFEST");
    Console.Error.WriteLine("etch verify-plan --plan PLAN --summary SUMMARY [--approvals LEDGER] [--expected-hash HASH] [--require-empty true]");
    Console.Error.WriteLine("etch verify-artifacts [--document JSON]... [--summary JSON]...");
    Console.Error.WriteLine("etch verify-behavioral-canary --input RECEIPT --provider-fingerprint HASH");
    Console.Error.WriteLine("etch verify-artifact-ledger --ledger JSON [--rehash-files true|false]");
    Console.Error.WriteLine("etch verify-compile --job JOB --pcblib-sha256 HASH --schlib-sha256 HASH");
    Console.Error.WriteLine("etch state-set-prevent-destroy --state STATE --output STATE --address ADDRESS --value true|false");
    Console.Error.WriteLine("etch verify-closure --closure JSON --summary JSON --summary JSON --second-summary JSON --second-summary JSON [--output JSON]");
    Console.Error.WriteLine("etch migrate-ir --input JSON --output JSON [--desired-hash HASH] [--prior-state-hash HASH]");
    Console.Error.WriteLine("etch hash-document --input JSON [--mode stream|legacy] [--compare-legacy true] [--library-numbers true]");
    Console.Error.WriteLine("etch assemble-bundle --output JSON --fields JSON [--resource JSON]...");
    Console.Error.WriteLine("etch patch-bundle-description --input BUNDLE --output BUNDLE --name NAME --description TEXT|--suffix TEXT");
    return code;
}

/// <summary>Sample outputer shapes for <c>outputer-generation-check</c> (Altium 26.10 / 26.12 IWSM_Outputer generation members).</summary>
public interface ILegacyOutputerSample { bool DM_Generate_OutputFilesTo(string outputDirectory, StringBuilder overrides); }
public interface IWideOutputerSample : ILegacyOutputerSample { bool DM_Generate_OutputFilesToW(string outputDirectory, string overrides); }
public interface IWideOtherShapeOutputerSample : ILegacyOutputerSample { int DM_Generate_OutputFilesToW(string outputDirectory, StringBuilder overrides); }

/// <summary><c>outputer-generation-check</c> failures: [{generator, exception, wrapped}] -> IsBrokenIpc2581Exporter per row.</summary>
static class OutputerFailureSamples
{
    internal static Exception? Make(string? kind) => kind switch
    {
        "MissingMethodException" => new MissingMethodException("PCB.IPCB_CustomShapeDonutParameters", "GetSatete_OuterDiameter"),
        "MissingFieldException" => new MissingFieldException("Sample", "Field"),
        "TypeLoadException" => new TypeLoadException("Sample type"),
        "InvalidOperationException" => new InvalidOperationException("exporter said no"),
        "COMException" => new System.Runtime.InteropServices.COMException("native failure"),
        null => null,
        _ => throw new ArgumentException("unknown exception kind " + kind)
    };
}

static class FlagProbeSamples
{
    // INSPECT-DIRTY: replay {flags: [bool per check], checks: [[index, object_id, step], ...]} through ModifiedFlagProbe.
    internal static JsonNode? FlagProbeCase(JsonObject c)
    {
        var flags = c["flags"]!.AsArray().Select(v => v!.GetValue<bool>()).ToArray();
        var reads = 0;
        JsonObject recorded = new();
        var probe = new ModifiedFlagProbe(() => flags[Math.Min(reads++, flags.Length - 1)], (key, value) => recorded[key] = value?.DeepClone());
        foreach (var check in c["checks"]!.AsArray())
            probe.Check(check![0]!.GetValue<int>(), check[1]!.GetValue<int>(), check[2]!.GetValue<string>());
        return new JsonObject { ["fired"] = probe.Fired, ["reads"] = reads, ["evidence"] = recorded };
    }
}
