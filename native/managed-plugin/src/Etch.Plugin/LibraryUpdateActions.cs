using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// Update placed parts from their library ("Update From Libraries"), as a hash-bound plan/apply pair, through typed
/// public SDK calls only. Schematic: each placed component whose library reference exists in the given SchLib is
/// compared with the library symbol (pins, graphics, parameters, footprint/model links); apply replaces exactly the
/// listed components with a copy of the library symbol, keeping the unique ID (the PCB link), placement, part,
/// designator, instance-only parameters and the location/visibility of every kept text. PCB: each placed footprint
/// whose pattern exists in the given PcbLib is compared with the library footprint (pads in the footprint frame,
/// primitive kinds, 3D bodies); apply swaps the primitives of exactly the listed footprints for copies of the library footprint
/// (IPCB_PrimitiveHelper.Replicate, IPCB_Group/IPCB_Board Add/RemovePCBObject) and restores pad nets by pad name. Both save, close, reopen and read back; everything not listed must stay identical.
/// </summary>
internal static class LibraryUpdateActions
{
    private const string SchPlanSchema = "org.etch.schematic-parts-update-plan";
    private const string PcbPlanSchema = "org.etch.pcb-footprints-update-plan";
    private const string Version = "1.0.0";

    // ---------------------------------------------------------------- schematic

    internal static object SchematicPlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.parts_update.plan params", "path", "library_path", "expected_sha256", "designators", "keep_parameters", "artifact_path");
        var (path, library) = SchPaths(parameters);
        RequireHash(path, Required(parameters, "expected_sha256"));
        var document = OpenSch(client, path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "schematic.parts_update.plan", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var plan = BuildSchPlan(client, path, library, Designators(parameters), Keep(parameters));
        return InspectionArtifacts.Complete(parameters, guard.Seal(new
        {
            plan,
            plan_hash = plan["content_hash"]!.GetValue<string>(),
            operation_count = plan["operations"]!.AsArray().Count,
            unchanged_count = plan["unchanged"]!.AsArray().Count,
            authority = "typed ISch_Lib/ISch_Component comparison (pins in the symbol frame, graphics by kind, parameters, model links)"
        }));
    }

    internal static object SchematicApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.parts_update.apply params", "path", "library_path", "expected_sha256", "expected_plan_hash", "designators", "keep_parameters");
        var (path, library) = SchPaths(parameters);
        var expected = Required(parameters, "expected_sha256");
        RequireHash(path, expected);
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open document
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified() && !OpenedModifiedDocuments.OpenedByThisJob(path))
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to update an already-modified SchDoc.", new { path });
        _ = OpenSch(client, path);
        var plan = BuildSchPlan(client, path, library, Designators(parameters), Keep(parameters));
        var planHash = plan["content_hash"]!.GetValue<string>();
        if (!FixedHash(Required(parameters, "expected_plan_hash"), planHash))
            throw new ApiException(409, "PARTS_UPDATE_PLAN_STALE", "The parts-update plan no longer matches the SchDoc and library.", new { expected = Required(parameters, "expected_plan_hash"), actual = planHash });
        var operations = plan["operations"]!.AsArray().OfType<JsonObject>().ToArray();
        var listed = operations.Select(value => value["stable_id"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var beforeOthers = SchCensus(path, listed);
        if (operations.Length == 0)
            return new { status = "no-op", path, input_sha256 = expected, output_sha256 = expected, plan_hash = planHash, applied_count = 0 };
        AutomationModule.LeaseDocumentPaths([path]);
        var backup = Backup(path);
        var phase = "open";
        try
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            var lib = OpenSchLib(client, library);
            var placed = SchComponents(schematic).ToDictionary(value => value.GetState_UniqueId(), StringComparer.OrdinalIgnoreCase);
            var applied = new List<object>();
            foreach (var operation in operations)
            {
                var stableId = operation["stable_id"]!.GetValue<string>();
                phase = "replace:" + stableId;
                var old = placed[stableId];
                var source = SCH.ISch_LibHelper.GetState_SchComponentByLibRef(lib, old.GetState_LibReference()) ?? throw new ApiException(404, "SCHLIB_COMPONENT_NOT_FOUND", old.GetState_LibReference());
                ReplaceComponent(schematic, old, source, Keep(parameters));
                applied.Add(new { stable_id = stableId, designator = operation["designator"]!.GetValue<string>() });
            }
            phase = "save";
            schematic.GraphicallyInvalidate();
            var document = IClientHelper.GetDocumentByPath(client, path) ?? throw new ApiException(422, "SCHDOC_NOT_OPEN", path);
            document.SetModified(true);
            PcbPreSave.Clear(document);
            if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                throw new ApiException(422, "SCHDOC_SAVE_REJECTED", path);
            phase = "close";
            Close(client, path);
            phase = "reopen";
            _ = OpenSch(client, path);
            phase = "readback";
            var second = BuildSchPlan(client, path, library, Designators(parameters), Keep(parameters));
            var remaining = second["operations"]!.AsArray().OfType<JsonObject>().Select(value => value["stable_id"]!.GetValue<string>()).ToArray();
            if (remaining.Length != 0)
                throw new ApiException(422, "PARTS_UPDATE_READBACK_MISMATCH", "Reopened SchDoc still differs from the library for updated parts.", new { remaining, second = second["operations"]!.DeepClone() });
            var afterOthers = SchCensus(path, listed);
            var churn = Churn(beforeOthers, afterOthers);
            if (churn.Length != 0)
                throw new ApiException(422, "PARTS_UPDATE_UNRELATED_CHURN", "Objects outside the plan changed.", churn);
            var preserved = PlacementCheck(plan, path);
            if (preserved.Length != 0)
                throw new ApiException(422, "PARTS_UPDATE_PLACEMENT_CHANGED", "An updated part lost its placement, part or designator.", preserved);
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = expected,
                output_sha256 = Hash(path),
                plan_hash = planHash,
                applied_count = applied.Count,
                applied,
                second_plan_empty = true,
                unrelated_objects_identical = true,
                authority = "typed ISch_BasicContainer.Replicate of the SchLib symbol, unique ID/placement/designator/instance parameters kept, safe-save, close/reopen re-plan readback, rollback"
            };
        }
        catch (Exception error)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            try
            {
                Close(client, path);
                File.Copy(backup, path, true);
                if (!FileSha256.Matches(expected, Hash(path)))
                    throw new IOException("restored hash mismatch");
                reloaded &= priorDoc.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                priorDoc.Settle(client);
                rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Parts update failed and rollback could not be verified.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, backup }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // ROLLBACKSITES2
            throw new ApiException(422, "PARTS_UPDATE_ROLLED_BACK", "Parts update failed; the original SchDoc was restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, reloaded, phase, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup });
        }
    }

    private static JsonObject BuildSchPlan(IClient client, string path, string library, HashSet<string>? designators, HashSet<string> keep)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var lib = OpenSchLib(client, library);
        var operations = new JsonArray();
        var unchanged = new JsonArray();
        var notInLibrary = new JsonArray();
        foreach (var component in SchComponents(schematic).OrderBy(Designator, StringComparer.OrdinalIgnoreCase).ThenBy(value => value.GetState_UniqueId(), StringComparer.Ordinal))
        {
            var designator = Designator(component);
            if (designators is not null && !designators.Contains(designator))
                continue;
            var source = SCH.ISch_LibHelper.GetState_SchComponentByLibRef(lib, component.GetState_LibReference());
            if (source is null)
            {
                notInLibrary.Add(designator);
                continue;
            }
            var changes = new JsonObject();
            var placedSymbol = SymbolSignature(component);
            var librarySymbol = SymbolSignature(source);
            if (placedSymbol != librarySymbol)
                changes["symbol"] = new JsonObject { { "before", placedSymbol }, { "after", librarySymbol } };
            var placedParameters = ParameterValues(component);
            var libraryParameters = ParameterValues(source);
            var parameterChanges = new JsonArray();
            foreach (var (name, value) in libraryParameters)
                if (keep.Contains(name) && placedParameters.ContainsKey(name))
                    continue;
                else if (!placedParameters.TryGetValue(name, out var current))
                    parameterChanges.Add(new JsonObject { { "name", name }, { "kind", "added" }, { "after", value } });
                else if (!string.Equals(current, value, StringComparison.Ordinal))
                    parameterChanges.Add(new JsonObject { { "name", name }, { "kind", "changed" }, { "before", current }, { "after", value } });
            if (parameterChanges.Count != 0)
                changes["parameters"] = parameterChanges;
            var placedModels = Models(component);
            var libraryModels = Models(source);
            if (!placedModels.SequenceEqual(libraryModels, StringComparer.Ordinal))
                changes["models"] = new JsonObject { { "before", new JsonArray(placedModels.Select(value => (JsonNode?)value).ToArray()) }, { "after", new JsonArray(libraryModels.Select(value => (JsonNode?)value).ToArray()) } };
            if (changes.Count == 0)
            {
                unchanged.Add(designator);
                continue;
            }
            var kept = placedParameters.Keys.Where(name => !libraryParameters.ContainsKey(name) || keep.Contains(name)).Order(StringComparer.Ordinal).ToArray();
            operations.Add(new JsonObject
            {
                { "stable_id", component.GetState_UniqueId() },
                { "designator", designator },
                { "lib_reference", component.GetState_LibReference() },
                { "placement", Placement(component) },
                { "changes", changes },
                { "instance_parameters_kept", new JsonArray(kept.Select(value => (JsonNode?)value).ToArray()) }
            });
        }
        var plan = new JsonObject
        {
            { "schema", SchPlanSchema },
            { "version", Version },
            { "path", path },
            { "input_sha256", Hash(path) },
            { "library_path", library },
            { "library_sha256", Hash(library) },
            { "keep_parameters", new JsonArray(keep.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray()) },
            { "operations", operations },
            { "unchanged", unchanged },
            { "not_in_library", notInLibrary }
        };
        plan["content_hash"] = HashText(plan.ToJsonString());
        return plan;
    }

    private static HashSet<string> Keep(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("keep_parameters", out var value))
            return new(StringComparer.OrdinalIgnoreCase);
        if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new ApiException(400, "INVALID_FIELD_TYPE", "keep_parameters must be an array of strings.");
        return value.EnumerateArray().Select(item => item.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static void ReplaceComponent(SCH.ISch_Document schematic, SCH.ISch_Component old, SCH.ISch_Component source, HashSet<string> keep)
    {
        var graphicalOld = (SCH.ISch_GraphicalObject)old;
        var location = SCH.ISch_GraphicalObjectHelper.GetState_Location(graphicalOld);
        var orientation = SCH.ISch_ComponentHelper.GetState_Orientation(old);
        var mirrored = old.GetState_IsMirrored();
        var partId = old.GetState_CurrentPartID();
        var displayMode = old.GetState_DisplayMode();
        var designatorLocked = old.GetState_DesignatorLocked();
        var partIdLocked = old.GetState_PartIdLocked();
        var uniqueId = old.GetState_UniqueId();
        var oldDesignator = SCH.ISch_ComponentHelper.GetState_SchDesignator(old);
        var designatorText = oldDesignator?.GetState_Text() ?? "";
        var oldTexts = TextStates(old);
        var oldParameters = ParameterObjects(old);
        var replacement = SCH.ISch_BasicContainerHelper.Replicate((SCH.ISch_BasicContainer)source) as SCH.ISch_Component ?? throw new ApiException(422, "SCH_COMPONENT_CLONE_FAILED", source.GetState_LibReference());
        var libraryParameterNames = ParameterValues(source).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        schematic.RemoveSchObject(old);
        replacement.SetState_UniqueId(uniqueId);
        schematic.RegisterSchObjectInContainer(replacement);
        if (!SchematicActions.ComponentSymbolChildrenPresent(source, replacement))
            SchematicActions.ReplicateMissingSymbolChildren(source, replacement);
        replacement.SetState_UniqueId(uniqueId);
        replacement.SetState_CurrentPartID(partId);
        replacement.SetState_DisplayMode(displayMode);
        if (mirrored)
        {
            var graphical = (SCH.ISch_GraphicalObject)replacement;
            SCH.ISch_GraphicalObjectHelper.Mirror(graphical, SCH.ISch_GraphicalObjectHelper.GetState_Location(graphical));
        }
        SCH.ISch_ComponentHelper.SetState_Orientation(replacement, orientation);
        ((SCHInterfaces.ISchComponent)replacement).MoveToXY(location.X, location.Y);
        SCH.ISch_ComponentHelper.GetState_SchDesignator(replacement)?.SetState_Text(designatorText);
        replacement.SetState_DesignatorLocked(designatorLocked);
        replacement.SetState_PartIdLocked(partIdLocked);
        // Instance-only parameters (not in the library symbol) and keep_parameters keep their instance values.
        var replacementParameters = ParameterObjects(replacement).GroupBy(pair => pair.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First().Parameter, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, parameter) in oldParameters)
        {
            if (libraryParameterNames.Contains(name) && !keep.Contains(name))
                continue;
            if (replacementParameters.TryGetValue(name, out var present))
                present.SetState_Text(parameter.GetState_Text() ?? "");
            else if (SCH.ISch_BasicContainerHelper.Replicate((SCH.ISch_BasicContainer)parameter) is { } clone)
                replacement.AddSchObject(clone);
        }
        // Every text that exists before and after keeps its location, visibility and rotation.
        var newTexts = TextObjects(replacement);
        foreach (var (key, state) in oldTexts)
            if (newTexts.TryGetValue(key, out var text))
            {
                ((SCH.ISch_GraphicalObject)text).SetState_Location(state.Location);
                if (As<SCH.ISch_ComplexText>(text) is { } complex)
                    complex.SetState_IsHidden(state.Hidden);
                if (As<SCH.ISch_Label>(text) is { } label)
                    SCH.ISch_LabelHelper.SetState_Orientation(label, (SCH.TRotationBy90)state.Orientation);
            }
        replacement.GraphicallyInvalidate();
    }

    private sealed record TextState(DXP.Point Location, bool Hidden, int Orientation);

    private static Dictionary<string, TextState> TextStates(SCH.ISch_Component component) =>
        TextObjects(component).ToDictionary(pair => pair.Key, pair => new TextState(SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)pair.Value), As<SCH.ISch_ComplexText>(pair.Value)?.GetState_IsHidden() == true, As<SCH.ISch_Label>(pair.Value) is { } label ? (int)label.Internal_GetState_Orientation() : 0), StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, SCH.ISch_BasicContainer> TextObjects(SCH.ISch_Component component)
    {
        var result = new Dictionary<string, SCH.ISch_BasicContainer>(StringComparer.OrdinalIgnoreCase);
        if (SCH.ISch_ComponentHelper.GetState_SchDesignator(component) is { } designator)
            result["designator"] = designator;
        foreach (var (name, parameter) in ParameterObjects(component))
            result.TryAdd("parameter:" + name, parameter);
        return result;
    }

    private static List<(string Name, SCH.ISch_Parameter Parameter)> ParameterObjects(SCH.ISch_Component component) =>
        SchematicActions.ComponentChildren(component).Where(child => child.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eParameter")).Select(child => (SCH.ISch_Parameter)child).Select(value => (value.GetState_Name() ?? "", value)).Where(value => value.Item1.Length > 0).ToList();

    private static SortedDictionary<string, string> ParameterValues(SCH.ISch_Component component)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, parameter) in ParameterObjects(component))
            result.TryAdd(name, parameter.GetState_Text() ?? "");
        return result;
    }

    private static string[] Models(SCH.ISch_Component component)
    {
        var typed = (SCHInterfaces.ISchComponent)component;
        var result = new List<string>();
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(component);
        if (iterator is null)
            return [];
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (child.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eImplementation"))
                    continue;
                var implementation = (SCH.ISch_Implementation)child;
                result.Add($"{implementation.GetState_ModelType()}:{implementation.GetState_ModelName()}{(implementation.GetState_IsCurrent() ? "*" : "")}");
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
        _ = typed;
        return [.. result.Order(StringComparer.Ordinal)];
    }

    /// <summary>Pins and graphics in the component's own frame. Rotation and mirror are factored out by taking the
    /// smallest text over the eight 90-degree frames, so the placement convention never shows as a change.</summary>
    private static string SymbolSignature(SCH.ISch_Component component)
    {
        var origin = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)component);
        var pins = new List<(string Key, long X, long Y)>();
        var kinds = new SortedDictionary<int, int>();
        foreach (var child in SchematicActions.ComponentChildren(component))
        {
            var id = child.Internal_GetState_ObjectId();
            if (id == (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
            {
                var pin = (SCH.ISch_Pin)child;
                var at = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)pin);
                pins.Add(($"{pin.GetState_Designator()}|{pin.GetState_Name()}|{(int)pin.Internal_GetState_Electrical()}|{pin.GetState_PinLength()}|{pin.GetState_OwnerPartId()}|{pin.GetState_IsHidden()}", (long)at.X - origin.X, (long)at.Y - origin.Y));
            }
            else if (!NonGraphicKinds.Contains(id))
                kinds[id] = kinds.GetValueOrDefault(id) + 1;
        }
        string? best = null;
        foreach (var mirror in new[] { false, true })
            for (var turn = 0; turn < 4; turn++)
            {
                var text = string.Join(";", pins.Select(pin =>
                {
                    var (x, y) = (mirror ? -pin.X : pin.X, pin.Y);
                    for (var step = 0; step < turn; step++)
                        (x, y) = (-y, x);
                    return $"{pin.Key}@{x},{y}";
                }).Order(StringComparer.Ordinal));
                if (best is null || string.CompareOrdinal(text, best) < 0)
                    best = text;
            }
        return $"pins={pins.Count} [{best}] graphics={string.Join(",", kinds.Select(pair => $"{pair.Key}x{pair.Value}"))} parts={component.GetState_PartCountNoPart0()}";
    }

    private static readonly HashSet<int> NonGraphicKinds = [(int)AltiumEnum.Value<SCH.TObjectId>("eParameter"), (int)AltiumEnum.Value<SCH.TObjectId>("eDesignator"), (int)AltiumEnum.Value<SCH.TObjectId>("eImplementation"), (int)AltiumEnum.Value<SCH.TObjectId>("eImplementationsList"), (int)AltiumEnum.Value<SCH.TObjectId>("eImplementationMap"), (int)AltiumEnum.Value<SCH.TObjectId>("eMapDefiner"), (int)AltiumEnum.Value<SCH.TObjectId>("eParameterList")];

    private static string Safe(Func<string> read)
    {
        try { return read(); }
        catch (System.Runtime.InteropServices.COMException) { return "n/a"; }
        catch (InvalidCastException) { return "n/a"; }
    }

    /// <summary>Interface test that tolerates COM proxies answering E_NOINTERFACE with an exception.</summary>
    private static T? As<T>(object value) where T : class
    {
        try { return value as T; }
        catch (System.Runtime.InteropServices.COMException) { return null; }
        catch (InvalidCastException) { return null; }
    }

    private static JsonObject Placement(SCH.ISch_Component component)
    {
        var at = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)component);
        return new JsonObject { { "at_internal", new JsonArray(at.X, at.Y) }, { "orientation", (int)SCH.ISch_ComponentHelper.GetState_Orientation(component) }, { "mirrored", component.GetState_IsMirrored() }, { "part_id", component.GetState_CurrentPartID() } };
    }

    private static object[] PlacementCheck(JsonObject plan, string path)
    {
        var server = SCH.GlobalVars.SchServer!;
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var now = SchComponents(schematic).ToDictionary(value => value.GetState_UniqueId(), StringComparer.OrdinalIgnoreCase);
        var bad = new List<object>();
        foreach (var operation in plan["operations"]!.AsArray().OfType<JsonObject>())
        {
            var id = operation["stable_id"]!.GetValue<string>();
            if (!now.TryGetValue(id, out var component))
            {
                bad.Add(new { stable_id = id, problem = "missing" });
                continue;
            }
            var placement = Placement(component);
            if (!JsonNode.DeepEquals(placement, operation["placement"]) || Designator(component) != operation["designator"]!.GetValue<string>())
                bad.Add(new { stable_id = id, expected = operation["placement"]!.DeepClone(), actual = placement, designator = Designator(component) });
        }
        return [.. bad];
    }

    /// <summary>Census of every schematic object that is not inside a listed component: kind, unique ID, descriptor.</summary>
    private static SortedDictionary<string, string> SchCensus(string path, HashSet<string> listed)
    {
        var server = SCH.GlobalVars.SchServer!;
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        // The children of a listed component are replaced with it (new primitives); they are not "other" objects.
        var excluded = new HashSet<string>(listed, StringComparer.OrdinalIgnoreCase);
        foreach (var component in SchComponents(schematic).Where(value => listed.Contains(value.GetState_UniqueId())))
            foreach (var child in SchematicActions.ComponentChildren(component))
                if (Safe(() => child.GetState_UniqueId() ?? "") is { Length: > 0 } childId && childId != "n/a")
                    excluded.Add(childId);
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
        var index = 0;
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                var objectId = item.Internal_GetState_ObjectId();
                var id = Safe(() => item.GetState_UniqueId() ?? "");
                if (excluded.Contains(id))
                    continue;
                var key = $"{objectId}:{(id.Length > 0 ? id : "#" + index++)}";
                var detail = Safe(() => SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)item) is var at ? $"{at.X},{at.Y}" : "");
                if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                {
                    var component = (SCH.ISch_Component)item;
                    detail += $"|{Designator(component)}|{component.GetState_LibReference()}|{SymbolSignature(component)}|{string.Join(",", ParameterValues(component).Select(pair => pair.Key + "=" + pair.Value))}|{string.Join(",", Models(component))}";
                }
                result[key] = detail;
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        return result;
    }

    private static SCH.ISch_Component[] SchComponents(SCH.ISch_Document schematic)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", "");
        var values = new List<SCH.ISch_Component>();
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                if (item.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    values.Add((SCH.ISch_Component)item);
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        return [.. values];
    }

    private static SCH.ISch_Lib OpenSchLib(IClient client, string library)
    {
        _ = IClientHelper.GetDocumentByPath(client, library) ?? IClientHelper.OpenDocument(client, "SCHLIB", library) ?? throw new ApiException(422, "SCHLIB_OPEN_FAILED", library);
        return SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(SCH.GlobalVars.SchServer!, library) as SCH.ISch_Lib ?? throw new ApiException(422, "SCHLIB_NATIVE_UNAVAILABLE", library);
    }

    private static (string Path, string Library) SchPaths(JsonElement parameters)
    {
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        var library = config.RequireAllowedPath(Required(parameters, "library_path"));
        if (!File.Exists(path) || !path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
        if (!File.Exists(library) || !library.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "SCHLIB_NOT_FOUND", library);
        return (path, library);
    }

    private static IServerDocument OpenSch(IClient client, string path) => OpenedModifiedDocuments.Open(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
    private static string Designator(SCH.ISch_Component component) => SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "";

    /// <summary>Design » Make Schematic Library: ISch_Document.CreateLibraryFromProject (quiet) writes one SchLib with
    /// every symbol the SchDoc's project uses; read back by opening it and listing the library references.</summary>
    internal static object MakeSchematicLibrary(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.library.make params", "path", "output_path");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        var output = config.RequireAllowedPath(Required(parameters, "output_path"));
        if (!File.Exists(path) || !path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
        if (!output.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "SCHLIB_EXTENSION_REQUIRED", output);
        if (File.Exists(output))
            throw new ApiException(409, "OUTPUT_EXISTS", output);
        var before = Hash(path);
        _ = OpenSch(client, path);
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(SCH.GlobalVars.SchServer!, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        AutomationModule.LeaseDocumentPaths([output]);
        var phase = "create";
        try
        {
        schematic.CreateLibraryFromProject(false, output, true);
        phase = "close-created";
        if (IClientHelper.GetDocumentByPath(client, output) is { } created)
        {
            PcbPreSave.Clear(created);
            if (!File.Exists(output) && !Etch.ProviderData.RestartRollbackCore.Sealed(created.DoSafeFileSave("")))
                throw new ApiException(422, "SCHLIB_SAVE_REJECTED", output);
            Close(client, output);
        }
        phase = "check";
        if (!File.Exists(output))
            throw new ApiException(422, "SCHLIB_NOT_WRITTEN", output);
        if (!Hash(path).Equals(before, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(500, "SOURCE_SCHDOC_MUTATED", path);
        phase = "open-library";
        var lib = OpenSchLib(client, output);
        phase = "iterate";
        var names = new List<string>();
        var iterator = SCH.ISch_LibHelper.SchLibIterator_Create(lib) ?? throw new ApiException(422, "SCHLIB_ITERATOR_UNAVAILABLE", output);
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                if (value.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    names.Add(((SCH.ISch_Component)value).GetState_LibReference());
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(lib, ref owned); }
        phase = "close";
        Close(client, output);
        return new { status = "created", path, output_path = output, sha256 = Hash(output), component_count = names.Count, lib_references = names.Order(StringComparer.Ordinal).ToArray(), authority = "ISch_Document.CreateLibraryFromProject(add=false, quiet=true), SchLib reopen readback" };
        }
        catch (Exception error) when (error is not ApiException) { throw new ApiException(422, "MAKE_SCHEMATIC_LIBRARY_FAILED", error.Message, new { phase, type = error.GetType().FullName }); }
    }

    // ---------------------------------------------------------------- PCB

    internal static object PcbPlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.footprints_update.plan params", "path", "library_path", "expected_sha256", "designators", "artifact_path");
        var (path, library) = PcbPaths(parameters);
        RequireHash(path, Required(parameters, "expected_sha256"));
        var document = OpenPcb(client, path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.footprints_update.plan", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var plan = BuildPcbPlan(client, path, library, Designators(parameters));
        return InspectionArtifacts.Complete(parameters, guard.Seal(new
        {
            plan,
            plan_hash = plan["content_hash"]!.GetValue<string>(),
            operation_count = plan["operations"]!.AsArray().Count,
            unchanged_count = plan["unchanged"]!.AsArray().Count,
            authority = "typed IPCB_Library footprint vs placed IPCB_Component comparison in the footprint frame"
        }));
    }

    internal static object PcbApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.footprints_update.apply params", "path", "library_path", "expected_sha256", "expected_plan_hash", "designators");
        var (path, library) = PcbPaths(parameters);
        var expected = Required(parameters, "expected_sha256");
        RequireHash(path, expected);
        DesignPcbStateActions.RequireWritablePcbDoc(client, path);
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open document
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified() && !OpenedModifiedDocuments.OpenedByThisJob(path))
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to update an already-modified PcbDoc.", new { path });
        _ = OpenPcb(client, path);
        var plan = BuildPcbPlan(client, path, library, Designators(parameters));
        var planHash = plan["content_hash"]!.GetValue<string>();
        if (!FixedHash(Required(parameters, "expected_plan_hash"), planHash))
            throw new ApiException(409, "FOOTPRINTS_UPDATE_PLAN_STALE", "The footprint-update plan no longer matches the PcbDoc and library.", new { expected = Required(parameters, "expected_plan_hash"), actual = planHash });
        var operations = plan["operations"]!.AsArray().OfType<JsonObject>().ToArray();
        if (operations.Length == 0)
            return new { status = "no-op", path, input_sha256 = expected, output_sha256 = expected, plan_hash = planHash, applied_count = 0 };
        var listed = operations.Select(value => value["designator"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var beforeOthers = PcbCensus(path, listed);
        AutomationModule.LeaseDocumentPaths([path]);
        var backup = Backup(path);
        var phase = "open";
        try
        {
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
            var objects = PcbRuleActions.Objects(board);
            var nets = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject")).Cast<PCB.IPCB_Net>().GroupBy(value => value.GetState_Name() ?? "", StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var components = PcbComponents(objects).ToDictionary(PcbDesignator, StringComparer.OrdinalIgnoreCase);
            var applied = new List<object>();
            var lib = LibraryActions.FindOrLoadPcbLibraryForRead(server, library) ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", library);
            {
                foreach (var operation in operations)
                {
                    var designator = operation["designator"]!.GetValue<string>();
                    phase = "reload:" + designator;
                    var component = components[designator];
                    var padNets = Pads(component).GroupBy(pad => pad.GetState_Name() ?? "").ToDictionary(group => group.Key, group => group.First().GetState_Net()?.GetState_Name() ?? "", StringComparer.OrdinalIgnoreCase);
                    if (IsBottom(component))
                        throw new ApiException(422, "FOOTPRINT_UPDATE_BOTTOM_SIDE_UNSUPPORTED", designator);
                    var footprint = PCB.IPCB_LibraryHelper.GetComponentByName(lib, component.GetState_Pattern()) ?? throw new ApiException(404, "FOOTPRINT_NOT_FOUND", component.GetState_Pattern());
                    ReplaceFootprint(board, component, footprint);
                    phase = "nets:" + designator;
                    var unresolved = new List<string>();
                    foreach (var pad in Pads(component))
                    {
                        if (!padNets.TryGetValue(pad.GetState_Name() ?? "", out var net) || net.Length == 0)
                            continue;
                        if (!nets.TryGetValue(net, out var native))
                        {
                            unresolved.Add($"{pad.GetState_Name()}={net} (net not found among {nets.Count})");
                            continue;
                        }
                        pad.BeginModify();
                        PCB.IPCB_PrimitiveHelper.SetState_Net(pad, native);
                        pad.EndModify();
                        ((PCB.IPCB_Group)native).AddPCBObject(pad);
                        if ((pad.GetState_Net()?.GetState_Name() ?? "") != net)
                            unresolved.Add($"{pad.GetState_Name()}={net} (not kept)");
                    }
                    if (unresolved.Count != 0)
                        throw new ApiException(422, "FOOTPRINT_PAD_NET_RESTORE_FAILED", designator, unresolved);
                    applied.Add(new { designator, pattern = component.GetState_Pattern() });
                }
            }
            // The swapped footprints' pads would otherwise save their nets' old connection lines, and the next open's
            // connectivity refresh would set the modified flag (PcbConnectionLines).
            var reanalyzeGeometry = new List<JsonObject>(); // REANALYZE1D H1: the guard reports into the reply
            phase = "reanalyze-nets";
            var reanalyzedNets = PcbConnectionLines.ReanalyzeNetsOfDesignators(board, listed, reanalyzeGeometry);
            phase = "save";
            var document = IClientHelper.GetDocumentByPath(client, path) ?? throw new ApiException(422, "PCBDOC_NOT_OPEN", path);
            document.SetModified(true);
            PcbPreSave.Clear(document);
            if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                throw new ApiException(422, "PCBDOC_SAVE_REJECTED", path);
            phase = "close";
            Close(client, path);
            phase = "reopen";
            _ = OpenPcb(client, path);
            phase = "readback";
            var second = BuildPcbPlan(client, path, library, Designators(parameters));
            var remaining = second["operations"]!.AsArray().OfType<JsonObject>().Select(value => value["designator"]!.GetValue<string>()).ToArray();
            if (remaining.Length != 0)
                throw new ApiException(422, "FOOTPRINTS_UPDATE_READBACK_MISMATCH", "Reopened PcbDoc still differs from the library for updated footprints.", new { remaining, second = second["operations"]!.DeepClone() });
            var bad = new List<object>();
            var reopened = PcbComponents(PcbRuleActions.Objects(PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path)!)).ToDictionary(PcbDesignator, StringComparer.OrdinalIgnoreCase);
            foreach (var operation in operations)
            {
                var designator = operation["designator"]!.GetValue<string>();
                var placement = PcbPlacement(reopened[designator]);
                if (!JsonNode.DeepEquals(placement, operation["placement"]))
                    bad.Add(new { designator, expected = operation["placement"]!.DeepClone(), actual = placement });
            }
            if (bad.Count != 0)
                throw new ApiException(422, "FOOTPRINTS_UPDATE_PLACEMENT_CHANGED", "An updated footprint lost its placement or pad nets.", bad);
            var churn = Churn(beforeOthers, PcbCensus(path, listed));
            if (churn.Length != 0)
                throw new ApiException(422, "FOOTPRINTS_UPDATE_UNRELATED_CHURN", "Objects outside the plan changed.", churn);
            return new
            {
                reanalyze_geometry = PcbConnectionLines.GeometryJson(reanalyzeGeometry),
                warnings = PcbConnectionLines.Warnings(reanalyzeGeometry),
                status = "applied",
                path,
                backup,
                input_sha256 = expected,
                output_sha256 = Hash(path),
                plan_hash = planHash,
                applied_count = applied.Count,
                applied,
                reanalyzed_nets = reanalyzedNets,
                second_plan_empty = true,
                unrelated_objects_identical = true,
                authority = "typed primitive swap (IPCB_PrimitiveHelper.Replicate of the PcbLib footprint, IPCB_Group/IPCB_Board Add/RemovePCBObject, component turned to 0 and back), pad nets restored by pad name, safe-save, close/reopen re-plan readback, rollback"
            };
        }
        catch (Exception error)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            try
            {
                Close(client, path);
                File.Copy(backup, path, true);
                if (!FileSha256.Matches(expected, Hash(path)))
                    throw new IOException("restored hash mismatch");
                reloaded &= priorDoc.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                priorDoc.Settle(client);
                rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Footprint update failed and rollback could not be verified.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, backup }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // ROLLBACKSITES2
            throw new ApiException(422, "FOOTPRINTS_UPDATE_ROLLED_BACK", "Footprint update failed; the original PcbDoc was restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, reloaded, phase, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup });
        }
    }

    private static JsonObject BuildPcbPlan(IClient client, string path, string library, HashSet<string>? designators)
    {
        if (PCB.GlobalVars.PCBServer is null)
            client.StartServer("PCB");
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var lib = LibraryActions.FindOrLoadPcbLibraryForRead(server, library) ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", library);
        var operations = new JsonArray();
        var unchanged = new JsonArray();
        var notInLibrary = new JsonArray();
        var signatures = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var component in PcbComponents(PcbRuleActions.Objects(board)).OrderBy(PcbDesignator, StringComparer.OrdinalIgnoreCase))
        {
            var designator = PcbDesignator(component);
            if (designators is not null && !designators.Contains(designator))
                continue;
            var pattern = component.GetState_Pattern() ?? "";
            if (!signatures.TryGetValue(pattern, out var librarySignature))
            {
                var footprint = PCB.IPCB_LibraryHelper.GetComponentByName(lib, pattern);
                librarySignature = footprint is null ? null : FootprintSignature((PCB.IPCB_Group)footprint, 0, 0, 0, false);
                signatures[pattern] = librarySignature;
            }
            if (librarySignature is null)
            {
                notInLibrary.Add(designator);
                continue;
            }
            var group = (PCB.IPCB_Group)component;
            var placedSignature = FootprintSignature(group, group.GetState_XLocation(), group.GetState_YLocation(), component.GetState_Rotation(), IsBottom(component));
            if (placedSignature == librarySignature)
            {
                unchanged.Add(designator);
                continue;
            }
            operations.Add(new JsonObject
            {
                { "designator", designator },
                { "pattern", pattern },
                { "placement", PcbPlacement(component) },
                { "changes", new JsonObject { { "footprint", new JsonObject { { "before", placedSignature }, { "after", librarySignature } } } } }
            });
        }
        var plan = new JsonObject
        {
            { "schema", PcbPlanSchema },
            { "version", Version },
            { "path", path },
            { "input_sha256", Hash(path) },
            { "library_path", library },
            { "library_sha256", Hash(library) },
            { "operations", operations },
            { "unchanged", unchanged },
            { "not_in_library", notInLibrary }
        };
        plan["content_hash"] = HashText(plan.ToJsonString());
        return plan;
    }

    /// <summary>Swap the footprint primitives of a placed (top-side) component for copies of the library footprint.
    /// The component is turned to 0 degrees first so the copies only need a translation; turning it back lets Altium
    /// rotate the new primitives with the component. Designator and comment texts stay; old pads leave their nets
    /// before removal.</summary>
    private static void ReplaceFootprint(PCB.IPCB_Board board, PCB.IPCB_Component component, PCB.IPCB_LibComponent footprint)
    {
        var group = (PCB.IPCB_Group)component;
        var rotation = component.GetState_Rotation();
        component.SetState_Rotation(0);
        var old = new List<PCB.IPCB_Primitive>();
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCB_PRIMITIVE_ITERATOR_UNAVAILABLE", "");
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (primitive.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eTextObject") && ((PCB.IPCB_Text)primitive is var text) && (text.IsDesignator() || text.IsComment()))
                    continue;
                old.Add(primitive);
            }
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        foreach (var primitive in old)
        {
            if (primitive.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
                PCB.IPCB_PrimitiveHelper.SetState_Net(primitive, null!);
            group.RemovePCBObject(primitive);
            board.RemovePCBObject(primitive);
        }
        var source = (PCB.IPCB_Group)footprint;
        var (dx, dy) = (group.GetState_XLocation() - source.GetState_XLocation(), group.GetState_YLocation() - source.GetState_YLocation());
        var copies = new List<PCB.IPCB_Primitive>();
        var libraryIterator = PCB.IPCB_GroupHelper.GroupIterator_Create(source) ?? throw new ApiException(422, "PCBLIB_PRIMITIVE_ITERATOR_UNAVAILABLE", footprint.GetState_Pattern());
        try
        {
            libraryIterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(libraryIterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(libraryIterator))
                copies.Add(PCB.IPCB_PrimitiveHelper.Replicate(primitive) ?? throw new ApiException(422, "FOOTPRINT_PRIMITIVE_COPY_FAILED", footprint.GetState_Pattern()));
        }
        finally { var owned = libraryIterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(source, ref owned); }
        foreach (var copy in copies)
        {
            copy.MoveByXY(dx, dy);
            board.AddPCBObject(copy);
            group.AddPCBObject(copy);
        }
        component.SetState_Rotation(rotation);
        component.GraphicallyInvalidate();
    }

    /// <summary>Pads (name, offset in the footprint frame to 1 um, sizes, shape, hole, layer side), other primitive kinds
    /// and 3D body model names. Placed footprints are brought back to the footprint frame (rotation, bottom-side flip).</summary>
    private static string FootprintSignature(PCB.IPCB_Group group, int originX, int originY, double rotation, bool bottom)
    {
        var pads = new List<string>();
        var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var bodies = new List<string>();
        var radians = -rotation * Math.PI / 180.0;
        var (cos, sin) = (Math.Cos(radians), Math.Sin(radians));
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCB_PRIMITIVE_ITERATOR_UNAVAILABLE", "");
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                var id = primitive.Internal_GetState_ObjectID();
                if (id == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject") && primitive is PCB.IPCB_Pad pad)
                {
                    double dx = pad.GetState_XLocation() - originX, dy = pad.GetState_YLocation() - originY;
                    var x = dx * cos - dy * sin;
                    var y = dx * sin + dy * cos;
                    if (bottom)
                        x = -x;
                    var padRotation = ((pad.GetState_Rotation() - rotation) % 180 + 180) % 180;
                    pads.Add(string.Create(CultureInfo.InvariantCulture, $"{pad.GetState_Name()}@{Um(x)},{Um(y)} r{Math.Round(padRotation, 1)} {(int)pad.Internal_GetState_TopShape()}:{Um(pad.GetState_TopXSize())}x{Um(pad.GetState_TopYSize())} h{Um(pad.GetState_HoleSize())} {Side(pad, bottom)}"));
                }
                else if (id == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject") && primitive is PCB.IPCB_ComponentBody body)
                    bodies.Add(PCB.IPCB_ComponentBodyHelper.GetModel(body)?.GetFileName() is { Length: > 0 } file ? file : "extruded");
                else
                {
                    var name = primitive.GetState_ObjectIDString() ?? id.ToString(CultureInfo.InvariantCulture);
                    kinds[name] = kinds.GetValueOrDefault(name) + 1;
                }
            }
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return $"pads={pads.Count} [{string.Join("; ", pads.Order(StringComparer.Ordinal))}] primitives={string.Join(",", kinds.Select(pair => $"{pair.Key}x{pair.Value}"))} bodies=[{string.Join(",", bodies.Order(StringComparer.Ordinal))}]";
    }

    private static string Side(PCB.IPCB_Pad pad, bool bottom)
    {
        var layer = ((PCB.TV6_Layer)pad.Internal_GetState_Layer()).ToString();
        if (!bottom)
            return layer;
        return layer switch { "eV6_TopLayer" => "eV6_BottomLayer", "eV6_BottomLayer" => "eV6_TopLayer", _ => layer };
    }

    private static string Um(double coord) => Math.Round(NativeUnits.CoordToMillimeters((int)Math.Round(coord)) * 1000).ToString(CultureInfo.InvariantCulture);
    private static bool IsBottom(PCB.IPCB_Component component) => ((PCB.TV6_Layer)((PCB.IPCB_Primitive)component).Internal_GetState_Layer()).ToString() == "eV6_BottomLayer";

    private static JsonObject PcbPlacement(PCB.IPCB_Component component)
    {
        var group = (PCB.IPCB_Group)component;
        var nets = Pads(component).Select(pad => $"{pad.GetState_Name()}={pad.GetState_Net()?.GetState_Name() ?? ""}").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return new JsonObject { { "x_internal", group.GetState_XLocation() }, { "y_internal", group.GetState_YLocation() }, { "rotation", Math.Round(((component.GetState_Rotation() % 360) + 360) % 360, 3) }, { "bottom", IsBottom(component) }, { "source_unique_id", component.GetState_SourceUniqueId() ?? "" }, { "pad_nets", string.Join(",", nets) } };
    }

    private static PCB.IPCB_Pad[] Pads(PCB.IPCB_Component component)
    {
        var group = (PCB.IPCB_Group)component;
        var pads = new List<PCB.IPCB_Pad>();
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCB_PRIMITIVE_ITERATOR_UNAVAILABLE", "");
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                if (primitive.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject") && primitive is PCB.IPCB_Pad pad)
                    pads.Add(pad);
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return [.. pads];
    }

    /// <summary>Every board object outside the listed footprints: kind, descriptor and (components) placement and footprint.</summary>
    private static SortedDictionary<string, string> PcbCensus(string path, HashSet<string> listed)
    {
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var counters = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var value in PcbRuleActions.Objects(board))
        {
            // DRC violation markers are derived from the geometry (re-made by the next DRC), not design objects.
            if (value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eViolationObject"))
                continue;
            var kind = value.GetState_ObjectIDString() ?? "";
            string detail;
            if (value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject") && value is PCB.IPCB_Component component)
            {
                if (listed.Contains(PcbDesignator(component)))
                    continue;
                var group = (PCB.IPCB_Group)component;
                detail = $"{PcbDesignator(component)}|{component.GetState_Pattern()}|{PcbPlacement(component).ToJsonString()}|{FootprintSignature(group, group.GetState_XLocation(), group.GetState_YLocation(), component.GetState_Rotation(), IsBottom(component))}";
            }
            else
            {
                if (value.GetState_InComponent() && PCB.IPCB_PrimitiveHelper.GetState_Component(value) is { } owner && listed.Contains(PcbDesignator(owner)))
                    continue;
                detail = value.GetState_DescriptorString() ?? "";
            }
            var stem = kind + ":" + detail;
            var n = counters.GetValueOrDefault(stem);
            counters[stem] = n + 1;
            result[stem + "#" + n] = "";
        }
        return result;
    }

    private static PCB.IPCB_Component[] PcbComponents(PCB.IPCB_Primitive[] objects) =>
        [.. objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>()];
    private static string PcbDesignator(PCB.IPCB_Component component) => PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? component.GetState_SourceDesignator() ?? "";

    private static (string Path, string Library) PcbPaths(JsonElement parameters)
    {
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        var library = config.RequireAllowedPath(Required(parameters, "library_path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        if (!File.Exists(library) || !library.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBLIB_NOT_FOUND", library);
        return (path, library);
    }

    private static IServerDocument OpenPcb(IClient client, string path) => IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);

    // ---------------------------------------------------------------- shared

    private static object[] Churn(SortedDictionary<string, string> before, SortedDictionary<string, string> after) =>
        [.. before.Keys.Except(after.Keys).Select(key => (object)new { removed_or_changed = key }).Concat(after.Keys.Except(before.Keys).Select(key => (object)new { added_or_changed = key })).Concat(before.Where(pair => after.TryGetValue(pair.Key, out var value) && value != pair.Value).Select(pair => (object)new { changed = pair.Key, before = pair.Value, after = after[pair.Key] })).Take(50)];

    private static HashSet<string>? Designators(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("designators", out var value))
            return null;
        if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new ApiException(400, "INVALID_FIELD_TYPE", "designators must be an array of strings.");
        return value.EnumerateArray().Select(item => item.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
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
        throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
    }

    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, $"{Path.GetFileName(path)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static bool FixedHash(string expected, string actual) => FileSha256.Matches(expected, actual);
    private static void RequireHash(string path, string expected)
    {
        var actual = Hash(path);
        if (!FixedHash(expected, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new { expected, actual });
    }
}
