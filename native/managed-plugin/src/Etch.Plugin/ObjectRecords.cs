using System.Runtime.InteropServices;

namespace Etch.Plugin;

/// <summary>
/// The one object record shared by the C6 read actions (query, selection, show targets, distance
/// locators): kind, identity, owner, net/layer, bounds in mm and a locator that a later mutating
/// action can re-validate. Ported from the selection research (S1/S2/S4, session 3, 2026-10-03);
/// see MANAGED-API "Object records".
/// </summary>
internal static class ObjectRecords
{
    internal const string Schema = "org.etch.object-record";
    internal const string Version = "1.3.0";

    internal sealed record Owner(string kind, string? designator, string? unique_id, string? physical_designator = null);

    /// <summary><c>identity</c>: <c>unique_id</c> (all schematic kinds; PCB components, pads,
    /// rooms), <c>guid</c> (other PCB objects), <c>dimension_parent</c> (generated dimension
    /// track/text, whose own GUIDs regenerate on reopen) or <c>fingerprint_only</c>.</summary>
    internal sealed record Locator(string document_path, string document_sha256, string identity, string? unique_id, string? guid, string? dimension_guid, string fingerprint_sha256);

    internal sealed record Record(string document, string kind, int object_id, string? unique_id, string? designator, string? physical_designator, Owner? owner, string? pad,
        string? net, string? layer, double[]? bounds_mm, Locator locator, object? mapping, string[] unavailable_fields, string? name = null);

    /// <summary>Every board object once, including the children of components (pads, bodies, text).</summary>
    internal static List<PCB.IPCB_Primitive> PcbObjects(PCB.IPCB_Board board)
    {
        using var profWalk = Prof.Span("pcb.board_walk");
        var result = new List<PCB.IPCB_Primitive>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", "board");
        void Add(PCB.IPCB_Primitive primitive)
        {
            if (!seen.Add(primitive))
                return;
            result.Add(primitive);
            if (primitive.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
                return;
            var group = (PCB.IPCB_Group)primitive;
            var children = PCB.IPCB_GroupHelper.GroupIterator_Create(group);
            if (children is null)
                return;
            try
            {
                children.SetState_FilterAll();
                for (var child = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(children); child is not null; child = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(children))
                    Add(child);
            }
            finally { var owned = children; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        }
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                Add(primitive);
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return result;
    }

    /// <summary>Objects a user can select on a PCB (the S1 census), including rooms.</summary>
    internal static bool IsPcbSelectable(PCB.IPCB_Primitive value) =>
        value.Internal_GetState_ObjectID() is >= 1 and <= 14 and not 8 ||
        value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eRuleObject") && PCB.IPCB_RuleHelper.GetState_RuleKind((PCB.IPCB_Rule)value) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint");

    internal static Record Pcb(PCB.IPCB_Board board, PCB.IPCB_Primitive primitive, string documentPath, string documentSha256)
    {
        var unavailable = new List<string>();
        var id = primitive.Internal_GetState_ObjectID();
        var room = id == (int)AltiumEnum.Value<PCB.TObjectId>("eRuleObject") && PCB.IPCB_RuleHelper.GetState_RuleKind((PCB.IPCB_Rule)primitive) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint");
        var kind = room ? "room" : AltiumEnum.NameOf((PCB.TObjectId)id) switch
        {
            "eComponentObject" => "component",
            "ePadObject" => "pad",
            "eComponentBodyObject" => "component-body",
            "eNetObject" => "net",
            "eFromToObject" => "from-to",
            "eConnectionObject" => "connection",
            "eBoardOutlineObject" => "board-outline",
            "eRuleObject" => "rule",
            "eViolationObject" => "violation",
            _ => RoomActions.Family(primitive) is var family && family.StartsWith('e') && family.EndsWith("Object")
                ? family[1..^"Object".Length].ToLowerInvariant() : RoomActions.Family(primitive)
        };
        if (id == (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject") && PCB.IPCB_RegionHelper.GetState_Kind((PCB.IPCB_Region)primitive) == AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_BoardCutout"))
            // The board's own planning region also has board-cutout kind; label it board-region so query/delete flows aimed at
            // cutouts never target the board shape (same predicate as pcb.copper.inspect / pcb.mcad.inspect).
            kind = PcbCopperActions.PhantomReason(board, (PCB.IPCB_Region)primitive, PcbCopperActions.BoardRegionIdentities(board, new System.Text.Json.Nodes.JsonArray()),
                PcbCopperActions.OutlineRaw(board)) is null ? "board-cutout" : "board-region";
        var rectangle = PCB.IPCB_PrimitiveHelper.BoundingRectangle(primitive);
        var bounds = new[] { rectangle.X1, rectangle.Y1, rectangle.X2, rectangle.Y2 };
        var component = id == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject") ? (PCB.IPCB_Component)primitive : null;
        var designator = component?.GetState_SourceDesignator();
        // Physical (annotated, per-channel) designator: the component's Name text; differs from the source designator in
        // multi-channel designs (R1 -> R1_CH1). Not part of the fingerprint, so 1.0.0 fingerprints stay valid.
        var physicalDesignator = component is null ? null : Empty(PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text());
        var ownerComponent = component is null ? PCB.IPCB_PrimitiveHelper.GetState_Component(primitive) : null;
        // owner.designator is the source (logical) designator, the same for every channel of a multi-channel board;
        // owner.physical_designator (1.2.0) is the owner's annotated Name text (R4_CHB).
        var owner = ownerComponent is null ? null : new Owner("component", ownerComponent.GetState_SourceDesignator(), Empty(ownerComponent.GetState_UniqueId()),
            Empty(PCB.IPCB_ComponentHelper.GetState_Name(ownerComponent)?.GetState_Text()));
        var pad = id == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject") ? ((PCB.IPCB_Pad)primitive).GetState_Name() : null;
        var net = RoomActions.NetName(primitive);
        var layer = RoomActions.LayerName(board, primitive);
        // name (1.3.0): Altium's own object name for polygons, regions and rooms (BATCH-FIX8); not in the fingerprint.
        string? name = null;
        try
        {
            var objectKind = AltiumEnum.NameOf((PCB.TObjectId)id);
            name = Empty(room ? ((PCB.IPCB_ConfinementConstraint)primitive).GetState_Name()
                : objectKind == "ePolygonObject" ? ((PCB.IPCB_Polygon)primitive).GetState_Name()
                : objectKind == "eRegionObject" ? ((PCB.IPCB_Region)primitive).GetState_Name() : null);
        }
        catch (Exception error) when (error is COMException or InvalidCastException) { unavailable.Add("name"); }
        object geometry = Geometry(board, primitive, id, room, ref bounds);
        var fingerprint = CanonicalJson.Hash(new { kind, id, designator, pad, net, layer, bounds, owner = owner?.designator, geometry, locked = !primitive.GetState_Moveable() });
        var uniqueId = Empty(primitive.GetState_UniqueId());
        string? guid = null, dimensionGuid = null;
        try { guid = UsableGuid(((PCB.IPCB_Primitive2)primitive).GetGUID()); }
        catch (Exception error) when (error is COMException or InvalidCastException) { unavailable.Add("guid"); }
        var dimensionChild = AltiumEnum.NameOf((PCB.TObjectId)id) is "eTrackObject" or "eTextObject" && primitive.GetState_InDimension();
        if (dimensionChild)
        {
            var dimension = PCB.IPCB_PrimitiveHelper.GetState_Dimension(primitive);
            try { dimensionGuid = dimension is null ? null : UsableGuid(((PCB.IPCB_Primitive2)dimension).GetGUID()); }
            catch (Exception error) when (error is COMException or InvalidCastException) { unavailable.Add("dimension_guid"); }
        }
        // S4: native UniqueIds survive save/reopen for components, pads and rooms. Free primitives (vias, tracks, arcs, fills,
        // regions, polygons, texts, dimension children) have no persisted identity: their public GUID regenerates on every
        // load of a file that never stored one (live par2 1.8.6, AD26 example board: new GUID per open for every kind), so
        // their locator identity is the content fingerprint (resolvable while the object is unchanged). guid / dimension_guid
        // stay as per-open handles; older guid / dimension_parent locator labels still resolve.
        var identity = (component is not null || pad is not null || room) && uniqueId is not null ? "unique_id"
            : dimensionChild ? dimensionGuid is null ? "fingerprint_only" : "fingerprint"
            : guid is not null ? "fingerprint"
            : uniqueId is not null ? "unique_id" : "fingerprint_only";
        return new Record("pcb", kind, id, uniqueId, designator, physicalDesignator, owner, pad, net, layer, Millimetres(bounds),
            new Locator(documentPath, documentSha256, identity, uniqueId, guid, dimensionGuid, fingerprint), null, [.. unavailable], name);
    }

    private static object Geometry(PCB.IPCB_Board board, PCB.IPCB_Primitive primitive, int id, bool room, ref int[] bounds)
    {
        if (id == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
        {
            var pad = (PCB.IPCB_Pad)primitive;
            return new { at = new[] { pad.GetState_XLocation(), pad.GetState_YLocation() }, rotation = pad.GetState_Rotation(), top_size = new[] { pad.GetState_TopXSize(), pad.GetState_TopYSize() },
                mid_size = new[] { pad.GetState_MidXSize(), pad.GetState_MidYSize() }, bottom_size = new[] { pad.GetState_BotXSize(), pad.GetState_BotYSize() }, hole_size = pad.GetState_HoleSize() };
        }
        if (id == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
        {
            var component = (PCB.IPCB_Component)primitive;
            var group = (PCB.IPCB_Group)primitive;
            return new { at = new[] { group.GetState_XLocation(), group.GetState_YLocation() }, rotation = component.GetState_Rotation(), source_unique_id = component.GetState_SourceUniqueId(),
                source_hierarchical_path = component.GetState_SourceHierarchicalPath(), pattern = component.GetState_Pattern() };
        }
        if (id == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
        {
            var body = (PCB.IPCB_ComponentBody)primitive;
            return new { standoff = body.GetStandoffHeight(), overall_height = body.GetOverallHeight() };
        }
        if (room)
        {
            var constraint = (PCB.IPCB_ConfinementConstraint)primitive;
            var points = Enumerable.Range(0, constraint.GetState_PointCount()).Select(index => PCB.IPCB_ConfinementConstraintHelper.GetState_Segments(constraint, index))
                .Select(segment => new { x = segment.Vx, y = segment.Vy, kind = (int)segment.Kind, cx = segment.Cx, cy = segment.Cy, radius = segment.Radius, angle1 = segment.Angle1, angle2 = segment.Angle2 }).ToArray();
            if (points.Length > 0)
                bounds = [points.Min(point => point.x), points.Min(point => point.y), points.Max(point => point.x), points.Max(point => point.y)];
            return new { name = constraint.GetState_Name(), points, scope = constraint.GetState_Scope1Expression() };
        }
        return CanonicalJson.Element(RoomActions.PrimitiveDetail(board, primitive)).GetProperty("geometry");
    }

    /// <summary>Every schematic object once; containers (components, sheet symbols, parameter sets,
    /// harness connectors) are walked for their children, and <paramref name="owners"/> records the parent.</summary>
    internal static List<SCH.ISch_BasicContainer> SchObjects(SCH.ISch_BasicContainer sheet, Dictionary<object, SCH.ISch_BasicContainer>? owners = null)
    {
        var result = new List<SCH.ISch_BasicContainer>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        void Walk(SCH.ISch_BasicContainer parent, int depth)
        {
            if (depth > 12)
                throw new ApiException(422, "SCH_DEPTH_INVALID", "Cyclic or too deep schematic hierarchy.");
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(parent);
            if (iterator is null)
                return;
            try
            {
                iterator.SetState_FilterAll();
                iterator.SetState_IterationDepth((int)AltiumEnum.Value<SCH.TIterationDepth>("eIterateFirstLevel"));
                for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                {
                    if (!seen.Add(child))
                        continue;
                    result.Add(child);
                    if (owners is not null)
                        owners[child] = parent;
                    // Runtime wrappers can claim container interfaces for leaves; only known
                    // native container kinds own child iterators.
                    if (AltiumEnum.NameOf((SCH.TObjectId)child.Internal_GetState_ObjectId()) is "eSchComponent" or "eSheetSymbol" or "eParameterSet" or "eHarnessConnector")
                        Walk(child, depth + 1);
                }
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(parent, ref owned); }
        }
        seen.Add(sheet);
        Walk(sheet, 0);
        return result;
    }

    /// <summary>Implementation and map records expose container interfaces but are not selectable objects.</summary>
    internal static bool IsSchSelectable(SCH.ISch_BasicContainer value) => AltiumEnum.NameOf((SCH.TObjectId)value.Internal_GetState_ObjectId()) is not
        ("eImplementation" or "eImplementationMap" or "eImplementationsList" or "eMapDefiner");

    internal static Record Sch(SCH.ISch_GraphicalObject value, SCH.ISch_BasicContainer? ownerContainer, string documentPath, string documentSha256, object? mapping = null, string? net = null)
    {
        var rectangle = SCH.ISch_GraphicalObjectHelper.BoundingRectangle(value);
        var bounds = new[] { rectangle.X1, rectangle.Y1, rectangle.X2, rectangle.Y2 };
        var id = value.Internal_GetState_ObjectId();
        var kind = ((SCH.TObjectId)id).ToString()[1..].ToLowerInvariant() switch
        {
            "schcomponent" => "component",
            "netlabel" => "net-label",
            "powerobject" => "power-port",
            "sheetentry" => "sheet-entry",
            "sheetsymbol" => "sheet-symbol",
            var other => other
        };
        var designator = id == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent") ? SCH.ISch_ComponentHelper.GetState_SchDesignator((SCH.ISch_Component)value)?.GetState_Text() : null;
        var location = SCH.ISch_GraphicalObjectHelper.GetState_Location(value);
        object? detail = null;
        Owner? owner = null;
        string? pin = null;
        if (AltiumEnum.NameOf((SCH.TObjectId)id) is "eWire" or "eBus")
        {
            var line = (SCH.ISch_Polygon)value;
            // Schematic polyline vertices are 1-based.
            detail = Enumerable.Range(1, line.GetState_VerticesCount()).Select(index => { var point = SCH.ISch_PolygonHelper.GetState_Vertex(line, index); return new[] { point.X, point.Y }; }).ToArray();
        }
        if (id == (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
        {
            var pinValue = (SCH.ISch_Pin)value;
            var component = SCH.ISch_PinHelper.OwnerSchComponent(pinValue);
            owner = component is null ? null : new Owner("component", SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text(), Empty(component.GetState_UniqueId()));
            pin = pinValue.GetState_Designator();
            detail = new { name = pinValue.GetState_Name(), number = pin, length = pinValue.GetState_PinLength() };
        }
        if (id == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
        {
            var component = (SCH.ISch_Component)value;
            detail = new { part_count = component.GetState_PartCountNoPart0(), current_part = component.GetState_CurrentPartID(), library_reference = component.GetState_LibReference() };
        }
        // Designators are parameters too; their owner lets `etch render --part` add the label to a SchDoc crop.
        if (AltiumEnum.NameOf((SCH.TObjectId)id) is "eParameter" or "eDesignator")
        {
            if (ownerContainer?.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                owner = new Owner("component", SCH.ISch_ComponentHelper.GetState_SchDesignator((SCH.ISch_Component)ownerContainer)?.GetState_Text(), Empty(ownerContainer.GetState_UniqueId()));
            detail = new { name = ((SCH.ISch_Parameter)value).GetState_Name() };
        }
        if (id == (int)AltiumEnum.Value<SCH.TObjectId>("ePort"))
            detail = new { name = ((SCH.ISch_Port)value).GetState_Name() };
        if (id == (int)AltiumEnum.Value<SCH.TObjectId>("eSheetEntry"))
        {
            var entry = (SCH.ISch_SheetEntry)value;
            var symbol = SCH.ISch_SheetEntryHelper.GetState_OwnerSchSheetSymbol(entry);
            owner = symbol is null ? null : new Owner("sheet-symbol", null, Empty(symbol.GetState_UniqueId()));
            detail = new { name = entry.GetState_Name(), distance_from_top = entry.GetState_DistanceFromTop(), side = entry.Internal_GetState_Side() };
        }
        var geometry = new { bounds, at = new[] { location.X, location.Y }, text = value.GetState_Text(), owner_part_id = value.GetState_OwnerPartId(), owner_display_mode = value.GetState_OwnerPartDisplayMode(), detail };
        var fingerprint = CanonicalJson.Hash(new { kind, id, designator, pin, net, owner = owner?.unique_id, geometry });
        var uniqueId = Empty(value.GetState_UniqueId());
        return new Record("sch", kind, id, uniqueId, designator, null, owner, pin, net, null, Millimetres(bounds),
            new Locator(documentPath, documentSha256, uniqueId is null ? "fingerprint_only" : "unique_id", uniqueId, null, null, fingerprint), mapping, []);
    }

    /// <summary>Bounds in mm; null for objects without geometry (nets, from-tos), never zeros.</summary>
    private static double[]? Millimetres(int[] bounds) => bounds.All(value => value == 0) ? null : bounds.Select(NativeUnits.CoordToMillimeters).ToArray();
    private static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static string? UsableGuid(string? value) => Guid.TryParse(value, out var guid) && guid != Guid.Empty ? value : null;
}
