using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;

namespace Etch.Plugin;

/// <summary>Hash-bound SchDoc sheet format. Native style/orientation stay authoritative; etch does not draw the border.</summary>
internal static class SchematicDocumentActions
{
    internal static object SetSheet(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.document.set-sheet params", "path", "expected_sha256", "style", "orientation", "use_custom", "custom_width_nm", "custom_height_nm");
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "path"));
        if (!path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "UNSUPPORTED_DOCUMENT_KIND", path);
        if (!File.Exists(path))
            throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
        var expected = Required(parameters, "expected_sha256");
        var actual = HashFile(path);
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "NATIVE_STATE_STALE", "SchDoc changed after inspection.", new
            {
                expected,
                actual
            });
        var styleName = Required(parameters, "style");
        var style = ParseSheetStyle(styleName);
        var orientation = ParseOrientation(JsonFields.String(parameters, "orientation") ?? "landscape");
        var useCustom = JsonFields.Bool(parameters, "use_custom", false);
        if (useCustom && styleName is not "custom")
            throw new ApiException(400, "CUSTOM_SHEET_STYLE_REQUIRED", "use_custom requires style=custom.");
        if (!useCustom && styleName is "custom")
            throw new ApiException(400, "STANDARD_SHEET_STYLE_REQUIRED", "style=custom requires use_custom=true.");
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified SchDoc.", new
            {
                path
            });
        var backupRoot = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var backup = Path.Combine(backupRoot, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        File.Copy(path, backup, false);
        try
        {
            var document = preexisting ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            ApplySheetFormat(schematic, style, orientation, useCustom, CustomCoord(parameters, "custom_width_nm"), CustomCoord(parameters, "custom_height_nm"));
            document.SetModified(true);
            document.DoSafeFileSave("");
            Close(client, path);
            _ = IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(500, "SCHDOC_REOPEN_FAILED", path);
            var readback = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(500, "SCHDOC_READBACK_FAILED", path);
            var described = RenderActions.DescribeSchDocSheet(readback);
            if (!ReadbackMatches(readback, style, orientation, useCustom))
                throw new ApiException(422, "SHEET_FORMAT_READBACK_MISMATCH", path, described);
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = actual,
                output_sha256 = HashFile(path),
                sheet = described,
                authority = "ISch_DocumentHelper.SetState_SheetStyle/Orientation plus UseCustomSheet; native border generator stays authoritative"
            };
        }
        catch (Exception applyError)
        {
            try
            {
                Close(client, path);
                File.Copy(backup, path, true);
                if (!HashFile(path).Equals(actual, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
            }
            catch (Exception rollbackError)
            {
                throw new ApiException(500, "ROLLBACK_FAILED", "Sheet format apply failed and rollback could not be verified.", new
                {
                    backup,
                    apply_error = applyError.Message,
                    rollback_error = rollbackError.Message
                });
            }
            throw new ApiException(422, "SHEET_FORMAT_ROLLED_BACK", "Sheet format apply failed; the original file was restored.", new
            {
                backup,
                error = applyError.Message,
                apply_code = (applyError as ApiException)?.Code,
                apply_details = (applyError as ApiException)?.Details
            });
        }
    }

    // Standard title block (the default; the ANSI variant is not handled): 3500 x 800 mil in the bottom-right
    // corner inside the sheet margin (measured on Altium's own render of an
    // A4 sheet). Value positions sit under or beside Altium's own captions,
    // in mil relative to the block's bottom-left corner. Date, File and Size
    // are filled by Altium itself; Date, Project and GeneratedBy are stored
    // as document parameters only.
    internal const int TitleBlockWidthMil = 3500;
    internal static readonly IReadOnlyDictionary<string, (int X, int Y)> TitleBlockValueAt = new Dictionary<string, (int X, int Y)>(StringComparer.Ordinal)
    {
        ["Title"] = (100, 560),
        ["DocumentNumber"] = (600, 260),
        ["Revision"] = (2600, 260),
        ["SheetNumber"] = (2250, 100),
        ["SheetTotal"] = (2430, 100),
        ["DrawnBy"] = (2500, 10)
    };

    /// <summary>Per-document title-block values: document parameters plus one "=Name" special-string label per
    /// visible field of the standard title block. Idempotent: earlier etch labels and parameters of the same name are replaced.</summary>
    internal static object ApplyTitleBlock(IClient client, string path, string expectedSha256, IReadOnlyDictionary<string, string> fields)
    {
        path = ServerConfig.Load().RequireAllowedPath(path);
        var actual = HashFile(path);
        if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "NATIVE_STATE_STALE", "SchDoc changed after inspection.", new { expected = expectedSha256, actual });
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified SchDoc.", new { path });
        var backupRoot = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var backup = Path.Combine(backupRoot, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".title.bak");
        File.Copy(path, backup, false);
        try
        {
            var document = preexisting ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            var parameterId = (int)AltiumEnum.Value<SCH.TObjectId>("eParameter");
            var labelId = (int)AltiumEnum.Value<SCH.TObjectId>("eLabel");
            var placeLabels = schematic.GetState_TitleBlockOn();
            (long X, long Y) origin = (0, 0);
            if (placeLabels)
            {
                if (!RenderActions.SchSheetSizeMm(schematic, out var widthMm, out _))
                    throw new ApiException(422, "SHEET_SIZE_UNAVAILABLE", path);
                var custom = schematic.GetState_UseCustomSheet();
                var margin = custom ? schematic.GetState_CustomMarginWidth() : schematic.GetState_SheetMarginWidth();
                origin = (NativeUnits.NanometersToCoord(checked((long)Math.Round(widthMm * 1_000_000))) - margin - TitleBlockWidthMil * 10_000L, margin);
            }
            var stale = new List<SCH.ISch_BasicContainer>();
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
            try
            {
                for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                {
                    var objectId = child.Internal_GetState_ObjectId();
                    if (objectId == parameterId && fields.ContainsKey(((SCH.ISch_Parameter)child).GetState_Name()))
                        stale.Add(child);
                    else if (objectId == labelId && TitleBlockLabelField(child.GetState_Text()) is { } field && fields.ContainsKey(field) && (child.GetState_UniqueId() ?? "").StartsWith("ETB", StringComparison.Ordinal))
                        stale.Add(child);
                }
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
            foreach (var value in stale)
                schematic.RemoveSchObject(value);
            var labels = new List<string>();
            foreach (var pair in fields.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                var parameter = SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("eParameter"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) as SCH.ISch_Parameter
                    ?? throw new ApiException(422, "PARAMETER_CREATE_FAILED", pair.Key);
                parameter.SetState_UniqueId(TitleBlockId("P", path, pair.Key));
                parameter.SetState_Name(pair.Key);
                parameter.SetState_Text(pair.Value);
                schematic.AddSchObject(parameter);
                if (!placeLabels || !TitleBlockValueAt.TryGetValue(pair.Key, out var at))
                    continue;
                var label = SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("eLabel"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) as SCH.ISch_Label
                    ?? throw new ApiException(422, "LABEL_CREATE_FAILED", pair.Key);
                label.SetState_UniqueId(TitleBlockId("L", path, pair.Key));
                label.SetState_Text("=" + pair.Key);
                ((SCH.ISch_GraphicalObject)label).SetState_Location(new DXP.Point { X = checked((int)(origin.X + at.X * 10_000L)), Y = checked((int)(origin.Y + at.Y * 10_000L)) });
                schematic.AddSchObject(label);
                labels.Add(pair.Key);
            }
            document.SetModified(true);
            document.DoSafeFileSave("");
            Close(client, path);
            _ = IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(500, "SCHDOC_REOPEN_FAILED", path);
            var readback = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(500, "SCHDOC_READBACK_FAILED", path);
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            var shown = new Dictionary<string, string?>(StringComparer.Ordinal);
            iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(readback) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
            try
            {
                for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                {
                    var objectId = child.Internal_GetState_ObjectId();
                    if (objectId == parameterId && child is SCH.ISch_Parameter parameter && fields.ContainsKey(parameter.GetState_Name()))
                        parameters[parameter.GetState_Name()] = parameter.GetState_Text();
                    else if (objectId == labelId && child is SCH.ISch_Label label && (label.GetState_UniqueId() ?? "").StartsWith("ETB", StringComparison.Ordinal) && TitleBlockLabelField(label.GetState_Text()) is { } field)
                        shown[field] = label.GetState_CalculatedValueString();
                }
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(readback, ref owned); }
            var mismatched = fields.Where(pair => !parameters.TryGetValue(pair.Key, out var value) || value != pair.Value).Select(pair => pair.Key)
                .Concat(labels.Where(key => !shown.ContainsKey(key))).Distinct().ToArray();
            if (mismatched.Length > 0)
                throw new ApiException(422, "TITLE_BLOCK_READBACK_MISMATCH", path, new { mismatched, parameters, shown });
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = actual,
                output_sha256 = HashFile(path),
                title_block_on = placeLabels,
                parameters,
                labels = shown,
                authority = "AD26 document eParameter objects plus '=Name' eLabel special strings at the standard title-block cells; safe-save, close/reopen, readback"
            };
        }
        catch (Exception applyError)
        {
            try
            {
                Close(client, path);
                File.Copy(backup, path, true);
                if (!HashFile(path).Equals(actual, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
            }
            catch (Exception rollbackError)
            {
                throw new ApiException(500, "ROLLBACK_FAILED", "Title-block apply failed and rollback could not be verified.", new { backup, apply_error = applyError.Message, rollback_error = rollbackError.Message });
            }
            throw new ApiException(422, "TITLE_BLOCK_ROLLED_BACK", "Title-block apply failed; the original file was restored.", new
            {
                backup,
                error = applyError.Message,
                apply_code = (applyError as ApiException)?.Code,
                apply_details = (applyError as ApiException)?.Details
            });
        }
    }

    private static string? TitleBlockLabelField(string? text) => text is { Length: > 1 } && text[0] == '=' ? text[1..] : null;

    // Stable 8-character IDs ("ETB" + kind + 4 hex) so a re-apply replaces only etch's own objects.
    // The document name is part of the hash: Altium replaces UniqueIDs that repeat across the
    // documents of one project, which would hide the second sheet's labels from readback.
    private static string TitleBlockId(string kind, string path, string field) =>
        "ETB" + kind + CanonicalJson.Hash(new { document = Path.GetFileName(path).ToUpperInvariant(), title_block = field })[..4].ToUpperInvariant();

    internal static void ApplySheetFormat(SCH.ISch_Document schematic, SCH.TSheetStyle style, SCH.TSheetOrientation orientation, bool useCustom, int? customX, int? customY)
    {
        SCH.ISch_DocumentHelper.SetState_WorkspaceOrientation(schematic, orientation);
        if (useCustom)
        {
            if (customX is null || customY is null)
                throw new ApiException(400, "CUSTOM_SHEET_SIZE_REQUIRED", "Custom sheets require custom_width_nm and custom_height_nm.");
            schematic.SetState_CustomX(customX.Value);
            schematic.SetState_CustomY(customY.Value);
            schematic.SetState_UseCustomSheet(true);
        }
        else
        {
            SCH.ISch_DocumentHelper.SetState_SheetStyle(schematic, style);
            schematic.SetState_UseCustomSheet(false);
        }
    }

    internal static SCH.TSheetStyle ParseSheetStyle(string name) => name.Trim().ToUpperInvariant() switch
    {
        "A4" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA4"),
        "A3" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA3"),
        "A2" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA2"),
        "A1" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA1"),
        "A0" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA0"),
        "A" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA"),
        "B" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetB"),
        "C" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetC"),
        "D" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetD"),
        "E" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetE"),
        "LETTER" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetLetter"),
        "LEGAL" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetLegal"),
        "TABLOID" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetTabloid"),
        "CUSTOM" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA4"),
        _ => throw new ApiException(400, "UNSUPPORTED_SHEET_STYLE", name)
    };

    internal static SCH.TSheetOrientation ParseOrientation(string name) => name.Trim().ToLowerInvariant() switch
    {
        "landscape" => AltiumEnum.Value<SCH.TSheetOrientation>("eLandscape"),
        "portrait" => AltiumEnum.Value<SCH.TSheetOrientation>("ePortrait"),
        _ => throw new ApiException(400, "UNSUPPORTED_SHEET_ORIENTATION", name)
    };

    internal static string DefaultSheetStyle(JsonElement policy)
    {
        if (policy.ValueKind == JsonValueKind.Object && policy.TryGetProperty("sheet_style", out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
            return value.GetString()!;
        return "A4";
    }

    private static bool ReadbackMatches(SCH.ISch_Document schematic, SCH.TSheetStyle style, SCH.TSheetOrientation orientation, bool useCustom)
    {
        if (schematic.GetState_UseCustomSheet() != useCustom)
            return false;
        if (SCH.ISch_DocumentHelper.GetState_WorkspaceOrientation(schematic) != orientation)
            return false;
        return useCustom || SCH.ISch_DocumentHelper.GetState_SheetStyle(schematic) == style;
    }

    private static int? CustomCoord(JsonElement parameters, string name)
    {
        if (!parameters.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Undefined || value.ValueKind == JsonValueKind.Null)
            return null;
        return NativeUnits.NanometersToCoord(value, name);
    }

    private static void Close(IClient client, string path)
    {
        var document = IClientHelper.GetDocumentByPath(client, path);
        if (document is not null)
            IClientHelper.CloseDocument(client, document);
    }

    private static string Required(JsonElement parameters, string name)
    {
        if (!parameters.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new ApiException(400, "FIELD_REQUIRED", name);
        return value.GetString()!;
    }

    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
}
