using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Materialize managed logical connectivity. Wire geometry is derived and not an apply key.</summary>
internal static class LogicalConnectivityActions
{
    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "logical.connectivity.plan params", "project_path", "desired", "desired_path", "observed", "approvals");
        var desired = Desired(parameters);
        var projectPath = ServerConfig.Load().RequireAllowedPath(Required(parameters, "project_path"));
        var desiredHash = "sha256:" + CanonicalJson.Hash(desired);
        var projectOptionsHash = ProjectOptionsActions.CurrentSemanticHash(projectPath);
        return new
        {
            schema = "org.etch.logical-connectivity-plan",
            version = "1.0.0",
            project_path = projectPath,
            desired_hash = desiredHash,
            project_options_hash = projectOptionsHash,
            authority = "host-side logical intent plus live typed native project-options semantic binding; native apply materializes placement",
            status = "host-intent/native-options-bound"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "logical.connectivity.apply params", "project_path", "desired", "desired_path", "expected_desired_hash", "expected_project_options_hash", "placement", "placement_path", "approvals");
        var desired = Desired(parameters);
        var expected = JsonFields.String(parameters, "expected_desired_hash");
        if (string.IsNullOrWhiteSpace(expected))
            throw new ApiException(400, "LOGICAL_PLAN_HASH_REQUIRED", "Apply requires the host plan desired_hash.");
        var actualDesiredHash = "sha256:" + CanonicalJson.Hash(desired);
        if (!FileSha256.Matches(expected, actualDesiredHash))
            throw new ApiException(409, "LOGICAL_PLAN_HASH_STALE", "Logical desired state changed after planning.", new
            {
                expected,
                actual = actualDesiredHash
            });
        var placement = Placement(parameters);
        var projectPath = ServerConfig.Load().RequireAllowedPath(Required(parameters, "project_path"));
        var expectedOptions = Required(parameters, "expected_project_options_hash");
        var actualOptions = ProjectOptionsActions.CurrentSemanticHash(projectPath);
        if (!expectedOptions.Equals(actualOptions, StringComparison.Ordinal))
            throw new ApiException(409, "PROJECT_OPTIONS_HASH_STALE", "Connectivity semantics changed after logical planning.", new
            {
                expected = expectedOptions,
                actual = actualOptions
            });
        if (!File.Exists(projectPath))
            throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", projectPath);
        if (desired.TryGetProperty("schema", out var schema) && schema.GetString() != "org.etch.logical-connectivity")
            throw new ApiException(400, "LOGICAL_SCHEMA_REQUIRED", "desired must be org.etch.logical-connectivity.");
        ValidateHierarchyBoundaries(desired);
        var projectRoot = Path.GetDirectoryName(projectPath)!;
        var objects = placement.GetProperty("objects").EnumerateArray().Select(value => value.Clone()).ToList();
        var sheetNames = objects.Select(value => Required(value, "sheet")).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // The target sheets come from the placement recipe (sheet name + project folder), not from a *_path
        // parameter, so the lifecycle cannot see them: lease them before the first open, and the project's own
        // documents before every compile, or reconciliation reports UNEXPECTED_DOCUMENT_OPENED after a
        // successful apply (live 26.12).
        AutomationModule.LeaseDocumentPaths(sheetNames.Select(name => Path.Combine(projectRoot, name + ".SchDoc")).Where(File.Exists).ToArray());
        var backups = SnapshotSheets(projectRoot, sheetNames);
        var live = SnapshotSheets(projectRoot, sheetNames);
        var materialized = new List<object>();
        var terminals = new List<object>();
        var diagnoses = new List<object>();
        var accepted = new List<(string Designator, string Pin, string Net)>();
        try
        {
            foreach (var group in objects.GroupBy(value => Required(value, "sheet"), StringComparer.OrdinalIgnoreCase))
            {
                var path = Path.Combine(projectRoot, group.Key + ".SchDoc");
                if (!File.Exists(path))
                    throw new ApiException(404, "SHEET_NOT_FOUND", path);
                materialized.Add(ApplySheet(client, path, [.. group], terminals, diagnoses, projectPath, live, accepted));
            }
            var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath
            }, JsonOptions.Default));
            LeaseProjectDocuments(project);
            project.DM_ClearViolations();
            var compiled = project.DM_Compile();
            if (!compiled)
                throw new ApiException(422, "LOGICAL_COMPILE_FAILED", "Altium failed to compile the materialized logical intent.",
                    new
                    {
                        project_path = projectPath,
                        violation_count = project.DM_ViolationCount()
                    });
            VerifyPinMembership(client, projectPath, desired);
            ShowWorkingDocument(client, projectRoot, sheetNames);
            return new
            {
                status = "applied",
                project_path = projectPath,
                desired_hash = expected,
                project_options_hash = actualOptions,
                compile_success = compiled,
                pin_membership_verified = true,
                hidden_net_name_used = false,
                terminals,
                pin_diagnoses = diagnoses,
                sheets = materialized,
                authority = "managed ports/entries/harness/labels; pin-bind proposes the post-MoveToXY free end then materialize-then-verifies; compiler membership is the join authority; HiddenNetName never used"
            };
        }
        catch (Exception applyError)
        {
            try
            {
                RestoreSheets(client, backups);
            }
            catch (Exception rollbackError)
            {
                throw new ApiException(500, "ROLLBACK_FAILED", "Logical apply failed and project-level rollback could not be verified.",
                    new
                    {
                        error = applyError.Message,
                        apply_code = (applyError as ApiException)?.Code,
                        rollback_error = rollbackError.Message
                    });
            }
            ShowWorkingDocument(client, projectRoot, sheetNames);
            if (applyError is ApiException api && api.Code is "PIN_BIND_NOT_JOINED" or "PIN_BIND_NET_AMBIGUOUS" or "PIN_TERMINAL_UNAVAILABLE")
                throw;
            throw new ApiException(422, "LOGICAL_APPLY_FAILED", "Logical connectivity apply failed; original sheets were restored.",
                new
                {
                    error = applyError.Message,
                    apply_code = (applyError as ApiException)?.Code,
                    apply_details = (applyError as ApiException)?.Details
                });
        }
    }

    private static void ShowWorkingDocument(IClient client, string projectRoot, IReadOnlyList<string> sheetNames)
    {
        try
        {
            var sheet = sheetNames.FirstOrDefault(value => value.Equals("Top", StringComparison.OrdinalIgnoreCase)) ?? sheetNames.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(sheet))
                return;
            var path = Path.Combine(projectRoot, sheet + ".SchDoc");
            var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path);
            if (document is null)
                return;
            ForegroundLease.ShowDocument(client, document);
            document.Focus();
            System.Windows.Forms.Application.DoEvents();
        }
        catch (Exception)
        {
            // Visibility is an operator aid after the transaction; it is
            // deliberately never a state-critical apply precondition.
        }
    }

    private static void LeaseProjectDocuments(EDP.IProject project) =>
        AutomationModule.LeaseDocumentPaths(Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => EDP.IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Where(value => !string.IsNullOrWhiteSpace(value) && File.Exists(value!)).Select(value => value!).ToArray());

    private static object ApplySheet(IClient client, string path, List<JsonElement> objects, List<object> terminals, List<object> diagnoses, string projectPath, Dictionary<string, (string Backup, string Hash)> live, List<(string Designator, string Pin, string Net)> accepted)
    {
        // Parent sheet-entry handles live on the sheet-symbol body.  Refresh
        // Altium-authored outward stubs before pin routing so every entry,
        // including a name that occurs only once, has an exposed native net
        // anchor. Proposal rollback retains this staged scaffold state; the
        // outer project transaction still restores the original documents.
        ProjectScaffoldActions.LabelSameNamedEntries(client, path);
        RefreshBackup(live, path);
        var existing = ExistingUniqueIds(client, path);
        objects = ExpandPinBinds(client, path, objects, existing, terminals, diagnoses, projectPath, live, accepted);
        existing = ExistingUniqueIds(client, path);
        var operations = new List<object>();
        foreach (var item in objects.Where(value => Required(value, "kind") is "port" or "net-label" or "wire" or "junction" or "signal-harness" or "harness-connector"))
        {
            var kind = Required(item, "kind");
            var stableId = Required(item, "stable_id");
            var derived = item.TryGetProperty("derived", out var derivedValue) && derivedValue.ValueKind == JsonValueKind.True;
            if (derived && existing.Contains(stableId))
                continue;
            var action = existing.Contains(stableId) ? "update" : "create";
            operations.Add(new
            {
                action,
                stable_id = stableId,
                kind,
                properties = Properties(item, kind)
            });
        }
        if (operations.Count > 0)
            SchematicActions.Apply(client, JsonSerializer.SerializeToElement(new
            {
                path,
                expected_sha256 = HashFile(path),
                operations
            }, JsonOptions.Default));
        ApplySheetEntries(client, path, objects);
        ProjectScaffoldActions.LabelSameNamedEntries(client, path);
        return new
        {
            path,
            sha256 = HashFile(path),
            operation_count = operations.Count
        };
    }

    private static void ApplySheetEntries(IClient client, string path, List<JsonElement> objects)
    {
        var additions = objects.Where(value => Required(value, "kind") == "sheet-entry").ToArray();
        if (additions.Length == 0)
            return;
        var inspect = ReusableBlockActions.Inspect(client, JsonSerializer.SerializeToElement(new
        {
            path
        }, JsonOptions.Default));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(inspect, JsonOptions.Default));
        if (!document.RootElement.TryGetProperty("symbols", out var symbols))
            return;
        var instances = new List<object>();
        foreach (var symbol in symbols.EnumerateArray())
        {
            var symbolName = JsonFields.String(symbol, "name") ?? "";
            var extra = additions.Where(value => string.Equals(JsonFields.String(value, "symbol"), symbolName, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (extra.Length == 0)
                continue;
            var entries = new List<object>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var existingEntries = symbol.TryGetProperty("entries", out var entryList) ? entryList : default;
            foreach (var entry in existingEntries.EnumerateArrayOrEmpty())
            {
                var name = Required(entry, "name");
                var replacement = extra.FirstOrDefault(value => string.Equals(Required(value, "stable_id"), JsonFields.String(entry, "stable_id"), StringComparison.OrdinalIgnoreCase));
                if (replacement.ValueKind != JsonValueKind.Object)
                    replacement = extra.FirstOrDefault(value => string.Equals(Required(value, "name"), name, StringComparison.Ordinal));
                entries.Add(EntryFromInspect(entry, replacement));
                seen.Add(replacement.ValueKind == JsonValueKind.Object ? Required(replacement, "name") : name);
            }
            foreach (var item in extra)
            {
                if (!seen.Add(Required(item, "name")))
                    continue;
                var at = item.GetProperty("at_nm");
                entries.Add(new
                {
                    stable_id = Required(item, "stable_id"),
                    name = Required(item, "name"),
                    side = "left",
                    io_type = 1,
                    at_nm = new[] { at[0].GetInt64(), at[1].GetInt64() }
                });
            }
            instances.Add(new
            {
                stable_id = Required(symbol, "stable_id"),
                mode = JsonFields.String(symbol, "mode") == "reusable-sheet" ? "reusable-sheet" : "explicit-instance",
                name = symbolName,
                file_name = Required(symbol, "file_name"),
                at_nm = new[] { symbol.GetProperty("x_nm").GetInt64(), symbol.GetProperty("y_nm").GetInt64() },
                size_nm = new[] { symbol.GetProperty("width_nm").GetInt64(), symbol.GetProperty("height_nm").GetInt64() },
                parameters = symbol.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object ? parameters : JsonSerializer.SerializeToElement(new Dictionary<string, string>()),
                entries
            });
        }
        if (instances.Count == 0)
            return;
        ReusableBlockActions.Apply(client, JsonSerializer.SerializeToElement(new
        {
            path,
            expected_sha256 = HashFile(path),
            instances,
            allow_update = true
        }, JsonOptions.Default));
    }

    private static object Properties(JsonElement item, string kind)
    {
        if (kind == "port")
        {
            var at = ToInternal(item.GetProperty("at_nm"));
            // One port size rule (SchematicDirectivePlan.PortGeometry): a width without auto_size is a
            // fixed width, no width keeps auto_size; auto_size is always sent explicitly.
            var (autoSize, portWidth, portHeight) = SchematicDirectivePlan.PortGeometry(
                item.TryGetProperty("auto_size", out var autoValue) && autoValue.ValueKind is JsonValueKind.True or JsonValueKind.False ? autoValue.GetBoolean() : null,
                item.TryGetProperty("width_internal", out var widthValue) && widthValue.ValueKind == JsonValueKind.Number ? widthValue.GetInt32() : null,
                item.TryGetProperty("height_internal", out var heightValue) && heightValue.ValueKind == JsonValueKind.Number ? heightValue.GetInt32() : null);
            return new
            {
                name = Required(item, "name"),
                at_internal = at,
                width_internal = portWidth,
                height_internal = portHeight,
                auto_size = autoSize
            };
        }
        if (kind == "net-label")
        {
            var at = ToInternal(item.GetProperty("at_nm"));
            return new
            {
                text = Required(item, "name"),
                at_internal = at
            };
        }
        if (kind is "wire" or "signal-harness")
        {
            var vertices = item.GetProperty("vertices_nm").EnumerateArray().Select(ToInternal).ToArray();
            return new
            {
                vertices_internal = vertices,
                line_width = 1
            };
        }
        if (kind == "junction")
        {
            var at = ToInternal(item.GetProperty("at_nm"));
            return new
            {
                at_internal = at,
                size = 1
            };
        }
        var location = ToInternal(item.GetProperty("at_nm"));
        var size = item.TryGetProperty("size_nm", out var sizeValue) ? sizeValue : default;
        var width = size.ValueKind == JsonValueKind.Array ? NativeUnits.NanometersToCoord(size[0].GetInt64()) : 2000000;
        var height = size.ValueKind == JsonValueKind.Array ? NativeUnits.NanometersToCoord(size[1].GetInt64()) : 4000000;
        var entries = new List<object>();
        var index = 0;
        foreach (var signal in (item.TryGetProperty("signals", out var list) ? list : default).EnumerateArrayOrEmpty())
        {
            index++;
            entries.Add(new
            {
                stable_id = Required(item, "stable_id") + "-" + signal.GetString(),
                name = signal.GetString(),
                side = 0,
                distance_from_top_internal = NativeUnits.NanometersToCoord(2_000_000L * index)
            });
        }
        return new
        {
            name = Required(item, "name"),
            at_internal = location,
            width_internal = width,
            height_internal = height,
            line_width = 0,
            entries
        };
    }

    private static List<JsonElement> ExpandPinBinds(IClient client, string path, List<JsonElement> objects, HashSet<string> existing, List<object> terminals, List<object> diagnoses, string projectPath, Dictionary<string, (string Backup, string Hash)> live, List<(string Designator, string Pin, string Net)> accepted)
    {
        var binds = objects.Where(value => Required(value, "kind") == "pin-bind").ToList();
        if (binds.Count == 0)
            return objects;
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path)
            ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path)
            ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var expanded = objects.Where(value => Required(value, "kind") != "pin-bind").ToList();
        var pending = new List<(JsonElement Bind, int X, int Y)>();
        foreach (var bind in binds)
        {
            var stableId = Required(bind, "stable_id");
            var wireId = stableId + "-wire";
            if (existing.Contains(stableId) || existing.Contains(wireId))
                continue;
            var designator = Required(bind, "designator");
            var pinNumber = JsonFields.String(bind, "pin") ?? Required(bind, "name");
            var found = PinTerminalActions.Find(schematic, designator, pinNumber);
            if (found is null)
                throw new ApiException(422, "PIN_TERMINAL_UNAVAILABLE", "Placed pin was not found on the sheet.", new
                {
                    path,
                    designator,
                    pin = pinNumber
                });
            diagnoses.Add(PinTerminalActions.DiagnosePin(found.Value.Pin, found.Value.Component, PinTerminalActions.ReadCompiled(projectPath, designator, pinNumber)));
            var free = PinTerminalActions.Proposals(found.Value.Pin, found.Value.Component).FirstOrDefault(value => value.Name == "proposal:free-end");
            pending.Add((bind, free.Name is null ? 0 : free.X, free.Name is null ? 0 : free.Y));
        }
        _ = document;
        if (pending.Count == 0)
            return expanded;
        // Keep each component's fan-out contiguous, sweep components left to
        // right, and route each fan-out bottom to top. Interleaving adjacent
        // components can surround the second component (or an unfinished pin
        // of the first) with already-verified wires even though the same set
        // is planar in grouped order. The compiler verifies every step.
        var ordered = pending.GroupBy(value => Required(value.Bind, "designator"), StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Min(value => value.X))
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .SelectMany(group => group.OrderBy(value => value.Y).ThenBy(value => value.X)
                .ThenBy(value => Required(value.Bind, "stable_id"), StringComparer.Ordinal))
            .Select(value => value.Bind).ToList();
        return ExpandProposals(client, path, projectPath, expanded, ordered, terminals, live, accepted);
    }

    private static List<JsonElement> ExpandProposals(
        IClient client,
        string path,
        string projectPath,
        List<JsonElement> expanded,
        List<JsonElement> pending,
        List<object> terminals,
        Dictionary<string, (string Backup, string Hash)> live,
        List<(string Designator, string Pin, string Net)> accepted)
    {
        foreach (var bind in pending)
        {
            var designator = Required(bind, "designator");
            var pinNumber = JsonFields.String(bind, "pin") ?? Required(bind, "name");
            var net = Required(bind, "name");
            var baseline = NamedCompiledNets(projectPath, net);
            if (baseline.Count > 1)
                throw new ApiException(422, "PIN_BIND_NET_AMBIGUOUS", "The requested net is ambiguous before materialization.",
                    new
                    {
                        net,
                        net_count = baseline.Count,
                        nets = baseline.Select(NetRow).ToArray()
                    });
            var sheetNet = LiveSheetNetName(client, path, net) ?? net;
            var joined = false;
            var tried = new List<object>();
            foreach (var proposal in FreshProposals(client, path, projectPath, designator, pinNumber))
            {
                // Within one sheet, named connectivity is expressed with a
                // net label. A sheet port is a hierarchy boundary and must
                // never be invented or moved as a local wiring shortcut.
                // Existing native anchors remain a compiler-verified fallback.
                var attempts = new List<((int X, int Y)? Anchor, string? Label, HierarchyBoundary[] Boundaries)> { (null, sheetNet, []) };
                if (!sheetNet.Equals(net, StringComparison.OrdinalIgnoreCase))
                    attempts.Add((null, net, []));
                foreach (var boundaries in FindHierarchyBoundarySets(client, path, net))
                    attempts.Add((null, sheetNet, boundaries));
                foreach (var found in FindNetAnchors(client, path, net))
                    attempts.Add((found, null, []));
                foreach (var (anchor, label, boundaries) in attempts)
                {
                    var attempt = new List<JsonElement>();
                    var attemptTerminals = new List<object>();
                    var terminal = new PinTerminalActions.Terminal(proposal.X, proposal.Y, proposal.Name, false);
                    var dest = anchor;
                    foreach (var hierarchyBoundary in boundaries)
                        AppendBoundaryLabel(attempt, bind, hierarchyBoundary, sheetNet);
                    try
                    {
                        AppendStub(client, path, attempt, bind, terminal, attemptTerminals, proposal: true, anchor: dest, labelName: label, escapeDx: proposal.Dx, escapeDy: proposal.Dy);
                    }
                    catch (ApiException routeError) when (routeError.Code == "SCHEMATIC_ROUTE_UNAVAILABLE")
                    {
                        tried.Add(new
                        {
                            proposal = proposal.Name,
                            terminal = new
                            {
                                proposal.X,
                                proposal.Y
                            },
                            anchor = anchor is { } routeRequested ? new
                            {
                                routeRequested.X,
                                routeRequested.Y
                            } : null,
                            label,
                            hierarchy_boundaries = boundaries,
                            route_error = routeError.Code,
                            route_details = routeError.Details
                        });
                        continue;
                    }
                    var operations = attempt.Select(value => new
                    {
                        action = JsonFields.String(value, "action") ?? "create",
                        stable_id = Required(value, "stable_id"),
                        kind = Required(value, "kind"),
                        properties = Properties(value, Required(value, "kind"))
                    }).ToArray();
                    SchematicActions.Apply(client, JsonSerializer.SerializeToElement(new
                    {
                        path,
                        expected_sha256 = HashFile(path),
                        operations
                    }, JsonOptions.Default));
                    var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
                    {
                        project_path = projectPath
                    }, JsonOptions.Default));
                    LeaseProjectDocuments(project);
                    project.DM_ClearViolations();
                    project.DM_Compile();
                    var currentJoined = PinJoined(projectPath, designator, pinNumber, net, failOnAmbiguity: false);
                    var preservesAccepted = currentJoined && accepted.All(value =>
                        PinJoined(projectPath, value.Designator, value.Pin, value.Net, failOnAmbiguity: false));
                    if (preservesAccepted)
                    {
                        expanded.AddRange(attempt);
                        terminals.AddRange(attemptTerminals);
                        RefreshBackup(live, path);
                        accepted.Add((designator, pinNumber, net));
                        joined = true;
                        break;
                    }
                    object? wire = null;
                    try
                    {
                        wire = InspectBindWire(client, path, Required(bind, "stable_id") + "-wire");
                    }
                    catch (Exception) { }
                    tried.Add(new
                    {
                        proposal = proposal.Name,
                        terminal = new
                        {
                            proposal.X,
                            proposal.Y
                        },
                        anchor = anchor is { } requested ? new
                        {
                            requested.X,
                            requested.Y
                        } : null,
                        label,
                        hierarchy_boundaries = boundaries,
                        wire,
                        current_joined = currentJoined,
                        preserves_accepted = preservesAccepted,
                        disturbed = accepted.Where(value => !PinJoined(projectPath, value.Designator, value.Pin, value.Net, failOnAmbiguity: false))
                            .Select(value => new { designator = value.Designator, pin = value.Pin, net = value.Net }).ToArray(),
                        named_nets = NamedCompiledNets(projectPath, net).Select(NetRow).ToArray(),
                        pin_nets = NetSnapshot(projectPath, designator, pinNumber, net)
                    });
                    RestoreSheets(client, new Dictionary<string, (string Backup, string Hash)>(StringComparer.OrdinalIgnoreCase) { [path] = live[path] });
                    // A failed proposal is evidence, not a terminal outcome.
                    // The saved-sheet rollback above makes it safe to try the
                    // remaining exact anchors before failing the whole bind.
                }
                if (joined)
                    break;
            }
            if (!joined)
                throw new ApiException(422, "PIN_BIND_NOT_JOINED", "Every post-MoveToXY free-end proposal failed compiler membership.", new
                {
                    path,
                    designator,
                    pin = pinNumber,
                    net,
                    tried
                });
        }
        return expanded;
    }

    private readonly record struct BindProposal(int X, int Y, string Name, int Dx, int Dy);

    private static IReadOnlyList<BindProposal> FreshProposals(IClient client, string path, string projectPath, string designator, string pinNumber)
    {
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path)
            ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path)
            ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var found = PinTerminalActions.Find(schematic, designator, pinNumber)
            ?? throw new ApiException(422, "PIN_TERMINAL_UNAVAILABLE", "Placed pin was not found on the sheet.", new
            {
                path,
                designator,
                pin = pinNumber
            });
        var direction = (int)found.Pin.Internal_GetState_Orientation() switch
        {
            1 => (Dx: 0, Dy: 1),
            2 => (Dx: -1, Dy: 0),
            3 => (Dx: 0, Dy: -1),
            _ => (Dx: 1, Dy: 0)
        };
        var proposals = PinTerminalActions.Proposals(found.Pin, found.Component)
            .Select(value => new BindProposal(value.X, value.Y, value.Name, direction.Dx, direction.Dy)).ToList();
        if (PinTerminalActions.ReadCompiled(projectPath, designator, pinNumber) is { } compiled)
            proposals.Add(new BindProposal(compiled.X, compiled.Y, "proposal:compiled-dm", direction.Dx, direction.Dy));
        _ = document;
        return proposals;
    }

    private static string? LiveSheetNetName(IClient client, string path, string net)
    {
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path);
        if (document is null)
            return null;
        var server = SCH.GlobalVars.SchServer;
        if (server is null)
            return null;
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path);
        if (schematic is null)
            return null;
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic);
        if (iterator is null)
            return null;
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (item.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("ePort"))
                    continue;
                var name = ((SCH.ISch_Port)item).GetState_Name();
                if (name.Equals(net, StringComparison.OrdinalIgnoreCase))
                    return name;
            }
        }
        finally
        {
            var owned = iterator;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned);
        }
        return null;
    }

    private static List<(int X, int Y)?> FindNetAnchors(IClient client, string path, string net)
    {
        var anchors = new List<(int X, int Y)?>();
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path);
        if (document is null)
            return anchors;
        var server = SCH.GlobalVars.SchServer;
        if (server is null)
            return anchors;
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path);
        if (schematic is null)
            return anchors;
        var aliases = new[] { net };
        var handles = new List<(int X, int Y)>();
        var wires = new List<(int X, int Y)[]>();
        var labels = new List<(int X, int Y)>();
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic);
        if (iterator is null)
            return anchors;
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                var id = item.Internal_GetState_ObjectId();
                if (id == (int)AltiumEnum.Value<SCH.TObjectId>("ePort"))
                {
                    var port = (SCH.ISch_Port)item;
                    if (!aliases.Contains(port.GetState_Name(), StringComparer.OrdinalIgnoreCase))
                        continue;
                    var at = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)port);
                    handles.Add((at.X, at.Y));
                    handles.Add((at.X + port.GetState_Width(), at.Y));
                }
                else if (id == (int)AltiumEnum.Value<SCH.TObjectId>("eWire"))
                {
                    var polygon = (SCH.ISch_Polygon)item;
                    var count = polygon.GetState_VerticesCount();
                    var vertices = new (int X, int Y)[count];
                    for (var index = 1; index <= count; index++)
                    {
                        var vertex = SCH.ISch_PolygonHelper.GetState_Vertex(polygon, index);
                        vertices[index - 1] = (vertex.X, vertex.Y);
                    }
                    wires.Add(vertices);
                }
                else if (id == (int)AltiumEnum.Value<SCH.TObjectId>("eNetLabel"))
                {
                    var text = item.GetState_Text();
                    if (!aliases.Contains(text, StringComparer.OrdinalIgnoreCase))
                        continue;
                    var at = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)item);
                    labels.Add((at.X, at.Y));
                }
            }
        }
        finally
        {
            var owned = iterator;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned);
        }
        CollectSheetEntryHandles(schematic, aliases, handles);
        var seen = new HashSet<(int X, int Y)>();
        void Add((int X, int Y) point)
        {
            if (seen.Add(point))
                anchors.Add(point);
        }
        foreach (var wire in wires)
        {
            if (!wire.Any(vertex => handles.Any(handle => Near(vertex, handle))))
                continue;
            foreach (var vertex in wire)
                Add(vertex);
        }
        foreach (var handle in handles)
            Add(handle);
        foreach (var label in labels)
            Add(label);
        return anchors;
    }

    private static void CollectSheetEntryHandles(SCH.ISch_Document schematic, string[] aliases, List<(int X, int Y)> handles)
    {
        foreach (var root in SheetChildren(schematic))
        {
            var id = root.Internal_GetState_ObjectId();
            if (AltiumEnum.NameOf((SCH.TObjectId)id) is not "eSheetSymbol" and not "eReuseSheetSymbol")
                continue;
            var symbol = (SCH.ISch_SheetSymbol)root;
            var location = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)symbol);
            var group = (SCH.ISch_RectangularGroup)symbol;
            var width = group.GetState_XSize();
            foreach (var child in SheetChildren(symbol))
            {
                if (child.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSheetEntry"))
                    continue;
                var entry = (SCH.ISch_SheetEntry)child;
                if (!aliases.Contains(entry.GetState_Name(), StringComparer.OrdinalIgnoreCase))
                    continue;
                var x = (int)SCH.ISch_SheetEntryHelper.GetState_Side(entry) == 1 ? location.X + width : location.X;
                var dist = entry.GetState_DistanceFromTop();
                handles.Add((x, location.Y - dist));
            }
        }
    }

    private static SCH.ISch_BasicContainer[] SheetChildren(SCH.ISch_BasicContainer container)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(container) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", container.GetState_UniqueId());
        var values = new List<SCH.ISch_BasicContainer>();
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                values.Add(value);
        }
        finally
        {
            var owned = iterator;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(container, ref owned);
        }
        return [.. values];
    }

    private static bool Near((int X, int Y) left, (int X, int Y) right) =>
        Math.Abs(left.X - right.X) <= 50_000 && Math.Abs(left.Y - right.Y) <= 50_000;

    private static object? InspectBindWire(IClient client, string path, string uniqueId)
    {
        var inspect = SchematicActions.Inspect(client, JsonSerializer.SerializeToElement(new
        {
            path,
            include_primitives = true,
            page_offset = 0,
            page_limit = 5000
        }, JsonOptions.Default));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(inspect, JsonOptions.Default));
        var primitives = document.RootElement.TryGetProperty("primitives", out var list) ? list : default;
        foreach (var primitive in primitives.EnumerateArrayOrEmpty())
        {
            if (!string.Equals(UniqueId(primitive), uniqueId, StringComparison.OrdinalIgnoreCase))
                continue;
            return JsonSerializer.Deserialize<object>(primitive.GetRawText());
        }
        return null;
    }

    private readonly record struct HierarchyBoundary(string UniqueId, string Edge, int X, int Y, int OutwardX, int OutwardY);

    private static HierarchyBoundary[] FindHierarchyBoundaries(IClient client, string path, string net)
    {
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path);
        if (document is null)
            return [];
        var server = SCH.GlobalVars.SchServer;
        if (server is null)
            return [];
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path);
        if (schematic is null)
            return [];
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic);
        if (iterator is null)
            return [];
        var values = new List<HierarchyBoundary>();
        var grid = PinTerminalActions.PinTerminalGridInternal;
        var labelClearance = 3 * grid;
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                var objectId = item.Internal_GetState_ObjectId();
                if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("ePort"))
                {
                    var port = (SCH.ISch_Port)item;
                    if (!port.GetState_Name().Equals(net, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var at = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)port);
                    var right = at.X + port.GetState_Width();
                    if (at.X < 5 * grid)
                        values.Add(new HierarchyBoundary(port.GetState_UniqueId(), "left", at.X, at.Y, at.X + 5 * grid, at.Y + labelClearance));
                    else
                        values.Add(new HierarchyBoundary(port.GetState_UniqueId(), "left", at.X, at.Y, at.X - labelClearance, at.Y));
                    values.Add(new HierarchyBoundary(port.GetState_UniqueId(), "right", right, at.Y, right + labelClearance, at.Y));
                    continue;
                }
                if (AltiumEnum.NameOf((SCH.TObjectId)objectId) is not "eSheetSymbol" and not "eReuseSheetSymbol")
                    continue;
                var symbol = (SCH.ISch_SheetSymbol)item;
                var location = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)symbol);
                var width = ((SCH.ISch_RectangularGroup)symbol).GetState_XSize();
                foreach (var child in SheetChildren(symbol))
                {
                    if (child.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSheetEntry"))
                        continue;
                    var entry = (SCH.ISch_SheetEntry)child;
                    if (!entry.GetState_Name().Equals(net, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var side = (int)SCH.ISch_SheetEntryHelper.GetState_Side(entry);
                    var x = side == 1 ? location.X + width : location.X;
                    var y = location.Y - entry.GetState_DistanceFromTop();
                    values.Add(new HierarchyBoundary(entry.GetState_UniqueId(), side == 1 ? "right" : "left", x, y, x + (side == 1 ? labelClearance : -labelClearance), y));
                }
            }
        }
        finally
        {
            var owned = iterator;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned);
        }
        return [.. values];
    }

    private static HierarchyBoundary[][] FindHierarchyBoundarySets(IClient client, string path, string net)
    {
        var groups = FindHierarchyBoundaries(client, path, net)
            .GroupBy(value => value.UniqueId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.ToArray())
            .ToArray();
        if (groups.Length == 0)
            return [];
        var sets = new List<HierarchyBoundary[]> { Array.Empty<HierarchyBoundary>() };
        foreach (var group in groups)
            sets = sets.SelectMany(prefix => group.Select(value => prefix.Append(value).ToArray())).ToList();
        return [.. sets];
    }

    private static void AppendBoundaryLabel(List<JsonElement> expanded, JsonElement bind, HierarchyBoundary boundary, string net)
    {
        var id = $"DERIV-{boundary.UniqueId}-local-{boundary.Edge}";
        var vertices = boundary.OutwardY == boundary.Y
            ? new[]
            {
                new[] { NativeUnits.CoordToNanometers(boundary.X), NativeUnits.CoordToNanometers(boundary.Y) },
                new[] { NativeUnits.CoordToNanometers(boundary.OutwardX), NativeUnits.CoordToNanometers(boundary.OutwardY) }
            }
            : new[]
            {
                new[] { NativeUnits.CoordToNanometers(boundary.X), NativeUnits.CoordToNanometers(boundary.Y) },
                new[] { NativeUnits.CoordToNanometers(boundary.X), NativeUnits.CoordToNanometers(boundary.OutwardY) },
                new[] { NativeUnits.CoordToNanometers(boundary.OutwardX), NativeUnits.CoordToNanometers(boundary.OutwardY) }
            };
        expanded.Add(JsonSerializer.SerializeToElement(new
        {
            stable_id = id + "-wire",
            kind = "wire",
            sheet = Required(bind, "sheet"),
            name = net,
            net,
            vertices_nm = vertices,
            derived = true
        }, JsonOptions.Default));
        expanded.Add(JsonSerializer.SerializeToElement(new
        {
            stable_id = id + "-label",
            kind = "net-label",
            sheet = Required(bind, "sheet"),
            name = net,
            net,
            at_nm = new[] { NativeUnits.CoordToNanometers(boundary.OutwardX), NativeUnits.CoordToNanometers(boundary.OutwardY) },
            derived = true
        }, JsonOptions.Default));
    }

    private readonly record struct RoutePoint(int X, int Y);

    private static void AppendStub(IClient client, string path, List<JsonElement> expanded, JsonElement bind, PinTerminalActions.Terminal terminal, List<object> terminals, bool proposal, (int X, int Y)? anchor = null, string? labelName = null, int escapeDx = 1, int escapeDy = 0)
    {
        var stableId = Required(bind, "stable_id");
        var x = NativeUnits.CoordToNanometers(terminal.X);
        var y = NativeUnits.CoordToNanometers(terminal.Y);
        // Escape by exactly one schematic wire-grid cell.  Two cells made
        // outward-facing stubs on adjacent symbols meet midway and silently
        // short otherwise unrelated nets before the corridor jog.
        var stub = NativeUnits.WireGridNanometers;
        var net = Required(bind, "name");
        var ax = anchor is { } dest ? NativeUnits.CoordToNanometers(dest.X) : x + escapeDx * stub;
        var ay = anchor is { } destY ? NativeUnits.CoordToNanometers(destY.Y) : y + escapeDy * stub;
        var jog = stub;
        long[][] vertices;
        if (anchor is null)
            vertices = [[x, y], [x + escapeDx * jog, y + escapeDy * jog]];
        else
        {
            vertices = RouteAvoidingElectricalObjects(client, path, terminal.X, terminal.Y, anchor.Value.X, anchor.Value.Y, escapeDx, escapeDy)
                .Select(point => new[] { NativeUnits.CoordToNanometers(point.X), NativeUnits.CoordToNanometers(point.Y) })
                .ToArray();
        }
        expanded.Add(JsonSerializer.SerializeToElement(new
        {
            stable_id = stableId + "-wire",
            kind = "wire",
            sheet = Required(bind, "sheet"),
            name = net,
            net,
            vertices_nm = vertices,
            derived = true
        }, JsonOptions.Default));
        var label = labelName ?? (anchor is null ? net : null);
        if (label is not null)
        {
            expanded.Add(JsonSerializer.SerializeToElement(new
            {
                stable_id = stableId + "-label",
                kind = "net-label",
                sheet = Required(bind, "sheet"),
                name = label,
                net = label,
                at_nm = new[] { ax, ay },
                derived = true
            }, JsonOptions.Default));
        }
        // Do not materialize explicit junction objects at pin terminals or
        // ordinary wire endpoints. Altium owns those connection markers and
        // adds a junction automatically only for a real T/Y branch. Explicit
        // dots at component pins are redundant and can create accidental joins.
        terminals.Add(new
        {
            path = Required(bind, "sheet"),
            designator = Required(bind, "designator"),
            pin = JsonFields.String(bind, "pin") ?? Required(bind, "name"),
            net,
            getter = terminal.Getter,
            proposal,
            x_internal = terminal.X,
            y_internal = terminal.Y,
            x_nm = x,
            y_nm = y,
            on_pin_terminal_grid = PinTerminalActions.OnGrid(terminal.X, terminal.Y)
        });
    }

    private static RoutePoint[] RouteAvoidingElectricalObjects(IClient client, string path, int startX, int startY, int goalX, int goalY, int escapeDx, int escapeDy)
    {
        var grid = PinTerminalActions.PinTerminalGridInternal;
        if (grid <= 0)
            throw new ApiException(500, "WIRE_GRID_UNAVAILABLE", "The native pin-terminal grid is unavailable.");
        var start = new RoutePoint(startX, startY);
        var goal = new RoutePoint(goalX, goalY);
        var first = new RoutePoint(start.X + escapeDx * grid, start.Y + escapeDy * grid);
        var blocked = ElectricalObstacles(client, path, grid, start);
        blocked.Remove(start);
        blocked.Remove(first);
        blocked.Remove(goal);
        var minX = Math.Min(start.X, goal.X) - 12 * grid;
        var maxX = Math.Max(start.X, goal.X) + 12 * grid;
        var minY = Math.Min(start.Y, goal.Y) - 12 * grid;
        var maxY = Math.Max(start.Y, goal.Y) + 12 * grid;
        foreach (var point in blocked)
        {
            minX = Math.Min(minX, point.X - 4 * grid);
            maxX = Math.Max(maxX, point.X + 4 * grid);
            minY = Math.Min(minY, point.Y - 4 * grid);
            maxY = Math.Max(maxY, point.Y + 4 * grid);
        }
        var queue = new PriorityQueue<RoutePoint, long>();
        var cameFrom = new Dictionary<RoutePoint, RoutePoint>();
        var cost = new Dictionary<RoutePoint, int> { [first] = 0 };
        long tie = 0;
        queue.Enqueue(first, Manhattan(first, goal) * 1_000_000L + tie++);
        var directions = new[] { new RoutePoint(grid, 0), new RoutePoint(-grid, 0), new RoutePoint(0, grid), new RoutePoint(0, -grid) };
        var found = false;
        while (queue.Count > 0 && cost.Count < 250_000)
        {
            var current = queue.Dequeue();
            if (current == goal)
            {
                found = true;
                break;
            }
            foreach (var direction in directions
                .OrderBy(value => Manhattan(new RoutePoint(current.X + value.X, current.Y + value.Y), goal))
                .ThenBy(value => value.X).ThenBy(value => value.Y))
            {
                var next = new RoutePoint(current.X + direction.X, current.Y + direction.Y);
                if (next.X < minX || next.X > maxX || next.Y < minY || next.Y > maxY || blocked.Contains(next))
                    continue;
                var nextCost = cost[current] + 1;
                if (cost.TryGetValue(next, out var oldCost) && oldCost <= nextCost)
                    continue;
                cost[next] = nextCost;
                cameFrom[next] = current;
                queue.Enqueue(next, (nextCost + Manhattan(next, goal)) * 1_000_000L + tie++);
            }
        }
        if (!found)
        {
            throw new ApiException(422, "SCHEMATIC_ROUTE_UNAVAILABLE", "No grid-safe route reaches the requested native net anchor without creating an implicit join.",
                new
                {
                    path,
                    start,
                    first,
                    goal,
                    blocked_count = blocked.Count,
                    visited_count = cost.Count,
                    bounds = new
                    {
                        minX,
                        maxX,
                        minY,
                        maxY
                    },
                    first_neighbors = directions.Select(value => new RoutePoint(first.X + value.X, first.Y + value.Y)).Select(value => new { value.X, value.Y, blocked = blocked.Contains(value) }).ToArray(),
                    goal_neighbors = directions.Select(value => new RoutePoint(goal.X + value.X, goal.Y + value.Y)).Select(value => new { value.X, value.Y, blocked = blocked.Contains(value) }).ToArray()
                });
        }
        var reversed = new List<RoutePoint> { goal };
        for (var current = goal; current != first;)
        {
            current = cameFrom[current];
            reversed.Add(current);
        }
        reversed.Reverse();
        reversed.Insert(0, start);
        return CompactRoute(reversed);
    }

    private static HashSet<RoutePoint> ElectricalObstacles(IClient client, string path, int grid, RoutePoint currentStart)
    {
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path)
            ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path)
            ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var blocked = new HashSet<RoutePoint>();
        foreach (var item in SheetChildren(schematic))
        {
            if (item.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eWire"))
            {
                var polygon = (SCH.ISch_Polygon)item;
                for (var index = 1; index < polygon.GetState_VerticesCount(); index++)
                {
                    var segmentStart = SCH.ISch_PolygonHelper.GetState_Vertex(polygon, index);
                    var segmentEnd = SCH.ISch_PolygonHelper.GetState_Vertex(polygon, index + 1);
                    AddSegment(blocked, new RoutePoint(segmentStart.X, segmentStart.Y), new RoutePoint(segmentEnd.X, segmentEnd.Y), grid);
                }
            }
            if (item.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                continue;
            var component = (SCH.ISch_Component)item;
            foreach (var child in SheetChildren(component))
            {
                if (child.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
                    continue;
                var pin = (SCH.ISch_Pin)child;
                var location = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)pin);
                var body = new RoutePoint(location.X, location.Y);
                var free = PinTerminalActions.Proposals(pin, component).FirstOrDefault(value => value.Name == "proposal:free-end");
                if (free.Name is not null)
                {
                    AddSegment(blocked, body, new RoutePoint(free.X, free.Y), grid);
                    var direction = (int)pin.Internal_GetState_Orientation() switch
                    {
                        1 => new RoutePoint(0, grid),
                        2 => new RoutePoint(-grid, 0),
                        3 => new RoutePoint(0, -grid),
                        _ => new RoutePoint(grid, 0)
                    };
                    // Reserve each pin's first legal wiring cell.  Without
                    // this, a neighbouring pin's derived route can occupy the
                    // cell and short the two pins as soon as the neighbour is
                    // subsequently materialized.
                    if (free.X != currentStart.X || free.Y != currentStart.Y)
                    {
                        for (var step = 1; step <= 4; step++)
                            blocked.Add(new RoutePoint(free.X + direction.X * step, free.Y + direction.Y * step));
                    }
                }
            }
        }
        _ = document;
        return blocked;
    }

    private static void AddSegment(HashSet<RoutePoint> points, RoutePoint left, RoutePoint right, int grid)
    {
        var dx = right.X - left.X;
        var dy = right.Y - left.Y;
        var steps = Math.Max(Math.Abs(dx), Math.Abs(dy)) / grid;
        if (steps == 0)
        {
            points.Add(left);
            return;
        }
        for (var index = 0; index <= steps; index++)
            points.Add(new RoutePoint(left.X + dx * index / steps, left.Y + dy * index / steps));
    }

    private static int Manhattan(RoutePoint left, RoutePoint right) =>
        checked((int)(((long)Math.Abs(left.X - right.X) + Math.Abs(left.Y - right.Y)) / PinTerminalActions.PinTerminalGridInternal));

    private static RoutePoint[] CompactRoute(IReadOnlyList<RoutePoint> points)
    {
        var compact = new List<RoutePoint>();
        foreach (var point in points)
        {
            if (compact.Count > 0 && compact[^1] == point)
                continue;
            if (compact.Count >= 2)
            {
                var a = compact[^2];
                var b = compact[^1];
                if ((a.X == b.X && b.X == point.X) || (a.Y == b.Y && b.Y == point.Y))
                {
                    compact[^1] = point;
                    continue;
                }
            }
            compact.Add(point);
        }
        return [.. compact];
    }

    private static void ValidateHierarchyBoundaries(JsonElement desired)
    {
        if (!desired.TryGetProperty("nets", out var nets) || nets.ValueKind != JsonValueKind.Array)
            return;
        foreach (var net in nets.EnumerateArray())
        {
            if (!net.TryGetProperty("members", out var members) || members.ValueKind != JsonValueKind.Array)
                continue;
            var boundaryKinds = new HashSet<string>(StringComparer.Ordinal);
            var boundarySheets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var member in members.EnumerateArray())
            {
                var kind = JsonFields.String(member, "kind") ?? "";
                if (kind is not "port" and not "sheet-entry")
                    continue;
                boundaryKinds.Add(kind);
                boundarySheets.Add(JsonFields.String(member, "sheet") ?? "");
            }
            if (boundaryKinds.Count == 0)
                continue;
            if (boundaryKinds.SetEquals(["port", "sheet-entry"]) && boundarySheets.Count >= 2)
                continue;
            throw new ApiException(422, "LOCAL_PORT_FORBIDDEN",
                "Ports and sheet entries are hierarchy boundaries only; use net labels for same-sheet named connectivity.",
                new
                {
                    net = JsonFields.String(net, "name"),
                    boundary_kinds = boundaryKinds.Order().ToArray(),
                    boundary_sheets = boundarySheets.Order().ToArray()
                });
        }
    }

    private static bool PinJoined(string projectPath, string designator, string pinNumber, string net, bool failOnAmbiguity = true)
    {
        var named = NamedCompiledNets(projectPath, net);
        if (named.Count > 1)
        {
            if (failOnAmbiguity)
                throw new ApiException(422, "PIN_BIND_NET_AMBIGUOUS", "The named net compiled as disjoint namesake islands.", new
                {
                    net,
                    net_count = named.Count,
                    nets = named.Select(NetRow).ToArray()
                });
            return false;
        }
        if (named.Count == 0)
            return false;
        return PinOnNet(named[0], designator, pinNumber);
    }

    private static List<JsonElement> NamedCompiledNets(string projectPath, string net)
    {
        var inspect = ConnectivityActions.InspectSchematic(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath,
            compile = false
        }, JsonOptions.Default));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(inspect, JsonOptions.Default));
        var rows = new List<JsonElement>();
        foreach (var row in document.RootElement.GetProperty("nets").EnumerateArray())
        {
            var name = FlatNet(JsonFields.String(row, "full_name") ?? JsonFields.String(row, "name") ?? "");
            if (SameNetName(name, net))
                rows.Add(row.Clone());
        }
        return rows;
    }

    private static object[] MissingHierarchyMembers(IClient client, string projectPath, JsonElement members)
    {
        var root = Path.GetDirectoryName(projectPath);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return [new { reason = "project root is unavailable" }];
        var missing = new List<object>();
        foreach (var member in members.EnumerateArrayOrEmpty())
        {
            var kind = JsonFields.String(member, "kind") ?? "";
            if (kind is not ("port" or "sheet-entry"))
                continue;
            var sheet = JsonFields.String(member, "sheet") ?? "";
            var name = JsonFields.String(member, "name") ?? "";
            var path = Path.Combine(root, sheet.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) ? sheet : sheet + ".SchDoc");
            if (!File.Exists(path))
            {
                missing.Add(new
                {
                    kind,
                    sheet,
                    name,
                    reason = "sheet is missing"
                });
                continue;
            }
            var found = false;
            if (kind == "port")
            {
                var inspect = SchematicActions.Inspect(client, JsonSerializer.SerializeToElement(new
                {
                    path,
                    include_primitives = true,
                    page_offset = 0,
                    page_limit = 5000
                }, JsonOptions.Default));
                using var document = JsonDocument.Parse(JsonSerializer.Serialize(inspect, JsonOptions.Default));
                var primitives = document.RootElement.TryGetProperty("primitives", out var list) ? list : default;
                foreach (var primitive in primitives.EnumerateArrayOrEmpty())
                {
                    if (!primitive.TryGetProperty("specific", out var specific))
                        continue;
                    if ((JsonFields.String(specific, "kind") ?? "") == "port" &&
                        SameNetName(JsonFields.String(specific, "name") ?? "", name))
                    {
                        found = true;
                        break;
                    }
                }
            }
            else
            {
                var symbolName = JsonFields.String(member, "symbol") ?? "";
                var inspect = ReusableBlockActions.Inspect(client, JsonSerializer.SerializeToElement(new
                {
                    path
                }, JsonOptions.Default));
                using var document = JsonDocument.Parse(JsonSerializer.Serialize(inspect, JsonOptions.Default));
                foreach (var symbol in document.RootElement.TryGetProperty("symbols", out var symbols) ? symbols.EnumerateArray() : [])
                {
                    if (symbolName.Length > 0 && !string.Equals(JsonFields.String(symbol, "name"), symbolName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if ((symbol.TryGetProperty("entries", out var entries) ? entries : default).EnumerateArrayOrEmpty()
                        .Any(entry => SameNetName(JsonFields.String(entry, "name") ?? "", name)))
                    {
                        found = true;
                        break;
                    }
                }
            }
            if (!found)
                missing.Add(new
                {
                    kind,
                    sheet,
                    name,
                    symbol = JsonFields.String(member, "symbol"),
                    reason = "expected hierarchical resource is absent"
                });
        }
        return [.. missing];
    }

    private static bool SameNetName(string left, string right)
    {
        return left.Equals(right, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PinOnNet(JsonElement row, string designator, string pinNumber)
    {
        foreach (var pin in row.GetProperty("pins").EnumerateArray())
        {
            var actual = LastDesignator(JsonFields.String(pin, "logical_designator") ?? JsonFields.String(pin, "designator") ?? "");
            var number = JsonFields.String(pin, "pin") ?? JsonFields.String(pin, "pin_name") ?? "";
            if (actual.Equals(designator, StringComparison.OrdinalIgnoreCase) && number.Equals(pinNumber, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static object NetRow(JsonElement row) => new
    {
        name = JsonFields.String(row, "name"),
        full_name = JsonFields.String(row, "full_name"),
        port_count = JsonFields.Int(row, "port_count", 0),
        sheet_entry_count = JsonFields.Int(row, "sheet_entry_count", 0),
        pin_count = JsonFields.Int(row, "pin_count", 0)
    };

    private static object NetSnapshot(string projectPath, string designator, string pinNumber, string net)
    {
        var inspect = ConnectivityActions.InspectSchematic(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath,
            compile = false
        }, JsonOptions.Default));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(inspect, JsonOptions.Default));
        var rows = new List<object>();
        foreach (var row in document.RootElement.GetProperty("nets").EnumerateArray())
        {
            var name = FlatNet(JsonFields.String(row, "full_name") ?? JsonFields.String(row, "name") ?? "");
            var pins = row.GetProperty("pins").EnumerateArray().Select(pin => new
            {
                designator = LastDesignator(JsonFields.String(pin, "logical_designator") ?? JsonFields.String(pin, "designator") ?? ""),
                pin = JsonFields.String(pin, "pin") ?? JsonFields.String(pin, "pin_name") ?? ""
            }).ToArray();
            var hasPin = pins.Any(pin => pin.designator.Equals(designator, StringComparison.OrdinalIgnoreCase) && pin.pin.Equals(pinNumber, StringComparison.OrdinalIgnoreCase));
            var named = SameNetName(name, net);
            if (!hasPin && !named)
                continue;
            rows.Add(new
            {
                name,
                full_name = JsonFields.String(row, "full_name"),
                port_count = JsonFields.Int(row, "port_count", 0),
                sheet_entry_count = JsonFields.Int(row, "sheet_entry_count", 0),
                pin_count = JsonFields.Int(row, "pin_count", 0),
                pins
            });
        }
        return rows;
    }

    private static void RefreshBackup(Dictionary<string, (string Backup, string Hash)> live, string path)
    {
        var backup = live[path].Backup + ".live";
        { File.Copy(path, backup, true); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        live[path] = (backup, HashFile(path));
    }

    private static void VerifyPinMembership(IClient client, string projectPath, JsonElement desired)
    {
        if (!desired.TryGetProperty("nets", out var nets) || nets.ValueKind != JsonValueKind.Array)
            return;
        var inspect = ConnectivityActions.InspectSchematic(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath,
            compile = false
        }, JsonOptions.Default));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(inspect, JsonOptions.Default));
        var joined = new Dictionary<(string Designator, string Pin), string>();
        foreach (var net in document.RootElement.GetProperty("nets").EnumerateArray())
        {
            var name = FlatNet(JsonFields.String(net, "full_name") ?? JsonFields.String(net, "name") ?? "");
            foreach (var pin in net.GetProperty("pins").EnumerateArray())
            {
                var designator = LastDesignator(JsonFields.String(pin, "logical_designator") ?? JsonFields.String(pin, "designator") ?? "");
                var number = JsonFields.String(pin, "pin") ?? JsonFields.String(pin, "pin_name") ?? "";
                if (designator.Length == 0 || number.Length == 0)
                    continue;
                joined[(designator, number)] = name;
            }
        }
        var missed = new List<object>();
        foreach (var net in nets.EnumerateArray())
        {
            var want = JsonFields.String(net, "name") ?? "";
            var members = net.TryGetProperty("members", out var memberList) ? memberList : default;
            var wantsHierarchy = members.EnumerateArrayOrEmpty().Any(value =>
                (JsonFields.String(value, "kind") ?? "") is "port" or "sheet-entry");
            var pinMembers = members.EnumerateArrayOrEmpty()
                .Where(value => (JsonFields.String(value, "kind") ?? "") == "pin")
                .Select(value => (
                    Designator: JsonFields.String(value, "designator") ?? "",
                    Pin: JsonFields.String(value, "name") ?? JsonFields.String(value, "pin") ?? ""
                ))
                .Where(value => value.Designator.Length > 0 && value.Pin.Length > 0)
                .ToArray();
            if (pinMembers.Length == 0 && !wantsHierarchy)
                continue;
            var named = NamedCompiledNets(projectPath, want);
            if (named.Count > 1)
                throw new ApiException(422, "PIN_BIND_NET_AMBIGUOUS", "The named net compiled as disjoint namesake islands.", new
                {
                    net = want,
                    net_count = named.Count,
                    nets = named.Select(NetRow).ToArray()
                });
            if (named.Count == 0)
            {
                foreach (var pin in pinMembers)
                    missed.Add(new
                    {
                        designator = pin.Designator,
                        pin = pin.Pin,
                        wanted = want,
                        actual = joined.GetValueOrDefault((pin.Designator, pin.Pin))
                    });
                continue;
            }
            var row = named[0];
            foreach (var pin in pinMembers)
            {
                if (!PinOnNet(row, pin.Designator, pin.Pin))
                    missed.Add(new
                    {
                        designator = pin.Designator,
                        pin = pin.Pin,
                        wanted = want,
                        actual = joined.GetValueOrDefault((pin.Designator, pin.Pin))
                    });
            }
            if (wantsHierarchy)
            {
                var missingHierarchy = MissingHierarchyMembers(client, projectPath, members);
                if (missingHierarchy.Length > 0)
                    missed.Add(new
                    {
                        net = want,
                        reason = "hierarchical span is missing expected ports or sheet entries",
                        missing = missingHierarchy
                    });
            }
        }
        if (missed.Count > 0)
            throw new ApiException(422, "PIN_BIND_NOT_JOINED", "A pin did not join its compiled net.", new
            {
                missed
            });
    }

    private static Dictionary<string, (string Backup, string Hash)> SnapshotSheets(string projectRoot, List<string> sheets)
    {
        var backupRoot = Path.Combine(projectRoot, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
        var backups = new Dictionary<string, (string Backup, string Hash)>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in sheets)
        {
            var path = Path.Combine(projectRoot, sheet + ".SchDoc");
            if (!File.Exists(path))
                throw new ApiException(404, "SHEET_NOT_FOUND", path);
            var backup = Path.Combine(backupRoot, Path.GetFileName(path) + ".logical-" + stamp + ".bak");
            { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
            backups[path] = (backup, HashFile(path));
        }
        return backups;
    }

    private static void RestoreSheets(IClient client, Dictionary<string, (string Backup, string Hash)> backups)
    {
        foreach (var (path, pair) in backups)
        {
            ClosePath(client, path);
            File.Copy(pair.Backup, path, true);
            if (!HashFile(path).Equals(pair.Hash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("restored hash mismatch: " + path);
        }
    }

    private static void ClosePath(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var open = IClientHelper.GetDocumentByPath(client, path);
            if (open is null)
                return;
            ForegroundLease.CloseDocument(client, open);
            System.Threading.Thread.Sleep(50);
        }
        if (IClientHelper.GetDocumentByPath(client, path) is not null)
            throw new ApiException(422, "SCHDOC_CLOSE_FAILED", path);
    }

    private static string FlatNet(string value)
    {
        if (value.Contains('.') && !value.StartsWith('.'))
        {
            var tail = value.Split('.')[^1];
            if (tail.Length > 0 && tail.Replace("_", "").All(char.IsLetterOrDigit))
                return tail;
        }
        return value;
    }

    private static string LastDesignator(string value)
    {
        var text = value.Replace('\\', '/');
        var slash = text.LastIndexOf('/');
        if (slash >= 0)
            text = text[(slash + 1)..];
        var dot = text.LastIndexOf('.');
        return dot >= 0 ? text[(dot + 1)..] : text;
    }

    private static HashSet<string> ExistingUniqueIds(IClient client, string path)
    {
        var inspect = SchematicActions.Inspect(client, JsonSerializer.SerializeToElement(new
        {
            path,
            include_primitives = true,
            page_offset = 0,
            page_limit = 5000
        }, JsonOptions.Default));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(inspect, JsonOptions.Default));
        var root = document.RootElement;
        var primitives = root.TryGetProperty("primitives", out var list) ? list : root.GetProperty("result").GetProperty("primitives");
        return primitives.EnumerateArray().Select(UniqueId).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string? UniqueId(JsonElement value)
    {
        if (!value.TryGetProperty("unique_id", out var id) || id.ValueKind != JsonValueKind.String)
            return null;
        return id.GetString();
    }

    private static object EntryFromInspect(JsonElement entry, JsonElement replacement)
    {
        var name = replacement.ValueKind == JsonValueKind.Object ? Required(replacement, "name") : Required(entry, "name");
        var stableId = replacement.ValueKind == JsonValueKind.Object ? Required(replacement, "stable_id") : Required(entry, "stable_id");
        var x = replacement.ValueKind == JsonValueKind.Object ? replacement.GetProperty("at_nm")[0].GetInt64() : entry.GetProperty("x_nm").GetInt64();
        var y = replacement.ValueKind == JsonValueKind.Object ? replacement.GetProperty("at_nm")[1].GetInt64() : entry.GetProperty("y_nm").GetInt64();
        var side = entry.TryGetProperty("side", out var sideValue) && sideValue.ValueKind == JsonValueKind.Number && sideValue.GetInt32() == 1 ? "right" : "left";
        var io = entry.TryGetProperty("io_type", out var ioValue) && ioValue.ValueKind == JsonValueKind.Number ? ioValue.GetInt32() : 1;
        return new
        {
            stable_id = stableId,
            name,
            side,
            io_type = io,
            at_nm = new[] { x, y }
        };
    }

    private static int[] ToInternal(JsonElement point) =>
        [NativeUnits.SnapNanometersToCoord(point[0].GetInt64()), NativeUnits.SnapNanometersToCoord(point[1].GetInt64())];

    private static JsonElement Desired(JsonElement parameters)
    {
        if (parameters.TryGetProperty("desired", out var desired) && desired.ValueKind == JsonValueKind.Object)
            return desired;
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "desired_path"));
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.Clone();
    }

    private static JsonElement Placement(JsonElement parameters)
    {
        if (parameters.TryGetProperty("placement", out var placement) && placement.ValueKind == JsonValueKind.Object)
            return placement;
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "placement_path"));
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement.Clone();
        if (root.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "PLACEMENT_REQUIRED", "Apply requires the host placement recipe.");
        return root;
    }

    private static string Required(JsonElement parameters, string name)
    {
        var value = JsonFields.String(parameters, name);
        if (string.IsNullOrWhiteSpace(value))
            throw new ApiException(400, "FIELD_REQUIRED", name);
        return value;
    }

    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
}
