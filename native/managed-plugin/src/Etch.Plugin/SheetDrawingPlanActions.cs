using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>
/// Hash-bound org.etch.sheet-drawing-plan provider. Geometry is literal;
/// Altium's compiler is the sole connectivity authority.
/// </summary>
internal static class SheetDrawingPlanActions
{
    private const string StateSchema = "org.etch.sheet-drawing-state";
    private const string NativePlanSchema = "org.etch.sheet-drawing-native-plan";
    private const string ReceiptSchema = "org.etch.sheet-drawing-apply-receipt";
    private const string Version = "1.0.0";
    private static readonly string ApplyPolicyHash = ProviderDocuments.QualifiedHash(new JsonObject { ["schema"] = "org.etch.sheet-drawing-apply-policy", ["version"] = Version, ["candidate"] = "auto-apply", ["production"] = "sealed single-use approval of the exact native plan (plan.approve)", ["rollback"] = "byte-exact target, project and state" });
    private static readonly string ApplyProviderFingerprint = ProviderDocuments.QualifiedHash(new JsonObject { ["provider"] = "org.etch.sheet-drawing", ["version"] = Version, ["native_plan_schema"] = NativePlanSchema, ["ui_automation"] = false });

    internal static object Validate(JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.sheet_plan.validate params", "plan_path", "library_hashes_path", "library_key", "schlib_bundle_path", "artifact_path");
        var request = Request.Load(parameters, requireTarget: false);
        var timer = Stopwatch.StartNew();
        var validation = ValidatePlan(request);
        timer.Stop();
        return new
        {
            status = validation["status"]!.GetValue<string>(),
            plan_path = request.PlanPath,
            plan_hash = validation["plan_hash"]!.GetValue<string>(),
            validation,
            timings_ms = new
            {
                validate = timer.ElapsedMilliseconds
            },
            altium_object_model_access = false,
            authority = "shared .NET sheet-plan validator; native compiler remains connectivity authority"
        };
    }

    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.sheet_plan.plan params", "plan_path", "target_path", "project_path", "library_path", "template_path", "library_hashes_path", "library_key", "schlib_bundle_path", "state_path", "plan_artifact_path", "artifact_path", "emit_change_set");
        var emitChangeSet = JsonFields.Bool(parameters, "emit_change_set", false);
        var request = Request.Load(parameters, requireTarget: true);
        var timer = Stopwatch.StartNew();
        var nativePlan = BuildPlan(request);
        timer.Stop();
        if (request.PlanArtifactPath is not null)
            ProviderDocuments.Write(request.PlanArtifactPath, nativePlan);
        // SCHIR (D1): the plan as a producer for design.state.apply. Read-only; the change set binds the target's
        // current hash, so it only exists for an existing sheet without blockers (first apply/scaffold, compile and
        // netlist verification stay on schematic.sheet_plan.apply).
        JsonObject? producer = null;
        if (emitChangeSet)
            producer = nativePlan["blockers"]!.AsArray().Count > 0
                ? new JsonObject { ["change_set"] = null, ["gaps"] = new JsonArray("plan has blockers") }
                : ChangeSetProducer("schematic.sheet_plan.plan", nativePlan["content_hash"]!.GetValue<string>(),
                    [("sheet", request.TargetPath, NativeOperations(nativePlan["operations"]!.AsArray(), request.LibraryPath, PublishedLibrarySha256(request)))], []);
        // F24: advisory only (outside the plan hash, never a blocker): a new sheet in an existing project that no
        // sheet symbol references compiles as an extra top-level sheet.
        var parentWarning = SheetParentCheck.Warning(request.ProjectPath, request.TargetPath);
        // F30: advisory only (outside the plan hash): the SchLib identity was found by its bytes, not by its path.
        var relocatedWarning = SheetDrawingPlanCore.RelocatedLibraryWarning(request.LibraryPath, request.LibraryKey!, request.LibraryMatchedBy);
        return new
        {
            producer,
            warnings = new JsonArray(new[] { parentWarning, relocatedWarning }.Where(value => value is not null).ToArray<JsonNode?>()),
            status = nativePlan["blockers"]!.AsArray().Count == 0 ? "planned" : "blocked",
            plan = nativePlan,
            plan_hash = nativePlan["content_hash"]!.GetValue<string>(),
            operation_count = nativePlan["operations"]!.AsArray().Count,
            change_count = nativePlan["summary"]!["change_count"]!.GetValue<int>(),
            empty = nativePlan["summary"]!["empty"]!.GetValue<bool>(),
            timings_ms = new
            {
                validate_and_plan = timer.ElapsedMilliseconds
            },
            side_effect_free = true,
            altium_object_model_access = false,
            authority = "host-side stable-address semantic plan"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.sheet_plan.apply params", "plan_path", "target_path", "project_path", "library_path", "template_path", "library_hashes_path", "library_key", "schlib_bundle_path", "state_path", "plan_artifact_path", "expected_plan_hash", "operator_approval", "approval_path", "attribution_ledger_path", "receipt_path", "netlist_path", "capture_directory", "artifact_path");
        var request = Request.Load(parameters, requireTarget: true);
        if (request.Plan["version"] is JsonValue bookVersion && bookVersion.TryGetValue<string>(out var bookVersionText) && SheetDrawingPlanCore.IsBookVersion(bookVersionText))
            throw new ApiException(422, "SHEET_PLAN_V2_APPLY_NOT_PROMOTED", "0.2.0 book apply requires a project-wide transaction and native round-trip proof; no document was touched.");
        var expectedPlanHash = Required(parameters, "expected_plan_hash");
        var phaseTimes = new Dictionary<string, long>(StringComparer.Ordinal);
        var peakPrivate = Process.GetCurrentProcess().PrivateMemorySize64;
        long Measure(string phase, Action body)
        {
            var timer = Stopwatch.StartNew();
            body();
            timer.Stop();
            phaseTimes[phase] = timer.ElapsedMilliseconds;
            peakPrivate = Math.Max(peakPrivate, Process.GetCurrentProcess().PrivateMemorySize64);
            return timer.ElapsedMilliseconds;
        }

        JsonObject nativePlan = null!;
        Measure("validate", () => nativePlan = BuildPlan(request));
        var actualPlanHash = nativePlan["content_hash"]!.GetValue<string>();
        if (!FixedHash(expectedPlanHash, actualPlanHash))
            throw new ApiException(409, "PLAN_STALE", "Apply plan hash no longer matches.", new
            {
                expected = expectedPlanHash,
                actual = actualPlanHash
            });
        if (nativePlan["blockers"]!.AsArray().Count > 0)
            throw new ApiException(409, "PLAN_INVALID", "Sheet plan contains blockers.", nativePlan["blockers"]);
        var candidate = IsCandidate(request.TargetPath);
        // N3: an echoed plan hash is no approval. Production apply needs a sealed, single-use approval of this exact
        // native plan (schematic.sheet_plan.plan with plan_artifact_path, then etch release approve), checked before any write.
        if (parameters.TryGetProperty("operator_approval", out _))
            throw new ApiException(403, ApprovalAuthority.UnsealedCode, ApprovalAuthority.LegacyRouteMessage("schematic.sheet_plan.apply", "operator_approval"), new { plan_hash = actualPlanHash });
        ApprovalAttributionActions.Attribution? attribution = null;
        if (!candidate)
        {
            attribution = ApprovalAttributionActions.RequireSealedRoute(parameters, nativePlan, "schematic.sheet_plan.apply", "the plan hash");
            if (request.ReceiptPath is null)
                throw new ApiException(400, "FIELD_REQUIRED", "receipt_path (an approved production apply records its receipt)");
        }
        OutputFolders.Prepare(parameters, ServerConfig.Load(), "receipt_path", "artifact_path");

        var targetExisted = File.Exists(request.TargetPath);
        var stateExisted = File.Exists(request.StatePath);
        var projectExisted = File.Exists(request.ProjectPath);
        var targetBefore = targetExisted ? HashFile(request.TargetPath) : null;
        var projectBefore = projectExisted ? HashFile(request.ProjectPath) : null;
        var stateBefore = stateExisted ? HashFile(request.StatePath) : null;
        var backups = BackupInputs(request, targetExisted, projectExisted, stateExisted);
        var phase = "preflight";
        object? nativeApply = null;
        object? compile = null;
        object? diagnosticsCleanup = null;
        JsonObject compiledContract = null!;
        NetlistVerification verification = null!;
        SCH.ISch_Document schematicForVerification = null!;
        IReadOnlyList<RenderActions.SchDocCapture> captures = [];
        try
        {
            if (!targetExisted)
            {
                phase = "scaffold";
                Measure("scaffold", () => Scaffold(client, request));
            }
            phase = "native-apply";
            var operations = NativeOperations(nativePlan["operations"]!.AsArray(), request.LibraryPath, PublishedLibrarySha256(request));
            Measure("apply", () =>
            {
                if (operations.Count == 0)
                    return;
                nativeApply = SchematicActions.Apply(client, JsonSerializer.SerializeToElement(new
                {
                    path = request.TargetPath,
                    expected_sha256 = HashFile(request.TargetPath),
                    allow_delete = operations.Any(row => row["action"]!.GetValue<string>() == "delete"),
                    operations
                }, JsonOptions.Default));
            });

            // Preserve the typed source-document handle before compilation.
            // AD can temporarily remove the compiled SchDoc from the
            // SchServer path registry while rebuilding the flattened graph;
            // reacquiring it by path afterwards therefore loses the native
            // pin-terminal authority needed for no-ERC verification.
            schematicForVerification = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(
                SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable."),
                request.TargetPath) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", request.TargetPath);

            phase = "title-block";
            Measure("title_block", () => ApplyTitleBlock(request));
            phase = "compile";
            Measure("compile", () =>
            {
                var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
                {
                    project_path = request.ProjectPath
                }, JsonOptions.Default));
                project.DM_ClearViolations();
                if (!WorkspaceActions.CompileLeased(project, client))
                    throw new ApiException(422, "VERIFY_UNAVAILABLE", "Native project compilation failed.", new
                    {
                        violation_count = project.DM_ViolationCount()
                    });
                compile = CaptureCompileDiagnostics(project);
                // Compiler rows carry live cross-probe callbacks.  Persist their
                // complete bounded native snapshot above, then remove only the
                // panel rows before any render/show can activate one of them.
                // The compiled project graph and violations remain intact for
                // the authoritative connectivity verification below.
                ClearMessagePanel();
            });
            phase = "netlist";
            Measure("netlist_export", () =>
            {
                var raw = ConnectivityActions.InspectSchematic(JsonSerializer.SerializeToElement(new
                {
                    project_path = request.ProjectPath,
                    compile = false
                }, JsonOptions.Default));
                compiledContract = JsonNode.Parse(JsonSerializer.Serialize(raw, JsonOptions.Default))!.AsObject();
                verification = VerifyNetlist(request.Plan, compiledContract, schematicForVerification);
                if (!verification.Match)
                    throw new ApiException(422, "NETLIST_MISMATCH", "Compiled Altium connectivity differs from expected_netlist.", new
                    {
                        diff = verification.Diff,
                        native_pin_terminals = NetlistMismatchTerminals(schematicForVerification, verification.Diff),
                        authority = "compiled connectivity diff plus native sheet-space pin-terminal getters captured before rollback"
                    });
                if (request.NetlistPath is not null)
                    WriteNetlistCsv(request.NetlistPath, request.Plan, compiledContract);
            });
            phase = "capture";
            Measure("captures", () =>
            {
                if (request.CaptureDirectory is null)
                    return;
                captures = RenderActions.CaptureSchDocSheets(client, [(request.TargetPath, request.Plan["project"]!["page_key"]!.GetValue<string>(), HashFile(request.TargetPath))], request.CaptureDirectory);
            });
            phase = "state";
            var state = CreateState(request, actualPlanHash, nativePlan);
            ProviderDocuments.Write(request.StatePath, state);
            diagnosticsCleanup = new
            {
                native_diagnostics = ClearLiveDiagnostics(request.ProjectPath),
                project_lifecycle = CloseCompiledProject(request.ProjectPath)
            };
            var receipt = CreateReceipt(request, actualPlanHash, nativePlan, nativeApply, compile, diagnosticsCleanup, verification, captures, phaseTimes, peakPrivate, candidate, targetBefore);
            if (attribution is not null)
            {
                ApprovalAttributionActions.Attach(receipt, attribution);
                receipt.Remove("content_hash");
                receipt["content_hash"] = ProviderDocuments.QualifiedHash(receipt);
            }
            if (request.ReceiptPath is not null)
                ProviderDocuments.Write(request.ReceiptPath, receipt);
            if (attribution is not null)
                ApprovalAttributionActions.Commit(attribution, request.ReceiptPath!, receipt["content_hash"]!.GetValue<string>());
            Show(client, request.TargetPath);
            return new
            {
                status = "applied",
                candidate,
                target_path = request.TargetPath,
                project_path = request.ProjectPath,
                state_path = request.StatePath,
                plan_hash = actualPlanHash,
                input_sha256 = targetBefore,
                output_sha256 = HashFile(request.TargetPath),
                output_content_sha256 = SchDocContentHash.TrySha256(request.TargetPath),
                operation_count = nativePlan["operations"]!.AsArray().Count,
                changed_count = nativePlan["summary"]!["change_count"]!.GetValue<int>(),
                native_apply = nativeApply,
                compile,
                netlist = verification,
                captures,
                timings_ms = phaseTimes,
                peak_private_bytes = peakPrivate,
                receipt_path = request.ReceiptPath,
                authority = "literal plan geometry plus native Altium compile/netlist verification; one-sheet rollback scope"
            };
        }
        catch (Exception error)
        {
            Exception? rollback = null;
            JsonObject? rollbackDiagnostics = null;
            try
            {
                rollbackDiagnostics = RestoreInputs(client, request, backups, targetExisted, projectExisted, stateExisted, targetBefore, projectBefore, stateBefore);
            }
            catch (Exception failure) { rollback = failure; }
            if (request.ReceiptPath is not null)
            {
                var failed = new JsonObject
                {
                    ["schema"] = ReceiptSchema,
                    ["version"] = Version,
                    ["status"] = "failed",
                    ["candidate_only"] = candidate,
                    ["production_apply_performed"] = false,
                    ["target_path"] = request.TargetPath,
                    ["project_path"] = request.ProjectPath,
                    ["plan_hash"] = actualPlanHash,
                    ["phase"] = phase,
                    ["error_type"] = error.GetType().FullName,
                    ["error_code"] = (error as ApiException)?.Code,
                    ["error_message"] = error.Message,
                    ["rollback_status"] = rollback is null ? "passed" : "failed",
                    ["rollback_error"] = rollback?.Message,
                    ["rollback_diagnostics"] = rollbackDiagnostics,
                    ["failed_utc"] = DateTimeOffset.UtcNow.ToString("O")
                };
                failed["content_hash"] = ProviderDocuments.QualifiedHash(failed);
                try
                {
                    ProviderDocuments.Write(request.ReceiptPath + ".failed.json", failed);
                }
                catch { }
            }
            if (rollback is not null)
                throw new ApiException(500, "ROLLBACK_FAILED", "Sheet-plan apply and rollback both failed.", new
                {
                    phase,
                    error = error.Message,
                    rollback = rollback.Message,
                    backups
                });
            Show(client, request.TargetPath);
            if (error is ApiException api && (api.Code is "NETLIST_MISMATCH" or "VERIFY_UNAVAILABLE"))
                throw;
            throw new ApiException(422, "APPLY_FAULT", "Sheet-plan apply failed; candidate state was restored byte-exact.", new
            {
                phase,
                error = error.Message,
                code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details,
                backups
            });
        }
    }

    internal static object Pull(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.sheet_plan.pull params", "target_path", "state_path", "output_path", "artifact_path");
        JsonFields.Require(parameters, "target_path", "output_path");
        var target = Allowed(Required(parameters, "target_path"));
        var statePath = Allowed(JsonFields.String(parameters, "state_path") ?? target + ".etch-sheet-state.json");
        var output = Allowed(Required(parameters, "output_path"));
        OutputFolderCore.RefuseDesignFile(output, "output_path");             // the pulled plan never replaces a design file
        if (!File.Exists(target) || !File.Exists(statePath))
            throw new ApiException(404, "SHEET_STATE_NOT_FOUND", target);
        var state = ProviderDocuments.Read(statePath);
        if (state["schema"]?.GetValue<string>() != StateSchema)
            throw new ApiException(400, "SHEET_STATE_INVALID", statePath);
        var native = HashFile(target);
        if (state["native_sha256"]?.GetValue<string>() != native)
            throw new ApiException(409, "PLAN_STALE", "Native SchDoc changed outside the managed sheet-plan state.", new
            {
                expected = state["native_sha256"],
                actual = native
            });
        var inspect = SchematicActions.Inspect(client, JsonSerializer.SerializeToElement(new
        {
            path = target,
            include_primitives = true,
            page_offset = 0,
            page_limit = 5000
        }, JsonOptions.Default));
        var root = JsonNode.Parse(JsonSerializer.Serialize(inspect, JsonOptions.Default))!.AsObject();
        var primitiveRows = root["primitives"]!.AsArray().OfType<JsonObject>().ToArray();
        var ids = primitiveRows.Select(row => row["unique_id"]?.GetValue<string>()).Where(value => !string.IsNullOrWhiteSpace(value)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bytes = Convert.FromBase64String(state["source_plan_base64"]!.GetValue<string>());
        var sourcePlan = JsonNode.Parse(bytes)!.AsObject();
        static string PointKey(JsonObject point) => $"{point["x"]!.GetValue<long>()},{point["y"]!.GetValue<long>()}";
        var desiredNoErc = sourcePlan["objects"]!.AsArray().OfType<JsonObject>().Where(row => row["kind"]!.GetValue<string>() == "no_erc")
            .ToDictionary(row => SheetDrawingPlanCore.ObjectAddress(row), row => PointKey(row["at"]!.AsObject()), StringComparer.OrdinalIgnoreCase);
        var actualNoErc = primitiveRows.Where(row => row["specific"]?["kind"]?.GetValue<string>() == "no_erc" && row["location"] is JsonObject)
            .Select(row => { var point = row["location"]!.AsObject(); return $"{(point["x"] ?? point["X"])!.GetValue<int>()},{(point["y"] ?? point["Y"])!.GetValue<int>()}"; }).ToHashSet(StringComparer.Ordinal);
        var missing = state["managed_addresses"]!.AsArray().Select(row => row!.GetValue<string>())
            .Where(address => desiredNoErc.TryGetValue(address, out var point) ? !actualNoErc.Contains(point) : !ids.Contains(address))
            .OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var desiredNegative = sourcePlan["objects"]!.AsArray().OfType<JsonObject>().Where(row => row["kind"]!.GetValue<string>() == "differential_pair_directive")
            .Select(row => SheetDrawingPlanCore.ObjectAddress(row)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        missing = missing.Concat(state["managed_addresses"]!.AsArray().Select(row => row!.GetValue<string>())
                .Where(address => desiredNegative.Contains(address) && !ids.Contains(DifferentialPairNegativeId(address))).Select(DifferentialPairNegativeId))
            .OrderBy(value => value, StringComparer.Ordinal).ToArray();
        if (missing.Length > 0)
            throw new ApiException(422, "APPLY_FAULT", "Managed sheet objects are missing from native readback.", new
            {
                missing
            });
        // F15: hand back the source plan bound to this sheet (prior_sheet_state = sidecar sheet_state_hash), so
        // pull -> plan is a no-op plan; the stored source bytes stay the provenance (source_plan_sha256).
        var sheetStateHash = state["sheet_state_hash"]!.GetValue<string>();
        JsonObject pulled;
        try { pulled = SheetDrawingPlanCore.PulledPlan(sourcePlan, sheetStateHash); }
        catch (InvalidDataException error) { throw new ApiException(400, "SHEET_STATE_INVALID", error.Message); }
        ProviderDocuments.Write(output, pulled);
        return new
        {
            status = "pulled",
            target_path = target,
            output_path = output,
            native_sha256 = native,
            sheet_state_hash = sheetStateHash,
            prior_sheet_state = sheetStateHash,
            pulled_plan_sha256 = HashFile(output),
            source_plan_sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            meta_byte_exact = true,
            verified_managed_count = ids.Count,
            authority = "native stable-ID census plus byte-exact managed plan provenance sidecar"
        };
    }

    private static JsonObject BuildPlan(Request request)
    {
        if (SheetDrawingPlanCore.IsBookVersion(request.Plan["version"]?.GetValue<string>()))
            throw new ApiException(422, "SHEET_PLAN_V2_APPLY_NOT_PROMOTED", "0.2.0 validation is available, but project-level native plan/apply is not yet promoted; no document was touched.");
        var validation = ValidatePlan(request);
        if (validation["violation_count"]!.GetValue<int>() > 0)
            ThrowValidation(validation);
        JsonObject? priorPlan = null;
        var priorObjects = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var bindings = request.Plan["bindings"]!.AsObject();
        var priorHash = bindings["prior_sheet_state"]!.GetValue<string>();
        var blockers = new JsonArray();
        if (!File.Exists(request.LibraryPath))
            blockers.Add(new JsonObject { ["code"] = "LIBRARY_BLOCKER", ["message"] = "Bound SchLib file is missing." });
        else if (request.Publication is null)
            blockers.Add(new JsonObject { ["code"] = "PLAN_STALE", ["message"] = "A published library identity ledger is required for sheet-plan planning." });
        else if (SheetDrawingPlanCore.Publication(request.Publication, request.LibraryKey ?? request.LibraryPath) is JsonObject published)
        {
            var expectedNative = published["native_sha256"]?.GetValue<string>();
            var actualNative = HashFile(request.LibraryPath);
            if (!string.Equals(expectedNative, actualNative, StringComparison.Ordinal))
                blockers.Add(new JsonObject { ["code"] = "PLAN_STALE", ["message"] = "Bound SchLib native bytes do not match the published identity.", ["expected_native_sha256"] = expectedNative, ["actual_native_sha256"] = actualNative });
        }
        else
            blockers.Add(new JsonObject { ["code"] = "PLAN_STALE", ["message"] = "Bound SchLib has no published identity." });
        JsonObject? newSheet = null;
        if (priorHash == "new")
        {
            if (File.Exists(request.TargetPath) || File.Exists(request.StatePath))
                blockers.Add(new JsonObject { ["code"] = "PLAN_STALE", ["message"] = "prior_sheet_state=new but native/state already exists" });
            // F8: the new sheet's source is decided (and refused) here, so apply never finds out at scaffold time.
            var template = request.TemplatePath is null ? null : ProjectScaffoldActions.ResolveTemplate(request.TemplatePath);
            if (template is not null && !template.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
                blockers.Add(new JsonObject { ["code"] = "TEMPLATE_INVALID", ["message"] = "template_path must be a blank .SchDoc (an AD26 .SchDot is not copied); omit template_path for Altium's native new sheet.", ["template_path"] = template });
            else if (template is not null && !File.Exists(template))
                blockers.Add(new JsonObject { ["code"] = "TEMPLATE_NOT_FOUND", ["message"] = "template_path does not exist.", ["template_path"] = template });
            newSheet = new JsonObject
            {
                ["source"] = template is null ? "native-new" : "template",
                ["template_path"] = template,
                ["project"] = File.Exists(request.ProjectPath) ? "add-to-existing" : "scaffold-new"
            };
        }
        else
        {
            if (!File.Exists(request.StatePath) || !File.Exists(request.TargetPath))
                blockers.Add(new JsonObject { ["code"] = "PLAN_STALE", ["message"] = "prior managed sheet state is missing" });
            else
            {
                var state = ProviderDocuments.Read(request.StatePath);
                if (state["sheet_state_hash"]?.GetValue<string>() != priorHash)
                    blockers.Add(new JsonObject { ["code"] = "PLAN_STALE", ["message"] = "prior_sheet_state does not match state sidecar" });
                if (state["native_sha256"]?.GetValue<string>() != HashFile(request.TargetPath))
                    blockers.Add(new JsonObject { ["code"] = "PLAN_STALE", ["message"] = "native SchDoc changed after last managed apply" });
                if (blockers.Count == 0)
                {
                    priorPlan = JsonNode.Parse(Convert.FromBase64String(state["source_plan_base64"]!.GetValue<string>()))!.AsObject();
                    priorObjects = ObjectIndex(priorPlan);
                }
            }
        }
        var desired = ObjectIndex(request.Plan);
        var operations = new JsonArray();
        foreach (var pair in desired.OrderBy(value => value.Key, StringComparer.Ordinal))
        {
            var action = !priorObjects.TryGetValue(pair.Key, out var before) ? "create" : JsonNode.DeepEquals(before, pair.Value) ? "no-op" : "update";
            operations.Add(new JsonObject
            {
                ["address"] = pair.Key,
                ["action"] = action,
                ["kind"] = pair.Value["kind"]!.GetValue<string>(),
                ["before_hash"] = before is null ? null : ProviderDocuments.QualifiedHash(before),
                ["after_hash"] = ProviderDocuments.QualifiedHash(pair.Value),
                ["after"] = pair.Value.DeepClone()
            });
        }
        foreach (var pair in priorObjects.Where(value => !desired.ContainsKey(value.Key)).OrderBy(value => value.Key, StringComparer.Ordinal))
            operations.Add(new JsonObject { ["address"] = pair.Key, ["action"] = "delete", ["kind"] = pair.Value["kind"]!.GetValue<string>(), ["before_hash"] = ProviderDocuments.QualifiedHash(pair.Value), ["after_hash"] = null });
        var titleChanged = priorPlan is null || !JsonNode.DeepEquals(priorPlan["sheet"]?["title_block"], request.Plan["sheet"]?["title_block"]);
        var changeCount = operations.Count(row => row!["action"]!.GetValue<string>() != "no-op") + (titleChanged ? 1 : 0);
        var result = new JsonObject
        {
            ["schema"] = NativePlanSchema,
            ["version"] = Version,
            ["source_plan_hash"] = validation["plan_hash"]!.DeepClone(),
            ["target_path"] = request.TargetPath,
            ["project_path"] = request.ProjectPath,
            ["library_path"] = request.LibraryPath,
            ["prior_sheet_state"] = priorHash,
            ["desired_sheet_state"] = SheetDrawingPlanCore.SheetStateHash(request.Plan),
            ["operations"] = operations,
            ["document_changes"] = new JsonObject { ["title_block"] = titleChanged },
            ["blockers"] = blockers,
            ["summary"] = new JsonObject { ["change_count"] = changeCount, ["empty"] = changeCount == 0, ["create"] = operations.Count(row => row!["action"]!.GetValue<string>() == "create"), ["update"] = operations.Count(row => row!["action"]!.GetValue<string>() == "update"), ["delete"] = operations.Count(row => row!["action"]!.GetValue<string>() == "delete"), ["no_op"] = operations.Count(row => row!["action"]!.GetValue<string>() == "no-op") },
            ["candidate_auto_apply"] = IsCandidate(request.TargetPath),
            ["production_requires_operator_approval"] = !IsCandidate(request.TargetPath),
            // N3: the binding fields a sealed approval (plan.approve) needs, so a production apply is approved like every other plan.
            ["policy_hash"] = ApplyPolicyHash,
            ["provider_fingerprint"] = ApplyProviderFingerprint
        };
        if (newSheet is not null)
            result["new_sheet"] = newSheet;
        result["content_hash"] = ProviderDocuments.QualifiedHash(result);
        return result;
    }

    private static JsonObject ValidatePlan(Request request) => SheetDrawingPlanCore.Validate(request.Plan, request.Publication, request.LibraryKey, request.SchLibBundle);

    private static void ThrowValidation(JsonObject validation)
    {
        var code = validation["error_code"]?.GetValue<string>() ?? "PLAN_INVALID";
        var http = code is "PLAN_STALE" ? 409 : code is "LIBRARY_BLOCKER" ? 422 : 400;
        throw new ApiException(http, code, "Sheet drawing plan validation failed.", validation);
    }

    private static Dictionary<string, JsonObject> ObjectIndex(JsonObject plan)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in plan["objects"]!.AsArray().OfType<JsonObject>())
        {
            var address = SheetDrawingPlanCore.ObjectAddress(item);
            if (!result.TryAdd(address, item))
                throw new ApiException(400, "PLAN_INVALID", "Two plan objects resolve to one stable address.", new
                {
                    address
                });
        }
        return result;
    }

    /// <summary>
    /// SCHIR / D1 amendment: a design-computed edit as a plan producer. Turns the projected schematic.apply rows of
    /// each page into one org.etch.change-set (one SchDoc resource and one schematic.apply child per page, bound to
    /// the page's current SHA-256) for design.state.apply, and records the generator per object beside it (the
    /// change-set schema has no room for it). Gaps (work a schematic.apply child cannot express) withhold the change
    /// set entirely: a partial change set would silently differ from the native apply.
    /// </summary>
    internal static JsonObject ChangeSetProducer(string generatorAction, string sourcePlanHash,
        IEnumerable<(string Id, string Path, List<JsonObject> Operations)> pages, IReadOnlyCollection<string> gaps)
    {
        var generator = new JsonObject { ["action"] = generatorAction, ["source_plan_hash"] = sourcePlanHash };
        var resources = new JsonArray();
        var children = new JsonArray();
        var generated = new JsonArray();
        var missing = new List<string>(gaps);
        foreach (var (id, path, operations) in pages)
        {
            if (operations.Count == 0)
                continue;
            if (!File.Exists(path))
            {
                missing.Add($"{id}: {path} does not exist yet (first apply scaffolds it natively)");
                continue;
            }
            var sha256 = HashFile(path);
            resources.Add(new JsonObject { ["id"] = id, ["kind"] = "SchDoc", ["path"] = path, ["expected_sha256"] = sha256 });
            var childParams = new JsonObject
            {
                ["path"] = path,
                ["expected_sha256"] = sha256,
                ["operations"] = new JsonArray(operations.Select(row => (JsonNode?)row.DeepClone()).ToArray())
            };
            if (operations.Any(row => row["action"]!.GetValue<string>() == "delete"))
                childParams["allow_delete"] = true;
            children.Add(new JsonObject
            {
                ["id"] = id + "-schematic-apply",
                ["action"] = "schematic.apply",
                ["resources"] = new JsonArray(JsonValue.Create(id)),
                ["depends_on"] = new JsonArray(),
                ["params"] = childParams
            });
            foreach (var row in operations)
                generated.Add(new JsonObject
                {
                    ["resource"] = id,
                    ["stable_id"] = row["stable_id"]!.DeepClone(),
                    ["kind"] = row["kind"]!.DeepClone(),
                    ["action"] = row["action"]!.DeepClone(),
                    ["generator"] = generator.DeepClone()
                });
        }
        var hex = sourcePlanHash.Split(':')[^1];
        var changeSet = missing.Count > 0 || children.Count == 0 ? null : new JsonObject
        {
            ["schema"] = "org.etch.change-set",
            ["version"] = "1.0.0",
            ["change_set_id"] = generatorAction.Replace('.', '-') + "-" + hex[..Math.Min(16, hex.Length)],
            ["resources"] = resources,
            ["operations"] = children
        };
        return new JsonObject
        {
            ["change_set"] = changeSet,
            ["generator"] = generator,
            ["generated_objects"] = generated,
            ["gaps"] = new JsonArray(missing.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            ["apply_with"] = "design.state.plan + design.state.apply (project_path, change_set)"
        };
    }

    internal static List<JsonObject> NativeOperations(JsonArray operations, string libraryPath, string librarySha256)
    {
        var result = new List<JsonObject>();
        foreach (var operation in operations.OfType<JsonObject>())
        {
            var action = operation["action"]!.GetValue<string>();
            if (action == "no-op")
                continue;
            // AD26 accepts an eJunction factory object in memory but discards
            // it on SchDoc save. A persisted junction is the native three-arm
            // wire topology itself; Altium derives and renders its dot.
            if (operation["kind"]!.GetValue<string>() == "junction")
                continue;
            var row = new JsonObject { ["action"] = action, ["stable_id"] = operation["address"]!.GetValue<string>(), ["kind"] = NativeKind(operation["kind"]!.GetValue<string>()) };
            if (action != "delete")
                row["properties"] = NativeProperties(operation["after"]!.AsObject(), libraryPath, librarySha256);
            result.Add(row);
            // Altium forms a schematic differential pair only when each of the two nets
            // carries its own directive: the plan object lowers to a second native row on
            // the negative net, addressed <address>:negative.
            if (operation["kind"]!.GetValue<string>() == "differential_pair_directive")
            {
                var negative = new JsonObject { ["action"] = action, ["stable_id"] = DifferentialPairNegativeId(operation["address"]!.GetValue<string>()), ["kind"] = row["kind"]!.GetValue<string>() };
                if (action != "delete")
                    negative["properties"] = DifferentialPairNegativeProperties(operation["after"]!.AsObject(), row["properties"]!.AsObject());
                result.Add(negative);
            }
        }
        return result;
    }

    internal static string DifferentialPairNegativeId(string address) => address + ":negative";

    private static JsonObject DifferentialPairNegativeProperties(JsonObject item, JsonObject positive)
    {
        var result = positive.DeepClone().AsObject();
        var point = item["negative_at"]?.AsObject() ?? throw new ApiException(400, "PLAN_INVALID", "differential_pair_directive needs negative_at, a point on the negative net.");
        result["at_internal"] = new JsonArray(CheckedInt(point["x"]!), CheckedInt(point["y"]!));
        return result;
    }

    internal static string NativeKind(string kind) => kind switch
    {
        "symbol" => "component",
        "net_label" => "net-label",
        "power_port" => "power-port",
        // schematic.apply intentionally exposes the native eNoERC object as
        // no-connect.  Keep the plan vocabulary's no_erc spelling at the IR
        // boundary and map it explicitly instead of the generic underscore
        // to hyphen normalization (which produced the unsupported no-erc).
        "no_erc" => "no-connect",
        "differential_pair_directive" => "differential-pair",
        _ => kind.Replace('_', '-')
    };

    internal static JsonObject NativeProperties(JsonObject item, string libraryPath, string librarySha256)
    {
        var kind = item["kind"]!.GetValue<string>();
        JsonArray Point(JsonNode node)
        {
            var value = node.AsObject();
            return new JsonArray(CheckedInt(value["x"]!), CheckedInt(value["y"]!));
        }
        var at = item["at"] is null ? null : Point(item["at"]!);
        var result = new JsonObject();
        switch (kind)
        {
            case "symbol":
                result["library_path"] = libraryPath;
                result["library_sha256"] = librarySha256;
                result["lib_reference"] = item["lib_ref"]!.GetValue<string>();
                result["designator"] = item["designator"]!.GetValue<string>();
                result["at_internal"] = at;
                result["part_id"] = item["part"]?.GetValue<int>() ?? 1;
                result["rotation"] = item["rotation"]!.GetValue<int>();
                result["mirrored"] = item["mirrored"]?.GetValue<bool>() ?? false;
                if (item["comment"] is not null)
                    result["comment"] = item["comment"]!.GetValue<string>();
                if (item["designator_text"] is JsonObject designator)
                    result["designator_text"] = AttachedText(designator);
                if (item["comment_text"] is JsonObject comment)
                    result["comment_text"] = AttachedText(comment);
                break;
            case "wire":
            case "bus":
            case "signal_harness":
                result["vertices_internal"] = new JsonArray(item["vertices"]!.AsArray().Select(node => Point(node!)).Select(value => (JsonNode)value).ToArray());
                // Altium's own defaults (what its object factory and interactive
                // placement give): wires and buses Small (1), signal harnesses
                // Medium (2). Smallest (0) draws a hairline that vanishes in
                // exported renders.
                result["line_width"] = kind == "signal_harness" ? 2 : 1;
                // Desired harness_type is a compiled connectivity assertion.
                // Altium derives the line's type from its connected connector.
                break;
            case "harness_connector":
                result["at_internal"] = at;
                result["name"] = item["name"]!.GetValue<string>();
                result["width_internal"] = CheckedInt(item["size"]!["w"]!);
                result["height_internal"] = CheckedInt(item["size"]!["h"]!);
                result["line_width"] = 0;
                if (item["side"]!.GetValue<string>() != "left")
                    throw new ApiException(409, "HARNESS_RIGHT_ENTRY_NOT_DURABLE_AD26", "The current native serializer does not retain right-side harness entries.");
                result["entries"] = new JsonArray(item["entries"]!.AsArray().Select(node => (JsonNode)new JsonObject
                {
                    ["stable_id"] = node!["id"]!.GetValue<string>(),
                    ["name"] = node["name"]!.GetValue<string>(),
                    ["side"] = 0,
                    ["distance_from_top_internal"] = CheckedInt(node["offset"]!)
                }).ToArray());
                break;
            case "bus_entry":
                result["at_internal"] = Point(item["bus_at"]!);
                result["corner_internal"] = Point(item["wire_at"]!);
                result["line_width"] = 0;
                break;
            case "junction":
                result["at_internal"] = at;
                break;
            case "net_label":
                result["at_internal"] = at;
                result["text"] = item["net"]!.GetValue<string>();
                result["rotation"] = item["rotation"]?.GetValue<int>() ?? 0;
                break;
            case "power_port":
                result["at_internal"] = at;
                result["name"] = item["net"]!.GetValue<string>();
                result["style_name"] = item["style"]!.GetValue<string>();
                result["rotation"] = item["rotation"]?.GetValue<int>() ?? 0;
                result["show_net_name"] = item["show_net_name"]?.GetValue<bool>() ?? true;
                break;
            case "port":
                result["at_internal"] = at;
                result["name"] = item["name"]!.GetValue<string>();
                result["width_internal"] = CheckedInt(item["width"]!);
                result["height_internal"] = 1_000_000;
                result["auto_size"] = false;
                result["io_type_name"] = item["io_type"]!.GetValue<string>();
                result["side"] = item["side"]?.GetValue<string>() ?? "left";
                if (item["harness_type"] is JsonValue portHarness)
                    result["harness_type"] = portHarness.GetValue<string>();
                break;
            case "no_erc":
                result["at_internal"] = at;
                break;
            case "differential_pair_directive":
                // Native Differential Pair directive: a parameter set whose hotspot sits on
                // the net's wire. at is the positive net; NativeOperations adds the negative.
                result["at_internal"] = at;
                result["name"] = item["pair_name"]!.GetValue<string>();
                result["orientation"] = 0;
                result["style"] = 0;
                result["parameters"] = new JsonObject { ["DifferentialPair"] = "True" };
                break;
            case "text":
                var value = item["value"]!.GetValue<string>();
                var font = item["font_size_mil"]?.GetValue<int>() ?? 60;
                // The glyphs come from the document font (Times New Roman 10 by
                // default: about 50 mil per character and a 110 mil line), so a
                // frame sized from a smaller requested font clipped its own text.
                // Size from the larger of the two, with one line of headroom.
                var glyph = Math.Max(font, 100) * 10_000;
                var height = glyph * 3 / 2;
                var width = Math.Max(height, checked((int)Math.Min(int.MaxValue, (long)Math.Max(1, value.Length) * glyph * 3 / 5 + glyph)));
                // Text-frame extent is deterministic from the requested font size.
                // AD's SchDoc text frame has no durable per-object point-size field;
                // the document font table owns glyph size.  Do not pass authoring
                // fields that schematic.apply cannot persist exactly.
                result["at_internal"] = at;
                result["corner_internal"] = new JsonArray(CheckedInt(item["at"]!["x"]!) + width, CheckedInt(item["at"]!["y"]!) + height);
                result["text"] = value;
                result["line_width"] = 0;
                result["solid"] = false;
                result["word_wrap"] = false;
                result["show_border"] = false;
                break;
            default:
                throw new ApiException(400, "PLAN_INVALID", "Unsupported native plan kind: " + kind);
        }
        return result;
    }

    private static JsonObject AttachedText(JsonObject value)
    {
        var result = new JsonObject();
        if (value["visible"] is not null)
            result["visible"] = value["visible"]!.GetValue<bool>();
        if (value["offset"] is JsonObject offset)
            result["offset_internal"] = new JsonArray(CheckedInt(offset["x"]!), CheckedInt(offset["y"]!));
        if (value["rotation"] is not null)
            result["rotation"] = value["rotation"]!.GetValue<int>();
        return result;
    }

    /// <summary>The new target sheet. An existing project gets one SchDoc added (<see cref="AddSheetToProject"/>,
    /// BATCH-FIX13 F13: the whole-project scaffold refuses a non-empty folder); a project that does not exist yet is
    /// scaffolded with its one sheet. Without template_path the sheet is Altium's native new SchDoc (F11b).</summary>
    private static void Scaffold(IClient client, Request request)
    {
        var destination = Path.GetDirectoryName(request.TargetPath)!;
        if (!string.Equals(Path.GetDirectoryName(request.ProjectPath), destination, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "PROJECT_TARGET_DIRECTORY_MISMATCH", destination);
        if (File.Exists(request.ProjectPath))
        {
            AddSheetToProject(client, request, SheetOptions(request));
            return;
        }
        var desired = JsonSerializer.SerializeToElement(new
        {
            project = new
            {
                name = Path.GetFileNameWithoutExtension(request.ProjectPath)
            },
            documents = new[] { new { id = request.Plan["project"]!["page_key"]!.GetValue<string>(), kind = "schdoc", file = Path.GetFileName(request.TargetPath), template = request.TemplatePath, document_options = SheetOptions(request) } }
        }, JsonOptions.Default);
        var planResult = ProjectScaffoldActions.Plan(JsonSerializer.SerializeToElement(new
        {
            destination,
            desired
        }, JsonOptions.Default));
        var planned = JsonNode.Parse(JsonSerializer.Serialize(planResult, JsonOptions.Default))!.AsObject();
        ProjectScaffoldActions.Apply(client, JsonSerializer.SerializeToElement(new
        {
            destination,
            desired,
            expected_desired_hash = planned["desired_hash"]!.GetValue<string>()
        }, JsonOptions.Default));
        if (!File.Exists(request.TargetPath) || !File.Exists(request.ProjectPath))
            throw new ApiException(422, "APPLY_FAULT", "Scaffold did not create the requested target paths.");
    }

    private static JsonElement SheetOptions(Request request) => JsonSerializer.SerializeToElement(new
    {
        sheet_style = request.Plan["sheet"]!["format"]!.GetValue<string>(),
        orientation = request.Plan["sheet"]!["orientation"]!.GetValue<string>()
    }, JsonOptions.Default);

    /// <summary>One new SchDoc in an existing project: the template copy or Altium's native new sheet
    /// (ProjectScaffoldActions.CreateBlankSchDoc, sheet options applied), then IProject.DM_AddSourceDocument and a
    /// native project save, read back through DM_IndexOfSourceDocument.</summary>
    private static void AddSheetToProject(IClient client, Request request, JsonElement options)
    {
        ProjectScaffoldActions.CreateBlankSchDoc(client, request.TargetPath, request.TemplatePath, options);
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = request.ProjectPath
        }, JsonOptions.Default));
        if (project.DM_IndexOfSourceDocument(request.TargetPath) < 0)
        {
            project.DM_AddSourceDocument(request.TargetPath);
            var projectDocument = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", request.ProjectPath);
            projectDocument.SetModified(true);
            PcbPreSave.Clear(projectDocument);
            { projectDocument.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
        }
        if (!File.Exists(request.TargetPath) || project.DM_IndexOfSourceDocument(request.TargetPath) < 0)
            throw new ApiException(422, "APPLY_FAULT", "The new sheet was not added to the project.", new { target_path = request.TargetPath, project_path = request.ProjectPath });
    }

    private static void ApplyTitleBlock(Request request)
    {
        var title = request.Plan["sheet"]?["title_block"] as JsonObject;
        if (title is null || title.Count == 0)
            return;
        var variables = new JsonObject();
        foreach (var pair in title)
            variables[pair.Key] = pair.Value!.GetValue<string>();
        ProjectParameterActions.Apply(GlobalVars.Client, JsonSerializer.SerializeToElement(new
        {
            project_path = request.ProjectPath,
            expected_sha256 = HashFile(request.ProjectPath),
            variables
        }, JsonOptions.Default));
    }

    private static NetlistVerification VerifyNetlist(JsonObject plan, JsonObject compiled, SCH.ISch_Document schematic)
    {
        var designators = plan["objects"]!.AsArray().OfType<JsonObject>().Where(row => row["kind"]!.GetValue<string>() == "symbol").Select(row => row["designator"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var noErcPoints = plan["objects"]!.AsArray().OfType<JsonObject>().Where(row => row["kind"]!.GetValue<string>() == "no_erc")
            .Select(row => row["at"]!.AsObject()).Select(point => (X: CheckedInt(point["x"]!), Y: CheckedInt(point["y"]!))).ToHashSet();
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var net in plan["expected_netlist"]!.AsArray().OfType<JsonObject>())
            foreach (var member in net["members"]!.AsArray().Select(value => value!.GetValue<string>()))
                expected[member] = net["net"]!.GetValue<string>();
        var actual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var net in compiled["nets"]!.AsArray().OfType<JsonObject>())
        {
            var name = net["name"]?.GetValue<string>() ?? net["full_name"]?.GetValue<string>() ?? "";
            var pinCount = net["pin_count"]?.GetValue<int>() ?? 0;
            foreach (var pin in net["pins"]!.AsArray().OfType<JsonObject>())
            {
                var designator = pin["designator"]?.GetValue<string>() ?? "";
                if (!designators.Contains(designator))
                    continue;
                var member = designator + "." + (pin["pin"]?.GetValue<string>() ?? "");
                // A deliberately unconnected pin still appears in AD's
                // flattened graph as a private one-pin net. Ignore it only
                // when the source plan placed a durable no-ERC marker at the
                // exact native sheet-space terminal. Named/multi-pin nets and
                // unannotated omissions remain hard mismatches.
                if (!expected.ContainsKey(member) && pinCount == 1)
                {
                    var pinNumber = pin["pin"]?.GetValue<string>() ?? "";
                    var terminal = PinTerminalActions.ReadOnSheet(schematic, designator, pinNumber);
                    if (terminal is not null && noErcPoints.Contains((terminal.Value.X, terminal.Value.Y)))
                        continue;
                }
                actual[member] = name;
            }
            foreach (var port in net["ports"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                var portName = port["name"]?.GetValue<string>();
                var key = portName is null ? null : "port:" + portName;
                if (key is not null && expected.ContainsKey(key))
                    actual[key] = name;
            }
            foreach (var power in net["power_objects"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                var powerName = power["name"]?.GetValue<string>();
                var uniqueId = power["full_unique_id"]?.GetValue<string>();
                if (powerName is null)
                    continue;
                var simple = "power:" + powerName;
                var qualified = uniqueId is null ? null : simple + "@" + uniqueId;
                if (qualified is not null && expected.ContainsKey(qualified))
                    actual[qualified] = name;
                else if (expected.ContainsKey(simple))
                    actual[simple] = name;
            }
        }
        var missing = expected.Where(pair => !actual.TryGetValue(pair.Key, out var value) || !string.Equals(value, pair.Value, StringComparison.OrdinalIgnoreCase)).Select(pair => new { member = pair.Key, expected_net = pair.Value, actual_net = actual.GetValueOrDefault(pair.Key) }).ToArray();
        var unexpected = actual.Where(pair => !expected.TryGetValue(pair.Key, out var value) || !string.Equals(value, pair.Value, StringComparison.OrdinalIgnoreCase)).Select(pair => new { member = pair.Key, actual_net = pair.Value, expected_net = expected.GetValueOrDefault(pair.Key) }).ToArray();
        var diff = new
        {
            missing_or_wrong = missing,
            unexpected_or_wrong = unexpected
        };
        return new NetlistVerification(missing.Length == 0 && unexpected.Length == 0, expected.Count, actual.Count, diff);
    }

    private static object[] NetlistMismatchTerminals(SCH.ISch_Document schematic, object diff)
    {
        var root = JsonNode.Parse(JsonSerializer.Serialize(diff, JsonOptions.Default))!.AsObject();
        var rows = new List<object>();
        foreach (var item in (root["missing_or_wrong"]?.AsArray().OfType<JsonObject>() ?? [])
            .Concat(root["unexpected_or_wrong"]?.AsArray().OfType<JsonObject>() ?? []))
        {
            var member = item["member"]?.GetValue<string>() ?? "";
            var split = member.LastIndexOf('.');
            if (split <= 0 || split + 1 >= member.Length)
                continue;
            var terminal = PinTerminalActions.ReadOnSheet(schematic, member[..split], member[(split + 1)..]);
            rows.Add(new
            {
                member,
                terminal = terminal is null ? null : new
                {
                    x_internal = terminal.Value.X,
                    y_internal = terminal.Value.Y,
                    getter = terminal.Value.Getter,
                    sheet_space = terminal.Value.SheetSpace
                }
            });
        }
        return [.. rows];
    }

    private static void WriteNetlistCsv(string path, JsonObject plan, JsonObject compiled)
    {
        var expectedMembers = plan["expected_netlist"]!.AsArray().OfType<JsonObject>().SelectMany(net => net["members"]!.AsArray().Select(member => member!.GetValue<string>())).Where(member => !member.StartsWith("port:") && !member.StartsWith("power:")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var board = plan["project"]!["project_ref"]!.GetValue<string>();
        var sheet = plan["project"]!["page_key"]!.GetValue<string>();
        var rows = new List<string> { "board,designator,pin_number,pin_name,net,sheet" };
        foreach (var net in compiled["nets"]!.AsArray().OfType<JsonObject>())
        {
            var name = net["name"]?.GetValue<string>() ?? "";
            foreach (var pin in net["pins"]!.AsArray().OfType<JsonObject>())
            {
                var designator = pin["designator"]?.GetValue<string>() ?? "";
                var number = pin["pin"]?.GetValue<string>() ?? "";
                if (!expectedMembers.Contains(designator + "." + number))
                    continue;
                rows.Add(string.Join(',', Csv(board), Csv(designator), Csv(number), Csv(pin["pin_name"]?.GetValue<string>() ?? ""), Csv(name), Csv(sheet)));
            }
        }
        OutputFolderCore.RefuseDesignFile(path, "netlist_path");              // the netlist CSV never replaces a design file
        AtomicWriteText(path, string.Join("\r\n", rows) + "\r\n");
    }

    private static JsonObject CreateState(Request request, string planHash, JsonObject nativePlan)
    {
        var addresses = nativePlan["operations"]!.AsArray().OfType<JsonObject>()
            .Where(row => row["action"]!.GetValue<string>() != "delete" && row["kind"]!.GetValue<string>() != "junction")
            .Select(row => (JsonNode)row["address"]!.GetValue<string>()).ToArray();
        var state = new JsonObject
        {
            ["schema"] = StateSchema,
            ["version"] = Version,
            ["target_path"] = request.TargetPath,
            ["project_path"] = request.ProjectPath,
            ["native_sha256"] = HashFile(request.TargetPath),
            ["project_sha256"] = HashFile(request.ProjectPath),
            ["plan_hash"] = planHash,
            ["sheet_state_hash"] = SheetDrawingPlanCore.SheetStateHash(request.Plan),
            ["source_plan_sha256"] = HashBytes(request.RawPlan),
            ["source_plan_base64"] = Convert.ToBase64String(request.RawPlan),
            ["meta_fragments_hash"] = SheetDrawingPlanCore.MetaFragmentsHash(request.Plan),
            ["managed_addresses"] = new JsonArray(addresses),
            ["applied_utc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        state["content_hash"] = ProviderDocuments.QualifiedHash(state);
        return state;
    }

    private static JsonObject CreateReceipt(Request request, string planHash, JsonObject nativePlan, object? nativeApply, object? compile, object? diagnosticsCleanup, NetlistVerification verification, IReadOnlyList<RenderActions.SchDocCapture> captures, IReadOnlyDictionary<string, long> timings, long peakPrivate, bool candidate, string? before)
    {
        var receipt = new JsonObject
        {
            ["schema"] = ReceiptSchema,
            ["version"] = Version,
            ["status"] = "passed",
            ["candidate_only"] = candidate,
            ["production_apply_performed"] = !candidate,
            ["target_path"] = request.TargetPath,
            ["project_path"] = request.ProjectPath,
            ["source_plan_sha256"] = HashBytes(request.RawPlan),
            ["plan_hash"] = planHash,
            ["sheet_state_hash"] = SheetDrawingPlanCore.SheetStateHash(request.Plan),
            ["native_sha256_before"] = before,
            ["native_sha256_after"] = HashFile(request.TargetPath),
            ["project_sha256_after"] = HashFile(request.ProjectPath),
            ["operation_count"] = nativePlan["operations"]!.AsArray().Count,
            ["change_count"] = nativePlan["summary"]!["change_count"]!.GetValue<int>(),
            ["native_apply"] = JsonNode.Parse(JsonSerializer.Serialize(nativeApply, JsonOptions.Default)),
            ["compile"] = JsonNode.Parse(JsonSerializer.Serialize(compile, JsonOptions.Default)),
            ["live_diagnostics_cleanup"] = JsonNode.Parse(JsonSerializer.Serialize(diagnosticsCleanup, JsonOptions.Default)),
            ["netlist"] = JsonNode.Parse(JsonSerializer.Serialize(verification, JsonOptions.Default)),
            ["captures"] = JsonNode.Parse(JsonSerializer.Serialize(captures, JsonOptions.Default)),
            ["timings_ms"] = JsonNode.Parse(JsonSerializer.Serialize(timings, JsonOptions.Default)),
            ["peak_private_bytes"] = peakPrivate,
            ["junction_topology"] = new JsonObject
            {
                ["declared_count"] = request.Plan["objects"]!.AsArray().OfType<JsonObject>().Count(row => row["kind"]!.GetValue<string>() == "junction"),
                ["wire_arm_count"] = 3,
                ["standalone_native_primitive"] = false,
                ["authority"] = "persisted native three-arm wire topology plus Altium compile; AD derives the visible junction dot"
            },
            ["meta_byte_exact"] = true,
            ["compiler_authoritative"] = true,
            ["applied_utc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        receipt["content_hash"] = ProviderDocuments.QualifiedHash(receipt);
        return receipt;
    }

    private static BackupSet BackupInputs(Request request, bool target, bool project, bool state)
    {
        var targetDirectory = Path.GetDirectoryName(request.TargetPath)!;
        var root = target ? Path.Combine(targetDirectory, ".etch-sheet-backups") : Path.Combine(Path.GetDirectoryName(targetDirectory)!, ".etch-sheet-backups", Path.GetFileName(targetDirectory));
        Directory.CreateDirectory(root);
        var stamp = Guid.NewGuid().ToString("N");
        string? Copy(string path, bool exists)
        {
            if (!exists)
                return null;
            var copy = Path.Combine(root, Path.GetFileName(path) + "." + stamp + ".bak");
            { File.Copy(path, copy, false); Etch.ProviderData.RestartRollbackCore.Track(path, copy); }
            return copy;
        }
        return new BackupSet(Copy(request.TargetPath, target), Copy(request.ProjectPath, project), Copy(request.StatePath, state));
    }

    private static JsonObject RestoreInputs(IClient client, Request request, BackupSet backups, bool targetExisted, bool projectExisted, bool stateExisted, string? targetHash, string? projectHash, string? stateHash)
    {
        // A compiled candidate leaves native cross-probe messages whose callbacks
        // point into that candidate. Clear those references before closing and
        // deleting/restoring the document; otherwise selecting a stale row later
        // opens AD's modal "Cannot find item ... within the current storage".
        var diagnostics = ClearRollbackDiagnostics(request.ProjectPath);
        diagnostics["project_lifecycle"] = CloseCompiledProject(request.ProjectPath);
        Close(client, request.TargetPath);
        Restore(request.TargetPath, backups.Target, targetExisted);
        Restore(request.ProjectPath, backups.Project, projectExisted);
        Restore(request.StatePath, backups.State, stateExisted);
        if (targetExisted && HashFile(request.TargetPath) != targetHash || projectExisted && HashFile(request.ProjectPath) != projectHash || stateExisted && HashFile(request.StatePath) != stateHash)
            throw new IOException("byte-exact rollback hash mismatch");
        if (!targetExisted)
        {
            var directory = Path.GetDirectoryName(request.TargetPath)!;
            if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).All(path => Path.GetFileName(path) == ".etch-sheet-backups" || EtchSidecars.IsBackupName(Path.GetFileName(path))))
                Directory.Delete(directory, true);
        }
        return diagnostics;
    }

    private static JsonObject ClearRollbackDiagnostics(string projectPath)
    {
        var projectCleared = false;
        string? projectError = null;
        try
        {
            var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath
            }, JsonOptions.Default));
            project.DM_ClearViolations();
            projectCleared = true;
        }
        catch (Exception error) { projectError = error.Message; }

        var dxpWorkspace = DXP.GlobalVars.DXPWorkSpace ?? throw new IOException("Altium workspace unavailable while clearing rollback diagnostics.");
        var manager = IWorkspaceHelper.DM_MessagesManager((IWorkspace)(object)dxpWorkspace) ?? throw new IOException("Altium Messages manager unavailable while clearing rollback diagnostics.");
        var before = manager.MessagesCount();
        manager.ClearMessages();
        var after = manager.MessagesCount();
        if (after != 0)
            throw new IOException($"Altium retained {after} stale rollback message(s).");
        return new JsonObject
        {
            ["project_violations_cleared"] = projectCleared,
            ["project_clear_error"] = projectError,
            ["messages_before"] = before,
            ["messages_after"] = after,
            ["cleared_before_document_close"] = true,
            ["authority"] = "IProject.DM_ClearViolations plus typed IDXPMessagesManager.ClearMessages before candidate close/restore"
        };
    }

    private static object CaptureCompileDiagnostics(IProject project)
    {
        var violations = new List<object>();
        for (var index = 0; index < project.DM_ViolationCount(); index++)
        {
            var violation = IProjectHelper.DM_Violations(project, index);
            if (violation is null)
                continue;
            violations.Add(new
            {
                index,
                error_kind = (int)violation.Internal_DM_ErrorKind(),
                error_level = (int)violation.Internal_DM_ErrorLevel(),
                compilation_stage = (int)violation.Internal_DM_CompilationStage(),
                descriptor = violation.DM_DescriptorString(),
                detail = violation.DM_DetailString(),
                suppressed = violation.DM_IsSuppressed(),
                related_object_count = violation.DM_RelatedObjectCount()
            });
        }
        var messages = AltiumMessageCapture.Capture();
        return new
        {
            success = true,
            violation_count = project.DM_ViolationCount(),
            violations,
            message_count = messages.TotalCount,
            message_max_error_level = messages.MaxErrorLevel,
            messages_truncated = messages.Truncated,
            messages = messages.Messages,
            message_capture_error = messages.CaptureError,
            authority = "native IProject violations plus complete bounded typed IDXPMessagesManager snapshot captured before UI-state cleanup"
        };
    }

    private static JsonObject ClearLiveDiagnostics(string projectPath)
    {
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        var violationsBefore = project.DM_ViolationCount();
        project.DM_ClearViolations();
        var messages = ClearMessagePanel();
        return new JsonObject
        {
            ["project_clear_requested"] = true,
            ["violations_before"] = violationsBefore,
            ["violations_after"] = project.DM_ViolationCount(),
            ["messages_before"] = messages.Before,
            ["messages_after"] = messages.After,
            ["authority"] = "IProject.DM_ClearViolations readback plus typed IDXPMessagesManager.ClearMessages after diagnostics were serialized; persistent compiler state is retired by closing the candidate project"
        };
    }

    private static JsonObject CloseCompiledProject(string projectPath)
    {
        var dxpWorkspace = DXP.GlobalVars.DXPWorkSpace ?? throw new IOException("Altium workspace unavailable while retiring compiled candidate state.");
        var workspace = (IWorkspace)(object)dxpWorkspace;
        var loadedBefore = false;
        for (var index = 0; index < workspace.DM_ProjectCount(); index++)
        {
            var project = IWorkspaceHelper.DM_Projects(workspace, index);
            if (project is not null && string.Equals(project.DM_ProjectFullPath(), projectPath, StringComparison.OrdinalIgnoreCase))
            {
                loadedBefore = true;
                break;
            }
        }
        if (loadedBefore)
            workspace.DM_CloseProject(projectPath);
        var loadedAfter = false;
        for (var index = 0; index < workspace.DM_ProjectCount(); index++)
        {
            var project = IWorkspaceHelper.DM_Projects(workspace, index);
            if (project is not null && string.Equals(project.DM_ProjectFullPath(), projectPath, StringComparison.OrdinalIgnoreCase))
            {
                loadedAfter = true;
                break;
            }
        }
        if (loadedAfter)
            throw new IOException("Altium retained the compiled candidate project after DM_CloseProject.");
        return new JsonObject
        {
            ["project_path"] = projectPath,
            ["loaded_before"] = loadedBefore,
            ["loaded_after"] = loadedAfter,
            ["compiled_callbacks_retired"] = !loadedAfter,
            ["authority"] = "typed IWorkspace.DM_CloseProject with immediate project-inventory readback; the SchDoc is reopened standalone for operator review"
        };
    }

    private static (int Before, int After) ClearMessagePanel()
    {
        var dxpWorkspace = DXP.GlobalVars.DXPWorkSpace ?? throw new IOException("Altium workspace unavailable while clearing live diagnostics.");
        var manager = IWorkspaceHelper.DM_MessagesManager((IWorkspace)(object)dxpWorkspace) ?? throw new IOException("Altium Messages manager unavailable while clearing live diagnostics.");
        var before = manager.MessagesCount();
        manager.ClearMessages();
        var after = manager.MessagesCount();
        if (after != 0)
            throw new IOException($"Altium retained {after} live message(s) after cleanup.");
        return (before, after);
    }

    private static void Restore(string path, string? backup, bool existed)
    {
        if (existed)
        {
            if (backup is null)
                throw new IOException("backup missing");
            File.Copy(backup, path, true);
        }
        else if (File.Exists(path))
            File.Delete(path);
    }

    private static void Show(IClient client, string path)
    {
        if (!File.Exists(path))
            return;
        try
        {
            WorkspaceActions.ShowDocument(client, JsonSerializer.SerializeToElement(new
            {
                path,
                kind = "SCH"
            }, JsonOptions.Default));
        }
        catch { }
    }

    private static void Close(IClient client, string path)
    {
        var document = IClientHelper.GetDocumentByPath(client, path);
        if (document is not null)
            ForegroundLease.CloseDocument(client, document);
    }

    // The same anchored test as the sheet book (SheetDrawingBookActions.IsCandidate): canaries below a work root, or the
    // daily work root outside every release root. A folder merely NAMED like a candidate (C:\Etch\release\candidate_rev2)
    // is production and needs the sealed approval.
    private static bool IsCandidate(string path) => ServerConfig.IsCandidateOrDaily(path);

    private static int CheckedInt(JsonNode value)
    {
        var number = value.GetValue<long>();
        if (number is < int.MinValue or > int.MaxValue)
            throw new ApiException(400, "PLAN_INVALID", "Coordinate exceeds native 32-bit range.");
        return (int)number;
    }
    private static string Csv(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
    private static string PublishedLibrarySha256(Request request)
    {
        if (request.Publication is null)
            throw new ApiException(409, "PLAN_STALE", "Sheet-plan apply requires the published library identity ledger.");
        var published = SheetDrawingPlanCore.Publication(request.Publication, request.LibraryKey ?? request.LibraryPath)
            ?? throw new ApiException(409, "PLAN_STALE", "Bound SchLib has no published identity.");
        return published["native_sha256"]?.GetValue<string>() ?? throw new ApiException(409, "PLAN_STALE", "Published SchLib identity has no native_sha256.");
    }
    private static string HashBytes(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static bool FixedHash(string left, string right) => left.Length == right.Length && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left.ToLowerInvariant()), Encoding.ASCII.GetBytes(right.ToLowerInvariant()));
    private static string Required(JsonElement value, string name) => JsonFields.String(value, name) is { Length: > 0 } result ? result : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Allowed(string path) => ServerConfig.Load().RequireAllowedPath(path);
    private static void AtomicWriteText(string path, string text) => AtomicWriteBytes(path, new UTF8Encoding(false).GetBytes(text));
    private static void AtomicWriteBytes(string path, byte[] bytes)
    {
        using var profSpan = Prof.Span("file.write");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, path, true);
    }

    private sealed record NetlistVerification(bool Match, int ExpectedMemberCount, int ActualMemberCount, object Diff);
    private sealed record BackupSet(string? Target, string? Project, string? State);

    private sealed record Request(string PlanPath, byte[] RawPlan, JsonObject Plan, string TargetPath, string ProjectPath, string LibraryPath, string StatePath, string? TemplatePath, string? PlanArtifactPath, string? ReceiptPath, string? NetlistPath, string? CaptureDirectory, JsonObject? Publication, string? LibraryKey, JsonObject? SchLibBundle, string LibraryMatchedBy = "library_path")
    {
        internal static Request Load(JsonElement parameters, bool requireTarget)
        {
            var planPath = Allowed(Required(parameters, "plan_path"));
            if (!File.Exists(planPath))
                throw new ApiException(404, "PLAN_NOT_FOUND", planPath);
            var raw = File.ReadAllBytes(planPath);
            var plan = JsonNode.Parse(raw)?.AsObject() ?? throw new ApiException(400, "PLAN_INVALID", planPath);
            var target = requireTarget ? Allowed(Required(parameters, "target_path")) : "";
            var project = requireTarget ? Allowed(Required(parameters, "project_path")) : "";
            var library = requireTarget ? Allowed(Required(parameters, "library_path")) : JsonFields.String(parameters, "library_key") ?? "";
            var state = requireTarget ? Allowed(JsonFields.String(parameters, "state_path") ?? target + ".etch-sheet-state.json") : "";
            string? Optional(string name) => JsonFields.String(parameters, name) is { Length: > 0 } value ? Allowed(value) : null;
            var publicationPath = Optional("library_hashes_path");
            var bundlePath = Optional("schlib_bundle_path");
            var publication = publicationPath is null ? null : ProviderDocuments.Read(publicationPath);
            var explicitKey = JsonFields.String(parameters, "library_key");
            if (!requireTarget)
                return new Request(planPath, raw, plan, target, project, library, state, Optional("template_path"), Optional("plan_artifact_path"), Optional("receipt_path"), Optional("netlist_path"), Optional("capture_directory"), publication, explicitKey, bundlePath is null ? null : ProviderDocuments.Read(bundlePath));
            // F30: a relocated SchLib (path not in the ledger) is matched by its bytes; see ResolvePublicationKey.
            var (key, matchedBy) = SheetDrawingPlanCore.ResolvePublicationKey(publication, library, explicitKey, explicitKey is null && publication is not null && File.Exists(library) ? HashFile(library) : null);
            return new Request(planPath, raw, plan, target, project, library, state, Optional("template_path"), Optional("plan_artifact_path"), Optional("receipt_path"), Optional("netlist_path"), Optional("capture_directory"), publication, key, bundlePath is null ? null : ProviderDocuments.Read(bundlePath), matchedBy);
        }
    }
}
