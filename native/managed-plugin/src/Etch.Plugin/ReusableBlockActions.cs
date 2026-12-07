using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;

namespace Etch.Plugin;

internal static class ReusableBlockActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.block.inspect params", "path", "artifact_path");
        var path = RequirePath(parameters, "path", ".SchDoc");
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "schematic.block.inspect", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            var symbols = RootObjects(schematic).Where(value => AltiumEnum.NameOf((SCH.TObjectId)value.Internal_GetState_ObjectId()) is "eSheetSymbol" or "eReuseSheetSymbol")
                .Select(value => SheetSymbolDetail((SCH.ISch_SheetSymbol)value)).OrderBy(value => value.stable_id, StringComparer.Ordinal).ToArray();
            var result = new
            {
                path,
                sha256 = HashFile(path),
                symbol_count = symbols.Length,
                symbols,
                authority = "AD26 ISch_SheetSymbol/ISch_SheetEntry/ISch_Parameter typed child-container inspection"
            };
            return InspectionArtifacts.Complete(parameters, guard.Seal(result));
        }
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.block.apply params", "path", "expected_sha256", "instances", "allow_update", "delete_stable_ids", "allow_delete");
        var path = RequirePath(parameters, "path", ".SchDoc");
        var expected = RequiredString(parameters, "expected_sha256");
        if (parameters.TryGetProperty("instances", out var instancesValue) && instancesValue.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "INSTANCES_REQUIRED", "instances must be an array.");
        if (parameters.TryGetProperty("delete_stable_ids", out var deletedValue) && deletedValue.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "BLOCK_DELETE_IDS_REQUIRED", "delete_stable_ids must be an array.");
        var specs = instancesValue.ValueKind == JsonValueKind.Array ? instancesValue.EnumerateArray().Select(ParseInstance).ToArray() : [];
        var deleted = deletedValue.ValueKind == JsonValueKind.Array ? deletedValue.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()! : throw new ApiException(400, "BLOCK_DELETE_ID_REQUIRED", "delete_stable_ids entries must be non-empty strings.")).ToArray() : [];
        if (specs.Length == 0 && deleted.Length == 0)
            throw new ApiException(400, "INSTANCES_REQUIRED", "schematic.block.apply requires an instance or delete_stable_ids.");
        if (deleted.Length > 0 && !JsonFields.Bool(parameters, "allow_delete", false))
            throw new ApiException(409, "BLOCK_DELETE_NOT_CONFIRMED", "Sheet-symbol deletion requires allow_delete=true.");
        var allowUpdate = JsonFields.Bool(parameters, "allow_update", false);
        var inputHash = HashFile(path);
        if (!inputHash.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "NATIVE_STATE_STALE", "SchDoc changed after inspection.", new
            {
                expected,
                actual = inputHash
            });
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified SchDoc.", new
            {
                path
            });
        if (specs.Select(value => value.StableId).Concat(deleted).Distinct(StringComparer.OrdinalIgnoreCase).Count() != specs.Length + deleted.Length)
            throw new ApiException(400, "DUPLICATE_INSTANCE_ID", "Instance and deletion stable IDs must be unique.");
        var backup = Backup(path);
        try
        {
            var document = preexisting ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            var roots = RootObjects(schematic);
            var applied = new List<object>();
            foreach (var stableId in deleted)
            {
                var existing = roots.FirstOrDefault(value => (value.GetState_UniqueId() ?? "").Equals(stableId, StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(404, "BLOCK_DELETE_TARGET_MISSING", stableId);
                if (AltiumEnum.NameOf((SCH.TObjectId)existing.Internal_GetState_ObjectId()) is not "eSheetSymbol" and not "eReuseSheetSymbol")
                    throw new ApiException(409, "BLOCK_DELETE_KIND_MISMATCH", stableId);
                schematic.UnRegisterSchObjectFromContainer(existing);
                applied.Add(new
                {
                    stable_id = stableId,
                    mode = "delete"
                });
            }
            foreach (var spec in specs)
            {
                var existing = roots.FirstOrDefault(value => (value.GetState_UniqueId() ?? "").Equals(spec.StableId, StringComparison.OrdinalIgnoreCase));
                if (existing is not null && !allowUpdate)
                    throw new ApiException(409, "BLOCK_INSTANCE_EXISTS", spec.StableId);
                if (existing is not null)
                {
                    if (AltiumEnum.NameOf((SCH.TObjectId)existing.Internal_GetState_ObjectId()) is not "eSheetSymbol" and not "eReuseSheetSymbol")
                        throw new ApiException(409, "BLOCK_INSTANCE_KIND_MISMATCH", spec.StableId);
                    schematic.UnRegisterSchObjectFromContainer(existing);
                }
                var symbol = CreateSheetSymbol(server, spec);
                schematic.RegisterSchObjectInContainer(symbol);
                applied.Add(new
                {
                    stable_id = spec.StableId,
                    mode = spec.Mode,
                    entry_count = spec.Entries.Length,
                    parameter_count = spec.Parameters.Count
                });
            }
            document.SetModified(true);
            document.DoSafeFileSave("");
            ClosePath(client, path);
            var reopened = IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(500, "SCHDOC_REOPEN_FAILED", path);
            var reopenedSchematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(500, "SCHDOC_READBACK_FAILED", path);
            var readback = RootObjects(reopenedSchematic).Where(value => specs.Any(spec => (value.GetState_UniqueId() ?? "").Equals(spec.StableId, StringComparison.OrdinalIgnoreCase)))
                .Select(value => SheetSymbolDetail((SCH.ISch_SheetSymbol)value)).OrderBy(value => value.stable_id, StringComparer.Ordinal).ToArray();
            foreach (var spec in specs)
            {
                var actual = readback.FirstOrDefault(value => value.stable_id.Equals(spec.StableId, StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(422, "BLOCK_READBACK_MISSING", spec.StableId);
                EnsureReadback(spec, actual);
            }
            foreach (var stableId in deleted)
                if (RootObjects(reopenedSchematic).Any(value => (value.GetState_UniqueId() ?? "").Equals(stableId, StringComparison.OrdinalIgnoreCase)))
                    throw new ApiException(422, "BLOCK_DELETE_READBACK_PRESENT", stableId);
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = inputHash,
                output_sha256 = HashFile(path),
                applied,
                readback,
                authority = "AD26 typed reusable/sheet-symbol factory, child containers, safe-save, close/reopen and exact readback"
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
            }
            catch (Exception rollbackError) { throw new ApiException(500, "ROLLBACK_FAILED", "Reusable-block apply failed and rollback could not be verified.", new { backup, apply_error = applyError.Message, rollback_error = rollbackError.Message }); }
            throw new ApiException(422, "SCHEMATIC_BLOCK_APPLY_ROLLED_BACK", "Reusable-block apply failed; the original SchDoc was restored.", new
            {
                backup,
                error = applyError.Message,
                code = (applyError as ApiException)?.Code,
                details = (applyError as ApiException)?.Details
            });
        }
    }

    private static SCH.ISch_SheetSymbol CreateSheetSymbol(SCH.ISch_ServerInterface server, InstanceSpec spec)
    {
        var objectId = spec.Mode == "reusable-sheet" ? AltiumEnum.Value<SCH.TObjectId>("eReuseSheetSymbol") : AltiumEnum.Value<SCH.TObjectId>("eSheetSymbol");
        var symbol = SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, objectId, AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) as SCH.ISch_SheetSymbol
            ?? throw new ApiException(422, "SHEET_SYMBOL_CREATE_FAILED", spec.StableId);
        symbol.SetState_UniqueId(spec.StableId);
        ((SCH.ISch_GraphicalObject)symbol).SetState_Location(new DXP.Point { X = NativeUnits.NanometersToCoord(spec.AtNm[0]), Y = NativeUnits.NanometersToCoord(spec.AtNm[1]) });
        var group = (SCH.ISch_RectangularGroup)symbol;
        group.SetState_XSize(NativeUnits.NanometersToCoord(spec.SizeNm[0]));
        group.SetState_YSize(NativeUnits.NanometersToCoord(spec.SizeNm[1]));
        // Fill, colours and border width stay at Altium's factory defaults
        // (eCreate_Default): a solid filled body, as interactive placement draws it.
        symbol.SetState_ShowHiddenFields(true);
        var sheetName = SCH.ISch_SheetSymbolHelper.GetState_SchSheetName(symbol) ?? throw new ApiException(422, "SHEET_NAME_CREATE_FAILED", spec.StableId);
        sheetName.SetState_UniqueId(spec.StableId + ":name");
        sheetName.SetState_Text(spec.Name);
        sheetName.SetState_OverrideDisplayString(spec.Name);
        var fileName = SCH.ISch_SheetSymbolHelper.GetState_SchSheetFileName(symbol) ?? throw new ApiException(422, "SHEET_FILE_NAME_CREATE_FAILED", spec.StableId);
        fileName.SetState_UniqueId(spec.StableId + ":file");
        fileName.SetState_Text(spec.FileName);
        fileName.SetState_OverrideDisplayString(spec.FileName);
        // The factory leaves both labels at the sheet origin. Place them the
        // way Altium's interactive placement does: name just above the top-left
        // corner, file name just below the bottom-left corner.
        var (nameAt, fileAt) = SheetSymbolLabelLocations(spec.AtNm[0], spec.AtNm[1], spec.SizeNm[1]);
        ((SCH.ISch_GraphicalObject)sheetName).SetState_Location(new DXP.Point { X = NativeUnits.NanometersToCoord(nameAt.X), Y = NativeUnits.NanometersToCoord(nameAt.Y) });
        ((SCH.ISch_GraphicalObject)fileName).SetState_Location(new DXP.Point { X = NativeUnits.NanometersToCoord(fileAt.X), Y = NativeUnits.NanometersToCoord(fileAt.Y) });
        foreach (var pair in spec.Parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var parameter = SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("eParameter"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) as SCH.ISch_Parameter
                ?? throw new ApiException(422, "SHEET_PARAMETER_CREATE_FAILED", pair.Key);
            parameter.SetState_UniqueId(spec.StableId + ":parameter:" + pair.Key);
            parameter.SetState_Name(pair.Key);
            parameter.SetState_Text(pair.Value);
            parameter.SetState_ShowName(true);
            symbol.AddSchObject(parameter);
        }
        foreach (var entrySpec in spec.Entries)
        {
            var entry = SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("eSheetEntry"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) as SCH.ISch_SheetEntry
                ?? throw new ApiException(422, "SHEET_ENTRY_CREATE_FAILED", entrySpec.StableId);
            entry.SetState_UniqueId(entrySpec.StableId);
            entry.SetState_Name(entrySpec.Name);
            entry.SetState_Side(entrySpec.Side == "right" ? 1 : 0);
            if (entrySpec.HarnessType is not null)
            {
                if (entry is not SCH.IHarnessTypeHolder holder)
                    throw new ApiException(409, "SHEET_ENTRY_HARNESS_TYPE_SETTER_UNAVAILABLE", entrySpec.StableId);
                holder.SetState_HarnessType(entrySpec.HarnessType);
                holder.SetState_HarnessTypeInferred(false);
            }
            // The native symbol location is the TOP edge and DistanceFromTop
            // increases downward. The old sign mirrored sheet entries around
            // the symbol center while the synthetic readback hid that drift.
            symbol.AddSchObject(entry);
            entry.SetState_DistanceFromTop(NativeUnits.NanometersToCoord(spec.AtNm[1] - entrySpec.AtNm[1]));
            // Harness-typed entries are restricted to Unspecified by the
            // source-plan validator; save/reopen still proves native state.
            entry.SetState_IOType(entrySpec.IoType);
        }
        return symbol;
    }

    // 40 mil above the top edge and 100 mil below the bottom edge (baseline),
    // from the symbol's top-left Location.
    internal const long SheetNameRiseNm = 40 * 25_400;
    internal const long SheetFileNameDropNm = 100 * 25_400;

    internal static ((long X, long Y) Name, (long X, long Y) File) SheetSymbolLabelLocations(long topLeftXNm, long topLeftYNm, long heightNm) =>
        ((topLeftXNm, topLeftYNm + SheetNameRiseNm), (topLeftXNm, topLeftYNm - heightNm - SheetFileNameDropNm));

    private static SheetSymbolReadback SheetSymbolDetail(SCH.ISch_SheetSymbol symbol)
    {
        var graphical = (SCH.ISch_GraphicalObject)symbol;
        var location = SCH.ISch_GraphicalObjectHelper.GetState_Location(graphical);
        var group = (SCH.ISch_RectangularGroup)symbol;
        string name = "", fileName = "";
        var entries = new List<EntryReadback>();
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var child in ChildObjects(symbol))
        {
            switch (AltiumEnum.NameOf((SCH.TObjectId)child.Internal_GetState_ObjectId()))
            {
                case "eSheetName":
                    name = child.GetState_Text();
                    break;
                case "eSheetFileName":
                    fileName = child.GetState_Text();
                    break;
                case "eSheetEntry":
                    var entry = (SCH.ISch_SheetEntry)child;
                    var entryLocation = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)entry);
                    entries.Add(new(entry.GetState_UniqueId(), entry.GetState_Name(), (int)SCH.ISch_SheetEntryHelper.GetState_Side(entry), (int)SCH.ISch_SheetEntryHelper.GetState_IOType(entry), NativeUnits.CoordToNanometers(entryLocation.X), NativeUnits.CoordToNanometers(entryLocation.Y), (entry as SCH.IHarnessTypeHolder)?.GetState_HarnessType()));
                    break;
                case "eParameter":
                    var parameter = (SCH.ISch_Parameter)child;
                    parameters[parameter.GetState_Name()] = parameter.GetState_Text();
                    break;
            }
        }
        var kind = (SCH.TObjectId)symbol.Internal_GetState_ObjectId();
        return new(symbol.GetState_UniqueId(), kind == AltiumEnum.Value<SCH.TObjectId>("eReuseSheetSymbol") ? "reusable-sheet" : "hierarchical-sheet", name, fileName,
            NativeUnits.CoordToNanometers(location.X), NativeUnits.CoordToNanometers(location.Y), NativeUnits.CoordToNanometers(group.GetState_XSize()), NativeUnits.CoordToNanometers(group.GetState_YSize()),
            [.. entries.OrderBy(value => value.stable_id, StringComparer.Ordinal)], parameters);
    }

    private static void EnsureReadback(InstanceSpec spec, SheetSymbolReadback actual)
    {
        static bool Near(long expected, long observed) => Math.Abs(expected - observed) <= 10;
        var expectedMode = spec.Mode == "reusable-sheet" ? "reusable-sheet" : "hierarchical-sheet";
        var differences = new List<object>();
        if (!actual.mode.Equals(expectedMode, StringComparison.Ordinal))
            differences.Add(new
            {
                field = "mode",
                expected = expectedMode,
                observed = actual.mode
            });
        if (!actual.name.Equals(spec.Name, StringComparison.Ordinal))
            differences.Add(new
            {
                field = "name",
                expected = spec.Name,
                observed = actual.name
            });
        if (!actual.file_name.Equals(spec.FileName, StringComparison.OrdinalIgnoreCase))
            differences.Add(new
            {
                field = "file_name",
                expected = spec.FileName,
                observed = actual.file_name
            });
        if (!Near(spec.AtNm[0], actual.x_nm) || !Near(spec.AtNm[1], actual.y_nm))
            differences.Add(new
            {
                field = "at_nm",
                expected = spec.AtNm,
                observed = new[] { actual.x_nm, actual.y_nm }
            });
        if (!Near(spec.SizeNm[0], actual.width_nm) || !Near(spec.SizeNm[1], actual.height_nm))
            differences.Add(new
            {
                field = "size_nm",
                expected = spec.SizeNm,
                observed = new[] { actual.width_nm, actual.height_nm }
            });
        if (spec.Parameters.Count != actual.parameters.Count || spec.Parameters.Any(pair => !actual.parameters.TryGetValue(pair.Key, out var value) || value != pair.Value))
            differences.Add(new
            {
                field = "parameters",
                expected = spec.Parameters,
                observed = actual.parameters
            });
        foreach (var entry in spec.Entries)
        {
            var observed = actual.entries.FirstOrDefault(value => value.stable_id.Equals(entry.StableId, StringComparison.OrdinalIgnoreCase));
            if (observed is null)
            {
                differences.Add(new
                {
                    field = "entry",
                    stable_id = entry.StableId,
                    code = "missing"
                });
                continue;
            }
            var expectedSide = entry.Side == "right" ? 1 : 0;
            if (observed.name != entry.Name || observed.side != expectedSide || observed.io_type != entry.IoType || !Near(entry.AtNm[0], observed.x_nm) || !Near(entry.AtNm[1], observed.y_nm) || entry.HarnessType is not null && !string.Equals(entry.HarnessType, observed.harness_type, StringComparison.Ordinal))
                differences.Add(new
                {
                    field = "entry",
                    stable_id = entry.StableId,
                    expected = entry,
                    observed
                });
        }
        if (actual.entries.Length != spec.Entries.Length)
            differences.Add(new
            {
                field = "entry_count",
                expected = spec.Entries.Length,
                observed = actual.entries.Length
            });
        if (differences.Count > 0)
            throw new ApiException(422, "BLOCK_READBACK_MISMATCH", spec.StableId, new
            {
                differences,
                expected = spec,
                actual
            });
    }

    private static InstanceSpec ParseInstance(JsonElement value)
    {
        JsonFields.Only(value, "schematic block instance", "stable_id", "mode", "name", "file_name", "at_nm", "size_nm", "parameters", "entries");
        var stableId = RequiredString(value, "stable_id");
        var mode = JsonFields.String(value, "mode") ?? "repeated-channel";
        if (mode is not ("repeated-channel" or "explicit-instance" or "reusable-sheet"))
            throw new ApiException(400, "INVALID_BLOCK_MODE", mode);
        var at = Point(value, "at_nm");
        var size = Point(value, "size_nm");
        if (size[0] <= 0 || size[1] <= 0)
            throw new ApiException(400, "INVALID_SHEET_SYMBOL_SIZE", stableId);
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        if (value.TryGetProperty("parameters", out var paramsValue))
        {
            if (paramsValue.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "INVALID_BLOCK_PARAMETERS", stableId);
            foreach (var item in paramsValue.EnumerateObject())
                parameters[item.Name] = item.Value.ValueKind == JsonValueKind.String ? item.Value.GetString()! : item.Value.GetRawText();
        }
        var entries = new List<EntrySpec>();
        if (value.TryGetProperty("entries", out var entriesValue))
        {
            if (entriesValue.ValueKind != JsonValueKind.Array)
                throw new ApiException(400, "INVALID_BLOCK_ENTRIES", stableId);
            foreach (var entry in entriesValue.EnumerateArray())
            {
                JsonFields.Only(entry, "sheet entry", "stable_id", "name", "side", "io_type", "at_nm", "harness_type");
                var side = JsonFields.String(entry, "side") ?? "left";
                if (side is not ("left" or "right"))
                    throw new ApiException(400, "INVALID_SHEET_ENTRY_SIDE", side);
                entries.Add(new(RequiredString(entry, "stable_id"), RequiredString(entry, "name"), side, JsonFields.Int(entry, "io_type", 0), Point(entry, "at_nm"), entry.TryGetProperty("harness_type", out _) ? RequiredString(entry, "harness_type") : null));
            }
        }
        return new(stableId, mode, RequiredString(value, "name"), RequiredString(value, "file_name"), at, size, parameters, [.. entries]);
    }

    private static long[] Point(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var point) || point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2 || !point[0].TryGetInt64(out var x) || !point[1].TryGetInt64(out var y))
            throw new ApiException(400, "INTEGER_POINT_REQUIRED", name);
        NativeUnits.NanometersToCoord(x);
        NativeUnits.NanometersToCoord(y);
        return [x, y];
    }
    internal static SCH.ISch_BasicContainer[] RootObjects(SCH.ISch_Document schematic) => ChildObjects(schematic);
    internal static SCH.ISch_BasicContainer[] ChildObjects(SCH.ISch_BasicContainer container)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(container) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", container.GetState_UniqueId());
        var values = new List<SCH.ISch_BasicContainer>();
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                values.Add(value);
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(container, ref owned); }
        return [.. values];
    }
    private static string RequirePath(JsonElement parameters, string field, string extension)
    {
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, field));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        if (!path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "INVALID_EXTENSION", path);
        return path;
    }
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    internal static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        File.Copy(path, backup, false);
        return backup;
    }
    internal static void ClosePath(IClient client, string path)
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
            throw new ApiException(422, "SCHDOC_CLOSE_FAILED", path);
    }
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);

    private sealed record EntrySpec(string StableId, string Name, string Side, int IoType, long[] AtNm, string? HarnessType);
    private sealed record InstanceSpec(string StableId, string Mode, string Name, string FileName, long[] AtNm, long[] SizeNm, Dictionary<string, string> Parameters, EntrySpec[] Entries);
    private sealed record EntryReadback(string stable_id, string name, int side, int io_type, long x_nm, long y_nm, string? harness_type);
    private sealed record SheetSymbolReadback(string stable_id, string mode, string name, string file_name, long x_nm, long y_nm, long width_nm, long height_nm, EntryReadback[] entries, Dictionary<string, string> parameters);
}
