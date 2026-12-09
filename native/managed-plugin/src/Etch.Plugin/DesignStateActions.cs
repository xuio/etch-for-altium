using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using Etch.ProviderData;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Versioned, composable design state across Altium's native project domains.</summary>
internal static class DesignStateActions
{
    private static readonly string[] AllScopes = ["project", "schematic-connectivity", "pcb-geometry-placement", "stackup-drill-impedance", "rules-classes-xsignals", "libraries", "bom-variants", "outjobs", "multiboard"];
    private static readonly string[] StableKeys = ["stable_id", "path", "designator", "name", "part_id", "mate_id", "group_id", "view_name", "id", "difference_id", "unique_id"];

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.state.inspect params", "project_path", "scopes", "compile", "library_paths", "multiboard_paths", "artifact_path", "include_library_primitives");
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectPath = project.DM_ProjectFullPath();
        // Resolving a project exposes its complete native document set before
        // any scoped inspector or compile is allowed to open those documents.
        // Lease that set up front so lifecycle reconciliation can distinguish
        // expected project dependencies from genuinely unexpected views.
        AutomationModule.LeaseDocumentPaths(Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Append(projectPath)          // a PrjMbd opens as a document of its own
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path!)).Select(path => path!).ToArray());
        var scopes = Scopes(parameters);
        var values = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        var losses = new List<object>();
        // One failing scope must not lose the others: each scope runs on its own, its partial values are
        // dropped and it is reported in failed_scopes. The job fails only when every requested scope failed.
        // A read-only violation (guard marker in the details, or a legacy *_MUTATED* code) is never absorbed: it fails the whole call.
        var failedScopes = new List<(string Scope, string? Path, string Code, string Message)>();
        void Run(IEnumerable<string> names, string? path, Action body)
        {
            var before = new HashSet<string>(values.Keys, StringComparer.Ordinal);
            try
            {
                body();
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !(ex is ApiException guarded && ReadOnlyGuardCore.IsReadOnlyViolation(guarded.Code, guarded.Details as JsonNode)))
            {
                foreach (var key in values.Keys.Where(key => !before.Contains(key)).ToArray())
                    values.Remove(key);
                var (code, message) = ex is ApiException api ? (api.Code, api.Message)
                    : ManagedActions.MissingFile(ex, "design.state.inspect", parameters) is { } missingFile ? (missingFile.Code, missingFile.Message)
                    : ("ALTIUM_OPERATION_FAILED", ex.Message);
                foreach (var name in names)
                    failedScopes.Add((name, path, code, message));
            }
        }
        if (scopes.Contains("project") || scopes.Contains("schematic-connectivity"))
            Run(new[] { "project", "schematic-connectivity" }.Where(scopes.Contains).ToArray(), null, () =>
        {
            var snapshot = ProjectSnapshotActions.Snapshot(client, JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath,
                compile = JsonFields.Bool(parameters, "compile", true)
            }, JsonOptions.Default));
            var json = JsonSerializer.SerializeToElement(snapshot, JsonOptions.Default);
            var snapshotState = json.TryGetProperty("state", out var nested) ? nested.Clone() : json.Clone();
            if (scopes.Contains("project"))
                values["project"] = Select(snapshotState, ["schema", "version", "project_path", "project_sha256", "compiled", "needs_compile", "violation_count", "documents", "variants", "harnesses", "project_parameters", "messages", "authority"]);
            if (scopes.Contains("schematic-connectivity"))
                values["schematic-connectivity"] = new
                {
                    connectivity = snapshotState.GetProperty("schematic_connectivity").Clone(),
                    topology = snapshotState.GetProperty("schematic_topology").Clone()
                };
        });
        var pcbPaths = Documents(project, ".PcbDoc");
        if (scopes.Overlaps(["pcb-geometry-placement", "stackup-drill-impedance", "rules-classes-xsignals"]))
            foreach (var path in pcbPaths)
            {
                object? board = null, advanced = null, connectivity = null;
                var shared = false;
                Run(new[] { "pcb-geometry-placement", "stackup-drill-impedance", "rules-classes-xsignals" }.Where(scopes.Contains).ToArray(), path, () =>
                {
                    board = PcbActions.Inspect(client, Args(new
                    {
                        path
                    }));
                    advanced = PcbAdvancedActions.Inspect(client, Args(new
                    {
                        path,
                        project_path = projectPath
                    }));
                    connectivity = ConnectivityActions.InspectPcb(client, Args(new
                    {
                        path
                    }));
                    shared = true;
                });
                if (!shared)
                    continue;
                if (scopes.Contains("pcb-geometry-placement"))
                    Run(["pcb-geometry-placement"], path, () => values["pcb-geometry-placement:" + path] = new
                    {
                        board,
                        advanced,
                        connectivity,
                        routing = PcbTopologyActions.RoutingInspect(client, Args(new
                        {
                            path
                        })),
                        rooms = RoomActions.Inspect(client, Args(new
                        {
                            path
                        })),
                        component_parameters = RoomActions.ComponentParameters(client, path)
                    });
                if (scopes.Contains("stackup-drill-impedance"))
                    Run(["stackup-drill-impedance"], path, () => values["stackup-drill-impedance:" + path] = new
                    {
                        board,
                        drill_pairs = PcbDrillActions.Inspect(client, Args(new
                        {
                            path
                        })),
                        grids = PcbGridActions.Inspect(client, Args(new
                        {
                            path
                        }))
                    });
                if (scopes.Contains("rules-classes-xsignals"))
                    Run(["rules-classes-xsignals"], path, () => values["rules-classes-xsignals:" + path] = new
                    {
                        advanced,
                        connectivity,
                        planes = PcbTopologyActions.PlanesInspect(client, Args(new
                        {
                            path
                        })),
                        teardrops = PcbTopologyActions.TeardropsInspect(client, Args(new
                        {
                            path
                        })),
                        testpoints = PcbTopologyActions.TestpointsInspect(client, Args(new
                        {
                            path
                        }))
                    });
            }
        if (scopes.Contains("bom-variants"))
            Run(["bom-variants"], null, () => values["bom-variants"] = BomActions.Inspect(Args(new
            {
                project_path = projectPath,
                grouped = false,
                include_parameters = true
            })));
        if (scopes.Contains("outjobs"))
            Run(["outjobs"], null, () =>
        {
            values["outjobs:discovery"] = OutJobActions.Discover(Args(new
            {
                project_path = projectPath
            }));
            foreach (var path in Documents(project, ".OutJob"))
                values["outjob:" + path] = OutJobActions.Inspect(client, Args(new
                {
                    project_path = projectPath,
                    path
                }));
        });
        if (scopes.Contains("libraries"))
            Run(["libraries"], null, () =>
        {
            var paths = Paths(parameters, "library_paths");
            if (paths.Length == 0)
                paths = Documents(project, ".SchLib").Concat(Documents(project, ".PcbLib")).ToArray();
            if (paths.Length == 0)
                losses.Add(new
                {
                    scope = "libraries",
                    code = "NO_PROJECT_LIBRARY_DOCUMENTS",
                    message = "No SchLib/PcbLib documents were present in the native project; external search paths remain explicit."
                });
            foreach (var path in paths)
                values["library:" + path] = LibraryActions.Inspect(client, Args(new
                {
                    path,
                    include_primitives = JsonFields.Bool(parameters, "include_library_primitives", false),
                    page_offset = 0,
                    page_limit = 5000
                }));
        });
        if (scopes.Contains("multiboard"))
            Run(["multiboard"], null, () =>
        {
            var paths = Paths(parameters, "multiboard_paths");
            if (paths.Length == 0)
                paths = Documents(project, ".MbsDoc").Concat(Documents(project, ".MbaDoc")).ToArray();
            if (paths.Length == 0)
                losses.Add(new
                {
                    scope = "multiboard",
                    code = "NO_PROJECT_MULTIBOARD_DOCUMENTS",
                    message = "No MbsDoc/MbaDoc documents were present in the native project."
                });
            foreach (var path in paths)
                values[(path.EndsWith(".MbaDoc", StringComparison.OrdinalIgnoreCase) ? "mbadoc:" : "mbsdoc:") + path] = path.EndsWith(".MbaDoc", StringComparison.OrdinalIgnoreCase) ? MultiBoardAssemblyActions.Inspect(client, Args(new
                {
                    path
                })) : MultiBoardActions.Inspect(client, Args(new
                {
                    path
                }));
        });
        // No values at all plus any failed scope is a failed job, not an empty "partial" success.
        if (failedScopes.Count > 0 && values.Count == 0)
            throw new ApiException(500, failedScopes[0].Code, $"no scope produced a value and {failedScopes.Count} scope(s) failed; first: {failedScopes[0].Scope}: {failedScopes[0].Message}",
                new { failed_scopes = FailedScopeRows(failedScopes) });
        var observed = values.ToDictionary(p => p.Key, p => StableValue(JsonSerializer.SerializeToElement(p.Value, JsonOptions.Default)), StringComparer.Ordinal);
        var evidenceHashes = observed.ToDictionary(p => p.Key, p => CanonicalJson.Hash(p.Value), StringComparer.Ordinal);
        var scopeValues = observed.ToDictionary(p => p.Key, p => SemanticValue(p.Value), StringComparer.Ordinal);
        var hashes = scopeValues.ToDictionary(p => p.Key, p => CanonicalJson.Hash(p.Value), StringComparer.Ordinal);
        var ownership = new
        {
            policy = "preserve-unowned",
            adoption = "explicit-stable-identity-only",
            owned_marker_prefix = "etch:",
            native_source_hashes = SourceHashes(project, Paths(parameters, "library_paths").Concat(Paths(parameters, "multiboard_paths")))
        };
        var state = new
        {
            schema = "org.etch.design-state",
            version = StateVersion,
            project_path = projectPath,
            scopes = scopes.OrderBy(v => v, StringComparer.Ordinal).ToArray(),
            scope_hashes = hashes,
            scope_values = scopeValues,
            observation_hashes = evidenceHashes,
            ownership,
            loss_report = losses,
            generated_utc = DateTimeOffset.UtcNow,
            authority = "semantic desired values plus independently content-addressed AD26 native observation evidence"
        };
        return InspectionArtifacts.Complete(parameters, new
        {
            state,
            partial = failedScopes.Count > 0,
            failed_scopes = FailedScopeRows(failedScopes),
            content_sha256 = CanonicalJson.Hash(new
            {
                state.schema,
                state.version,
                state.project_path,
                state.scopes,
                state.scope_hashes,
                state.scope_values,
                state.ownership,
                state.loss_report
            })
        });
    }

    private static object[] FailedScopeRows(IEnumerable<(string Scope, string? Path, string Code, string Message)> failures) =>
        failures.Select(failure => (object)new
        {
            scope = failure.Scope,
            path = failure.Path,
            code = failure.Code,
            message = failure.Message
        }).ToArray();

    internal static object Diff(JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.state.diff params", "before_path", "after_path", "artifact_path");
        JsonFields.Require(parameters, "before_path", "after_path");
        var beforeRoot = Read(parameters, "before_path");
        var afterRoot = Read(parameters, "after_path");
        RequireComplete(beforeRoot, "before_path");
        RequireComplete(afterRoot, "after_path");
        var before = State(beforeRoot);
        var after = State(afterRoot);
        Require(before);
        Require(after);
        RequireSameVersion(before.GetProperty("version").GetString(), after.GetProperty("version").GetString(), "before", "after");
        var changes = new List<object>();
        Walk("", before.GetProperty("scope_values"), after.GetProperty("scope_values"), changes);
        var beforeHashes = Map(before, "scope_hashes");
        var afterHashes = Map(after, "scope_hashes");
        var scopes = beforeHashes.Keys.Union(afterHashes.Keys, StringComparer.Ordinal).Where(k => beforeHashes.GetValueOrDefault(k) != afterHashes.GetValueOrDefault(k)).OrderBy(v => v, StringComparer.Ordinal).ToArray();
        var loss = new List<object>();
        Walk("/loss_report", before.GetProperty("loss_report"), after.GetProperty("loss_report"), loss);
        return InspectionArtifacts.Complete(parameters, new
        {
            schema = "org.etch.design-state-diff",
            version = "2.0.0",
            changed = changes.Count > 0 || loss.Count > 0,
            changed_scopes = scopes,
            change_count = changes.Count,
            changes,
            loss_changes = loss,
            before_content_sha256 = CanonicalJson.Hash(before),
            after_content_sha256 = CanonicalJson.Hash(after),
            authority = "stable-identity recursive semantic diff over canonical native scope state"
        });
    }

    // A partial inspection lacks its failed scopes; diffing it would report them as removed or unchanged.
    private static void RequireComplete(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("partial", out var partial) || partial.ValueKind != JsonValueKind.True)
            return;
        var failed = root.TryGetProperty("failed_scopes", out var rows) && rows.ValueKind == JsonValueKind.Array
            ? string.Join("; ", rows.EnumerateArray().Select(row => row.TryGetProperty("scope", out var scope) ? scope.ToString() : "?"))
            : "unknown";
        throw new ApiException(409, "DESIGN_STATE_PARTIAL", $"{name} is a partial design state (failed scopes: {failed}); re-inspect after fixing the failing scope before diffing.",
            new { parameter = name, failed_scopes = root.TryGetProperty("failed_scopes", out var detail) ? (object)detail.Clone() : Array.Empty<object>() });
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.state.plan params", "project_path", "desired_state_path", "change_set");
        JsonFields.Require(parameters, "project_path");
        return Plan(client, parameters, planChangeSet: true);
    }

    /// <summary>
    /// Scope drift plus the promoted native change set. A change set is planned whenever one is given, also without
    /// scope drift: schematic geometry edits (wires, labels, ports, harness entries) are not design-state scope values,
    /// so the schematic IR route sends them as a change set alone (desired_state_path may then be omitted).
    /// planChangeSet=false is the post-apply readback (the change set's expected hashes are spent by then).
    /// </summary>
    private static object Plan(IClient client, JsonElement parameters, bool planChangeSet)
    {
        var hasChangeSet = parameters.TryGetProperty("change_set", out var givenChangeSet) && givenChangeSet.ValueKind == JsonValueKind.Object;
        var hasDesired = parameters.TryGetProperty("desired_state_path", out var givenDesired) && givenDesired.ValueKind == JsonValueKind.String;
        if (!hasDesired && !hasChangeSet)
            throw new ApiException(400, "FIELD_REQUIRED", "desired_state_path (or a change_set for a change-set-only plan)");
        if (!hasDesired)
            return ChangeSetOnlyPlan(client, parameters, givenChangeSet, planChangeSet);
        var desiredPath = PathValue(parameters, "desired_state_path");
        var desired = State(JsonDocument.Parse(File.ReadAllBytes(desiredPath)).RootElement);
        Require(desired);
        RequireSameVersion(StateVersion, desired.GetProperty("version").GetString(), "current", "desired");
        var scopes = desired.GetProperty("scopes").EnumerateArray().Select(v => v.GetString()!).ToArray();
        var current = JsonSerializer.SerializeToElement(Inspect(client, Args(new
        {
            project_path = Required(parameters, "project_path"),
            scopes,
            compile = true,
            library_paths = PathsFromState(desired, "library:"),
            multiboard_paths = PathsFromState(desired, "mbsdoc:").Concat(PathsFromState(desired, "mbadoc:")).ToArray()
        })), JsonOptions.Default).GetProperty("state");
        var changes = new List<object>();
        Walk("", current.GetProperty("scope_values"), desired.GetProperty("scope_values"), changes);
        object? changePlan = null;
        if (changes.Count > 0 && !hasChangeSet)
            throw new ApiException(409, "DESIGN_STATE_CHANGE_SET_REQUIRED", "Drift exists; provide an explicit promoted native change_set describing the intended mutations.", new
            {
                change_count = changes.Count,
                changes = changes.Take(100)
            });
        if (hasChangeSet && planChangeSet)
            changePlan = ChangeSetActions.Plan(client, Args(new
            {
                change_set = givenChangeSet.Clone()
            }));
        var plan = new
        {
            schema = "org.etch.design-state-plan",
            version = "2.0.0",
            project_path = Required(parameters, "project_path"),
            desired_state_path = desiredPath,
            desired_content_sha256 = SemanticStateHash(desired),
            current_content_sha256 = SemanticStateHash(current),
            changed = changes.Count > 0 || changePlan is not null,
            change_count = changes.Count,
            changes,
            change_set = hasChangeSet ? givenChangeSet.Clone() : JsonDocument.Parse("null").RootElement.Clone(),
            change_set_only = changes.Count == 0 && changePlan is not null,
            native_change_plan = changePlan,
            preserves_unowned_objects = true,
            side_effect_free = true
        };
        return new
        {
            plan,
            plan_hash = CanonicalJson.Hash(plan),
            authority = "side-effect-free desired-state comparison plus promoted native change-set plan"
        };
    }

    private static object ChangeSetOnlyPlan(IClient client, JsonElement parameters, JsonElement changeSet, bool planChangeSet)
    {
        var changePlan = planChangeSet ? ChangeSetActions.Plan(client, Args(new { change_set = changeSet.Clone() })) : null;
        var plan = new
        {
            schema = "org.etch.design-state-plan",
            version = "2.0.0",
            project_path = Required(parameters, "project_path"),
            desired_state_path = (string?)null,
            changed = changePlan is not null,
            change_count = 0,
            changes = Array.Empty<object>(),
            change_set = changeSet.Clone(),
            change_set_only = true,
            native_change_plan = changePlan,
            preserves_unowned_objects = true,
            side_effect_free = true
        };
        return new
        {
            plan,
            plan_hash = CanonicalJson.Hash(plan),
            authority = "side-effect-free promoted native change-set plan (no design-state scope values given)"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.state.apply params", "project_path", "desired_state_path", "change_set", "expected_plan_hash");
        JsonFields.Require(parameters, "project_path", "expected_plan_hash");
        var withoutFields = new Dictionary<string, object?> { ["project_path"] = Required(parameters, "project_path") };
        if (parameters.TryGetProperty("desired_state_path", out var desiredField) && desiredField.ValueKind == JsonValueKind.String)
            withoutFields["desired_state_path"] = desiredField.GetString();
        if (parameters.TryGetProperty("change_set", out var cs) && cs.ValueKind == JsonValueKind.Object)
            withoutFields["change_set"] = cs.Clone();
        var without = Args(withoutFields);
        var planned = JsonSerializer.SerializeToElement(Plan(client, without), JsonOptions.Default);
        var actual = planned.GetProperty("plan_hash").GetString()!;
        var expected = Required(parameters, "expected_plan_hash");
        if (!Fixed(actual, expected))
            throw new ApiException(409, "DESIGN_STATE_PLAN_STALE", "Design-state plan changed after review.", new
            {
                expected,
                actual
            });
        var body = planned.GetProperty("plan");
        if (!body.GetProperty("changed").GetBoolean())
            return new
            {
                status = "no-op",
                plan_hash = actual,
                converged = true
            };
        var native = body.GetProperty("native_change_plan");
        var nativeHash = native.GetProperty("plan_hash").GetString()!;
        var result = ChangeSetActions.Apply(client, Args(new
        {
            change_set = parameters.GetProperty("change_set").Clone(),
            expected_plan_hash = nativeHash
        }));
        // Readback: the scope comparison again (the native change set already closed, reopened and hash-verified
        // every resource); the spent change set is not re-planned.
        var verify = Plan(client, without, planChangeSet: false);
        var verifyJson = JsonSerializer.SerializeToElement(verify, JsonOptions.Default);
        if (verifyJson.GetProperty("plan").GetProperty("change_count").GetInt32() > 0)
            throw new ApiException(422, "DESIGN_STATE_DRIFT_REMAINS", "Native apply completed but desired state did not converge.", new
            {
                remaining = verifyJson.GetProperty("plan").GetProperty("changes")
            });
        return new
        {
            status = "applied",
            plan_hash = actual,
            native_result = result,
            converged = true,
            authority = "native dependency-ordered change-set apply followed by complete no-drift reinspection"
        };
    }

    private static void Walk(string path, JsonElement a, JsonElement b, List<object> changes)
    {
        if (path.EndsWith("/unique_id", StringComparison.Ordinal))
            return;
        if (a.ValueKind != b.ValueKind)
        {
            changes.Add(new
            {
                path,
                kind = "changed",
                before = a.Clone(),
                after = b.Clone()
            });
            return;
        }
        if (a.ValueKind == JsonValueKind.Object)
        {
            var am = a.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
            var bm = b.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
            foreach (var key in am.Keys.Union(bm.Keys, StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal))
            {
                if (!am.TryGetValue(key, out var av))
                    changes.Add(new
                    {
                        path = path + "/" + key,
                        kind = "added",
                        after = bm[key]
                    });
                else if (!bm.TryGetValue(key, out var bv))
                    changes.Add(new
                    {
                        path = path + "/" + key,
                        kind = "removed",
                        before = av
                    });
                else
                    Walk(path + "/" + key, av, bv, changes);
            }
            return;
        }
        if (a.ValueKind == JsonValueKind.Array)
        {
            var aa = a.EnumerateArray().ToArray();
            var bb = b.EnumerateArray().ToArray();
            var key = StableKey(aa, bb);
            if (key is not null)
            {
                var am = aa.ToDictionary(v => v.GetProperty(key).ToString(), v => v, StringComparer.Ordinal);
                var bm = bb.ToDictionary(v => v.GetProperty(key).ToString(), v => v, StringComparer.Ordinal);
                foreach (var id in am.Keys.Union(bm.Keys, StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal))
                {
                    if (!am.TryGetValue(id, out var av))
                        changes.Add(new
                        {
                            path = path + "[" + key + "=" + id + "]",
                            kind = "added",
                            after = bm[id]
                        });
                    else if (!bm.TryGetValue(id, out var bv))
                        changes.Add(new
                        {
                            path = path + "[" + key + "=" + id + "]",
                            kind = "removed",
                            before = av
                        });
                    else
                        Walk(path + "[" + key + "=" + id + "]", av, bv, changes);
                }
            }
            else if (CanonicalJson.Hash(a) != CanonicalJson.Hash(b))
                changes.Add(new
                {
                    path,
                    kind = "changed",
                    before = a.Clone(),
                    after = b.Clone()
                });
            return;
        }
        var equal = a.ValueKind == JsonValueKind.String ? string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal) : a.GetRawText() == b.GetRawText();
        if (!equal)
            changes.Add(new
            {
                path,
                kind = "changed",
                before = a.Clone(),
                after = b.Clone()
            });
    }
    private static string? StableKey(JsonElement[] before, JsonElement[] after) => StableKeys.FirstOrDefault(key => Unique(before, key) && Unique(after, key));
    private static bool Unique(JsonElement[] values, string key)
    {
        if (values.Length == 0)
            return true;
        if (values.Any(v => v.ValueKind != JsonValueKind.Object || !v.TryGetProperty(key, out var p) || p.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)))
            return false;
        return values.Select(v => v.GetProperty(key).ToString()).Distinct(StringComparer.Ordinal).Count() == values.Length;
    }
    private static HashSet<string> Scopes(JsonElement p)
    {
        var result = p.TryGetProperty("scopes", out _) ? JsonFields.Strings(p, "scopes").ToHashSet(StringComparer.Ordinal) : AllScopes.ToHashSet(StringComparer.Ordinal);
        var invalid = result.Except(AllScopes, StringComparer.Ordinal).ToArray();
        if (invalid.Length > 0)
            throw new ApiException(400, "DESIGN_STATE_SCOPE_UNSUPPORTED", string.Join(",", invalid), new
            {
                supported = AllScopes
            });
        return result;
    }
    private static string[] Documents(IProject p, string extension) => Enumerable.Range(0, p.DM_LogicalDocumentCount()).Select(i => IProjectHelper.DM_LogicalDocuments(p, i)).Where(d => d is not null && d.DM_FullPath().EndsWith(extension, StringComparison.OrdinalIgnoreCase) && File.Exists(d.DM_FullPath())).Select(d => d!.DM_FullPath()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static object SourceHashes(IProject p, IEnumerable<string> extra) => Documents(p, ".SchDoc").Concat(Documents(p, ".PcbDoc")).Append(p.DM_ProjectFullPath()).Concat(extra).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => new { path, sha256 = FileHash(path) }).OrderBy(v => v.path, StringComparer.OrdinalIgnoreCase).ToArray();
    private static string[] Paths(JsonElement p, string name)
    {
        if (!p.TryGetProperty(name, out _))
            return [];
        return JsonFields.Strings(p, name).Select(path => ServerConfig.Load().RequireAllowedPath(path)).ToArray();
    }
    private static string[] PathsFromState(JsonElement state, string prefix) => state.GetProperty("scope_values").EnumerateObject().Where(p => p.Name.StartsWith(prefix, StringComparison.Ordinal)).Select(p => p.Name[prefix.Length..]).ToArray();
    private static JsonElement Select(JsonElement value, string[] names) => JsonSerializer.SerializeToElement(names.Where(n => value.TryGetProperty(n, out _)).ToDictionary(n => n, n => (object?)value.GetProperty(n).Clone()), JsonOptions.Default); private static Dictionary<string, string?> Map(JsonElement state, string name) => state.GetProperty(name).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString(), StringComparer.Ordinal); private static JsonElement State(JsonElement root) => root.TryGetProperty("state", out var s) ? s : root; private static void Require(JsonElement state)
    {
        if (state.GetProperty("schema").GetString() != "org.etch.design-state" || !KnownStateVersions.Contains(state.GetProperty("version").GetString()))
            throw new ApiException(400, "DESIGN_STATE_SCHEMA_INVALID", "Expected org.etch.design-state " + string.Join(" or ", KnownStateVersions) + ".");
    }
    /// <summary>2.2.0 (2026-12): pcb.advanced 2.0.0 payload, routing layer_kind/board_origin_nm, connectivity_state. Older
    /// snapshots stay readable for diffs between equal versions, but are never compared against a different version: the
    /// payload shapes differ, so a cross-version walk reports dozens of false changes.</summary>
    /// 2.3.0 (recheck 2026-12-03): connectivity nets routed_length_mm null + reason, track_length_mm, no internal units;
    /// stable_id on vias/polygons/topology; pad corner radius/outline; schematic parts sheet_location.
    /// 2.4.0 (2026-12-05): pcb-geometry-placement carries component_parameters (PCB-side component parameters).
    internal const string StateVersion = "2.4.0";
    private static readonly string[] KnownStateVersions = ["2.0.0", "2.1.0", "2.2.0", "2.3.0", StateVersion];
    internal static void RequireSameVersion(string? a, string? b, string baselineRole, string otherRole)
    {
        if (a != b)
            throw new ApiException(409, "DESIGN_STATE_VERSION_MISMATCH", $"{baselineRole} is design-state {a} but {otherRole} is {b}; payload shapes differ between versions, so no diff is computed. Re-run design.state.inspect to regenerate the {(a == StateVersion ? otherRole : baselineRole)} snapshot at {StateVersion}.", new
            {
                versions = new Dictionary<string, string?> { [baselineRole] = a, [otherRole] = b },
                current_version = StateVersion,
                migration = "regenerate the snapshot with design.state.inspect; reviewed old values must be re-applied by hand"
            });
    }
    private static string SemanticStateHash(JsonElement state) => CanonicalJson.Hash(new { schema = state.GetProperty("schema").GetString(), version = state.GetProperty("version").GetString(), project_path = state.GetProperty("project_path").GetString(), scopes = state.GetProperty("scopes").Clone(), scope_hashes = state.GetProperty("scope_hashes").Clone(), scope_values = state.GetProperty("scope_values").Clone(), loss_report = state.GetProperty("loss_report").Clone() });
    private static JsonElement StableValue(JsonElement value)
    {
        JsonNode? Walk(JsonElement item) => item.ValueKind switch
        {
            JsonValueKind.Object => new JsonObject(item.EnumerateObject().Where(p => p.Name is not ("generated_utc" or "inspected_utc" or "timestamp_utc")).OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => KeyValuePair.Create<string, JsonNode?>(p.Name, Walk(p.Value)))),
            JsonValueKind.Array => new JsonArray(item.EnumerateArray().Select(Walk).ToArray()),
            JsonValueKind.String => JsonValue.Create(item.GetString()),
            JsonValueKind.Number => JsonNode.Parse(item.GetRawText()),
            JsonValueKind.True => JsonValue.Create(true),
            JsonValueKind.False => JsonValue.Create(false),
            _ => null
        };
        return JsonSerializer.SerializeToElement(Walk(value), JsonOptions.Default);
    }
    /// <summary>Observation-only evidence (pcb.connectivity.inspect connectivity_state): it varies with whether the document
    /// was already open/refreshed and with unsaved edits, so it must not reach scope_values or plan_hash (else Apply's re-Plan
    /// reports a false DESIGN_STATE_PLAN_STALE).</summary>
    internal static readonly string[] ObservationOnly = ["invalid_before_refresh", "modified_flag_before", "modified_flag_after_refresh", "on_disk_file_unchanged", "refresh_error", "read_only_unchanged"];
    private static JsonElement SemanticValue(JsonElement value)
    {
        var observedOnly = new HashSet<string>(["sha256", "content_sha256", "semantic_hash", "project_sha256", "native_state_hash", "native_source_hashes", "generated_utc", "inspected_utc", "timestamp_utc", "modified", "compiled", "needs_compile", "violation_count", "messages", "authority", "artifact", "source_description", "unique_id", .. ObservationOnly], StringComparer.OrdinalIgnoreCase);
        bool Ephemeral(JsonElement item) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("physical_document", out var physical) && physical.ValueKind == JsonValueKind.False;
        string SortKey(JsonNode? node) => node is null ? "null" : JsonSerializer.Serialize(CanonicalJson.Canonical(JsonSerializer.SerializeToElement(node, JsonOptions.Default)), JsonOptions.Default);
        JsonNode? Array(JsonElement item)
        {
            var source = item.EnumerateArray().Where(v => !Ephemeral(v)).ToArray();
            var values = source.Select(Walk);
            if (source.Length > 0 && source.All(v => v.ValueKind == JsonValueKind.Object && v.TryGetProperty("unique_id", out _)))
                values = values.OrderBy(SortKey, StringComparer.Ordinal);
            return new JsonArray(values.ToArray());
        }
        JsonNode? Walk(JsonElement item) => item.ValueKind switch
        {
            JsonValueKind.Object => new JsonObject(item.EnumerateObject().Where(p => !observedOnly.Contains(p.Name)).OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => KeyValuePair.Create<string, JsonNode?>(p.Name, Walk(p.Value)))),
            JsonValueKind.Array => Array(item),
            JsonValueKind.String => JsonValue.Create(item.GetString()),
            JsonValueKind.Number => JsonNode.Parse(item.GetRawText()),
            JsonValueKind.True => JsonValue.Create(true),
            JsonValueKind.False => JsonValue.Create(false),
            _ => null
        };
        return JsonSerializer.SerializeToElement(Walk(value), JsonOptions.Default);
    }
    private static JsonElement Read(JsonElement p, string name)
    {
        var path = PathValue(p, name);
        using var d = JsonDocument.Parse(File.ReadAllBytes(path));
        return d.RootElement.Clone();
    }
    private static string PathValue(JsonElement p, string name)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(p, name));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        return path;
    }
    private static JsonElement Args(object value) => JsonSerializer.SerializeToElement(value, JsonOptions.Default); private static string Required(JsonElement v, string n) => v.TryGetProperty(n, out var x) && x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()) ? x.GetString()! : throw JsonFields.Missing(n); private static string FileHash(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }
    private static bool Fixed(string a, string b) => a.Length == 64 && b.Length == 64 && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));
}
