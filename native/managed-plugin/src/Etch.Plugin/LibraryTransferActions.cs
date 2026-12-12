using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Native whole-component transfer between same-kind Altium libraries.</summary>
internal static class LibraryTransferActions
{
    internal static object Plan(IClient client, JsonElement parameters)
    {
        var request = Parse(parameters);
        RequireHashes(request);
        var documents = Open(client, request);
        try
        {
            var conflicts = new List<object>();
            var operations = new List<object>();
            if (documents.Source.GetModified())
                conflicts.Add(new
                {
                    code = "source-has-unsaved-changes",
                    path = request.SourcePath
                });
            if (documents.Destination.GetModified())
                conflicts.Add(new
                {
                    code = "destination-has-unsaved-changes",
                    path = request.DestinationPath
                });
            if (request.Kind == "SchLib")
                PlanSch(request, conflicts, operations);
            else
                PlanPcb(request, conflicts, operations);
            var plan = new
            {
                schema = "org.etch.library-transfer-plan",
                version = "1.0.0",
                kind = request.Kind,
                source_path = request.SourcePath,
                destination_path = request.DestinationPath,
                source_sha256 = request.ExpectedSourceSha256,
                destination_sha256 = request.ExpectedDestinationSha256,
                operation_count = operations.Count,
                operations,
                conflicts,
                applicable = conflicts.Count == 0,
                copy_semantics = "native-whole-component-clone",
                preserves_unselected_components = true
            };
            return new
            {
                plan,
                plan_hash = HashJson(JsonSerializer.SerializeToElement(plan, JsonOptions.Default)),
                authority = "AD26 native library component lookup and collision census"
            };
        }
        finally { RestoreAndClose(client, documents, request); }
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JobProgress.Phase("Transferring library items");
        var request = Parse(parameters);
        RequireHashes(request);
        var planned = Plan(client, parameters);
        var planJson = JsonSerializer.SerializeToElement(planned, JsonOptions.Default).GetProperty("plan");
        if (!planJson.GetProperty("applicable").GetBoolean())
            throw new ApiException(409, "LIBRARY_TRANSFER_CONFLICTS", "Transfer plan contains conflicts.", planJson.GetProperty("conflicts").Clone());
        var open = Open(client, request);
        RestoreModified(open);
        if (open.Source.GetModified() || open.Destination.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Source and destination libraries must be saved before transfer.");
        var backup = Backup(request.DestinationPath);
        var applied = new List<object>();
        PCB.IPCB_ServerInterface? pcbServer = null;
        var preprocessed = false;
        try
        {
            if (request.Kind == "SchLib")
                ApplySch(request, applied);
            else
            {
                pcbServer = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
                pcbServer.PreProcess();
                preprocessed = true;
                ApplyPcb(request, applied);
                pcbServer.PostProcess();
                preprocessed = false;
            }
            open.Destination.SetModified(true);
            PcbPreSave.Clear(open.Destination);
            { open.Destination.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            Close(client, request.DestinationPath);
            var reopened = IClientHelper.OpenDocument(client, request.Kind.ToUpperInvariant(), request.DestinationPath) ?? throw new ApiException(422, "LIBRARY_TRANSFER_REOPEN_FAILED", request.DestinationPath);
            var verification = request.Kind == "SchLib" ? VerifySch(request) : VerifyPcb(request);
            if (!verification.passed)
                throw new ApiException(422, "LIBRARY_TRANSFER_READBACK_MISMATCH", "Native component clone did not survive save/close/reopen.", verification);
            var sourceAfter = HashFile(request.SourcePath);
            if (!FileSha256.Matches(request.ExpectedSourceSha256, sourceAfter))
                throw new ApiException(422, "LIBRARY_TRANSFER_SOURCE_CHANGED", "Source library changed during transfer.", new
                {
                    expected = request.ExpectedSourceSha256,
                    actual = sourceAfter
                });
            open.Source.SetModified(false);
            if (!open.SourceWasOpen)
                Close(client, request.SourcePath);
            if (!open.DestinationWasOpen)
                Close(client, request.DestinationPath);
            return new
            {
                status = "applied",
                kind = request.Kind,
                source_path = request.SourcePath,
                destination_path = request.DestinationPath,
                source_sha256 = sourceAfter,
                input_destination_sha256 = request.ExpectedDestinationSha256,
                output_destination_sha256 = HashFile(request.DestinationPath),
                backup,
                applied_count = applied.Count,
                applied,
                verification,
                preserves_unselected_components = true,
                authority = "AD26 native whole-component clone, register/remove, safe-save and close/reopen typed verification"
            };
        }
        catch (Exception applyError)
        {
            var rollbackVerified = false;   // ROLLBACKSITES2: true once the restored destination hash matches the pre-apply hash
            var reloaded = false;
            Exception? cleanup = null;
            if (preprocessed && pcbServer is not null)
                try
                {
                    pcbServer.PostProcess();
                }
                catch (Exception error) { cleanup = error; }
            try
            {
                open.Source.SetModified(false);
                Close(client, request.DestinationPath);
                File.Copy(backup, request.DestinationPath, true);
                if (!FileSha256.Matches(request.ExpectedDestinationSha256, HashFile(request.DestinationPath)))
                    throw new IOException("restored hash mismatch");
                rollbackVerified = true;
                if (open.DestinationWasOpen)
                    reloaded = IClientHelper.OpenDocument(client, request.Kind.ToUpperInvariant(), request.DestinationPath) is not null;
                if (!open.SourceWasOpen)
                    Close(client, request.SourcePath);
                if (cleanup is not null)
                    throw new IOException("PCB transaction cleanup failed", cleanup);
            }
            catch (Exception rollbackError) { throw new ApiException(500, "LIBRARY_TRANSFER_ROLLBACK_FAILED", "Transfer and rollback failed.", new { apply_error = applyError.Message, rollback_error = rollbackError.Message, backup }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // ROLLBACKSITES2
            throw new ApiException(422, "LIBRARY_TRANSFER_ROLLED_BACK", "Transfer failed; destination library restored.", new
            {
                backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = rollbackVerified,
                reloaded,
                reload_reason = open.DestinationWasOpen ? null : "the destination library was not open before the transfer",
                error = applyError.Message,
                code = (applyError as ApiException)?.Code,
                details = (applyError as ApiException)?.Details,
                applied,
                backup
            });
        }
    }

    private static void PlanPcb(Request request, List<object> conflicts, List<object> operations)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var source = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, request.SourcePath) ?? throw new ApiException(422, "SOURCE_PCBLIB_NATIVE_UNAVAILABLE", request.SourcePath);
        var destination = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, request.DestinationPath) ?? throw new ApiException(422, "DESTINATION_PCBLIB_NATIVE_UNAVAILABLE", request.DestinationPath);
        foreach (var item in request.Components)
        {
            var found = PCB.IPCB_LibraryHelper.GetComponentByName(source, item.SourceName);
            var existing = PCB.IPCB_LibraryHelper.GetComponentByName(destination, item.TargetName);
            if (found is null)
                conflicts.Add(new
                {
                    code = "source-component-missing",
                    source_name = item.SourceName
                });
            if (existing is not null && item.OnConflict == "fail")
                conflicts.Add(new
                {
                    code = "destination-component-exists",
                    target_name = item.TargetName
                });
            operations.Add(new
            {
                action = existing is null ? "create" : "replace",
                item.SourceName,
                item.TargetName,
                item.OnConflict,
                source_primitive_count = found is null ? (int?)null : PrimitiveCount((PCB.IPCB_Group)found)
            });
        }
    }

    private static void PlanSch(Request request, List<object> conflicts, List<object> operations)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var source = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, request.SourcePath) as SCH.ISch_Lib ?? throw new ApiException(422, "SOURCE_SCHLIB_NATIVE_UNAVAILABLE", request.SourcePath);
        var destination = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, request.DestinationPath) as SCH.ISch_Lib ?? throw new ApiException(422, "DESTINATION_SCHLIB_NATIVE_UNAVAILABLE", request.DestinationPath);
        foreach (var item in request.Components)
        {
            var found = SCH.ISch_LibHelper.GetState_SchComponentByLibRef(source, item.SourceName);
            var existing = SCH.ISch_LibHelper.GetState_SchComponentByLibRef(destination, item.TargetName);
            if (found is null)
                conflicts.Add(new
                {
                    code = "source-component-missing",
                    source_name = item.SourceName
                });
            if (existing is not null && item.OnConflict == "fail")
                conflicts.Add(new
                {
                    code = "destination-component-exists",
                    target_name = item.TargetName
                });
            operations.Add(new
            {
                action = existing is null ? "create" : "replace",
                item.SourceName,
                item.TargetName,
                item.OnConflict,
                source_primitive_count = found is null ? (int?)null : PrimitiveCount((SCH.ISch_BasicContainer)found),
                source_part_count = found?.GetState_PartCountNoPart0()
            });
        }
    }

    private static void ApplyPcb(Request request, List<object> applied)
    {
        var server = PCB.GlobalVars.PCBServer!;
        var source = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, request.SourcePath)!;
        var destination = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, request.DestinationPath)!;
        foreach (var item in request.Components)
        {
            ParkPcbComponent(source, item.SourceName);
            ParkPcbComponent(destination, item.TargetName);
            var original = PCB.IPCB_LibraryHelper.GetComponentByName(source, item.SourceName) ?? throw new ApiException(404, "SOURCE_COMPONENT_MISSING", item.SourceName);
            var existing = PCB.IPCB_LibraryHelper.GetComponentByName(destination, item.TargetName);
            if (existing is not null)
            {
                var remove = existing;
                PCB.IPCB_LibraryHelper.RemoveComponent(destination, ref remove);
            }
            // AddComponent establishes the destination library's native local
            // frame. eFullCopy then copies the complete footprint into that
            // registered component without carrying the PCB editor's display
            // origin, unlike ReplicateWithChildren + RegisterComponent.
            var clone = PCB.IPCB_ServerInterfaceHelper.CreatePCBLibComp(server) ?? throw new ApiException(422, "PCB_COMPONENT_CLONE_FAILED", item.SourceName);
            PCB.IPCB_LibComponentHelper.CopyTo(original, clone, AltiumEnum.Value<PCB.TCopyMode>("eFullCopy"));
            clone.SetState_Pattern(item.TargetName);
            if (!PCB.IPCB_LibraryHelper.RegisterComponent(destination, clone))
                throw new ApiException(422, "PCB_COMPONENT_REGISTER_FAILED", item.TargetName);
            applied.Add(new
            {
                item.SourceName,
                item.TargetName,
                action = existing is null ? "create" : "replace",
                primitive_count = PrimitiveCount((PCB.IPCB_Group)clone)
            });
        }
    }

    private static void ParkPcbComponent(PCB.IPCB_Library library, string name)
    {
        var current = PCB.IPCB_LibraryHelper.GetState_CurrentComponent(library);
        if (current is null || !current.GetState_Pattern().Equals(name, StringComparison.OrdinalIgnoreCase))
            return;
        for (var index = 0; index < library.ComponentCount(); index++)
        {
            var candidate = PCB.IPCB_LibraryHelper.GetComponent(library, index);
            if (candidate is not null && !candidate.GetState_Pattern().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                if (!library.SetBoardToComponentByName(candidate.GetState_Pattern()))
                    throw new ApiException(422, "PCB_COMPONENT_DEACTIVATION_FAILED", name);
                return;
            }
        }
        current.TransferAllPrimitivesBackFromBoard();
        PCB.IPCB_LibraryHelper.SetState_CurrentComponent(library, null!);
    }

    private static void ApplySch(Request request, List<object> applied)
    {
        var server = SCH.GlobalVars.SchServer!;
        var source = (SCH.ISch_Lib)SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, request.SourcePath)!;
        var destination = (SCH.ISch_Lib)SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, request.DestinationPath)!;
        foreach (var item in request.Components)
        {
            var original = SCH.ISch_LibHelper.GetState_SchComponentByLibRef(source, item.SourceName) ?? throw new ApiException(404, "SOURCE_COMPONENT_MISSING", item.SourceName);
            var existing = SCH.ISch_LibHelper.GetState_SchComponentByLibRef(destination, item.TargetName);
            if (existing is not null)
                destination.RemoveSchComponent(existing);
            var clone = SCH.ISch_BasicContainerHelper.Replicate((SCH.ISch_BasicContainer)original) as SCH.ISch_Component ?? throw new ApiException(422, "SCH_COMPONENT_CLONE_FAILED", item.SourceName);
            clone.SetState_LibReference(item.TargetName);
            destination.AddSchComponent(clone);
            if (SCH.ISch_LibHelper.GetState_SchComponentByLibRef(destination, item.TargetName) is null)
                throw new ApiException(422, "SCH_COMPONENT_REGISTER_FAILED", item.TargetName);
            // AD26 component Replicate can keep the owner-attached fields (designator, parameters,
            // implementations) but drop every ordinary symbol child (live: SpiritLevel 2N7002 lost all
            // 3 pins, 2 polygons and 15 polylines before save). Rehydrate them natively, as placement does.
            var rehydrated = !SchematicActions.ComponentSymbolChildrenPresent(original, clone);
            if (rehydrated)
                SchematicActions.ReplicateMissingSymbolChildren(original, clone);
            applied.Add(new
            {
                item.SourceName,
                item.TargetName,
                action = existing is null ? "create" : "replace",
                primitive_count = PrimitiveCount((SCH.ISch_BasicContainer)clone),
                part_count = clone.GetState_PartCountNoPart0(),
                rehydrated_children = rehydrated,
                clone_by_kind = PrimitiveKindDiff.Diff(PrimitiveKinds((SCH.ISch_BasicContainer)original), PrimitiveKinds((SCH.ISch_BasicContainer)clone))
            });
        }
    }

    private static Verification VerifyPcb(Request request)
    {
        var server = PCB.GlobalVars.PCBServer!;
        var source = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, request.SourcePath)!;
        var destination = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, request.DestinationPath)!;
        var differences = new List<object>();
        foreach (var item in request.Components)
        {
            if (!source.SetBoardToComponentByName(item.SourceName))
            {
                differences.Add(new
                {
                    target_name = item.TargetName,
                    code = "source-component-activation-failed"
                });
                continue;
            }
            var original = PCB.IPCB_LibraryHelper.GetComponentByName(source, item.SourceName);
            if (original is null)
            {
                differences.Add(new
                {
                    target_name = item.TargetName,
                    code = "source-component-missing"
                });
                continue;
            }
            var sourceCount = PrimitiveCount((PCB.IPCB_Group)original);
            var expectedFingerprint = PcbFingerprint(original);
            if (!destination.SetBoardToComponentByName(item.TargetName))
            {
                differences.Add(new
                {
                    target_name = item.TargetName,
                    code = "target-component-activation-failed"
                });
                continue;
            }
            var clone = PCB.IPCB_LibraryHelper.GetComponentByName(destination, item.TargetName);
            if (clone is null)
            {
                differences.Add(new
                {
                    target_name = item.TargetName,
                    code = "target-component-missing"
                });
                continue;
            }
            var targetCount = PrimitiveCount((PCB.IPCB_Group)clone);
            if (sourceCount != targetCount)
                differences.Add(new
                {
                    target_name = item.TargetName,
                    code = "primitive-count-mismatch",
                    expected = sourceCount,
                    actual = targetCount
                });
            var actualFingerprint = PcbFingerprint(clone);
            if (expectedFingerprint != actualFingerprint)
                differences.Add(new
                {
                    target_name = item.TargetName,
                    code = "native-package-fingerprint-mismatch",
                    expected = expectedFingerprint,
                    actual = actualFingerprint,
                    normalization = "selection and AD26 derived connection-cache fields excluded"
                });
        }
        return new(differences.Count == 0, request.Components.Length, [.. differences]);
    }

    private static Verification VerifySch(Request request)
    {
        var server = SCH.GlobalVars.SchServer!;
        var source = (SCH.ISch_Lib)SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, request.SourcePath)!;
        var destination = (SCH.ISch_Lib)SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, request.DestinationPath)!;
        var differences = new List<object>();
        foreach (var item in request.Components)
        {
            var original = SCH.ISch_LibHelper.GetState_SchComponentByLibRef(source, item.SourceName);
            var clone = SCH.ISch_LibHelper.GetState_SchComponentByLibRef(destination, item.TargetName);
            if (original is null || clone is null)
            {
                differences.Add(new
                {
                    target_name = item.TargetName,
                    code = "component-missing"
                });
                continue;
            }
            var sourceKinds = PrimitiveKinds((SCH.ISch_BasicContainer)original);
            var targetKinds = PrimitiveKinds((SCH.ISch_BasicContainer)clone);
            var sourceCount = sourceKinds.Values.Sum();
            var targetCount = targetKinds.Values.Sum();
            var kindRows = PrimitiveKindDiff.Diff(sourceKinds, targetKinds);
            if (sourceCount != targetCount || kindRows.Count > 0)
                differences.Add(new
                {
                    target_name = item.TargetName,
                    code = "primitive-count-mismatch",
                    expected = sourceCount,
                    actual = targetCount,
                    by_kind = kindRows,
                    by_kind_columns = "kind,source,copy"
                });
            if (original.GetGraphicalHash() != clone.GetGraphicalHash())
                differences.Add(new
                {
                    target_name = item.TargetName,
                    code = "graphical-hash-mismatch"
                });
            if (original.GetState_PartCountNoPart0() != clone.GetState_PartCountNoPart0() || original.GetState_DisplayModeCount() != clone.GetState_DisplayModeCount())
                differences.Add(new
                {
                    target_name = item.TargetName,
                    code = "multipart-metadata-mismatch"
                });
            if (original.GetState_ComponentDescription() != clone.GetState_ComponentDescription())
                differences.Add(new
                {
                    target_name = item.TargetName,
                    code = "description-mismatch"
                });
        }
        return new(differences.Count == 0, request.Components.Length, [.. differences]);
    }

    private static int PrimitiveCount(PCB.IPCB_Group group)
    {
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCB_COMPONENT_ITERATOR_UNAVAILABLE", "");
        var count = 0;
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                count++;
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return count;
    }
    private static string PcbFingerprint(PCB.IPCB_LibComponent component)
    {
        var group = (PCB.IPCB_Group)component;
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCB_COMPONENT_ITERATOR_UNAVAILABLE", component.GetState_Pattern());
        var primitives = new List<string>();
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                var exported = "";
                value.Export_ToParameters(ref exported);
                primitives.Add(value.Internal_GetState_ObjectID() + ":" + CanonicalPcbParameters(exported));
            }
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        primitives.Sort(StringComparer.Ordinal);
        var payload = JsonSerializer.Serialize(new
        {
            description = component.GetState_Description(),
            height = component.GetState_Height(),
            item_guid = component.GetState_ItemGUID(),
            item_revision_guid = component.GetState_ItemRevisionGUID(),
            primitives
        }, JsonOptions.Default);
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }
    private static string CanonicalPcbParameters(string exported)
    {
        var derived = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SELECTION", "CCSV", "CPLV", "CCWV", "CENV", "CAGV", "CPEV", "CSEV", "CPCV", "CPRV", "CPE", "CSE", "CUSE", "CSB", "CPC" };
        return string.Join('|', exported.Split('|').Where(token => !derived.Contains(token.Split('=', 2)[0])));
    }
    private static SortedDictionary<string, int> PrimitiveKinds(SCH.ISch_BasicContainer container)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(container) ?? throw new ApiException(422, "SCH_COMPONENT_ITERATOR_UNAVAILABLE", "");
        var kinds = new List<string?>();
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                kinds.Add(AltiumEnum.NameOf((SCH.TObjectId)value.Internal_GetState_ObjectId()));
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(container, ref owned); }
        return PrimitiveKindDiff.Count(kinds);
    }
    private static int PrimitiveCount(SCH.ISch_BasicContainer container)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(container) ?? throw new ApiException(422, "SCH_COMPONENT_ITERATOR_UNAVAILABLE", "");
        var count = 0;
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                count++;
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(container, ref owned); }
        return count;
    }

    private static Request Parse(JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.transfer params", "source_path", "destination_path", "expected_source_sha256", "expected_destination_sha256", "components", "collision_policy");
        var config = ServerConfig.Load();
        var source = config.RequireAllowedPath(RequiredString(parameters, "source_path"));
        var destination = config.RequireAllowedPath(RequiredString(parameters, "destination_path"));
        if (!File.Exists(source))
            throw new ApiException(404, "SOURCE_LIBRARY_NOT_FOUND", source);
        if (!File.Exists(destination))
            throw new ApiException(404, "DESTINATION_LIBRARY_NOT_FOUND", destination);
        if (Path.GetFullPath(source).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "SOURCE_DESTINATION_MUST_DIFFER", "Source and destination libraries must differ.");
        var sourceExtension = Path.GetExtension(source);
        var destinationExtension = Path.GetExtension(destination);
        var supported = sourceExtension.Equals(".SchLib", StringComparison.OrdinalIgnoreCase) || sourceExtension.Equals(".PcbLib", StringComparison.OrdinalIgnoreCase);
        if (!sourceExtension.Equals(destinationExtension, StringComparison.OrdinalIgnoreCase) || !supported)
            throw new ApiException(409, "LIBRARY_TRANSFER_KIND_MISMATCH", "Transfer requires two SchLibs or two PcbLibs.");
        var defaultCollision = (JsonFields.String(parameters, "collision_policy") ?? "fail").ToLowerInvariant();
        if (defaultCollision is not ("fail" or "replace"))
            throw new ApiException(400, "INVALID_COLLISION_POLICY", defaultCollision);
        if (!parameters.TryGetProperty("components", out var values) || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() == 0 || values.GetArrayLength() > 256)
            throw new ApiException(400, "COMPONENTS_REQUIRED", "components must contain 1..256 selectors.");
        var items = new List<Item>();
        var sourceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values.EnumerateArray())
        {
            JsonFields.Only(value, "library.transfer component", "source_name", "target_name", "on_conflict");
            var sourceName = RequiredString(value, "source_name");
            var targetName = value.TryGetProperty("target_name", out _) ? RequiredString(value, "target_name") : sourceName;
            var collision = (JsonFields.String(value, "on_conflict") ?? defaultCollision).ToLowerInvariant();
            if (collision is not ("fail" or "replace"))
                throw new ApiException(400, "INVALID_COLLISION_POLICY", collision);
            if (!sourceNames.Add(sourceName))
                throw new ApiException(400, "DUPLICATE_SOURCE_COMPONENT", sourceName);
            if (!targetNames.Add(targetName))
                throw new ApiException(400, "DUPLICATE_TARGET_COMPONENT", targetName);
            items.Add(new(sourceName, targetName, collision));
        }
        return new(source, destination, sourceExtension.Equals(".SchLib", StringComparison.OrdinalIgnoreCase) ? "SchLib" : "PcbLib", RequiredString(parameters, "expected_source_sha256").ToLowerInvariant(), RequiredString(parameters, "expected_destination_sha256").ToLowerInvariant(), [.. items]);
    }

    private static Documents Open(IClient client, Request request)
    {
        var existingSource = IClientHelper.GetDocumentByPath(client, request.SourcePath);
        var source = existingSource ?? IClientHelper.OpenDocument(client, request.Kind.ToUpperInvariant(), request.SourcePath) ?? throw new ApiException(422, "SOURCE_LIBRARY_OPEN_FAILED", request.SourcePath);
        var existingDestination = IClientHelper.GetDocumentByPath(client, request.DestinationPath);
        var destination = existingDestination ?? IClientHelper.OpenDocument(client, request.Kind.ToUpperInvariant(), request.DestinationPath) ?? throw new ApiException(422, "DESTINATION_LIBRARY_OPEN_FAILED", request.DestinationPath);
        return new(source, destination, existingSource is not null, existingDestination is not null, source.GetModified(), destination.GetModified());
    }
    private static void RestoreModified(Documents documents)
    {
        if (!documents.SourceWasModified)
            documents.Source.SetModified(false);
        if (!documents.DestinationWasModified)
            documents.Destination.SetModified(false);
    }
    private static void RestoreAndClose(IClient client, Documents documents, Request request)
    {
        RestoreModified(documents);
        if (!documents.DestinationWasOpen)
            Close(client, request.DestinationPath);
        if (!documents.SourceWasOpen)
            Close(client, request.SourcePath);
    }
    private static void RequireHashes(Request request)
    {
        foreach (var pair in new[] { (request.SourcePath, request.ExpectedSourceSha256), (request.DestinationPath, request.ExpectedDestinationSha256) })
        {
            if (pair.Item2.Length != 64 || pair.Item2.Any(value => !Uri.IsHexDigit(value)))
                throw new ApiException(400, "SHA256_REQUIRED", pair.Item1);
            var actual = HashFile(pair.Item1);
            if (actual != pair.Item2)
                throw new ApiException(409, "NATIVE_STATE_STALE", pair.Item1, new
                {
                    expected = pair.Item2,
                    actual
                });
        }
    }
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
    private static void Close(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "LIBRARY_TRANSFER_CLOSE_FAILED", path);
    }
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
    private static string HashJson(JsonElement value) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions.Default)))).ToLowerInvariant();
    private sealed record Item(string SourceName, string TargetName, string OnConflict);
    private sealed record Request(string SourcePath, string DestinationPath, string Kind, string ExpectedSourceSha256, string ExpectedDestinationSha256, Item[] Components);
    private sealed record Documents(IServerDocument Source, IServerDocument Destination, bool SourceWasOpen, bool DestinationWasOpen, bool SourceWasModified, bool DestinationWasModified);
    private sealed record Verification(bool passed, int checked_component_count, object[] differences);
}
