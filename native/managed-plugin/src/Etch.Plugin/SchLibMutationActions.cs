using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

internal static class SchLibMutationActions
{
    internal static object Plan(JsonElement parameters)
    {
        var request = Parse(parameters);
        var actual = HashFile(request.Path);
        if (!FileSha256.Matches(request.ExpectedSha256, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Library changed after inspection.", new
            {
                expected = request.ExpectedSha256,
                actual
            });
        return new
        {
            status = "planned",
            path = request.Path,
            native_sha256 = actual,
            operation_count = request.Operations.Length,
            operations = request.Operations.Select((operation, index) => new { index, operation.Action, operation.Name, operation.TargetName, resource_type = "symbol", primitive_count = operation.Primitives.Length, destructive = operation.Action == "delete" }).ToArray(),
            preserves_unmanaged_resources = true,
            requires_expected_sha256 = true,
            authority = "hash-bound managed SchLib plan"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        using var profMutation = Prof.Span("library.mutation.schlib");
        var faultAfter = JsonFields.String(parameters, "fault_after");   // CLOSEAUDIT6: test-only rollback canary, fails right after the save
        if (faultAfter is not (null or "save"))
            throw new ApiException(400, "INVALID_FIELD_VALUE", "fault_after (test-only) accepts only \"save\".", new { field = "fault_after", value = faultAfter });
        var request = Parse(parameters, apply: true);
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
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified SchLib.", new
            {
                path = request.Path
            });
        var backupRoot = Path.Combine(Path.GetDirectoryName(request.Path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var backup = Path.Combine(backupRoot, Path.GetFileName(request.Path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(request.Path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(request.Path, backup); }
        var applied = new List<object>();
        try
        {
            var openDocument = IClientHelper.GetDocumentByPath(client, request.Path);
            var document = openDocument ?? IClientHelper.OpenDocument(client, "SCHLIB", request.Path) ?? throw new ApiException(422, "SCHLIB_OPEN_FAILED", request.Path);
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var library = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, request.Path) as SCH.ISch_Lib ?? throw new ApiException(422, "SCHLIB_NATIVE_UNAVAILABLE", request.Path);
            // Deletes run last: a new symbol is seeded by replicating an existing one, and AD26 cannot seed
            // from an empty library (deleting a new SchLib's placeholder first threw a NullReferenceException).
            RequireNoLibraryAliasConflict(library, request.Operations);
            foreach (var operation in request.Operations.OrderBy(operation => operation.Action == "delete" ? 1 : 0))
                using (Prof.Span("library.mutation.operation"))
                    applied.Add(ApplyOperation(server, library, operation));
            // Altium owns the internal registration pair behind the visible
            // Comment/designator objects.  Removing either object before save
            // makes the serializer recreate it on reopen.  Do one native save
            // and let the authoritative post-save state equality gate detect
            // any genuinely visible duplicate or semantic drift.
            using (Prof.Span("library.mutation.save"))
            using (EtchSelfWriteGuard.BeginSelfSave())
            {
                document.SetModified(true);
                PcbPreSave.Clear(document);
                { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            }
            EtchSelfWriteGuard.Note(request.Path);
            if (faultAfter == "save") throw new ApiException(500, "SCHLIB_FORCED_FAULT", "Test-only fault after the save (fault_after=save); the job rolls back.");
            ClosePath(client, request.Path);
            var reopened = IClientHelper.OpenDocument(client, "SCHLIB", request.Path) ?? throw new ApiException(500, "SCHLIB_REOPEN_FAILED", request.Path);
            var profReadback = Prof.Span("library.mutation.readback");
            var readback = LibraryActions.Inspect(client, JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                path = request.Path,
                include_primitives = false
            })).RootElement);
            using var readbackJson = JsonDocument.Parse(JsonSerializer.Serialize(readback));
            var names = readbackJson.RootElement.GetProperty("components").EnumerateArray().Select(value => value.GetProperty("name").GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var operation in request.Operations)
                if (operation.Action == "delete" ? names.Contains(operation.Name) : !names.Contains(operation.ResultName))
                    throw new ApiException(422, "SCHLIB_READBACK_MISMATCH", operation.ResultName);
            // Public inspection is deliberately capped at 5,000 primitives per
            // page. Large multipart symbols can exceed that (RK3588 currently
            // has more than 7,000). Read the complete library once, without the
            // transport cap, and index that authoritative native census. Doing
            // one census also avoids an O(resources^2) component lookup loop.
            profReadback.Dispose();
            object changed;
            using (Prof.Span("library.mutation.census"))
                changed = LibraryActions.InspectSchLib(request.Path, null, true, 0, int.MaxValue);
            using var changedJson = JsonDocument.Parse(JsonSerializer.Serialize(changed));
            var changedRoot = changedJson.RootElement;
            var changedComponents = changedRoot.GetProperty("components").EnumerateArray().ToDictionary(
                value => value.GetProperty("name").GetString()!, value => value.Clone(), StringComparer.OrdinalIgnoreCase);
            var inspectionComplete = !changedRoot.TryGetProperty("inspection_complete", out var complete) || complete.GetBoolean();
            var inspectionWarnings = changedRoot.TryGetProperty("inspection_warnings", out var warnings) ? warnings.Clone() : default;
            var changedOperations = request.Operations.Where(operation => operation.Action != "delete").ToArray();
            foreach (var operation in changedOperations)
            {
                if (!changedComponents.TryGetValue(operation.ResultName, out var component))
                    throw new ApiException(422, "SCHLIB_READBACK_MISMATCH", operation.ResultName);
                ValidateReadback(operation, component, inspectionComplete, inspectionWarnings);
            }
            reopened.SetModified(false);
            if (preexistingDocument is null)
                ClosePath(client, request.Path);
            var changedReadback = new
            {
                component_count = changedComponents.Count,
                primitive_count = changedComponents.Values.Sum(value => value.GetProperty("primitives").GetArrayLength()),
                inspection_complete = inspectionComplete
            };
            return new
            {
                status = "applied",
                path = request.Path,
                backup,
                input_sha256 = actual,
                output_sha256 = HashFile(request.Path),
                applied,
                readback,
                changed_readback = changedReadback,
                preserves_unmanaged_resources = true,
                authority = "AD26 typed ISch_Lib transaction plus safe-save/cache-eviction/close-reopen/read-back"
            };
        }
        catch (Exception applyError)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            try
            {
                var failedDocument = IClientHelper.GetDocumentByPath(client, request.Path);
                if (failedDocument is not null)
                    failedDocument.SetModified(false);
                ClosePath(client, request.Path);
                File.Copy(backup, request.Path, true);
                var restored = HashFile(request.Path);
                if (!restored.Equals(actual, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
                reloaded &= priorDoc.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                priorDoc.Settle(client);
                rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollbackError) { throw new ApiException(500, "ROLLBACK_FAILED", "SchLib apply failed and rollback could not be verified.", new { backup, apply_error = applyError.Message, rollback_error = rollbackError.Message }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // CLOSEAUDIT6D
            throw new ApiException(422, "SCHLIB_APPLY_ROLLED_BACK", "SchLib apply failed; the original file was restored.", new
            {
                backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = rollbackVerified,
                reloaded,
                backup,
                error = applyError.Message,
                apply_code = (applyError as ApiException)?.Code,
                apply_details = (applyError as ApiException)?.Details
            });
        }
    }

    private static object ApplyOperation(SCH.ISch_ServerInterface server, SCH.ISch_Lib library, Operation operation)
    {
        var existing = SCH.ISch_LibHelper.GetState_SchComponentByLibRef(library, operation.Name);
        if (operation.Action == "create" && existing is not null)
            throw new ApiException(409, "RESOURCE_EXISTS", operation.Name);
        if (operation.Action is "update" or "delete")
        {
            if (existing is null)
                throw new ApiException(404, "RESOURCE_NOT_FOUND", operation.Name);
            library.RemoveSchComponent(existing);
            if (operation.Action == "delete")
                return new
                {
                    operation.Action,
                    operation.Name,
                    primitive_count = 0
                };
        }
        var component = CreateSeededComponent(server, library, operation.Name);
        component.SetState_LibReference(operation.ResultName);
        component.SetState_ComponentDescription(operation.Description);
        component.SetState_PartCountNoPart0(operation.PartCount);
        component.SetState_DisplayModeCount_Check(operation.DisplayModeCount);
        component.SetState_ShowHiddenPins(operation.ShowHiddenPins);
        ComponentKinds.Apply(component, operation.ComponentKind);
        // The designator and Comment are registration-owned children of the
        // component factory object.  Configure them before attaching ordinary
        // primitives: doing so later can make AD serialize a second built-in
        // object when the component is first reopened.
        foreach (var spec in operation.Primitives)
        {
            var primitiveKind = RequiredString(spec, "kind");
            if (primitiveKind.Equals("designator", StringComparison.OrdinalIgnoreCase))
                ConfigureDesignator(component, spec);
            else if (primitiveKind.Equals("parameter", StringComparison.OrdinalIgnoreCase) && RequiredString(spec, "name").Equals("Comment", StringComparison.OrdinalIgnoreCase))
                ConfigureComment(component, spec);
        }
        foreach (var spec in operation.Primitives)
        {
            var primitiveKind = RequiredString(spec, "kind");
            if (primitiveKind.Equals("designator", StringComparison.OrdinalIgnoreCase) || primitiveKind.Equals("parameter", StringComparison.OrdinalIgnoreCase) && RequiredString(spec, "name").Equals("Comment", StringComparison.OrdinalIgnoreCase))
                continue;
            var primitive = CreatePrimitive(server, spec);
            component.AddSchObject(primitive);
            // Some schematic primitives (notably pins) assign an ID while
            // entering the component container. Re-assert the desired stable
            // ID after ownership is established and verify it after reopen.
            primitive.SetState_UniqueId(RequiredString(spec, "unique_id"));
        }
        ConfigureImplementations((SCHInterfaces.ISchComponent)component, operation.Implementations);
        // Aliases: other names of the same symbol (ISch_Component alias list).
        component.Alias_Clear();
        foreach (var alias in operation.Aliases ?? [])
            component.Alias_Add(alias);
        library.AddSchComponent(component);
        var created = SCH.ISch_LibHelper.GetState_SchComponentByLibRef(library, operation.ResultName);
        if (created is null || created.GetState_PartCountNoPart0() != operation.PartCount)
            throw new ApiException(422, "SYMBOL_REGISTER_READBACK_MISMATCH", operation.ResultName);
        return new
        {
            operation.Action,
            source_name = operation.Name,
            name = operation.ResultName,
            operation.PartCount,
            primitive_count = operation.Primitives.Length
        };
    }

    private static SCH.ISch_Component CreateSeededComponent(SCH.ISch_ServerInterface server, SCH.ISch_Lib library, string operationName)
    {
        SCH.ISch_Component? component = null;
        var iterator = SCH.ISch_LibHelper.SchLibIterator_Create(library)
            ?? throw new ApiException(422, "SCHLIB_ITERATOR_UNAVAILABLE", operationName);
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (value.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    continue;
                var candidate = (SCH.ISch_Component)value;
                if (candidate.GetState_AliasCount() != 0)
                    continue;
                component = SCH.ISch_BasicContainerHelper.Replicate((SCH.ISch_BasicContainer)candidate) as SCH.ISch_Component;
                if (component is not null)
                    break;
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(library, ref owned); }
        component ??= SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("eSchComponent"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) as SCH.ISch_Component
            ?? throw new ApiException(422, "SYMBOL_CREATE_FAILED", operationName);
        var designator = FindEnumeratedSpecial(component, true) ?? SCH.ISch_ComponentHelper.GetState_SchDesignator(component) ?? throw new ApiException(422, "SYMBOL_DESIGNATOR_UNAVAILABLE", operationName);
        var comment = FindEnumeratedSpecial(component, false) ?? SCH.ISch_ComponentHelper.GetState_SchComment(component) ?? throw new ApiException(422, "SYMBOL_COMMENT_UNAVAILABLE", operationName);
        var designatorId = designator.GetState_UniqueId();
        var commentId = comment.GetState_UniqueId();
        var remove = new List<SCH.ISch_BasicContainer>();
        var childIterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(component) ?? throw new ApiException(422, "SCHLIB_PRIMITIVE_ITERATOR_UNAVAILABLE", operationName);
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(childIterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(childIterator))
            {
                var objectId = value.Internal_GetState_ObjectId();
                var uniqueId = value.GetState_UniqueId();
                if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eDesignator") && uniqueId.Equals(designatorId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eParameter") && uniqueId.Equals(commentId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (AltiumEnum.NameOf((SCH.TObjectId)objectId) is "eImplementation" or "eImplementationMap" or "eImplementationsList" or "eMapDefiner")
                    continue;
                remove.Add(value);
            }
        }
        finally { var owned = childIterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
        foreach (var value in remove)
            component.RemoveSchObject(value);
        ((SCHInterfaces.ISchComponent)component).RemoveAllImplementations();
        return component;
    }

    private static SCH.ISch_BasicContainer CreatePrimitive(SCH.ISch_ServerInterface server, JsonElement spec)
    {
        var kind = RequiredString(spec, "kind").ToLowerInvariant();
        var objectId = kind switch
        {
            "pin" => AltiumEnum.Value<SCH.TObjectId>("ePin"),
            "rectangle" => AltiumEnum.Value<SCH.TObjectId>("eRectangle"),
            "line" => AltiumEnum.Value<SCH.TObjectId>("eLine"),
            "arc" => AltiumEnum.Value<SCH.TObjectId>("eArc"),
            "elliptical-arc" => AltiumEnum.Value<SCH.TObjectId>("eEllipticalArc"),
            "ellipse" => AltiumEnum.Value<SCH.TObjectId>("eEllipse"),
            "polygon" => AltiumEnum.Value<SCH.TObjectId>("ePolygon"),
            "polyline" => AltiumEnum.Value<SCH.TObjectId>("ePolyline"),
            "text" => AltiumEnum.Value<SCH.TObjectId>("eTextFrame"),
            "label" => AltiumEnum.Value<SCH.TObjectId>("eLabel"),
            "parameter" => AltiumEnum.Value<SCH.TObjectId>("eParameter"),
            "ieee-symbol" => AltiumEnum.Value<SCH.TObjectId>("eSymbol"),
            _ => throw new ApiException(400, "UNSUPPORTED_SYMBOL_PRIMITIVE", kind)
        };
        var primitive = SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, objectId, AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) ?? throw new ApiException(422, "SYMBOL_PRIMITIVE_CREATE_FAILED", kind);
        primitive.SetState_UniqueId(JsonFields.String(spec, "unique_id", Guid.NewGuid().ToString("N")[..8].ToUpperInvariant())!);
        var part = Int(spec, "part", 1);
        var minimumPart = kind is "designator" or "parameter" ? -1 : 1;
        if (part < minimumPart || part > 255)
            throw new ApiException(400, "INVALID_SYMBOL_PART", $"part must be between {minimumPart} and 255 for {kind}.");
        var displayMode = Int(spec, "display_mode", 0);
        if (displayMode < 0 || displayMode > 255)
            throw new ApiException(400, "INVALID_DISPLAY_MODE", "display_mode must be between 0 and 255.");
        var graphical = (SCH.ISch_GraphicalObject)primitive;
        ConfigureGraphical(graphical, spec, part, displayMode);
        switch (kind)
        {
            case "pin":
                var pin = (SCH.ISch_Pin)primitive;
                // A pin without a name reads back unset; a new pin starts as "0", so clear it explicitly.
                pin.SetState_Name(spec.TryGetProperty("name", out _) ? JsonFields.String(spec, "name")! : null!);
                pin.SetState_Designator(RequiredString(spec, "designator"));
                var orientation = Int(spec, "orientation", 0);
                if (orientation < 0 || orientation > 3)
                    throw new ApiException(400, "INVALID_PIN_ORIENTATION", "orientation must be between 0 and 3.");
                var electrical = Int(spec, "electrical", 0);
                if (electrical < 0 || electrical > 7)
                    throw new ApiException(400, "INVALID_PIN_ELECTRICAL", "electrical must be between 0 and 7.");
                var pinLength = Int(spec, "length_internal");
                if (pinLength <= 0)
                    throw new ApiException(400, "INVALID_PIN_LENGTH", "length_internal must be positive.");
                pin.SetState_Orientation(orientation);
                pin.SetState_Electrical(electrical);
                pin.SetState_PinLength(pinLength);
                pin.SetState_ShowName(Bool(spec, "show_name", true));
                pin.SetState_ShowDesignator(Bool(spec, "show_designator", true));
                // Pin number distance from the body: 0 = Altium's default position, > 0 = custom margin (coords).
                var designatorMargin = Int(spec, "designator_margin_internal", 0);
                if (designatorMargin < 0)
                    throw new ApiException(400, "INVALID_PIN_DESIGNATOR_MARGIN", "designator_margin_internal must not be negative.");
                SCH.ISch_PinHelper.SetState_Designator_PositionMode(pin, designatorMargin > 0 ? AltiumEnum.Value<SCH.TPinItemMode>("ePinItemMode_Custom") : AltiumEnum.Value<SCH.TPinItemMode>("ePinItemMode_Default"));
                if (designatorMargin > 0)
                    pin.SetState_Designator_CustomPosition_Margin(designatorMargin);
                pin.SetState_IsHidden(Bool(spec, "hidden", false));
                if (spec.TryGetProperty("hidden_net_name", out _))
                    pin.SetState_HiddenNetName(JsonFields.String(spec, "hidden_net_name")!);
                if (spec.TryGetProperty("description", out _))
                    pin.SetState_Description(JsonFields.String(spec, "description")!);
                if (spec.TryGetProperty("swap_id_part", out _))
                    pin.SetState_SwapIdPart(JsonFields.String(spec, "swap_id_part")!);
                if (spec.TryGetProperty("swap_id_pin", out _))
                    pin.SetState_SwapIdPin(JsonFields.String(spec, "swap_id_pin")!);
                if (spec.TryGetProperty("swap_id_part_pin", out _))
                    pin.SetState_SwapIdPartPin(JsonFields.String(spec, "swap_id_part_pin")!);
                if (spec.TryGetProperty("swap_id_pair", out _))
                    pin.SetState_SwapIdPair(JsonFields.String(spec, "swap_id_pair")!);
                if (spec.TryGetProperty("symbol_line_width", out _))
                    pin.SetState_Symbol_LineWidth(JsonFields.Int(spec, "symbol_line_width"));
                // Pin IEEE symbols: absent = 0 (No Symbol), so a recreated pin never keeps a stale glyph.
                pin.SetState_Symbol_Inner(Int(spec, "symbol_inner", 0));
                pin.SetState_Symbol_InnerEdge(Int(spec, "symbol_inner_edge", 0));
                pin.SetState_Symbol_Outer(Int(spec, "symbol_outer", 0));
                pin.SetState_Symbol_OuterEdge(Int(spec, "symbol_outer_edge", 0));
                break;
            case "rectangle":
            case "text":
                var rectangle = (SCH.ISch_Rectangle)primitive;
                rectangle.SetState_Corner(Point(spec, "corner_internal"));
                rectangle.SetState_LineWidth(Int(spec, "line_width", 0));
                rectangle.SetState_IsSolid(Bool(spec, "solid", false));
                rectangle.SetState_Transparent(Bool(spec, "transparent", false));
                if (kind == "text")
                {
                    primitive.SetState_Text(RequiredString(spec, "text"));
                    var text = (SCH.ISch_TextFrame)primitive;
                    text.SetState_WordWrap(Bool(spec, "word_wrap", true));
                    text.SetState_ShowBorder(Bool(spec, "show_border", false));
                }
                break;
            case "line":
                var line = (SCH.ISch_Line)primitive;
                line.SetState_Corner(Point(spec, "corner_internal"));
                line.SetState_LineWidth(Int(spec, "line_width", 0));
                line.SetState_LineStyle(Int(spec, "line_style", 0));
                break;
            case "arc":
                var arc = (SCH.ISch_Arc)primitive;
                var radius = Int(spec, "radius_internal");
                if (radius <= 0)
                    throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", "radius_internal must be positive.");
                arc.SetState_Radius(radius);
                arc.SetState_StartAngle(Double(spec, "start_angle_deg", 0));
                arc.SetState_EndAngle(Double(spec, "end_angle_deg", 360));
                arc.SetState_LineWidth(Int(spec, "line_width", 0));
                break;
            case "elliptical-arc":
                var ellipticalArc = (SCH.ISch_EllipticalArc)primitive;
                var baseArc = (SCH.ISch_Arc)primitive;
                baseArc.SetState_Radius(Int(spec, "radius_internal"));
                ellipticalArc.SetState_SecondaryRadius(Int(spec, "secondary_radius_internal"));
                baseArc.SetState_StartAngle(Double(spec, "start_angle_deg", 0));
                baseArc.SetState_EndAngle(Double(spec, "end_angle_deg", 360));
                baseArc.SetState_LineWidth(Int(spec, "line_width", 0));
                break;
            case "ellipse":
                var ellipse = (SCH.ISch_Ellipse)primitive;
                ellipse.SetState_Radius(Int(spec, "radius_internal"));
                ellipse.SetState_SecondaryRadius(Int(spec, "secondary_radius_internal"));
                ellipse.SetState_LineWidth(Int(spec, "line_width", 0));
                ellipse.SetState_IsSolid(Bool(spec, "solid", false));
                ellipse.SetState_Transparent(Bool(spec, "transparent", false));
                break;
            case "polygon":
            case "polyline":
                // Native SchLibs can contain a degenerate two-vertex polygon;
                // Altium reads and persists it as a polygon, so the lossless
                // state writer must carry it instead of imposing geometric
                // validity rules that the native format does not impose.
                var polygon = (SCH.ISch_Polygon)primitive;
                var vertices = Array(spec, "vertices_internal");
                if (vertices.Length < 2)
                    throw new ApiException(400, "VERTICES_REQUIRED", kind);
                polygon.SetState_VerticesCount(vertices.Length);
                for (var index = 0; index < vertices.Length; index++)
                    polygon.SetState_Vertex(index + 1, Point(vertices[index]));
                polygon.SetState_LineWidth(Int(spec, "line_width", 0));
                polygon.SetState_IsSolid(kind == "polyline" || Bool(spec, "solid", false));
                polygon.SetState_Transparent(Bool(spec, "transparent", false));
                break;
            case "label":
                var label = (SCH.ISch_Label)primitive;
                label.SetState_Text(RequiredString(spec, "text"));
                ConfigureLabel(label, spec);
                break;
            case "parameter":
                var parameter = (SCH.ISch_Parameter)primitive;
                ConfigureParameter(parameter, spec);
                break;
            case "ieee-symbol":
                // ISch_Symbol: the IEEE glyph (Altium's TIeeeSymbol number), orientation, mirror, line width, scale.
                var symbol = (SCH.ISch_Symbol)primitive;
                symbol.SetState_Symbol(Int(spec, "symbol"));
                symbol.SetState_Orientation(Int(spec, "orientation", 0));
                symbol.SetState_IsMirrored(Bool(spec, "mirrored", false));
                symbol.SetState_LineWidth(Int(spec, "line_width", 0));
                symbol.SetState_ScaleFactor(Int(spec, "size_internal"));
                break;
        }
        return primitive;
    }

    private static void ConfigureGraphical(SCH.ISch_GraphicalObject graphical, JsonElement spec, int? ownerPart = null, int? displayMode = null)
    {
        graphical.SetState_Location(spec.TryGetProperty("at_internal", out var at) ? Point(at) : new DXP.Point { X = 0, Y = 0 });
        graphical.SetState_OwnerPartId(ownerPart ?? Int(spec, "part", 1));
        graphical.SetState_OwnerPartDisplayMode((byte)(displayMode ?? Int(spec, "display_mode", 0)));
        if (spec.TryGetProperty("color", out _))
            graphical.SetState_Color(JsonFields.Int(spec, "color"));
        if (spec.TryGetProperty("area_color", out _))
            graphical.SetState_AreaColor(JsonFields.Int(spec, "area_color"));
    }
    private static void ConfigureLabel(SCH.ISch_Label label, JsonElement spec)
    {
        if (spec.TryGetProperty("font_spec", out _))
            label.SetState_FontId(ResolveFontId(spec));
        else if (spec.TryGetProperty("font_id", out _))
            label.SetState_FontId(Int(spec, "font_id"));
        if (spec.TryGetProperty("orientation", out _))
            SCH.ISch_LabelHelper.SetState_Orientation(label, (SCH.TRotationBy90)Int(spec, "orientation"));
        if (spec.TryGetProperty("justification", out _))
            SCH.ISch_LabelHelper.SetState_Justification(label, (SCH.TTextJustification)Int(spec, "justification"));
        if (spec.TryGetProperty("override_display_string", out _))
            label.SetState_OverrideDisplayString(JsonFields.String(spec, "override_display_string", "") ?? "");
        if (spec.TryGetProperty("mirrored", out _))
            label.SetState_IsMirrored(Bool(spec, "mirrored", false));
    }
    private static int ResolveFontId(JsonElement spec)
    {
        var font = spec.GetProperty("font_spec");
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var manager = SCH.ISch_ServerInterfaceHelper.GetState_FontManager(server) ?? throw new ApiException(422, "SCH_FONT_MANAGER_UNAVAILABLE", "The native schematic font manager is unavailable.");
        return manager.GetFontID(Int(font, "size_internal"), Int(font, "rotation"), Bool(font, "underline", false), Bool(font, "italic", false), Bool(font, "bold", false), Bool(font, "strikeout", false), RequiredString(font, "name"));
    }
    private static void ConfigureParameter(SCH.ISch_Parameter parameter, JsonElement spec)
    {
        parameter.SetState_Name(RequiredString(spec, "name"));
        parameter.SetState_Text(JsonFields.String(spec, "value", "") ?? "");
        parameter.SetState_ShowName(Bool(spec, "show_name", false));
        ConfigureLabel(parameter, spec);
        if (spec.TryGetProperty("autoposition", out _))
            parameter.SetState_Autoposition(Bool(spec, "autoposition", false));
        if (spec.TryGetProperty("hidden", out _))
            parameter.SetState_IsHidden(Bool(spec, "hidden", false));
        var complex = (SCH.ISch_ComplexText)parameter;
        if (spec.TryGetProperty("text_horz_anchor", out _))
            SCH.ISch_ComplexTextHelper.SetState_TextHorzAnchor(complex, (SCH.TTextHorzAnchor)Int(spec, "text_horz_anchor"));
        if (spec.TryGetProperty("text_vert_anchor", out _))
            SCH.ISch_ComplexTextHelper.SetState_TextVertAnchor(complex, (SCH.TTextVertAnchor)Int(spec, "text_vert_anchor"));
        if (spec.TryGetProperty("read_only_state", out _))
            SCH.ISch_ParameterHelper.SetState_ReadOnlyState(parameter, (SCH.TParameter_ReadOnlyState)Int(spec, "read_only_state"));
        if (spec.TryGetProperty("description", out _))
            parameter.SetState_Description(JsonFields.String(spec, "description", "") ?? "");
        if (spec.TryGetProperty("allow_library_synchronize", out _))
            parameter.SetState_AllowLibrarySynchronize(Bool(spec, "allow_library_synchronize", true));
        if (spec.TryGetProperty("allow_database_synchronize", out _))
            parameter.SetState_AllowDatabaseSynchronize(Bool(spec, "allow_database_synchronize", true));
        if (spec.TryGetProperty("parameter_type", out _))
            SCH.ISch_ParameterHelper.SetState_ParamType(parameter, (SCH.TParameterType)Int(spec, "parameter_type"));
    }
    private static void ConfigureDesignator(SCH.ISch_Component component, JsonElement spec)
    {
        var value = FindEnumeratedSpecial(component, true) ?? SCH.ISch_ComponentHelper.GetState_SchDesignator(component) ?? throw new ApiException(422, "SYMBOL_DESIGNATOR_UNAVAILABLE", component.GetState_LibReference());
        ConfigureGraphical((SCH.ISch_GraphicalObject)value, spec);
        ConfigureParameter((SCH.ISch_Parameter)value, spec);
    }
    private static void ConfigureComment(SCH.ISch_Component component, JsonElement spec)
    {
        var value = FindEnumeratedSpecial(component, false) ?? SCH.ISch_ComponentHelper.GetState_SchComment(component) ?? throw new ApiException(422, "SYMBOL_COMMENT_UNAVAILABLE", component.GetState_LibReference());
        ConfigureGraphical((SCH.ISch_GraphicalObject)value, spec);
        ConfigureParameter((SCH.ISch_Parameter)value, spec);
    }

    private static SCH.ISch_BasicContainer? FindEnumeratedSpecial(SCH.ISch_Component component, bool designator)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(component);
        if (iterator is null)
            return null;
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                var objectId = value.Internal_GetState_ObjectId();
                if (designator && objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eDesignator"))
                    return value;
                if (!designator && objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eParameter") && value is SCH.ISch_Parameter parameter && parameter.GetState_Name().Equals("Comment", StringComparison.OrdinalIgnoreCase))
                    return value;
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
        return null;
    }
    private static void ConfigureImplementations(SCHInterfaces.ISchComponent component, JsonElement[] specs)
    {
        component.RemoveAllImplementations();
        foreach (var spec in specs)
        {
            var implementation = component.AddImplementation(RequiredString(spec, "model_name"), RequiredString(spec, "model_type"), JsonFields.String(spec, "description", "") ?? "");
            implementation.SetState_UseComponentLibrary(Bool(spec, "use_component_library", false));
            implementation.SetState_IntegratedModel(Bool(spec, "integrated_model", false));
            implementation.SetState_DatabaseModel(Bool(spec, "database_model", false));
            implementation.SetState_DatalinksLocked(Bool(spec, "datalinks_locked", false));
            implementation.SetState_DatabaseDatalinksLocked(Bool(spec, "database_datalinks_locked", false));
            implementation.SetState_IsCurrent(Bool(spec, "is_current", true));
            if (spec.TryGetProperty("map_as_string", out _))
                implementation.SetState_MapAsString(JsonFields.String(spec, "map_as_string", "") ?? "");
            if (spec.TryGetProperty("model_vault_guid", out _))
                implementation.SetState_ModelVaultGUID(JsonFields.String(spec, "model_vault_guid", "") ?? "");
            if (spec.TryGetProperty("model_item_guid", out _))
                implementation.SetState_ModelItemGUID(JsonFields.String(spec, "model_item_guid", "") ?? "");
            if (spec.TryGetProperty("model_revision_guid", out _))
                implementation.SetState_ModelRevisionGUID(JsonFields.String(spec, "model_revision_guid", "") ?? "");
            foreach (var link in Array(spec, "datafile_links"))
                implementation.AddDataFileLink(RequiredString(link, "entity_name"), JsonFields.String(link, "location", "") ?? "", JsonFields.String(link, "file_kind", "") ?? "");
        }
        component.ValidateImplementationsCurrentState();
    }

    private static void ValidatePrimitiveSpec(JsonElement spec, int partCount, int displayModeCount)
    {
        var kind = RequiredString(spec, "kind").ToLowerInvariant();
        if (kind is not ("pin" or "rectangle" or "line" or "arc" or "elliptical-arc" or "ellipse" or "polygon" or "polyline" or "text" or "label" or "parameter" or "designator" or "ieee-symbol"))
            throw new ApiException(400, "UNSUPPORTED_SYMBOL_PRIMITIVE", kind);
        JsonFields.Only(spec, $"{kind} symbol primitive", PrimitiveFields(kind));
        var part = Int(spec, "part", 1);
        var displayMode = Int(spec, "display_mode", 0);
        // AD26 serializes the component designator and built-in Comment
        // parameter at owner part -1; other component-level parameters use
        // part 0. Graphical/electrical primitives remain strictly
        // part-addressed from 1..part_count.
        var minimumPart = kind is "designator" or "parameter" ? -1 : 1;
        if (part > partCount || part < minimumPart)
            throw new ApiException(400, "SYMBOL_PART_OUT_OF_RANGE", $"Primitive part {part} is outside {minimumPart}..{partCount} for {kind}.");
        if (displayMode < 0 || displayMode >= displayModeCount)
            throw new ApiException(400, "DISPLAY_MODE_OUT_OF_RANGE", $"Primitive display_mode {displayMode} exceeds display_mode_count {displayModeCount}.");
        if (spec.TryGetProperty("at_internal", out var at))
            Point(at);
        if (spec.TryGetProperty("unique_id", out _))
            JsonFields.String(spec, "unique_id");
        foreach (var name in new[] { "color", "area_color" })
            if (spec.TryGetProperty(name, out _))
                JsonFields.Int(spec, name);
        if (spec.TryGetProperty("line_width", out _) && JsonFields.Int(spec, "line_width") < 0)
            throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", "line_width must be non-negative.");
        foreach (var name in new[] { "solid", "transparent" })
            if (spec.TryGetProperty(name, out _))
                JsonFields.Bool(spec, name, false);
        switch (kind)
        {
            case "pin":
                if (spec.TryGetProperty("name", out var pinName) && pinName.ValueKind != JsonValueKind.String)
                    throw new ApiException(400, "FIELD_REQUIRED", "pin name must be a string when present; native unset pin names are preserved by omission.");
                RequiredString(spec, "designator");
                var length = Int(spec, "length_internal");
                if (length <= 0)
                    throw new ApiException(400, "INVALID_PIN_LENGTH", "length_internal must be positive.");
                var orientation = Int(spec, "orientation", 0);
                if (orientation < 0 || orientation > 3)
                    throw new ApiException(400, "INVALID_PIN_ORIENTATION", "orientation must be between 0 and 3.");
                var electrical = Int(spec, "electrical", 0);
                if (electrical < 0 || electrical > 7)
                    throw new ApiException(400, "INVALID_PIN_ELECTRICAL", "electrical must be between 0 and 7.");
                foreach (var name in new[] { "show_name", "show_designator", "hidden" })
                    if (spec.TryGetProperty(name, out _))
                        JsonFields.Bool(spec, name, false);
                foreach (var name in new[] { "hidden_net_name", "description", "swap_id_part", "swap_id_pin", "swap_id_part_pin", "swap_id_pair" })
                    if (spec.TryGetProperty(name, out _))
                        JsonFields.String(spec, name);
                if (spec.TryGetProperty("symbol_line_width", out _))
                    JsonFields.Int(spec, "symbol_line_width");
                foreach (var name in new[] { "symbol_inner", "symbol_inner_edge", "symbol_outer", "symbol_outer_edge" })
                    if (spec.TryGetProperty(name, out _) && !Etch.ProviderData.SchLibNameRules.IsIeeeSymbol(Int(spec, name, -1)))
                        throw new ApiException(400, "INVALID_IEEE_SYMBOL", $"{name} must be Altium's IEEE symbol number 0..{Etch.ProviderData.SchLibNameRules.MaxIeeeSymbol}.");
                break;
            case "rectangle":
                Point(spec, "corner_internal");
                break;
            case "text":
                Point(spec, "corner_internal");
                RequiredString(spec, "text");
                if (spec.TryGetProperty("word_wrap", out _))
                    JsonFields.Bool(spec, "word_wrap", true);
                if (spec.TryGetProperty("show_border", out _))
                    JsonFields.Bool(spec, "show_border", false);
                break;
            case "line":
                Point(spec, "corner_internal");
                if (spec.TryGetProperty("line_style", out _))
                    JsonFields.Int(spec, "line_style");
                break;
            case "arc":
                var radius = Int(spec, "radius_internal");
                if (radius <= 0)
                    throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", "radius_internal must be positive.");
                Double(spec, "start_angle_deg", 0);
                Double(spec, "end_angle_deg", 360);
                break;
            case "elliptical-arc":
                if (Int(spec, "radius_internal") <= 0 || Int(spec, "secondary_radius_internal") < 0)
                    throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", "elliptical-arc primary radius must be positive and secondary radius non-negative.");
                Double(spec, "start_angle_deg", 0);
                Double(spec, "end_angle_deg", 360);
                break;
            case "ellipse":
                // Native SchLibs carry zero-size ellipses (Altium's own jumper symbols: dots drawn as a radius-0 ellipse);
                // the lossless writer keeps them, as it keeps degenerate polygons.
                if (Int(spec, "radius_internal") < 0 || Int(spec, "secondary_radius_internal") < 0)
                    throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", "ellipse radii must be non-negative.");
                break;
            case "polygon":
            case "polyline":
                if (spec.TryGetProperty("at_internal", out _))
                    throw new ApiException(400, "REDUNDANT_DERIVED_LOCATION", "polygon/polyline location is derived by Altium from vertices_internal; omit at_internal.");
                if (kind == "polyline" && (!spec.TryGetProperty("solid", out var polylineSolid) || polylineSolid.ValueKind != JsonValueKind.True))
                    throw new ApiException(400, "POLYLINE_SOLID_INVARIANT", "Altium persists SchPolyline solid=true; canonical IR must carry that invariant explicitly.");
                var vertices = Array(spec, "vertices_internal");
                if (vertices.Length < 2)
                    throw new ApiException(400, "VERTICES_REQUIRED", kind);
                foreach (var vertex in vertices)
                    Point(vertex);
                break;
            case "label":
                RequiredString(spec, "text");
                ValidateLabel(spec);
                break;
            case "ieee-symbol":
                // TIeeeSymbol: eNoSymbol (0) .. eInternalPullDown (36) in Altium 26.
                var glyph = Int(spec, "symbol", -1);
                if (!Etch.ProviderData.SchLibNameRules.IsIeeeSymbol(glyph))
                    throw new ApiException(400, "INVALID_IEEE_SYMBOL", $"symbol must be Altium's IEEE symbol number 0..{Etch.ProviderData.SchLibNameRules.MaxIeeeSymbol}.");
                var glyphOrientation = Int(spec, "orientation", 0);
                if (glyphOrientation < 0 || glyphOrientation > 3)
                    throw new ApiException(400, "INVALID_SYMBOL_ORIENTATION", "orientation must be between 0 and 3.");
                if (spec.TryGetProperty("mirrored", out _))
                    JsonFields.Bool(spec, "mirrored", false);
                // Required: a glyph without a size would take Altium's default and drift on every plan.
                if (Int(spec, "size_internal", 0) <= 0)
                    throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", "ieee-symbol needs a positive size_internal.");
                break;
            case "parameter":
            case "designator":
                RequiredString(spec, "name");
                if (spec.TryGetProperty("value", out _))
                    JsonFields.String(spec, "value");
                if (spec.TryGetProperty("show_name", out _))
                    JsonFields.Bool(spec, "show_name", false);
                ValidateLabel(spec);
                foreach (var name in new[] { "text_horz_anchor", "text_vert_anchor", "read_only_state", "parameter_type" })
                    if (spec.TryGetProperty(name, out _))
                        JsonFields.Int(spec, name);
                foreach (var name in new[] { "autoposition", "hidden", "allow_library_synchronize", "allow_database_synchronize" })
                    if (spec.TryGetProperty(name, out _))
                        JsonFields.Bool(spec, name, false);
                if (spec.TryGetProperty("description", out _))
                    JsonFields.String(spec, "description");
                break;
        }
    }
    private static void ValidateLabel(JsonElement spec)
    {
        foreach (var name in new[] { "font_id", "orientation", "justification" })
            if (spec.TryGetProperty(name, out _))
                JsonFields.Int(spec, name);
        if (spec.TryGetProperty("font_spec", out var font))
        {
            JsonFields.Only(font, "schematic font spec", "name", "size_internal", "rotation", "underline", "italic", "bold", "strikeout");
            RequiredString(font, "name");
            if (Int(font, "size_internal") <= 0)
                throw new ApiException(400, "INVALID_FONT_SIZE", "font_spec.size_internal must be positive.");
            JsonFields.Int(font, "rotation");
            foreach (var name in new[] { "underline", "italic", "bold", "strikeout" })
                JsonFields.Bool(font, name, false);
        }
        if (spec.TryGetProperty("override_display_string", out _))
            JsonFields.String(spec, "override_display_string");
        if (spec.TryGetProperty("mirrored", out _))
            JsonFields.Bool(spec, "mirrored", false);
    }

    private static void ValidateReadback(Operation operation, JsonElement component, bool inspectionComplete, JsonElement inspectionWarnings)
    {
        if (!inspectionComplete)
            throw new ApiException(422, "SCHLIB_INSPECTION_INCOMPLETE", operation.Name, new
            {
                warnings = inspectionWarnings
            });
        if (component.GetProperty("part_count").GetInt32() != operation.PartCount)
            throw new ApiException(422, "SCHLIB_PART_COUNT_MISMATCH", operation.Name);
        if (component.GetProperty("display_mode_count").GetInt32() != operation.DisplayModeCount || component.GetProperty("show_hidden_pins").GetBoolean() != operation.ShowHiddenPins || !string.Equals(component.GetProperty("description").GetString() ?? "", operation.Description, StringComparison.Ordinal))
            // An empty description reads back unset (null); the IR writes both as "".
            throw new ApiException(422, "SCHLIB_COMPONENT_PROPERTY_MISMATCH", operation.Name, new
            {
                display_mode_count = new { expected = operation.DisplayModeCount, actual = component.GetProperty("display_mode_count").GetInt32() },
                show_hidden_pins = new { expected = operation.ShowHiddenPins, actual = component.GetProperty("show_hidden_pins").GetBoolean() },
                description = new { expected = operation.Description, actual = component.GetProperty("description").GetString() }
            });
        var actualAliases = component.TryGetProperty("aliases", out var aliasValue) && aliasValue.ValueKind == JsonValueKind.Array ? aliasValue.EnumerateArray().Select(value => value.GetString() ?? "").ToArray() : [];
        if (!actualAliases.SequenceEqual(operation.Aliases ?? [], StringComparer.Ordinal))
            throw new ApiException(422, "SCHLIB_COMPONENT_PROPERTY_MISMATCH", operation.Name, new { field = "aliases", expected = operation.Aliases ?? [], actual = actualAliases });
        var actualKind = component.TryGetProperty(ComponentKinds.Field, out var kindValue) ? kindValue.GetString() : ComponentKinds.Default;
        if (!string.Equals(actualKind, operation.ComponentKind, StringComparison.Ordinal))
            throw new ApiException(422, "SCHLIB_COMPONENT_PROPERTY_MISMATCH", operation.Name, new { field = ComponentKinds.Field, expected = operation.ComponentKind, actual = actualKind });
        var primitives = component.GetProperty("primitives").EnumerateArray().Select(value => value.Clone()).ToArray();
        var unmatched = primitives.ToList();
        foreach (var expected in operation.Primitives)
        {
            var id = RequiredString(expected, "unique_id");
            var matches = unmatched.Where(value => string.Equals(value.GetProperty("common").GetProperty("unique_id").GetString(), id, StringComparison.OrdinalIgnoreCase)).ToArray();
            // AD26 can regenerate SchLib primitive UniqueIds during component
            // replacement/save. Pins first use their electrical identity;
            // every kind then has a semantic multiset fallback below.
            if (matches.Length == 0 && RequiredString(expected, "kind").Equals("pin", StringComparison.OrdinalIgnoreCase))
                matches = unmatched.Where(value => value.GetProperty("specific").GetProperty("kind").GetString() == "pin" &&
                    value.GetProperty("common").GetProperty("owner_part_id").GetInt32() == Int(expected, "part", 1) &&
                    value.GetProperty("common").GetProperty("owner_display_mode").GetInt32() == Int(expected, "display_mode", 0) &&
                    string.Equals(value.GetProperty("specific").GetProperty("designator").GetString(), RequiredString(expected, "designator"), StringComparison.Ordinal)).ToArray();
            bool matchesProperties;
            try
            {
                if (matches.Length == 0)
                    matches = unmatched.Where(value => SymbolPrimitiveMatches(expected, value)).Take(1).ToArray();
                matchesProperties = matches.Length == 1 && SymbolPrimitiveMatches(expected, matches[0]);
            }
            catch (Exception error) { throw new ApiException(422, "SCHLIB_PRIMITIVE_READBACK_UNREADABLE", operation.Name, new { unique_id = id, expected, actual = matches, error_type = error.GetType().Name, error = error.Message }); }
            if (!matchesProperties)
                throw new ApiException(422, "SCHLIB_PRIMITIVE_READBACK_MISMATCH", operation.Name, new
                {
                    unique_id = id,
                    expected,
                    actual = matches,
                    diagnostics = matches.Length == 1 ? SymbolPrimitiveDiagnostics(expected, matches[0]) : null,
                    same_kind_candidates = primitives.Where(value => string.Equals(value.GetProperty("specific").GetProperty("kind").GetString(), RequiredString(expected, "kind"), StringComparison.OrdinalIgnoreCase)).ToArray()
                });
            unmatched.Remove(matches[0]);
        }
    }

    private static bool SymbolPrimitiveMatches(JsonElement expected, JsonElement actual)
    {
        var kind = RequiredString(expected, "kind").ToLowerInvariant();
        var common = actual.GetProperty("common");
        var specific = actual.GetProperty("specific");
        if (!string.Equals(specific.GetProperty("kind").GetString(), kind, StringComparison.OrdinalIgnoreCase) || common.GetProperty("owner_part_id").GetInt32() != Int(expected, "part", 1) || common.GetProperty("owner_display_mode").GetInt32() != Int(expected, "display_mode", 0))
            return false;
        var at = expected.TryGetProperty("at_internal", out var location) ? Point(location) : new DXP.Point { X = 0, Y = 0 };
        var positionIsDerived = (kind is "parameter" or "designator") && JsonFields.Bool(expected, "autoposition", false);
        if (kind is not ("polygon" or "polyline") && !positionIsDerived && (common.GetProperty("x_internal").GetInt32() != at.X || common.GetProperty("y_internal").GetInt32() != at.Y))
            return false;
        var parameterValue = JsonFields.String(expected, "value", "") ?? "";
        var expectedColor = kind == "parameter" && (parameterValue.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || parameterValue.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ? 8388608 : JsonFields.Int(expected, "color");
        if (expected.TryGetProperty("color", out _) && common.GetProperty("color").GetInt32() != expectedColor)
            return false;
        if (expected.TryGetProperty("area_color", out _) && common.GetProperty("area_color").GetInt32() != JsonFields.Int(expected, "area_color"))
            return false;
        static int Coordinate(JsonElement point, string lower, string upper) => point.TryGetProperty(lower, out var value) ? value.GetInt32() : point.GetProperty(upper).GetInt32();
        static bool SamePoint(JsonElement requested, JsonElement persisted) => requested[0].GetInt32() == Coordinate(persisted, "x", "X") && requested[1].GetInt32() == Coordinate(persisted, "y", "Y");
        bool SameInt(string request, string persisted, int fallback = 0) => JsonFields.Int(expected, request, fallback) == specific.GetProperty(persisted).GetInt32();
        bool SameBool(string request, string persisted, bool fallback) => JsonFields.Bool(expected, request, fallback) == specific.GetProperty(persisted).GetBoolean();
        switch (kind)
        {
            case "pin":
                if (!string.Equals(JsonFields.String(expected, "name"), specific.GetProperty("name").GetString(), StringComparison.Ordinal) || !string.Equals(RequiredString(expected, "designator"), specific.GetProperty("designator").GetString(), StringComparison.Ordinal) ||
                   !SameInt("orientation", "orientation") || !SameInt("electrical", "electrical") || !SameInt("length_internal", "length_internal") || !SameBool("show_name", "show_name", true) || !SameBool("show_designator", "show_designator", true) || !SameBool("hidden", "hidden", false))
                    return false;
                foreach (var pair in new[] { ("hidden_net_name", "hidden_net_name"), ("description", "description"), ("swap_id_part", "swap_id_part"), ("swap_id_pin", "swap_id_pin"), ("swap_id_part_pin", "swap_id_part_pin"), ("swap_id_pair", "swap_id_pair") })
                    if (expected.TryGetProperty(pair.Item1, out _) && !string.Equals(JsonFields.String(expected, pair.Item1), specific.GetProperty(pair.Item2).GetString(), StringComparison.Ordinal))
                        return false;
                if (expected.TryGetProperty("symbol_line_width", out _) && !SameInt("symbol_line_width", "symbol_line_width"))
                    return false;
                foreach (var name in new[] { "symbol_inner", "symbol_inner_edge", "symbol_outer", "symbol_outer_edge" })
                    if (specific.TryGetProperty(name, out _) && !SameInt(name, name))
                        return false;
                break;
            case "rectangle":
            case "text":
                if (!SamePoint(expected.GetProperty("corner_internal"), specific.GetProperty("corner")) || !SameInt("line_width", "line_width") || !SameBool("solid", "solid", false) || !SameBool("transparent", "transparent", false))
                    return false;
                if (kind == "text" && (!string.Equals(RequiredString(expected, "text"), specific.GetProperty("text").GetString(), StringComparison.Ordinal) || !SameBool("word_wrap", "word_wrap", true) || !SameBool("show_border", "show_border", false)))
                    return false;
                break;
            case "line":
                if (!SamePoint(expected.GetProperty("corner_internal"), specific.GetProperty("corner")) || !SameInt("line_width", "line_width") || !SameInt("line_style", "line_style"))
                    return false;
                break;
            case "arc":
                if (!SameInt("radius_internal", "radius_internal") || Math.Abs(Double(expected, "start_angle_deg", 0) - specific.GetProperty("start_angle_deg").GetDouble()) > 0.000001 || Math.Abs(Double(expected, "end_angle_deg", 360) - specific.GetProperty("end_angle_deg").GetDouble()) > 0.000001 || !SameInt("line_width", "line_width"))
                    return false;
                break;
            case "elliptical-arc":
                if (!SameInt("radius_internal", "radius_internal") || !SameInt("secondary_radius_internal", "secondary_radius_internal") || Math.Abs(Double(expected, "start_angle_deg", 0) - specific.GetProperty("start_angle_deg").GetDouble()) > 0.000001 || Math.Abs(Double(expected, "end_angle_deg", 360) - specific.GetProperty("end_angle_deg").GetDouble()) > 0.000001 || !SameInt("line_width", "line_width"))
                    return false;
                break;
            case "ellipse":
                if (!SameInt("radius_internal", "radius_internal") || !SameInt("secondary_radius_internal", "secondary_radius_internal") || !SameInt("line_width", "line_width") || !SameBool("solid", "solid", false) || !SameBool("transparent", "transparent", false))
                    return false;
                break;
            case "polygon":
            case "polyline":
                var requested = expected.GetProperty("vertices_internal").EnumerateArray().ToArray();
                var persisted = specific.GetProperty("vertices").EnumerateArray().ToArray();
                if (requested.Length != persisted.Length || requested.Where((point, index) => !SamePoint(point, persisted[index])).Any() || !SameInt("line_width", "line_width") || !SameBool("transparent", "transparent", false) || !SameBool("solid", "solid", false))
                    return false;
                break;
            case "label":
                if (!string.Equals(RequiredString(expected, "text"), specific.GetProperty("text").GetString(), StringComparison.Ordinal) || !LabelMatches())
                    return false;
                break;
            case "parameter":
            case "designator":
                if (!string.Equals(RequiredString(expected, "name"), specific.GetProperty("name").GetString(), StringComparison.Ordinal) || !string.Equals(JsonFields.String(expected, "value", "") ?? "", specific.GetProperty("value").GetString() ?? "", StringComparison.Ordinal) || !SameBool("show_name", "show_name", false) || !LabelMatches())
                    return false;
                break;
            case "ieee-symbol":
                if (!SameInt("symbol", "symbol") || !SameInt("orientation", "orientation") || !SameBool("mirrored", "mirrored", false) || !SameInt("line_width", "line_width")
                    || !SameInt("size_internal", "size_internal"))
                    return false;
                break;
        }
        return true;
        bool LabelMatches()
        {
            if (expected.TryGetProperty("font_spec", out var requestedFont))
            {
                if (!specific.TryGetProperty("font_spec", out var persistedFont) || !FontSpecMatches(requestedFont, persistedFont))
                    return false;
            }
            else if (expected.TryGetProperty("font_id", out _) && !SameInt("font_id", "font_id"))
                return false;
            foreach (var name in new[] { "orientation", "justification" })
                if (expected.TryGetProperty(name, out _) && !SameInt(name, name))
                    return false;
            if (expected.TryGetProperty("override_display_string", out _) && !string.Equals(JsonFields.String(expected, "override_display_string", ""), specific.GetProperty("override_display_string").GetString(), StringComparison.Ordinal))
                return false;
            if (expected.TryGetProperty("mirrored", out _) && !SameBool("mirrored", "mirrored", false))
                return false;
            return true;
        }
        static bool FontSpecMatches(JsonElement expectedFont, JsonElement actualFont)
        {
            if (!string.Equals(RequiredString(expectedFont, "name"), actualFont.GetProperty("name").GetString(), StringComparison.OrdinalIgnoreCase))
                return false;
            foreach (var name in new[] { "size_internal", "rotation" })
                if (JsonFields.Int(expectedFont, name) != actualFont.GetProperty(name).GetInt32())
                    return false;
            foreach (var name in new[] { "underline", "italic", "bold", "strikeout" })
                if (JsonFields.Bool(expectedFont, name, false) != actualFont.GetProperty(name).GetBoolean())
                    return false;
            return true;
        }
    }

    private static object SymbolPrimitiveDiagnostics(JsonElement expected, JsonElement actual)
    {
        var kind = RequiredString(expected, "kind").ToLowerInvariant();
        var common = actual.GetProperty("common");
        var specific = actual.GetProperty("specific");
        var at = expected.TryGetProperty("at_internal", out var location) ? Point(location) : new DXP.Point { X = 0, Y = 0 };
        var parameterValue = JsonFields.String(expected, "value", "") ?? "";
        var expectedColor = kind == "parameter" && (parameterValue.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || parameterValue.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ? 8388608 : JsonFields.Int(expected, "color");
        return new
        {
            kind_match = string.Equals(specific.GetProperty("kind").GetString(), kind, StringComparison.OrdinalIgnoreCase),
            part = new
            {
                expected = Int(expected, "part", 1),
                actual = common.GetProperty("owner_part_id").GetInt32()
            },
            display_mode = new
            {
                expected = Int(expected, "display_mode", 0),
                actual = common.GetProperty("owner_display_mode").GetInt32()
            },
            position_derived = (kind is "parameter" or "designator") && JsonFields.Bool(expected, "autoposition", false),
            position = new
            {
                expected = new[] { at.X, at.Y },
                actual = new[] { common.GetProperty("x_internal").GetInt32(), common.GetProperty("y_internal").GetInt32() }
            },
            color = expected.TryGetProperty("color", out _) ? new
            {
                expected = expectedColor,
                actual = common.GetProperty("color").GetInt32()
            } : null,
            area_color = expected.TryGetProperty("area_color", out _) ? new
            {
                expected = JsonFields.Int(expected, "area_color"),
                actual = common.GetProperty("area_color").GetInt32()
            } : null,
            name = expected.TryGetProperty("name", out _) ? new
            {
                expected = JsonFields.String(expected, "name"),
                actual = specific.GetProperty("name").GetString()
            } : null,
            value = expected.TryGetProperty("value", out _) ? new
            {
                expected = JsonFields.String(expected, "value", "") ?? "",
                actual = specific.GetProperty("value").GetString() ?? ""
            } : null,
            show_name = expected.TryGetProperty("show_name", out _) ? new
            {
                expected = JsonFields.Bool(expected, "show_name", false),
                actual = specific.GetProperty("show_name").GetBoolean()
            } : null,
            font_id = expected.TryGetProperty("font_id", out _) ? new
            {
                expected = JsonFields.Int(expected, "font_id"),
                actual = specific.GetProperty("font_id").GetInt32()
            } : null,
            orientation = expected.TryGetProperty("orientation", out _) ? new
            {
                expected = JsonFields.Int(expected, "orientation"),
                actual = specific.GetProperty("orientation").GetInt32()
            } : null,
            justification = expected.TryGetProperty("justification", out _) ? new
            {
                expected = JsonFields.Int(expected, "justification"),
                actual = specific.GetProperty("justification").GetInt32()
            } : null,
            mirrored = expected.TryGetProperty("mirrored", out _) ? new
            {
                expected = JsonFields.Bool(expected, "mirrored", false),
                actual = specific.GetProperty("mirrored").GetBoolean()
            } : null
        };
    }

    private static Request Parse(JsonElement parameters, bool apply = false)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PARAMS", "SchLib plan/apply requires an object.");
        if (apply) JsonFields.Only(parameters, "SchLib apply params", "path", "expected_sha256", "operations", "allow_delete", "fault_after");
        else JsonFields.Only(parameters, "SchLib plan/apply params", "path", "expected_sha256", "operations", "allow_delete");
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "path"));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        if (!path.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "LIBRARY_KIND_NOT_PROMOTED", path);
        var operationsValue = Array(parameters, "operations");
        if (operationsValue.Length == 0)
            throw new ApiException(400, "OPERATIONS_REQUIRED", "operations must be non-empty.");
        var operations = new List<Operation>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in operationsValue)
        {
            JsonFields.Only(value, "SchLib operation", "action", "name", "target_name", "description", "part_count", "display_mode_count", "show_hidden_pins", "implementations", "primitives", "aliases", ComponentKinds.Field);
            var action = RequiredString(value, "action").ToLowerInvariant();
            if (action is not ("create" or "update" or "delete"))
                throw new ApiException(400, "INVALID_OPERATION", action);
            var name = NativeStorageKeyPolicy.RequireSafe(RequiredString(value, "name"), "name");
            if (!names.Add(name))
                throw new ApiException(400, "DUPLICATE_RESOURCE", name);
            var rawPrimitives = value.TryGetProperty("primitives", out var p) ? p.ValueKind == JsonValueKind.Array ? p.EnumerateArray().Select(item => item.Clone()).ToArray() : throw new ApiException(400, "INVALID_FIELD_TYPE", "primitives must be an array.") : [];
            var implementations = Array(value, "implementations");
            if (action == "delete" && value.EnumerateObject().Any(property => property.Name is not ("action" or "name")))
                throw new ApiException(400, "DELETE_PAYLOAD_FORBIDDEN", "Delete operations accept only action and name.");
            if (action != "delete" && rawPrimitives.Length == 0)
                throw new ApiException(400, "PRIMITIVES_REQUIRED", $"{action} operation {name} requires at least one primitive.");
            var primitives = rawPrimitives.Select((primitive, index) => WithStableId(primitive, name, index)).ToArray();
            var partCount = Int(value, "part_count", 1);
            var displayModeCount = Int(value, "display_mode_count", 1);
            if (partCount < 1 || partCount > 255)
                throw new ApiException(400, "INVALID_PART_COUNT", "part_count must be between 1 and 255.");
            if (displayModeCount < 1 || displayModeCount > 255)
                throw new ApiException(400, "INVALID_DISPLAY_MODE_COUNT", "display_mode_count must be between 1 and 255.");
            if (action != "delete")
            {
                var primitiveIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var pinIdentities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var builtinTexts = new HashSet<string>(StringComparer.Ordinal);
                foreach (var primitive in primitives)
                {
                    ValidatePrimitiveSpec(primitive, partCount, displayModeCount);
                    // Altium keeps one designator and one Comment per symbol: a second one is merged
                    // into the first on save, so it could never read back. Refuse before any write.
                    var primitiveKind = RequiredString(primitive, "kind");
                    var builtin = primitiveKind.Equals("designator", StringComparison.OrdinalIgnoreCase) ? "designator"
                        : primitiveKind.Equals("parameter", StringComparison.OrdinalIgnoreCase) && RequiredString(primitive, "name").Equals("Comment", StringComparison.OrdinalIgnoreCase) ? "Comment" : null;
                    if (builtin is not null && !builtinTexts.Add(builtin))
                        throw new ApiException(400, "SYMBOL_DUPLICATE_BUILTIN_TEXT", $"{name}: a symbol holds one {builtin}; remove the second one.");
                    var primitiveId = RequiredString(primitive, "unique_id");
                    if (!primitiveIds.Add(primitiveId))
                        throw new ApiException(400, "DUPLICATE_PRIMITIVE_ID", $"{name}: {primitiveId}");
                    if (RequiredString(primitive, "kind").Equals("pin", StringComparison.OrdinalIgnoreCase))
                    {
                        var identity = $"{Int(primitive, "part", 1)}:{Int(primitive, "display_mode", 0)}:{RequiredString(primitive, "designator")}";
                        if (!pinIdentities.Add(identity))
                            throw new ApiException(400, "DUPLICATE_PIN_IDENTITY", $"{name}: {identity}");
                    }
                }
            }
            if (action != "delete")
                foreach (var implementation in implementations)
                {
                    JsonFields.Only(implementation, "symbol implementation", "description", "use_component_library", "model_name", "model_type", "integrated_model", "database_model", "datalinks_locked", "database_datalinks_locked", "is_current", "map_as_string", "model_vault_guid", "model_item_guid", "model_revision_guid", "datafile_links");
                    // The footprint name is a record value in the SchLib, not a storage key ("RB8/3.5" is valid).
                    NativeStorageKeyPolicy.RequireText(RequiredString(implementation, "model_name"), "model_name");
                    RequiredString(implementation, "model_type");
                    foreach (var link in Array(implementation, "datafile_links"))
                    {
                        JsonFields.Only(link, "symbol implementation link", "entity_name", "location", "file_kind");
                        NativeStorageKeyPolicy.RequireText(RequiredString(link, "entity_name"), "entity_name");
                    }
                }
            var targetName = JsonFields.String(value, "target_name");
            if (targetName is not null)
            {
                NativeStorageKeyPolicy.RequireSafe(targetName, "target_name");
                if (action != "update")
                    throw new ApiException(400, "TARGET_NAME_REQUIRES_UPDATE", name);
            }
            var aliases = Array(value, "aliases").Select(alias => alias.ValueKind == JsonValueKind.String ? alias.GetString()! : throw new ApiException(400, "INVALID_FIELD_TYPE", "aliases must be strings.")).ToArray();
            RequireNoAliasConflict(targetName ?? name, aliases, []);
            operations.Add(new(action, name, targetName, JsonFields.String(value, "description", "") ?? "", partCount, displayModeCount, Bool(value, "show_hidden_pins", false), implementations, primitives, ComponentKinds.Requested(value), aliases));
        }
        // Aliases against the other symbols of this change (their names and aliases).
        foreach (var operation in operations.Where(operation => operation.Action != "delete"))
            RequireNoAliasConflict(operation.ResultName, operation.Aliases ?? [], operations.Where(other => other.Action != "delete" && !ReferenceEquals(other, operation))
                .SelectMany(other => (other.Aliases ?? []).Append(other.ResultName)));
        return new(path, RequiredString(parameters, "expected_sha256"), [.. operations], JsonFields.Bool(parameters, "allow_delete", false));
    }
    private static string[] PrimitiveFields(string kind)
    {
        string[] common = ["kind", "unique_id", "part", "display_mode", "at_internal", "color", "area_color"];
        string[] specific = kind switch
        {
            "pin" => ["name", "designator", "orientation", "electrical", "length_internal", "show_name", "show_designator", "hidden", "hidden_net_name", "description", "swap_id_part", "swap_id_pin", "swap_id_part_pin", "swap_id_pair", "symbol_line_width", "designator_margin_internal", "symbol_inner", "symbol_inner_edge", "symbol_outer", "symbol_outer_edge"],
            "rectangle" => ["corner_internal", "line_width", "solid", "transparent"],
            "text" => ["corner_internal", "line_width", "solid", "transparent", "text", "word_wrap", "show_border"],
            "label" => ["text", "font_id", "font_spec", "orientation", "justification", "override_display_string", "mirrored"],
            "line" => ["corner_internal", "line_width", "line_style"],
            "arc" => ["radius_internal", "start_angle_deg", "end_angle_deg", "line_width"],
            "elliptical-arc" => ["radius_internal", "secondary_radius_internal", "start_angle_deg", "end_angle_deg", "line_width"],
            "ellipse" => ["radius_internal", "secondary_radius_internal", "line_width", "solid", "transparent"],
            "polygon" => ["vertices_internal", "line_width", "solid", "transparent"],
            "polyline" => ["vertices_internal", "line_width", "solid", "transparent"],
            "ieee-symbol" => ["symbol", "orientation", "mirrored", "line_width", "size_internal"],
            "parameter" or "designator" => ["name", "value", "show_name", "font_id", "font_spec", "orientation", "justification", "override_display_string", "mirrored", "autoposition", "hidden", "text_horz_anchor", "text_vert_anchor", "read_only_state", "description", "allow_library_synchronize", "allow_database_synchronize", "parameter_type"],
            _ => throw new ApiException(400, "UNSUPPORTED_SYMBOL_PRIMITIVE", kind)
        };
        return common.Concat(specific).ToArray();
    }
    private static JsonElement WithStableId(JsonElement primitive, string componentName, int index)
    {
        if (primitive.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_SYMBOL_PRIMITIVE", $"{componentName} primitive {index} must be an object.");
        if (primitive.TryGetProperty("unique_id", out _))
            return primitive.Clone();
        var kind = RequiredString(primitive, "kind").ToLowerInvariant();
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{componentName}\n{index}\n{kind}"));
        var node = JsonNode.Parse(primitive.GetRawText())!.AsObject();
        node["unique_id"] = Convert.ToHexString(digest.AsSpan(0, 4));
        return JsonSerializer.SerializeToElement(node);
    }
    /// <summary>Altium finds a symbol by its name and by its aliases alike: an alias must differ from the symbol's own name,
    /// its other aliases and every other name and alias in the library (Etch.ProviderData.SchLibNameRules).</summary>
    private static void RequireNoAliasConflict(string name, IReadOnlyList<string> aliases, IEnumerable<string> otherNames)
    {
        var conflicts = Etch.ProviderData.SchLibNameRules.AliasConflicts(name, aliases, otherNames);
        if (conflicts.Length > 0)
            throw new ApiException(400, conflicts[0].Code, $"{name}: alias '{conflicts[0].Alias}' conflicts.", new { symbol = name, conflicts = conflicts.Select(row => new { alias = row.Alias, code = row.Code }).ToArray() });
    }

    /// <summary>Names and aliases of the library's symbols that this change does not touch, against the change's
    /// names and aliases: a new alias may not name an existing symbol, and a new name may not be an existing alias.</summary>
    private static void RequireNoLibraryAliasConflict(SCH.ISch_Lib library, Operation[] operations)
    {
        var touched = new HashSet<string>(operations.Select(operation => operation.Name), StringComparer.OrdinalIgnoreCase);
        var existing = new List<string>();
        var iterator = SCH.ISch_LibHelper.SchLibIterator_Create(library) ?? throw new ApiException(422, "SCHLIB_ITERATOR_UNAVAILABLE", "alias check");
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (value.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    continue;
                var component = (SCH.ISch_Component)value;
                if (touched.Contains(component.GetState_LibReference()))
                    continue;
                existing.Add(component.GetState_LibReference());
                for (var index = 0; index < component.GetState_AliasCount(); index++)
                    existing.Add(component.GetState_AliasAt(index));
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(library, ref owned); }
        var existingSet = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        foreach (var operation in operations.Where(operation => operation.Action != "delete"))
        {
            RequireNoAliasConflict(operation.ResultName, operation.Aliases ?? [], existing);
            if (existingSet.Contains(operation.ResultName))
                throw new ApiException(409, "SYMBOL_ALIAS_NAME_TAKEN", $"{operation.ResultName} is already a symbol name or alias in the library.");
        }
    }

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
            throw new ApiException(422, "SCHLIB_CLOSE_FAILED", path);
    }
    private static DXP.Point Point(JsonElement parent, string name) => parent.TryGetProperty(name, out var value) ? Point(value) : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static DXP.Point Point(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2 || !value[0].TryGetInt32(out var x) || !value[1].TryGetInt32(out var y))
            throw new ApiException(400, "INVALID_POINT", "Point must contain two 32-bit integers.");
        return new DXP.Point { X = x, Y = y };
    }
    private static JsonElement[] Array(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var item))
            return [];
        if (item.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "INVALID_FIELD_TYPE", $"{name} must be an array.");
        return item.EnumerateArray().Select(entry => entry.Clone()).ToArray();
    }
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static int Int(JsonElement value, string name, int fallback = 0) => JsonFields.Int(value, name, fallback);
    private static double Double(JsonElement value, string name, double fallback)
    {
        if (!value.TryGetProperty(name, out var item))
            return fallback;
        double result;
        if (item.ValueKind == JsonValueKind.Number)
            result = item.GetDouble();
        else if (item.ValueKind == JsonValueKind.String && double.TryParse(item.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out result))
        {
        }
        else
            throw new ApiException(400, "FINITE_NUMBER_REQUIRED", name);
        if (!double.IsFinite(result))
            throw new ApiException(400, "FINITE_NUMBER_REQUIRED", name);
        return result;
    }
    private static bool Bool(JsonElement value, string name, bool fallback) => JsonFields.Bool(value, name, fallback);
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
    private sealed record Request(string Path, string ExpectedSha256, Operation[] Operations, bool AllowDelete);
    private sealed record Operation(string Action, string Name, string? TargetName, string Description, int PartCount, int DisplayModeCount, bool ShowHiddenPins, JsonElement[] Implementations, JsonElement[] Primitives, string ComponentKind = ComponentKinds.Default, string[]? Aliases = null)
    {
        internal string ResultName => TargetName ?? Name;
    }
}
