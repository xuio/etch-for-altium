using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DXP;
using EDP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Harness Design wiring diagram content (*.WirDoc) through the typed schematic SDK: harness components with
/// harness pins, and harness wires drawn pin end to pin end (SchObjectFactory eHarnessComponent / eHarnessPin /
/// eHarnessWire, RegisterSchObjectInContainer, native safe-save). Altium resolves wire-to-pin connectivity itself;
/// the readback reads it from ISch_HarnessWire / ISch_HarnessPin after close and reopen. Layout drawings are read only:
/// their bundles and connection points are derived by Altium from the wiring diagram.</summary>
internal static class HarnessWiringActions
{
    private const int DefaultPitch = 1_000_000;    // 100 mil (10000 internal units per mil)
    private const int DefaultPinLength = 2_000_000; // 200 mil
    private static readonly Regex IdPattern = new("^[A-Za-z0-9_-]{1,32}$", RegexOptions.CultureInvariant);

    private sealed record PinSpec(string Designator, string Name);
    private sealed record ConnectorSpec(string Id, string Designator, int X, int Y, string Side, int Pitch, PinSpec[] Pins, string? Comment);
    private sealed record WireSpec(string Id, string FromConnector, string FromPin, string ToConnector, string ToPin, string? ColorName, string? Designator);

    internal static string PinId(string connectorId, string pinDesignator) => connectorId + "-P" + pinDesignator;

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "harness.wiring.apply params", "path", "expected_sha256", "connectors", "wires");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!path.EndsWith(".WirDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "HARNESS_DOCUMENT_EXTENSION_INVALID", "harness.wiring.apply writes *.WirDoc files.", new { path });
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        var expected = JsonFields.String(parameters, "expected_sha256") ?? throw new ApiException(400, "FIELD_REQUIRED", "expected_sha256");
        var (connectors, wires) = Parse(parameters);
        AutomationModule.LeaseDocumentPaths([path]);
        var actual = Etch.ProviderData.FileSha256.Hex(path);
        if (actual != expected)
            throw new ApiException(409, "NATIVE_STATE_STALE", "Wiring diagram changed after inspection.", new { expected, actual });
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path, "HarnessWiringDiagram");   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open document
        var open = IClientHelper.GetDocumentByPath(client, path);
        if (open is not null && open.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified WirDoc.", new { path });
        // Altium connects harness wire ends only in a .PrjHar or a free document (HARNESS-WIRE-ENDPOINTS-NULL).
        RequireSupportedWiringProject(UnsupportedWiringProject(path), path);

        // Idempotence: when the saved content already matches, do not touch the file.
        var before = ReadContent(client, path);
        if (Matches(before, connectors, wires).Count == 0)
            return new { status = "unchanged", path, sha256 = actual, readback = before, authority = Authority };

        var backupRoot = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var backup = Path.Combine(backupRoot, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        var phase = "open";
        try
        {
            var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "HarnessWiringDiagram", path)
                ?? throw new ApiException(422, "HARNESS_DOCUMENT_OPEN_FAILED", path);
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            if (document.GetKind() != "HarnessWiringDiagram")
                throw new ApiException(422, "HARNESS_WIRING_DOCUMENT_UNAVAILABLE", "Altium did not open this file as a harness wiring diagram.", new { path, kind = document.GetKind() });
            var wiring = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path)
                ?? throw new ApiException(422, "HARNESS_WIRING_DOCUMENT_UNAVAILABLE", "The schematic API does not expose this file as a harness wiring diagram.", new { path });
            phase = "remove-managed";
            var managed = new HashSet<string>(connectors.Select(c => c.Id).Concat(wires.Select(w => w.Id)), StringComparer.OrdinalIgnoreCase);
            var removed = 0;
            foreach (var item in TopLevel(wiring).Where(item => managed.Contains(item.GetState_UniqueId() ?? "")).ToArray())
            {
                wiring.UnRegisterSchObjectFromContainer(item);
                removed++;
            }
            foreach (var connector in connectors)
            {
                phase = "create-connector:" + connector.Id;
                CreateConnector(server, wiring, connector);
            }
            foreach (var wire in wires)
            {
                phase = "create-wire:" + wire.Id;
                CreateWire(server, wiring, wire);
            }
            phase = "save";
            wiring.GraphicallyInvalidate();
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            phase = "close";
            ClosePath(client, path);
            phase = "readback";
            var after = ReadContent(client, path);
            var mismatches = Matches(after, connectors, wires);
            if (mismatches.Count > 0)
                throw new ApiException(422, "HARNESS_WIRING_READBACK_MISMATCH", "The saved wiring diagram does not read back as requested.", new { mismatches, readback = after });
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = actual,
                output_sha256 = Etch.ProviderData.FileSha256.Hex(path),
                removed_managed = removed,
                created = new { connectors = connectors.Length, pins = connectors.Sum(c => c.Pins.Length), wires = wires.Length },
                readback = after,
                authority = Authority
            };
        }
        catch (Exception error)
        {
            var reloaded = true;   // ROLLBACKSITES1: rollback_verified in the reply (LINKSBAK2 model)
            var rollbackVerified = true;
            try
            {
                // Clear the flag first: closing a modified document raises Altium's save prompt.
                IClientHelper.GetDocumentByPath(client, path)?.SetModified(false);
                ClosePath(client, path);
                File.Copy(backup, path, true);
                if (!Etch.ProviderData.FileSha256.Hex(path).Equals(actual, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
                reloaded &= priorDoc.ReloadRestored(client);   // DIRTYFIX1: SCH memory = restored file
                priorDoc.Settle(client);
                rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollback)
            {
                throw new ApiException(500, "ROLLBACK_FAILED", "Wiring apply failed and rollback could not be verified.", new { phase, error = error.Message, rollback = rollback.Message, backup });
            }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // ROLLBACKSITES1 (CLOSEAUDIT6D pattern)
            throw new ApiException(422, "HARNESS_WIRING_APPLY_ROLLED_BACK", "Wiring apply failed; the original WirDoc was restored.", new
            {
                backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = rollbackVerified,
                reloaded,
                phase,
                error = error.Message,
                code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details,
                error_type = error.GetType().FullName,
                hresult = error.HResult,
                backup
            });
        }
    }

    private const string Authority = "SCH.ISch_ServerInterfaceHelper.SchObjectFactory(eHarnessComponent/eHarnessPin/eHarnessWire) + ISch_Document.RegisterSchObjectInContainer + IServerDocument.DoSafeFileSave; connectivity read back from ISch_HarnessWire/ISch_HarnessPin after reopen and IDocument.DM_ScrapCompile (project DM_Compile when the scrap compile fills no wire end)";

    /// <summary>The open project file (other than a .PrjHar) that holds <paramref name="path"/>, or null when the
    /// WirDoc is in a .PrjHar, in Free Documents or in no open project (then Altium opens it as a free document).</summary>
    internal static string? UnsupportedWiringProject(string path)
    {
        if (DXP.GlobalVars.DXPWorkSpace is not { } dxpWorkspace)
            return null;
        var workspace = (IWorkspace)(object)dxpWorkspace;
        for (var projectIndex = 0; projectIndex < workspace.DM_ProjectCount(); projectIndex++)
        {
            var project = IWorkspaceHelper.DM_Projects(workspace, projectIndex);
            var projectPath = project?.DM_ProjectFullPath() ?? "";
            if (project is null || !Path.GetExtension(projectPath).StartsWith(".Prj", StringComparison.OrdinalIgnoreCase)
                || Path.GetExtension(projectPath).Equals(".PrjHar", StringComparison.OrdinalIgnoreCase))
                continue;
            for (var documentIndex = 0; documentIndex < project.DM_LogicalDocumentCount(); documentIndex++)
                if (IProjectHelper.DM_LogicalDocuments(project, documentIndex) is { } logical
                    && string.Equals(logical.DM_FullPath(), path, StringComparison.OrdinalIgnoreCase))
                    return projectPath;
        }
        return null;
    }

    /// <summary>Refuses (422, before any write) a wiring diagram whose project is not a .PrjHar: Altium's harness
    /// engine models a WirDoc only in a harness project or in Free Documents; elsewhere its wire ends stay unconnected.</summary>
    internal static void RequireSupportedWiringProject(string? projectPath, string path)
    {
        if (projectPath is null || Path.GetExtension(projectPath).Equals(".PrjHar", StringComparison.OrdinalIgnoreCase))
            return;
        throw new ApiException(422, "HARNESS_WIRING_PROJECT_UNSUPPORTED",
            "Altium connects harness wires only in a wiring diagram that belongs to a .PrjHar harness project or is a free document (Free Documents); "
            + $"{Path.GetFileName(projectPath)} is not a harness project.",
            new { path, project_path = projectPath, supported = new[] { ".PrjHar", "Free Documents" } });
    }

    private static (ConnectorSpec[] Connectors, WireSpec[] Wires) Parse(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("connectors", out var connectorArray) || connectorArray.ValueKind != JsonValueKind.Array || connectorArray.GetArrayLength() == 0)
            throw new ApiException(400, "FIELD_REQUIRED", "connectors");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var connectors = new List<ConnectorSpec>();
        foreach (var item in connectorArray.EnumerateArray())
        {
            JsonFields.Only(item, "harness wiring connector", "id", "designator", "at_internal", "side", "pitch_internal", "pins", "comment");
            var id = Id(item, ids);
            var designator = JsonFields.String(item, "designator") ?? throw new ApiException(400, "FIELD_REQUIRED", "connector designator");
            if (!item.TryGetProperty("at_internal", out var at) || at.ValueKind != JsonValueKind.Array || at.GetArrayLength() != 2 || !at[0].TryGetInt32(out var x) || !at[1].TryGetInt32(out var y))
                throw new ApiException(400, "INVALID_POINT", "connector at_internal must be [x, y] integers.", new { id });
            var side = JsonFields.String(item, "side") ?? "right";
            if (side is not ("left" or "right"))
                throw new ApiException(400, "HARNESS_WIRING_SIDE_INVALID", "side must be left or right (the side the pins leave the connector body).", new { id, side });
            var pitch = item.TryGetProperty("pitch_internal", out var pitchValue) ? pitchValue.GetInt32() : DefaultPitch;
            if (pitch < 100_000 || pitch > 10_000_000)
                throw new ApiException(400, "HARNESS_WIRING_PITCH_INVALID", "pitch_internal must be 10..1000 mil.", new { id, pitch });
            if (!item.TryGetProperty("pins", out var pinArray) || pinArray.ValueKind != JsonValueKind.Array || pinArray.GetArrayLength() == 0)
                throw new ApiException(400, "FIELD_REQUIRED", "connector pins", new { id });
            var pins = new List<PinSpec>();
            foreach (var pin in pinArray.EnumerateArray())
            {
                JsonFields.Only(pin, "harness wiring pin", "designator", "name");
                var pinDesignator = JsonFields.String(pin, "designator") ?? throw new ApiException(400, "FIELD_REQUIRED", "pin designator", new { id });
                if (!IdPattern.IsMatch(pinDesignator))
                    throw new ApiException(400, "HARNESS_WIRING_PIN_INVALID", "pin designators use letters, digits, '-' and '_'.", new { id, pin = pinDesignator });
                if (pins.Any(p => p.Designator.Equals(pinDesignator, StringComparison.OrdinalIgnoreCase)))
                    throw new ApiException(400, "HARNESS_WIRING_PIN_DUPLICATE", pinDesignator, new { id });
                pins.Add(new PinSpec(pinDesignator, JsonFields.String(pin, "name") ?? pinDesignator));
            }
            connectors.Add(new ConnectorSpec(id, designator, x, y, side, pitch, pins.ToArray(), JsonFields.String(item, "comment")));
        }
        var wires = new List<WireSpec>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (parameters.TryGetProperty("wires", out var wireArray) && wireArray.ValueKind == JsonValueKind.Array)
            foreach (var item in wireArray.EnumerateArray())
            {
                JsonFields.Only(item, "harness wiring wire", "id", "from", "to", "color_name", "designator");
                var id = Id(item, ids);
                var from = Endpoint(item, "from", connectors);
                var to = Endpoint(item, "to", connectors);
                foreach (var end in new[] { from, to })
                    if (!used.Add(end.Connector + "." + end.Pin))
                        throw new ApiException(400, "HARNESS_WIRING_PIN_REUSED", "Each pin takes one wire (use a splice for branches).", new { wire = id, pin = end.Connector + "." + end.Pin });
                if (from.Connector.Equals(to.Connector, StringComparison.OrdinalIgnoreCase))
                    throw new ApiException(400, "HARNESS_WIRING_SAME_CONNECTOR", "A wire joins two different connectors.", new { wire = id });
                wires.Add(new WireSpec(id, from.Connector, from.Pin, to.Connector, to.Pin, JsonFields.String(item, "color_name"), JsonFields.String(item, "designator")));
            }
        return (connectors.ToArray(), wires.ToArray());
    }

    private static string Id(JsonElement item, HashSet<string> ids)
    {
        var id = JsonFields.String(item, "id") ?? throw new ApiException(400, "FIELD_REQUIRED", "id");
        if (!IdPattern.IsMatch(id))
            throw new ApiException(400, "HARNESS_WIRING_ID_INVALID", "ids use 1-32 letters, digits, '-' and '_'.", new { id });
        if (!ids.Add(id))
            throw new ApiException(400, "HARNESS_WIRING_ID_DUPLICATE", id);
        return id;
    }

    private static (string Connector, string Pin) Endpoint(JsonElement item, string name, List<ConnectorSpec> connectors)
    {
        var text = JsonFields.String(item, name) ?? throw new ApiException(400, "FIELD_REQUIRED", name);
        var dot = text.IndexOf('.');
        if (dot <= 0 || dot == text.Length - 1)
            throw new ApiException(400, "HARNESS_WIRING_ENDPOINT_INVALID", $"{name} must be <connector id>.<pin designator>.", new { value = text });
        var connector = connectors.FirstOrDefault(c => c.Id.Equals(text[..dot], StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiException(400, "HARNESS_WIRING_ENDPOINT_UNKNOWN", $"Unknown connector in {name}.", new { value = text });
        var pin = connector.Pins.FirstOrDefault(p => p.Designator.Equals(text[(dot + 1)..], StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiException(400, "HARNESS_WIRING_ENDPOINT_UNKNOWN", $"Unknown pin in {name}.", new { value = text });
        return (connector.Id, pin.Designator);
    }

    /// <summary>Electrical end of pin <paramref name="index"/>: the body edge sits at the connector origin column and the
    /// pins run downwards at the pitch; a right-side pin points right (orientation 0), a left-side pin left (2).</summary>
    internal static (int BaseX, int BaseY, int EndX, int EndY, int Orientation) PinGeometry(int x, int y, string side, int pitch, int index)
    {
        var baseY = y - (index + 1) * pitch;
        return side == "right" ? (x, baseY, x + DefaultPinLength, baseY, 0) : (x, baseY, x - DefaultPinLength, baseY, 2);
    }

    /// <summary>Orthogonal route: horizontal out of the first pin, vertical at the midpoint column, horizontal into the second.</summary>
    internal static (int X, int Y)[] Route((int X, int Y) from, (int X, int Y) to)
    {
        if (from.Y == to.Y)
            return [from, to];
        var mid = (from.X + to.X) / 2;
        mid -= mid % 100_000;   // keep the bend on a 10 mil grid
        return [from, (mid, from.Y), (mid, to.Y), to];
    }

    private static void CreateConnector(SCH.ISch_ServerInterface server, SCH.ISch_Document wiring, ConnectorSpec spec)
    {
        var component = (SCH.ISch_HarnessComponent)Created(Factory(server, AltiumEnum.Value<SCH.TObjectId>("eHarnessComponent")), "eHarnessComponent", "HARNESS_COMPONENT_CREATE_FAILED", spec.Id);
        component.SetState_UniqueId(spec.Id);
        component.SetState_LibReference(spec.Designator);
        component.SetState_Location(new DXP.Point { X = spec.X, Y = spec.Y });
        // Body: a rectangle the height of the pin column, on the side away from the pins.
        var body = (SCH.ISch_Rectangle)Created(Factory(server, AltiumEnum.Value<SCH.TObjectId>("eRectangle")), "eRectangle", "HARNESS_COMPONENT_BODY_CREATE_FAILED", spec.Id);
        var width = 6 * DefaultPitch;
        var bottom = spec.Y - (spec.Pins.Length + 1) * spec.Pitch;
        var left = spec.Side == "right" ? spec.X - width : spec.X;
        body.SetState_Location(new DXP.Point { X = left, Y = bottom });
        body.SetState_Corner(new DXP.Point { X = left + width, Y = spec.Y });
        body.SetState_OwnerPartId(1);
        component.AddSchObject(body);
        for (var index = 0; index < spec.Pins.Length; index++)
        {
            var pinSpec = spec.Pins[index];
            var geometry = PinGeometry(spec.X, spec.Y, spec.Side, spec.Pitch, index);
            var pin = (SCH.ISch_Pin)Created(Factory(server, AltiumEnum.Value<SCH.TObjectId>("eHarnessPin")), "eHarnessPin", "HARNESS_PIN_CREATE_FAILED", spec.Id + "." + pinSpec.Designator);
            pin.SetState_UniqueId(PinId(spec.Id, pinSpec.Designator));
            pin.SetState_Designator(pinSpec.Designator);
            pin.SetState_Name(pinSpec.Name);
            pin.SetState_Orientation(geometry.Orientation);
            pin.SetState_PinLength(DefaultPinLength);
            pin.SetState_Electrical(4);   // passive
            pin.SetState_ShowName(true);
            pin.SetState_ShowDesignator(true);
            pin.SetState_Location(new DXP.Point { X = geometry.BaseX, Y = geometry.BaseY });
            pin.SetState_OwnerPartId(1);
            component.AddSchObject(pin);
        }
        wiring.RegisterSchObjectInContainer(component);
        // Designator above the body, comment (the harness name) above the designator, both shown as on a drawn sheet.
        var textAt = ConnectorDesignatorAt(spec.X, spec.Y, spec.Side, spec.Pitch);
        if (SCH.ISch_ComponentHelper.GetState_SchDesignator(component) is { } designatorText)
        {
            designatorText.SetState_Text(spec.Designator);
            ((SCH.ISch_ComplexText)designatorText).SetState_IsHidden(false);
            designatorText.SetState_Location(new DXP.Point { X = textAt.X, Y = textAt.Y });
        }
        if (spec.Comment is { } comment && SCH.ISch_ComponentHelper.GetState_SchComment(component) is { } commentText)
        {
            commentText.SetState_Text(comment);
            ((SCH.ISch_ComplexText)commentText).SetState_IsHidden(false);
            commentText.SetState_Location(new DXP.Point { X = textAt.X, Y = textAt.Y + 1_000_000 });
        }
        component.GraphicallyInvalidate();
    }

    private static void CreateWire(SCH.ISch_ServerInterface server, SCH.ISch_Document wiring, WireSpec spec)
    {
        var wire = (SCH.ISch_HarnessWire)Created(Factory(server, AltiumEnum.Value<SCH.TObjectId>("eHarnessWire")), "eHarnessWire", "HARNESS_WIRE_CREATE_FAILED", spec.Id);
        var from = PinEnd(wiring, spec.FromConnector, spec.FromPin);
        var to = PinEnd(wiring, spec.ToConnector, spec.ToPin);
        var route = Route(from, to);
        wire.SetState_UniqueId(spec.Id);
        wire.SetState_VerticesCount(route.Length);
        for (var index = 0; index < route.Length; index++)
            wire.SetState_Vertex(index + 1, new DXP.Point { X = route[index].X, Y = route[index].Y });
        if (spec.ColorName is { } color)
            wire.SetState_PrimaryColorName(color);
        wiring.RegisterSchObjectInContainer(wire);
        if (spec.Designator is { } designator && SCH.ISch_HarnessWireHelper.GetState_SchDesignator(wire) is { } label)
        {
            // Label the wire over the middle of its first run (a new wire's label otherwise sits at the sheet origin).
            label.SetState_Text(designator);
            var labelAt = WireLabelAt(route);
            label.SetState_Location(new DXP.Point { X = labelAt.X, Y = labelAt.Y });
        }
        wire.GraphicallyInvalidate();
    }

    private static (int X, int Y) PinEnd(SCH.ISch_Document wiring, string connectorId, string pinDesignator)
    {
        var id = PinId(connectorId, pinDesignator);
        // Match by unique id and Altium's object id before casting: a type test across kinds raises inside Altium.
        foreach (var top in TopLevel(wiring))
            if (ObjectName(top) == "eHarnessComponent" && (top.GetState_UniqueId() ?? "").Equals(connectorId, StringComparison.OrdinalIgnoreCase))
                foreach (var child in Children(top))
                    if (ObjectName(child) == "eHarnessPin" && (child.GetState_UniqueId() ?? "").Equals(id, StringComparison.OrdinalIgnoreCase))
                        return End((SCH.ISch_Pin)child);
        throw new ApiException(422, "HARNESS_WIRING_PIN_MISSING", id);
    }

    private static string ObjectName(SCH.ISch_BasicContainer item) => AltiumEnum.NameOf((SCH.TObjectId)item.Internal_GetState_ObjectId()) ?? "";

    private static (int X, int Y) End(SCH.ISch_Pin pin)
    {
        var location = SCH.ISch_GraphicalObjectHelper.GetState_Location(pin);
        var length = pin.GetState_PinLength();
        return pin.Internal_GetState_Orientation() switch
        {
            0 => (location.X + length, location.Y),
            1 => (location.X, location.Y + length),
            2 => (location.X - length, location.Y),
            _ => (location.X, location.Y - length)
        };
    }

    /// <summary>The factory result, checked by Altium's object id (not by a type test, which can raise inside Altium).</summary>
    private static SCH.ISch_BasicContainer Created(SCH.ISch_BasicContainer? created, string expected, string code, string subject)
    {
        if (created is null)
            throw new ApiException(422, code, subject, new { object_id = expected, created = false });
        var actual = ObjectName(created);
        if (actual != expected)
            throw new ApiException(422, code, subject, new { object_id = expected, actual });
        return created;
    }

    private static SCH.ISch_BasicContainer? Factory(SCH.ISch_ServerInterface server, SCH.TObjectId objectId) =>
        SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, objectId, AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default"));

    internal static List<SCH.ISch_BasicContainer> TopLevel(SCH.ISch_BasicContainer container) => Children(container);

    private static List<SCH.ISch_BasicContainer> Children(SCH.ISch_BasicContainer container)
    {
        var list = new List<SCH.ISch_BasicContainer>();
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(container) ?? throw new ApiException(422, "HARNESS_ITERATOR_UNAVAILABLE", container.GetState_UniqueId() ?? "");
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                list.Add(item);
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(container, ref owned); }
        return list;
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
            throw new ApiException(422, "HARNESS_DOCUMENT_CLOSE_FAILED", path);
    }

    /// <summary>Content readback of a harness document (close-fresh open): connectors with pins, wires with their
    /// connected pins, splices, cables, bundles and layout connection points. Every field is what the typed SDK reports.</summary>
    internal static HarnessContent ReadContent(IClient client, string path)
    {
        var kind = path.EndsWith(".WirDoc", StringComparison.OrdinalIgnoreCase) ? "HarnessWiringDiagram" : "HarnessLayoutDrawing";
        _ = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, kind, path)
            ?? throw new ApiException(422, "HARNESS_DOCUMENT_OPEN_FAILED", path, new { kind });
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var document = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path);
        if (document is null)
            return new HarnessContent(false, null, null, [], [], [], []);
        // Wire ends and the wires on each pin are compile output: Altium clears them when the file is reopened.
        var compile = CompileConnectivity(client, path, document);
        return ReadContent(document, kind) with { Compile = compile };
    }

    /// <summary>Fills the compile-derived connectivity (wire ends, pin wires) of a reopened harness document: the
    /// document's scrap compile first, the owning project's compile when the scrap compile leaves every wire end empty.
    /// Read-only: the file bytes must not change and the modified flag is restored.</summary>
    private static HarnessCompile CompileConnectivity(IClient client, string path, SCH.ISch_Document document)
    {
        var wires = TopLevel(document).Where(item => AltiumEnum.NameOf((SCH.TObjectId)item.Internal_GetState_ObjectId()) == "eHarnessWire").Select(item => (SCH.ISch_HarnessWire)item).ToArray();
        int Connected() => wires.Count(wire => wire.GetState_IsEndVertex1ConnectedToAnyObject() || wire.GetState_IsEndVertex2ConnectedToAnyObject());
        var workspace = DXP.GlobalVars.DXPWorkSpace;
        var logical = workspace is null ? null : IWorkspaceHelper.DM_GetDocumentFromPath((IWorkspace)(object)workspace, path);
        if (wires.Length == 0 || logical is null)
            return new HarnessCompile(logical is null ? "no-logical-document" : "no-wires", wires.Length, null, Connected(), null, null);
        var open = IClientHelper.GetDocumentByPath(client, path);
        var modified = open?.GetModified() ?? false;
        var sha = Etch.ProviderData.FileSha256.Hex(path);
        try
        {
            var scrap = logical.DM_ScrapCompile(true);
            var afterScrap = Connected();
            bool? project = null;
            int? afterProject = null;
            if (afterScrap == 0)
            {
                var owner = IDocumentHelper.DM_Project(logical);
                project = owner?.DM_Compile();
                afterProject = Connected();
            }
            return new HarnessCompile(afterScrap > 0 ? "scrap-compile" : afterProject > 0 ? "project-compile" : "not-filled", wires.Length, scrap, afterScrap, project, afterProject);
        }
        finally
        {
            open?.SetModified(modified);
            var now = Etch.ProviderData.FileSha256.Hex(path);
            if (!now.Equals(sha, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(500, "HARNESS_READBACK_MUTATED_FILE", "Compiling the harness document for readback changed the file.", new { path, before = sha, after = now });
        }
    }

    internal static HarnessContent ReadContent(SCH.ISch_Document document, string? nativeKind = null)
    {
        var connectors = new List<HarnessConnectorContent>();
        var wires = new List<HarnessWireContent>();
        var others = new List<HarnessObjectContent>();
        var errors = new List<string>();
        // Dispatch on Altium's own object id, then cast: a type test on an object of another kind can raise inside Altium.
        foreach (var item in TopLevel(document))
        {
            var stage = "object-id";
            var objectName = "object";
            try
            {
                objectName = AltiumEnum.NameOf((SCH.TObjectId)item.Internal_GetState_ObjectId()) ?? "object-" + item.Internal_GetState_ObjectId();
                stage = "unique-id";
                var uniqueId = item.GetState_UniqueId() ?? "";
                if (objectName == "eHarnessWire")
                {
                    stage = "wire";
                    var wire = (SCH.ISch_HarnessWire)item;
                    var vertices = new List<int[]>();
                    for (var index = 1; index <= wire.GetState_VerticesCount(); index++)
                    {
                        var vertex = SCH.ISch_PolygonHelper.GetState_Vertex(wire, index);
                        vertices.Add([vertex.X, vertex.Y]);
                    }
                    stage = "wire-connectivity";
                    wires.Add(new HarnessWireContent(
                        uniqueId, objectName,
                        Safe(() => SCH.ISch_HarnessWireHelper.GetState_SchDesignator(wire)?.GetState_Text()),
                        TextAt(Safe(() => SCH.ISch_HarnessWireHelper.GetState_SchDesignator(wire))),
                        Safe(() => wire.GetState_PrimaryColorName()),
                        vertices.ToArray(),
                        wire.GetState_IsEndVertex1ConnectedToAnyObject() ? wire.GetState_EndVertex1ConnectedObjectUniqueId() : null,
                        wire.GetState_IsEndVertex2ConnectedToAnyObject() ? wire.GetState_EndVertex2ConnectedObjectUniqueId() : null,
                        Range(wire.GetState_ConnectedCablesUniqueIdsCount(), wire.GetState_ConnectedCableUniqueId),
                        Range(wire.GetState_ConnectedInlineSplicesUniqueIdsCount(), wire.GetState_ConnectedInlineSpliceUniqueId),
                        Safe(() => wire.GetState_WiringDiagramOriginUniqueId())));
                }
                else if (objectName is "eHarnessComponent" or "eSchComponent" or "eHarnessGenericComponent")
                {
                    stage = "component";
                    var component = (SCH.ISch_Component)item;
                    var pins = new List<HarnessPinContent>();
                    foreach (var child in Children(component))
                    {
                        var childName = AltiumEnum.NameOf((SCH.TObjectId)child.Internal_GetState_ObjectId());
                        if (childName is not ("eHarnessPin" or "ePin"))
                            continue;
                        stage = "pin";
                        var pin = (SCH.ISch_Pin)child;
                        var end = End(pin);
                        string[]? connected = null;
                        if (childName == "eHarnessPin")
                        {
                            stage = "pin-connectivity";
                            var harnessPin = (SCH.ISch_HarnessPin)child;
                            connected = Range(harnessPin.GetState_ConnectedWiresUniqueIdsCount(), harnessPin.GetState_ConnectedWireUniqueId);
                        }
                        pins.Add(new HarnessPinContent(pin.GetState_UniqueId() ?? "", pin.GetState_Designator(), Safe(() => pin.GetState_Name()), [end.X, end.Y], connected));
                    }
                    stage = "component-fields";
                    var location = SCH.ISch_GraphicalObjectHelper.GetState_Location(component);
                    connectors.Add(new HarnessConnectorContent(
                        uniqueId, objectName, objectName == "eHarnessComponent",
                        Safe(() => SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text()),
                        TextAt(Safe(() => SCH.ISch_ComponentHelper.GetState_SchDesignator(component))),
                        Safe(() => component.GetState_LibReference()), [location.X, location.Y], pins.ToArray(),
                        Safe(() => component.GetState_WiringDiagramOriginUniqueId())));
                }
                // The iterator is flat: pins already appear under their connector.
                else if (objectName.StartsWith("eHarness", StringComparison.Ordinal) && objectName != "eHarnessPin")
                {
                    stage = "harness-object";
                    string[]? connected = objectName switch
                    {
                        "eHarnessSplice" => Range(((SCH.ISch_HarnessSplice)item).GetState_ConnectedWiresUniqueIdsCount(), ((SCH.ISch_HarnessSplice)item).GetState_ConnectedWireUniqueId),
                        "eHarnessCable" => Range(((SCH.ISch_HarnessCable)item).GetState_ConnectedWiresUniqueIdsCount(), ((SCH.ISch_HarnessCable)item).GetState_ConnectedWireUniqueId),
                        "eHarnessBundle" => BundleEnds((SCH.ISch_HarnessBundle)item),
                        _ => null
                    };
                    long? length = objectName == "eHarnessBundle" ? ((SCH.ISch_HarnessBundle)item).GetState_Length() : null;
                    others.Add(new HarnessObjectContent(uniqueId, objectName, connected, length, Safe(() => item.GetState_WiringDiagramOriginUniqueId())));
                }
            }
            catch (Exception error) { errors.Add($"{objectName} ({stage}): {error.GetType().Name}: {error.Message}"); }
        }
        string? lengthUnit = null;
        if (nativeKind is "HarnessWiringDiagram" or "HarnessLayoutDrawing")
            lengthUnit = Safe(() => SCH.ISch_HarnessDocumentHelper.GetState_LengthUnit((SCH.ISch_HarnessDocument)document).ToString());
        string? harnessKind = nativeKind switch
        {
            "HarnessWiringDiagram" => "wiring-diagram",
            "HarnessLayoutDrawing" => "layout-drawing",
            _ => null
        };
        return new HarnessContent(true, harnessKind, lengthUnit, connectors.ToArray(), wires.ToArray(), others.ToArray(), errors.ToArray());
    }

    private static string[] BundleEnds(SCH.ISch_HarnessBundle bundle) =>
        new[]
        {
            bundle.GetState_IsEndVertex1ConnectedToAnyConnectionPoint() ? bundle.GetState_EndVertex1ConnectedConnectionPointUniqueId() : null,
            bundle.GetState_IsEndVertex2ConnectedToAnyConnectionPoint() ? bundle.GetState_EndVertex2ConnectedConnectionPointUniqueId() : null
        }.OfType<string>().ToArray();

    private static int[]? TextAt(SCH.ISch_GraphicalObject? text)
    {
        if (text is null)
            return null;
        var at = SCH.ISch_GraphicalObjectHelper.GetState_Location(text);
        return [at.X, at.Y];
    }

    /// <summary>Where the action puts a connector's designator and a wire's label (also the idempotence check).</summary>
    internal static (int X, int Y) ConnectorDesignatorAt(int x, int y, string side, int pitch) => (side == "right" ? x - 6 * DefaultPitch : x, y + pitch / 2);
    internal static (int X, int Y) WireLabelAt((int X, int Y)[] route) => ((route[0].X + route[1].X) / 2, route[0].Y + 200_000);

    private static string[] Range(int count, Func<int, string> get) => Enumerable.Range(0, Math.Max(0, count)).Select(get).ToArray();

    private static T? Safe<T>(Func<T> read)
    {
        try { return read(); }
        catch { return default; }
    }

    private static List<object> Matches(HarnessContent content, ConnectorSpec[] connectors, WireSpec[] wires)
    {
        var mismatches = new List<object>();
        foreach (var spec in connectors)
        {
            var actual = content.Connectors.FirstOrDefault(c => c.UniqueId.Equals(spec.Id, StringComparison.OrdinalIgnoreCase));
            if (actual is null) { mismatches.Add(new { connector = spec.Id, problem = "missing" }); continue; }
            if (!actual.HarnessComponent) mismatches.Add(new { connector = spec.Id, problem = "not a harness component", actual.ObjectKind });
            if (actual.Designator != spec.Designator) mismatches.Add(new { connector = spec.Id, problem = "designator", expected = spec.Designator, actual = actual.Designator });
            var designatorAt = ConnectorDesignatorAt(spec.X, spec.Y, spec.Side, spec.Pitch);
            if (actual.DesignatorAt is not { } at || at[0] != designatorAt.X || at[1] != designatorAt.Y)
                mismatches.Add(new { connector = spec.Id, problem = "designator location", expected = new[] { designatorAt.X, designatorAt.Y }, actual = actual.DesignatorAt });
            for (var index = 0; index < spec.Pins.Length; index++)
            {
                var pinId = PinId(spec.Id, spec.Pins[index].Designator);
                var pin = actual.Pins.FirstOrDefault(p => p.UniqueId.Equals(pinId, StringComparison.OrdinalIgnoreCase));
                var geometry = PinGeometry(spec.X, spec.Y, spec.Side, spec.Pitch, index);
                if (pin is null) mismatches.Add(new { pin = pinId, problem = "missing" });
                else if (pin.Designator != spec.Pins[index].Designator || pin.Name != spec.Pins[index].Name || pin.End[0] != geometry.EndX || pin.End[1] != geometry.EndY)
                    mismatches.Add(new { pin = pinId, problem = "pin", expected = new { spec.Pins[index].Designator, spec.Pins[index].Name, end = new[] { geometry.EndX, geometry.EndY } }, actual = pin });
            }
            if (actual.Pins.Length != spec.Pins.Length) mismatches.Add(new { connector = spec.Id, problem = "pin count", expected = spec.Pins.Length, actual = actual.Pins.Length });
        }
        foreach (var spec in wires)
        {
            var actual = content.Wires.FirstOrDefault(w => w.UniqueId.Equals(spec.Id, StringComparison.OrdinalIgnoreCase));
            if (actual is null) { mismatches.Add(new { wire = spec.Id, problem = "missing" }); continue; }
            var expectedEnds = new[] { PinId(spec.FromConnector, spec.FromPin), PinId(spec.ToConnector, spec.ToPin) };
            var actualEnds = new[] { actual.End1Connected, actual.End2Connected };
            if (!expectedEnds.OrderBy(e => e, StringComparer.OrdinalIgnoreCase).SequenceEqual(actualEnds.Select(e => e ?? "").OrderBy(e => e, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
                mismatches.Add(new { wire = spec.Id, problem = "connectivity", expected = expectedEnds, actual = actualEnds });
            if (spec.ColorName is { } color && !string.Equals(actual.ColorName, color, StringComparison.OrdinalIgnoreCase))
                mismatches.Add(new { wire = spec.Id, problem = "color", expected = color, actual = actual.ColorName });
            if (spec.Designator is { } designator && actual.Designator != designator)
                mismatches.Add(new { wire = spec.Id, problem = "designator", expected = designator, actual = actual.Designator });
            if (spec.Designator is not null && actual.Vertices.Length >= 2)
            {
                var labelAt = WireLabelAt(actual.Vertices.Select(v => (v[0], v[1])).ToArray());
                if (actual.DesignatorAt is not { } at || at[0] != labelAt.X || at[1] != labelAt.Y)
                    mismatches.Add(new { wire = spec.Id, problem = "label location", expected = new[] { labelAt.X, labelAt.Y }, actual = actual.DesignatorAt });
            }
        }
        return mismatches;
    }
}

internal sealed record HarnessPinContent([property: JsonPropertyName("unique_id")] string UniqueId, [property: JsonPropertyName("designator")] string Designator, [property: JsonPropertyName("name")] string? Name, [property: JsonPropertyName("end")] int[] End, [property: JsonPropertyName("connected_wires")] string[]? ConnectedWires);
internal sealed record HarnessConnectorContent([property: JsonPropertyName("unique_id")] string UniqueId, [property: JsonPropertyName("object_kind")] string ObjectKind, [property: JsonPropertyName("harness_component")] bool HarnessComponent, [property: JsonPropertyName("designator")] string? Designator, [property: JsonPropertyName("designator_at")] int[]? DesignatorAt, [property: JsonPropertyName("lib_reference")] string? LibReference, [property: JsonPropertyName("location")] int[] Location, [property: JsonPropertyName("pins")] HarnessPinContent[] Pins, [property: JsonPropertyName("wiring_origin")] string? WiringOrigin);
internal sealed record HarnessWireContent([property: JsonPropertyName("unique_id")] string UniqueId, [property: JsonPropertyName("object_kind")] string ObjectKind, [property: JsonPropertyName("designator")] string? Designator, [property: JsonPropertyName("designator_at")] int[]? DesignatorAt, [property: JsonPropertyName("color_name")] string? ColorName, [property: JsonPropertyName("vertices")] int[][] Vertices, [property: JsonPropertyName("end1_connected")] string? End1Connected, [property: JsonPropertyName("end2_connected")] string? End2Connected, [property: JsonPropertyName("cables")] string[] Cables, [property: JsonPropertyName("inline_splices")] string[] InlineSplices, [property: JsonPropertyName("wiring_origin")] string? WiringOrigin);
internal sealed record HarnessObjectContent([property: JsonPropertyName("unique_id")] string UniqueId, [property: JsonPropertyName("object_kind")] string ObjectKind, [property: JsonPropertyName("connected")] string[]? Connected, [property: JsonPropertyName("length")] long? Length, [property: JsonPropertyName("wiring_origin")] string? WiringOrigin);
internal sealed record HarnessContent([property: JsonPropertyName("schematic_api")] bool SchematicApi, [property: JsonPropertyName("harness_kind")] string? HarnessKind, [property: JsonPropertyName("length_unit")] string? LengthUnit, [property: JsonPropertyName("connectors")] HarnessConnectorContent[] Connectors, [property: JsonPropertyName("wires")] HarnessWireContent[] Wires, [property: JsonPropertyName("others")] HarnessObjectContent[] Others, [property: JsonPropertyName("read_errors")] string[] ReadErrors)
{
    [JsonPropertyName("connectivity_compile")] public HarnessCompile? Compile { get; init; }
}

internal sealed record HarnessCompile([property: JsonPropertyName("filled_by")] string FilledBy, [property: JsonPropertyName("wires")] int Wires, [property: JsonPropertyName("scrap_compile")] bool? ScrapCompile, [property: JsonPropertyName("connected_after_scrap")] int ConnectedAfterScrap, [property: JsonPropertyName("project_compile")] bool? ProjectCompile, [property: JsonPropertyName("connected_after_project")] int? ConnectedAfterProject);
