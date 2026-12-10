using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Altium-free planner for <c>design.draftsman.drawing.plan/apply</c>: compares a desired drawing spec (pages of typed
/// items) with the typed readback of a PcbDwf and lists the operations that make the document carry it. Items are
/// matched by page, kind and occurrence (the n-th item of that kind on that page); items the spec does not name are
/// left alone; removal is explicit only: a page's <c>remove</c> list names items by their readback id and kind, and the
/// spec then pins the document by <c>if_hash</c> (its native_sha256). A stale hash or a missing id refuses the whole plan.
/// A field the spec omits is not managed. Positions and sizes are page millimetres (Altium's own page
/// frame, 3 decimals); a difference below 0.001 mm is equal.
/// </summary>
public static class DraftsmanDrawingCore
{
    public const string SpecSchema = "org.etch.draftsman-drawing";
    public const string PlanSchema = "org.etch.draftsman-drawing-plan";
    public const string Version = "1.0.0";

    /// <summary>Kinds and the sides each accepts (empty: no side).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Kinds = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["assembly-view"] = ["top", "bottom", "left", "right", "front", "back"],
        ["fabrication-view"] = ["top", "bottom"],
        ["bom"] = ["all", "top", "bottom"],
        ["note"] = [],
        ["drill-table"] = [],
        ["drill-view"] = [],
        ["layer-stack-legend"] = [],
        ["transmission-line-table"] = [],
        ["wiring-list"] = [],
        ["connection-table"] = [],
        ["table"] = [],
        ["realistic-view"] = ["top", "bottom"],
        ["projection-view"] = ["top", "bottom", "left", "right", "front", "back", "isotop", "isobottom", "isofront", "isoback"],
        ["component-view"] = [],
        ["detail-view"] = [],
        ["section-view"] = [],
        ["linear-dimension"] = [],
        ["ordinate-dimension"] = [],
        ["radial-dimension"] = [],
        ["angular-dimension"] = [],
        ["center-mark"] = [],
        ["datum-feature"] = [],
        ["surface-finish"] = [],
        ["callout"] = [],
        ["fcf"] = [],
    };

    /// <summary>Annotation kinds: placed at a page point (their target anchor; for a linear dimension the dimension-line
    /// reference point between two page-point anchors) and sized by Altium from their style, so size_mm is not managed.</summary>
    public static readonly IReadOnlyCollection<string> Annotations = ["linear-dimension", "ordinate-dimension", "radial-dimension", "angular-dimension", "center-mark", "datum-feature", "surface-finish", "callout", "fcf"];

    /// <summary>Feature control frame symbols (Altium's ControlFrameSymbol, in its order) by their spec names.</summary>
    public static readonly IReadOnlyList<(string Name, string Altium)> FcfSymbols =
    [
        ("straightness", "Straightness"), ("flatness", "Flatness"), ("circularity", "CircularityRoundness"), ("cylindricity", "Cylindricity"),
        ("profile-of-a-line", "ProfileOfALine"), ("profile-of-a-surface", "ProfileOfASurface"), ("angularity", "Angularity"),
        ("perpendicularity", "Perpendicularity"), ("parallelism", "Parallelism"), ("position", "Position"), ("concentricity", "Concentricity"),
        ("symmetry", "Symmetry"), ("circular-runout", "CircularRunout"), ("total-runout", "TotalRunout"),
    ];

    private static readonly string[] FcfRowFields = ["symbol", "tolerance", "datum1", "datum2", "datum3"];



    /// <summary>Kinds the readback still reports but the planner does not place (Altium 26.12, live 2026-12-09): the
    /// placed item does not give a drawing that saves, renders and exports cleanly through the typed route.</summary>
    public static readonly IReadOnlyDictionary<string, (string Code, string Reason)> NotOffered = new Dictionary<string, (string, string)>
    {
        ["realistic-view"] = ("DRAFTSMAN_VIEW_KIND_UNSUPPORTED", "a realistic-view is not placed by this route: Altium reports an error for it after the save."),
        ["projection-view"] = ("DRAFTSMAN_VIEW_KIND_UNSUPPORTED", "a projection-view is not placed by this route: its projection is not computed, so the drawing does not save."),
        ["wiring-list"] = ("DRAFTSMAN_VIEW_KIND_UNSUPPORTED", "a wiring-list is not placed by this route: Altium raises a blocking Error dialog when the drawing updates from the board."),
        ["connection-table"] = ("DRAFTSMAN_VIEW_KIND_UNSUPPORTED", "a connection-table is not placed by this route: Altium raises a blocking Error dialog when the drawing updates from the board."),
    };

    /// <summary>Draftsman view kinds Altium 26.12 has that this route does not place yet. Their public classes do have the
    /// (document, board) constructor; what is missing is a live proof, so they are refused by name with the same code
    /// instead of an unknown-kind error.</summary>
    public static readonly IReadOnlyDictionary<string, (string Code, string Reason)> NoConstructor = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        ["region-view"] = ("DRAFTSMAN_VIEW_KIND_UNSUPPORTED", "a region-view is not placed by this route yet: it shows a board region of a rigid-flex board, and no such board has proved it live."),
    };

    /// <summary>Board view kinds a detail-view or section-view may take as its source (Altium's own creators pick a
    /// placed board view on the same sheet).</summary>
    public static readonly IReadOnlyCollection<string> SourceKinds = ["assembly-view", "fabrication-view"];

    /// <summary>Section view cutting line directions (Altium's BoardSectionPositioningMode) by their spec names.</summary>
    public static readonly IReadOnlyCollection<string> SectionOrientations = ["horizontal", "vertical"];

    /// <summary>A linear dimension's start_mm/end_mm snap to the closest point snap (outline vertex, pad or hole centre)
    /// of a board view within this distance; the readback reports the snapped points, and the planner treats points
    /// within this distance as the same, so a re-plan after a snap is a no-op.</summary>
    public const double SnapDistanceMm = 0.5;

    private static readonly string[] ItemFields = ["kind", "side", "at_mm", "size_mm", "width_mm", "lines", "rows", "designator", "label", "start_mm", "end_mm", "origin_mm", "points_mm", "target_mm", "value", "line1_mm", "line2_mm", "text", "source", "center_mm", "radius_mm", "orientation", "offset_mm"];

    /// <summary>Validates the spec and returns its canonical form (fields in a fixed order, numbers rounded).</summary>
    public static JsonObject Normalize(JsonObject spec)
    {
        Only(spec, "desired", "schema", "version", "pages", "if_hash");
        if (Text(spec["schema"]) != SpecSchema || Text(spec["version"]) != Version)
            throw Invalid($"desired.schema must be {SpecSchema} and desired.version {Version}.");
        if (spec["pages"] is not JsonArray pages || pages.Count == 0 || pages.Count > 64)
            throw Invalid("desired.pages must list 1..64 pages.");
        var outPages = new JsonArray();
        var removing = false;
        for (var p = 0; p < pages.Count; p++)
        {
            var page = pages[p] as JsonObject ?? throw Invalid($"desired.pages[{p}] must be an object.");
            Only(page, $"desired.pages[{p}]", "items", "sheet_template", "remove");
            string? template = null;
            if (page["sheet_template"] is not null)
            {
                template = Text(page["sheet_template"]);
                if (template is not { Length: > 7 and <= 260 } || !template.EndsWith(".DwsDot", StringComparison.OrdinalIgnoreCase) || !(template.Length > 2 && template[1] == ':' && template[2] == '\\'))
                    throw Invalid($"desired.pages[{p}].sheet_template is an absolute Windows path of a Draftsman sheet template (*.DwsDot) on the Altium host.");
            }
            var items = page["items"] as JsonArray ?? new JsonArray();
            if (items.Count > 256)
                throw Invalid($"desired.pages[{p}].items lists more than 256 items.");
            var outItems = new JsonArray();
            for (var i = 0; i < items.Count; i++)
            {
                var where = $"desired.pages[{p}].items[{i}]";
                var item = items[i] as JsonObject ?? throw Invalid(where + " must be an object.");
                Only(item, where, ItemFields);
                var kind = Text(item["kind"]) ?? throw Invalid(where + ".kind is required.");
                if (NoConstructor.TryGetValue(kind, out var noConstructor))
                    throw new DraftsmanDrawingRefusal(noConstructor.Code, $"{where}: {noConstructor.Reason}");
                if (!Kinds.TryGetValue(kind, out var sides))
                    throw Invalid($"{where}.kind '{kind}' is not one of {string.Join(", ", Kinds.Keys)}.");
                if (NotOffered.TryGetValue(kind, out var notOffered))
                    throw new DraftsmanDrawingRefusal(notOffered.Code, $"{where}: {notOffered.Reason}");
                var row = new JsonObject { ["kind"] = kind };
                if (item["side"] is not null)
                {
                    var side = Text(item["side"])?.ToLowerInvariant();
                    if (side is null || !sides.Contains(side))
                        throw Invalid($"{where}.side must be one of [{string.Join(", ", sides)}] for {kind}.");
                    row["side"] = side;
                }
                if (item["at_mm"] is not null)
                    row["at_mm"] = Pair(item["at_mm"], where + ".at_mm", allowNegative: true);
                if (item["size_mm"] is not null)
                {
                    // A note sizes itself from its width and lines; Altium keeps no frame for it.
                    if (kind == "note")
                        throw Invalid(where + ".size_mm is not managed for a note; use width_mm.");
                    if (Annotations.Contains(kind))
                        throw Invalid($"{where}.size_mm is not managed for a {kind}; Altium sizes it from its style.");
                    // A table's frame is the sum of its column widths and text row heights (TableItemRenderer).
                    if (kind == "table")
                        throw Invalid(where + ".size_mm is not managed for a table; Altium sizes it from its cells.");
                    row["size_mm"] = Pair(item["size_mm"], where + ".size_mm", allowNegative: false);
                }
                if (item["width_mm"] is not null)
                {
                    if (kind != "note" || item["width_mm"] is not JsonValue widthValue || !widthValue.TryGetValue<double>(out var width) || !double.IsFinite(width) || width <= 0 || width > 10_000)
                        throw Invalid(where + ".width_mm is a positive width in mm, for a note only.");
                    row["width_mm"] = Math.Round(width, 3);
                }
                if (item["lines"] is not null)
                {
                    if (kind != "note" || item["lines"] is not JsonArray lines || lines.Count > 64 || lines.Any(line => Text(line) is null))
                        throw Invalid(where + ".lines is a list of up to 64 strings, for a note only.");
                    row["lines"] = new JsonArray(lines.Select(line => (JsonNode?)JsonValue.Create(Text(line))).ToArray());
                }
                if (kind == "fcf")
                {
                    // A feature control frame is a stack of 1..8 rows: symbol, tolerance and up to three datum references.
                    if (item["rows"] is not JsonArray frameRows || frameRows.Count is 0 or > 8)
                        throw Invalid(where + ".rows of an fcf lists 1..8 rows {symbol, tolerance, datum1?, datum2?, datum3?}.");
                    var outRows = new JsonArray();
                    for (var k = 0; k < frameRows.Count; k++)
                    {
                        var rowWhere = $"{where}.rows[{k}]";
                        var frameRow = frameRows[k] as JsonObject ?? throw Invalid(rowWhere + " must be an object.");
                        Only(frameRow, rowWhere, FcfRowFields);
                        var symbol = Text(frameRow["symbol"]);
                        if (symbol is null || !FcfSymbols.Any(entry => entry.Name == symbol))
                            throw Invalid($"{rowWhere}.symbol must be one of {string.Join(", ", FcfSymbols.Select(entry => entry.Name))}.");
                        if (Text(frameRow["tolerance"]) is not { Length: > 0 and <= 32 } tolerance)
                            throw Invalid(rowWhere + ".tolerance is required: 1..32 characters, for example \"0.1\".");
                        var outRow = new JsonObject { ["symbol"] = symbol, ["tolerance"] = tolerance };
                        foreach (var datum in FcfRowFields.Skip(2))
                        {
                            if (frameRow[datum] is not null && Text(frameRow[datum]) is not { Length: <= 8 })
                                throw Invalid($"{rowWhere}.{datum} is a datum reference of up to 8 characters.");
                            outRow[datum] = Text(frameRow[datum]) ?? "";
                        }
                        outRows.Add(outRow);
                    }
                    row["rows"] = outRows;
                }
                else if (item["rows"] is not null || kind == "table")
                {
                    // DRAFT-TABLE-EMPTY: a table without content places an empty one-cell box, so a table needs its rows.
                    var width = item["rows"] is JsonArray { Count: > 0 } first && first[0] is JsonArray head ? head.Count : -1;
                    if (kind != "table" || item["rows"] is not JsonArray rows || rows.Count is 0 or > 64 || width is < 1 or > 32
                        || rows.Any(cells => cells is not JsonArray list || list.Count != width || list.Any(cell => Text(cell) is not { Length: <= 256 })))
                        throw Invalid(where + ".rows is required for a table and only there: 1..64 rows of the same 1..32 cells, each a string of up to 256 characters.");
                    row["rows"] = new JsonArray(rows.Select(cells => (JsonNode?)new JsonArray(cells!.AsArray().Select(cell => (JsonNode?)JsonValue.Create(Text(cell))).ToArray())).ToArray());
                }
                if (item["designator"] is not null || kind == "component-view")
                {
                    if (kind != "component-view" || Text(item["designator"]) is not { Length: > 0 and <= 64 } designator)
                        throw Invalid(where + ".designator is required for a component-view (1..64 characters) and only there.");
                    row["designator"] = designator;
                }
                if (item["label"] is not null)
                {
                    if (kind is not ("datum-feature" or "surface-finish") || Text(item["label"]) is not { Length: <= 64 } label)
                        throw Invalid(where + ".label is a string of up to 64 characters, for a datum-feature or surface-finish only.");
                    row["label"] = label;
                }
                if (kind == "linear-dimension" || item["start_mm"] is not null || item["end_mm"] is not null)
                {
                    if (kind != "linear-dimension" || item["start_mm"] is null || item["end_mm"] is null)
                        throw Invalid(where + ".start_mm and .end_mm are both required for a linear-dimension and only there.");
                    row["start_mm"] = Pair(item["start_mm"], where + ".start_mm", allowNegative: true);
                    row["end_mm"] = Pair(item["end_mm"], where + ".end_mm", allowNegative: true);
                }
                if (kind == "ordinate-dimension" || item["origin_mm"] is not null || item["points_mm"] is not null)
                {
                    if (kind != "ordinate-dimension" || item["origin_mm"] is null || item["points_mm"] is not JsonArray points || points.Count is 0 or > 64)
                        throw Invalid(where + ".origin_mm and .points_mm (1..64 [x, y] points) are both required for an ordinate-dimension and only there.");
                    var origin = Pair(item["origin_mm"], where + ".origin_mm", allowNegative: true);
                    var list = new JsonArray();
                    for (var k = 0; k < points.Count; k++)
                    {
                        var point = Pair(points[k], $"{where}.points_mm[{k}]", allowNegative: true);
                        if (JsonNode.DeepEquals(point, origin) || list.Any(seen => JsonNode.DeepEquals(seen, point)))
                            throw Invalid($"{where}.points_mm[{k}] repeats the origin or another point.");
                        list.Add(point);
                    }
                    // Altium keeps the zero line on a 45-degree direction from the origin; the text line runs through at_mm.
                    if (row["at_mm"] is JsonArray text)
                    {
                        var dx = Math.Abs(text[0]!.GetValue<double>() - origin[0]!.GetValue<double>());
                        var dy = Math.Abs(text[1]!.GetValue<double>() - origin[1]!.GetValue<double>());
                        if (dx > 0.001 && dy > 0.001 && Math.Abs(dx - dy) > 0.001)
                            throw Invalid(where + ".at_mm of an ordinate-dimension lies on a horizontal, vertical or 45-degree line from origin_mm.");
                    }
                    row["origin_mm"] = origin;
                    row["points_mm"] = list;
                }
                if (kind is "callout" or "fcf")
                {
                    // The leader runs from the target to the text point (callout tag, frame), so both are required.
                    if (item["target_mm"] is null || row["at_mm"] is null)
                        throw Invalid($"{where}.target_mm (the leader's arrow point) and .at_mm (the {(kind == "fcf" ? "frame" : "tag")} point) are required for a {kind}.");
                    row["target_mm"] = Pair(item["target_mm"], where + ".target_mm", allowNegative: true);
                }
                if (kind == "callout" || item["text"] is not null)
                {
                    if (kind != "callout" || Text(item["text"]) is not { Length: > 0 and <= 256 } calloutText)
                        throw Invalid(where + ".text is required for a callout (1..256 characters) and only there.");
                    row["text"] = calloutText;
                }
                if (kind == "radial-dimension" || (item["target_mm"] is not null && kind is not ("callout" or "fcf")) || item["value"] is not null)
                {
                    // Altium collapses a leader shorter than 1.5 snap distances, so the text point is required.
                    if (kind != "radial-dimension" || item["target_mm"] is null || row["at_mm"] is null)
                        throw Invalid(where + ".target_mm (a point on a hole, round pad or arc edge) and .at_mm (the text point) are required for a radial-dimension, and target_mm only there.");
                    var mode = item["value"] is null ? "radius" : Text(item["value"]);
                    if (mode is not ("radius" or "diameter"))
                        throw Invalid(where + ".value of a radial-dimension is \"radius\" or \"diameter\".");
                    row["target_mm"] = Pair(item["target_mm"], where + ".target_mm", allowNegative: true);
                    row["value"] = mode;
                }
                if (kind == "angular-dimension" || item["line1_mm"] is not null || item["line2_mm"] is not null)
                {
                    // Altium measures the sector between the two lines that holds the text point, so all three are required.
                    if (kind != "angular-dimension" || item["line1_mm"] is null || item["line2_mm"] is null || row["at_mm"] is null)
                        throw Invalid(where + ".line1_mm and .line2_mm (points on two board-view lines) and .at_mm (the text point) are required for an angular-dimension, and line1_mm/line2_mm only there.");
                    var line1 = Pair(item["line1_mm"], where + ".line1_mm", allowNegative: true);
                    var line2 = Pair(item["line2_mm"], where + ".line2_mm", allowNegative: true);
                    if (JsonNode.DeepEquals(line1, line2))
                        throw Invalid(where + ".line2_mm of an angular-dimension repeats line1_mm; pick a point on a second line.");
                    row["line1_mm"] = line1;
                    row["line2_mm"] = line2;
                }
                if (kind is "detail-view" or "section-view" || item["source"] is not null)
                {
                    // A detail or section view shows part of a placed board view: its source is that view's readback id.
                    if (kind is not ("detail-view" or "section-view") || item["source"] is not JsonValue sourceValue || sourceValue.GetValueKind() != System.Text.Json.JsonValueKind.Number
                        || !sourceValue.TryGetValue<int>(out var sourceId) || sourceId < 0)
                        throw Invalid(where + ".source is required for a detail-view or section-view and only there: the readback id of a placed assembly-view or fabrication-view on the same page.");
                    row["source"] = sourceId;
                }
                if (kind == "detail-view" || item["center_mm"] is not null || item["radius_mm"] is not null)
                {
                    // The magnified area: a circle around a page point inside the source view, its radius in page mm.
                    if (kind != "detail-view" || item["center_mm"] is null || item["radius_mm"] is not JsonValue radiusValue || radiusValue.GetValueKind() != System.Text.Json.JsonValueKind.Number
                        || !radiusValue.TryGetValue<double>(out var radius) || !double.IsFinite(radius) || radius <= 0 || radius > 10_000)
                        throw Invalid(where + ".center_mm (a page point inside the source view) and .radius_mm (a positive page distance) are required for a detail-view and only there.");
                    row["center_mm"] = Pair(item["center_mm"], where + ".center_mm", allowNegative: true);
                    row["radius_mm"] = Math.Round(radius, 3);
                }
                if (kind == "section-view" || item["orientation"] is not null)
                {
                    var orientation = Text(item["orientation"])?.ToLowerInvariant();
                    if (kind != "section-view" || orientation is null || !SectionOrientations.Contains(orientation))
                        throw Invalid(where + ".orientation is required for a section-view and only there: \"horizontal\" or \"vertical\" (the cutting line).");
                    row["orientation"] = orientation;
                }
                if (item["offset_mm"] is not null)
                {
                    // The cutting line's page distance from the source view's centre line (signed).
                    if (kind != "section-view" || item["offset_mm"] is not JsonValue offsetValue || offsetValue.GetValueKind() != System.Text.Json.JsonValueKind.Number
                        || !offsetValue.TryGetValue<double>(out var offset) || !double.IsFinite(offset) || Math.Abs(offset) > 10_000)
                        throw Invalid(where + ".offset_mm is a signed page distance in mm, for a section-view only.");
                    row["offset_mm"] = Math.Round(offset, 3);
                }
                outItems.Add(row);
            }
            var outPage = new JsonObject();
            if (template is not null)
                outPage["sheet_template"] = template;
            outPage["items"] = outItems;
            if (page["remove"] is not null)
            {
                outPage["remove"] = Removals(page["remove"], $"desired.pages[{p}].remove");
                removing = true;
            }
            outPages.Add(outPage);
        }
        var ifHash = spec["if_hash"] is null ? null : Text(spec["if_hash"]);
        if (spec["if_hash"] is not null && (ifHash is not { Length: 71 } || !ifHash.StartsWith("sha256:", StringComparison.Ordinal) || !ifHash[7..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw Invalid("desired.if_hash is the drawing's native_sha256 as a plan reports it: \"sha256:\" and 64 lower-case hex digits.");
        if (removing != (ifHash is not null))
            throw Invalid(removing ? "desired.if_hash is required when a page lists remove: removal by id holds only for the document state it was read from." : "desired.if_hash is only for a spec that removes items.");
        var normalized = new JsonObject { ["schema"] = SpecSchema, ["version"] = Version, ["pages"] = outPages };
        if (ifHash is not null)
            normalized["if_hash"] = ifHash;
        return normalized;
    }

    /// <summary>The spec an apply converges to: the normalized spec without its remove lists and if_hash. After a removal
    /// the removed ids are gone and the native hash moved, so the second plan (idempotence check) is this spec; sending
    /// the same remove list again is refused as stale.</summary>
    public static JsonObject Converged(JsonObject normalized)
    {
        var converged = (JsonObject)normalized.DeepClone();
        converged.Remove("if_hash");
        foreach (var page in (converged["pages"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            page.Remove("remove");
        return converged;
    }

    /// <summary>A page's remove list: 1..256 distinct {id, kind} of items as the readback reports them.</summary>
    private static JsonArray Removals(JsonNode? node, string where)
    {
        if (node is not JsonArray list || list.Count == 0 || list.Count > 256)
            throw Invalid(where + " lists 1..256 items {id, kind} to remove, by their readback id.");
        var result = new JsonArray();
        var ids = new HashSet<int>();
        for (var r = 0; r < list.Count; r++)
        {
            var entry = list[r] as JsonObject ?? throw Invalid($"{where}[{r}] must be an object {{id, kind}}.");
            Only(entry, $"{where}[{r}]", "id", "kind");
            if (entry["id"] is not JsonValue idValue || !idValue.TryGetValue<int>(out var id) || id < 0)
                throw Invalid($"{where}[{r}].id is the item's readback id (an integer).");
            if (Text(entry["kind"]) is not { } kind || !Kinds.ContainsKey(kind))
                throw Invalid($"{where}[{r}].kind is required and one of {string.Join(", ", Kinds.Keys)}.");
            if (!ids.Add(id))
                throw Invalid($"{where}[{r}].id {id} is listed twice.");
            result.Add(new JsonObject { ["id"] = id, ["kind"] = kind });
        }
        return result;
    }

    /// <summary>The plan. <paramref name="observed"/> is the typed readback ({source_pcb, pages: [{items: [{id, kind,
    /// side?, at_mm, size_mm, lines?}]}]}) or null for a document that does not exist yet.</summary>
    public static JsonObject Plan(string path, JsonObject desired, string desiredHash, string? nativeSha256, JsonObject? observed, string? projectPath, string? pcbPath)
    {
        var operations = new JsonArray();
        var ifHash = Text(desired["if_hash"]);
        if (ifHash is not null && !string.Equals(ifHash, nativeSha256, StringComparison.Ordinal))
            throw new DraftsmanDrawingRefusal("DRAFTSMAN_DRAWING_IF_HASH_STALE", $"desired.if_hash {ifHash} is not the drawing's native_sha256 {nativeSha256 ?? "(no document)"}; read it again before removing items.");
        if (observed is null)
            operations.Add(new JsonObject { ["op"] = "create_document", ["project_path"] = projectPath, ["pcb_path"] = pcbPath });
        var source = Text(observed?["source_pcb"]);
        if (pcbPath is not null && !string.Equals(source, pcbPath, StringComparison.OrdinalIgnoreCase))
            operations.Add(new JsonObject { ["op"] = "bind_source", ["pcb_path"] = pcbPath });
        var observedPages = observed?["pages"] as JsonArray ?? new JsonArray();
        var removals = new JsonArray();
        var desiredPages = desired["pages"]!.AsArray();
        for (var p = observedPages.Count; p < desiredPages.Count; p++)
            operations.Add(new JsonObject { ["op"] = "add_page", ["page"] = p + 1 });
        for (var p = 0; p < desiredPages.Count; p++)
        {
            var have = (observedPages.Count > p ? observedPages[p]?["items"] as JsonArray : null) ?? new JsonArray();
            var removed = new HashSet<int>();
            foreach (var entry in (desiredPages[p]!["remove"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var id = entry["id"]!.GetValue<int>();
                var kind = entry["kind"]!.GetValue<string>();
                var found = have.OfType<JsonObject>().FirstOrDefault(item => item["id"] is JsonValue value && value.TryGetValue<int>(out var haveId) && haveId == id)
                    ?? throw new DraftsmanDrawingRefusal("DRAFTSMAN_ITEM_NOT_FOUND", $"desired.pages[{p}].remove: page {p + 1} has no item with id {id}; nothing is removed.");
                if (Text(found["kind"]) != kind)
                    throw new DraftsmanDrawingRefusal("DRAFTSMAN_REMOVE_KIND_MISMATCH", $"desired.pages[{p}].remove: item {id} on page {p + 1} is a {Text(found["kind"])}, not a {kind}; nothing is removed.");
                removed.Add(id);
                removals.Add(new JsonObject { ["op"] = "remove_item", ["page"] = p + 1, ["kind"] = kind, ["id"] = id });
            }
            // A removed item no longer counts for kind/occurrence matching.
            if (removed.Count > 0)
                have = new JsonArray(have.OfType<JsonObject>().Where(item => !(item["id"] is JsonValue value && value.TryGetValue<int>(out var haveId) && removed.Contains(haveId))).Select(item => (JsonNode?)item.DeepClone()).ToArray());
            if (Text(desiredPages[p]!["sheet_template"]) is { } template
                && !string.Equals(template, observedPages.Count > p ? Text(observedPages[p]?["sheet_template"]) : null, StringComparison.OrdinalIgnoreCase))
                operations.Add(new JsonObject { ["op"] = "set_sheet_template", ["page"] = p + 1, ["template"] = template });
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var want in desiredPages[p]!["items"]!.AsArray().OfType<JsonObject>())
            {
                var kind = want["kind"]!.GetValue<string>();
                if (want["source"] is JsonValue wantSource)
                {
                    var sourceId = wantSource.GetValue<int>();
                    if (!have.OfType<JsonObject>().Any(item => item["id"] is JsonValue value && value.TryGetValue<int>(out var haveId) && haveId == sourceId && SourceKinds.Contains(Text(item["kind"]) ?? "")))
                        throw new DraftsmanDrawingRefusal("DRAFTSMAN_SOURCE_VIEW_MISSING", $"desired.pages[{p}]: the {kind}'s source {sourceId} is not a placed {string.Join(" or ", SourceKinds)} on page {p + 1} that this plan keeps; place the source view first and use its readback id.");
                }
                var occurrence = seen[kind] = seen.GetValueOrDefault(kind) + 1;
                var match = have.OfType<JsonObject>().Where(item => Text(item["kind"]) == kind).Skip(occurrence - 1).FirstOrDefault();
                if (match is null)
                {
                    var add = new JsonObject { ["op"] = "add_item", ["page"] = p + 1, ["kind"] = kind, ["occurrence"] = occurrence };
                    foreach (var field in ItemFields.Skip(1))
                        if (want[field] is not null)
                            add[field] = want[field]!.DeepClone();
                    operations.Add(add);
                    continue;
                }
                var set = new JsonObject();
                foreach (var field in ItemFields.Skip(1))
                    if (want[field] is not null && !Same(field, want[field]!, match[field], kind))
                        set[field] = want[field]!.DeepClone();
                // Altium keeps a dimension's text point as an offset from its end anchor: moving an end moves the text,
                // so a re-anchored dimension carries its page point again.
                if (kind == "linear-dimension" && (set["start_mm"] is not null || set["end_mm"] is not null) && set["at_mm"] is null && want["at_mm"] is not null)
                    set["at_mm"] = want["at_mm"]!.DeepClone();
                // An ordinate's text line is a length along its zero line from the origin: a moved origin carries it again.
                if (kind == "ordinate-dimension" && set["origin_mm"] is not null && set["at_mm"] is null && want["at_mm"] is not null)
                    set["at_mm"] = want["at_mm"]!.DeepClone();
                // An angular dimension's text point is an offset from the lines' intersection: a moved line carries it again.
                if (kind == "angular-dimension" && (set["line1_mm"] is not null || set["line2_mm"] is not null) && set["at_mm"] is null && want["at_mm"] is not null)
                    set["at_mm"] = want["at_mm"]!.DeepClone();
                // A callout's leader and a frame's shift are offsets from the target: a moved target carries the text point again.
                if (kind is "callout" or "fcf" && set["target_mm"] is not null && set["at_mm"] is null && want["at_mm"] is not null)
                    set["at_mm"] = want["at_mm"]!.DeepClone();
                if (set.Count > 0)
                    operations.Add(new JsonObject { ["op"] = "update_item", ["page"] = p + 1, ["kind"] = kind, ["occurrence"] = occurrence, ["id"] = match["id"]!.DeepClone(), ["set"] = set });
            }
        }
        // Removals run first (before any add on the page), so a removed item never holds a slot an added item needs.
        var insertAt = operations.TakeWhile(value => Text(value!["op"]) is "create_document" or "bind_source" or "add_page" or "set_sheet_template").Count();
        foreach (var removal in removals.ToArray())
        {
            removals.Remove(removal);
            operations.Insert(insertAt++, removal);
        }
        var summary = new JsonObject
        {
            ["operation_count"] = operations.Count,
            ["creates"] = operations.Count(value => Text(value!["op"]) is "create_document" or "add_page" or "add_item"),
            ["updates"] = operations.Count(value => Text(value!["op"]) is "update_item" or "bind_source" or "set_sheet_template"),
        };
        if (operations.Any(value => Text(value!["op"]) == "remove_item"))
            summary["removes"] = operations.Count(value => Text(value!["op"]) == "remove_item");
        var plan = new JsonObject
        {
            ["schema"] = PlanSchema,
            ["version"] = Version,
            ["path"] = path,
            ["desired_hash"] = desiredHash,
            ["native_sha256"] = nativeSha256,
            ["source_pcb_path"] = pcbPath ?? source,
            ["operations"] = operations,
            ["observed"] = observed?.DeepClone(),
            ["summary"] = summary,
        };
        plan["content_hash"] = ProviderDocuments.QualifiedHash(plan);
        return plan;
    }

    private static bool Same(string field, JsonNode want, JsonNode? have, string kind)
    {
        if (have is null)
            return false;
        if (field == "points_mm")
            return have is JsonArray points && points.Count == want.AsArray().Count && points.Zip(want.AsArray()).All(pair => Same("start_mm", pair.Second!, pair.First, kind));
        // Snapping moves an ordinate's origin, and with it the text line, by up to the snap distance.
        if (field is "origin_mm" or "target_mm" or "line1_mm" or "line2_mm" || (field == "at_mm" && kind == "ordinate-dimension"))
            return Same("start_mm", want, have, kind);
        if (field == "center_mm")
            return have is JsonArray center && center.Count == 2 && Math.Abs(center[0]!.GetValue<double>() - want[0]!.GetValue<double>()) <= 0.001 && Math.Abs(center[1]!.GetValue<double>() - want[1]!.GetValue<double>()) <= 0.001;
        if (field is "radius_mm" or "offset_mm")
            return have is JsonValue distance && distance.TryGetValue<double>(out var length) && Math.Abs(length - want.GetValue<double>()) <= 0.001;
        if (field == "width_mm")
            return have is JsonValue value && value.TryGetValue<double>(out var number) && Math.Abs(number - want.GetValue<double>()) < 0.001;
        if (field is "start_mm" or "end_mm")
            return have is JsonArray end && end.Count == 2 && Math.Abs(end[0]!.GetValue<double>() - want[0]!.GetValue<double>()) <= SnapDistanceMm && Math.Abs(end[1]!.GetValue<double>() - want[1]!.GetValue<double>()) <= SnapDistanceMm;
        if (field is "at_mm" or "size_mm")
            return have is JsonArray pair && pair.Count == 2 && Math.Abs(pair[0]!.GetValue<double>() - want[0]!.GetValue<double>()) < 0.001 && Math.Abs(pair[1]!.GetValue<double>() - want[1]!.GetValue<double>()) < 0.001;
        if (field == "side")
            return string.Equals(Text(have), Text(want), StringComparison.OrdinalIgnoreCase);
        return JsonNode.DeepEquals(want, have);
    }

    private static JsonArray Pair(JsonNode? value, string where, bool allowNegative)
    {
        if (value is not JsonArray pair || pair.Count != 2 || pair.Any(number => number is not JsonValue v || !v.TryGetValue<double>(out var d) || double.IsNaN(d) || double.IsInfinity(d) || (!allowNegative && d <= 0) || Math.Abs(d) > 10_000))
            throw Invalid(where + (allowNegative ? " is [x, y] in mm." : " is [width, height] in mm, both positive."));
        return new JsonArray(pair.Select(number => (JsonNode?)JsonValue.Create(Math.Round(number!.GetValue<double>(), 3))).ToArray());
    }

    private static void Only(JsonObject value, string where, params string[] allowed)
    {
        foreach (var (name, _) in value)
            if (!allowed.Contains(name, StringComparer.Ordinal))
                throw Invalid($"{where} has an unknown field '{name}'.");
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static InvalidDataException Invalid(string message) => new(message);
}

/// <summary>A valid spec the typed route refuses on purpose, with its own error code.</summary>
public sealed class DraftsmanDrawingRefusal(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
