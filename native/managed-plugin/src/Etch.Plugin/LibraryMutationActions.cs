using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using System.Diagnostics;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static class LibraryMutationActions
{
    internal static object ProbePadMask(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.pad_mask.probe params", "source_path");
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        PCB.IPCB_Pad Factory(PCB.TObjectCreationMode? mode = null)
        {
            var createMode = mode ?? AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default");
            var pad = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("ePadObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), createMode) as PCB.IPCB_Pad
                ?? throw new ApiException(422, "PAD_PROBE_CREATE_FAILED", createMode.ToString());
            pad.SetState_Layer((int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer"));
            pad.SetState_Name("1");
            pad.SetState_XLocation(0);
            pad.SetState_YLocation(0);
            pad.SetState_TopXSize(100000);
            pad.SetState_TopYSize(100000);
            pad.SetState_MidXSize(100000);
            pad.SetState_MidYSize(100000);
            pad.SetState_BotXSize(100000);
            pad.SetState_BotYSize(100000);
            pad.SetState_HoleSize(50000);
            return pad;
        }
        object State(string stage, PCB.IPCB_Pad pad)
        {
            var primitive2 = (PCB.IPCB_Primitive2)pad;
            var rawPrimitive2 = (RT_PCB.IPCB_Primitive2)pad;
            var cache = PCB.IPCB_PadHelper.GetState_Cache(pad);
            return new
            {
                stage,
                paste_mode = (int)PCB.IPCB_Primitive2Helper.GetState_PasteMaskExpansionMode(primitive2),
                paste_expansion = primitive2.GetState_PasteMaskExpansion(),
                solder_mode = (int)PCB.IPCB_Primitive2Helper.GetState_SolderMaskExpansionMode(primitive2),
                solder_expansion = primitive2.GetState_SolderMaskExpansion(),
                paste_enabled = primitive2.GetState_PasteMaskEnabled(),
                cache_paste_expansion = cache.PasteMaskExpansion,
                cache_solder_expansion = cache.SolderMaskExpansion,
                cache_paste_valid = (int)cache.PasteMaskExpansionValid,
                cache_solder_valid = (int)cache.SolderMaskExpansionValid,
                raw_paste_manual_enabled = rawPrimitive2.GetState_PasteMaskManualEnabled(),
                tenting_top = pad.GetState_IsTenting_Top(),
                tenting_bottom = pad.GetState_IsTenting_Bottom()
            };
        }
        void SetNoMask(PCB.IPCB_Pad pad)
        {
            var primitive2 = (PCB.IPCB_Primitive2)pad;
            primitive2.SetState_PasteMaskExpansionMode((int)AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask"));
            primitive2.SetState_SolderMaskExpansionMode((int)AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask"));
        }
        void SetRawManualMask(PCB.IPCB_Pad pad)
        {
            var raw = (RT_PCB.IPCB_Primitive2)pad;
            raw.SetState_PasteMaskExpansion(12345);
            raw.SetState_SolderMaskExpansion(-23456);
            raw.SetState_PasteMaskExpansionMode(AltiumEnum.Value<RT_PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual"));
            raw.SetState_SolderMaskExpansionMode(AltiumEnum.Value<RT_PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual"));
        }
        void SetCachedManualMask(PCB.IPCB_Pad pad, bool cacheFirst)
        {
            var primitive2 = (PCB.IPCB_Primitive2)pad;
            void Cache()
            {
                var value = PCB.IPCB_PadHelper.GetState_Cache(pad);
                value.PasteMaskExpansion = 12345;
                value.SolderMaskExpansion = -23456;
                value.PasteMaskExpansionValid = AltiumEnum.Value<PCB.TCacheState>("eCacheManual");
                value.SolderMaskExpansionValid = AltiumEnum.Value<PCB.TCacheState>("eCacheManual");
                PCB.IPCB_PadHelper.SetState_Cache(pad, value);
            }
            void Modes()
            {
                primitive2.SetState_PasteMaskEnabled(true);
                primitive2.SetState_PasteMaskExpansionMode((int)AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual"));
                primitive2.SetState_SolderMaskExpansionMode((int)AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual"));
            }
            if (cacheFirst)
            {
                Cache();
                Modes();
            }
            else
            {
                Modes();
                Cache();
            }
        }
        void SetRobotPaste(PCB.IPCB_Pad pad, bool invalidateFirst)
        {
            var rawPad = (RT_PCB.IPCB_Pad)pad;
            var primitive2 = (RT_PCB.IPCB_Primitive2)pad;
            rawPad.SetState_PadCacheRobotFlag(true);
            if (invalidateFirst)
                rawPad.InvalidateCache();
            primitive2.SetState_PasteMaskEnabled(false);
            rawPad.UpdateCache();
            rawPad.SetState_PadCacheRobotFlag(false);
        }
        void ImportLifecycle(PCB.IPCB_Pad pad, Action action)
        {
            var primitive2 = (PCB.IPCB_Primitive2)pad;
            var type = typeof(PCB.IPCB_Primitive2);
            var before = type.GetMethod("Import_FromUser_PreProcess") ?? throw new MissingMethodException(type.FullName, "Import_FromUser_PreProcess");
            var after = type.GetMethod("Import_FromUser_PostProcess") ?? throw new MissingMethodException(type.FullName, "Import_FromUser_PostProcess");
            before.Invoke(primitive2, null);
            try
            {
                action();
            }
            finally { after.Invoke(primitive2, null); }
        }
        object Trial(string name, Action<PCB.IPCB_Pad> action, PCB.TObjectCreationMode? mode = null)
        {
            var pad = Factory(mode);
            var before = State("before", pad);
            string? error = null;
            try
            {
                action(pad);
            }
            catch (Exception exception) { error = exception.GetType().Name + ": " + exception.Message; }
            return new
            {
                name,
                before,
                after = State("after", pad),
                error
            };
        }
        var trials = new List<object>
        {
            Trial("direct",SetNoMask),
            Trial("global-copy-direct",SetNoMask,AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_GlobalCopy")),
            Trial("begin-modify",pad=>{pad.BeginModify();try{SetNoMask(pad);}finally{pad.EndModify();}}),
            Trial("import-user",pad=>ImportLifecycle(pad,()=>SetNoMask(pad))),
            Trial("update-cache-before",pad=>{pad.UpdateCache();SetNoMask(pad);}),
            Trial("invalidate-update-before",pad=>{pad.InvalidateCache();pad.UpdateCache();SetNoMask(pad);}),
            Trial("set-then-update-cache",pad=>{SetNoMask(pad);pad.UpdateCache();}),
            Trial("owned-direct",pad=>{var component=PCB.IPCB_ServerInterfaceHelper.CreatePCBLibComp(server)??throw new InvalidOperationException("component factory failed");component.SetState_Pattern("MASK-PROBE");component.AddPCBObject(pad);SetNoMask(pad);}),
            Trial("owned-import-user",pad=>{var component=PCB.IPCB_ServerInterfaceHelper.CreatePCBLibComp(server)??throw new InvalidOperationException("component factory failed");component.SetState_Pattern("MASK-PROBE");component.AddPCBObject(pad);ImportLifecycle(pad,()=>SetNoMask(pad));}),
            Trial("disabled-paste-plus-direct",pad=>{((PCB.IPCB_Primitive2)pad).SetState_PasteMaskEnabled(false);SetNoMask(pad);})
            ,Trial("raw-manual",SetRawManualMask)
            ,Trial("raw-manual-begin-modify",pad=>{pad.BeginModify();try{SetRawManualMask(pad);}finally{pad.EndModify();}})
            ,Trial("raw-manual-owned",pad=>{var component=PCB.IPCB_ServerInterfaceHelper.CreatePCBLibComp(server)??throw new InvalidOperationException("component factory failed");component.SetState_Pattern("MASK-RAW-PROBE");component.AddPCBObject(pad);SetRawManualMask(pad);})
            ,Trial("cache-manual-modes-first",pad=>SetCachedManualMask(pad,false))
            ,Trial("cache-manual-cache-first",pad=>SetCachedManualMask(pad,true))
            ,Trial("cache-manual-begin-modify",pad=>{pad.BeginModify();try{SetCachedManualMask(pad,false);}finally{pad.EndModify();}})
            ,Trial("cache-manual-owned",pad=>{var component=PCB.IPCB_ServerInterfaceHelper.CreatePCBLibComp(server)??throw new InvalidOperationException("component factory failed");component.SetState_Pattern("MASK-CACHE-PROBE");component.AddPCBObject(pad);SetCachedManualMask(pad,false);})
            ,Trial("robot-paste-disabled",pad=>SetRobotPaste(pad,false))
            ,Trial("robot-invalidate-paste-disabled",pad=>SetRobotPaste(pad,true))
        };
        object RoundedState(string stage, PCB.IPCB_Pad pad)
        {
            var raw = (RT_PCB.IPCB_Pad2)pad;
            var layer = PCB.IPCB_PrimitiveHelper.GetState_V7Layer(pad);
            var rawLayer = RawLayer(layer);
            var percentEx = raw.GetState_StackCRPctExOnLayer(rawLayer);
            return new
            {
                stage,
                v6_layer = pad.Internal_GetState_Layer(),
                v7_layer_id = rawLayer.ID,
                mode = raw.GetState_Mode().ToString(),
                shape = raw.GetState_StackShapeOnLayer(rawLayer).ToString(),
                x = raw.GetState_XStackSizeOnLayer(rawLayer),
                y = raw.GetState_YStackSizeOnLayer(rawLayer),
                use_percent = raw.GetState_StackCRUsePercentOnLayer(rawLayer),
                percent = raw.GetState_StackCRPctOnLayer(rawLayer),
                percent_ex = double.IsFinite(percentEx) ? percentEx.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : percentEx.ToString(System.Globalization.CultureInfo.InvariantCulture),
                size = raw.GetState_StackCRSizeOnLayer(rawLayer),
                corner = PCB.IPCB_Pad2Helper.GetState_CornerRadiusOnLayer((PCB.IPCB_Pad2)pad, layer)
            };
        }
        object RoundedTrial(string name, Action<RT_PCB.IPCB_Pad2, Basic.TV7_Layer> configure, bool owned)
        {
            var pad = Factory();
            pad.SetState_Layer((int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer"));
            pad.SetState_TopXSize(354331);
            pad.SetState_TopYSize(118110);
            pad.SetState_MidXSize(354331);
            pad.SetState_MidYSize(118110);
            pad.SetState_BotXSize(354331);
            pad.SetState_BotYSize(118110);
            pad.SetState_TopShape((int)AltiumEnum.Value<PCB.TShape>("eRoundedRectangular"));
            pad.SetState_MidShape((int)AltiumEnum.Value<PCB.TShape>("eRoundedRectangular"));
            pad.SetState_BotShape((int)AltiumEnum.Value<PCB.TShape>("eRoundedRectangular"));
            if (owned)
            {
                var component = PCB.IPCB_ServerInterfaceHelper.CreatePCBLibComp(server) ?? throw new InvalidOperationException("component factory failed");
                component.SetState_Pattern("CORNER-PROBE");
                component.AddPCBObject(pad);
            }
            var before = RoundedState("before", pad);
            string? error = null;
            try
            {
                var raw = (RT_PCB.IPCB_Pad2)pad;
                var layer = PCB.IPCB_PrimitiveHelper.GetState_V7Layer(pad);
                var rawLayer = RawLayer(layer);
                configure(raw, rawLayer);
                raw.InvalidateSizeShape();
                raw.ReValidateSizeShape();
            }
            catch (Exception exception) { error = exception.GetType().Name + ": " + exception.Message; }
            return new
            {
                name,
                owned,
                before,
                after = RoundedState("after", pad),
                error
            };
        }
        var roundedTrials = new List<object>
        {
            RoundedTrial("absolute-size",(pad,layer)=>{pad.SetState_StackCRUsePercentOnLayer(layer,false);pad.SetState_StackCRSizeOnLayer(layer,23622);},false),
            RoundedTrial("percentage-byte",(pad,layer)=>{pad.SetState_StackCRUsePercentOnLayer(layer,true);pad.SetState_StackCRPctOnLayer(layer,40);},false),
            RoundedTrial("percentage-double",(pad,layer)=>{pad.SetState_StackCRUsePercentOnLayer(layer,true);pad.SetState_StackCRPctExOnLayer(layer,40.0);},false),
            RoundedTrial("owned-absolute-size",(pad,layer)=>{pad.SetState_StackCRUsePercentOnLayer(layer,false);pad.SetState_StackCRSizeOnLayer(layer,23622);},true),
            RoundedTrial("owned-percentage-double",(pad,layer)=>{pad.SetState_StackCRUsePercentOnLayer(layer,true);pad.SetState_StackCRPctExOnLayer(layer,40.0);},true)
        };
        object? replication = null;
        var sourcePath = JsonFields.String(parameters, "source_path");
        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            var path = ServerConfig.Load().RequireAllowedPath(sourcePath);
            if (!File.Exists(path))
                throw new ApiException(404, "FILE_NOT_FOUND", path);
            var library = LibraryActions.FindOrLoadPcbLibrary(server, path)
                ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", path);
            PCB.IPCB_Pad? source = null;
            string? componentName = null;
            for (var componentIndex = 0; componentIndex < library.ComponentCount() && source is null; componentIndex++)
            {
                var component = PCB.IPCB_LibraryHelper.GetComponent(library, componentIndex);
                if (component is null)
                    continue;
                var group = (PCB.IPCB_Group)component;
                var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group);
                if (iterator is null)
                    continue;
                try
                {
                    iterator.SetState_FilterAll();
                    for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                    {
                        if (value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
                            continue;
                        var candidate = (PCB.IPCB_Pad)value;
                        var primitive2 = (PCB.IPCB_Primitive2)candidate;
                        if (!primitive2.GetState_PasteMaskEnabled())
                        {
                            source = candidate;
                            componentName = component.GetState_Pattern();
                            break;
                        }
                    }
                }
                finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
            }
            if (source is null)
                replication = new
                {
                    status = "source-not-found"
                };
            else
            {
                var replica = PCB.IPCB_PrimitiveHelper.Replicate((PCB.IPCB_Primitive)source) as PCB.IPCB_Pad ?? throw new ApiException(422, "PAD_REPLICATE_FAILED", componentName ?? "");
                var initial = State("replicated", replica);
                var primitive2 = (PCB.IPCB_Primitive2)replica;
                primitive2.SetState_PasteMaskExpansionMode((int)AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Rule"));
                primitive2.SetState_SolderMaskExpansionMode((int)AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Rule"));
                var ruled = State("rule", replica);
                SetNoMask(replica);
                object EnableTrial(string name, Action<PCB.IPCB_Pad> action)
                {
                    var candidate = PCB.IPCB_PrimitiveHelper.Replicate((PCB.IPCB_Primitive)source) as PCB.IPCB_Pad ?? throw new ApiException(422, "PAD_REPLICATE_FAILED", componentName ?? "");
                    var before = State(name + "-before", candidate);
                    string? error = null;
                    try
                    {
                        action(candidate);
                    }
                    catch (Exception exception) { error = exception.GetType().Name + ": " + exception.Message; }
                    return new
                    {
                        name,
                        before,
                        after = State(name + "-after", candidate),
                        error
                    };
                }
                var enableTrials = new List<object>
                {
                    EnableTrial("projected-direct",candidate=>((PCB.IPCB_Primitive2)candidate).SetState_PasteMaskEnabled(true)),
                    EnableTrial("projected-modify",candidate=>{candidate.BeginModify();try{((PCB.IPCB_Primitive2)candidate).SetState_PasteMaskEnabled(true);}finally{candidate.EndModify();}}),
                    EnableTrial("raw-manual-enabled",candidate=>((RT_PCB.IPCB_Primitive2)candidate).SetState_PasteMaskManualEnabled(true)),
                    EnableTrial("import-user",candidate=>ImportLifecycle(candidate,()=>((PCB.IPCB_Primitive2)candidate).SetState_PasteMaskEnabled(true)))
                };
                replication = new
                {
                    status = "replicated",
                    component = componentName,
                    pad = source.GetState_Name(),
                    source = State("source", source),
                    initial,
                    ruled,
                    restored = State("restored", replica),
                    enable_trials = enableTrials
                };
            }
        }
        return new
        {
            status = "probed",
            trials,
            rounded_trials = roundedTrials,
            replication,
            authority = "typed in-memory AD26 IPCB_Pad lifecycle, rounded stack-data and Replicate probes; no native document mutation or save"
        };
    }

    internal static object Initialize(IClient client, JsonElement parameters)
    {
        using var profInitialize = Prof.Span("library.initialize");
        JsonFields.Only(parameters, "library.initialize params", "path", "template_path", "overwrite");
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PARAMS", "library.initialize requires an object.");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(RequiredString(parameters, "path"));
        var schLib = path.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase);
        if (!schLib && !path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "INVALID_LIBRARY_EXTENSION", "library.initialize requires a PcbLib or SchLib path.");
        var extension = schLib ? ".SchLib" : ".PcbLib";
        var kind = schLib ? "SCHLIB" : "PCBLIB";
        // A SchLib is created by Altium itself (OpenNewDocument) when no template is named; a PcbLib
        // always starts from an allowlisted native template. Both are cleared through the typed API.
        string? template = parameters.TryGetProperty("template_path", out var templateValue) && templateValue.ValueKind != JsonValueKind.Null
            ? config.RequireAllowedPath(RequiredString(parameters, "template_path"))
            : null;
        if (template is null && !schLib)
            throw new ApiException(400, "TEMPLATE_REQUIRED", "A new PcbLib needs template_path: a native PcbLib to copy and clear.");
        if (template is not null && !template.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "INVALID_LIBRARY_EXTENSION", $"template_path must be a {extension} like path.");
        if (template is not null && !File.Exists(template))
            throw new ApiException(404, "TEMPLATE_NOT_FOUND", template);
        var overwrite = JsonFields.Bool(parameters, "overwrite", false);
        var existed = File.Exists(path);
        if (existed && !overwrite)
            throw new ApiException(409, "OUTPUT_EXISTS", path);
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT3: a rollback reopens/re-shows an operator-open document
        var alreadyOpen = IClientHelper.GetDocumentByPath(client, path);
        if (alreadyOpen is not null && alreadyOpen.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", $"Refusing to initialize over an open modified {extension[1..]}.", new
            {
                path
            });
        if (alreadyOpen is not null)
            ClosePath(client, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string? backup = null;
        if (existed)
        {
            var backupRoot = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
            Directory.CreateDirectory(backupRoot);
            backup = Path.Combine(backupRoot, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
            { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        }
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp" + extension;
        try
        {
            if (template is not null)
            {
                File.Copy(template, temporary, false);
                File.Move(temporary, path, overwrite);
            }
            else
                CreateNativeSchLib(client, path);
            int removed;
            using (Prof.Span("library.initialize.clear"))
                removed = schLib ? ClearSchLib(client, path) : ClearPcbLib(client, path);
            IServerDocument reopened;
            using (Prof.Span("library.initialize.reopen"))
            {
                ClosePath(client, path);
                reopened = IClientHelper.OpenDocument(client, kind, path) ?? throw new ApiException(500, kind + "_REOPEN_FAILED", path);
            }
            var profReadback = Prof.Span("library.initialize.readback");
            var readback = LibraryActions.Inspect(client, JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                path,
                include_primitives = false
            })).RootElement);
            profReadback.Dispose();
            string? placeholder = null;
            if (schLib)
            {
                // AD26 reopens an emptied SchLib with one default symbol; that exact state counts as initialized.
                var census = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(LibraryActions.InspectSchLib(path, null, true, 0, int.MaxValue)))!.AsObject();
                var symbols = new System.Text.Json.Nodes.JsonArray();
                foreach (var node in census["components"]!.AsArray())
                {
                    var component = node!.AsObject();
                    var name = component["name"]!.GetValue<string>();
                    var blockers = new List<System.Text.Json.Nodes.JsonObject>();
                    var spec = LibraryStateActions.ProjectNativeSchSymbol(name, component, blockers);
                    symbols.Add(new System.Text.Json.Nodes.JsonObject { ["name"] = name, ["spec"] = blockers.Count == 0 ? spec : null });
                }
                var (initialized, found) = SchLibPlaceholderCore.Initialized(symbols);
                if (!initialized)
                    throw new ApiException(422, "LIBRARY_INITIALIZE_READBACK_MISMATCH", "Initialized SchLib holds more than Altium's default symbol.", new
                    {
                        readback,
                        symbols
                    });
                placeholder = found;
            }
            else
                using (var readbackJson = JsonDocument.Parse(JsonSerializer.Serialize(readback)))
                    if (readbackJson.RootElement.GetProperty("component_count").GetInt32() != 0)
                        throw new ApiException(422, "LIBRARY_INITIALIZE_READBACK_MISMATCH", $"Initialized {extension[1..]} is not empty.", readback);
            return new
            {
                status = "initialized",
                path,
                library_kind = extension[1..],
                template,
                backup,
                removed_component_count = removed,
                placeholder_component = placeholder,
                sha256 = HashFile(path),
                readback,
                authority = template is not null
                    ? $"atomic template copy plus typed {(schLib ? "ISch_Lib" : "IPCB_Library")} clear/safe-save/close/reopen"
                    : "DXP.IClient.OpenNewDocument(SCHLIB) + DoSafeChangeFileNameAndSave plus typed ISch_Lib clear/safe-save/close/reopen"
            };
        }
        catch (Exception initializeError)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            Exception? rollbackError = null;
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
                ClosePath(client, path);
                if (backup is not null)
                {
                    File.Copy(backup, path, true);
                    if (!HashFile(path).Equals(HashFile(backup), StringComparison.OrdinalIgnoreCase))
                        throw new IOException("restored hash mismatch");
                }
                else
                {
                    if (File.Exists(path))
                        File.Delete(path);
                    if (File.Exists(path))
                        throw new IOException("new library still exists after rollback");
                }
                reloaded &= priorDoc.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                priorDoc.Settle(client);
                rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception error) { rollbackError = error; }
            if (rollbackError is not null)
                throw new ApiException(500, "ROLLBACK_FAILED", "Library initialization failed and rollback could not be verified.", new
                {
                    backup,
                    initialize_error = initializeError.Message,
                    rollback_error = rollbackError.Message
                });
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // ROLLBACKSITES2
            throw new ApiException(422, "LIBRARY_INITIALIZE_ROLLED_BACK", "Library initialization failed; the original state was restored.", new
            {
                backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = rollbackVerified,
                reloaded,
                backup,
                error = initializeError.Message,
                initialize_code = (initializeError as ApiException)?.Code,
                initialize_details = (initializeError as ApiException)?.Details
            });
        }
    }

    private static int ClearPcbLib(IClient client, string path)
    {
        var document = IClientHelper.OpenDocument(client, "PCBLIB", path) ?? throw new ApiException(422, "PCBLIB_OPEN_FAILED", path);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var library = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path) ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", path);
        var components = Enumerable.Range(0, library.ComponentCount()).Select(index => PCB.IPCB_LibraryHelper.GetComponent(library, index)).Where(item => item is not null).Cast<PCB.IPCB_LibComponent>().ToArray();
        server.PreProcess();
        try
        {
            foreach (var component in components)
            {
                var remove = component;
                PCB.IPCB_LibraryHelper.RemoveComponent(library, ref remove);
            }
        }
        finally { server.PostProcess(); }
        document.SetModified(true);
        PcbPreSave.Clear(document);
        { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
        return components.Length;
    }

    /// <summary>A new SchLib made by Altium itself (no template file): OpenNewDocument plus a native save-as.</summary>
    private static void CreateNativeSchLib(IClient client, string path)
    {
        if (File.Exists(path))
            File.Delete(path);
        try { client.StartServer("SCH"); } catch (Exception) { /* already running; OpenNewDocument reports a real failure */ }
        var created = IClientHelper.OpenNewDocument(client, "SCHLIB", Path.GetFileName(path), path, false) ?? throw new ApiException(422, "SCHLIB_CREATE_FAILED", path);
        created.SetModified(true);
        PcbPreSave.Clear(created);
        if (!created.DoSafeChangeFileNameAndSave(path, ""))
            throw new ApiException(422, "SCHLIB_SAVE_REJECTED", path, new
            {
                native_filename = created.GetFileName()
            });
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
            throw new ApiException(422, "SCHLIB_SAVE_MISSING", path, new
            {
                native_filename = created.GetFileName()
            });
    }

    /// <summary>Remove every symbol through the typed ISch_Lib API (a new SchLib holds Altium's default symbol).</summary>
    private static int ClearSchLib(IClient client, string path)
    {
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCHLIB", path) ?? throw new ApiException(422, "SCHLIB_OPEN_FAILED", path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var library = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) as SCH.ISch_Lib ?? throw new ApiException(422, "SCHLIB_NATIVE_UNAVAILABLE", path);
        var components = new List<SCH.ISch_Component>();
        var iterator = SCH.ISch_LibHelper.SchLibIterator_Create(library) ?? throw new ApiException(422, "SCHLIB_ITERATOR_UNAVAILABLE", path);
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                if (value.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    components.Add((SCH.ISch_Component)value);
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(library, ref owned); }
        foreach (var component in components)
            library.RemoveSchComponent(component);
        using (Etch.ProviderData.EtchSelfWriteGuard.BeginSelfSave())
        {
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
        }
        Etch.ProviderData.EtchSelfWriteGuard.Note(path);
        return components.Count;
    }

    internal static object Plan(JsonElement parameters)
    {
        if (IsSchLib(parameters))
            return SchLibMutationActions.Plan(parameters);
        var request = Parse(parameters);
        var actual = HashFile(request.Path);
        if (!FileSha256.Matches(request.ExpectedSha256, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Library changed after inspection.", new
            {
                expected = request.ExpectedSha256,
                actual
            });
        var operations = request.Operations.Select((operation, index) => new
        {
            index,
            operation.Action,
            operation.Name,
            operation.TargetName,
            resource_type = "footprint",
            primitive_count = operation.Primitives.Length,
            destructive = operation.Action == "delete"
        }).ToArray();
        return new
        {
            status = "planned",
            path = request.Path,
            native_sha256 = actual,
            operation_count = operations.Length,
            operations,
            preserves_unmanaged_resources = true,
            requires_expected_sha256 = true,
            authority = "hash-bound managed-resource plan"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        var faultAfter = JsonFields.String(parameters, "fault_after");   // CLOSEAUDIT6: test-only rollback canary, SchLib only
        if (faultAfter is not null && !IsSchLib(parameters))
            throw new ApiException(400, "INVALID_FIELD_VALUE", "fault_after (test-only) applies to a .SchLib only.", new { field = "fault_after", value = faultAfter });
        if (IsSchLib(parameters))
            return SchLibMutationActions.Apply(client, parameters);
        using var profMutation = Prof.Span("library.mutation");
        JobPhases.Restart();
        var request = Parse(parameters);
        var actual = HashFile(request.Path);
        if (!FileSha256.Matches(request.ExpectedSha256, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Library changed after inspection.", new
            {
                expected = request.ExpectedSha256,
                actual
            });
        if (request.Operations.Any(operation => operation.Action == "delete") && !request.AllowDelete)
            throw new ApiException(409, "DELETE_NOT_CONFIRMED", "Delete operations require allow_delete=true.");
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, request.Path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open document
        var preexistingDocument = IClientHelper.GetDocumentByPath(client, request.Path);
        if (preexistingDocument is not null && preexistingDocument.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified PcbLib.", new
            {
                path = request.Path
            });
        var backupRoot = Path.Combine(Path.GetDirectoryName(request.Path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var backup = Path.Combine(backupRoot, Path.GetFileName(request.Path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(request.Path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(request.Path, backup); }
        JobPhases.Mark("mutation.hash_backup");
        var applied = new List<object>();
        PCB.IPCB_ServerInterface? server = null;
        PCB.IPCB_Library? nativeLibrary = null;
        var preprocessed = false;
        var phase = "load-native-library";
        try
        {
            if (PCB.GlobalVars.PCBServer is null)
                client.StartServer("PCB");
            server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable after native StartServer.");
            PCB.IPCB_Library library = LibraryActions.FindOrLoadPcbLibrary(server, request.Path)
                ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", "The target PcbLib is not available by its requested path.");
            nativeLibrary = library;
            JobPhases.Mark("mutation.load");
            var mutationBatchSize = preexistingDocument is null ? 8 : request.Operations.Length;
            var mutationBatches = request.Operations.Chunk(Math.Max(1, mutationBatchSize)).ToArray();
            object[] MutateBatch(PCB.IPCB_Library target, Operation[] batch, int batchIndex)
            {
                phase = $"capture-pad-seeds:{batchIndex + 1}/{mutationBatches.Length}";
                var profSeeds = Prof.Span("library.mutation.capture_seeds");
                var padSeeds = CapturePadSeeds(server, target);
                var viaSeeds = CaptureViaSeeds(server, target);
                profSeeds.Dispose();
                JobPhases.Mark("mutation.capture_seeds");
                var result = new List<object>();
                phase = $"mutate-native-library:{batchIndex + 1}/{mutationBatches.Length}";
                server.PreProcess();
                preprocessed = true;
                foreach (var operation in batch)
                {
                    phase = $"mutate-native-library:{batchIndex + 1}/{mutationBatches.Length}:{operation.Action}:{operation.Name}";
                    using (Prof.Span("library.mutation.operation"))
                        result.Add(ApplyOperation(server, target, operation, padSeeds, viaSeeds));
                }
                server.PostProcess();
                preprocessed = false;
                JobPhases.Mark("mutation.mutate");
                return result.ToArray();
            }
            for (var batchIndex = 0; batchIndex < mutationBatches.Length; batchIndex++)
            {
                var batch = mutationBatches[batchIndex];
                applied.AddRange(MutateBatch(library, batch, batchIndex));
                phase = $"save-native-library-batch:{batchIndex + 1}/{mutationBatches.Length}";
                using (Prof.Span("library.mutation.save"))
                    SaveLibrary(library, request.Path);
                JobPhases.Mark("mutation.save");
                AutomationModule.ReportActivity("library.apply.native-batch", "Saved bounded native PcbLib mutation batch", applied.Count, request.Operations.Length,
                    new
                    {
                        path = request.Path,
                        batch_index = batchIndex + 1,
                        batch_count = mutationBatches.Length,
                        batch_size = batch.Length,
                        restart_safe = false
                    });
                if (preexistingDocument is null && batchIndex + 1 < mutationBatches.Length)
                {
                    using var profRelease = Prof.Span("library.mutation.batch_release");
                    nativeLibrary = null;
                    library = null!;
                    // The collections before DestroyPCBLibrary drop the STA RCWs and always run. The pair after it only
                    // hands the managed heap back sooner; it runs under memory pressure only.
                    using (Prof.Span("library.mutation.batch_release.collect"))
                        LibraryActions.ReleaseComAndCollect();
                    using (Prof.Span("library.mutation.batch_release.destroy"))
                        LibraryActions.ReleasePcbLibrary(request.Path);
                    if (LibraryActions.UnderMemoryPressure())
                        using (Prof.Span("library.mutation.batch_release.collect"))
                            LibraryActions.ReleaseComAndCollect();
                    else
                        Prof.Count("library.mutation.batch_collect_skipped");
                    var privateBytes = Process.GetCurrentProcess().PrivateMemorySize64;
                    var ceiling = ServerConfig.Load().LifecycleMemoryCeilingBytes;
                    if (privateBytes > ceiling)
                        throw new ApiException(507, "MEMORY_BUDGET_EXCEEDED_DURING_APPLY", "Bounded PcbLib mutation exceeded the configured lifecycle memory ceiling before the next batch.",
                        new
                        {
                            actual = privateBytes,
                            maximum = ceiling,
                            completed_operations = applied.Count,
                            total_operations = request.Operations.Length,
                            batch_index = batchIndex + 1
                        });
                    phase = $"reload-native-library-batch:{batchIndex + 1}/{mutationBatches.Length}";
                    using var profReload = Prof.Span("library.mutation.batch_release.reload");
                    library = PCB.IPCB_ServerInterfaceHelper.LoadPCBLibraryFromFile(server, request.Path)
                        ?? throw new ApiException(500, "PCBLIB_REOPEN_FAILED", "Saved mutation batch did not reload through the native PCB server.", new
                        {
                            batch_index = batchIndex + 1
                        });
                    nativeLibrary = library;
                    JobPhases.Mark("mutation.batch_release");
                }
            }
            if (!File.Exists(request.Path))
                throw new ApiException(500, "PCBLIB_SAVE_FAILED", request.Path);
            phase = "reload-native-library";
            if (preexistingDocument is null)
            {
                nativeLibrary = null;
                library = null!;
                // Forced collections bound memory across batches; a one-batch apply skips them.
                var multiBatch = mutationBatches.Length > 1;
                if (multiBatch)
                    LibraryActions.ReleaseComAndCollect();
                LibraryActions.ReleasePcbLibrary(request.Path);
                if (multiBatch)
                    LibraryActions.ReleaseComAndCollect();
                var privateBytes = Process.GetCurrentProcess().PrivateMemorySize64;
                var ceiling = ServerConfig.Load().LifecycleMemoryCeilingBytes;
                if (privateBytes > ceiling)
                    throw new ApiException(507, "MEMORY_BUDGET_EXCEEDED_DURING_APPLY", "Bounded PcbLib mutation exceeded the configured lifecycle memory ceiling before readback.",
                    new
                    {
                        actual = privateBytes,
                        maximum = ceiling,
                        completed_operations = applied.Count,
                        total_operations = request.Operations.Length
                    });
            }
            JobPhases.Mark("mutation.release");
            var reopenedLibrary = PCB.IPCB_ServerInterfaceHelper.LoadPCBLibraryFromFile(server, request.Path)
                ?? throw new ApiException(500, "PCBLIB_REOPEN_FAILED", "Saved library did not reload through the native PCB server.", new
                {
                    backup
                });
            nativeLibrary = reopenedLibrary;
            // The save/reopen-verified object serves the readback inspections below.
            LibraryActions.RememberLoaded(request.Path, HashFile(request.Path), reopenedLibrary);
            JobPhases.Mark("mutation.reload");
            phase = "validate-native-readback";
            var readback = LibraryActions.Inspect(client, JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                path = request.Path,
                include_primitives = false
            })).RootElement);
            JobPhases.Mark("mutation.inspect_list");
            var changedOperations = request.Operations.Where(operation => operation.Action != "delete").ToArray();
            // Validate one changed footprint at a time and retain only a compact
            // result row.  Keeping every primitive-rich inspection object alive
            // made a full-library apply grow past the lifecycle memory ceiling
            // even though each individual readback was bounded.
            var changedReadback = new List<object>(changedOperations.Length);
            for (var index = 0; index < changedOperations.Length; index++)
            {
                var operation = changedOperations[index];
                var componentReadback = LibraryActions.Inspect(client, JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    path = request.Path,
                    component = operation.ResultName,
                    include_primitives = true,
                    page_offset = 0,
                    page_limit = 5000
                })).RootElement);
                ValidateFootprintReadback(operation, componentReadback);
                changedReadback.Add(new
                {
                    component = operation.ResultName,
                    primitive_count = operation.Primitives.Length,
                    validated = true
                });
                componentReadback = null!;
                if ((index + 1) % 8 == 0 || index + 1 == changedOperations.Length)
                {
                    LibraryActions.ReleaseComAndCollect();
                    var privateBytes = Process.GetCurrentProcess().PrivateMemorySize64;
                    var ceiling = ServerConfig.Load().LifecycleMemoryCeilingBytes;
                    if (privateBytes > ceiling)
                        throw new ApiException(507, "MEMORY_BUDGET_EXCEEDED_DURING_READBACK", "Streaming PcbLib validation exceeded the configured lifecycle memory ceiling.",
                        new
                        {
                            actual = privateBytes,
                            maximum = ceiling,
                            completed_operations = index + 1,
                            total_operations = changedOperations.Length
                        });
                    AutomationModule.ReportActivity("library.apply.native-readback", "Validated bounded native PcbLib readback", index + 1, changedOperations.Length,
                        new
                        {
                            path = request.Path,
                            restart_safe = false,
                            private_memory_bytes = privateBytes,
                            memory_ceiling_bytes = ceiling
                        });
                }
            }
            JobPhases.Mark("mutation.inspect_changed");
            var names = JsonDocument.Parse(JsonSerializer.Serialize(readback)).RootElement.GetProperty("components").EnumerateArray().Select(value => value.GetProperty("pattern").GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var operation in request.Operations)
                if (operation.Action == "delete" ? names.Contains(operation.Name) : !names.Contains(operation.ResultName))
                    throw new ApiException(422, "LIBRARY_READBACK_MISMATCH", operation.ResultName);
            var outputHash = HashFile(request.Path);
            // Retain the exact save/reopen-verified native object for a
            // hash-bound refresh handoff. Destroying it and immediately loading
            // the same path can make AD26 dereference its retired cache entry.
            LibraryActions.MarkVerifiedLoaded(request.Path, outputHash);
            nativeLibrary = null;
            JobPhases.Mark("mutation.finish");
            return new
            {
                status = "applied",
                path = request.Path,
                backup,
                input_sha256 = actual,
                output_sha256 = outputHash,
                applied,
                mutation_batch_size = mutationBatchSize,
                mutation_batch_count = mutationBatches.Length,
                readback,
                changed_readback = changedReadback,
                preserves_unmanaged_resources = true,
                authority = "AD26 typed IPCB_Library load/mutate/IPCB_LibraryLoaderSaver.SaveToFile/reload/streamed read-back; no document view or focus dependency"
            };
        }
        catch (Exception applyError)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            Exception? cleanupError = null;
            if (preprocessed && server is not null)
                try
                {
                    server.PostProcess();
                }
                catch (Exception error) { cleanupError = error; }
            try
            {
                if (nativeLibrary is not null)
                {
                    LibraryActions.ReleasePcbLibrary(request.Path);
                    nativeLibrary = null;
                }
                ClosePath(client, request.Path);
                File.Copy(backup, request.Path, true);
                var restored = HashFile(request.Path);
                if (!restored.Equals(actual, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
                reloaded &= priorDoc.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                priorDoc.Settle(client);
                rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
                if (cleanupError is not null)
                    throw new IOException("Altium transaction cleanup failed; restart is required.", cleanupError);
            }
            catch (Exception rollbackError)
            {
                throw new ApiException(500, "ROLLBACK_FAILED", "Library apply failed and rollback could not be verified.",
                    new
                    {
                        backup,
                        apply_error = applyError.Message,
                        rollback_error = rollbackError.Message
                    });
            }
            var applyCode = (applyError as ApiException)?.Code;
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // ROLLBACKSITES2
            throw new ApiException(422, "LIBRARY_APPLY_ROLLED_BACK",
                applyCode is null
                    ? "Library apply failed; the original file was restored."
                    : $"Library apply failed at {phase} with {applyCode} ({applyError.Message}); the original file was restored.",
                new
                {
                    backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                    rollback_verified = rollbackVerified,
                    reloaded,
                    phase,
                    backup,
                    error = applyError.Message,
                    exception = applyError.ToString(),
                    apply_code = (applyError as ApiException)?.Code,
                    apply_details = (applyError as ApiException)?.Details
                });
        }
    }

    private static void SaveLibrary(PCB.IPCB_Library library, string path)
    {
        var rawLibrary = (RT_PCB.IPCB_Library)library;
        var saver = rawLibrary.LibraryLoaderSaver_Create() ?? throw new ApiException(422, "PCBLIB_SAVER_UNAVAILABLE", path);
        try
        {
            if (!saver.SaveToFile(rawLibrary, path))
                throw new ApiException(500, "PCBLIB_SAVE_FAILED", path);
        }
        finally { rawLibrary.LibraryLoaderSaver_Destroy(ref saver); }
    }

    private const string ProviderPadSeedResource = "Etch.ProviderPadMaskSeeds.PcbLib";
    private const string ProviderPadSeedSha256 = "dae27acac62b339f0030dc5eed16dc1d2ead92f31f0076ec5b7ccab93e951966";

    private static IReadOnlyDictionary<PadSeedKey, PCB.IPCB_Pad> CapturePadSeeds(PCB.IPCB_ServerInterface server, PCB.IPCB_Library library)
    {
        var result = new Dictionary<PadSeedKey, PCB.IPCB_Pad>();
        void Capture(PCB.IPCB_Library source)
        {
            for (var componentIndex = 0; componentIndex < source.ComponentCount(); componentIndex++)
            {
                var component = PCB.IPCB_LibraryHelper.GetComponent(source, componentIndex);
                if (component is null)
                    continue;
                var group = (PCB.IPCB_Group)component;
                var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group);
                if (iterator is null)
                    continue;
                try
                {
                    iterator.SetState_FilterAll();
                    for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                    {
                        if (value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
                            continue;
                        var primitive2 = (PCB.IPCB_Primitive2)value;
                        var key = PadSeedKey.From(primitive2);
                        if (result.ContainsKey(key))
                            continue;
                        result.Add(key, PCB.IPCB_PrimitiveHelper.Replicate(value) as PCB.IPCB_Pad ?? throw new ApiException(422, "PAD_SEED_REPLICATE_FAILED", component.GetState_Pattern()));
                    }
                }
                finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
            }
        }
        Capture(library);
        var standardDisabled = new PadSeedKey(false, AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual"), 0, AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Rule"), 0);
        if (!result.ContainsKey(standardDisabled))
        {
            var assembly = typeof(LibraryMutationActions).Assembly;
            using var embedded = assembly.GetManifestResourceStream(ProviderPadSeedResource) ?? throw new ApiException(500, "PROVIDER_PAD_SEED_RESOURCE_MISSING", ProviderPadSeedResource);
            using var memory = new MemoryStream();
            embedded.CopyTo(memory);
            var bytes = memory.ToArray();
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!actual.Equals(ProviderPadSeedSha256, StringComparison.Ordinal))
                throw new ApiException(500, "PROVIDER_PAD_SEED_HASH_MISMATCH", "Embedded native pad seed failed its content hash.", new
                {
                    expected = ProviderPadSeedSha256,
                    actual
                });
            var root = Path.Combine(EtchPaths.ProgramDataProductRoot, "provider-assets");
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, ProviderPadSeedSha256 + ".PcbLib");
            if (!File.Exists(path) || !HashFile(path).Equals(ProviderPadSeedSha256, StringComparison.Ordinal))
            {
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, path, true);
            }
            var provider = PCB.IPCB_ServerInterfaceHelper.LoadPCBLibraryFromFile(server, path) ?? throw new ApiException(500, "PROVIDER_PAD_SEED_LOAD_FAILED", path);
            // Replicate retains lazy native pad-template/cache references until
            // the replica is registered. Keep this tiny provider library loaded
            // for the Altium session; releasing it here creates a use-after-free
            // that may surface only on the later save/reopen inspection.
            Capture(provider);
            if (!result.ContainsKey(standardDisabled))
                throw new ApiException(500, "PROVIDER_PAD_SEED_STATE_MISSING", "Embedded native pad seed does not expose the promised UsePaste=false state.");
        }
        return result;
    }

    private static IReadOnlyDictionary<ViaSeedKey, PCB.IPCB_Via> CaptureViaSeeds(PCB.IPCB_ServerInterface server, PCB.IPCB_Library library)
    {
        var result = new Dictionary<ViaSeedKey, PCB.IPCB_Via>();
        void Capture(PCB.IPCB_Library source)
        {
            for (var componentIndex = 0; componentIndex < source.ComponentCount(); componentIndex++)
            {
                var component = PCB.IPCB_LibraryHelper.GetComponent(source, componentIndex);
                if (component is null)
                    continue;
                var group = (PCB.IPCB_Group)component;
                var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group);
                if (iterator is null)
                    continue;
                try
                {
                    iterator.SetState_FilterAll();
                    for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                    {
                        if (value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject"))
                            continue;
                        var via = (PCB.IPCB_Via)value;
                        var key = ViaSeedKey.From(via);
                        if (result.ContainsKey(key))
                            continue;
                        result.Add(key, PCB.IPCB_PrimitiveHelper.Replicate(value) as PCB.IPCB_Via ?? throw new ApiException(422, "VIA_SEED_REPLICATE_FAILED", component.GetState_Pattern()));
                    }
                }
                finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
            }
        }
        Capture(library);
        var required = new ViaSeedKey(false, AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask"), 0, AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual"), 25000, true, true, false);
        if (!result.ContainsKey(required) && SynthesizeViaSeed(server, required) is { } synthesized)
            result.Add(required, synthesized);
        // No seed library exists any more: an Altium that does not publish the factory via cache cannot take this state.
        if (!result.ContainsKey(required))
            throw new ApiException(500, "PROVIDER_VIA_SEED_SYNTHESIS_FAILED", "This Altium does not accept the native via mask/tenting seed (factory via cache); the via state cannot be written.");
        return result;
    }

    /// <summary>The via mask/tenting seed made in memory. A factory via that no component owns yet publishes
    /// IPCB_Via.Cache: the manual solder-mask expansion goes there first, then the modes, the paste flag and tenting
    /// (a mode change rebuilds the projected fields). Null when this Altium refuses any step or the state does not
    /// read back exactly; the caller then refuses the step (PROVIDER_VIA_SEED_SYNTHESIS_FAILED).</summary>
    private static PCB.IPCB_Via? SynthesizeViaSeed(PCB.IPCB_ServerInterface server, ViaSeedKey required)
    {
        try
        {
            if (PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("eViaObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) is not PCB.IPCB_Via via)
                return null;
            via.SetState_Size(240000);
            via.SetState_HoleSize(120000);
            var cache = PCB.IPCB_ViaHelper.GetState_Cache(via);
            cache.SolderMaskExpansion = required.SolderExpansion;
            cache.SolderMaskExpansionValid = AltiumEnum.Value<PCB.TCacheState>("eCacheManual");
            cache.PasteMaskExpansion = required.PasteExpansion;
            cache.PasteMaskExpansionValid = AltiumEnum.Value<PCB.TCacheState>("eCacheInvalid");
            PCB.IPCB_ViaHelper.SetState_Cache(via, cache);
            var primitive2 = (PCB.IPCB_Primitive2)via;
            primitive2.SetState_PasteMaskExpansionMode((int)required.PasteMode);
            primitive2.SetState_SolderMaskExpansionMode((int)required.SolderMode);
            primitive2.SetState_PasteMaskEnabled(required.PasteEnabled);
            via.SetState_SolderMaskExpansionFromHoleEdge(required.SolderFromHoleEdge);
            via.SetState_IsTenting_Top(required.TentingTop);
            via.SetState_IsTenting_Bottom(required.TentingBottom);
            if (ViaSeedKey.From(via) != required)
                return null;
            JobPhases.Count("library.via_seed.synthesized");
            return via;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private static object ApplyOperation(PCB.IPCB_ServerInterface server, PCB.IPCB_Library library, Operation operation, IReadOnlyDictionary<PadSeedKey, PCB.IPCB_Pad> padSeeds, IReadOnlyDictionary<ViaSeedKey, PCB.IPCB_Via> viaSeeds)
    {
        var existing = PCB.IPCB_LibraryHelper.GetComponentByName(library, operation.Name);
        if (operation.Action == "create" && existing is not null)
            throw new ApiException(409, "RESOURCE_EXISTS", operation.Name);
        if (operation.Action == "update" && operation.DescriptionOnly)
        {
            if (existing is null)
                throw new ApiException(404, "RESOURCE_NOT_FOUND", operation.Name);
            existing.SetState_Description(operation.Description);
            ComponentKinds.Apply(existing, operation.ComponentKind);
            return new
            {
                operation.Action,
                operation.Name,
                primitive_count = operation.Primitives.Length,
                description_only = true
            };
        }
        if (operation.Action == "update")
        {
            if (existing is null)
                throw new ApiException(404, "RESOURCE_NOT_FOUND", operation.Name);
            // AD26 can retain the removed component record when a new component
            // with the same Pattern is registered in the same save cycle. The
            // native editor then exposes both primitive sets under one name,
            // even though an immediate cached readback sees only the new set.
            // Replace the registered component's complete primitive collection
            // in place so update is truly set-replacement and cannot append.
            var group = (PCB.IPCB_Group)existing;
            var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group)
                ?? throw new ApiException(422, "PCB_COMPONENT_ITERATOR_UNAVAILABLE", operation.Name);
            var stale = new List<PCB.IPCB_Primitive>();
            try
            {
                iterator.SetState_FilterAll();
                for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null;
                    primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                    stale.Add(primitive);
            }
            finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
            foreach (var primitive in stale)
                existing.RemovePCBObject(primitive);
            existing.SetState_Pattern(operation.ResultName);
            existing.SetState_Description(operation.Description);
            ComponentKinds.Apply(existing, operation.ComponentKind);
            var replacements = new List<(PCB.IPCB_Primitive Primitive, JsonElement Spec)>();
            foreach (var primitiveSpec in operation.Primitives)
            {
                var primitive = CreatePrimitive(server, primitiveSpec, padSeeds, viaSeeds);
                existing.AddPCBObject(primitive);
                replacements.Add((primitive, primitiveSpec));
            }
            foreach (var replacement in replacements)
            {
                ApplyOwnedState(replacement.Primitive, replacement.Spec);
                ApplyOwnedCustomShapes(server, replacement.Primitive, replacement.Spec);
            }
            return new
            {
                operation.Action,
                source_name = operation.Name,
                name = operation.ResultName,
                primitive_count = operation.Primitives.Length,
                replaced_primitive_count = stale.Count,
                mutation_mode = "registered-component-primitive-set-replacement"
            };
        }
        if (operation.Action == "delete")
        {
            if (existing is null)
                throw new ApiException(404, "RESOURCE_NOT_FOUND", operation.Name);
            var remove = existing;
            PCB.IPCB_LibraryHelper.RemoveComponent(library, ref remove);
            return new
            {
                operation.Action,
                operation.Name,
                primitive_count = 0
            };
        }
        var component = PCB.IPCB_ServerInterfaceHelper.CreatePCBLibComp(server)
            ?? throw new ApiException(422, "FOOTPRINT_CREATE_FAILED", operation.Name);
        component.SetState_Pattern(operation.ResultName);
        component.SetState_Description(operation.Description);
        ComponentKinds.Apply(component, operation.ComponentKind);
        var createdPrimitives = new List<(PCB.IPCB_Primitive Primitive, JsonElement Spec)>();
        foreach (var primitiveSpec in operation.Primitives)
        {
            var primitive = CreatePrimitive(server, primitiveSpec, padSeeds, viaSeeds);
            component.AddPCBObject(primitive);
            createdPrimitives.Add((primitive, primitiveSpec));
        }
        if (!PCB.IPCB_LibraryHelper.RegisterComponent(library, component))
            throw new ApiException(422, "FOOTPRINT_REGISTER_FAILED", operation.ResultName);
        // Revalidate serializer-owned fields after registration. Writers run
        // before registration inside each primitive's modify scope so Altium's
        // cache rebuild cannot discard them.
        foreach (var created in createdPrimitives)
        {
        {
            ApplyOwnedState(created.Primitive, created.Spec);
            ApplyOwnedCustomShapes(server, created.Primitive, created.Spec);
        }
        }
        return new
        {
            operation.Action,
            source_name = operation.Name,
            name = operation.ResultName,
            primitive_count = operation.Primitives.Length
        };
    }

    private static PCB.IPCB_Primitive CreatePrimitive(PCB.IPCB_ServerInterface server, JsonElement item, IReadOnlyDictionary<PadSeedKey, PCB.IPCB_Pad> padSeeds, IReadOnlyDictionary<ViaSeedKey, PCB.IPCB_Via> viaSeeds)
    {
        var kind = RequiredString(item, "kind").ToLowerInvariant();
        ValidatePrimitiveSpec(kind, item);
        var objectId = kind switch
        {
            "pad" => AltiumEnum.Value<PCB.TObjectId>("ePadObject"),
            "via" => AltiumEnum.Value<PCB.TObjectId>("eViaObject"),
            "track" => AltiumEnum.Value<PCB.TObjectId>("eTrackObject"),
            "arc" => AltiumEnum.Value<PCB.TObjectId>("eArcObject"),
            "fill" => AltiumEnum.Value<PCB.TObjectId>("eFillObject"),
            "text" => AltiumEnum.Value<PCB.TObjectId>("eTextObject"),
            "region" => AltiumEnum.Value<PCB.TObjectId>("eRegionObject"),
            "component-body" => AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"),
            _ => throw new ApiException(400, "UNSUPPORTED_LIBRARY_PRIMITIVE", kind)
        };
        PCB.IPCB_Primitive? primitive = null;
        var seededPadState = false;
        if (kind == "pad")
        {
            var key = PadSeedKey.From(item);
            if (key.RequiresSeed)
            {
                var exact = padSeeds.TryGetValue(key, out var seed);
                if (!exact)
                {
                    // UsePaste and NoMask are serializer/template state that AD26
                    // cannot synthesize reliably on a factory pad.  Manual/rule
                    // modes and their numeric cache values are ordinary projected
                    // fields, however.  Preserve the opaque state from a native
                    // seed and project the writable fields before registration.
                    seed = padSeeds.Where(candidate => candidate.Key.HasCompatibleOpaqueState(key))
                        .OrderBy(candidate => candidate.Key.DistanceFrom(key))
                        .Select(candidate => candidate.Value).FirstOrDefault();
                }
                if (seed is null)
                    throw new ApiException(422, "PCBLIB_PAD_STATE_SEED_REQUIRED",
                    "AD26 exposes pad expansion caches but not the serialized UsePaste/no-mask pad-template fields; a native seed with compatible opaque state is required.",
                    new
                    {
                        key.PasteEnabled,
                        paste_mode = (int)key.PasteMode,
                        key.PasteExpansion,
                        solder_mode = (int)key.SolderMode,
                        key.SolderExpansion
                    });
                primitive = PCB.IPCB_PrimitiveHelper.Replicate((PCB.IPCB_Primitive)seed);
                seededPadState = true;
                if (!exact)
                    seededPadState = false;
            }
        }
        else if (kind == "via")
        {
            var key = ViaSeedKey.From(item);
            if (key.RequiresSeed)
            {
                if (!viaSeeds.TryGetValue(key, out var seed))
                    throw new ApiException(422, "PCBLIB_VIA_STATE_SEED_REQUIRED",
                    "AD26 does not publish IPCB_Via.Cache on factory, component-owned, or registered writer vias; an exact native serializer seed is required.",
                    new
                    {
                        key.PasteEnabled,
                        paste_mode = (int)key.PasteMode,
                        key.PasteExpansion,
                        solder_mode = (int)key.SolderMode,
                        key.SolderExpansion,
                        key.TentingTop,
                        key.TentingBottom,
                        key.SolderFromHoleEdge
                    });
                primitive = PCB.IPCB_PrimitiveHelper.Replicate((PCB.IPCB_Primitive)seed);
            }
        }
        primitive ??= PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, objectId, AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default"));
        if (primitive is null)
            throw new ApiException(422, "PRIMITIVE_CREATE_FAILED", kind);
        primitive.SetState_Layer(Layer(JsonFields.String(item, "layer")));
        switch (kind)
        {
            case "pad":
                var pad = (PCB.IPCB_Pad)primitive;
                pad.SetState_Name(RequiredString(item, "designator"));
                pad.SetState_XLocation(Int(item, "x_internal"));
                pad.SetState_YLocation(Int(item, "y_internal"));
                // Establish the owning pad-stack representation before any
                // size, shape, or corner fields. Switching Simple->LocalStack
                // afterwards rebuilds mid/bottom cache entries from defaults.
                if (item.TryGetProperty("pad_mode", out _))
                    pad.SetState_Mode(JsonFields.Int(item, "pad_mode"));
                pad.SetState_TopXSize(Int(item, "x_size_internal"));
                pad.SetState_TopYSize(Int(item, "y_size_internal"));
                pad.SetState_MidXSize(Int(item, "mid_x_size_internal", Int(item, "x_size_internal")));
                pad.SetState_MidYSize(Int(item, "mid_y_size_internal", Int(item, "y_size_internal")));
                pad.SetState_BotXSize(Int(item, "bottom_x_size_internal", Int(item, "x_size_internal")));
                pad.SetState_BotYSize(Int(item, "bottom_y_size_internal", Int(item, "y_size_internal")));
                pad.SetState_HoleSize(Int(item, "hole_size_internal", 0));
                pad.SetState_Rotation(NormalizeAngle(AngleDegrees(item, "rotation")));
                var shape = (int)Shape(JsonFields.String(item, "shape"));
                pad.SetState_TopShape((int)Shape(JsonFields.String(item, "top_shape", JsonFields.String(item, "shape"))));
                pad.SetState_MidShape((int)Shape(JsonFields.String(item, "mid_shape", JsonFields.String(item, "shape"))));
                pad.SetState_BotShape((int)Shape(JsonFields.String(item, "bottom_shape", JsonFields.String(item, "shape"))));
                if (item.TryGetProperty("plated", out _))
                    pad.SetState_Plated(JsonFields.Bool(item, "plated", true));
                if (item.TryGetProperty("hole_width_internal", out _))
                    pad.SetState_HoleWidth(JsonFields.Int(item, "hole_width_internal"));
                if (item.TryGetProperty("hole_type", out _))
                    pad.SetState_HoleType(JsonFields.Int(item, "hole_type"));
                if (item.TryGetProperty("drill_type", out _))
                    pad.SetState_DrillType(JsonFields.Int(item, "drill_type"));
                if (item.TryGetProperty("hole_rotation_deg", out _))
                    pad.SetState_HoleRotation(NormalizeAngle(Finite(item, "hole_rotation_deg")));
                if (item.TryGetProperty("hole_positive_tolerance_internal", out _))
                    pad.SetState_HolePositiveTolerance(JsonFields.Int(item, "hole_positive_tolerance_internal"));
                if (item.TryGetProperty("hole_negative_tolerance_internal", out _))
                    pad.SetState_HoleNegativeTolerance(JsonFields.Int(item, "hole_negative_tolerance_internal"));
                if (item.TryGetProperty("jumper_id", out _))
                    pad.SetState_JumperID(JsonFields.Int(item, "jumper_id"));
                if (item.TryGetProperty("solder_mask_expansion_from_hole_edge", out _))
                    pad.SetState_SolderMaskExpansionFromHoleEdge(JsonFields.Bool(item, "solder_mask_expansion_from_hole_edge", false));
                break;
            case "via":
                var via = (PCB.IPCB_Via)primitive;
                via.SetState_XLocation(Int(item, "x_internal"));
                via.SetState_YLocation(Int(item, "y_internal"));
                via.SetState_Size(Int(item, "size_internal"));
                via.SetState_HoleSize(Int(item, "hole_size_internal"));
                via.SetState_Mode(JsonFields.Int(item, "mode", 0));
                PCB.IPCB_ViaHelper.SetState_LowLayer(via, new PCB.V7_LayerBase { ID = unchecked((uint)JsonFields.Int(item, "low_layer_id")) });
                PCB.IPCB_ViaHelper.SetState_HighLayer(via, new PCB.V7_LayerBase { ID = unchecked((uint)JsonFields.Int(item, "high_layer_id")) });
                if (item.TryGetProperty("hole_positive_tolerance_internal", out _))
                    via.SetState_HolePositiveTolerance(JsonFields.Int(item, "hole_positive_tolerance_internal"));
                if (item.TryGetProperty("hole_negative_tolerance_internal", out _))
                    via.SetState_HoleNegativeTolerance(JsonFields.Int(item, "hole_negative_tolerance_internal"));
                if (item.TryGetProperty("solder_mask_expansion_from_hole_edge", out _))
                    via.SetState_SolderMaskExpansionFromHoleEdge(JsonFields.Bool(item, "solder_mask_expansion_from_hole_edge", false));
                break;
            case "track":
                var track = (PCB.IPCB_Track)primitive;
                track.SetState_X1(Int(item, "x1_internal"));
                track.SetState_Y1(Int(item, "y1_internal"));
                track.SetState_X2(Int(item, "x2_internal"));
                track.SetState_Y2(Int(item, "y2_internal"));
                track.SetState_Width(Int(item, "width_internal"));
                break;
            case "arc":
                var arc = (PCB.IPCB_Arc)primitive;
                arc.SetState_CenterX(Int(item, "center_x_internal"));
                arc.SetState_CenterY(Int(item, "center_y_internal"));
                arc.SetState_Radius(Int(item, "radius_internal"));
                arc.SetState_LineWidth(Int(item, "width_internal"));
                arc.SetState_StartAngle(AngleDegrees(item, "start", 0));
                arc.SetState_EndAngle(AngleDegrees(item, "end", 360));
                break;
            case "fill":
                var fill = (PCB.IPCB_Fill)primitive;
                var fillWidth = Int(item, "width_internal");
                var fillLength = Int(item, "length_internal");
                var fillX = Int(item, "location_x_internal");
                var fillY = Int(item, "location_y_internal");
                var fillRectangle = (PCB.IPCB_RectangularPrimitive)fill;
                // AD26 derives a fill's center from its corner coordinates.  The
                // X/Y location setters alone do not survive a PcbLib save/reopen.
                // For odd dimensions, place the extra unit away from zero:
                // native center derivation truncates signed integer division
                // toward zero, so a symmetric positive-only remainder shifts a
                // negative center by one native unit.
                var xBounds = BoundsForCenter(fillX, fillLength);
                var yBounds = BoundsForCenter(fillY, fillWidth);
                fillRectangle.SetState_X1Location(xBounds.Low);
                fillRectangle.SetState_Y1Location(yBounds.Low);
                fillRectangle.SetState_X2Location(xBounds.High);
                fillRectangle.SetState_Y2Location(yBounds.High);
                fillRectangle.SetState_Rotation(NormalizeAngle(AngleDegrees(item, "rotation")));
                break;
            case "text":
                var text = (PCB.IPCB_Text)primitive;
                text.SetState_UnderlyingString(RequiredString(item, "text"));
                text.SetState_Size(Int(item, "size_internal"));
                text.SetState_Width(Int(item, "width_internal"));
                var rectangle = (PCB.IPCB_RectangularPrimitive)text;
                rectangle.SetState_XLocation(Int(item, "x_internal", 0));
                rectangle.SetState_YLocation(Int(item, "y_internal", 0));
                rectangle.SetState_Rotation(NormalizeAngle(AngleDegrees(item, "rotation")));
                if (item.TryGetProperty("font_name", out _))
                    text.SetState_FontName(JsonFields.String(item, "font_name")!);
                if (item.TryGetProperty("mirror", out _))
                    text.SetState_Mirror(JsonFields.Bool(item, "mirror", false));
                if (item.TryGetProperty("bold", out _))
                    text.SetState_Bold(JsonFields.Bool(item, "bold", false));
                if (item.TryGetProperty("italic", out _))
                    text.SetState_Italic(JsonFields.Bool(item, "italic", false));
                if (item.TryGetProperty("multiline", out _))
                    text.SetState_Multiline(JsonFields.Bool(item, "multiline", false));
                if (item.TryGetProperty("use_ttf", out _))
                    text.SetState_UseTTFonts(JsonFields.Bool(item, "use_ttf", false));
                if (item.TryGetProperty("inverted", out _))
                    text.SetState_Inverted(JsonFields.Bool(item, "inverted", false));
                if (item.TryGetProperty("font_id", out _))
                    text.SetState_FontID((short)JsonFields.Int(item, "font_id"));
                if (item.TryGetProperty("inverted_border_internal", out _))
                    text.SetState_InvertedTTTextBorder(JsonFields.Int(item, "inverted_border_internal"));
                if (item.TryGetProperty("charset", out _))
                    text.SetState_CharSet((byte)JsonFields.Int(item, "charset"));
                if (item.TryGetProperty("ttf_text_width_internal", out _))
                    text.SetState_TTFTextWidth(JsonFields.Int(item, "ttf_text_width_internal"));
                if (item.TryGetProperty("ttf_text_height_internal", out _))
                    text.SetState_TTFTextHeight(JsonFields.Int(item, "ttf_text_height_internal"));
                if (item.TryGetProperty("inverted_rect_width_internal", out _))
                    text.SetState_InvRectWidth(JsonFields.Int(item, "inverted_rect_width_internal"));
                if (item.TryGetProperty("inverted_rect_height_internal", out _))
                    text.SetState_InvRectHeight(JsonFields.Int(item, "inverted_rect_height_internal"));
                if (item.TryGetProperty("use_inverted_rectangle", out _))
                    text.SetState_UseInvertedRectangle(JsonFields.Bool(item, "use_inverted_rectangle", false));
                if (item.TryGetProperty("ttf_offset_internal", out _))
                    text.SetState_TTFOffsetFromInvertedRect(JsonFields.Int(item, "ttf_offset_internal"));
                if (item.TryGetProperty("multiline_height_internal", out _))
                    text.SetState_MultilineTextHeight(JsonFields.Int(item, "multiline_height_internal"));
                if (item.TryGetProperty("multiline_width_internal", out _))
                    text.SetState_MultilineTextWidth(JsonFields.Int(item, "multiline_width_internal"));
                break;
            case "region":
                ConfigureRegion(server, (PCB.IPCB_Region)primitive, item);
                break;
            case "component-body":
                var body = (PCB.IPCB_ComponentBody)primitive;
                var modelPath = ServerConfig.Load().RequireAllowedPath(RequiredString(item, "model_path"));
                if (!File.Exists(modelPath))
                    throw new ApiException(404, "MODEL_NOT_FOUND", modelPath);
                var importedModel = PCB.IPCB_ComponentBodyHelper.ModelFactory_FromFilename(body, modelPath, false)
                    ?? throw new ApiException(422, "STEP_MODEL_LOAD_FAILED", modelPath);
                PCB.IPCB_ComponentBodyHelper.SetModel(body, importedModel);
                // SetModel adopts/clones the factory result.  Mutating the
                // detached factory object is accepted but discarded.  Apply
                // transforms to the body-owned model, then synchronize body
                // state, matching the proven model-transform editor path.
                var model = PCB.IPCB_ComponentBodyHelper.GetModel(body)
                    ?? throw new ApiException(422, "COMPONENT_BODY_MODEL_UNAVAILABLE", modelPath);
                if (item.TryGetProperty("model_origin_internal", out var origin) && origin.ValueKind == JsonValueKind.Array && origin.GetArrayLength() == 2)
                    PCB.IPCB_ModelHelper.SetOrigin(model, new PCB.CoordPoint { X = origin[0].GetInt32(), Y = origin[1].GetInt32() });
                if (item.TryGetProperty("model_rotation", out var rotations) && rotations.ValueKind == JsonValueKind.Array && rotations.GetArrayLength() == 3)
                    model.SetState(Finite(rotations[0]), Finite(rotations[1]), Finite(rotations[2]), JsonFields.Int(item, "model_dz_internal", 0));
                // Canonical provider input requires planar=0; AD folds any
                // nonzero planar value into model Z on serialization.
                if (item.TryGetProperty("model_planar_rotation", out _))
                    model.SetRotation(Finite(item, "model_planar_rotation"));
                if (item.TryGetProperty("embedded", out _))
                    model.SetEmbed(JsonFields.Bool(item, "embedded", true));
                body.SetState_FromModel();
                body.SetStandoffHeight(Int(item, "standoff_height_internal", 0));
                if (item.TryGetProperty("overall_height_internal", out _))
                    body.SetOverallHeight(JsonFields.Int(item, "overall_height_internal"));
                if (item.TryGetProperty("projection", out _))
                    body.SetBodyProjection(JsonFields.Int(item, "projection"));
                if (item.TryGetProperty("opacity", out _))
                    body.SetBodyOpacity3D((float)Finite(item, "opacity"));
                if (item.TryGetProperty("override_color", out _))
                    body.SetOverrideColor(JsonFields.Bool(item, "override_color", false));
                if (item.TryGetProperty("color_3d", out _))
                    body.SetBodyColor3D((uint)JsonFields.Int(item, "color_3d"));
                break;
        }
        if (item.TryGetProperty("keepout", out _))
            primitive.SetState_IsKeepout(JsonFields.Bool(item, "keepout", false));
        if (item.TryGetProperty("locked", out _))
            primitive.SetState_Moveable(!JsonFields.Bool(item, "locked", false));
        if (item.TryGetProperty("union_index", out _))
            primitive.SetState_UnionIndex(JsonFields.Int(item, "union_index"));
        if (item.TryGetProperty("enabled", out _))
            primitive.SetState_Enabled(JsonFields.Bool(item, "enabled", true));
        if (item.TryGetProperty("tenting_top", out _))
            primitive.SetState_IsTenting_Top(JsonFields.Bool(item, "tenting_top", false));
        if (item.TryGetProperty("tenting_bottom", out _))
            primitive.SetState_IsTenting_Bottom(JsonFields.Bool(item, "tenting_bottom", false));
        if (item.TryGetProperty("testpoint_top", out _))
            primitive.SetState_IsTestPoint_Top(JsonFields.Bool(item, "testpoint_top", false));
        if (item.TryGetProperty("testpoint_bottom", out _))
            primitive.SetState_IsTestPoint_Bottom(JsonFields.Bool(item, "testpoint_bottom", false));
        if (item.TryGetProperty("assembly_testpoint_top", out _))
            primitive.SetState_IsAssyTestPoint_Top(JsonFields.Bool(item, "assembly_testpoint_top", false));
        if (item.TryGetProperty("assembly_testpoint_bottom", out _))
            primitive.SetState_IsAssyTestPoint_Bottom(JsonFields.Bool(item, "assembly_testpoint_bottom", false));
        // Rounded stack state is writable while the pad is a factory object or
        // component-owned, but AD can reject the same RT setter after the
        // component is registered in an IPCB_Library.  Write it in the proven
        // pre-registration phase; ApplyOwnedState verifies it survived.
        if (AltiumCast.Pcb<PCB.IPCB_Pad>(primitive, "ePadObject") is { } roundedPad && item.TryGetProperty("corner_radius_internal", out _))
            WriteRoundedCorner(roundedPad, item);
        if (AltiumCast.Pcb<PCB.IPCB_Pad>(primitive, "ePadObject") is { } stackPad && HasPadStackDetail(item))
            WritePadStack(stackPad, item);
        if (!seededPadState && AltiumCast.Pcb<PCB.IPCB_Pad>(primitive, "ePadObject") is { } maskPad && PadSeedKey.From(item).RequiresCacheWrite)
            WritePadMaskState(maskPad, item);
        if (item.TryGetProperty("paste_mask_enabled", out _) && !AltiumCast.IsPcb(primitive, "ePadObject"))
            ((PCB.IPCB_Primitive2)primitive).SetState_PasteMaskEnabled(JsonFields.Bool(item, "paste_mask_enabled", true));
        if (item.TryGetProperty("unique_id", out _))
            primitive.SetState_UniqueID(JsonFields.String(item, "unique_id")!);
        return primitive;
    }

    private static void ApplyOwnedState(PCB.IPCB_Primitive primitive, JsonElement item)
    {
        var primitive2 = (PCB.IPCB_Primitive2)primitive;
        var isPad = AltiumCast.IsPcb(primitive, "ePadObject");
        var usesMaskCache = isPad || AltiumCast.IsPcb(primitive, "eViaObject");
        if (AltiumCast.Pcb<PCB.IPCB_Pad>(primitive, "ePadObject") is { } pad && item.TryGetProperty("corner_radius_internal", out _))
        {
            var corner = JsonFields.Int(item, "corner_radius_internal");
            var smaller = Math.Min(Int(item, "x_size_internal"), Int(item, "y_size_internal"));
            var percentage = (int)Math.Round(200.0 * corner / smaller, MidpointRounding.AwayFromZero);
            if (percentage is < 0 or > 100)
                throw new ApiException(400, "INVALID_PAD_CORNER_RADIUS", "Rounded-rectangle corner radius exceeds half the smaller pad dimension.", new
                {
                    corner_radius_internal = corner,
                    smaller_dimension_internal = smaller
                });
            var pad2 = (PCB.IPCB_Pad2)pad;
            var layer = PCB.IPCB_PrimitiveHelper.GetState_V7Layer(pad);
            var actual = PCB.IPCB_Pad2Helper.GetState_CornerRadiusOnLayer(pad2, layer);
            if (actual != corner)
                throw new ApiException(422, "PCBLIB_PROPERTY_WRITE_MISMATCH", "Rounded-rectangle corner radius did not survive post-registration typed readback.", new
                {
                    expected_corner_radius_internal = corner,
                    actual_corner_radius_internal = actual,
                    percentage,
                    layer = layer.ToString()
                });
        }
        bool? expectedPasteEnabled = null;
        if (item.TryGetProperty("paste_mask_enabled", out _))
        {
            expectedPasteEnabled = JsonFields.Bool(item, "paste_mask_enabled", true);
            // Pad mode registration rebuilds UsePaste to true.  Reassert only
            // this owner-governed flag after registration, after all mask
            // modes and serializer-cache values are already stable.
            if (primitive2.GetState_PasteMaskEnabled() != expectedPasteEnabled.Value)
            {
                if (usesMaskCache)
                    primitive.BeginModify();
                try
                {
                    primitive2.SetState_PasteMaskEnabled(expectedPasteEnabled.Value);
                }
                finally { if (usesMaskCache) primitive.EndModify(); }
            }
        }
        PCB.TMaskExpansionMode? expectedPasteMode = null, expectedSolderMode = null;
        int? expectedPasteExpansion = null, expectedSolderExpansion = null;
        if (item.TryGetProperty("paste_mask_expansion_mode", out _))
            expectedPasteMode = MaskExpansionMode(JsonFields.String(item, "paste_mask_expansion_mode"));
        if (item.TryGetProperty("paste_mask_expansion_internal", out _))
        {
            var pasteExpansionValue = JsonFields.Int(item, "paste_mask_expansion_internal");
            expectedPasteExpansion = pasteExpansionValue;
            if (!usesMaskCache && primitive2.GetState_PasteMaskExpansion() != pasteExpansionValue)
                primitive2.SetState_PasteMaskExpansion(pasteExpansionValue);
        }
        if (item.TryGetProperty("solder_mask_expansion_mode", out _))
            expectedSolderMode = MaskExpansionMode(JsonFields.String(item, "solder_mask_expansion_mode"));
        if (item.TryGetProperty("solder_mask_expansion_internal", out _))
        {
            var solderExpansionValue = JsonFields.Int(item, "solder_mask_expansion_internal");
            expectedSolderExpansion = solderExpansionValue;
            if (!usesMaskCache && primitive2.GetState_SolderMaskExpansion() != solderExpansionValue)
                primitive2.SetState_SolderMaskExpansion(solderExpansionValue);
        }
        // The numeric expansion setters implicitly switch Altium's mode.  Apply
        // explicit modes last so rule/manual/no-mask survives exact readback.
        if (!usesMaskCache && expectedPasteMode.HasValue && PCB.IPCB_Primitive2Helper.GetState_PasteMaskExpansionMode(primitive2) != expectedPasteMode.Value)
            PCB.IPCB_Primitive2Helper.SetState_PasteMaskExpansionMode(primitive2, expectedPasteMode.Value);
        if (!usesMaskCache && expectedSolderMode.HasValue && PCB.IPCB_Primitive2Helper.GetState_SolderMaskExpansionMode(primitive2) != expectedSolderMode.Value)
            PCB.IPCB_Primitive2Helper.SetState_SolderMaskExpansionMode(primitive2, expectedSolderMode.Value);
        var actualPasteMode = PCB.IPCB_Primitive2Helper.GetState_PasteMaskExpansionMode(primitive2);
        var actualPasteExpansion = primitive2.GetState_PasteMaskExpansion();
        var actualSolderMode = PCB.IPCB_Primitive2Helper.GetState_SolderMaskExpansionMode(primitive2);
        var actualSolderExpansion = primitive2.GetState_SolderMaskExpansion();
        var actualPasteEnabled = primitive2.GetState_PasteMaskEnabled();
        if ((expectedPasteEnabled.HasValue && expectedPasteEnabled != actualPasteEnabled) || (expectedPasteMode.HasValue && expectedPasteMode != actualPasteMode) || (expectedPasteExpansion.HasValue && !item.TryGetProperty("paste_mask_percent", out _) && expectedPasteExpansion != actualPasteExpansion) ||
           (expectedSolderMode.HasValue && expectedSolderMode != actualSolderMode) || (expectedSolderExpansion.HasValue && expectedSolderExpansion != actualSolderExpansion))
            throw new ApiException(422, "PCBLIB_PROPERTY_WRITE_MISMATCH", "Mask expansion setter did not survive immediate typed readback.",
                new
                {
                    kind = RequiredString(item, "kind"),
                    layer = JsonFields.String(item, "layer"),
                    unique_id = JsonFields.String(item, "unique_id"),
                    expected_paste_enabled = expectedPasteEnabled,
                    actual_paste_enabled = actualPasteEnabled,
                    expected_paste_mode = (int?)expectedPasteMode,
                    actual_paste_mode = (int)actualPasteMode,
                    expected_paste_expansion = expectedPasteExpansion,
                    actual_paste_expansion = actualPasteExpansion,
                    expected_solder_mode = (int?)expectedSolderMode,
                    actual_solder_mode = (int)actualSolderMode,
                    expected_solder_expansion = expectedSolderExpansion,
                    actual_solder_expansion = actualSolderExpansion
                });
        WriteMaskDetail(primitive, item);
    }

    /// <summary>Mask detail beyond the shared expansions, written after registration (the pad cache is
    /// published then) and read back at once: paste sized by percent (pads only: plan refuses it elsewhere) and
    /// a separate bottom solder mask expansion (pads, kept in V7_PadCache). An absent field means off, so a
    /// seeded copy never keeps a seed's percent or bottom value.</summary>
    private static void WriteMaskDetail(PCB.IPCB_Primitive primitive, JsonElement item)
    {
        var primitive2 = (PCB.IPCB_Primitive2)primitive;
        var pad = AltiumCast.Pcb<PCB.IPCB_Pad>(primitive, "ePadObject");
        double? percent = item.TryGetProperty("paste_mask_percent", out _) ? Finite(item, "paste_mask_percent") : null;
        int? bottom = pad is not null && item.TryGetProperty("solder_mask_bottom_expansion_internal", out _) ? JsonFields.Int(item, "solder_mask_bottom_expansion_internal") : null;
        var percentDiffers = primitive2.GetState_PasteMaskUsePercent() != percent.HasValue || (percent.HasValue && Math.Abs(primitive2.GetState_PasteMaskPercent() - percent.Value) >= 0.000001);
        var bottomDiffers = false;
        if (pad is not null)
        {
            var current = PCB.IPCB_PadHelper.GetState_Cache(pad);
            bottomDiffers = current.UseSeparateExpansions != bottom.HasValue || (bottom.HasValue && current.SolderMaskBottomExpansion != bottom.Value);
        }
        if (!percentDiffers && !bottomDiffers)
            return;
        primitive.BeginModify();
        try
        {
            if (bottomDiffers)
            {
                var cache = PCB.IPCB_PadHelper.GetState_Cache(pad!);
                cache.UseSeparateExpansions = bottom.HasValue;
                if (bottom.HasValue)
                    cache.SolderMaskBottomExpansion = bottom.Value;
                PCB.IPCB_PadHelper.SetState_Cache(pad!, cache);
            }
            if (percentDiffers)
            {
                primitive2.SetState_PasteMaskUsePercent(percent.HasValue);
                if (percent.HasValue)
                    primitive2.SetState_PasteMaskPercent(percent.Value);
                // The percent switch rebuilds UsePaste (seen live on a MultiLayer pad): restore the owned flag.
                if (item.TryGetProperty("paste_mask_enabled", out _) && primitive2.GetState_PasteMaskEnabled() != JsonFields.Bool(item, "paste_mask_enabled", true))
                    primitive2.SetState_PasteMaskEnabled(JsonFields.Bool(item, "paste_mask_enabled", true));
            }
        }
        finally { primitive.EndModify(); }
        var actualUsePercent = primitive2.GetState_PasteMaskUsePercent();
        var actualPercent = primitive2.GetState_PasteMaskPercent();
        var actualCache = pad is null ? (PCB.V7_PadCache?)null : PCB.IPCB_PadHelper.GetState_Cache(pad);
        if (actualUsePercent != percent.HasValue || (percent.HasValue && Math.Abs(actualPercent - percent.Value) >= 0.000001) ||
            (actualCache is { } c && (c.UseSeparateExpansions != bottom.HasValue || (bottom.HasValue && c.SolderMaskBottomExpansion != bottom.Value))))
            throw new ApiException(422, "PCBLIB_PROPERTY_WRITE_MISMATCH", "Paste percent or bottom solder mask setter did not survive immediate typed readback.",
                new
                {
                    kind = RequiredString(item, "kind"),
                    unique_id = JsonFields.String(item, "unique_id"),
                    expected_paste_percent = percent,
                    actual_paste_use_percent = actualUsePercent,
                    actual_paste_percent = actualPercent,
                    expected_solder_mask_bottom_expansion = bottom,
                    actual_separate_expansions = actualCache?.UseSeparateExpansions,
                    actual_solder_mask_bottom_expansion = actualCache?.SolderMaskBottomExpansion
                });
    }

    internal static void WritePadMaskState(PCB.IPCB_Pad pad, JsonElement item)
    {
        var primitive2 = (PCB.IPCB_Primitive2)pad;
        var pasteMode = MaskExpansionMode(JsonFields.String(item, "paste_mask_expansion_mode", "rule"));
        var solderMode = MaskExpansionMode(JsonFields.String(item, "solder_mask_expansion_mode", "rule"));
        var pasteExpansion = JsonFields.Int(item, "paste_mask_expansion_internal", 0);
        var solderExpansion = JsonFields.Int(item, "solder_mask_expansion_internal", 0);
        var pasteEnabled = JsonFields.Bool(item, "paste_mask_enabled", true);
        pad.BeginModify();
        try
        {
            // These values are serialized from V7_PadCache, not from the
            // projected primitive fields alone.  Cache first, then modes, then
            // the paste-enable flag: changing mode rebuilds UsePaste in AD26.
            try
            {
                var cache = PCB.IPCB_PadHelper.GetState_Cache(pad);
                cache.PasteMaskExpansion = pasteExpansion;
                cache.SolderMaskExpansion = solderExpansion;
                cache.PasteMaskExpansionValid = pasteMode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual") ? AltiumEnum.Value<PCB.TCacheState>("eCacheManual") : AltiumEnum.Value<PCB.TCacheState>("eCacheInvalid");
                cache.SolderMaskExpansionValid = solderMode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual") ? AltiumEnum.Value<PCB.TCacheState>("eCacheManual") : AltiumEnum.Value<PCB.TCacheState>("eCacheInvalid");
                PCB.IPCB_PadHelper.SetState_Cache(pad, cache);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // Some factory pad variants expose IPCB_Primitive2 but do not
                // publish IPCB_Pad.Cache until registration. Use the typed
                // projected values in that case; ApplyOwnedState and the
                // save/reopen exporter still require exact persistence.
                primitive2.SetState_PasteMaskExpansion(pasteExpansion);
                primitive2.SetState_SolderMaskExpansion(solderExpansion);
            }
            primitive2.SetState_PasteMaskExpansionMode((int)pasteMode);
            primitive2.SetState_SolderMaskExpansionMode((int)solderMode);
            primitive2.SetState_PasteMaskEnabled(pasteEnabled);
        }
        finally { pad.EndModify(); }
    }

    private static bool HasPadStackDetail(JsonElement item) => item.TryGetProperty("stack_layers", out _) ||
        LibraryStateActions.PadOffsetFields.Any(name => item.TryGetProperty(name, out _)) || (item.TryGetProperty("pad_mode", out _) && JsonFields.Int(item, "pad_mode") == 2);

    /// <summary>Full-stack (pad_mode 2) inner-layer geometry and the pad's one offset from the hole, written in the
    /// pre-registration phase after the rounded-corner stack write. Inner layers not listed in stack_layers take
    /// the mid summary; the converge's reopen and second plan prove the result.</summary>
    private static int MidSummary(JsonElement item, string axis) => Int(item, $"mid_{axis}_size_internal", Int(item, $"{axis}_size_internal"));
    private static string MidShape(JsonElement item) => JsonFields.String(item, "mid_shape", JsonFields.String(item, "shape")) ?? "rectangular";

    private static void WritePadStack(PCB.IPCB_Pad pad, JsonElement item)
    {
        var top = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer");
        var mid1 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MidLayer1");
        var mid30 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MidLayer30");
        var bottom = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer");
        var full = item.TryGetProperty("pad_mode", out _) && JsonFields.Int(item, "pad_mode") == 2;
        var entries = new Dictionary<int, JsonElement>();
        if (item.TryGetProperty("stack_layers", out var stack))
        {
            if (!full)
                throw new ApiException(400, "PAD_STACK_LAYERS_REQUIRE_FULL_STACK", "stack_layers needs pad_mode 2 (full stack).");
            foreach (var entry in stack.EnumerateArray())
            {
                JsonFields.Only(entry, "pad stack_layers entry", "layer", "x_size_internal", "y_size_internal", "shape", "offset_x_internal", "offset_y_internal");
                var name = RequiredString(entry, "layer").Replace(" ", "");
                var id = name.StartsWith("MidLayer", StringComparison.OrdinalIgnoreCase) && int.TryParse(name.AsSpan(8), out var index) ? mid1 + index - 1 : -1;
                if (id < mid1 || id > mid30 || !entries.TryAdd(id, entry))
                    throw new ApiException(400, "PAD_STACK_LAYER_INVALID", "stack_layers lists inner layers (MidLayer1..30) once each.", new { layer = RequiredString(entry, "layer") });
                // Altium reports a full-stack pad's mid summary from MidLayer1 (GetState_MidXSize/MidShape), so
                // MidLayer1 IS the mid_* summary: a different MidLayer1 row could never read back as written.
                if (id == mid1 && (Int(entry, "x_size_internal", MidSummary(item, "x")) != MidSummary(item, "x") || Int(entry, "y_size_internal", MidSummary(item, "y")) != MidSummary(item, "y") ||
                    Shape(JsonFields.String(entry, "shape", MidShape(item))) != Shape(MidShape(item))))
                    throw new ApiException(400, "PAD_STACK_MID_LAYER1_IS_SUMMARY", "In a full stack MidLayer1 is the mid summary: set mid_x_size_internal/mid_y_size_internal/mid_shape instead of a different MidLayer1 row.", new { layer = RequiredString(entry, "layer") });
            }
        }
        var tx = Int(item, "offset_x_internal", 0);
        var ty = Int(item, "offset_y_internal", 0);
        var mx = Int(item, "mid_offset_x_internal", tx);
        var my = Int(item, "mid_offset_y_internal", ty);
        var bx = Int(item, "bottom_offset_x_internal", tx);
        var by = Int(item, "bottom_offset_y_internal", ty);
        // Altium saves ONE offset from the hole per pad in every pad mode (seen live: simple, top-mid-bottom and
        // full stack all reopen with the last offset written on every layer). Refuse what cannot persist.
        if (mx != tx || my != ty || bx != tx || by != ty)
            throw new ApiException(400, "PAD_OFFSET_ONE_PER_PAD", "A pad has one offset from the hole for all layers in every pad mode: drop mid_offset_*/bottom_offset_* or make them equal to offset_x_internal/offset_y_internal.", new { tx, ty, mx, my, bx, by });
        foreach (var entry in entries.Values)
            if (Int(entry, "offset_x_internal", tx) != tx || Int(entry, "offset_y_internal", ty) != ty)
                throw new ApiException(400, "PAD_OFFSET_ONE_PER_PAD", "A pad has one offset from the hole for all layers in every pad mode: a stack_layers row cannot carry its own offset.", new { layer = RequiredString(entry, "layer") });
        var raw = (RT_PCB.IPCB_Pad2)pad;
        pad.BeginModify();
        try
        {
            if (full)
            {
                raw.SetState_Mode(AltiumEnum.Value<RT_PCB.TPadMode>("ePadMode_ExternalStack"));
                var midX = MidSummary(item, "x");
                var midY = MidSummary(item, "y");
                var midShape = MidShape(item);
                for (var id = mid1; id <= mid30; id++)
                {
                    var layer = new Basic.TV7_Layer { ID = unchecked((uint)id) };
                    var listed = entries.TryGetValue(id, out var entry);
                    raw.SetState_XStackSizeOnLayer(layer, listed ? Int(entry, "x_size_internal", midX) : midX);
                    raw.SetState_YStackSizeOnLayer(layer, listed ? Int(entry, "y_size_internal", midY) : midY);
                    raw.SetState_StackShapeOnLayer(layer, (RT_PCB.TShape)(int)Shape(listed ? JsonFields.String(entry, "shape", midShape) : midShape));
                }
            }
            pad.SetState_XPadOffsetOnLayer(top, tx);
            pad.SetState_YPadOffsetOnLayer(top, ty);
            for (var id = mid1; id <= mid30; id++)
            {
                pad.SetState_XPadOffsetOnLayer(id, mx);
                pad.SetState_YPadOffsetOnLayer(id, my);
            }
            pad.SetState_XPadOffsetOnLayer(bottom, bx);
            pad.SetState_YPadOffsetOnLayer(bottom, by);
            if (full)
            {
                raw.InvalidateSizeShape();
                raw.ReValidateSizeShape();
            }
        }
        finally { pad.EndModify(); }
    }

    private static void WriteRoundedCorner(PCB.IPCB_Pad pad, JsonElement item)
    {
        var corner = JsonFields.Int(item, "corner_radius_internal");
        var smaller = Math.Min(Int(item, "x_size_internal"), Int(item, "y_size_internal"));
        if (corner < 0 || corner * 2 > smaller)
            throw new ApiException(400, "INVALID_PAD_CORNER_RADIUS", "Rounded-rectangle corner radius exceeds half the smaller pad dimension.", new
            {
                corner_radius_internal = corner,
                smaller_dimension_internal = smaller
            });
        if (corner == 0)
            return;
        var rawPad2 = (RT_PCB.IPCB_Pad2)pad;
        var layer = PCB.IPCB_PrimitiveHelper.GetState_V7Layer(pad);
        var rawLayer = RawLayer(layer);
        pad.BeginModify();
        try
        {
            // AD26 only serializes a non-default corner radius when the pad
            // owns per-layer stack data.  Simple-mode setters can read back
            // correctly in memory and are then discarded by registration.
            rawPad2.SetState_Mode(AltiumEnum.Value<RT_PCB.TPadMode>("ePadMode_LocalStack"));
            void Stack(int id, int x, int y, string? shape)
            {
                var stackLayer = new Basic.TV7_Layer { ID = unchecked((uint)id) };
                rawPad2.SetState_XStackSizeOnLayer(stackLayer, x);
                rawPad2.SetState_YStackSizeOnLayer(stackLayer, y);
                rawPad2.SetState_StackShapeOnLayer(stackLayer, (RT_PCB.TShape)(int)Shape(shape));
                rawPad2.SetState_StackCRUsePercentOnLayer(stackLayer, false);
                rawPad2.SetState_StackCRSizeOnLayer(stackLayer, corner);
            }
            Stack((int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer"), Int(item, "x_size_internal"), Int(item, "y_size_internal"), JsonFields.String(item, "top_shape", JsonFields.String(item, "shape")));
            for (var id = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MidLayer1"); id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MidLayer30"); id++)
                Stack(id, Int(item, "mid_x_size_internal", Int(item, "x_size_internal")), Int(item, "mid_y_size_internal", Int(item, "y_size_internal")), JsonFields.String(item, "mid_shape", JsonFields.String(item, "shape")));
            Stack((int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer"), Int(item, "bottom_x_size_internal", Int(item, "x_size_internal")), Int(item, "bottom_y_size_internal", Int(item, "y_size_internal")), JsonFields.String(item, "bottom_shape", JsonFields.String(item, "shape")));
            // Also address the primitive's current V7 layer in case a future
            // AD build uses a non-legacy layer identity for a free SMD pad.
            rawPad2.SetState_StackCRUsePercentOnLayer(rawLayer, false);
            rawPad2.SetState_StackCRSizeOnLayer(rawLayer, corner);
            // A Simple pad (the plan's pad_mode 0, as Altium's own footprint
            // wizard writes rounded pads) keeps the top-layer corner radius
            // when the mode is switched back after the stack writes.
            // Only when the plan says pad_mode 0, or (no pad_mode) every layer matches: a TH pad with different
            // mid/bottom sizes keeps its stack.
            if (PadModeCore.SwitchBackToSimple(item))
                rawPad2.SetState_Mode(AltiumEnum.Value<RT_PCB.TPadMode>("ePadMode_Simple"));
            rawPad2.InvalidateSizeShape();
            rawPad2.ReValidateSizeShape();
        }
        finally { pad.EndModify(); }
    }

    private static (int Low, int High) BoundsForCenter(int center, int size)
    {
        if (size < 0)
            throw new ApiException(400, "INVALID_RECTANGULAR_SIZE", size.ToString());
        var half = size / 2;
        var remainder = size - half;
        return center < 0 ? (center - remainder, center + half) : (center - half, center + remainder);
    }

    private static void ValidatePrimitiveSpec(string kind, JsonElement item)
    {
        JsonFields.Only(item, $"{kind} primitive", PrimitiveFields(kind));
        static int Positive(JsonElement value, string name)
        {
            var result = JsonFields.Int(value, name);
            if (result <= 0)
                throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", $"{name} must be positive.");
            return result;
        }
        static int NonNegative(JsonElement value, string name, int fallback = 0)
        {
            var result = JsonFields.Int(value, name, fallback);
            if (result < 0)
                throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", $"{name} must be non-negative.");
            return result;
        }
        Layer(JsonFields.String(item, "layer"));
        if (item.TryGetProperty("unique_id", out _))
            JsonFields.String(item, "unique_id");
        foreach (var name in new[] { "keepout", "locked", "enabled", "paste_mask_enabled", "tenting_top", "tenting_bottom", "testpoint_top", "testpoint_bottom", "assembly_testpoint_top", "assembly_testpoint_bottom" })
            if (item.TryGetProperty(name, out _))
                JsonFields.Bool(item, name, false);
        foreach (var name in new[] { "union_index", "paste_mask_expansion_internal", "solder_mask_expansion_internal", "solder_mask_bottom_expansion_internal" })
            if (item.TryGetProperty(name, out _))
                JsonFields.Int(item, name);
        if (item.TryGetProperty("paste_mask_percent", out _))
            Finite(item, "paste_mask_percent");
        if (item.TryGetProperty("paste_mask_expansion_mode", out _))
            MaskExpansionMode(JsonFields.String(item, "paste_mask_expansion_mode"));
        if (item.TryGetProperty("solder_mask_expansion_mode", out _))
            MaskExpansionMode(JsonFields.String(item, "solder_mask_expansion_mode"));
        switch (kind)
        {
            case "pad":
                RequiredString(item, "designator");
                Int(item, "x_internal");
                Int(item, "y_internal");
                Shape(JsonFields.String(item, "shape"));
                AngleDegrees(item, "rotation");
                foreach (var name in new[] { "top_shape", "mid_shape", "bottom_shape" })
                    if (item.TryGetProperty(name, out _))
                        Shape(JsonFields.String(item, name));
                if (item.TryGetProperty("pad_mode", out _))
                    JsonFields.Int(item, "pad_mode");
                Positive(item, "x_size_internal");
                Positive(item, "y_size_internal");
                if (item.TryGetProperty("mid_x_size_internal", out _))
                    Positive(item, "mid_x_size_internal");
                if (item.TryGetProperty("mid_y_size_internal", out _))
                    Positive(item, "mid_y_size_internal");
                if (item.TryGetProperty("bottom_x_size_internal", out _))
                    Positive(item, "bottom_x_size_internal");
                if (item.TryGetProperty("bottom_y_size_internal", out _))
                    Positive(item, "bottom_y_size_internal");
                if (item.TryGetProperty("corner_radius_internal", out _))
                    NonNegative(item, "corner_radius_internal");
                NonNegative(item, "hole_size_internal");
                if (item.TryGetProperty("hole_width_internal", out _))
                    NonNegative(item, "hole_width_internal");
                if (item.TryGetProperty("plated", out _))
                    JsonFields.Bool(item, "plated", true);
                if (item.TryGetProperty("hole_rotation_deg", out _))
                    Finite(item, "hole_rotation_deg");
                if (item.TryGetProperty("hole_type", out _))
                    JsonFields.Int(item, "hole_type");
                if (item.TryGetProperty("drill_type", out _))
                    JsonFields.Int(item, "drill_type");
                if (item.TryGetProperty("hole_positive_tolerance_internal", out _))
                    NonNegative(item, "hole_positive_tolerance_internal");
                if (item.TryGetProperty("hole_negative_tolerance_internal", out _))
                    NonNegative(item, "hole_negative_tolerance_internal");
                if (item.TryGetProperty("jumper_id", out _) && JsonFields.Int(item, "jumper_id") < 0)
                    throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", "jumper_id must be non-negative.");
                if (item.TryGetProperty("solder_mask_expansion_from_hole_edge", out _))
                    JsonFields.Bool(item, "solder_mask_expansion_from_hole_edge", false);
                break;
            case "via":
                Int(item, "x_internal");
                Int(item, "y_internal");
                Positive(item, "size_internal");
                Positive(item, "hole_size_internal");
                if (Int(item, "hole_size_internal") >= Int(item, "size_internal"))
                    throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", "via hole_size_internal must be smaller than size_internal.");
                if (JsonFields.Int(item, "mode", 0) != 0)
                    throw new ApiException(400, "VIA_STACK_MODE_NOT_PROMOTED", "Only native simple full-stack library vias are currently lossless.");
                JsonFields.Int(item, "low_layer_id");
                JsonFields.Int(item, "high_layer_id");
                if (item.TryGetProperty("hole_positive_tolerance_internal", out _))
                    NonNegative(item, "hole_positive_tolerance_internal");
                if (item.TryGetProperty("hole_negative_tolerance_internal", out _))
                    NonNegative(item, "hole_negative_tolerance_internal");
                if (item.TryGetProperty("solder_mask_expansion_from_hole_edge", out _))
                    JsonFields.Bool(item, "solder_mask_expansion_from_hole_edge", false);
                break;
            case "track":
                Int(item, "x1_internal");
                Int(item, "y1_internal");
                Int(item, "x2_internal");
                Int(item, "y2_internal");
                Positive(item, "width_internal");
                if (Int(item, "x1_internal") == Int(item, "x2_internal") && Int(item, "y1_internal") == Int(item, "y2_internal"))
                    throw new ApiException(400, "ZERO_LENGTH_PRIMITIVE", "Track endpoints must differ.");
                break;
            case "arc":
                Int(item, "center_x_internal");
                Int(item, "center_y_internal");
                Positive(item, "radius_internal");
                Positive(item, "width_internal");
                AngleDegrees(item, "start", 0);
                AngleDegrees(item, "end", 360);
                break;
            case "fill":
                Int(item, "location_x_internal");
                Int(item, "location_y_internal");
                Positive(item, "width_internal");
                Positive(item, "length_internal");
                AngleDegrees(item, "rotation");
                break;
            case "text":
                RequiredString(item, "text");
                Positive(item, "size_internal");
                Positive(item, "width_internal");
                Int(item, "x_internal", 0);
                Int(item, "y_internal", 0);
                AngleDegrees(item, "rotation");
                foreach (var name in new[] { "mirror", "bold", "italic", "multiline", "use_ttf", "inverted", "use_inverted_rectangle", "word_wrap", "disable_special_string_conversion" })
                    if (item.TryGetProperty(name, out _))
                        JsonFields.Bool(item, name, false);
                if (item.TryGetProperty("font_name", out _))
                    JsonFields.String(item, "font_name");
                foreach (var name in new[] { "font_id", "inverted_border_internal", "charset", "ttf_text_width_internal", "ttf_text_height_internal", "inverted_rect_width_internal", "inverted_rect_height_internal", "ttf_inverted_justify", "ttf_offset_internal", "text_kind", "multiline_width_internal", "multiline_height_internal", "multiline_auto_position", "border_space_type" })
                    if (item.TryGetProperty(name, out _))
                        JsonFields.Int(item, name);
                break;
            case "region":
                PresentString(item, "name");
                JsonFields.Int(item, "region_kind");
                PointRing(item, "main_contour_internal", 3);
                if (item.TryGetProperty("holes_internal", out var holes))
                {
                    if (holes.ValueKind != JsonValueKind.Array)
                        throw new ApiException(400, "INVALID_FIELD_TYPE", "holes_internal must be an array");
                    foreach (var hole in holes.EnumerateArray())
                        PointRing(hole, null, 3);
                }
                break;
            case "component-body":
                var modelPath = ServerConfig.Load().RequireAllowedPath(RequiredString(item, "model_path"));
                if (!File.Exists(modelPath))
                    throw new ApiException(404, "MODEL_NOT_FOUND", modelPath);
                if (item.TryGetProperty("model_asset_sha256", out _))
                {
                    var expectedModelHash = RequiredString(item, "model_asset_sha256");
                    if (expectedModelHash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        expectedModelHash = expectedModelHash[7..];
                    var actualModelHash = HashFile(modelPath);
                    if (!FileSha256.Matches(expectedModelHash, actualModelHash))
                        throw new ApiException(409, "MODEL_HASH_MISMATCH", modelPath, new
                        {
                            expected_sha256 = expectedModelHash,
                            actual_sha256 = actualModelHash
                        });
                }
                if (item.TryGetProperty("model_sha256", out _))
                {
                    var expectedSemanticHash = RequiredString(item, "model_sha256");
                    if (expectedSemanticHash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        expectedSemanticHash = expectedSemanticHash[7..];
                    if (!StepSemanticIdentity.Matches(modelPath, expectedSemanticHash))
                        throw new ApiException(409, "MODEL_SEMANTIC_HASH_MISMATCH", modelPath, new
                        {
                            expected_sha256 = expectedSemanticHash,
                            actual_sha256 = StepSemanticIdentity.HashFile(modelPath)
                        });
                }
                Int(item, "standoff_height_internal", 0);
                if (item.TryGetProperty("override_color", out _))
                    JsonFields.Bool(item, "override_color", false);
                if (item.TryGetProperty("model_origin_internal", out var origin))
                {
                    if (origin.ValueKind != JsonValueKind.Array || origin.GetArrayLength() != 2)
                        throw new ApiException(400, "MODEL_ORIGIN_INVALID", "model_origin_internal must be an array of two integers [x, y] in Altium internal units.");
                    origin[0].GetInt32();
                    origin[1].GetInt32();
                }
                if (item.TryGetProperty("model_planar_rotation", out _) && NormalizeAngle(Finite(item, "model_planar_rotation")) != 0)
                    throw new ApiException(400, "NONCANONICAL_MODEL_TRANSFORM", "Altium serializes planar model rotation into model_rotation[2]; canonical IR requires model_planar_rotation=0 and the complete Z rotation in model_rotation[2].");
                if (item.TryGetProperty("model_rotation", out var rotations))
                {
                    if (rotations.ValueKind != JsonValueKind.Array || rotations.GetArrayLength() != 3)
                        throw new ApiException(400, "MODEL_ROTATION_INVALID", "model_rotation must be an array of three finite angles [x, y, z] in degrees.");
                    foreach (var value in rotations.EnumerateArray())
                        Finite(value);
                }
                if (item.TryGetProperty("model_dz_internal", out _))
                    JsonFields.Int(item, "model_dz_internal");
                if (item.TryGetProperty("embedded", out _))
                    JsonFields.Bool(item, "embedded", true);
                if (item.TryGetProperty("overall_height_internal", out _))
                    JsonFields.Int(item, "overall_height_internal");
                if (item.TryGetProperty("projection", out _))
                    JsonFields.Int(item, "projection");
                if (item.TryGetProperty("opacity", out _))
                    Finite(item, "opacity");
                if (item.TryGetProperty("color_3d", out _))
                {
                    var color = JsonFields.Int(item, "color_3d");
                    if (color < 0 || color > 0xFFFFFF)
                        throw new ApiException(400, "INVALID_3D_COLOR", "color_3d must be an RGB value from 0x000000 to 0xFFFFFF.");
                }
                break;
            default:
                throw new ApiException(400, "UNSUPPORTED_LIBRARY_PRIMITIVE", kind);
        }
    }

    private static string[] PrimitiveFields(string kind)
    {
        string[] common = ["kind", "unique_id", "layer", "keepout", "locked", "enabled", "union_index", "paste_mask_enabled", "paste_mask_expansion_mode", "paste_mask_expansion_internal", "paste_mask_percent", "solder_mask_expansion_mode", "solder_mask_expansion_internal", "tenting_top", "tenting_bottom", "testpoint_top", "testpoint_bottom", "assembly_testpoint_top", "assembly_testpoint_bottom"];
        string[] specific = kind switch
        {
            "pad" => ["designator", "x_internal", "y_internal", "x_size_internal", "y_size_internal", "mid_x_size_internal", "mid_y_size_internal", "bottom_x_size_internal", "bottom_y_size_internal", "shape", "top_shape", "mid_shape", "bottom_shape", "corner_radius_internal", "pad_mode", "rotation_udeg", "rotation_deg", "hole_size_internal", "hole_width_internal", "hole_type", "drill_type", "hole_rotation_deg", "hole_positive_tolerance_internal", "hole_negative_tolerance_internal", "jumper_id", "plated", "solder_mask_expansion_from_hole_edge", "solder_mask_bottom_expansion_internal", "offset_x_internal", "offset_y_internal", "mid_offset_x_internal", "mid_offset_y_internal", "bottom_offset_x_internal", "bottom_offset_y_internal", "stack_layers", "custom_shapes"],
            "via" => ["x_internal", "y_internal", "size_internal", "hole_size_internal", "mode", "low_layer_id", "high_layer_id", "hole_positive_tolerance_internal", "hole_negative_tolerance_internal", "solder_mask_expansion_from_hole_edge"],
            "track" => ["x1_internal", "y1_internal", "x2_internal", "y2_internal", "width_internal"],
            "arc" => ["center_x_internal", "center_y_internal", "radius_internal", "width_internal", "start_udeg", "start_deg", "end_udeg", "end_deg"],
            "fill" => ["location_x_internal", "location_y_internal", "width_internal", "length_internal", "rotation_udeg", "rotation_deg"],
            "text" => ["text", "size_internal", "width_internal", "x_internal", "y_internal", "rotation_udeg", "rotation_deg", "font_name", "font_id", "mirror", "bold", "italic", "multiline", "use_ttf", "inverted", "inverted_border_internal", "charset", "ttf_text_width_internal", "ttf_text_height_internal", "inverted_rect_width_internal", "inverted_rect_height_internal", "use_inverted_rectangle", "ttf_inverted_justify", "ttf_offset_internal", "text_kind", "word_wrap", "multiline_width_internal", "multiline_height_internal", "multiline_auto_position", "border_space_type", "disable_special_string_conversion"],
            "region" => ["name", "region_kind", "main_contour_internal", "holes_internal"],
            "component-body" => ["model_sha256", "model_checksum", "model_asset_sha256", "model_path", "standoff_height_internal", "overall_height_internal", "projection", "opacity", "embedded", "model_origin_internal", "model_planar_rotation", "model_rotation", "model_dz_internal", "override_color", "color_3d"],
            _ => throw new ApiException(400, "UNSUPPORTED_LIBRARY_PRIMITIVE", kind)
        };
        return common.Concat(specific).ToArray();
    }

    private static void ValidateFootprintReadback(Operation operation, object readback)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(readback));
        var components = document.RootElement.GetProperty("components");
        if (components.GetArrayLength() != 1)
            throw new ApiException(422, "LIBRARY_READBACK_MISMATCH", $"footprint {operation.Name}: the saved library does not read back exactly one footprint of that name", new
            {
                footprint = operation.Name,
                field = "name",
                actual_count = components.GetArrayLength()
            });
        var component = components[0];
        var actual = component.GetProperty("primitives").EnumerateArray().Select(value => value.Clone()).ToList();
        var actualDescription = component.GetProperty("description").GetString() ?? "";
        if (!string.Equals(actualDescription, operation.Description, StringComparison.Ordinal))
            throw new ApiException(422, "LIBRARY_COMPONENT_PROPERTY_MISMATCH",
                $"footprint {operation.Name}: description reads back as {JsonSerializer.Serialize(actualDescription)}, not {JsonSerializer.Serialize(operation.Description)} (Altium trims leading and trailing spaces)", new
            {
                footprint = operation.Name,
                field = "description",
                expected_description = operation.Description,
                actual_description = actualDescription
            });
        var actualKind = component.TryGetProperty(ComponentKinds.Field, out var kindValue) ? kindValue.GetString() : ComponentKinds.Default;
        if (!string.Equals(actualKind, operation.ComponentKind, StringComparison.Ordinal))
            throw new ApiException(422, "LIBRARY_COMPONENT_PROPERTY_MISMATCH",
                $"footprint {operation.Name}: component_kind reads back as {actualKind}, not {operation.ComponentKind}", new
            {
                footprint = operation.Name,
                field = ComponentKinds.Field,
                expected = operation.ComponentKind,
                actual = actualKind
            });
        if (component.GetProperty("primitive_count").GetInt32() != operation.Primitives.Length)
            throw new ApiException(422, "LIBRARY_PRIMITIVE_COUNT_MISMATCH",
                $"footprint {operation.Name}: {component.GetProperty("primitive_count").GetInt32()} primitives read back, the plan wrote {operation.Primitives.Length}", new
            {
                footprint = operation.Name,
                field = "primitive_count",
                expected = operation.Primitives.Length,
                actual = component.GetProperty("primitive_count").GetInt32()
            });
        var originX = component.GetProperty("x_internal").GetInt32();
        var originY = component.GetProperty("y_internal").GetInt32();
        foreach (var expected in operation.Primitives)
        {
            var match = actual.FindIndex(candidate => PrimitiveMatches(expected, candidate, originX, originY));
            if (match < 0)
                throw new ApiException(422, "LIBRARY_PRIMITIVE_READBACK_MISMATCH",
                    $"footprint {operation.Name}: a {RequiredString(expected, "kind")} primitive does not read back as the plan wrote it", new
                {
                    footprint = operation.Name,
                    field = "primitives",
                    expected,
                    actual_candidates = actual.Where(candidate => string.Equals(candidate.GetProperty("specific").GetProperty("kind").GetString(), RequiredString(expected, "kind"), StringComparison.OrdinalIgnoreCase)).ToArray(),
                    component_origin_internal = new[] { originX, originY }
                });
            actual.RemoveAt(match);
        }
    }

    private static bool PrimitiveMatches(JsonElement expected, JsonElement actual, int originX, int originY)
    {
        var kind = RequiredString(expected, "kind").ToLowerInvariant();
        var common = actual.GetProperty("common");
        var specific = actual.GetProperty("specific");
        if (!string.Equals(specific.GetProperty("kind").GetString(), kind, StringComparison.OrdinalIgnoreCase) || (int)AltiumKinds.Read<PCB.TV6_Layer>(common, "layer_kind", "layer_id") != Layer(JsonFields.String(expected, "layer")))
            return false;
        bool IntEqual(string expectedName, string actualName, int? fallback = null) => expected.TryGetProperty(expectedName, out _) ? JsonFields.Int(expected, expectedName) == specific.GetProperty(actualName).GetInt32() : !fallback.HasValue || fallback.Value == specific.GetProperty(actualName).GetInt32();
        bool RelativeEqual(string expectedName, string actualName, int origin, int? fallback = null) => expected.TryGetProperty(expectedName, out _) ? JsonFields.Int(expected, expectedName) == specific.GetProperty(actualName).GetInt32() - origin : !fallback.HasValue || fallback.Value == specific.GetProperty(actualName).GetInt32() - origin;
        bool AngleEqual(string prefix, string actualName, double fallback = 0) => Math.Abs(NormalizeAngle(AngleDegrees(expected, prefix, fallback)) - NormalizeAngle(specific.GetProperty(actualName).GetDouble())) < 0.000001;
        // IR primitive identity is its deterministic library-order address.  Native
        // UniqueID is an unstable runtime handle and several factory primitives
        // intentionally discard it during save/reopen.
        foreach (var pair in new[] { ("keepout", "is_keepout"), ("locked", "locked"), ("enabled", "enabled"), ("paste_mask_enabled", "paste_mask_enabled"), ("tenting_top", "tenting_top"), ("tenting_bottom", "tenting_bottom"), ("testpoint_top", "testpoint_top"), ("testpoint_bottom", "testpoint_bottom"), ("assembly_testpoint_top", "assembly_testpoint_top"), ("assembly_testpoint_bottom", "assembly_testpoint_bottom") })
            if (expected.TryGetProperty(pair.Item1, out _) && JsonFields.Bool(expected, pair.Item1, false) != common.GetProperty(pair.Item2).GetBoolean())
                return false;
        if (expected.TryGetProperty("union_index", out _) && JsonFields.Int(expected, "union_index") != common.GetProperty("union_index").GetInt32())
            return false;
        // With paste sized by percent Altium derives the expansion from the percent (live): not an owned value then.
        if (!expected.TryGetProperty("paste_mask_percent", out _) && expected.TryGetProperty("paste_mask_expansion_internal", out _) && JsonFields.Int(expected, "paste_mask_expansion_internal") != common.GetProperty("paste_mask_expansion_internal").GetInt32())
            return false;
        if (expected.TryGetProperty("solder_mask_expansion_internal", out _) && JsonFields.Int(expected, "solder_mask_expansion_internal") != common.GetProperty("solder_mask_expansion_internal").GetInt32())
            return false;
        if (expected.TryGetProperty("paste_mask_expansion_mode", out _) && (int)MaskExpansionMode(JsonFields.String(expected, "paste_mask_expansion_mode")) != common.GetProperty("paste_mask_expansion_mode").GetInt32())
            return false;
        if (expected.TryGetProperty("solder_mask_expansion_mode", out _) && (int)MaskExpansionMode(JsonFields.String(expected, "solder_mask_expansion_mode")) != common.GetProperty("solder_mask_expansion_mode").GetInt32())
            return false;
        // Absent paste_mask_percent / solder_mask_bottom_expansion_internal = off (never a silent loss).
        if (common.TryGetProperty("paste_mask_use_percent", out var usePercent) && (usePercent.GetBoolean() != expected.TryGetProperty("paste_mask_percent", out _) ||
            (usePercent.GetBoolean() && Math.Abs(Finite(expected, "paste_mask_percent") - common.GetProperty("paste_mask_percent").GetDouble()) >= 0.000001)))
            return false;
        if (kind == "pad" && specific.TryGetProperty("solder_mask_separate_expansions", out var separate) && (separate.GetBoolean() != expected.TryGetProperty("solder_mask_bottom_expansion_internal", out _) ||
            (separate.GetBoolean() && JsonFields.Int(expected, "solder_mask_bottom_expansion_internal") != specific.GetProperty("solder_mask_bottom_expansion_internal").GetInt32())))
            return false;
        switch (kind)
        {
            case "pad":
                if (!string.Equals(RequiredString(expected, "designator"), specific.GetProperty("name").GetString(), StringComparison.Ordinal) || !RelativeEqual("x_internal", "x_internal", originX) || !RelativeEqual("y_internal", "y_internal", originY))
                    return false;
                if (!IntEqual("x_size_internal", "top_x_internal") || !IntEqual("y_size_internal", "top_y_internal") || !IntEqual("mid_x_size_internal", "mid_x_internal", JsonFields.Int(expected, "x_size_internal")) || !IntEqual("mid_y_size_internal", "mid_y_internal", JsonFields.Int(expected, "y_size_internal")) || !IntEqual("bottom_x_size_internal", "bottom_x_internal", JsonFields.Int(expected, "x_size_internal")) || !IntEqual("bottom_y_size_internal", "bottom_y_internal", JsonFields.Int(expected, "y_size_internal")) || !IntEqual("hole_size_internal", "hole_size_internal", 0))
                    return false;
                var expectedTop = (int)Shape(JsonFields.String(expected, "top_shape", JsonFields.String(expected, "shape")));
                var expectedMid = (int)Shape(JsonFields.String(expected, "mid_shape", JsonFields.String(expected, "shape")));
                var expectedBottom = (int)Shape(JsonFields.String(expected, "bottom_shape", JsonFields.String(expected, "shape")));
                if (Math.Abs(NormalizeAngle(AngleDegrees(expected, "rotation")) - NormalizeAngle(specific.GetProperty("rotation_deg").GetDouble())) >= 0.000001 || expectedTop != specific.GetProperty("top_shape").GetInt32() || expectedMid != specific.GetProperty("mid_shape").GetInt32() || expectedBottom != specific.GetProperty("bottom_shape").GetInt32())
                    return false;
                if (expected.TryGetProperty("corner_radius_internal", out _) && !IntEqual("corner_radius_internal", "corner_radius_internal"))
                    return false;
                if (expected.TryGetProperty("pad_mode", out _) && JsonFields.Int(expected, "pad_mode") != specific.GetProperty("mode").GetInt32())
                    return false;
                if (!PadCustomShapesMatch(expected, specific))
                    return false;
                if (expected.TryGetProperty("plated", out _) && JsonFields.Bool(expected, "plated", true) != specific.GetProperty("plated").GetBoolean())
                    return false;
                if (expected.TryGetProperty("hole_width_internal", out _) && !IntEqual("hole_width_internal", "hole_width_internal"))
                    return false;
                if (expected.TryGetProperty("hole_type", out _) && !IntEqual("hole_type", "hole_type"))
                    return false;
                if (expected.TryGetProperty("drill_type", out _) && !IntEqual("drill_type", "drill_type"))
                    return false;
                if (expected.TryGetProperty("hole_rotation_deg", out _) && Math.Abs(NormalizeAngle(Finite(expected, "hole_rotation_deg")) - NormalizeAngle(specific.GetProperty("hole_rotation_deg").GetDouble())) >= 0.000001)
                    return false;
                foreach (var pair in new[] { ("hole_positive_tolerance_internal", "hole_positive_tolerance_internal"), ("hole_negative_tolerance_internal", "hole_negative_tolerance_internal"), ("jumper_id", "jumper_id") })
                    if (expected.TryGetProperty(pair.Item1, out _) && !IntEqual(pair.Item1, pair.Item2))
                        return false;
                if (expected.TryGetProperty("solder_mask_expansion_from_hole_edge", out _) && JsonFields.Bool(expected, "solder_mask_expansion_from_hole_edge", false) != specific.GetProperty("solder_mask_expansion_from_hole_edge").GetBoolean())
                    return false;
                break;
            case "via":
                if (!RelativeEqual("x_internal", "x_internal", originX) || !RelativeEqual("y_internal", "y_internal", originY) || !IntEqual("size_internal", "size_internal") || !IntEqual("hole_size_internal", "hole_size_internal") || !IntEqual("mode", "mode", 0) || !IntEqual("low_layer_id", "low_layer_id") || !IntEqual("high_layer_id", "high_layer_id"))
                    return false;
                if (expected.TryGetProperty("hole_positive_tolerance_internal", out _) && !IntEqual("hole_positive_tolerance_internal", "hole_positive_tolerance_internal"))
                    return false;
                if (expected.TryGetProperty("hole_negative_tolerance_internal", out _) && !IntEqual("hole_negative_tolerance_internal", "hole_negative_tolerance_internal"))
                    return false;
                if (expected.TryGetProperty("solder_mask_expansion_from_hole_edge", out _) && JsonFields.Bool(expected, "solder_mask_expansion_from_hole_edge", false) != specific.GetProperty("solder_mask_expansion_from_hole_edge").GetBoolean())
                    return false;
                break;
            case "track":
                var direct = RelativeEqual("x1_internal", "x1_internal", originX) && RelativeEqual("y1_internal", "y1_internal", originY) && RelativeEqual("x2_internal", "x2_internal", originX) && RelativeEqual("y2_internal", "y2_internal", originY);
                var reversed = JsonFields.Int(expected, "x1_internal") == specific.GetProperty("x2_internal").GetInt32() - originX && JsonFields.Int(expected, "y1_internal") == specific.GetProperty("y2_internal").GetInt32() - originY && JsonFields.Int(expected, "x2_internal") == specific.GetProperty("x1_internal").GetInt32() - originX && JsonFields.Int(expected, "y2_internal") == specific.GetProperty("y1_internal").GetInt32() - originY;
                if ((!direct && !reversed) || !IntEqual("width_internal", "width_internal"))
                    return false;
                break;
            case "arc":
                var expectedStart = AngleDegrees(expected, "start", 0);
                var expectedEnd = AngleDegrees(expected, "end", 360);
                var actualStart = specific.GetProperty("start_angle_deg").GetDouble();
                var actualEnd = specific.GetProperty("end_angle_deg").GetDouble();
                var bothFullCircle = Math.Abs(NormalizeAngle(expectedEnd - expectedStart)) < 0.000001 && Math.Abs(NormalizeAngle(actualEnd - actualStart)) < 0.000001;
                if (!RelativeEqual("center_x_internal", "center_x_internal", originX) || !RelativeEqual("center_y_internal", "center_y_internal", originY) || !IntEqual("radius_internal", "radius_internal") || !IntEqual("width_internal", "width_internal") || (!bothFullCircle && (!AngleEqual("start", "start_angle_deg", 0) || !AngleEqual("end", "end_angle_deg", 360))))
                    return false;
                break;
            case "fill":
                if (!RelativeEqual("location_x_internal", "location_x_internal", originX) || !RelativeEqual("location_y_internal", "location_y_internal", originY) || !IntEqual("width_internal", "width_internal") || !IntEqual("length_internal", "length_internal") || !AngleEqual("rotation", "rotation_deg", 0))
                    return false;
                break;
            case "text":
                if (!string.Equals(RequiredString(expected, "text"), specific.GetProperty("underlying").GetString(), StringComparison.Ordinal) || !RelativeEqual("x_internal", "x_internal", originX, 0) || !RelativeEqual("y_internal", "y_internal", originY, 0) || !IntEqual("size_internal", "size_internal") || !IntEqual("width_internal", "width_internal") || !AngleEqual("rotation", "rotation_deg", 0))
                    return false;
                if (expected.TryGetProperty("font_name", out _) && !string.Equals(JsonFields.String(expected, "font_name"), specific.GetProperty("font_name").GetString(), StringComparison.Ordinal))
                    return false;
                foreach (var pair in new[] { ("mirror", "mirror"), ("bold", "bold"), ("italic", "italic"), ("multiline", "multiline"), ("use_ttf", "use_ttf"), ("inverted", "inverted"), ("use_inverted_rectangle", "use_inverted_rectangle"), ("word_wrap", "word_wrap"), ("disable_special_string_conversion", "disable_special_string_conversion") })
                    if (expected.TryGetProperty(pair.Item1, out _) && JsonFields.Bool(expected, pair.Item1, false) != specific.GetProperty(pair.Item2).GetBoolean())
                        return false;
                foreach (var pair in new[] { ("font_id", "font_id"), ("inverted_border_internal", "inverted_border_internal"), ("charset", "charset"), ("ttf_text_width_internal", "ttf_text_width_internal"), ("ttf_text_height_internal", "ttf_text_height_internal"), ("inverted_rect_width_internal", "inverted_rect_width_internal"), ("inverted_rect_height_internal", "inverted_rect_height_internal"), ("ttf_inverted_justify", "ttf_inverted_justify"), ("ttf_offset_internal", "ttf_offset_internal"), ("text_kind", "text_kind"), ("multiline_width_internal", "multiline_width_internal"), ("multiline_height_internal", "multiline_height_internal"), ("multiline_auto_position", "multiline_auto_position"), ("border_space_type", "border_space_type") })
                    if (expected.TryGetProperty(pair.Item1, out _) && !IntEqual(pair.Item1, pair.Item2))
                        return false;
                break;
            case "region":
                if (!string.Equals(PresentString(expected, "name"), specific.GetProperty("name").GetString() ?? "", StringComparison.Ordinal) || JsonFields.Int(expected, "region_kind") != specific.GetProperty("region_kind").GetInt32())
                    return false;
                if (!ContourMatches(expected.GetProperty("main_contour_internal"), specific.GetProperty("main_contour").GetProperty("points")))
                    return false;
                var expectedHoles = expected.TryGetProperty("holes_internal", out var holes) ? holes.EnumerateArray().ToArray() : [];
                var actualHoles = specific.GetProperty("holes").EnumerateArray().ToArray();
                if (expectedHoles.Length != actualHoles.Length || expectedHoles.Where((hole, index) => !ContourMatches(hole, actualHoles[index].GetProperty("points"))).Any())
                    return false;
                break;
            case "component-body":
                if (!IntEqual("standoff_height_internal", "standoff_height_internal", 0))
                    return false;
                if (expected.TryGetProperty("override_color", out _) && JsonFields.Bool(expected, "override_color", false) != specific.GetProperty("override_color").GetBoolean())
                    return false;
                if (expected.TryGetProperty("color_3d", out _) && (uint)JsonFields.Int(expected, "color_3d") != specific.GetProperty("color_3d").GetUInt32())
                    return false;
                break;
        }
        return true;
    }

    private static void ConfigureRegion(PCB.IPCB_ServerInterface server, PCB.IPCB_Region region, JsonElement item)
    {
        PCB.IPCB_Contour Contour(JsonElement points)
        {
            var result = PCB.IPCB_ServerInterfaceHelper.PCBContourFactory(server) ?? throw new ApiException(422, "CONTOUR_CREATE_FAILED", "library region");
            foreach (var point in PointRing(points, null, 3))
                result.AddPoint(point[0], point[1]);
            return result;
        }
        var outer = Contour(item.GetProperty("main_contour_internal"));
        var holes = item.TryGetProperty("holes_internal", out var values) ? values.EnumerateArray().ToArray() : [];
        if (holes.Length == 0)
            PCB.IPCB_RegionHelper.SetOutlineContour(region, outer);
        else
        {
            var polygon = PCB.IPCB_ServerInterfaceHelper.PCBGeometricPolygonFactory(server) ?? throw new ApiException(422, "GEOMETRIC_POLYGON_CREATE_FAILED", "library region");
            PCB.IPCB_GeometricPolygonHelper.AddContourIsHole(polygon, outer, false);
            foreach (var hole in holes)
                PCB.IPCB_GeometricPolygonHelper.AddContourIsHole(polygon, Contour(hole), true);
            PCB.IPCB_RegionHelper.SetGeometricPolygon(region, polygon);
        }
        region.SetState_Name(PresentString(item, "name"));
        region.SetState_Kind(JsonFields.Int(item, "region_kind"));
    }

    /// <summary>F05: writes pad custom shapes (free polygon shape_kind 0 only) as one region per pad layer in the pad-local frame
    /// (IPCB_CustomPadShape.SetProperty_CustomShape + CustomShapeKind). Parametric kinds (rounded/chamfered/donut/finger)
    /// are refused: their outline is derived from parameters this IR does not carry.</summary>
    private static void ApplyOwnedCustomShapes(PCB.IPCB_ServerInterface server, PCB.IPCB_Primitive primitive, JsonElement item)
    {
        if (item.TryGetProperty("custom_shapes", out var shapes) && AltiumCast.Pcb<PCB.IPCB_Pad>(primitive, "ePadObject") is { } pad)
            ApplyPadCustomShapes(server, pad, shapes);
    }

    private static void ApplyPadCustomShapes(PCB.IPCB_ServerInterface server, PCB.IPCB_Pad pad, JsonElement shapes)
    {
        if (shapes.ValueKind == JsonValueKind.Null)
            return;
        if (shapes.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "PAD_CUSTOM_SHAPES_INVALID", "custom_shapes must be an array");
        if (pad is not PCB.IPCB_CustomPadShape custom)
            throw new ApiException(422, "PAD_CUSTOM_SHAPE_UNAVAILABLE", pad.GetState_Name());
        foreach (var spec in shapes.EnumerateArray())
        {
            JsonFields.Only(spec, "custom_shapes item", "layer", "shape_kind", "main_contour_internal", "holes_internal");
            var layerName = JsonFields.String(spec, "layer");
            var layerIndex = Array.FindIndex(LibraryActions.PadShapeLayers, layer => layer.Name == layerName);
            if (layerIndex < 0)
                throw new ApiException(400, "PAD_CUSTOM_SHAPE_LAYER_INVALID", layerName ?? "", new { allowed = new[] { "top", "mid", "bottom" } });
            var kind = JsonFields.Int(spec, "shape_kind", 0);
            if (kind != 0)
                throw new ApiException(422, "PAD_CUSTOM_SHAPE_KIND_UNSUPPORTED", "only free-polygon custom pad shapes (shape_kind 0) are written", new { pad = pad.GetState_Name(), layer = layerName, shape_kind = kind });
            var region = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("eRegionObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_Region
                ?? throw new ApiException(422, "PRIMITIVE_CREATE_FAILED", "pad custom shape region");
            PCB.IPCB_Contour Contour(JsonElement points)
            {
                var result = PCB.IPCB_ServerInterfaceHelper.PCBContourFactory(server) ?? throw new ApiException(422, "CONTOUR_CREATE_FAILED", "pad custom shape");
                foreach (var point in PointRing(points, null, 3))
                    result.AddPoint(point[0], point[1]);
                return result;
            }
            var outer = Contour(spec.GetProperty("main_contour_internal"));
            var holes = spec.TryGetProperty("holes_internal", out var values) ? values.EnumerateArray().ToArray() : [];
            if (holes.Length == 0)
                PCB.IPCB_RegionHelper.SetOutlineContour(region, outer);
            else
            {
                var polygon = PCB.IPCB_ServerInterfaceHelper.PCBGeometricPolygonFactory(server) ?? throw new ApiException(422, "GEOMETRIC_POLYGON_CREATE_FAILED", "pad custom shape");
                PCB.IPCB_GeometricPolygonHelper.AddContourIsHole(polygon, outer, false);
                foreach (var hole in holes)
                    PCB.IPCB_GeometricPolygonHelper.AddContourIsHole(polygon, Contour(hole), true);
                PCB.IPCB_RegionHelper.SetGeometricPolygon(region, polygon);
            }
            var v7 = new PCB.V7_LayerBase { ID = LibraryActions.PadShapeLayers[layerIndex].Id };
            custom.SetProperty_CustomShapeKind(v7, kind);
            custom.SetProperty_CustomShape(v7, region);
            var pad4 = (PCB.IPCB_Pad4)(object)pad;
            var linked = false;
            if (!pad4.HasCustomShapes())
            {
                pad4.LinkCustomShape(region);
                linked = true;
            }
            // RegionShapeOnLayer may stay null inside the edit scope; the post-save readback (PadCustomShapesMatch) is the proof.
            if (!pad4.HasCustomShapes())
                throw new ApiException(422, "PAD_CUSTOM_SHAPE_NOT_APPLIED", "the pad did not keep its custom shape", new { pad = pad.GetState_Name(), layer = layerName, linked });
        }
    }

    /// <summary>F05 readback: expected custom_shapes (absent = none) equal the live pad's, layer, kind and every point.</summary>
    internal static bool PadCustomShapesMatch(JsonElement expected, JsonElement specific) => Etch.LibraryCompare.CustomShapesMatch(expected, specific);

    private static int[][] PointRing(JsonElement owner, string? name, int minimum)
    {
        var value = name is null ? owner : owner.TryGetProperty(name, out var found) ? found : throw new ApiException(400, "FIELD_REQUIRED", name);
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < minimum)
            throw new ApiException(400, "POINT_RING_INVALID", name ?? "point ring");
        return value.EnumerateArray().Select(point => point.ValueKind == JsonValueKind.Array && point.GetArrayLength() == 2 ? new[] { point[0].GetInt32(), point[1].GetInt32() } : throw new ApiException(400, "INTEGER_POINT_REQUIRED", name ?? "point ring")).ToArray();
    }

    private static bool ContourMatches(JsonElement expected, JsonElement actual)
    {
        var left = PointRing(expected, null, 3);
        var right = actual.EnumerateArray().Select(point => new[] { point.GetProperty("x_internal").GetInt32(), point.GetProperty("y_internal").GetInt32() }).ToArray();
        return left.Length == right.Length && !left.Where((point, index) => point[0] != right[index][0] || point[1] != right[index][1]).Any();
    }

    private static double Finite(JsonElement owner, string name) => owner.TryGetProperty(name, out var value) ? Finite(value) : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static double Finite(JsonElement value)
    {
        double result;
        if (value.ValueKind == JsonValueKind.Number)
            result = value.GetDouble();
        else if (value.ValueKind == JsonValueKind.String)
        {
            if (!double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out result))
                throw new ApiException(400, "FINITE_NUMBER_REQUIRED", value.GetString() ?? "");
        }
        else
            throw new ApiException(400, "FINITE_NUMBER_REQUIRED", value.GetRawText());
        if (!double.IsFinite(result))
            throw new ApiException(400, "FINITE_NUMBER_REQUIRED", value.GetRawText());
        return result;
    }

    private static Request Parse(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PARAMS", "library plan/apply requires an object.");
        JsonFields.Only(parameters, "library plan/apply params", "path", "expected_sha256", "operations", "allow_delete");
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "path"));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        if (!path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "LIBRARY_KIND_NOT_PROMOTED", "Transactional apply currently requires PcbLib.");
        var expected = RequiredString(parameters, "expected_sha256");
        if (!parameters.TryGetProperty("operations", out var operationsValue) || operationsValue.ValueKind != JsonValueKind.Array || operationsValue.GetArrayLength() == 0)
            throw new ApiException(400, "OPERATIONS_REQUIRED", "operations must be a non-empty array.");
        var operations = new List<Operation>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in operationsValue.EnumerateArray())
        {
            JsonFields.Only(value, "library operation", "action", "name", "target_name", "description", "primitives", "description_only", ComponentKinds.Field);
            var action = RequiredString(value, "action").ToLowerInvariant();
            if (action is not ("create" or "update" or "delete"))
                throw new ApiException(400, "INVALID_OPERATION", action);
            var name = NativeStorageKeyPolicy.RequireSafe(RequiredString(value, "name"), "name");
            if (!names.Add(name))
                throw new ApiException(400, "DUPLICATE_RESOURCE", name);
            var description = JsonFields.String(value, "description", "") ?? "";
            var primitives = value.TryGetProperty("primitives", out var primitiveValue) ? primitiveValue.ValueKind == JsonValueKind.Array ? primitiveValue.EnumerateArray().Select(item => item.Clone()).ToArray() : throw new ApiException(400, "INVALID_FIELD_TYPE", "primitives must be an array.") : [];
            var componentKind = ComponentKinds.Requested(value);
            if (action == "delete" && (value.TryGetProperty("description", out _) || value.TryGetProperty("primitives", out _) || value.TryGetProperty(ComponentKinds.Field, out _)))
                throw new ApiException(400, "DELETE_PAYLOAD_FORBIDDEN", "Delete operations accept only action and name.");
            if (action != "delete" && primitives.Length == 0)
                throw new ApiException(400, "PRIMITIVES_REQUIRED", $"{action} operation {name} requires at least one primitive.");
            if (action != "delete")
                foreach (var primitive in primitives)
                    ValidatePrimitiveSpec(RequiredString(primitive, "kind").ToLowerInvariant(), primitive);
            var descriptionOnly = JsonFields.Bool(value, "description_only", false);
            if (descriptionOnly && action != "update")
                throw new ApiException(400, "DESCRIPTION_ONLY_REQUIRES_UPDATE", name);
            var targetName = JsonFields.String(value, "target_name");
            if (targetName is not null)
            {
                NativeStorageKeyPolicy.RequireSafe(targetName, "target_name");
                if (action != "update")
                    throw new ApiException(400, "TARGET_NAME_REQUIRES_UPDATE", name);
            }
            operations.Add(new(action, name, targetName, description, primitives, descriptionOnly, componentKind));
        }
        var allowDelete = JsonFields.Bool(parameters, "allow_delete", false);
        return new(path, expected, operations.ToArray(), allowDelete);
    }

    /// <summary>A string field that must be present but may be empty: Altium regions are normally unnamed and are
    /// identified by unique_id like every other unnamed primitive.</summary>
    private static string PresentString(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static int Int(JsonElement value, string name, int? fallback = null) => JsonFields.Int(value, name, fallback);
    private static double Double(JsonElement value, string name, double fallback) => value.TryGetProperty(name, out var item) ? Finite(item) : fallback;
    private static double AngleDegrees(JsonElement value, string prefix, double fallback = 0)
    {
        if (value.TryGetProperty(prefix + "_udeg", out var microdegrees))
        {
            if (microdegrees.ValueKind != JsonValueKind.Number || !microdegrees.TryGetInt64(out var integer))
                throw new ApiException(400, "INVALID_FIELD_TYPE", prefix + "_udeg must be an integer microdegree value.");
            return integer / 1_000_000d;
        }
        return Double(value, prefix + "_deg", fallback);
    }
    private static double NormalizeAngle(double value)
    {
        var normalized = value % 360d;
        return normalized < 0 ? normalized + 360d : normalized;
    }
    private static int Layer(string? value) => RenderLayerResolver.NameKey(value ?? "TopLayer") switch
    {
        "toplayer" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer"),
        "bottomlayer" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer"),
        "multilayer" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer"),
        "topoverlay" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopOverlay"),
        "bottomoverlay" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomOverlay"),
        "toppaste" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopPaste"),
        "bottompaste" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomPaste"),
        "topsolder" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopSolder"),
        "bottomsolder" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomSolder"),
        "mechanical1" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical1"),
        "mechanical2" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical2"),
        "mechanical3" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical3"),
        "mechanical4" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical4"),
        "mechanical5" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical5"),
        "mechanical6" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical6"),
        "mechanical7" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical7"),
        "mechanical8" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical8"),
        "mechanical9" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical9"),
        "mechanical11" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical11"),
        "mechanical10" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical10"),
        "mechanical12" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical12"),
        "mechanical13" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical13"),
        "mechanical15" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical15"),
        "mechanical14" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical14"),
        "mechanical16" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical16"),
        _ => throw new ApiException(400, "UNKNOWN_LAYER", value ?? "")
    };
    private static PCB.TShape Shape(string? value) => (value ?? "rectangular").Replace("_", "").Replace("-", "").ToLowerInvariant() switch { "rect" or "rectangular" or "erectangular" => AltiumEnum.Value<PCB.TShape>("eRectangular"), "round" or "rounded" or "erounded" => AltiumEnum.Value<PCB.TShape>("eRounded"), "octagon" or "octagonal" or "eoctagonal" => AltiumEnum.Value<PCB.TShape>("eOctagonal"), "roundrect" or "roundedrectangular" or "eroundedrectangular" => AltiumEnum.Value<PCB.TShape>("eRoundedRectangular"), "custom" or "customshape" or "ecustomshape" => AltiumEnum.Value<PCB.TShape>("eCustomShape"), _ => throw new ApiException(400, "UNKNOWN_PAD_SHAPE", value ?? "") };
    private static PCB.TMaskExpansionMode MaskExpansionMode(string? value) => (value ?? "rule").ToLowerInvariant() switch
    {
        "rule" => AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Rule"),
        "manual" => AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual"),
        "none" or "no-mask" => AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask"),
        _ => throw new ApiException(400, "UNKNOWN_MASK_EXPANSION_MODE", value ?? "")
    };
    private static Basic.TV7_Layer RawLayer(PCB.V7_LayerBase value) => new()
    {
        ID = value.GetID(),
        Species = value.GetSpecies(),
        Genus = value.GetGenus(),
        Family = value.GetFamily(),
        Ord = value.GetOrd(),
        N = value.GetN(),
        Flags = value.GetFlags()
    };
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
    private static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static bool IsSchLib(JsonElement parameters) => parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String &&
        (path.GetString() ?? "").EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase);
    private static void ClosePath(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var open = IClientHelper.GetDocumentByPath(client, path);
            if (open is null)
                return;
            IClientHelper.CloseDocument(client, open);
            System.Threading.Thread.Sleep(50);
        }
        if (IClientHelper.GetDocumentByPath(client, path) is not null)
            throw new ApiException(422, "PCBLIB_CLOSE_FAILED", path);
    }
    private sealed record Request(string Path, string ExpectedSha256, Operation[] Operations, bool AllowDelete);
    private sealed record Operation(string Action, string Name, string? TargetName, string Description, JsonElement[] Primitives, bool DescriptionOnly, string ComponentKind = ComponentKinds.Default)
    {
        internal string ResultName => TargetName ?? Name;
    }
    private sealed record PadSeedKey(bool PasteEnabled, PCB.TMaskExpansionMode PasteMode, int PasteExpansion, PCB.TMaskExpansionMode SolderMode, int SolderExpansion)
    {
        // A fresh factory pad does not expose IPCB_Pad.Cache until native
        // registration. The factory defaults already represent rule/zero/
        // enabled exactly, so touching that cache is both unnecessary and, on
        // some pad kinds, rejected by AD. Only non-default serialized cache
        // state needs a seed/write path.
        internal bool RequiresCacheWrite => !PasteEnabled || PasteMode != AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Rule") || PasteExpansion != 0 || SolderMode != AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Rule") || SolderExpansion != 0;
        internal bool RequiresSeed => !PasteEnabled || PasteMode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask") || SolderMode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask");
        internal bool HasCompatibleOpaqueState(PadSeedKey desired) => PasteEnabled == desired.PasteEnabled &&
            (PasteMode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask")) == (desired.PasteMode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask")) &&
            (SolderMode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask")) == (desired.SolderMode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask"));
        internal long DistanceFrom(PadSeedKey desired) => (PasteMode == desired.PasteMode ? 0 : 1) + (SolderMode == desired.SolderMode ? 0 : 1) +
            Math.Abs((long)PasteExpansion - desired.PasteExpansion) + Math.Abs((long)SolderExpansion - desired.SolderExpansion);
        internal static PadSeedKey From(PCB.IPCB_Primitive2 value) => new(value.GetState_PasteMaskEnabled(), PCB.IPCB_Primitive2Helper.GetState_PasteMaskExpansionMode(value),
            value.GetState_PasteMaskExpansion(), PCB.IPCB_Primitive2Helper.GetState_SolderMaskExpansionMode(value), value.GetState_SolderMaskExpansion());
        internal static PadSeedKey From(JsonElement value) => new(JsonFields.Bool(value, "paste_mask_enabled", true), MaskExpansionMode(JsonFields.String(value, "paste_mask_expansion_mode", "rule")),
            JsonFields.Int(value, "paste_mask_expansion_internal", 0), MaskExpansionMode(JsonFields.String(value, "solder_mask_expansion_mode", "rule")), JsonFields.Int(value, "solder_mask_expansion_internal", 0));
    }
    private sealed record ViaSeedKey(bool PasteEnabled, PCB.TMaskExpansionMode PasteMode, int PasteExpansion, PCB.TMaskExpansionMode SolderMode, int SolderExpansion, bool TentingTop, bool TentingBottom, bool SolderFromHoleEdge)
    {
        internal bool RequiresSeed => !PasteEnabled || PasteMode != AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Rule") || PasteExpansion != 0 || SolderMode != AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Rule") || SolderExpansion != 0 || TentingTop || TentingBottom || SolderFromHoleEdge;
        internal static ViaSeedKey From(PCB.IPCB_Via value)
        {
            var primitive2 = (PCB.IPCB_Primitive2)value;
            return new(primitive2.GetState_PasteMaskEnabled(), PCB.IPCB_Primitive2Helper.GetState_PasteMaskExpansionMode(primitive2), primitive2.GetState_PasteMaskExpansion(),
                PCB.IPCB_Primitive2Helper.GetState_SolderMaskExpansionMode(primitive2), primitive2.GetState_SolderMaskExpansion(), value.GetState_IsTenting_Top(), value.GetState_IsTenting_Bottom(), value.GetState_SolderMaskExpansionFromHoleEdge());
        }
        internal static ViaSeedKey From(JsonElement value) => new(JsonFields.Bool(value, "paste_mask_enabled", true), MaskExpansionMode(JsonFields.String(value, "paste_mask_expansion_mode", "rule")),
            JsonFields.Int(value, "paste_mask_expansion_internal", 0), MaskExpansionMode(JsonFields.String(value, "solder_mask_expansion_mode", "rule")), JsonFields.Int(value, "solder_mask_expansion_internal", 0),
            JsonFields.Bool(value, "tenting_top", false), JsonFields.Bool(value, "tenting_bottom", false), JsonFields.Bool(value, "solder_mask_expansion_from_hole_edge", false));
    }
}
