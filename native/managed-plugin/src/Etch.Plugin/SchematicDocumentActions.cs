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
