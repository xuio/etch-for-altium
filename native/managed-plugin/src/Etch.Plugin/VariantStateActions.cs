using System.Security.Cryptography;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;
using EDP;
using Rt = RT_Workspace;

namespace Etch.Plugin;

/// <summary>Provider-grade, approval-bound project-variant plan/apply.</summary>
internal static class VariantStateActions
{
    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.variant.plan params", "project_path", "desired_bundle_path", "observed_bundle_path", "plan_path", "approval_request_path", "approval_ledger_path", "approval_subject_path", "artifact_path");
        var input = Inputs(parameters);
        var unapproved = Build(input, null);
        var request = VariantPlanCore.ApprovalRequest(unapproved);
        JsonArray? approvals = null;
        if (JsonFields.String(parameters, "approval_ledger_path") is string ledgerPath)
        {
            var ledger = VariantApprovalInputs.Read(ServerConfig.Load().RequireAllowedPath(ledgerPath));
            approvals = VariantApprovalInputs.Core(() => VariantPlanCore.RequireApprovalLedger(ledger, request));
        }
        var plan = approvals is null ? unapproved : VariantApprovalInputs.Core(() => Build(input, approvals));
        DesignMerkle.WriteBomFree(input.PlanPath, plan, true);
        if (JsonFields.String(parameters, "approval_request_path") is string requestPath)
            DesignMerkle.WriteBomFree(ServerConfig.Load().RequireAllowedPath(requestPath), request, true);
        // N3: the document `etch release approve` seals (plan.review + plan.approve) for design.variant.apply.
        if (JsonFields.String(parameters, "approval_subject_path") is string subjectPath)
            ProviderDocuments.Write(ServerConfig.Load().RequireAllowedPath(subjectPath), VariantPlanCore.ApprovalSubject(plan));
        return new
        {
            status = plan["blockers"]?.AsArray().Count == 0 ? "planned" : "blocked",
            project_path = input.ProjectPath,
            plan_path = input.PlanPath,
            plan_hash = plan["content_hash"]?.GetValue<string>(),
            approval_request_hash = request["content_hash"]?.GetValue<string>(),
            summary = plan["summary"]?.DeepClone(),
            altium_object_model_touched = false,
            authority = "shared .NET IR-v2 electrical-risk variant planner with exact hash-bound approval tuples"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.variant.apply params", "project_path", "desired_bundle_path", "observed_bundle_path", "plan_path", "approval_request_path", "approval_ledger_path", "approval_path", "attribution_ledger_path", "expected_plan_hash", "journal_path", "receipt_path", "fault_after", "artifact_path");
        // Test-only fault point: a positive setter count, or "save" (after the native save, before close/reopen).
        var faultAfter = JsonFields.String(parameters, "fault_after");
        if (faultAfter is not null && faultAfter != "save" && !(int.TryParse(faultAfter, out var faultCount) && faultCount > 0))
            throw new ApiException(400, "FAULT_AFTER_INVALID", "fault_after must be a positive setter count or \"save\".");
        var input = Inputs(parameters);
        var config = ServerConfig.Load();
        var expected = Required(parameters, "expected_plan_hash");
        RequireHash(expected, "expected_plan_hash");
        var requestPath = config.RequireAllowedPath(Required(parameters, "approval_request_path"));
        var ledgerPath = config.RequireAllowedPath(Required(parameters, "approval_ledger_path"));
        var journalPath = config.RequireAllowedPath(Required(parameters, "journal_path"));
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        var saved = VariantApprovalInputs.Read(input.PlanPath);
        VariantApprovalInputs.Core(() => { VariantPlanCore.RequirePlan(saved); return saved; });
        // N3: the ledger only reproduces the approved plan; the authority is a sealed, single-use approval of
        // exactly that plan (etch release approve), checked before any folder, lock, backup or document open.
        var subject = VariantApprovalInputs.Core(() => VariantPlanCore.ApprovalSubject(saved));
        var attribution = ApprovalAttributionActions.RequireSealedRoute(parameters, subject, "design.variant.apply", "approval_ledger_path");
        OutputFolders.Prepare(parameters, config, "journal_path", "receipt_path", "artifact_path");
        using var stateLock = ProviderStateLock.Acquire(input.ProjectPath, "design.variant.apply");
        var unapproved = Build(input, null);
        var request = VariantPlanCore.ApprovalRequest(unapproved);
        var savedRequest = VariantApprovalInputs.Read(requestPath);
        if (!JsonNode.DeepEquals(request, savedRequest))
            throw new ApiException(409, "VARIANT_APPROVAL_REQUEST_STALE", "Saved approval request is not the exact freshly reproduced request.");
        var ledger = VariantApprovalInputs.Read(ledgerPath);
        var approvals = VariantApprovalInputs.Core(() => VariantPlanCore.RequireApprovalLedger(ledger, request));
        var fresh = VariantApprovalInputs.Core(() => Build(input, approvals));
        if (!FileSha256.Matches(expected, saved["content_hash"]?.GetValue<string>()) || !FileSha256.Matches(expected, fresh["content_hash"]?.GetValue<string>()) || !JsonNode.DeepEquals(saved, fresh))
            throw new ApiException(409, "VARIANT_PLAN_STALE", "Saved and freshly reproduced variant plans are not the exact approved plan.", new
            {
                expected,
                saved = saved["content_hash"]?.GetValue<string>(),
                fresh = fresh["content_hash"]?.GetValue<string>()
            });
        if ((fresh["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new ApiException(409, "VARIANT_PLAN_BLOCKED", "Variant plan has blockers.", fresh["blockers"]?.DeepClone());
        var nativeBefore = QualifiedHash(input.ProjectPath);
        if (nativeBefore != fresh["native_sha256"]?.GetValue<string>())
            throw new ApiException(409, "NATIVE_STATE_STALE", "Project changed after planning.", new
            {
                expected = fresh["native_sha256"]?.GetValue<string>(),
                actual = nativeBefore
            });
        var observed = DesignMerkle.ReadCollections(Path.Combine(input.ObservedRoot, "manifest.json"), input.ObservedRoot);
        RequireDependenciesCurrent(observed, Path.GetDirectoryName(input.ProjectPath)!);
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = input.ProjectPath
        }, JsonOptions.Default));
        var projectDocument = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", input.ProjectPath);
        if (projectDocument.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", input.ProjectPath);
        var sourceHashes = SourceHashes(observed, Path.GetDirectoryName(input.ProjectPath)!);
        var desired = Index(DesignMerkle.ReadCollections(Path.Combine(input.DesiredRoot, "manifest.json"), input.DesiredRoot));
        var operations = fresh["operations"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
        var affected = operations.Select(value => Required(value, "address")).ToHashSet(StringComparer.Ordinal);
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
        var backup = journalPath + ".native.bak";
        // Folder snapshot (top-level files + History\*.Zip; etch's own outputs ignored) for the native-save receipt check.
        var etchOutputs = new[] { journalPath, backup, receiptPath, journalPath + ".applied.snapshot.json" };
        var folderBefore = ProjectFolderSnapshot.Capture(input.ProjectPath, etchOutputs);
        // F23: the observed bundle is an input; keep its bytes so a rolled-back apply leaves it exactly as it was.
        var observedGuard = InputFolderGuard.Capture(input.ObservedRoot);
        { File.Copy(input.ProjectPath, backup, true); Etch.ProviderData.RestartRollbackCore.Track(input.ProjectPath, backup); }
        var journal = new JsonObject
        {
            ["schema"] = "org.etch.variant-transaction-journal",
            ["version"] = DesignMerkle.Version,
            ["status"] = "prepared",
            ["project_path"] = input.ProjectPath,
            ["plan_hash"] = expected,
            ["approval_ledger_hash"] = ledger["content_hash"]?.DeepClone(),
            ["native_sha256_before"] = nativeBefore,
            ["backup_path"] = backup,
            ["started_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["affected_addresses"] = new JsonArray(affected.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray())
        };
        Stamp(journalPath, journal);
        var setters = 0;
        try
        {
            journal["status"] = "mutating";
            Stamp(journalPath, journal);
            var currentBefore = ApplyResources(project, desired, operations, () => Fault(ref setters, faultAfter)).UniqueId;
            projectDocument.SetModified(true);
            PcbPreSave.Clear(projectDocument);
            { projectDocument.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            SaveFault(faultAfter);
            CloseProject(input.ProjectPath);
            project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
            {
                project_path = input.ProjectPath
            }, JsonOptions.Default));
            var currentAfter = IProjectHelper.DM_CurrentProjectVariant(project)?.DM_UniqueId();
            if (!string.Equals(currentBefore, currentAfter, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(422, "VARIANT_CURRENT_NOT_RESTORED", "The project's current variant after save/reopen is not the one before the apply.", new
                {
                    current_variant_before = currentBefore,
                    current_variant_after = currentAfter
                });
            project.DM_ClearViolations();
            if (!WorkspaceActions.CompileLeased(project, client))
                throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Project compilation failed after variant apply.", new
                {
                    violation_count = project.DM_ViolationCount()
                });
            _ = VariantMirrorActions.Pull(client, JsonSerializer.SerializeToElement(new
            {
                project_path = input.ProjectPath,
                output_directory = input.ObservedRoot,
                snapshot_path = journalPath + ".applied.snapshot.json",
                force_refresh = true
            }, JsonOptions.Default));
            var second = Build(input, null);
            if ((second["operations"]?.AsArray().Count ?? 0) != 0 || (second["blockers"]?.AsArray().Count ?? 0) != 0)
                throw new ApiException(422, "VARIANT_CONVERGENCE_FAILED", "Save/reopen/compile/pull did not produce an empty second plan.", new
                {
                    second_plan_hash = second["content_hash"]?.GetValue<string>(),
                    summary = second["summary"]?.DeepClone(),
                    operations = second["operations"]?.DeepClone(),
                    blockers = second["blockers"]?.DeepClone()
                });
            RequireSourceHashes(sourceHashes);
            var nativeSave = ProjectFolderSnapshot.Compare(folderBefore, input.ProjectPath, etchOutputs);
            if (!nativeSave.Clean)
                throw new ApiException(422, "VARIANT_APPLY_UNRELATED_FILE_CHANGE", "Files other than the project changed during the variant apply.", new { changed = nativeSave.Changed, created = nativeSave.Created, removed = nativeSave.Removed });
            var nativeAfter = QualifiedHash(input.ProjectPath);
            var receipt = new JsonObject
            {
                ["schema"] = "org.etch.variant-apply-receipt",
                ["version"] = DesignMerkle.Version,
                ["status"] = "converged",
                ["project_path"] = input.ProjectPath,
                ["plan_hash"] = expected,
                ["approval_ledger_hash"] = ledger["content_hash"]?.DeepClone(),
                ["native_sha256_before"] = nativeBefore,
                ["native_sha256_after"] = nativeAfter,
                ["second_plan_hash"] = second["content_hash"]?.DeepClone(),
                ["second_plan_empty"] = true,
                ["current_variant_before"] = currentBefore,
                ["current_variant_after"] = currentAfter,
                ["source_document_churn"] = new JsonArray(),
                ["native_save_files"] = nativeSave.DeclaredJson(),
                ["setter_count"] = setters,
                ["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            ApprovalAttributionActions.Attach(receipt, attribution);
            Stamp(receiptPath, receipt);
            ApprovalAttributionActions.Commit(attribution, receiptPath, receipt["content_hash"]!.GetValue<string>());
            journal["status"] = "complete";
            journal["receipt_path"] = receiptPath;
            journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Stamp(journalPath, journal);
            return new
            {
                status = "converged",
                project_path = input.ProjectPath,
                plan_hash = expected,
                native_sha256 = nativeAfter,
                second_plan_hash = second["content_hash"]?.GetValue<string>(),
                second_plan_empty = true,
                source_document_churn = 0,
                setter_count = setters,
                journal_path = journalPath,
                receipt_path = receiptPath,
                backup_path = backup,
                authority = "serial typed project-variant transaction, exact approval ledger, safe-save close/reopen/compile/pull, empty second plan and byte-exact file rollback"
            };
        }
        catch (Exception error)
        {
            try
            {
                var failedManifest = Path.Combine(input.ObservedRoot, "manifest.json");
                if (File.Exists(failedManifest))
                {
                    journal["failed_observed_manifest_hash"] = Read(failedManifest)["content_hash"]?.DeepClone();
                    journal["failed_loss_report"] = DesignMerkle.ReadRootDocument(failedManifest, input.ObservedRoot, "loss");
                    Stamp(journalPath, journal);
                }
                var loaded = TryProject(input.ProjectPath);
                if (loaded is not null)
                {
                    var document = IProjectHelper.DM_ServerDocument(loaded);
                    if (document is not null)
                        document.SetModified(false);
                    CloseProject(input.ProjectPath);
                }
                File.Copy(backup, input.ProjectPath, true);
                if (QualifiedHash(input.ProjectPath) != nativeBefore)
                    throw new IOException("Restored project hash mismatch.");
                // Native-save files back to the pre snapshot: changed structure file from kept bytes, created ones deleted.
                journal["native_save_rollback"] = ProjectFolderSnapshot.Restore(folderBefore, input.ProjectPath, etchOutputs).ToJson();
                _ = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
                {
                    project_path = input.ProjectPath
                }, JsonOptions.Default));
                _ = VariantMirrorActions.Pull(client, JsonSerializer.SerializeToElement(new
                {
                    project_path = input.ProjectPath,
                    output_directory = input.ObservedRoot,
                    snapshot_path = journalPath + ".rollback.snapshot.json",
                    force_refresh = true
                }, JsonOptions.Default));
                RequireSourceHashes(sourceHashes);
                // F23: the verification pull above (and a failed forward pull) wrote into the observed bundle input;
                // put its kept bytes back and check the folder is byte-identical to the one before the apply.
                journal["observed_bundle_rollback"] = observedGuard.Restore().ToJson();
                if (!observedGuard.Unchanged())
                    throw new IOException("Restored observed bundle differs from the input before the apply.");
                journal["status"] = "rolled-back";
                journal["rollback_verified"] = true;
                journal["error"] = error.Message;
                journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Stamp(journalPath, journal);
            }
            catch (Exception rollback) { throw new ApiException(500, "VARIANT_ROLLBACK_FAILED", "Variant apply and byte-exact rollback both failed.", new { apply_error = error.Message, rollback_error = rollback.Message, journal_path = journalPath }); }
            throw new ApiException(422, "VARIANT_APPLY_ROLLED_BACK", "Variant apply failed; byte-exact project state, source hashes and the observed bundle input were restored.", new
            {
                error = error.Message,
                code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details,
                journal_path = journalPath,
                rollback_verified = true
            });
        }
    }

    private sealed record CurrentVariantRestore(IProjectVariant? Current, (IProjectVariant Variant, bool WasSelected)[] Flags)
    {
        public string? UniqueId => Current?.DM_UniqueId();
    }

    // The apply keeps the user's current variant (VARIANT-APPLY-SETS-CURRENT): the writes below may select a
    // managed variant, so the current one ([No Variations] = null) and every WasSelected flag are recorded
    // first and restored in a finally block. The setter fault hook is not called here, so a fault never
    // skips the restore.
    private static CurrentVariantRestore ApplyResources(IProject project, Dictionary<string, JsonObject> desired, JsonObject[] operations, Action setter)
    {
        var nativeProject = (Rt.IProject)(object)project;
        var recorded = new CurrentVariantRestore(
            IProjectHelper.DM_CurrentProjectVariant(project),
            Enumerable.Range(0, project.DM_ProjectVariantCount()).Select(index => IProjectHelper.DM_ProjectVariants(project, index)).OfType<IProjectVariant>()
                .Select(variant => (variant, ((Rt.IProjectVariant)(object)variant).DM_WasSelected())).ToArray());
        nativeProject.DM_BeginUpdate();
        try
        {
            try { ApplyResourcesCore(project, desired, operations, setter); }
            finally { RestoreCurrentVariant(project, recorded); }
            nativeProject.DM_ProjectStructureChanged();
            setter();
            nativeProject.DM_ProjectVariantChanged();
            setter();
        }
        finally { nativeProject.DM_EndUpdate(); }
        return recorded;
    }

    private static void RestoreCurrentVariant(IProject project, CurrentVariantRestore recorded)
    {
        // A variant this apply created was never selected by the user: its flag ends false.
        foreach (var variant in Enumerable.Range(0, project.DM_ProjectVariantCount()).Select(index => IProjectHelper.DM_ProjectVariants(project, index)).OfType<IProjectVariant>())
        {
            var match = recorded.Flags.FirstOrDefault(pair => ReferenceEquals(pair.Variant, variant) || string.Equals(pair.Variant.DM_UniqueId(), variant.DM_UniqueId(), StringComparison.OrdinalIgnoreCase));
            ((Rt.IProjectVariant)(object)variant).DM_SetWasSelected(match.Variant is not null && match.WasSelected);
        }
        IProjectHelper.DM_SetCurrentProjectVariant(project, recorded.Current!);
    }

    private static void ApplyResourcesCore(IProject project, Dictionary<string, JsonObject> desired, JsonObject[] operations, Action setter)
    {
        var changes = operations.ToDictionary(value => Required(value, "address"), value => value["changes"]!.AsArray().OfType<JsonObject>().Select(change => Required(change, "path")).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var creates = operations.Where(value => value["action"]?.GetValue<string>() == "create").Select(value => Required(value, "address")).ToHashSet(StringComparer.Ordinal);
        foreach (var resource in desired.Values.Where(value => value["resource_type"]?.GetValue<string>() == "variant" && changes.ContainsKey(Required(value, "address"))).OrderBy(value => Required(value, "address"), StringComparer.Ordinal))
        {
            var address = Required(resource, "address");
            var paths = changes[address];
            var create = creates.Contains(address);
            var spec = resource["spec"]!.AsObject();
            var native = resource["altium"]!["properties"]!.AsObject();
            var uid = Text(native, "unique_id");
            var variant = FindVariant(project, uid);
            var created = variant is null;
            if (variant is null)
            {
                variant = IProjectHelper.DM_AddProjectVariant(project) ?? throw new ApiException(422, "VARIANT_CREATE_FAILED", address);
                setter();
            }
            var rich = (Rt.IProjectVariant)(object)variant;
            Set(create, paths, "/spec/name", () => variant.DM_SetDescription(Text(spec, "name")), setter);
            Set(create, paths, "/altium/properties/allow_variation_past_mask", () => rich.DM_SetAllowVariationPastMask(native["allow_variation_past_mask"]?.GetValue<bool>() == true), setter);
            Set(create, paths, "/altium/properties/allow_fabrication_outputs", () => rich.DM_SetAllowFabricationOutputs(native["allow_fabrication_outputs"]?.GetValue<bool>() == true), setter);
            Set(create, paths, "/altium/properties/overwrite_schematic_symbol", () => rich.DM_SetOverwriteSchematicSymbol(native["overwrite_schematic_symbol"]?.GetValue<bool>() == true), setter);
            Set(create, paths, "/altium/properties/overwrite_pcb_footprint", () => rich.DM_SetOverwritePCBFootprint(native["overwrite_pcb_footprint"]?.GetValue<bool>() == true), setter);
            if (create || paths.Any(path => path.StartsWith("/spec/parameters/", StringComparison.Ordinal)))
            {
                rich.DM_RemoveAllParameters();
                setter();
                foreach (var pair in spec["parameters"]!.AsObject().OrderBy(value => value.Key, StringComparer.Ordinal))
                {
                    rich.DM_AddParameter(pair.Key, pair.Value?.GetValue<string>() ?? "");
                    setter();
                }
            }
            if (created)
            {
                rich.DM_SetUniqueId(uid);
                setter();
                rich.DM_SetName(Text(native, "internal_name"));
                setter();
            }
        }
        var managedVariants = desired.Values.Where(value => value["resource_type"]?.GetValue<string>() == "variant")
            .OrderBy(value => Text(value["spec"]!.AsObject(), "name"), StringComparer.OrdinalIgnoreCase).ToArray();
        if (managedVariants.Length != 0)
        {
            foreach (var resource in managedVariants)
            {
                var native = resource["altium"]!["properties"]!.AsObject();
                var variant = FindVariant(project, Text(native, "unique_id"));
                if (variant is null)
                    continue;
                variant.DM_SetDescription(Text(resource["spec"]!.AsObject(), "name"));
                setter();
            }
            var selectedResource = managedVariants[^1];
            var selected = FindVariant(project, Text(selectedResource["altium"]!["properties"]!.AsObject(), "unique_id"));
            if (selected is not null)
            {
                var richSelected = (Rt.IProjectVariant)(object)selected;
                richSelected.DM_SetWasSelected(true);
                setter();
                IProjectHelper.DM_SetCurrentProjectVariant(project, selected);
                setter();
            }
        }
        foreach (var resource in desired.Values.Where(value => value["resource_type"]?.GetValue<string>() == "component-variation" && changes.ContainsKey(Required(value, "address"))).OrderBy(value => Required(value, "address"), StringComparer.Ordinal))
        {
            var address = Required(resource, "address");
            var paths = changes[address];
            var create = creates.Contains(address);
            var spec = resource["spec"]!.AsObject();
            var native = resource["altium"]!["properties"]!.AsObject();
            var parent = desired[Text(spec, "variant_address")];
            var variant = FindVariant(project, Text(parent["altium"]!["properties"]!.AsObject(), "unique_id")) ?? throw new ApiException(422, "VARIANT_PARENT_UNRESOLVED", address);
            var uid = native["unique_id"]?.GetValue<string>() ?? Text(native, "physical_designator");
            var variation = IProjectVariantHelper.DM_FindComponentVariationByUniqueId(variant, uid) ?? IProjectVariantHelper.DM_FindComponentVariationByDesignator(variant, Text(native, "physical_designator"));
            if (variation is null)
            {
                variation = IProjectVariantHelper.DM_AddComponentVariation(variant) ?? throw new ApiException(422, "COMPONENT_VARIATION_CREATE_FAILED", address);
                setter();
                variation.DM_SetPhysicalDesignator(Text(native, "physical_designator"));
                setter();
                variation.DM_SetUniqueId(uid);
                setter();
            }
            var kind = Text(native, "kind") switch
            {
                "fitted" => AltiumEnum.Value<TVariationKind>("eVariation_None"),
                "not-fitted" => AltiumEnum.Value<TVariationKind>("eVariation_NotFitted"),
                "alternate" => AltiumEnum.Value<TVariationKind>("eVariation_Alternate"),
                _ => throw new ApiException(422, "VARIATION_KIND_INVALID", address)
            };
            if (create || paths.Contains("/spec/fitted") || paths.Contains("/spec/alternate_part") || paths.Contains("/altium/properties/kind"))
            {
                IComponentVariationHelper.DM_SetVariationKind(variation, kind);
                setter();
                variation.DM_SetAlternatePart(spec["alternate_part"]?.GetValue<string>() ?? "");
                setter();
            }
            if (create || paths.Contains("/altium/properties/reference_group_option"))
            {
                try
                {
                    ((Rt.IComponentVariation)(object)variation).DM_SetReferenceGroupOption(native["reference_group_option"]?.GetValue<string>() ?? "");
                    setter();
                }
                catch (InvalidCastException) { if (!string.IsNullOrEmpty(native["reference_group_option"]?.GetValue<string>())) throw; }
            }
            if (kind == AltiumEnum.Value<TVariationKind>("eVariation_Alternate") && (create || paths.Contains("/altium/properties/alternate_link")))
                ApplyAlternateLink(variation, native["alternate_link"] as JsonObject ?? throw new ApiException(422, "ALTERNATE_LINK_REQUIRED", address), spec["alternate_part"]?.GetValue<string>() ?? "", setter);
            if (create || paths.Any(path => path.StartsWith("/spec/parameters/", StringComparison.Ordinal)))
            {
                while (variation.DM_VariationCount() > 0)
                {
                    variation.DM_RemoveParameterVariation(variation.DM_VariationCount() - 1);
                    setter();
                }
                foreach (var pair in spec["parameters"]!.AsObject().OrderBy(value => value.Key, StringComparer.Ordinal))
                {
                    var item = IComponentVariationHelper.DM_AddParameterVariation(variation) ?? throw new ApiException(422, "PARAMETER_VARIATION_CREATE_FAILED", address);
                    setter();
                    item.DM_SetParameterName(pair.Key);
                    setter();
                    item.DM_SetVariedValue(pair.Value?.GetValue<string>() ?? "");
                    setter();
                }
            }
        }
    }

    private static void ApplyAlternateLink(IComponentVariation variation, JsonObject desired, string alternatePart, Action setter)
    {
        var link = IComponentVariationHelper.DM_AlternateLibraryLink(variation) ?? throw new ApiException(422, "ALTERNATE_LINK_MODEL_UNAVAILABLE", variation.DM_PhysicalDesignator());
        link.DM_SetLibIdentifierKind(desired["identifier_kind"]?.GetValue<int>() ?? 0);
        setter();
        link.DM_SetLibraryIdentifier(desired["library_identifier"]?.GetValue<string>() ?? "");
        setter();
        link.DM_SetSymbolReference(desired["symbol_reference"]?.GetValue<string>() ?? "");
        setter();
        link.DM_SetDesignItemID(desired["design_item_id"]?.GetValue<string>() ?? "");
        setter();
        link.DM_SetUseLibraryName(!string.IsNullOrEmpty(desired["source_library"]?.GetValue<string>()));
        setter();
        link.DM_SetSourceLibraryName(desired["source_library"]?.GetValue<string>() ?? "");
        setter();
        link.DM_SetUseDBTableName(!string.IsNullOrEmpty(desired["database_table"]?.GetValue<string>()));
        setter();
        link.DM_SetDatabaseTableName(desired["database_table"]?.GetValue<string>() ?? "");
        setter();
        link.DM_SetVaultGUID(desired["vault_guid"]?.GetValue<string>() ?? "");
        setter();
        link.DM_SetItemGUID(desired["item_guid"]?.GetValue<string>() ?? "");
        setter();
        link.DM_SetRevisionGUID(desired["revision_guid"]?.GetValue<string>() ?? "");
        setter();
        link.DM_SetFootprint(desired["footprint"]?.GetValue<string>() ?? "");
        setter();
        link.DM_SetIsSameFootprint(desired["same_footprint"]?.GetValue<bool>() == true);
        setter();
        ((Rt.IComponentVariation)(object)variation).DM_SetAlternateLibraryLink((Rt.IComponentLibraryLink)(object)link);
        setter();
        // Writing the library link leaves DM_AlternatePart empty (live par4, apply 3a04588f): set the part name again
        // so the native variation is complete (name + link) and reads back as written.
        variation.DM_SetAlternatePart(alternatePart);
        setter();
    }

    private static void Set(bool create, HashSet<string> paths, string path, Action action, Action setter)
    {
        if (create || paths.Contains(path))
        {
            action();
            setter();
        }
    }
    private static IProjectVariant? FindVariant(IProject project, string uid) => Enumerable.Range(0, project.DM_ProjectVariantCount()).Select(index => IProjectHelper.DM_ProjectVariants(project, index)).SingleOrDefault(value => value is not null && value.DM_UniqueId() == uid);
    private static IProject? TryProject(string path)
    {
        try
        {
            return WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
            {
                project_path = path
            }, JsonOptions.Default));
        }
        catch { return null; }
    }
    private static void CloseProject(string path) => _ = WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new { project_path = path }, JsonOptions.Default));
    private static void RequireDependenciesCurrent(JsonObject collections, string root)
    {
        foreach (var pair in SourceHashes(collections, root))
            if (!File.Exists(pair.Key) || QualifiedHash(pair.Key) != pair.Value)
                throw new ApiException(409, "VARIANT_SOURCE_STATE_STALE", pair.Key);
    }
    private static Dictionary<string, string> SourceHashes(JsonObject collections, string root)
    {
        var sets = collections["resources"]?.AsArray().OfType<JsonObject>().Where(value => value["resource_type"]?.GetValue<string>() == "dependency-set").ToArray() ?? [];
        if (sets.Length != 1)
            throw new ApiException(409, "VARIANT_DEPENDENCY_SET_INVALID", "Expected exactly one dependency-set resource.");
        return (sets[0]["spec"]?["sources"]?.AsArray().OfType<JsonObject>() ?? []).ToDictionary(value => Path.GetFullPath(Path.Combine(root, Text(value, "relative_path").Replace('/', Path.DirectorySeparatorChar))), value => Text(value, "sha256"), StringComparer.OrdinalIgnoreCase);
    }
    private static void RequireSourceHashes(Dictionary<string, string> expected)
    {
        foreach (var pair in expected)
            if (!File.Exists(pair.Key) || QualifiedHash(pair.Key) != pair.Value)
                throw new ApiException(422, "UNRELATED_SOURCE_CHURN", pair.Key);
    }
    private static InputsValue Inputs(JsonElement parameters)
    {
        var config = ServerConfig.Load();
        var project = config.RequireAllowedPath(Required(parameters, "project_path"));
        var desired = config.RequireAllowedPath(Required(parameters, "desired_bundle_path"));
        var observed = config.RequireAllowedPath(Required(parameters, "observed_bundle_path"));
        if (!File.Exists(project) || !File.Exists(Path.Combine(desired, "manifest.json")) || !File.Exists(Path.Combine(observed, "manifest.json")))
            throw new ApiException(404, "VARIANT_INPUT_NOT_FOUND", project);
        return new(project, desired, observed, config.RequireAllowedPath(Required(parameters, "plan_path")));
    }
    private static JsonObject Build(InputsValue input, JsonArray? approvals) => VariantPlanCore.Build(Path.Combine(input.DesiredRoot, "manifest.json"), input.DesiredRoot, Path.Combine(input.ObservedRoot, "manifest.json"), input.ObservedRoot, approvals);
    private static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllBytes(path))?.AsObject() ?? throw new InvalidDataException("Invalid JSON: " + path);
    private static Dictionary<string, JsonObject> Index(JsonObject collections) => collections.SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? []).ToDictionary(value => Required(value, "address"), value => value, StringComparer.Ordinal);
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } result ? result : throw new ApiException(422, "VARIANT_SPEC_FIELD_REQUIRED", name);
    private static string Text(JsonObject value, string name) => Required(value, name);
    private static string QualifiedHash(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void RequireHash(string value, string label)
    {
        if (value.Length != 71 || !value.StartsWith("sha256:", StringComparison.Ordinal) || !value[7..].All(char.IsAsciiHexDigit))
            throw new ApiException(400, "HASH_INVALID", label);
    }
    private static void Fault(ref int setters, string? faultAfter)
    {
        setters++;
        if (faultAfter is not null && int.TryParse(faultAfter, out var requested) && setters >= requested)
            throw new ApiException(422, "VARIANT_FORCED_FAULT", "Deliberate variant setter fault.", new
            {
                setters
            });
    }
    private static void SaveFault(string? faultAfter)
    {
        if (faultAfter == "save")
            throw new ApiException(422, "VARIANT_FORCED_FAULT", "Deliberate variant fault after the native save.", new
            {
                fault_after = "save"
            });
    }
    private static void Stamp(string path, JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = ProviderDocuments.QualifiedHash(value);
        DesignMerkle.WriteBomFree(path, value, true);
    }
    private sealed record InputsValue(string ProjectPath, string DesiredRoot, string ObservedRoot, string PlanPath);
}

/// <summary>
/// The one typed refusal for caller-supplied variant approval inputs, shared by
/// <c>design.variant.plan</c>, <c>design.variant.apply</c> and <c>design.variant.delete</c>: a missing or
/// unreadable plan/request/ledger file and every shared-core contract failure (stamp, hash, ledger
/// binding, approval tuple hash) refuse as 409 <c>VARIANT_APPROVAL_INVALID</c> instead of an untyped error.
/// The read/map logic is the shared <see cref="ApprovalInputs"/> helper; only the code differs.
/// </summary>
internal static class VariantApprovalInputs
{
    internal const string Code = "VARIANT_APPROVAL_INVALID";

    /// <summary>Read one approval-chain JSON object; details carry the offending path.</summary>
    internal static JsonObject Read(string path) => ApprovalInputGuard.Read(path, Code);

    /// <summary>Shared-core contract failures (stamp, hash, ledger binding) refuse as one typed code.</summary>
    internal static T Core<T>(Func<T> action) => ApprovalInputGuard.Core(action, Code);
}
