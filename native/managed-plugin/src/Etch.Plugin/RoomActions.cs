using System.Text.Json.Nodes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static partial class RoomActions
{
    private static readonly HashSet<int> GeometryIds =
    [
        (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject"),(int)AltiumEnum.Value<PCB.TObjectId>("eArcObject"),(int)AltiumEnum.Value<PCB.TObjectId>("eViaObject"),
        (int)AltiumEnum.Value<PCB.TObjectId>("eFillObject"),(int)AltiumEnum.Value<PCB.TObjectId>("eTextObject"),(int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject"),(int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject"),(int)AltiumEnum.Value<PCB.TObjectId>("eDimensionObject"),(int)AltiumEnum.Value<PCB.TObjectId>("eCoordinateObject")
    ];

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.room.inspect params", "path", "include_components", "include_geometry", "managed_prefix", "managed_addresses", "artifact_path");
        var path = RequirePath(parameters);
        var includeComponents = JsonFields.Bool(parameters, "include_components", true);
        var includeGeometry = JsonFields.Bool(parameters, "include_geometry", true);
        var prefix = JsonFields.String(parameters, "managed_prefix") ?? "room.";
        var managedAddresses = parameters.TryGetProperty("managed_addresses", out var addresses) && addresses.ValueKind == JsonValueKind.Array
            ? addresses.EnumerateArray().Select(value => value.GetString() ?? throw new ApiException(400, "STRING_REQUIRED", "managed_addresses")).ToArray() : null;
        var managedIndexes = managedAddresses?.SelectMany(address => new[] { ManagedIndex(address) }).ToHashSet();
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.room.inspect", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        {
            var board = Board(path);
            var primitives = Objects(board);
            var components = includeComponents ? primitives.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>()
                .Select(ComponentDetail).OrderBy(value => value.designator, StringComparer.OrdinalIgnoreCase).ToArray() : [];
            var classes = primitives.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject")).Cast<PCB.IPCB_ObjectClass>()
                .Where(value => (value.GetState_Name() ?? "").StartsWith("BLK_", StringComparison.OrdinalIgnoreCase)).Select(ClassDetail).OrderBy(value => value.name, StringComparer.OrdinalIgnoreCase).ToArray();
            var geometry = includeGeometry ? primitives.Where(value => GeometryIds.Contains(value.Internal_GetState_ObjectID()) && (managedIndexes is not null ? managedIndexes.Contains(value.GetState_UnionIndex()) : (value.GetState_UniqueId() ?? "").StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(value => value.GetState_UniqueId(), StringComparer.Ordinal).Select(value => PrimitiveDetail(board, value)).ToArray() : [];
            var result = new
            {
                path,
                sha256 = HashFile(path),
                component_count = components.Length,
                components,
                class_count = classes.Length,
                classes,
                managed_geometry_count = geometry.Length,
                geometry,
                managed_prefix = prefix,
                managed_address_count = managedAddresses?.Distinct(StringComparer.Ordinal).Count(),
                authority = "AD26 typed IPCB_Component/IPCB_ObjectClass and routed-primitive inspection"
            };
            return InspectionArtifacts.Complete(parameters, guard.Seal(result));
        }
    }

    /// <summary>PCB-side component parameters of a saved PcbDoc (design-state export, placement scope): per component
    /// the parameters the PCB itself holds (IPCB_ParametersFactory.CreatePrimitiveParameters, base variant), which an
    /// ECO "parameters synced" change writes. Read-only (guarded); sorted by designator, then name.</summary>
    internal static object ComponentParameters(IClient client, string path)
    {
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "design.state.inspect pcb component parameters", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var factory = PCB.IPCB_ServerInterfaceHelper.GetParametersFactory(server) ?? throw new ApiException(422, "PCB_PARAMETERS_FACTORY_UNAVAILABLE", path);
        var rows = new List<object>();
        var total = 0;
        foreach (var component in Objects(Board(path)).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>()
                     .Select(value => (Component: value, Designator: PCB.IPCB_ComponentHelper.GetState_Name(value)?.GetState_Text() ?? value.GetState_SourceDesignator() ?? ""))
                     .OrderBy(value => value.Designator, StringComparer.OrdinalIgnoreCase))
        {
            var parameters = PCB.IPCB_ParametersFactoryHelper.CreatePrimitiveParameters(factory, component.Component, "");
            var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
            for (var index = 0; parameters is not null && index < parameters.Count(); index++)
                if (PCB.IPCB_PrimitiveParametersHelper.GetParameterByIndex(parameters, index) is { } parameter && !string.IsNullOrEmpty(parameter.GetName()))
                    values[parameter.GetName()] = parameter.GetValue() ?? "";
            total += values.Count;
            rows.Add(new { designator = component.Designator, parameters = values });
        }
        return guard.Seal(new
        {
            path,
            component_count = rows.Count,
            parameter_count = total,
            components = rows,
            authority = "IPCB_ParametersFactory.CreatePrimitiveParameters(component, base variant) per IPCB_Component"
        });
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.room.apply params", "path", "expected_sha256", "plan", "allow_replace_owned", "allow_locked_components", "show_designators");
        var path = RequirePath(parameters);
        var expected = RequiredString(parameters, "expected_sha256");
        var inputHash = HashFile(path);
        if (!FileSha256.Matches(expected, inputHash))
            throw new ApiException(409, "NATIVE_STATE_STALE", "PcbDoc changed after planning.", new
            {
                expected,
                actual = inputHash
            });
        if (!parameters.TryGetProperty("plan", out var plan) || plan.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "PLAN_REQUIRED", "pcb.room.apply requires params.plan.");
        ValidatePlan(plan);
        var replace = JsonFields.Bool(parameters, "allow_replace_owned", false);
        var lockedAllowed = JsonFields.Bool(parameters, "allow_locked_components", false);
        var showDesignators = PcbDesignatorVisibility.ShowParameter(parameters);   // H188: overlay designator default
        DesignPcbStateActions.RequireWritablePcbDoc(client, path);
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open document
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified() && !OpenedModifiedDocuments.OpenedByThisJob(path))
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified PcbDoc.", new
            {
                path
            });
        var backup = Backup(path);
        var applied = new List<object>();
        var placed = new List<string>();
        string[] reanalyzedNets = [];
        var phase = "open";
        string? currentAddress = null;
        try
        {
            var reanalyzeGeometry = new List<JsonObject>(); // REANALYZE1D H1: the guard reports into the reply
            var document = preexisting ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
            phase = "enumerate";
            var board = Board(path);
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
            var primitives = Objects(board);
            var byOwnership = primitives.Where(value => GeometryIds.Contains(value.Internal_GetState_ObjectID()) && value.GetState_UnionIndex() >= 0x40000000).GroupBy(value => value.GetState_UnionIndex()).ToDictionary(value => value.Key, value => value.ToArray());
            var nets = primitives.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject")).Cast<PCB.IPCB_Net>().GroupBy(value => value.GetState_Name(), StringComparer.OrdinalIgnoreCase).ToDictionary(value => value.Key, value => value.Single(), StringComparer.OrdinalIgnoreCase);
            var members = new Dictionary<string, List<PCB.IPCB_Component>>(StringComparer.OrdinalIgnoreCase);
            var preprocessed = false;
            var topologyChanged = false;
            try
            {
                phase = "preprocess";
                server.PreProcess();
                preprocessed = true;
                foreach (var operation in plan.GetProperty("operations").EnumerateArray())
                {
                    var action = JsonFields.String(operation, "action") ?? "create";
                    var family = RequiredString(operation, "family");
                    var address = RequiredString(operation, "address");
                    currentAddress = address;
                    phase = "operation:" + family;
                    var properties = operation.GetProperty("properties");
                    var instance = RequiredString(operation, "instance_id");
                    if (action == "verify")
                    {
                        applied.Add(new
                        {
                            address,
                            family,
                            action = "verify",
                            geometry_address_count = properties.GetProperty("geometry_addresses").GetArrayLength()
                        });
                        continue;
                    }
                    if (family == "room-shape")
                    {
                        ApplyRoomShape(board, properties);
                        applied.Add(new
                        {
                            address,
                            family,
                            room = RequiredString(properties, "room")
                        });
                        continue;
                    }
                    if (family == "component-placement")
                    {
                        var component = ApplyComponent(board, properties, lockedAllowed, showDesignators);
                        placed.Add(RequiredString(properties, "designator"));
                        members.GetValueOrDefault(instance)?.Add(component);
                        if (!members.ContainsKey(instance))
                            members[instance] = [component];
                        applied.Add(new
                        {
                            address,
                            family,
                            designator = RequiredString(properties, "designator")
                        });
                        continue;
                    }
                    if (!NativeGeometryFamily(family))
                        throw new ApiException(409, "ROOM_GEOMETRY_FAMILY_NOT_PROMOTED", family, new
                        {
                            address
                        });
                    var ownershipIndex = OwnedIndex(byOwnership, address);
                    byOwnership.TryGetValue(ownershipIndex, out var existing);
                    if (existing is { Length: > 0 } && !replace)
                        throw new ApiException(409, "OWNED_GEOMETRY_EXISTS", address, new
                        {
                            ownership_index = ownershipIndex,
                            native_count = existing.Length
                        });
                    if (existing is not null)
                        foreach (var owned in existing)
                            board.RemovePCBObject(owned);
                    var created = CreateGeometry(server, board, family, address, properties, nets);
                    board.AddPCBObject(created);
                    created.SetState_UnionIndex(ownershipIndex);
                    topologyChanged = true;
                    byOwnership[ownershipIndex] = [created];
                    applied.Add(new
                    {
                        address,
                        ownership_index = ownershipIndex,
                        native_uid = created.GetState_UniqueId(),
                        family,
                        net = NetName(created),
                        layer = LayerName(board, created)
                    });
                }
                phase = "component-classes";
                // Channel replication plans move parts that already sit in their ECO channel class and room: no class binding.
                if (!plan.TryGetProperty("bind_instance_classes", out var bind) || bind.ValueKind != JsonValueKind.False)
                foreach (var pair in members)
                    applied.Add(BindInstanceClass(server, board, primitives, pair.Key, pair.Value));
                if (topologyChanged)
                {
                    // The validation materialises a connection object for every unrouted connection on the board; the save
                    // would write them and the next open would come up modified (PcbConnectionLines.ValidateNetsForSave).
                    phase = "connectivity";
                    reanalyzedNets = PcbConnectionLines.ValidateNetsForSave(board, [], reanalyzeGeometry);
                }
                phase = "postprocess";
                server.PostProcess();
                preprocessed = false;
            }
            catch { if (preprocessed) server.PostProcess(); throw; }
            // Placed components keep their nets' connection lines at the old pad positions, the save writes them and the
            // next open's connectivity refresh sets the modified flag (PcbConnectionLines). ConnectivelyValidateNets does
            // not rebuild them; AnalyzeNet on the placed components' nets does.
            phase = "reanalyze-nets";
            reanalyzedNets = [.. reanalyzedNets.Union(PcbConnectionLines.ReanalyzeNetsOfDesignators(board, placed, reanalyzeGeometry), StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            phase = "save";
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            phase = "close";
            ClosePath(client, path);
            phase = "reopen";
            var reopened = IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(500, "PCBDOC_REOPEN_FAILED", path);
            phase = "verify";
            var verification = VerifyCore(Board(path), plan, showDesignators);
            if (!verification.passed)
                throw new ApiException(422, "ROOM_READBACK_MISMATCH", "Reusable-room postconditions did not survive save/close/reopen.", verification);
            return new
            {
                reanalyze_geometry = PcbConnectionLines.GeometryJson(reanalyzeGeometry),
                warnings = PcbConnectionLines.Warnings(reanalyzeGeometry),
                status = "applied",
                path,
                backup,
                input_sha256 = inputHash,
                output_sha256 = HashFile(path),
                plan_hash = JsonFields.String(plan, "plan_hash"),
                applied_count = applied.Count,
                applied,
                reanalyzed_nets = reanalyzedNets,
                verification,
                authority = "AD26 typed component transforms, object classes, routed primitive factory, net binding, safe-save and close/reopen readback"
            };
        }
        catch (Exception applyError)
        {
            try
            {
                ClosePath(client, path);
                File.Copy(backup, path, true);
                if (!HashFile(path).Equals(inputHash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
                _ = priorDoc.ReloadRestored(client);   // DIRTYFIX1: SCH memory = restored file
                priorDoc.Settle(client);
            }
            catch (Exception rollbackError) { throw new ApiException(500, "ROLLBACK_FAILED", "Reusable-room apply failed and rollback could not be verified.", new { backup, apply_error = applyError.Message, rollback_error = rollbackError.Message }); }
            throw new ApiException(422, "PCB_ROOM_APPLY_ROLLED_BACK", "Reusable-room apply failed; original PcbDoc restored.", new
            {
                backup,
                phase,
                address = currentAddress,
                error = applyError.Message,
                exception_type = applyError.GetType().FullName,
                code = (applyError as ApiException)?.Code,
                details = (applyError as ApiException)?.Details
            });
        }
    }

    internal static object ApplyCutouts(IClient client, JsonElement parameters)
    {
        if (!parameters.TryGetProperty("plan", out var plan) || plan.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "PLAN_REQUIRED", "pcb.cutouts.apply requires params.plan.");
        if (!plan.TryGetProperty("operations", out var operations) || operations.ValueKind != JsonValueKind.Array || operations.GetArrayLength() == 0)
            throw new ApiException(400, "CUTOUT_OPERATIONS_REQUIRED", "Cutout plan must be non-empty.");
        foreach (var operation in operations.EnumerateArray())
        {
            if (JsonFields.String(operation, "family") != "region")
                throw new ApiException(409, "CUTOUT_OPERATION_KIND_REQUIRED", "pcb.cutouts.apply accepts only region operations.");
            var properties = operation.GetProperty("properties");
            if (!properties.TryGetProperty("region_kind", out var kind) || !kind.TryGetInt32(out var value) || value != (int)AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_BoardCutout"))
                throw new ApiException(409, "BOARD_CUTOUT_REGION_KIND_REQUIRED", $"region_kind must be {(int)AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_BoardCutout")}.");
            if (JsonFields.Bool(properties, "locked", false))
                throw new ApiException(409, "LOCKED_CUTOUT_NOT_PROMOTED", "Managed board cutouts must remain editable for deterministic replacement.");
        }
        return Apply(client, parameters);
    }

    internal static object Verify(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.room.verify params", "path", "plan", "artifact_path", "show_designators");
        var showDesignators = PcbDesignatorVisibility.ShowParameter(parameters);   // H188: same overlay default as apply
        var path = RequirePath(parameters);
        if (!parameters.TryGetProperty("plan", out var plan) || plan.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "PLAN_REQUIRED", "pcb.room.verify requires params.plan.");
        ValidatePlan(plan);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.room.verify", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        {
            return InspectionArtifacts.Complete(parameters, guard.Seal(VerifyCore(Board(path), plan, showDesignators)));
        }
    }

    private static Verification VerifyCore(PCB.IPCB_Board board, JsonElement plan, bool? showDesignators)
    {
        var primitives = Objects(board);
        var byOwnership = primitives.Where(value => GeometryIds.Contains(value.Internal_GetState_ObjectID()) && value.GetState_UnionIndex() >= 0x40000000).GroupBy(value => value.GetState_UnionIndex()).ToDictionary(value => value.Key, value => value.ToArray());
        var differences = new List<object>();
        var checkedCount = 0;
        var expectedClasses = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var operation in plan.GetProperty("operations").EnumerateArray())
        {
            checkedCount++;
            var action = JsonFields.String(operation, "action") ?? "create";
            var family = RequiredString(operation, "family");
            var address = RequiredString(operation, "address");
            var props = operation.GetProperty("properties");
            if (action == "verify")
            {
                foreach (var member in props.GetProperty("geometry_addresses").EnumerateArray())
                {
                    var memberAddress = member.GetString()!;
                    var memberOwnershipIndex = OwnedIndex(byOwnership, memberAddress);
                    if (!byOwnership.TryGetValue(memberOwnershipIndex, out var memberObjects) || memberObjects.Length == 0)
                        differences.Add(new
                        {
                            address,
                            code = "routing-contract-member-missing",
                            family,
                            member_address = memberAddress,
                            ownership_index = memberOwnershipIndex
                        });
                    else if (memberObjects.Length != 1)
                        differences.Add(new
                        {
                            address,
                            code = "routing-contract-member-ambiguous",
                            family,
                            member_address = memberAddress,
                            ownership_index = memberOwnershipIndex,
                            native_count = memberObjects.Length
                        });
                }
                continue;
            }
            if (family == "room-shape")
            {
                if (RoomShapeDifference(board, address, props) is { } shapeDifference)
                    differences.Add(shapeDifference);
                continue;
            }
            if (family == "component-placement")
            {
                var designator = RequiredString(props, "designator");
                var component = PCB.IPCB_BoardHelper.GetPcbComponentByRefDes(board, designator);
                if (component is null)
                {
                    differences.Add(new
                    {
                        address,
                        code = "component-missing",
                        designator
                    });
                    continue;
                }
                var instance = RequiredString(operation, "instance_id");
                if (!expectedClasses.ContainsKey(instance))
                    expectedClasses[instance] = [];
                expectedClasses[instance].Add(designator);
                var detail = ComponentDetail(component);
                var at = Point(props, "at_nm");
                var expectedRotation = RequiredInteger(props, "rotation_udeg") / 1_000_000.0;
                var expectedBottom = (JsonFields.String(props, "side") ?? "top") == "bottom";
                var expectedLocked = JsonFields.Bool(props, "locked", false);
                if (Math.Abs(detail.x_nm - at[0]) > 10 || Math.Abs(detail.y_nm - at[1]) > 10 || Math.Abs(detail.rotation_deg - expectedRotation) > 0.000001 || detail.bottom_side != expectedBottom || detail.locked != expectedLocked)
                    differences.Add(new
                    {
                        address,
                        code = "component-transform-mismatch",
                        expected = new
                        {
                            x_nm = at[0],
                            y_nm = at[1],
                            rotation_deg = expectedRotation,
                            bottom_side = expectedBottom
                        },
                        actual = detail
                    });
                if (props.TryGetProperty("overlay", out var overlay) && !OverlayMatches(board, component, overlay, showDesignators))
                    differences.Add(new
                    {
                        address,
                        code = "component-overlay-mismatch",
                        actual = detail.overlay
                    });
                continue;
            }
            var ownershipIndex = OwnedIndex(byOwnership, address);
            if (!byOwnership.TryGetValue(ownershipIndex, out var owned) || owned.Length == 0)
            {
                differences.Add(new
                {
                    address,
                    ownership_index = ownershipIndex,
                    code = "geometry-missing"
                });
                continue;
            }
            if (owned.Length != 1)
            {
                differences.Add(new
                {
                    address,
                    ownership_index = ownershipIndex,
                    code = "geometry-ownership-ambiguous",
                    native_count = owned.Length
                });
                continue;
            }
            var primitive = owned[0];
            if (Family(primitive) != family)
            {
                differences.Add(new
                {
                    address,
                    code = "geometry-kind-mismatch",
                    expected = family,
                    actual = Family(primitive)
                });
                continue;
            }
            var expectedNet = JsonFields.String(props, "net_name");
            if (expectedNet is not null && !string.Equals(expectedNet, NetName(primitive), StringComparison.OrdinalIgnoreCase))
                differences.Add(new
                {
                    address,
                    code = "net-mismatch",
                    expected = expectedNet,
                    actual = NetName(primitive)
                });
            var expectedLayer = JsonFields.String(props, "layer");
            if (expectedLayer is not null && !RenderLayerResolver.SameLayerName(expectedLayer, LayerName(board, primitive)))
                differences.Add(new
                {
                    address,
                    code = "layer-mismatch",
                    expected = expectedLayer,
                    actual = LayerName(board, primitive)
                });
            if (!GeometryMatches(board, primitive, props))
                differences.Add(new
                {
                    address,
                    code = "geometry-property-mismatch",
                    actual = PrimitiveDetail(board, primitive)
                });
        }
        var classes = primitives.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject")).Cast<PCB.IPCB_ObjectClass>().ToArray();
        var componentClasses = ComponentClasses(primitives);
        if (plan.TryGetProperty("bind_instance_classes", out var bindClasses) && bindClasses.ValueKind == JsonValueKind.False)
            expectedClasses.Clear();
        foreach (var pair in expectedClasses)
        {
            var sheet = SheetClass(componentClasses, pair.Key, pair.Value.ToHashSet(StringComparer.OrdinalIgnoreCase));
            if (sheet is not null)
            {
                // The ECO's sheet class holds the instance: no BLK_ class beside it, and every room of that class
                // encloses the placed parts.
                if (componentClasses.Any(value => (value.GetState_Name() ?? "").Equals("BLK_" + pair.Key, StringComparison.OrdinalIgnoreCase)))
                    differences.Add(new
                    {
                        address = "BLK_" + pair.Key,
                        code = "component-class-duplicate",
                        sheet_class = sheet.GetState_Name()
                    });
                var parts = primitives.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>()
                    .Where(value => pair.Value.Contains(Designator(value), StringComparer.OrdinalIgnoreCase)).ToArray();
                var outline = RoomOutline(parts);
                foreach (var room in SheetRooms(board, sheet.GetState_Name() ?? ""))
                {
                    var box = PCB.IPCB_PrimitiveHelper.BoundingRectangle(room);
                    if (box.X1 > outline[0].X || box.Y1 > outline[0].Y || box.X2 < outline[2].X || box.Y2 < outline[2].Y)
                        differences.Add(new
                        {
                            address = room.GetState_Name(),
                            code = "room-does-not-enclose-instance",
                            sheet_class = sheet.GetState_Name(),
                            room_bounds_nm = new[] { box.X1, box.Y1, box.X2, box.Y2 }.Select(value => NativeUnits.CoordToNanometers(value)).ToArray(),
                            parts_bounds_nm = new[] { outline[0].X, outline[0].Y, outline[2].X, outline[2].Y }.Select(value => NativeUnits.CoordToNanometers(value)).ToArray()
                        });
                }
                continue;
            }
            var expectedName = "BLK_" + pair.Key;
            var objectClass = classes.FirstOrDefault(value => (value.GetState_Name() ?? "").Equals(expectedName, StringComparison.OrdinalIgnoreCase));
            if (objectClass is null)
            {
                differences.Add(new
                {
                    address = expectedName,
                    code = "component-class-missing"
                });
                continue;
            }
            var class2 = (PCB.IPCB_ObjectClass2)objectClass;
            var members = Enumerable.Range(0, class2.GetState_MembersCount()).Select(objectClass.GetState_MemberName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var expected = pair.Value.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = expected.Where(value => !members.Contains(value)).ToArray();
            var extra = members.Where(value => !expected.Contains(value)).ToArray();
            if (missing.Length > 0 || extra.Length > 0)
                differences.Add(new
                {
                    address = expectedName,
                    code = "component-class-members-mismatch",
                    missing,
                    extra
                });
        }
        return new(differences.Count == 0, checkedCount, differences.Count, [.. differences], JsonFields.String(plan, "plan_hash"), HashNative(primitives));
    }

    private static PCB.IPCB_Component ApplyComponent(PCB.IPCB_Board board, JsonElement properties, bool allowLocked, bool? showDesignators)
    {
        var designator = RequiredString(properties, "designator");
        var component = PCB.IPCB_BoardHelper.GetPcbComponentByRefDes(board, designator) ?? throw new ApiException(404, "TARGET_COMPONENT_NOT_FOUND", designator);
        var expectedPath = JsonFields.String(properties, "source_hierarchical_path");
        var actualPath = component.GetState_SourceHierarchicalPath() ?? "";
        if (expectedPath is not null && !actualPath.Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "TARGET_COMPONENT_HIERARCHY_MISMATCH", designator, new
            {
                expected = expectedPath,
                actual = actualPath
            });
        // "locked" is the position lock (Moveable); the primitive lock is cleared for the move and kept.
        if (PcbComponentLock.PositionLocked(component) && !allowLocked)
            throw new ApiException(409, "TARGET_COMPONENT_LOCKED", designator, new
            {
                override_parameter = "allow_locked_components"
            });
        var at = Point(properties, "at_nm");
        var bottom = (JsonFields.String(properties, "side") ?? "top") == "bottom";
        PcbComponentLock.MoveUnlocked(component, () =>
        {
            // A component is a native primitive group. Writing only the group's
            // X/Y state moves its display transform but leaves child pads at their
            // pre-placement coordinates in the DRC cache. MoveToXY translates the
            // entire native group and keeps the component/pad geometry coherent.
            ((PCB.IPCB_Primitive)component).MoveToXY(NativeUnits.NanometersToCoord(at[0]), NativeUnits.NanometersToCoord(at[1]));
            component.SetState_Rotation(RequiredInteger(properties, "rotation_udeg") / 1_000_000.0);
            if (component.GetState_FlippedOnLayer() != bottom)
                component.FlipComponent();
            if (properties.TryGetProperty("overlay", out var overlay))
                ApplyOverlay(board, component, overlay, showDesignators);
        });
        ((PCB.IPCB_Primitive)component).SetState_Moveable(!JsonFields.Bool(properties, "locked", false));
        return component;
    }

    private static void ApplyOverlay(PCB.IPCB_Board board, PCB.IPCB_Component component, JsonElement overlay, bool? showDesignators)
    {
        if (overlay.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_COMPONENT_OVERLAY", "overlay must be an object.");
        JsonFields.Only(overlay, "component overlay", "designator", "comment");
        foreach (var name in new[] { "designator", "comment" })
        {
            if (!overlay.TryGetProperty(name, out var spec))
                continue;
            if (spec.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "INVALID_COMPONENT_OVERLAY", name);
            JsonFields.Only(spec, $"component overlay {name}", "at_nm", "rotation_udeg", "layer", "visible", "mirror", "text_height_nm", "stroke_width_nm");
            var text = name == "designator" ? PCB.IPCB_ComponentHelper.GetState_Name(component) : PCB.IPCB_ComponentHelper.GetState_Comment(component);
            if (text is null)
                throw new ApiException(422, "COMPONENT_OVERLAY_TEXT_MISSING", name);
            var rect = (PCB.IPCB_RectangularPrimitive)text;
            if (spec.TryGetProperty("at_nm", out _))
            {
                var at = Point(spec, "at_nm");
                rect.SetState_XLocation(NativeUnits.NanometersToCoord(at[0]));
                rect.SetState_YLocation(NativeUnits.NanometersToCoord(at[1]));
            }
            if (spec.TryGetProperty("rotation_udeg", out _))
                rect.SetState_Rotation(RequiredInteger(spec, "rotation_udeg") / 1_000_000.0);
            var layer = JsonFields.String(spec, "layer");
            if (layer is not null)
                SetLayer(board, text, layer);
            if (spec.TryGetProperty("mirror", out _))
                text.SetState_Mirror(JsonFields.Bool(spec, "mirror", false));
            if (spec.TryGetProperty("text_height_nm", out _))
                text.SetState_Size(NativeUnits.NanometersToCoord(RequiredInteger(spec, "text_height_nm")));
            if (spec.TryGetProperty("stroke_width_nm", out _))
                text.SetState_Width(NativeUnits.NanometersToCoord(RequiredInteger(spec, "stroke_width_nm")));
            var visible = JsonFields.Bool(spec, "visible", DesignatorVisibilityCore.OverlayDefault(name, showDesignators));   // H187: designator hidden unless visible true
            if (name == "designator")
                component.SetState_NameOn(visible);
            else
                component.SetState_CommentOn(visible);
        }
    }

    internal static PCB.IPCB_Primitive CreateGeometry(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, string family, string uniqueId, JsonElement props, Dictionary<string, PCB.IPCB_Net> nets)
    {
        var objectId = family switch
        {
            "track" => AltiumEnum.Value<PCB.TObjectId>("eTrackObject"),
            "arc" => AltiumEnum.Value<PCB.TObjectId>("eArcObject"),
            "via" or "testpoint" => AltiumEnum.Value<PCB.TObjectId>("eViaObject"),
            "fill" => AltiumEnum.Value<PCB.TObjectId>("eFillObject"),
            "text" => AltiumEnum.Value<PCB.TObjectId>("eTextObject"),
            "region" or "keepout" => AltiumEnum.Value<PCB.TObjectId>("eRegionObject"),
            "polygon" => AltiumEnum.Value<PCB.TObjectId>("ePolyObject"),
            "dimension" => AltiumEnum.Value<PCB.TObjectId>("eDimensionObject"),
            "coordinate" => AltiumEnum.Value<PCB.TObjectId>("eCoordinateObject"),
            _ => throw new ApiException(409, "ROOM_GEOMETRY_FAMILY_NOT_PROMOTED", family)
        };
        var dimensionKind = family == "dimension" ? DimensionKind(RequiredString(props, "kind")) : AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension");
        var primitive = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, objectId, dimensionKind, AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) ?? throw new ApiException(422, "ROOM_PRIMITIVE_CREATE_FAILED", family);
        primitive.SetState_UniqueID(uniqueId);
        ConfigureGeometry(server, board, primitive, family, uniqueId, props, nets);
        return primitive;
    }

    /// <summary>The typed setters of <see cref="CreateGeometry"/> on an existing primitive of that family (layer, geometry, net,
    /// lock). An in-place update keeps everything the props do not name (UniqueID, font, mirror, justification).</summary>
    /// <summary>TENT-FIX1B/1C: sets requested via tenting on a via already on the board, inside BeginModify/EndModify.
    /// In Rule mode AD 26.10 takes tenting from the Solder Mask Expansion rule and ignores SetState_IsTenting_*
    /// (par4 trace: false from 'configured' on). A request that does not read back moves the via to Manual mode with
    /// the expansion the rule gives it now (same opening), as the in-memory via seed does, then sets tenting.</summary>
    internal static void ReassertViaTenting(PCB.IPCB_Via via, bool? top, bool? bottom)
    {
        if ((top is null || via.GetState_IsTenting_Top() == top) && (bottom is null || via.GetState_IsTenting_Bottom() == bottom))
            return;
        via.BeginModify();
        try
        {
            var primitive2 = (PCB.IPCB_Primitive2)via;
            if (PCB.IPCB_Primitive2Helper.GetState_SolderMaskExpansionMode(primitive2) != AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual"))
            {
                var expansion = primitive2.GetState_SolderMaskExpansion();
                var cache = PCB.IPCB_ViaHelper.GetState_Cache(via);
                cache.SolderMaskExpansion = expansion;
                cache.SolderMaskExpansionValid = AltiumEnum.Value<PCB.TCacheState>("eCacheManual");
                PCB.IPCB_ViaHelper.SetState_Cache(via, cache);
                primitive2.SetState_SolderMaskExpansionMode((int)AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual"));
            }
            if (top is { } t)
                via.SetState_IsTenting_Top(t);
            if (bottom is { } b)
                via.SetState_IsTenting_Bottom(b);
        }
        finally { via.EndModify(); }
    }

    /// <summary>TENT-FIX1B trace row: native tenting + solder mask mode of a via at one apply stage.</summary>
    internal static System.Text.Json.Nodes.JsonObject ViaTentState(PCB.IPCB_Via via, string stage) => new()
    {
        ["stage"] = stage,
        ["tent_top"] = via.GetState_IsTenting_Top(),
        ["tent_bottom"] = via.GetState_IsTenting_Bottom(),
        ["mask_mode"] = PCB.IPCB_Primitive2Helper.GetState_SolderMaskExpansionMode((PCB.IPCB_Primitive2)via).ToString()
    };

    internal static void ConfigureGeometry(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, PCB.IPCB_Primitive primitive, string family, string uniqueId,
        JsonElement props, Dictionary<string, PCB.IPCB_Net> nets)
    {
        var dimensionKind = family == "dimension" ? DimensionKind(RequiredString(props, "kind")) : AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension");
        var layer = JsonFields.String(props, "layer");
        if (layer is not null)
            SetLayer(board, primitive, layer);
        switch (family)
        {
            case "track":
                var track = (PCB.IPCB_Track)primitive;
                var start = Point(props, "start_nm");
                var end = Point(props, "end_nm");
                track.SetState_X1(NativeUnits.NanometersToCoord(start[0]));
                track.SetState_Y1(NativeUnits.NanometersToCoord(start[1]));
                track.SetState_X2(NativeUnits.NanometersToCoord(end[0]));
                track.SetState_Y2(NativeUnits.NanometersToCoord(end[1]));
                track.SetState_Width(NativeUnits.NanometersToCoord(RequiredInteger(props, "width_nm")));
                break;
            case "arc":
                var arc = (PCB.IPCB_Arc)primitive;
                var center = Point(props, "center_nm");
                arc.SetState_CenterX(NativeUnits.NanometersToCoord(center[0]));
                arc.SetState_CenterY(NativeUnits.NanometersToCoord(center[1]));
                arc.SetState_Radius(NativeUnits.NanometersToCoord(RequiredInteger(props, "radius_nm")));
                arc.SetState_LineWidth(NativeUnits.NanometersToCoord(RequiredInteger(props, "line_width_nm")));
                arc.SetState_StartAngle(RequiredInteger(props, "start_angle_udeg") / 1_000_000.0);
                arc.SetState_EndAngle(RequiredInteger(props, "end_angle_udeg") / 1_000_000.0);
                break;
            case "via":
                var via = (PCB.IPCB_Via)primitive;
                var at = Point(props, "at_nm");
                via.SetState_XLocation(NativeUnits.NanometersToCoord(at[0]));
                via.SetState_YLocation(NativeUnits.NanometersToCoord(at[1]));
                via.SetState_Size(NativeUnits.NanometersToCoord(RequiredInteger(props, "diameter_nm")));
                via.SetState_HoleSize(NativeUnits.NanometersToCoord(RequiredInteger(props, "hole_diameter_nm")));
                SetViaSpan(board, via, JsonFields.String(props, "start_layer") ?? "Top Layer", JsonFields.String(props, "stop_layer") ?? "Bottom Layer");
                // TENT-1: copper IR tenting through the via object API; an absent field leaves Altium's default.
                // TENT-FIX1C: no mode is forced here; on the board ReassertViaTenting moves a via whose rule-mode
                // tenting does not match to Manual mode (the rule expansion needs the board).
                var tentTopValue = props.TryGetProperty("tent_top", out var tentTop) ? tentTop.GetBoolean() : (bool?)null;
                var tentBottomValue = props.TryGetProperty("tent_bottom", out var tentBottom) ? tentBottom.GetBoolean() : (bool?)null;
                if (tentTopValue is { } top)
                    via.SetState_IsTenting_Top(top);
                if (tentBottomValue is { } bottom)
                    via.SetState_IsTenting_Bottom(bottom);
                break;
            case "testpoint":
                var point = (PCB.IPCB_Via)primitive;
                var pointAt = Point(props, "at_nm");
                point.SetState_XLocation(NativeUnits.NanometersToCoord(pointAt[0]));
                point.SetState_YLocation(NativeUnits.NanometersToCoord(pointAt[1]));
                point.SetState_Size(NativeUnits.NanometersToCoord(RequiredInteger(props, "diameter_nm")));
                point.SetState_HoleSize(NativeUnits.NanometersToCoord(RequiredInteger(props, "hole_diameter_nm")));
                SetViaSpan(board, point, JsonFields.String(props, "start_layer") ?? "Top Layer", JsonFields.String(props, "stop_layer") ?? "Bottom Layer");
                primitive.SetState_IsTestPoint_Top(JsonFields.Bool(props, "top", true));
                primitive.SetState_IsTestPoint_Bottom(JsonFields.Bool(props, "bottom", false));
                primitive.SetState_IsAssyTestPoint_Top(JsonFields.Bool(props, "assembly_top", false));
                primitive.SetState_IsAssyTestPoint_Bottom(JsonFields.Bool(props, "assembly_bottom", false));
                break;
            case "fill":
                var fill = (PCB.IPCB_Fill)primitive;
                var fillAt = Point(props, "at_nm");
                var width = NativeUnits.NanometersToCoord(RequiredInteger(props, "width_nm"));
                var height = NativeUnits.NanometersToCoord(RequiredInteger(props, "height_nm"));
                var rectangle = (PCB.IPCB_RectangularPrimitive)fill;
                var x = NativeUnits.NanometersToCoord(fillAt[0]);
                var y = NativeUnits.NanometersToCoord(fillAt[1]);
                rectangle.SetState_X1Location(x - width / 2);
                rectangle.SetState_Y1Location(y - height / 2);
                rectangle.SetState_X2Location(x + (width - width / 2));
                rectangle.SetState_Y2Location(y + (height - height / 2));
                rectangle.SetState_Rotation(RequiredInteger(props, "rotation_udeg") / 1_000_000.0);
                break;
            case "text":
                var text = (PCB.IPCB_Text)primitive;
                text.SetState_UnderlyingString(RequiredString(props, "text"));
                text.SetState_Size(NativeUnits.NanometersToCoord(RequiredInteger(props, "text_height_nm")));
                text.SetState_Width(NativeUnits.NanometersToCoord(RequiredInteger(props, "stroke_width_nm")));
                var textAt = Point(props, "at_nm");
                var textRect = (PCB.IPCB_RectangularPrimitive)text;
                textRect.SetState_XLocation(NativeUnits.NanometersToCoord(textAt[0]));
                textRect.SetState_YLocation(NativeUnits.NanometersToCoord(textAt[1]));
                textRect.SetState_Rotation(RequiredInteger(props, "rotation_udeg") / 1_000_000.0);
                break;
            case "region":
            case "keepout":
                ConfigureRegion(server, (PCB.IPCB_Region)primitive, props, family == "keepout");
                break;
            case "polygon":
                ConfigurePolygon((PCB.IPCB_Polygon)primitive, props);
                break;
            case "dimension":
                ConfigureDimension((PCB.IPCB_Dimension)primitive, props, dimensionKind);
                break;
            case "coordinate":
                var coordinate = (PCB.IPCB_Coordinate)primitive;
                var coordinateAt = Point(props, "at_nm");
                coordinate.SetState_XLocation(NativeUnits.NanometersToCoord(coordinateAt[0]));
                coordinate.SetState_YLocation(NativeUnits.NanometersToCoord(coordinateAt[1]));
                // Altium's own defaults when not given (10 mil cross, 10 mil line, 60 mil text, 10 mil stroke), then let the
                // coordinate build its child tracks + text: without children it is dropped on save (live 12-08).
                coordinate.SetState_Size(NativeUnits.NanometersToCoord(props.TryGetProperty("size_nm", out _) ? RequiredInteger(props, "size_nm") : 254000));
                coordinate.SetState_LineWidth(NativeUnits.NanometersToCoord(props.TryGetProperty("line_width_nm", out _) ? RequiredInteger(props, "line_width_nm") : 254000));
                coordinate.SetState_TextHeight(NativeUnits.NanometersToCoord(props.TryGetProperty("text_height_nm", out _) ? RequiredInteger(props, "text_height_nm") : 1524000));
                coordinate.SetState_TextWidth(NativeUnits.NanometersToCoord(254000));
                coordinate.SetState_Rotation(0);
                coordinate.SetState_XSizeYSize_1();
                // The location setters alone are not saved (reopen read [0, 0], live 12-09): move the built group, children included.
                primitive.MoveToXY(NativeUnits.NanometersToCoord(coordinateAt[0]), NativeUnits.NanometersToCoord(coordinateAt[1]));
                break;
        }
        var netName = JsonFields.String(props, "net_name");
        if (netName is not null)
        {
            if (!nets.TryGetValue(netName, out var net))
                throw new ApiException(409, "TARGET_NET_NOT_FOUND", netName, new
                {
                    uniqueId
                });
            primitive.SetState_Net(net);
        }
        primitive.SetState_Moveable(!JsonFields.Bool(props, "locked", false));
    }

    /// <summary>
    /// The instance's component class. When the ECO already made a class for the instance's sheet (exactly the
    /// instance's parts), that class is the instance's class: etch adds no class of its own (the ECO comparator would
    /// list it as an extra class), removes the one an earlier apply made, and moves each room Altium made for the sheet
    /// class onto the placed parts. Without such a class (no sheet, or class generation off) etch keeps its BLK_ class.
    /// </summary>
    private static object BindInstanceClass(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, PCB.IPCB_Primitive[] initial, string instance, List<PCB.IPCB_Component> components)
    {
        var parts = components.Distinct().ToList();
        var designators = parts.Select(Designator).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var classes = ComponentClasses(initial);
        var sheet = SheetClass(classes, instance, designators);
        if (sheet is null)
        {
            UpsertComponentClass(server, board, initial, instance, parts);
            return new { address = "BLK_" + instance, family = "component-class", component_class = "BLK_" + instance, source = "etch" };
        }
        var own = classes.Where(value => (value.GetState_Name() ?? "").Equals("BLK_" + instance, StringComparison.OrdinalIgnoreCase)
            && (value.GetState_UniqueId() ?? "").Equals("room-class:" + instance, StringComparison.Ordinal)).ToArray();
        foreach (var value in own)
            board.RemovePCBObject(value);
        var rooms = SheetRooms(board, sheet.GetState_Name() ?? "");
        var outline = RoomOutline(parts);
        foreach (var room in rooms)
        {
            room.SetState_PointCount(outline.Length);
            for (var index = 0; index < outline.Length; index++)
                PCB.IPCB_ConfinementConstraintHelper.SetState_Segments(room, index, new PCB.PolySegment
                {
                    Kind = AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"),
                    Vx = outline[index].X,
                    Vy = outline[index].Y
                });
        }
        return new
        {
            address = sheet.GetState_Name(),
            family = "component-class",
            component_class = sheet.GetState_Name(),
            source = "eco-sheet",
            removed_etch_classes = own.Length,
            rooms = rooms.Select(value => value.GetState_Name()).ToArray(),
            room_bounds_nm = rooms.Length == 0 ? null : new[] { outline[0].X, outline[0].Y, outline[2].X, outline[2].Y }.Select(value => NativeUnits.CoordToNanometers(value)).ToArray()
        };
    }

    private static string Designator(PCB.IPCB_Component component) => PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? component.GetState_SourceDesignator() ?? "";

    private static PCB.IPCB_ObjectClass[] ComponentClasses(PCB.IPCB_Primitive[] primitives) => primitives
        .Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject")).Cast<PCB.IPCB_ObjectClass>()
        .Where(value => PCB.IPCB_ObjectClassHelper.GetState_MemberKind(value) == AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Component")).ToArray();

    /// <summary>The ECO's class for the instance's sheet: a component class with exactly the instance's parts (not
    /// etch's BLK_ class); the one named like the instance wins when several match.</summary>
    internal static PCB.IPCB_ObjectClass? SheetClass(PCB.IPCB_ObjectClass[] classes, string instance, ISet<string> designators)
    {
        if (designators.Count == 0)
            return null;
        var matches = classes.Where(value => !(value.GetState_Name() ?? "").StartsWith("BLK_", StringComparison.OrdinalIgnoreCase))
            .Where(value =>
            {
                var count = ((PCB.IPCB_ObjectClass2)value).GetState_MembersCount();
                var names = Enumerable.Range(0, count).Select(value.GetState_MemberName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return names.SetEquals(designators);
            }).OrderBy(value => (value.GetState_Name() ?? "").Equals(instance, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(value => value.GetState_Name(), StringComparer.OrdinalIgnoreCase).ToArray();
        return matches.FirstOrDefault();
    }

    internal static PCB.IPCB_ConfinementConstraint[] SheetRooms(PCB.IPCB_Board board, string className)
    {
        var scope = "InComponentClass('" + className + "')";
        return PcbRuleActions.Rules(board).Where(value => PCB.IPCB_RuleHelper.GetState_RuleKind(value) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint"))
            .Cast<PCB.IPCB_ConfinementConstraint>()
            .Where(value => string.Equals((value.GetState_Scope1Expression() ?? "").Replace(" ", ""), scope.Replace(" ", ""), StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    /// <summary>Rectangle around the parts' own primitives (no designator/comment text) plus a 0.5 mm margin, counter-clockwise.</summary>
    internal static (int X, int Y)[] RoomOutline(IEnumerable<PCB.IPCB_Component> parts)
    {
        int x1 = int.MaxValue, y1 = int.MaxValue, x2 = int.MinValue, y2 = int.MinValue;
        foreach (var part in parts)
        {
            var box = McadActions.FootprintBounds(part);
            (x1, y1, x2, y2) = (Math.Min(x1, box.X1), Math.Min(y1, box.Y1), Math.Max(x2, box.X2), Math.Max(y2, box.Y2));
        }
        var margin = NativeUnits.NanometersToCoord(RoomMarginNm);
        return [(x1 - margin, y1 - margin), (x2 + margin, y1 - margin), (x2 + margin, y2 + margin), (x1 - margin, y2 + margin)];
    }

    internal const long RoomMarginNm = 500_000;

    private static void UpsertComponentClass(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, PCB.IPCB_Primitive[] initial, string instance, List<PCB.IPCB_Component> components)
    {
        var name = "BLK_" + instance;
        var objectClass = initial.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject")).Cast<PCB.IPCB_ObjectClass>().FirstOrDefault(value => (value.GetState_Name() ?? "").Equals(name, StringComparison.OrdinalIgnoreCase));
        if (objectClass is null)
        {
            objectClass = PCB.IPCB_ServerInterfaceHelper.PCBClassFactoryByClassMember(server, AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Component")) ?? throw new ApiException(422, "COMPONENT_CLASS_CREATE_FAILED", name);
            objectClass.SetState_Name(name);
            objectClass.SetState_UniqueID("room-class:" + instance);
            board.AddPCBObject(objectClass);
        }
        else
            objectClass.RemoveAllMembers();
        foreach (var component in components.Distinct())
            objectClass.AddMember(component);
    }

    internal static object PrimitiveDetail(PCB.IPCB_Board board, PCB.IPCB_Primitive primitive)
    {
        object geometry = AltiumEnum.NameOf((PCB.TObjectId)primitive.Internal_GetState_ObjectID()) switch
        {
            "eTrackObject" => TrackDetail((PCB.IPCB_Track)primitive),
            "eArcObject" => ArcDetail((PCB.IPCB_Arc)primitive),
            "eViaObject" => primitive.GetState_IsTestPoint_Top() || primitive.GetState_IsTestPoint_Bottom() || primitive.GetState_IsAssyTestPoint_Top() || primitive.GetState_IsAssyTestPoint_Bottom() ? TestpointDetail(board, (PCB.IPCB_Via)primitive) : ViaDetail(board, (PCB.IPCB_Via)primitive),
            "eFillObject" => FillDetail((PCB.IPCB_Fill)primitive),
            "eTextObject" => TextDetail((PCB.IPCB_Text)primitive),
            "eRegionObject" => RegionDetail((PCB.IPCB_Region)primitive),
            "ePolyObject" => PolygonDetail((PCB.IPCB_Polygon)primitive),
            "eDimensionObject" => DimensionDetail((PCB.IPCB_Dimension)primitive),
            "eCoordinateObject" => CoordinateDetail((PCB.IPCB_Coordinate)primitive),
            _ => new { kind = Family(primitive), supported_readback = false }
        };
        return new
        {
            unique_id = primitive.GetState_UniqueId(),
            ownership_index = primitive.GetState_UnionIndex(),
            family = Family(primitive),
            layer = LayerName(board, primitive),
            net_name = NetName(primitive),
            locked = !primitive.GetState_Moveable(),
            geometry
        };
    }
    private static object TrackDetail(PCB.IPCB_Track value) => new { start_nm = new[] { NativeUnits.CoordToNanometers(value.GetState_X1()), NativeUnits.CoordToNanometers(value.GetState_Y1()) }, end_nm = new[] { NativeUnits.CoordToNanometers(value.GetState_X2()), NativeUnits.CoordToNanometers(value.GetState_Y2()) }, width_nm = NativeUnits.CoordToNanometers(value.GetState_Width()) };
    private static object ArcDetail(PCB.IPCB_Arc value) => new { center_nm = new[] { NativeUnits.CoordToNanometers(value.GetState_CenterX()), NativeUnits.CoordToNanometers(value.GetState_CenterY()) }, radius_nm = NativeUnits.CoordToNanometers(value.GetState_Radius()), line_width_nm = NativeUnits.CoordToNanometers(value.GetState_LineWidth()), start_angle_udeg = (long)Math.Round(value.GetState_StartAngle() * 1_000_000), end_angle_udeg = (long)Math.Round(value.GetState_EndAngle() * 1_000_000) };
    private static object ViaDetail(PCB.IPCB_Board board, PCB.IPCB_Via value) => new { at_nm = new[] { NativeUnits.CoordToNanometers(value.GetState_XLocation()), NativeUnits.CoordToNanometers(value.GetState_YLocation()) }, diameter_nm = NativeUnits.CoordToNanometers(value.GetState_Size()), hole_diameter_nm = NativeUnits.CoordToNanometers(value.GetState_HoleSize()), start_layer = ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_LowLayer(value)), stop_layer = ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_HighLayer(value)) };
    private static object TestpointDetail(PCB.IPCB_Board board, PCB.IPCB_Via value)
    {
        var primitive = (PCB.IPCB_Primitive)value;
        return new
        {
            at_nm = new[] { NativeUnits.CoordToNanometers(value.GetState_XLocation()), NativeUnits.CoordToNanometers(value.GetState_YLocation()) },
            diameter_nm = NativeUnits.CoordToNanometers(value.GetState_Size()),
            hole_diameter_nm = NativeUnits.CoordToNanometers(value.GetState_HoleSize()),
            start_layer = ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_LowLayer(value)),
            stop_layer = ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_HighLayer(value)),
            top = primitive.GetState_IsTestPoint_Top(),
            bottom = primitive.GetState_IsTestPoint_Bottom(),
            assembly_top = primitive.GetState_IsAssyTestPoint_Top(),
            assembly_bottom = primitive.GetState_IsAssyTestPoint_Bottom()
        };
    }
    private static object CoordinateDetail(PCB.IPCB_Coordinate value) => new
    {
        at_nm = new[] { NativeUnits.CoordToNanometers(value.GetState_XLocation()), NativeUnits.CoordToNanometers(value.GetState_YLocation()) },
        size_nm = NativeUnits.CoordToNanometers(value.GetState_Size()),
        line_width_nm = NativeUnits.CoordToNanometers(value.GetState_LineWidth()),
        text_height_nm = NativeUnits.CoordToNanometers(value.GetState_TextHeight())
    };
    private static object FillDetail(PCB.IPCB_Fill value)
    {
        var rect = (PCB.IPCB_RectangularPrimitive)value;
        var x1 = rect.GetState_X1Location();
        var x2 = rect.GetState_X2Location();
        var y1 = rect.GetState_Y1Location();
        var y2 = rect.GetState_Y2Location();
        return new
        {
            at_nm = new[] { NativeUnits.CoordToNanometers(x1 + (x2 - x1) / 2), NativeUnits.CoordToNanometers(y1 + (y2 - y1) / 2) },
            width_nm = NativeUnits.CoordToNanometers(value.GetState_Length()),
            height_nm = NativeUnits.CoordToNanometers(value.GetState_Width()),
            rotation_udeg = (long)Math.Round(rect.GetState_Rotation() * 1_000_000)
        };
    }
    private static object TextDetail(PCB.IPCB_Text value)
    {
        var rect = (PCB.IPCB_RectangularPrimitive)value;
        return new
        {
            at_nm = new[] { NativeUnits.CoordToNanometers(rect.GetState_XLocation()), NativeUnits.CoordToNanometers(rect.GetState_YLocation()) },
            text = value.GetState_UnderlyingString(),
            text_height_nm = NativeUnits.CoordToNanometers(value.GetState_Size()),
            stroke_width_nm = NativeUnits.CoordToNanometers(value.GetState_Width()),
            rotation_udeg = (long)Math.Round(rect.GetState_Rotation() * 1_000_000)
        };
    }
    private static object RegionDetail(PCB.IPCB_Region value)
    {
        var polygon = PCB.IPCB_RegionHelper.GetGeometricPolygon(value);
        var contours = new List<object>();
        if (polygon is not null)
            for (var index = 0; index < polygon.GetState_Count(); index++)
            {
                var contour = PCB.IPCB_GeometricPolygonHelper.GetState_Contour(polygon, index);
                contours.Add(new
                {
                    hole = polygon.GetState_IsHole(index),
                    points_nm = ContourPoints(contour)
                });
            }
        else
        {
            var contour = PCB.IPCB_RegionHelper.GetMainContour(value);
            if (contour is not null)
                contours.Add(new
                {
                    hole = false,
                    points_nm = ContourPoints(contour)
                });
        }
        return new
        {
            name = value.GetState_Name(),
            region_kind = (int)PCB.IPCB_RegionHelper.GetState_Kind(value),
            keepout = ((PCB.IPCB_Primitive)value).GetState_IsKeepout(),
            contours = contours.ToArray()
        };
    }
    private static object PolygonDetail(PCB.IPCB_Polygon value) => new { name = value.GetState_Name(), points_nm = Enumerable.Range(0, value.GetState_PointCount()).Select(index => { var segment = PCB.IPCB_PolygonHelper.GetState_Segments(value, index); return new[] { NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy) }; }).ToArray(), track_width_nm = NativeUnits.CoordToNanometers(value.GetState_TrackSize()), grid_nm = NativeUnits.CoordToNanometers(value.GetState_Grid()), min_track_nm = NativeUnits.CoordToNanometers(value.GetState_MinTrack()), pour_over = (int)PCB.IPCB_PolygonHelper.GetState_PourOver(value), hatch_style = (int)PCB.IPCB_PolygonHelper.GetState_PolyHatchStyle(value), remove_islands = value.GetState_RemoveDead(), island_area_internal = value.GetState_IslandAreaThreshold(), remove_narrow_necks = value.GetState_RemoveNarrowNecks(), neck_width_nm = NativeUnits.CoordToNanometers(value.GetState_NeckWidthThreshold()), clip_acute_corners = value.GetState_ClipAcuteCorners(), mitre_corners = value.GetState_MitreCorners(), arc_approximation_nm = NativeUnits.CoordToNanometers(value.GetState_ArcApproximation()), poured = value.GetState_Poured() };
    private static object DimensionDetail(PCB.IPCB_Dimension value) => new { kind = (int)PCB.IPCB_DimensionHelper.GetState_DimensionKind(value), references_nm = Enumerable.Range(0, value.GetState_References_Count()).Select(index => { var reference = PCB.IPCB_DimensionHelper.GetState_References(value, index); return new[] { NativeUnits.CoordToNanometers(reference.Point.X), NativeUnits.CoordToNanometers(reference.Point.Y) }; }).ToArray(), text_at_nm = new[] { NativeUnits.CoordToNanometers(value.GetState_TextX()), NativeUnits.CoordToNanometers(value.GetState_TextY()) }, line_width_nm = NativeUnits.CoordToNanometers(value.GetState_LineWidth()), text_height_nm = NativeUnits.CoordToNanometers(value.GetState_TextHeight()), text_width_nm = NativeUnits.CoordToNanometers(value.GetState_TextWidth()), text_line_width_nm = NativeUnits.CoordToNanometers(value.GetState_TextLineWidth()), text_gap_nm = NativeUnits.CoordToNanometers(value.GetState_TextGap()), text_precision = value.GetState_TextPrecision(), prefix = value.GetState_TextPrefix(), suffix = value.GetState_TextSuffix(), arrow_size_nm = NativeUnits.CoordToNanometers(value.GetState_ArrowSize()), arrow_line_width_nm = NativeUnits.CoordToNanometers(value.GetState_ArrowLineWidth()), arrow_length_nm = NativeUnits.CoordToNanometers(value.GetState_ArrowLength()), extension_offset_nm = NativeUnits.CoordToNanometers(value.GetState_ExtensionOffset()), extension_line_width_nm = NativeUnits.CoordToNanometers(value.GetState_ExtensionLineWidth()), extension_pick_gap_nm = NativeUnits.CoordToNanometers(value.GetState_ExtensionPickGap()), unit = (int)PCB.IPCB_DimensionHelper.GetState_TextDimensionUnit(value), style = (int)PCB.IPCB_DimensionHelper.GetState_Style(value), text_position = (int)PCB.IPCB_DimensionHelper.GetState_TextPosition(value), arrow_position = (int)PCB.IPCB_DimensionHelper.GetState_ArrowPosition(value) };
    private static ComponentReadback ComponentDetail(PCB.IPCB_Component value)
    {
        var group = (PCB.IPCB_Group)value;
        var name = PCB.IPCB_ComponentHelper.GetState_Name(value);
        var source = value.GetState_SourceDesignator() ?? "";
        var board = value.Internal_GetState_Board() as PCB.IPCB_Board;
        return new(name?.GetState_Text() ?? source, source, value.GetState_SourceUniqueId() ?? "", value.GetState_SourceHierarchicalPath() ?? "", value.GetState_ChannelOffset(), NativeUnits.CoordToNanometers(group.GetState_XLocation()), NativeUnits.CoordToNanometers(group.GetState_YLocation()), value.GetState_Rotation(), value.GetState_FlippedOnLayer(), group.GetState_PrimitiveLock(), value.GetState_UniqueId() ?? "", new
        {
            designator = OverlayDetail(board, value, PCB.IPCB_ComponentHelper.GetState_Name(value), value.GetState_NameOn()),
            comment = OverlayDetail(board, value, PCB.IPCB_ComponentHelper.GetState_Comment(value), value.GetState_CommentOn())
        }) { component_kind = ComponentKinds.Token(value) };
    }
    private static object? OverlayDetail(PCB.IPCB_Board? board, PCB.IPCB_Component component, PCB.IPCB_Text? value, bool visible)
    {
        if (value is null)
            return null;
        var rect = (PCB.IPCB_RectangularPrimitive)value;
        return new
        {
            at_nm = new[] { NativeUnits.CoordToNanometers(rect.GetState_XLocation()), NativeUnits.CoordToNanometers(rect.GetState_YLocation()) },
            rotation_udeg = (long)Math.Round(rect.GetState_Rotation() * 1_000_000),
            layer = board is null ? null : LayerName(board, value),
            visible,
            mirror = value.GetState_Mirror(),
            text_height_nm = NativeUnits.CoordToNanometers(value.GetState_Size()),
            stroke_width_nm = NativeUnits.CoordToNanometers(value.GetState_Width())
        };
    }
    private static bool OverlayMatches(PCB.IPCB_Board board, PCB.IPCB_Component component, JsonElement overlay, bool? showDesignators)
    {
        foreach (var name in new[] { "designator", "comment" })
        {
            if (!overlay.TryGetProperty(name, out var spec))
                continue;
            var text = name == "designator" ? PCB.IPCB_ComponentHelper.GetState_Name(component) : PCB.IPCB_ComponentHelper.GetState_Comment(component);
            if (text is null)
                return false;
            var rect = (PCB.IPCB_RectangularPrimitive)text;
            if (spec.TryGetProperty("at_nm", out _))
            {
                var at = Point(spec, "at_nm");
                if (Math.Abs(at[0] - NativeUnits.CoordToNanometers(rect.GetState_XLocation())) > 10 || Math.Abs(at[1] - NativeUnits.CoordToNanometers(rect.GetState_YLocation())) > 10)
                    return false;
            }
            if (spec.TryGetProperty("rotation_udeg", out _) && Math.Abs(RequiredInteger(spec, "rotation_udeg") / 1_000_000.0 - rect.GetState_Rotation()) > 0.000001)
                return false;
            var layer = JsonFields.String(spec, "layer");
            if (layer is not null && !RenderLayerResolver.SameLayerName(layer, LayerName(board, text)))
                return false;
            var visible = name == "designator" ? component.GetState_NameOn() : component.GetState_CommentOn();
            if (visible != JsonFields.Bool(spec, "visible", DesignatorVisibilityCore.OverlayDefault(name, showDesignators)))
                return false;
            if (spec.TryGetProperty("mirror", out _) && text.GetState_Mirror() != JsonFields.Bool(spec, "mirror", false))
                return false;
            if (spec.TryGetProperty("text_height_nm", out _) && Math.Abs(RequiredInteger(spec, "text_height_nm") - NativeUnits.CoordToNanometers(text.GetState_Size())) > 10)
                return false;
            if (spec.TryGetProperty("stroke_width_nm", out _) && Math.Abs(RequiredInteger(spec, "stroke_width_nm") - NativeUnits.CoordToNanometers(text.GetState_Width())) > 10)
                return false;
        }
        return true;
    }
    private static ClassReadback ClassDetail(PCB.IPCB_ObjectClass value)
    {
        var class2 = (PCB.IPCB_ObjectClass2)value;
        var count = class2.GetState_MembersCount();
        return new(value.GetState_Name() ?? "", (int)PCB.IPCB_ObjectClassHelper.GetState_MemberKind(value), Enumerable.Range(0, count).Select(value.GetState_MemberName).ToArray(), value.GetState_UniqueId() ?? "");
    }

    internal static bool GeometryMatches(PCB.IPCB_Board board, PCB.IPCB_Primitive primitive, JsonElement props)
    {
        static bool Near(long expected, long actual) => Math.Abs(expected - actual) <= 10;
        static bool PointMatches(long[] expected, long[] actual) => Near(expected[0], actual[0]) && Near(expected[1], actual[1]);
        return AltiumEnum.NameOf((PCB.TObjectId)primitive.Internal_GetState_ObjectID()) switch
        {
            "eTrackObject" => TrackMatches((PCB.IPCB_Track)primitive, props),
            "eViaObject" => PointMatches(Point(props, "at_nm"), [(long)NativeUnits.CoordToNanometers(((PCB.IPCB_Via)primitive).GetState_XLocation()), NativeUnits.CoordToNanometers(((PCB.IPCB_Via)primitive).GetState_YLocation())]) && Near(RequiredInteger(props, "diameter_nm"), NativeUnits.CoordToNanometers(((PCB.IPCB_Via)primitive).GetState_Size())) && Near(RequiredInteger(props, "hole_diameter_nm"), NativeUnits.CoordToNanometers(((PCB.IPCB_Via)primitive).GetState_HoleSize())) && ViaSpanMatches(board, (PCB.IPCB_Via)primitive, props) && TestpointMatches(primitive, props),
            "eArcObject" => ArcMatches((PCB.IPCB_Arc)primitive, props),
            "eFillObject" => FillMatches((PCB.IPCB_Fill)primitive, props),
            "eTextObject" => TextMatches((PCB.IPCB_Text)primitive, props),
            "eRegionObject" => RegionMatches((PCB.IPCB_Region)primitive, props),
            "ePolyObject" => PolygonMatches((PCB.IPCB_Polygon)primitive, props),
            "eDimensionObject" => DimensionMatches((PCB.IPCB_Dimension)primitive, props),
            "eCoordinateObject" => PointMatches(Point(props, "at_nm"), [(long)NativeUnits.CoordToNanometers(((PCB.IPCB_Coordinate)primitive).GetState_XLocation()), NativeUnits.CoordToNanometers(((PCB.IPCB_Coordinate)primitive).GetState_YLocation())]),
            _ => false
        };
    }
    /// <summary>A track is an undirected segment: Altium stores its end points in its own order on save (the lower x, then
    /// the lower y, first), so a desired start/end matches either orientation.</summary>
    private static bool TrackMatches(PCB.IPCB_Track track, JsonElement props)
    {
        static bool Near(long expected, long actual) => Math.Abs(expected - actual) <= 10;
        static bool Same(long[] expected, long[] actual) => Near(expected[0], actual[0]) && Near(expected[1], actual[1]);
        long[] first = [NativeUnits.CoordToNanometers(track.GetState_X1()), NativeUnits.CoordToNanometers(track.GetState_Y1())];
        long[] second = [NativeUnits.CoordToNanometers(track.GetState_X2()), NativeUnits.CoordToNanometers(track.GetState_Y2())];
        var start = Point(props, "start_nm");
        var end = Point(props, "end_nm");
        return ((Same(start, first) && Same(end, second)) || (Same(start, second) && Same(end, first)))
            && Near(RequiredInteger(props, "width_nm"), NativeUnits.CoordToNanometers(track.GetState_Width()));
    }
    private static bool ArcMatches(PCB.IPCB_Arc arc, JsonElement props)
    {
        var center = Point(props, "center_nm");
        return Math.Abs(center[0] - NativeUnits.CoordToNanometers(arc.GetState_CenterX())) <= 10 && Math.Abs(center[1] - NativeUnits.CoordToNanometers(arc.GetState_CenterY())) <= 10 && Math.Abs(RequiredInteger(props, "radius_nm") - NativeUnits.CoordToNanometers(arc.GetState_Radius())) <= 10 && Math.Abs(RequiredInteger(props, "line_width_nm") - NativeUnits.CoordToNanometers(arc.GetState_LineWidth())) <= 10 && Math.Abs(RequiredInteger(props, "start_angle_udeg") / 1_000_000.0 - arc.GetState_StartAngle()) <= 0.000001 && Math.Abs(RequiredInteger(props, "end_angle_udeg") / 1_000_000.0 - arc.GetState_EndAngle()) <= 0.000001;
    }
    private static bool FillMatches(PCB.IPCB_Fill fill, JsonElement props)
    {
        var rect = (PCB.IPCB_RectangularPrimitive)fill;
        var x1 = rect.GetState_X1Location();
        var x2 = rect.GetState_X2Location();
        var y1 = rect.GetState_Y1Location();
        var y2 = rect.GetState_Y2Location();
        var expected = Point(props, "at_nm");
        return Math.Abs(expected[0] - NativeUnits.CoordToNanometers(x1 + (x2 - x1) / 2)) <= 10 && Math.Abs(expected[1] - NativeUnits.CoordToNanometers(y1 + (y2 - y1) / 2)) <= 10 && Math.Abs(RequiredInteger(props, "width_nm") - NativeUnits.CoordToNanometers(fill.GetState_Length())) <= 10 && Math.Abs(RequiredInteger(props, "height_nm") - NativeUnits.CoordToNanometers(fill.GetState_Width())) <= 10 && Math.Abs(RequiredInteger(props, "rotation_udeg") / 1_000_000.0 - rect.GetState_Rotation()) <= 0.000001;
    }
    private static bool TextMatches(PCB.IPCB_Text text, JsonElement props)
    {
        var rect = (PCB.IPCB_RectangularPrimitive)text;
        var expected = Point(props, "at_nm");
        return Math.Abs(expected[0] - NativeUnits.CoordToNanometers(rect.GetState_XLocation())) <= 10 && Math.Abs(expected[1] - NativeUnits.CoordToNanometers(rect.GetState_YLocation())) <= 10 && RequiredString(props, "text") == text.GetState_UnderlyingString() && Math.Abs(RequiredInteger(props, "text_height_nm") - NativeUnits.CoordToNanometers(text.GetState_Size())) <= 10 && Math.Abs(RequiredInteger(props, "stroke_width_nm") - NativeUnits.CoordToNanometers(text.GetState_Width())) <= 10 && Math.Abs(RequiredInteger(props, "rotation_udeg") / 1_000_000.0 - rect.GetState_Rotation()) <= 0.000001;
    }
    private static void ConfigureRegion(PCB.IPCB_ServerInterface server, PCB.IPCB_Region region, JsonElement props, bool keepout)
    {
        JsonFields.Only(props, "region properties", "layer", "net_name", "locked", "points_nm", "holes_nm", "name", "region_kind");
        var outer = Contour(server, Points(props, "points_nm"));
        var holes = PointRings(props, "holes_nm");
        if (holes.Length == 0)
            PCB.IPCB_RegionHelper.SetOutlineContour(region, outer);
        else
        {
            var polygon = PCB.IPCB_ServerInterfaceHelper.PCBGeometricPolygonFactory(server) ?? throw new ApiException(422, "GEOMETRIC_POLYGON_CREATE_FAILED", "region");
            PCB.IPCB_GeometricPolygonHelper.AddContourIsHole(polygon, outer, false);
            foreach (var ring in holes)
                PCB.IPCB_GeometricPolygonHelper.AddContourIsHole(polygon, Contour(server, ring), true);
            PCB.IPCB_RegionHelper.SetGeometricPolygon(region, polygon);
        }
        region.SetState_Name(JsonFields.String(props, "name") ?? "");
        if (props.TryGetProperty("region_kind", out var kind) && kind.TryGetInt32(out var regionKind))
            region.SetState_Kind(regionKind);
        ((PCB.IPCB_Primitive)region).SetState_IsKeepout(keepout);
    }
    private static void ConfigurePolygon(PCB.IPCB_Polygon polygon, JsonElement props)
    {
        JsonFields.Only(props, "polygon properties", "layer", "net_name", "locked", "points_nm", "name", "track_width_nm", "grid_nm", "min_track_nm", "pour_over", "hatch_style", "remove_islands", "island_area_internal", "remove_narrow_necks", "neck_width_nm", "clip_acute_corners", "mitre_corners", "arc_approximation_nm");
        var points = Points(props, "points_nm");
        polygon.SetState_PointCount(points.Length);
        for (var index = 0; index < points.Length; index++)
            PCB.IPCB_PolygonHelper.SetState_Segments(polygon, index, new PCB.PolySegment { Kind = AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"), Vx = NativeUnits.NanometersToCoord(points[index][0]), Vy = NativeUnits.NanometersToCoord(points[index][1]) });
        polygon.SetState_Name(JsonFields.String(props, "name") ?? "");
        if (props.TryGetProperty("track_width_nm", out _))
            polygon.SetState_TrackSize(NativeUnits.NanometersToCoord(RequiredInteger(props, "track_width_nm")));
        if (props.TryGetProperty("grid_nm", out _))
            polygon.SetState_Grid(NativeUnits.NanometersToCoord(RequiredInteger(props, "grid_nm")));
        if (props.TryGetProperty("min_track_nm", out _))
            polygon.SetState_MinTrack(NativeUnits.NanometersToCoord(RequiredInteger(props, "min_track_nm")));
        if (props.TryGetProperty("pour_over", out var pour) && pour.TryGetInt32(out var pourValue))
            polygon.SetState_PourOver(pourValue);
        if (props.TryGetProperty("hatch_style", out var hatch) && hatch.TryGetInt32(out var hatchValue))
            polygon.SetState_PolyHatchStyle(hatchValue);
        if (props.TryGetProperty("remove_islands", out _))
            polygon.SetState_RemoveDead(JsonFields.Bool(props, "remove_islands", false));
        if (props.TryGetProperty("island_area_internal", out var area) && area.TryGetDouble(out var areaValue))
            polygon.SetState_IslandAreaThreshold(areaValue);
        if (props.TryGetProperty("remove_narrow_necks", out _))
            polygon.SetState_RemoveNarrowNecks(JsonFields.Bool(props, "remove_narrow_necks", false));
        if (props.TryGetProperty("neck_width_nm", out _))
            polygon.SetState_NeckWidthThreshold(NativeUnits.NanometersToCoord(RequiredInteger(props, "neck_width_nm")));
        if (props.TryGetProperty("clip_acute_corners", out _))
            polygon.SetState_ClipAcuteCorners(JsonFields.Bool(props, "clip_acute_corners", false));
        if (props.TryGetProperty("mitre_corners", out _))
            polygon.SetState_MitreCorners(JsonFields.Bool(props, "mitre_corners", false));
        if (props.TryGetProperty("arc_approximation_nm", out _))
            polygon.SetState_ArcApproximation(NativeUnits.NanometersToCoord(RequiredInteger(props, "arc_approximation_nm")));
        // AD26 controls the poured cache and normalizes it during save/reopen;
        // it is observable state, not a durable desired-state input.
        polygon.SetState_CopperPourInvalid();
    }
    private static void ConfigureDimension(PCB.IPCB_Dimension dimension, JsonElement props, PCB.TDimensionKind kind)
    {
        JsonFields.Only(props, "dimension properties", "layer", "locked", "kind", "references_nm", "text_at_nm", "line_width_nm", "text_height_nm", "text_width_nm", "text_line_width_nm", "text_gap_nm", "precision", "prefix", "suffix", "arrow_size_nm", "arrow_line_width_nm", "arrow_length_nm", "extension_offset_nm", "extension_line_width_nm", "extension_pick_gap_nm", "unit", "style", "text_position", "arrow_position", "radius_nm", "sector");
        void Step(string stage, Action action)
        {
            try
            {
                action();
            }
            catch (ApiException) { throw; }
            catch (Exception exception) { throw new ApiException(422, "DIMENSION_NATIVE_CONFIG_FAILED", $"AD26 rejected the native dimension operation '{stage}'.", new { stage, kind = kind.ToString(), error = exception.Message, exception_type = exception.GetType().FullName }); }
        }
        // PCBObjectFactory receives the dimension kind and initializes the
        // subtype-specific native storage. Reassigning the kind here destroys
        // that storage in AD26 and can make the first reference dereference an
        // invalid pointer.
        if (!props.TryGetProperty("references_nm", out var references) || references.ValueKind != JsonValueKind.Array || references.GetArrayLength() == 0)
            throw new ApiException(400, "DIMENSION_REFERENCES_REQUIRED", "references_nm must be non-empty.");
        var referencePoints = references.EnumerateArray().ToArray();
        var seededCount = dimension.GetState_References_Count();
        while (seededCount > referencePoints.Length)
        {
            var removeIndex = --seededCount;
            Step("references.delete", () => dimension.References_Delete(removeIndex));
        }
        for (var index = 0; index < referencePoints.Length; index++)
        {
            var point = referencePoints[index];
            if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2 || !point[0].TryGetInt64(out var x) || !point[1].TryGetInt64(out var y))
                throw new ApiException(400, "INTEGER_POINT_REQUIRED", "references_nm");
            // Anchor 0 is the native null handle for a free coordinate. -1 is
            // not a sentinel in AD26 and causes ADVPCB to dereference 0xffff….
            var reference = new PCB.DimensionReference { Point = new PCB.SCoordPoint { X = NativeUnits.NanometersToCoord(x), Y = NativeUnits.NanometersToCoord(y) }, Anchor = 0 };
            var referenceIndex = index;
            if (referenceIndex < seededCount)
                Step("references.set", () => PCB.IPCB_DimensionHelper.SetState_References(dimension, referenceIndex, reference));
            else
                Step("references.add", () => PCB.IPCB_DimensionHelper.References_Add(dimension, reference));
        }
        var first = references[0];
        Step("origin", () => { dimension.SetState_X1Location(NativeUnits.NanometersToCoord(first[0].GetInt64())); dimension.SetState_Y1Location(NativeUnits.NanometersToCoord(first[1].GetInt64())); });
        if (props.TryGetProperty("text_at_nm", out _))
        {
            var at = Point(props, "text_at_nm");
            Step("text.location", () => { dimension.SetState_TextX(NativeUnits.NanometersToCoord(at[0])); dimension.SetState_TextY(NativeUnits.NanometersToCoord(at[1])); });
        }
        if (props.TryGetProperty("line_width_nm", out _))
            Step("line.width", () => dimension.SetState_LineWidth(NativeUnits.NanometersToCoord(RequiredInteger(props, "line_width_nm"))));
        if (props.TryGetProperty("text_height_nm", out _))
            Step("text.height", () => dimension.SetState_TextHeight(NativeUnits.NanometersToCoord(RequiredInteger(props, "text_height_nm"))));
        if (props.TryGetProperty("text_width_nm", out _))
            Step("text.width", () => dimension.SetState_TextWidth(NativeUnits.NanometersToCoord(RequiredInteger(props, "text_width_nm"))));
        if (props.TryGetProperty("text_line_width_nm", out _))
            Step("text.line_width", () => dimension.SetState_TextLineWidth(NativeUnits.NanometersToCoord(RequiredInteger(props, "text_line_width_nm"))));
        if (props.TryGetProperty("text_gap_nm", out _))
            Step("text.gap", () => dimension.SetState_TextGap(NativeUnits.NanometersToCoord(RequiredInteger(props, "text_gap_nm"))));
        if (props.TryGetProperty("precision", out var precision) && precision.TryGetInt32(out var precisionValue))
            Step("text.precision", () => dimension.SetState_TextPrecision(precisionValue));
        Step("text.affixes", () => { dimension.SetState_TextPrefix(JsonFields.String(props, "prefix") ?? ""); dimension.SetState_TextSuffix(JsonFields.String(props, "suffix") ?? ""); });
        if (props.TryGetProperty("arrow_size_nm", out _))
            Step("arrow.size", () => dimension.SetState_ArrowSize(NativeUnits.NanometersToCoord(RequiredInteger(props, "arrow_size_nm"))));
        if (props.TryGetProperty("arrow_line_width_nm", out _))
            Step("arrow.line_width", () => dimension.SetState_ArrowLineWidth(NativeUnits.NanometersToCoord(RequiredInteger(props, "arrow_line_width_nm"))));
        if (props.TryGetProperty("arrow_length_nm", out _))
            Step("arrow.length", () => dimension.SetState_ArrowLength(NativeUnits.NanometersToCoord(RequiredInteger(props, "arrow_length_nm"))));
        if (props.TryGetProperty("extension_offset_nm", out _))
            Step("extension.offset", () => dimension.SetState_ExtensionOffset(NativeUnits.NanometersToCoord(RequiredInteger(props, "extension_offset_nm"))));
        if (props.TryGetProperty("extension_line_width_nm", out _))
            Step("extension.line_width", () => dimension.SetState_ExtensionLineWidth(NativeUnits.NanometersToCoord(RequiredInteger(props, "extension_line_width_nm"))));
        if (props.TryGetProperty("extension_pick_gap_nm", out _))
            Step("extension.pick_gap", () => dimension.SetState_ExtensionPickGap(NativeUnits.NanometersToCoord(RequiredInteger(props, "extension_pick_gap_nm"))));
        if (props.TryGetProperty("unit", out var unit) && unit.TryGetInt32(out var unitValue))
            Step("text.unit", () => dimension.SetState_TextDimensionUnit(unitValue));
        if (props.TryGetProperty("style", out var style) && style.TryGetInt32(out var styleValue))
            Step("text.style", () => dimension.SetState_Style(styleValue));
        if (props.TryGetProperty("text_position", out var position) && position.TryGetInt32(out var positionValue))
            Step("text.position", () => dimension.SetState_TextPosition(positionValue));
        if (props.TryGetProperty("arrow_position", out var arrow) && arrow.TryGetInt32(out var arrowValue))
            Step("arrow.position", () => dimension.SetState_ArrowPosition(arrowValue));
        if (kind == AltiumEnum.Value<PCB.TDimensionKind>("eAngularDimension"))
        {
            var angular = (PCB.IPCB_AngularDimension)dimension;
            // Without an explicit radius AD26 draws the arc with its default (tiny) radius, which renders as a
            // degenerate sliver next to the vertex; the sector picks which of the four angles between the lines is measured.
            if (props.TryGetProperty("radius_nm", out _))
                Step("angular.radius", () => angular.SetState_Radius(NativeUnits.NanometersToCoord(RequiredInteger(props, "radius_nm"))));
            if (props.TryGetProperty("sector", out var sector) && sector.TryGetInt32(out var sectorValue))
                Step("angular.sector", () => angular.SetState_Sector(sectorValue));
        }
        // Do not call References_Validate here. In AD26.8.1 it dereferences a
        // null native anchor for otherwise valid free-coordinate references.
        // The transaction's save/close/reopen typed read-back is the stronger
        // validation boundary and rejects any reference that did not persist.
    }
    private static PCB.IPCB_Contour Contour(PCB.IPCB_ServerInterface server, long[][] points)
    {
        var contour = PCB.IPCB_ServerInterfaceHelper.PCBContourFactory(server) ?? throw new ApiException(422, "CONTOUR_CREATE_FAILED", "region");
        foreach (var point in points)
            contour.AddPoint(NativeUnits.NanometersToCoord(point[0]), NativeUnits.NanometersToCoord(point[1]));
        return contour;
    }
    private static long[][] Points(JsonElement props, string name)
    {
        if (!props.TryGetProperty(name, out var values) || values.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "POINT_RING_REQUIRED", name);
        return ParsePoints(values, name);
    }
    private static long[][] ParsePoints(JsonElement values, string name)
    {
        var result = values.EnumerateArray().Select(value => { if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2 || !value[0].TryGetInt64(out var x) || !value[1].TryGetInt64(out var y)) throw new ApiException(400, "INTEGER_POINT_REQUIRED", name); NativeUnits.NanometersToCoord(x); NativeUnits.NanometersToCoord(y); return new[] { x, y }; }).ToList();
        if (result.Count > 1 && result[0].SequenceEqual(result[^1]))
            result.RemoveAt(result.Count - 1);
        if (result.Count < 3)
            throw new ApiException(400, "POINT_RING_TOO_SHORT", name);
        if (result.Zip(result.Skip(1).Append(result[0])).Any(pair => pair.First.SequenceEqual(pair.Second)))
            throw new ApiException(400, "ZERO_LENGTH_EDGE", name);
        return [.. result];
    }
    private static long[][][] PointRings(JsonElement props, string name)
    {
        if (!props.TryGetProperty(name, out var values))
            return [];
        if (values.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "POINT_RINGS_REQUIRED", name);
        return values.EnumerateArray().Select(value => ParsePoints(value, name)).ToArray();
    }
    private static long[][] ContourPoints(PCB.IPCB_Contour contour) => Enumerable.Range(0, contour.GetState_Count()).Select(index => new[] { NativeUnits.CoordToNanometers(contour.GetState_PointX(index)), NativeUnits.CoordToNanometers(contour.GetState_PointY(index)) }).ToArray();
    private static bool PointRingsNear(long[][] expected, long[][] actual) => expected.Length == actual.Length && expected.Zip(actual).All(pair => Math.Abs(pair.First[0] - pair.Second[0]) <= 10 && Math.Abs(pair.First[1] - pair.Second[1]) <= 10);
    private static bool RegionMatches(PCB.IPCB_Region region, JsonElement props)
    {
        var expected = Points(props, "points_nm");
        var actual = PCB.IPCB_RegionHelper.GetMainContour(region);
        if (actual is null || !PointRingsNear(expected, ContourPoints(actual)))
            return false;
        var holes = PointRings(props, "holes_nm");
        if (region.GetHoleCount() != holes.Length)
            return false;
        for (var index = 0; index < holes.Length; index++)
            if (!PointRingsNear(holes[index], ContourPoints(PCB.IPCB_RegionHelper.GetHole(region, index))))
                return false;
        if (props.TryGetProperty("name", out _) && !string.Equals(JsonFields.String(props, "name") ?? "", region.GetState_Name() ?? "", StringComparison.Ordinal))
            return false;
        if (props.TryGetProperty("region_kind", out var kind) && kind.TryGetInt32(out var expectedKind) && (int)PCB.IPCB_RegionHelper.GetState_Kind(region) != expectedKind)
            return false;
        return true;
    }
    private static bool PolygonMatches(PCB.IPCB_Polygon polygon, JsonElement props)
    {
        var expected = Points(props, "points_nm");
        var actual = Enumerable.Range(0, polygon.GetState_PointCount()).Select(index => { var segment = PCB.IPCB_PolygonHelper.GetState_Segments(polygon, index); return new[] { NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy) }; }).ToArray();
        if (!PointRingsNear(expected, actual))
            return false;
        if (props.TryGetProperty("track_width_nm", out _) && Math.Abs(RequiredInteger(props, "track_width_nm") - NativeUnits.CoordToNanometers(polygon.GetState_TrackSize())) > 10)
            return false;
        if (props.TryGetProperty("grid_nm", out _) && Math.Abs(RequiredInteger(props, "grid_nm") - NativeUnits.CoordToNanometers(polygon.GetState_Grid())) > 10)
            return false;
        if (props.TryGetProperty("min_track_nm", out _) && Math.Abs(RequiredInteger(props, "min_track_nm") - NativeUnits.CoordToNanometers(polygon.GetState_MinTrack())) > 10)
            return false;
        if (props.TryGetProperty("name", out _) && !string.Equals(JsonFields.String(props, "name") ?? "", polygon.GetState_Name() ?? "", StringComparison.Ordinal))
            return false;
        if (props.TryGetProperty("pour_over", out var pour) && pour.TryGetInt32(out var pourValue) && (int)PCB.IPCB_PolygonHelper.GetState_PourOver(polygon) != pourValue)
            return false;
        if (props.TryGetProperty("hatch_style", out var hatch) && hatch.TryGetInt32(out var hatchValue) && (int)PCB.IPCB_PolygonHelper.GetState_PolyHatchStyle(polygon) != hatchValue)
            return false;
        if (props.TryGetProperty("remove_islands", out _) && polygon.GetState_RemoveDead() != JsonFields.Bool(props, "remove_islands", false))
            return false;
        if (props.TryGetProperty("island_area_internal", out var area) && area.TryGetDouble(out var areaValue) && Math.Abs(polygon.GetState_IslandAreaThreshold() - areaValue) > 0.000001)
            return false;
        if (props.TryGetProperty("remove_narrow_necks", out _) && polygon.GetState_RemoveNarrowNecks() != JsonFields.Bool(props, "remove_narrow_necks", false))
            return false;
        if (props.TryGetProperty("neck_width_nm", out _) && Math.Abs(RequiredInteger(props, "neck_width_nm") - NativeUnits.CoordToNanometers(polygon.GetState_NeckWidthThreshold())) > 10)
            return false;
        if (props.TryGetProperty("clip_acute_corners", out _) && polygon.GetState_ClipAcuteCorners() != JsonFields.Bool(props, "clip_acute_corners", false))
            return false;
        if (props.TryGetProperty("mitre_corners", out _) && polygon.GetState_MitreCorners() != JsonFields.Bool(props, "mitre_corners", false))
            return false;
        if (props.TryGetProperty("arc_approximation_nm", out _) && Math.Abs(RequiredInteger(props, "arc_approximation_nm") - NativeUnits.CoordToNanometers(polygon.GetState_ArcApproximation())) > 10)
            return false;
        return true;
    }
    private static bool TestpointMatches(PCB.IPCB_Primitive primitive, JsonElement props)
    {
        var requested = props.TryGetProperty("top", out _) || props.TryGetProperty("bottom", out _) || props.TryGetProperty("assembly_top", out _) || props.TryGetProperty("assembly_bottom", out _);
        if (!requested)
            return !(primitive.GetState_IsTestPoint_Top() || primitive.GetState_IsTestPoint_Bottom() || primitive.GetState_IsAssyTestPoint_Top() || primitive.GetState_IsAssyTestPoint_Bottom());
        return primitive.GetState_IsTestPoint_Top() == JsonFields.Bool(props, "top", true) && primitive.GetState_IsTestPoint_Bottom() == JsonFields.Bool(props, "bottom", false) && primitive.GetState_IsAssyTestPoint_Top() == JsonFields.Bool(props, "assembly_top", false) && primitive.GetState_IsAssyTestPoint_Bottom() == JsonFields.Bool(props, "assembly_bottom", false);
    }
    private static void SetViaSpan(PCB.IPCB_Board board, PCB.IPCB_Via via, string start, string stop)
    {
        PCB.IPCB_ViaHelper.SetState_LowLayer(via, FindStackLayer(board, start));
        PCB.IPCB_ViaHelper.SetState_HighLayer(via, FindStackLayer(board, stop));
    }
    private static bool ViaSpanMatches(PCB.IPCB_Board board, PCB.IPCB_Via via, JsonElement props)
    {
        var start = StackLayerName(board, JsonFields.String(props, "start_layer") ?? "Top Layer");
        var stop = StackLayerName(board, JsonFields.String(props, "stop_layer") ?? "Bottom Layer");
        var actualStart = ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_LowLayer(via));
        var actualStop = ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_HighLayer(via));
        return string.Equals(start, actualStart, StringComparison.OrdinalIgnoreCase) && string.Equals(stop, actualStop, StringComparison.OrdinalIgnoreCase);
    }
    internal static string? ViaLayerName(PCB.IPCB_Board board, PCB.V7_LayerBase? layer) => layer is null ? null : board.LayerName(layer);
    private static PCB.V7_LayerBase FindStackLayer(PCB.IPCB_Board board, string requested) => StackLayer(board, requested).Layer;

    /// <summary>The shared stack-layer lookup (via spans, drill pairs, plane layers, routing probes): the board's own layer name,
    /// else the V6 name by layer id (Top Layer / Bottom Layer / Mid-Layer n / Internal Plane n), so user-renamed stacks work.
    /// PCB_LAYER_NOT_FOUND lists the board's real copper layer names. Name = the board's own spelling, LayerId = TV6_Layer id.</summary>
    internal static (PCB.V7_LayerBase Layer, string Name, int LayerId) StackLayer(PCB.IPCB_Board board, string requested) =>
        TryStackLayer(board, requested, out var names) ?? throw new ApiException(404, "PCB_LAYER_NOT_FOUND", RenderLayerResolver.StackLayerNotFound(requested, names));

    /// <summary>The board's own name for a requested stack layer, or the request unchanged when the board has no such layer.</summary>
    internal static string StackLayerName(PCB.IPCB_Board board, string requested) => TryStackLayer(board, requested, out _)?.Name ?? requested;

    /// <summary>The board's stack rows (layer id, name, kind, generic n) and the V6 top/bottom ids, for
    /// RenderLayerResolver.StackLayer outside this class (pcb.rules.apply per-layer Width, RULES-LAYERWIDTH).</summary>
    internal static (List<RenderLayerResolver.StackLayerRow> Rows, int Top, int Bottom) StackLayerRows(PCB.IPCB_Board board)
    {
        TryStackLayer(board, "", out var rows);
        return (rows, (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer"), (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer"));
    }

    private static (PCB.V7_LayerBase Layer, string Name, int LayerId)? TryStackLayer(PCB.IPCB_Board board, string requested, out List<RenderLayerResolver.StackLayerRow> rows)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", requested);
        var mid1 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MidLayer1");
        var mid30 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MidLayer30");
        var plane1 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1");
        var plane16 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16");
        var top = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer");
        var bottom = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer");
        rows = [];
        var layers = new List<PCB.IPCB_LayerObject>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
            if (layer is PCB.IPCB_LayerObject value)
            {
                var id = (int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
                var plane = id >= plane1 && id <= plane16;
                var kind = RenderLayerResolver.StackKind(id, top, bottom, mid1, mid30, plane1, plane16);
                int? generic = id >= mid1 && id <= mid30 ? id - mid1 + 1 : plane ? id - plane1 + 1 : null;
                rows.Add(new(layers.Count, id, value.GetState_LayerName() ?? "", kind, generic));
                layers.Add(value);
            }
        var hit = RenderLayerResolver.StackLayer(requested, rows, top, bottom);
        return hit is null ? null : (PCB.IPCB_LayerObjectHelper.V7_LayerID(layers[hit.Index]), hit.Name, hit.LayerId);
    }
    private static bool DimensionMatches(PCB.IPCB_Dimension dimension, JsonElement props)
    {
        if (PCB.IPCB_DimensionHelper.GetState_DimensionKind(dimension) != DimensionKind(RequiredString(props, "kind")))
            return false;
        var expected = props.GetProperty("references_nm").EnumerateArray().Select(value => new[] { value[0].GetInt64(), value[1].GetInt64() }).ToArray();
        var actual = Enumerable.Range(0, dimension.GetState_References_Count()).Select(index => { var reference = PCB.IPCB_DimensionHelper.GetState_References(dimension, index); return new[] { NativeUnits.CoordToNanometers(reference.Point.X), NativeUnits.CoordToNanometers(reference.Point.Y) }; }).ToArray();
        if (!PointRingsNear(expected, actual))
            return false;
        bool Coord(string name, int actualValue) => !props.TryGetProperty(name, out _) || Math.Abs(RequiredInteger(props, name) - NativeUnits.CoordToNanometers(actualValue)) <= 10;
        bool Integer(string name, int actualValue) => !props.TryGetProperty(name, out var value) || !value.TryGetInt32(out var expectedValue) || expectedValue == actualValue;
        if (props.TryGetProperty("text_at_nm", out _))
        {
            var at = Point(props, "text_at_nm");
            if (Math.Abs(at[0] - NativeUnits.CoordToNanometers(dimension.GetState_TextX())) > 10 || Math.Abs(at[1] - NativeUnits.CoordToNanometers(dimension.GetState_TextY())) > 10)
                return false;
        }
        if (!Coord("line_width_nm", dimension.GetState_LineWidth()) || !Coord("text_height_nm", dimension.GetState_TextHeight()) || !Coord("text_width_nm", dimension.GetState_TextWidth()) || !Coord("text_line_width_nm", dimension.GetState_TextLineWidth()) || !Coord("text_gap_nm", dimension.GetState_TextGap()) || !Coord("arrow_size_nm", dimension.GetState_ArrowSize()) || !Coord("arrow_line_width_nm", dimension.GetState_ArrowLineWidth()) || !Coord("arrow_length_nm", dimension.GetState_ArrowLength()) || !Coord("extension_offset_nm", dimension.GetState_ExtensionOffset()) || !Coord("extension_line_width_nm", dimension.GetState_ExtensionLineWidth()) || !Coord("extension_pick_gap_nm", dimension.GetState_ExtensionPickGap()))
            return false;
        if (!Integer("precision", dimension.GetState_TextPrecision()) || !Integer("unit", (int)PCB.IPCB_DimensionHelper.GetState_TextDimensionUnit(dimension)) || !Integer("style", (int)PCB.IPCB_DimensionHelper.GetState_Style(dimension)) || !Integer("text_position", (int)PCB.IPCB_DimensionHelper.GetState_TextPosition(dimension)) || !Integer("arrow_position", (int)PCB.IPCB_DimensionHelper.GetState_ArrowPosition(dimension)))
            return false;
        if (PCB.IPCB_DimensionHelper.GetState_DimensionKind(dimension) == AltiumEnum.Value<PCB.TDimensionKind>("eAngularDimension")
            && (!Coord("radius_nm", ((PCB.IPCB_AngularDimension)dimension).GetState_Radius()) || !Integer("sector", (int)((PCB.IPCB_AngularDimension)dimension).GetState_Sector())))
            return false;
        if (props.TryGetProperty("prefix", out _) && !string.Equals(JsonFields.String(props, "prefix") ?? "", dimension.GetState_TextPrefix() ?? "", StringComparison.Ordinal))
            return false;
        if (props.TryGetProperty("suffix", out _) && !string.Equals(JsonFields.String(props, "suffix") ?? "", dimension.GetState_TextSuffix() ?? "", StringComparison.Ordinal))
            return false;
        return true;
    }
    private static PCB.TDimensionKind DimensionKind(string value) => value.ToLowerInvariant() switch { "linear" => AltiumEnum.Value<PCB.TDimensionKind>("eLinearDimension"), "angular" => AltiumEnum.Value<PCB.TDimensionKind>("eAngularDimension"), "radial" => AltiumEnum.Value<PCB.TDimensionKind>("eRadialDimension"), "leader" => AltiumEnum.Value<PCB.TDimensionKind>("eLeaderDimension"), "datum" => AltiumEnum.Value<PCB.TDimensionKind>("eDatumDimension"), "baseline" => AltiumEnum.Value<PCB.TDimensionKind>("eBaselineDimension"), "center" => AltiumEnum.Value<PCB.TDimensionKind>("eCenterDimension"), "linear-diameter" => AltiumEnum.Value<PCB.TDimensionKind>("eLinearDiameterDimension"), "radial-diameter" => AltiumEnum.Value<PCB.TDimensionKind>("eRadialDiameterDimension"), _ => throw new ApiException(400, "DIMENSION_KIND_UNSUPPORTED", value) };
    private static bool NativeGeometryFamily(string value) => value is "track" or "arc" or "via" or "fill" or "text" or "region" or "polygon" or "keepout" or "testpoint" or "dimension" or "coordinate";
    internal static string Family(PCB.IPCB_Primitive value) => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) switch { "eTrackObject" => "track", "eArcObject" => "arc", "eViaObject" => value.GetState_IsTestPoint_Top() || value.GetState_IsTestPoint_Bottom() || value.GetState_IsAssyTestPoint_Top() || value.GetState_IsAssyTestPoint_Bottom() ? "testpoint" : "via", "eFillObject" => "fill", "eTextObject" => "text", "eRegionObject" => value.GetState_IsKeepout() ? "keepout" : "region", "ePolyObject" => "polygon", "eDimensionObject" => "dimension", "eCoordinateObject" => "coordinate", _ => ((PCB.TObjectId)value.Internal_GetState_ObjectID()).ToString() };
    internal static string? NetName(PCB.IPCB_Primitive primitive)
    {
        try
        {
            return (primitive.Internal_GetState_Net() as PCB.IPCB_Net)?.GetState_Name();
        }
        catch (COMException) { return null; }
        catch (InvalidCastException) { return null; }
    }
    /// <summary>The board origin (AD26 XOrigin/YOrigin) in nm; inspect coordinates stay absolute, subtract this for origin-relative values.</summary>
    internal static long[] BoardOriginNm(PCB.IPCB_Board board) => [NativeUnits.CoordToNanometers(board.GetState_XOrigin()), NativeUnits.CoordToNanometers(board.GetState_YOrigin())];
    /// <summary>"altium-none" when AD26 assigns the object no UniqueID (vias, polygons and free primitives often have none); null otherwise.</summary>
    internal static string? UniqueIdReason(string? uniqueId) => string.IsNullOrEmpty(uniqueId) ? "altium-none" : null;
    /// <summary>D3 (recheck 2026-12-03): AD26 gives vias, polygons and track/arc primitives no UniqueId (unique_id null,
    /// reason altium-none). stable_id is etch's deterministic substitute: "g1:" + the first 16 hex digits of SHA-256 over the
    /// object kind, V6 layer and the kind's defining geometry, all numbers culture-invariant: track ends + width; arc centre,
    /// radius, angles + width; via centre, size, hole and layer span; pad centre, shape, top/mid/bottom size, rotation and hole;
    /// region main contour; polygon outline segments (not the poured copper, so a repour keeps the id); fill corners + rotation;
    /// other kinds their bounding rectangle. The net name is not hashed (renaming a net keeps the ids). It is stable across
    /// sessions and file round trips while the object is unchanged, changes when it moves or is edited, and two objects share
    /// it only when they are exact duplicates. It is never written to the design and never stands in for unique_id.</summary>
    internal static string? StableId(PCB.IPCB_Primitive primitive)
    {
        static string N(long value) => ProviderData.RecheckMathCore.Num(value);
        static string D(double value) => ProviderData.RecheckMathCore.Num(value);
        static string L(params long[] values) => ProviderData.RecheckMathCore.Nums(values);
        try
        {
            var kind = primitive.Internal_GetState_ObjectID();
            var parts = new List<string> { N(kind), N(primitive.Internal_GetState_Layer()) };
            // Switch on the object id, never on a type pattern: AD26 COM objects answer QueryInterface for sibling interfaces
            // (test machine 2026-12-04: vias, arcs and polygons matched IPCB_Track, then threw on its getters).
            switch (AltiumEnum.NameOf((PCB.TObjectId)kind))
            {
                case "eTrackObject":
                    var track = (PCB.IPCB_Track)primitive;
                    parts.Add(L(track.GetState_X1(), track.GetState_Y1(), track.GetState_X2(), track.GetState_Y2(), track.GetState_Width()));
                    break;
                case "eArcObject":
                    var arc = (PCB.IPCB_Arc)primitive;
                    parts.Add(L(arc.GetState_CenterX(), arc.GetState_CenterY(), arc.GetState_Radius(), arc.GetState_LineWidth()) + "," + D(arc.GetState_StartAngle()) + "," + D(arc.GetState_EndAngle()));
                    break;
                case "eViaObject":
                    var via = (PCB.IPCB_Via)primitive;
                    parts.Add(L(via.GetState_XLocation(), via.GetState_YLocation(), via.GetState_Size(), via.GetState_HoleSize(),
                        (long?)PCB.IPCB_ViaHelper.GetState_LowLayer(via)?.GetID() ?? -1, (long?)PCB.IPCB_ViaHelper.GetState_HighLayer(via)?.GetID() ?? -1));
                    break;
                case "ePadObject":
                    var pad = (PCB.IPCB_Pad)primitive;
                    parts.Add(L(pad.GetState_XLocation(), pad.GetState_YLocation(), pad.Internal_GetState_TopShape(), pad.GetState_TopXSize(), pad.GetState_TopYSize(),
                        pad.GetState_MidXSize(), pad.GetState_MidYSize(), pad.GetState_BotXSize(), pad.GetState_BotYSize(), pad.GetState_HoleSize()) + "," + D(pad.GetState_Rotation()));
                    break;
                case "eRegionObject":
                    if (PCB.IPCB_RegionHelper.GetMainContour((PCB.IPCB_Region)primitive) is { } contour)
                        parts.Add(string.Join(";", Enumerable.Range(0, contour.GetState_Count()).Select(i => L(contour.GetState_PointX(i), contour.GetState_PointY(i)))));
                    break;
                case "ePolyObject":
                    var polygon = (PCB.IPCB_Polygon)primitive;
                    parts.Add(string.Join(";", Enumerable.Range(0, polygon.GetState_PointCount()).Select(i =>
                    {
                        var segment = PCB.IPCB_PolygonHelper.GetState_Segments(polygon, i);
                        return segment.Kind == AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine") ? L(segment.Vx, segment.Vy)
                            : L(segment.Vx, segment.Vy, segment.Cx, segment.Cy, segment.Radius) + "," + D(segment.Angle1) + "," + D(segment.Angle2);
                    })));
                    break;
                default:
                    var rect = PCB.IPCB_PrimitiveHelper.BoundingRectangle(primitive);
                    parts.Add(L(rect.X1, rect.Y1, rect.X2, rect.Y2));
                    break;
            }
            return StableIdOf(parts);
        }
        catch (Exception error) when (error is COMException or InvalidCastException or NullReferenceException) { return null; }
    }

    internal static string StableIdOf(IEnumerable<string> parts) => ProviderData.RecheckMathCore.StableId(parts);
    /// <summary>Layer class of a primitive: copper (signal, internal plane, multi-layer), mechanical (Mechanical 1..n incl.
    /// AD26 extended mechanical layers 17+), overlay, paste, solder or other. The V6 layer id is the proven read; when it does
    /// not classify (layers without a V6 id), the numeric V7 layer id (IV7_Layer.GetID) decides.</summary>
    internal static string LayerKind(PCB.IPCB_Primitive primitive)
    {
        // Live 2026-12-03 (4-layer test board, test machine): the managed V7_Layer class cast + predicates classified every primitive as "other",
        // including L1/L4 tracks and MultiLayer vias. The V6 layer id (Internal_GetState_Layer) is the proven read.
        int id;
        try { id = primitive.Internal_GetState_Layer(); }
        catch (COMException) { id = -1; }
        var kind = LayerKindFromV6(id);
        if (kind != "other")
            return kind;
        try
        {
            var layer = primitive.Internal_GetState_V7Layer();
            return layer is null ? kind : LayerKindFromV7Id(layer.GetID());
        }
        catch (COMException) { return kind; }
    }
    /// <summary>AD26 numeric V7 layer ids (read from a 4-layer test board's V9_*_LAYERID records): 0x0100nnnn signal (top 0x0001, bottom
    /// 0xFFFF), 0x0101nnnn internal plane, 0x0102nnnn Mechanical n (all of 1..1024), 0x0103nnnn misc (6/7 overlay, 8/9 paste,
    /// 10/11 solder, 15 MultiLayer), 0x0104nnnn dielectric.</summary>
    internal static string LayerKindFromV7Id(long id)
    {
        var family = (id >> 16) & 0xFFFF;
        var index = id & 0xFFFF;
        return family switch
        {
            0x0100 or 0x0101 => "copper",
            0x0102 => "mechanical",
            0x0103 => index switch
            {
                0x06 or 0x07 => "overlay",
                0x08 or 0x09 => "paste",
                0x0A or 0x0B => "solder",
                0x0F => "copper",
                _ => "other"
            },
            _ => "other"
        };
    }
    internal static string LayerKindFromV6(int id)
    {
        if ((id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer") && id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer"))
            || (id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") && id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16"))
            || id == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer"))
            return "copper";
        if ((id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical1") && id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical16")))
            return "mechanical";
        if (id == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopOverlay") || id == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomOverlay"))
            return "overlay";
        if (id == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopPaste") || id == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomPaste"))
            return "paste";
        if (id == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopSolder") || id == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomSolder"))
            return "solder";
        return "other";
    }
    internal static string? LayerName(PCB.IPCB_Board board, PCB.IPCB_Primitive primitive)
    {
        try
        {
            var layer = primitive.Internal_GetState_V7Layer();
            return layer is null ? null : board.LayerName(layer);
        }
        catch (COMException) { return null; }
    }
    /// <summary>CTXHOLE1: true when the primitive sits on the Multi-Layer by layer identity (V6 eV6_MultiLayer), whatever
    /// the board calls that layer (a renamed stack shows it as e.g. "MultiLayer"); never a display-name compare.</summary>
    internal static bool OnMultiLayer(PCB.IPCB_Primitive primitive)
    {
        try { return primitive.Internal_GetState_Layer() == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer"); }
        catch (COMException) { return false; }
    }
    /// <summary>CTXHOLE1: the layer name the routing readers write and compare: canonical "Multi-Layer" for the Multi-Layer
    /// (by identity), else the board's display name (copper layers keep the names the layers and rules tables use).</summary>
    internal static string? ContextLayerName(PCB.IPCB_Board board, PCB.IPCB_Primitive primitive) =>
        OnMultiLayer(primitive) ? "Multi-Layer" : LayerName(board, primitive);
    /// <summary>The native layer a requested name resolves to: a V6 layer id (fixed layers and stack layers) or a V7 mechanical
    /// layer id. Readback compares this identity, never the display name, so a board-renamed layer (Mechanical 1 shown as
    /// "Outline") still matches.</summary>
    internal readonly record struct LayerTarget(int LayerId, PCB.V7_LayerBase? Mechanical);

    internal static void SetLayer(PCB.IPCB_Board board, PCB.IPCB_Primitive primitive, string requested)
    {
        var target = ResolveLayer(board, requested);
        if (target.Mechanical is not null)
            PCB.IPCB_PrimitiveHelper.SetState_V7Layer(primitive, target.Mechanical);
        else
            primitive.SetState_Layer(target.LayerId);
    }

    internal static bool OnLayer(PCB.IPCB_Primitive primitive, LayerTarget target)
    {
        try
        {
            return target.Mechanical is not null
                ? PCB.IPCB_PrimitiveHelper.GetState_V7Layer(primitive)?.ID == target.Mechanical.ID
                : primitive.Internal_GetState_Layer() == target.LayerId;
        }
        catch (COMException) { return false; }
    }

    internal static LayerTarget ResolveLayer(PCB.IPCB_Board board, string requested)
    {
        var key = RenderLayerResolver.NameKey(requested);
        var legacy = key switch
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
            "keepoutlayer" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_KeepOutLayer"),
            "mechanical1" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical1"),
            "mechanical2" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical2"),
            "mechanical9" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical9"),
            "mechanical11" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical11"),
            "mechanical13" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical13"),
            "mechanical15" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical15"),
            "mechanical16" => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical16"),
            _ => -1
        };
        if (legacy >= 0)
            return new LayerTarget(legacy, null);
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", requested);
        // Exact (case-insensitive) stack name first, then the shared spelling rule the readback compare uses (SameLayerName).
        PCB.IPCB_LayerObject_V7? spelled = null;
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
        {
            var name = (layer as PCB.IPCB_LayerObject)?.GetState_LayerName();
            if (name?.Equals(requested, StringComparison.OrdinalIgnoreCase) == true)
                return new LayerTarget((int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer), null);
            if (spelled is null && RenderLayerResolver.SameLayerName(requested, name))
                spelled = layer;
        }
        if (spelled is not null)
            return new LayerTarget((int)PCB.IPCB_LayerObject_V7Helper.LayerId(spelled), null);
        // Mechanical layers are not in the V7 stack walk: match the board's mechanical layers by name (all of them, not
        // only the fixed V6 Mechanical 1-16 keys above).
        var mechanical = PcbPrimitiveActions.FindMechanicalLayer(board, requested);
        if (mechanical is not null)
            return new LayerTarget(-1, mechanical.Id);
        throw new ApiException(409, "TARGET_LAYER_NOT_FOUND", requested);
    }

    private static void ValidatePlan(JsonElement plan)
    {
        if (plan.TryGetProperty("applicable", out var applicable) && applicable.ValueKind == JsonValueKind.False)
            throw new ApiException(409, "ROOM_PLAN_NOT_APPLICABLE", "Plan contains unresolved conflicts.");
        if (plan.TryGetProperty("conflicts", out var conflicts) && conflicts.ValueKind == JsonValueKind.Array && conflicts.GetArrayLength() > 0)
            throw new ApiException(409, "ROOM_PLAN_HAS_CONFLICTS", "Plan contains unresolved conflicts.", new
            {
                count = conflicts.GetArrayLength()
            });
        if (!plan.TryGetProperty("operations", out var operations) || operations.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "ROOM_PLAN_OPERATIONS_REQUIRED", "Plan requires operations array.");
        if (string.IsNullOrWhiteSpace(JsonFields.String(plan, "plan_hash")))
            throw new ApiException(400, "ROOM_PLAN_HASH_REQUIRED", "Plan requires plan_hash.");
        var ids = new Dictionary<int, string>();
        foreach (var operation in operations.EnumerateArray())
        {
            var action = JsonFields.String(operation, "action") ?? "create";
            var family = RequiredString(operation, "family");
            RequiredString(operation, "address");
            RequiredString(operation, "instance_id");
            if (!operation.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "ROOM_OPERATION_PROPERTIES_REQUIRED", "Room operation properties must be an object.");
            if (action == "verify")
            {
                if (!IsRoutingContractFamily(family))
                    throw new ApiException(409, "ROOM_VERIFY_FAMILY_NOT_SUPPORTED", family);
                if (!properties.TryGetProperty("geometry_addresses", out var addresses) || addresses.ValueKind != JsonValueKind.Array || addresses.GetArrayLength() == 0)
                    throw new ApiException(400, "ROOM_VERIFY_MEMBERS_REQUIRED", "Routing verification requires a non-empty geometry_addresses array.", new
                    {
                        family
                    });
                foreach (var value in addresses.EnumerateArray())
                    if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                        throw new ApiException(400, "ROOM_VERIFY_MEMBER_INVALID", "Each routing-contract member must be a non-empty managed geometry address.", new
                        {
                            family
                        });
                continue;
            }
            if (action is not ("create" or "update"))
                throw new ApiException(409, "ROOM_OPERATION_ACTION_NOT_SUPPORTED", action);
            if (family is "component-placement" or "room-shape")
                continue;
            if (!NativeGeometryFamily(family))
                throw new ApiException(409, "ROOM_GEOMETRY_FAMILY_NOT_PROMOTED", family);
            var address = RequiredString(operation, "address");
            var id = ManagedIndex(address);
            if (ids.TryGetValue(id, out var other) && !other.Equals(address, StringComparison.Ordinal))
                throw new ApiException(409, "ROOM_OWNERSHIP_INDEX_COLLISION", "Two room operations map to the same native ownership index.", new
                {
                    ownership_index = id,
                    addresses = new[] { other, address }
                });
            ids[id] = address;
        }
    }
    private static bool IsRoutingContractFamily(string family) => family is "differential_pair" or "xsignal" or "tuning_group";
    private static PCB.IPCB_Board Board(string path)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        return PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
    }
    private static PCB.IPCB_Primitive[] Objects(PCB.IPCB_Board board)
    {
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", "");
        var values = new List<PCB.IPCB_Primitive>();
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                values.Add(value);
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return [.. values];
    }
    private static long[] Point(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var point) || point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2 || !point[0].TryGetInt64(out var x) || !point[1].TryGetInt64(out var y))
            throw new ApiException(400, "INTEGER_POINT_REQUIRED", name);
        NativeUnits.NanometersToCoord(x);
        NativeUnits.NanometersToCoord(y);
        return [x, y];
    }
    private static long RequiredInteger(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var result) ? result : throw new ApiException(400, "INTEGER_REQUIRED", name);
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string RequirePath(JsonElement parameters)
    {
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "path"));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "INVALID_PCBDOC_EXTENSION", path);
        return path;
    }
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
    private static void ClosePath(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var open = IClientHelper.GetDocumentByPath(client, path);
            if (open is null)
                return;
            IClientHelper.CloseDocument(client, open);
            Thread.Sleep(50);
        }
        if (IClientHelper.GetDocumentByPath(client, path) is not null)
            throw new ApiException(422, "PCBDOC_CLOSE_FAILED", path);
    }
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
    // Room ownership index persisted as the native union index (etch seed).
    internal const string RoomSeed = "etch-room:";
    internal static int ManagedIndex(string address) => SeededRoomIndex(RoomSeed, address);
    internal static int SeededRoomIndex(string seed, string address)
    {
        var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed + address));
        return 0x40000000 | (BitConverter.ToInt32(hash, 0) & 0x3FFFFFFF);
    }
    private static int OwnedIndex<TValue>(Dictionary<int, TValue[]> byOwnership, string address) => ManagedIndex(address);
    private static string HashNative(PCB.IPCB_Primitive[] values)
    {
        var canonical = values.Select(value => new { id = value.GetState_UniqueId(), type = value.Internal_GetState_ObjectID(), net = NetName(value) }).OrderBy(value => value.id, StringComparer.Ordinal).ToArray();
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(canonical)))).ToLowerInvariant();
    }

    private sealed record ComponentReadback(string designator, string source_designator, string source_unique_id, string source_hierarchical_path, int channel_offset, long x_nm, long y_nm, double rotation_deg, bool bottom_side, bool locked, string unique_id, object overlay)
    {
        /// <summary>The placed component's component type token (<see cref="ComponentKinds"/>).</summary>
        public string component_kind { get; init; } = ComponentKinds.Default;
    }
    private sealed record ClassReadback(string name, int member_kind, string[] members, string unique_id);
    private sealed record Verification(bool passed, int checked_operation_count, int difference_count, object[] differences, string? plan_hash, string native_state_hash);
}
