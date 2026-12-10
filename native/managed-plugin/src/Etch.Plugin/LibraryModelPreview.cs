using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// LLM-in-the-loop 3D model placement (2026-09-27, replaces the M11-M13 solver). <c>preview</c> writes
/// candidate transforms onto a disposable copy of the PcbLib one after another, renders each with
/// Altium's own orthographic views and measures the body against the pad field and courtyard; the
/// stamped receipt is the only thing <c>apply</c> accepts, so the source only ever receives a
/// transform that was rendered on its exact bytes. Renders are the authority; measurements advise.
/// </summary>
internal static partial class LibraryModelActions
{
    private const string PreviewReceiptSchema = "org.etch.model-preview-receipt";
    private const string PreviewApplySchema = "org.etch.model-preview-apply-receipt";
    private static readonly string[] PreviewViews = ["top", "front", "right", "2d", "bottom"];

    internal static object Preview(IClient client, JsonElement parameters)
    {
        using var profSpan = Prof.Span("model.preview");
        JsonFields.Only(parameters, "library.model_transform.preview params", "path", "expected_sha256", "component", "body_unique_id", "transforms", "output_directory", "views", "width", "height", "seat", "freeze_screen", "zooms");
        var config = ServerConfig.Load();
        var path = PathValue(parameters);
        var expected = Required(parameters, "expected_sha256").ToLowerInvariant();
        if (!FileSha256.Matches(expected, Hash(path)))
            throw new ApiException(409, "NATIVE_STATE_STALE", "PcbLib changed before preview.", new { expected, actual = Hash(path) });
        var component = Required(parameters, "component");
        var output = config.RequireAllowedPath(Required(parameters, "output_directory"));
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
            throw new ApiException(409, "PREVIEW_OUTPUT_EXISTS", "Preview output must be a fresh directory.", output);
        if (!parameters.TryGetProperty("transforms", out var transforms) || transforms.ValueKind != JsonValueKind.Array || transforms.GetArrayLength() is 0 or > 24)
            throw new ApiException(400, "PREVIEW_TRANSFORMS_REQUIRED", "transforms must list 1..24 {id, transform} candidates.");
        var views = parameters.TryGetProperty("views", out var requestedViews) ? JsonFields.Strings(parameters, "views") : PreviewViews;
        if (views.Length == 0 || views.Any(view => !PreviewViews.Contains(view)))
            throw new ApiException(400, "PREVIEW_VIEWS_INVALID", "views must be drawn from top, front, right, 2d, bottom.");
        var seat = JsonFields.String(parameters, "seat") ?? "none";
        if (seat is not ("none" or "center" or "center-bottom"))
            throw new ApiException(400, "PREVIEW_SEAT_INVALID", "seat must be none, center or center-bottom.");
        var width = JsonFields.Int(parameters, "width", 1600);
        var height = JsonFields.Int(parameters, "height", 1000);
        Directory.CreateDirectory(output);
        var copy = Path.Combine(output, "preview.PcbLib");
        using (Prof.Span("model.copy_library"))
            File.Copy(path, copy, false);
        AutomationModule.LeaseDocumentPaths([path, copy]);

        // The copy is byte-identical to the source the client usually inspected just before: reuse that result.
        var source = InspectComponent(client, copy, component, Hash(copy));
        var body = SelectBody(source, JsonFields.String(parameters, "body_unique_id"));
        var bodyId = body["body_unique_id"]!.GetValue<string>();
        var padCenter = PadCenter(source);
        // Live preview: the copy stays open in the editor and each candidate is written in memory
        // only (renders show the open document); nothing is saved, the copy is discarded afterwards.
        var live = OpenLive(client, copy, component, bodyId);
        // The current transform is read in the frame apply compares in (footprint on the editor board, board-origin
        // relative). Inspect's off-board row can hold a different model origin for the same body (a model whose stored
        // origin is not the footprint origin reads [0,0] off the board), which made every apply refuse as stale.
        JsonNode sourceTransform = ShiftOrigin(Transform(live.Model, live.Body), -live.Dx, -live.Dy);
        var previews = new JsonArray();
        double[]? extents = null;
        try
        {
            // center-bottom: the model's own extents (rotation-free) give the vertical thickness of any
            // candidate, so its lowest point is top height minus thickness; Altium exposes only the top.
            if (seat == "center-bottom")
                extents = LiveExtents(live, sourceTransform.AsObject());
            // Pass 1 (memory only): seat and measure every candidate. Pass 2: one batched native
            // render of all candidates (one document/viewport setup instead of one per candidate).
            var planned = new List<(string Id, JsonObject Desired, JsonNode Requested, JsonObject? Seated, JsonObject Current, JsonObject Measurements)>();
            foreach (var candidate in transforms.EnumerateArray())
            {
                JsonFields.Only(candidate, "preview candidate", "id", "transform");
                var id = Required(candidate, "id");
                if (id.Any(character => !char.IsLetterOrDigit(character) && character is not ('-' or '_' or '.')))
                    throw new ApiException(400, "PREVIEW_ID_INVALID", id);
                if (planned.Any(row => row.Id == id))
                    throw new ApiException(400, "PREVIEW_ID_DUPLICATE", id);
                var requested = candidate.GetProperty("transform");
                ValidateTransform(requested);
                var desired = JsonNode.Parse(requested.GetRawText())!.AsObject();
                JsonObject? seated = null;
                if (seat != "none" && padCenter is not null)
                {
                    var written = LiveSet(live, desired);
                    (desired, seated) = Seat(LiveProbe(live, written), written, desired, padCenter, extents);
                }
                var current = LiveSet(live, desired);
                planned.Add((id, desired, JsonNode.Parse(requested.GetRawText())!, seated, current, Measure(source, LiveProbe(live, current), current)));
            }
            AutomationModule.ReportActivity("model-preview", $"Rendering {planned.Count} candidate(s) of {component}", 0, planned.Count, new { component });
            var rendered = RenderActions.RenderPcbLibStates(client, copy, output, component, views, width, height,
                planned.Select(row => (row.Id, (Action)(() => LiveSet(live, row.Desired)))).ToArray(),
                JsonFields.Bool(parameters, "freeze_screen", true), ReadZooms(parameters));   // pixel-identical and faster; Altium stays visually still
            foreach (var row in planned)
                previews.Add(new JsonObject
                {
                    ["id"] = row.Id,
                    ["transform"] = row.Desired.DeepClone(),
                    ["requested_transform"] = row.Requested.DeepClone(),
                    ["seat"] = row.Seated,
                    ["native_transform"] = row.Current.DeepClone(),
                    ["captures"] = rendered.Single(value => value.Id == row.Id).Captures,
                    ["measurements"] = row.Measurements
                });
        }
        finally
        {
            live.Document.SetModified(false);
        }
        var boardOrigin = new JsonArray(live.Dx, live.Dy);
        using (Prof.Span("model.close"))
            Close(client, copy);
        if (!FileSha256.Matches(expected, Hash(path)))
            throw new ApiException(422, "PREVIEW_SOURCE_CHURN", "Preview changed the source library.", path);
        var receipt = new JsonObject
        {
            ["schema"] = PreviewReceiptSchema,
            ["version"] = "1.0.0",
            ["source"] = new JsonObject { ["path"] = path, ["sha256"] = expected },
            ["component"] = component,
            ["body_unique_id"] = bodyId,
            ["current_transform"] = sourceTransform,
            ["pads_bounds_mm"] = PadBounds(source),
            ["pads"] = source["pads"]?.DeepClone(),
            ["board_origin_internal"] = boardOrigin,
            ["seat_mode"] = seat,
            ["model_extents_mm"] = extents is null ? null : new JsonArray(extents.Select(value => (JsonNode?)Math.Round(value, 4)).ToArray()),
            ["courtyard_bounds_mm"] = source["courtyard_bounds_mm"]?.DeepClone(),
            ["previews"] = previews,
            ["authority"] = "each transform written to a disposable PcbLib copy through the guarded typed IPCB_Model path, then rendered by Altium IPCB_GraphicalView.RenderToDC; the source is hash-preserved"
        };
        receipt["content_hash"] = ProviderDocuments.QualifiedHash(receipt);
        var receiptPath = Path.Combine(output, "preview-receipt.json");
        ProviderDocuments.Write(receiptPath, receipt);
        receipt["receipt_path"] = receiptPath;
        return receipt;
    }

    /// <summary>
    /// Apply previewed transforms to the source library (mutating, receipt-bound): one
    /// (<c>preview_receipt_path</c>, <c>preview_id</c>) pair, or <c>items</c> with one pair per footprint.
    /// Every receipt must have been rendered on the exact current source bytes; all changes go through
    /// one guarded write (backup, typed write, safe-save, reopen readback, rollback).
    /// </summary>
    internal static object ApplyPreviewed(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.model_transform.apply params", "path", "expected_sha256", "preview_receipt_path", "preview_id", "items");
        var config = ServerConfig.Load();
        var path = PathValue(parameters);
        var expected = Required(parameters, "expected_sha256").ToLowerInvariant();
        if (!FileSha256.Matches(expected, Hash(path)))
            throw new ApiException(409, "NATIVE_STATE_STALE", "PcbLib changed before apply.", new { expected, actual = Hash(path) });
        var pairs = new List<(string Receipt, string Id)>();
        if (parameters.TryGetProperty("items", out var items))
        {
            if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
                throw new ApiException(400, "APPLY_ITEMS_INVALID", "items must be a non-empty array.");
            foreach (var item in items.EnumerateArray())
            {
                JsonFields.Only(item, "apply item", "preview_receipt_path", "preview_id");
                pairs.Add((Required(item, "preview_receipt_path"), Required(item, "preview_id")));
            }
        }
        else
            pairs.Add((Required(parameters, "preview_receipt_path"), Required(parameters, "preview_id")));
        var changes = new JsonArray();
        var rows = new List<(string Component, JsonObject Receipt, JsonObject Preview)>();
        foreach (var (receiptText, id) in pairs)
        {
            var receiptPath = config.RequireAllowedPath(receiptText);
            var receipt = ProviderDocuments.Read(receiptPath);
            try { ProviderDocuments.RequireStamped(receipt, PreviewReceiptSchema); }
            catch (InvalidDataException error) { throw new ApiException(409, "PREVIEW_RECEIPT_INVALID", error.Message, receiptPath); }
            if (!string.Equals(Path.GetFullPath(receipt["source"]!["path"]!.GetValue<string>()), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)
                || !FileSha256.Matches(expected, receipt["source"]!["sha256"]!.GetValue<string>()))
                throw new ApiException(409, "PREVIEW_SOURCE_STALE", "A preview was rendered on other bytes than the library now holds; preview again.", new { receipt = receiptPath, expected, previewed = receipt["source"]!["sha256"]!.GetValue<string>() });
            var preview = receipt["previews"]!.AsArray().OfType<JsonObject>().SingleOrDefault(value => value["id"]?.GetValue<string>() == id)
                ?? throw new ApiException(404, "PREVIEW_ID_NOT_FOUND", id, receiptPath);
            var component = receipt["component"]!.GetValue<string>();
            if (rows.Any(row => row.Component == component))
                throw new ApiException(400, "APPLY_FOOTPRINT_DUPLICATE", component);
            rows.Add((component, receipt, preview));
            changes.Add(new JsonObject { { "component", component }, { "body_unique_id", receipt["body_unique_id"]!.DeepClone() }, { "expected_current_transform", receipt["current_transform"]!.DeepClone() }, { "desired_transform", preview["transform"]!.DeepClone() } });
        }
        AutomationModule.LeaseDocumentPaths([path]);
        var planHash = HashText(string.Join("\n", rows.Select(row => row.Receipt["content_hash"]!.GetValue<string>() + "#" + row.Preview["id"]!.GetValue<string>())));
        var raw = new JsonObject { { "path", path }, { "expected_sha256", expected }, { "plan_hash", planHash }, { "reviewed", true }, { "changes", changes }, { "origin_frame", "board" } };
        var result = JsonSerializer.SerializeToNode(ApplyRaw(client, JsonSerializer.SerializeToElement(raw, JsonOptions.Default)), JsonOptions.Default)!.AsObject();
        var applied = result["applied"]!.AsArray();
        var entries = new JsonArray(rows.Select((row, index) => (JsonNode?)new JsonObject
        {
            ["component"] = row.Component,
            ["body_unique_id"] = row.Receipt["body_unique_id"]!.DeepClone(),
            ["preview_receipt"] = row.Receipt["content_hash"]!.DeepClone(),
            ["preview_id"] = row.Preview["id"]!.DeepClone(),
            ["captures"] = row.Preview["captures"]!.DeepClone(),
            ["before_transform"] = row.Receipt["current_transform"]!.DeepClone(),
            ["after_transform"] = applied[index]!["after"]!.DeepClone()
        }).ToArray());
        var receiptOut = new JsonObject
        {
            ["schema"] = PreviewApplySchema,
            ["version"] = "1.1.0",
            ["path"] = path,
            ["changes"] = entries,
            ["native_sha256_before"] = expected,
            ["native_sha256_after"] = result["output_sha256"]!.DeepClone(),
            ["status"] = result["status"]!.DeepClone(),   // "applied", or "unchanged" when every body already held its transform
            ["backup"] = result["backup"]?.DeepClone(),
            ["authority"] = "stamped preview receipts on the exact source bytes -> one backup-first typed IPCB_Model write -> safe-save/close/reopen exact readback"
        };
        receiptOut["content_hash"] = ProviderDocuments.QualifiedHash(receiptOut);
        var receiptDirectory = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(receiptDirectory);
        var appliedPath = Path.Combine(receiptDirectory, $"model-apply-{DateTime.UtcNow:yyyyMMddHHmmssfff}.json");
        ProviderDocuments.Write(appliedPath, receiptOut);
        receiptOut["receipt_path"] = appliedPath;
        return receiptOut;
    }

    // zooms: [{name, view (top|bottom|front|right), center_mm [a, b], span_mm}] rendered for every candidate.
    private static RenderActions.ZoomWindow[] ReadZooms(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("zooms", out var zooms))
            return [];
        if (zooms.ValueKind != JsonValueKind.Array || zooms.GetArrayLength() > 12)
            throw new ApiException(400, "PREVIEW_ZOOMS_INVALID", "zooms must be an array of at most 12 windows.");
        return zooms.EnumerateArray().Select(zoom =>
        {
            JsonFields.Only(zoom, "zoom window", "name", "view", "center_mm", "span_mm");
            var name = Required(zoom, "name");
            if (name.Any(character => !char.IsLetterOrDigit(character) && character is not ('-' or '_')))
                throw new ApiException(400, "PREVIEW_ZOOM_NAME_INVALID", name);
            var view = Required(zoom, "view");
            if (view is not ("top" or "bottom" or "front" or "right"))
                throw new ApiException(400, "PREVIEW_ZOOM_VIEW_INVALID", view);
            var center = zoom.GetProperty("center_mm").EnumerateArray().Select(value => value.GetDouble()).ToArray();
            var span = zoom.GetProperty("span_mm").GetDouble();
            if (center.Length != 2 || !(span is > 0.2 and <= 100))
                throw new ApiException(400, "PREVIEW_ZOOM_INVALID", name);
            return new RenderActions.ZoomWindow(name, view, center, span);
        }).ToArray();
    }

    private sealed record LiveBodyState(IServerDocument Document, PCB.IPCB_ServerInterface Server, PCB.IPCB_LibComponent Component, PCB.IPCB_ComponentBody Body, PCB.IPCB_Model Model, int Dx, int Dy);

    private static LiveBodyState OpenLive(IClient client, string path, string component, string bodyId)
    {
        using var profSpan = Prof.Span("model.open_live");
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCBLIB", path) ?? throw new ApiException(422, "PCBLIB_OPEN_FAILED", path);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var library = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path) ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", path);
        var footprint = PCB.IPCB_LibraryHelper.GetComponentByName(library, component) ?? throw new ApiException(404, "FOOTPRINT_NOT_FOUND", component);
        library.SetBoardToComponentByName(component);   // footprint on the editor board: absolute coordinates
        var body = FindBody(footprint, bodyId);
        var model = PCB.IPCB_ComponentBodyHelper.GetModel(body) ?? throw new ApiException(422, "COMPONENT_BODY_MODEL_UNAVAILABLE", component);
        RequireStepModel(model, component, bodyId);
        var board = PCB.IPCB_LibraryHelper.GetState_Board(library) ?? throw new ApiException(422, "PCBLIB_BOARD_UNAVAILABLE", path);
        return new LiveBodyState(document, server, footprint, body, model, board.GetState_XOrigin(), board.GetState_YOrigin());
    }

    // Write one transform (board-origin frame) in memory and return the native readback.
    private static JsonObject LiveSet(LiveBodyState live, JsonObject desired)
    {
        using var profSpan = Prof.Span("model.live_set");
        live.Server.PreProcess();
        try
        {
            SetTransform(live.Model, live.Body, JsonSerializer.SerializeToElement(ShiftOrigin(JsonSerializer.SerializeToElement(desired, JsonOptions.Default), live.Dx, live.Dy), JsonOptions.Default));
            live.Component.GraphicallyInvalidate();
        }
        finally { live.Server.PostProcess(); }
        return ShiftOrigin(Transform(live.Model, live.Body), -live.Dx, -live.Dy);
    }

    // Body bounds (board-origin frame) and top height of the in-memory body, shaped like inspect's rows.
    private static JsonObject LiveProbe(LiveBodyState live, JsonObject written)
    {
        using var profSpan = Prof.Span("model.live_probe");
        var paint = PCB.IPCB_PrimitiveHelper.BoundingRectangleForPainting((PCB.IPCB_Primitive)(object)live.Body);
        double Mm(int value, int offset) => NativeUnits.CoordToMillimeters(value - offset);
        return new JsonObject
        {
            ["transform"] = written.DeepClone(),
            ["body_bounds_mm"] = new JsonArray(Mm(paint.X1, live.Dx), Mm(paint.Y1, live.Dy), Mm(paint.X2, live.Dx), Mm(paint.Y2, live.Dy)),
            ["overall_height_mm"] = NativeUnits.CoordToMillimeters(live.Body.GetOverallHeight())
        };
    }

    // Model extents along its own X, Y, Z: identity rotation gives X and Y, rx90 gives Z (as Y).
    private static double[] LiveExtents(LiveBodyState live, JsonObject source)
    {
        double[] Size(JsonArray rotation)
        {
            var desired = source.DeepClone().AsObject();
            desired["model_rotation_deg"] = rotation;
            var bounds = LiveProbe(live, LiveSet(live, desired))["body_bounds_mm"]!.AsArray().Select(value => value!.GetValue<double>()).ToArray();
            return [bounds[2] - bounds[0], bounds[3] - bounds[1]];
        }
        var flat = Size(new JsonArray(0, 0, 0));
        var standing = Size(new JsonArray(90, 0, 0));
        return [flat[0], flat[1], standing[1]];
    }



    // Move the body's bounding-box centre onto the pad-field centre and, with extents, its lowest
    // point onto the board. Bounding-box based: convention-free, but only a starting point for parts
    // that overhang on purpose (edge connectors) or stand on pins (THT).
    private static (JsonObject Transform, JsonObject Seat) Seat(JsonObject probe, JsonObject written, JsonObject requested, double[] padCenter, double[]? extents)
    {
        var dx = probe["transform"]!["origin_mm"]![0]!.GetValue<double>() - written["origin_mm"]![0]!.GetValue<double>();
        var dy = probe["transform"]!["origin_mm"]![1]!.GetValue<double>() - written["origin_mm"]![1]!.GetValue<double>();
        var b = probe["body_bounds_mm"]!.AsArray().Select(value => value!.GetValue<double>()).ToArray();
        var shiftX = padCenter[0] - ((b[0] + b[2]) / 2 - dx);
        var shiftY = padCenter[1] - ((b[1] + b[3]) / 2 - dy);
        var result = requested.DeepClone().AsObject();
        var originX = requested["origin_mm"]![0]!.GetValue<double>() + shiftX;
        var originY = requested["origin_mm"]![1]!.GetValue<double>() + shiftY;
        result["origin_internal"] = new JsonArray(ToInternal(originX), ToInternal(originY));
        result["origin_mm"] = new JsonArray(Math.Round(originX, 6), Math.Round(originY, 6));
        var seat = new JsonObject { ["origin_shift_mm"] = new JsonArray(Math.Round(shiftX, 4), Math.Round(shiftY, 4)) };
        if (extents is not null)
        {
            var rotation = requested["model_rotation_deg"]!.AsArray().Select(value => value!.GetValue<double>() * Math.PI / 180).ToArray();
            // |z-row| of Ry*Rx (exact for any single-axis rx or ry; rz never changes the thickness).
            var thickness = Math.Abs(Math.Sin(rotation[1])) * extents[0] + Math.Abs(Math.Cos(rotation[1]) * Math.Sin(rotation[0])) * extents[1] + Math.Abs(Math.Cos(rotation[1]) * Math.Cos(rotation[0])) * extents[2];
            var bottom = probe["overall_height_mm"]!.GetValue<double>() - thickness;
            var dz = requested["model_dz_mm"]!.GetValue<double>() - bottom;
            result["model_dz_internal"] = ToInternal(dz);
            result["model_dz_mm"] = Math.Round(dz, 6);
            seat["lift_mm"] = Math.Round(-bottom, 4);
            seat["vertical_extent_mm"] = Math.Round(thickness, 4);
        }
        return (result, seat);
    }

    private static int ToInternal(double millimeters) => (int)Math.Round(millimeters * 10000 / 0.0254);

    private static double[]? PadCenter(JsonObject footprint) =>
        PadBounds(footprint) is { } bounds ? [(bounds[0]!.GetValue<double>() + bounds[2]!.GetValue<double>()) / 2, (bounds[1]!.GetValue<double>() + bounds[3]!.GetValue<double>()) / 2] : null;


    // sha256: the verified hash of the file at path. A component row inspected from a file with these exact bytes
    // (loaded off-screen, not open in the editor) is reused instead of loading the library again.
    private static JsonObject InspectComponent(IClient client, string path, string component, string? sha256 = null)
    {
        using var profSpan = Prof.Span("model.inspect_component");
        if (sha256 is not null && InspectedRows.TryGet(sha256, component, out var cached))
        {
            JobPhases.Count("inspect.reused");
            return cached;
        }
        var request = new JsonObject { ["path"] = path, ["components"] = new JsonArray(component), ["include_pads"] = true };
        var result = JsonSerializer.SerializeToNode(Inspect(client, JsonSerializer.SerializeToElement(request, JsonOptions.Default)), JsonOptions.Default)!.AsObject();
        return result["components"]?.AsArray().OfType<JsonObject>().SingleOrDefault()
            ?? throw new ApiException(404, "FOOTPRINT_NOT_FOUND", component);
    }

    private static JsonObject SelectBody(JsonObject component, string? bodyId)
    {
        var models = component["models"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
        if (bodyId is not null)
            return models.SingleOrDefault(value => value["body_unique_id"]?.GetValue<string>() == bodyId)
                ?? throw new ApiException(404, "COMPONENT_BODY_NOT_FOUND", bodyId);
        return models.Length == 1 ? models[0] : throw new ApiException(409, "COMPONENT_BODY_AMBIGUOUS", "Pass body_unique_id: the footprint has " + models.Length + " 3D bodies.", models.Select(value => value["body_unique_id"]?.GetValue<string>()).ToArray());
    }

    private static JsonArray? PadBounds(JsonObject component)
    {
        var pads = component["pads"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
        if (pads.Length == 0)
            return null;
        double Edge(JsonObject pad, int axis, int sign) => pad["center_mm"]![axis]!.GetValue<double>() + sign * pad["size_mm"]![axis]!.GetValue<double>() / 2;
        return new JsonArray(pads.Min(pad => Edge(pad, 0, -1)), pads.Min(pad => Edge(pad, 1, -1)), pads.Max(pad => Edge(pad, 0, 1)), pads.Max(pad => Edge(pad, 1, 1)));
    }

    // Advisory numbers for the reviewer: where the body sits relative to the pads and courtyard.
    private static JsonObject Measure(JsonObject footprint, JsonObject body, JsonNode relative)
    {
        // Once the copy is open in the editor, inspect reads it there (absolute coordinates): shift
        // back by the difference between that origin and the known footprint-relative one.
        var dx = body["transform"]!["origin_mm"]![0]!.GetValue<double>() - relative["origin_mm"]![0]!.GetValue<double>();
        var dy = body["transform"]!["origin_mm"]![1]!.GetValue<double>() - relative["origin_mm"]![1]!.GetValue<double>();
        var raw = body["body_bounds_mm"]!.AsArray().Select(value => value!.GetValue<double>()).ToArray();
        var bodyBounds = new[] { raw[0] - dx, raw[1] - dy, raw[2] - dx, raw[3] - dy };
        var result = new JsonObject
        {
            ["body_bounds_mm"] = new JsonArray(bodyBounds.Select(value => (JsonNode?)Math.Round(value, 4)).ToArray()),
            ["body_size_mm"] = new JsonArray(Math.Round(bodyBounds[2] - bodyBounds[0], 4), Math.Round(bodyBounds[3] - bodyBounds[1], 4)),
            ["overall_height_mm"] = body["overall_height_mm"]?.DeepClone(),
            ["standoff_height_mm"] = body["transform"]?["standoff_height_mm"]?.DeepClone()
        };
        if (PadBounds(footprint) is { } pads)
        {
            var p = pads.Select(value => value!.GetValue<double>()).ToArray();
            result["body_center_minus_pad_center_mm"] = new JsonArray(Math.Round((bodyBounds[0] + bodyBounds[2] - p[0] - p[2]) / 2, 4), Math.Round((bodyBounds[1] + bodyBounds[3] - p[1] - p[3]) / 2, 4));
        }
        if (footprint["courtyard_bounds_mm"] is JsonArray courtyard && courtyard.Count == 4)
        {
            var c = courtyard.Select(value => value!.GetValue<double>()).ToArray();
            result["courtyard_fit_mm"] = Math.Round(Math.Abs((bodyBounds[2] - bodyBounds[0]) - (c[2] - c[0])) + Math.Abs((bodyBounds[3] - bodyBounds[1]) - (c[3] - c[1])), 4);
            result["overhang_beyond_courtyard_mm"] = new JsonObject
            {
                ["left"] = Math.Round(Math.Max(0, c[0] - bodyBounds[0]), 4),
                ["bottom"] = Math.Round(Math.Max(0, c[1] - bodyBounds[1]), 4),
                ["right"] = Math.Round(Math.Max(0, bodyBounds[2] - c[2]), 4),
                ["top"] = Math.Round(Math.Max(0, bodyBounds[3] - c[3]), 4)
            };
        }
        return result;
    }
}
