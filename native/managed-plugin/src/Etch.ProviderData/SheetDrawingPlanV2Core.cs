using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>
/// Altium-free 0.2.0 book validation. This is the shared CLI/plugin boundary;
/// it never treats structural validation as proof of native connectivity.
/// </summary>
public static class SheetDrawingPlanV2Core
{
    private static readonly Regex QualifiedPin = new(@"^sheet:([^:\s]+)::([A-Za-z][A-Za-z0-9_]*\.[A-Za-z0-9_]+)$", RegexOptions.CultureInvariant);
    private static readonly Regex LocalPin = new(@"^[A-Za-z][A-Za-z0-9_]*\.[A-Za-z0-9_]+$", RegexOptions.CultureInvariant);
    private static readonly Regex Range = new(@"^([A-Za-z][A-Za-z0-9_]*)\[(\d+)\.\.(\d+)\]$", RegexOptions.CultureInvariant);
    private static readonly Regex Hash = new(@"^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> LegacyKinds = ["symbol", "wire", "junction", "net_label", "power_port", "port", "no_erc", "text"];
    private static readonly HashSet<string> NewKinds = ["sheet_symbol", "bus", "bus_entry", "harness_connector", "signal_harness", "net_class_directive", "differential_pair_directive"];
    private static readonly HashSet<string> IoTypes = ["input", "output", "bidirectional", "unspecified"];
    private static readonly HashSet<string> Sides = ["left", "right", "top", "bottom"];
    private const long Grid = SheetDrawingPlanCore.Grid;

    private sealed record Sheet(string Id, string PageKey, string DocName, JsonObject Options, JsonArray Objects, JsonArray Provisionals);
    private sealed record Entry(string Name, string IoType, string? HarnessType);

    public static JsonObject Validate(JsonObject plan, JsonObject? publication = null, string? libraryPath = null, JsonObject? schlibBundle = null)
    {
        var violations = new JsonArray();
        void Add(string code, string message, string? sheet = null, string? id = null)
        {
            var row = new JsonObject { ["code"] = code, ["message"] = message };
            if (sheet is not null)
                row["sheet"] = sheet;
            if (id is not null)
                row["object_id"] = id;
            violations.Add(row);
        }

        Closed(plan, ["schema", "version", "project", "sheet", "objects", "children", "apply_order", "harness_definitions", "provisional", "expected_netlist", "bindings"], "plan", Add);
        if (Text(plan, "schema") != SheetDrawingPlanCore.Schema || !SheetDrawingPlanCore.IsBookVersion(Text(plan, "version")))
            Add("SCHEMA", "Expected org.etch.sheet-drawing-plan version 0.2.0 or 0.3.0.");
        if (Text(plan, "version") == SheetDrawingPlanCore.StrictBookVersion)
            foreach (var (sheet, id) in SheetDrawingPlanCore.DesignatorIds(plan))
                Add("BOOK_ID_IS_DESIGNATOR", $"Book {SheetDrawingPlanCore.StrictBookVersion}: id {id} equals its designator; use an instance-path id (designators are never keys).", sheet, id);
        if (plan["project"] is not JsonObject project || plan["sheet"] is not JsonObject topOptions || plan["objects"] is not JsonArray topObjects)
        {
            Add("SCHEMA", "project, sheet and objects are required with object, object and array types.");
            return Result(plan, violations, 0, 0);
        }
        Closed(project, ["project_ref", "page_key", "doc_name", "project_path"], "project", Add);
        var topKey = Text(project, "page_key");
        var topDoc = Text(project, "doc_name");
        if (string.IsNullOrWhiteSpace(Text(project, "project_ref")) || string.IsNullOrWhiteSpace(topKey) || !SchDoc(topDoc))
            Add("SCHEMA", "project needs nonempty project_ref/page_key and a SchDoc doc_name.");
        var sheets = new List<Sheet> { new("__top__", topKey ?? "", topDoc ?? "", topOptions, topObjects, plan["provisional"] as JsonArray ?? new JsonArray()) };
        var children = plan["children"] as JsonArray;
        if (plan["children"] is not null && children is null)
            Add("SCHEMA", "children must be an array.");
        if (children is not null)
            foreach (var childNode in children)
            {
                if (childNode is not JsonObject child || child["sheet"] is not JsonObject options || child["objects"] is not JsonArray objects)
                {
                    Add("SCHEMA", "Every child needs id, page_key, doc_name, sheet and objects.");
                    continue;
                }
                Closed(child, ["id", "page_key", "doc_name", "sheet", "objects", "provisional"], "child", Add);
                var id = Text(child, "id");
                var page = Text(child, "page_key");
                var doc = Text(child, "doc_name");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(page) || !SchDoc(doc))
                    Add("SCHEMA", "Child id/page_key must be nonempty and doc_name must be a SchDoc.", page);
                if (child["provisional"] is not null && child["provisional"] is not JsonArray)
                    Add("SCHEMA", "Child provisional must be an array.", page);
                sheets.Add(new(id ?? "", page ?? "", doc ?? "", options, objects, child["provisional"] as JsonArray ?? new JsonArray()));
            }
        var pageKeys = sheets.Select(x => x.PageKey).ToArray();
        if (pageKeys.Distinct(StringComparer.Ordinal).Count() != pageKeys.Length || sheets.Select(x => x.DocName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != sheets.Count || sheets.Skip(1).Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != sheets.Count - 1 || sheets.Skip(1).Any(x => x.Id == "__top__"))
        {
            Add("DUPLICATE_SHEET", "Sheet ids, page keys and SchDoc names must each be unique.");
            return Result(plan, violations, sheets.Sum(x => x.Objects.Count), 0);
        }
        var multi = sheets.Count > 1;
        ValidateOrder(plan["apply_order"], pageKeys, multi, Add);
        var definitions = ValidateDefinitions(plan["harness_definitions"], multi, Add);
        ValidateBindings(plan["bindings"], sheets, multi, Add);

        var childrenById = sheets.Skip(1).Where(x => x.Id.Length > 0).GroupBy(x => x.Id, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
        var parentCount = childrenById.Keys.ToDictionary(x => x, _ => 0, StringComparer.Ordinal);
        var edgeMap = sheets.ToDictionary(x => x.Id, _ => new List<string>(), StringComparer.Ordinal);
        var busRanges = new HashSet<string>(StringComparer.Ordinal);
        var expectedNames = (plan["expected_netlist"] as JsonArray)?.OfType<JsonObject>().Select(x => Text(x, "net")).Where(x => x is not null).Select(x => x!).ToHashSet(StringComparer.Ordinal) ?? [];
        var objectCount = 0;
        var provisionalCount = 0;
        // SHEET-PWR1: Altium keeps object UniqueIds unique across a project (and the apply readback joins them
        // case-insensitively), so an id is book-wide: a second page that reuses P1/W1 gets fresh ids on save.
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in sheets)
        {
            objectCount += sheet.Objects.Count;
            ValidateLegacyProjection(plan, sheet, publication, libraryPath, schlibBundle, Add);
            var wires = Vertices(sheet.Objects, "wire");
            var buses = Vertices(sheet.Objects, "bus");
            foreach (var item in sheet.Objects.OfType<JsonObject>())
            {
                var kind = Text(item, "kind");
                var id = Text(item, "id");
                if (kind is null || !(LegacyKinds.Contains(kind) || NewKinds.Contains(kind)))
                {
                    Add("SCHEMA", "Unsupported object kind.", sheet.PageKey, id);
                    continue;
                }
                if (id is not null && !ids.TryAdd(id, sheet.PageKey))
                    Add("DUPLICATE_ID", ids[id] == sheet.PageKey ? "Object id repeats on this sheet."
                        : $"Object id is already used on sheet {ids[id]}; ids are unique across the book (Altium renews a repeated UniqueId on save).", sheet.PageKey, id);
                if (kind == "port")
                {
                    var name = Text(item, "name");
                    if (Text(item, "harness_type") is { } type && !definitions.ContainsKey(type))
                        Add("HARNESS_TYPE_UNRESOLVED", $"Port harness type {type} has no definition.", sheet.PageKey, id);
                    if (Text(item, "harness_type") is not null && Text(item, "io_type") != "unspecified")
                        Add("HARNESS_IO_UNSPECIFIED_REQUIRED", "Altium fixes harness-typed port I/O to Unspecified.", sheet.PageKey, id);
                }
                if (kind == "net_label" && Text(item, "target_kind") == "bus")
                {
                    var range = Text(item, "net");
                    if (range is null || !Range.IsMatch(range))
                        Add("BUS_RANGE_INVALID", "Bus label must be NAME[first..last].", sheet.PageKey, id);
                    else
                        busRanges.Add(range);
                    if (!Point(item["at"], out var at) || !TouchesSegment(at, buses))
                        Add("BUS_LABEL_NOT_ON_BUS", "Bus-range label must sit on a bus segment.", sheet.PageKey, id);
                }
                if (!NewKinds.Contains(kind))
                    continue;
                ValidateNewObject(item, kind, sheet, wires, buses, definitions, expectedNames, Add);
                if (kind == "sheet_symbol")
                {
                    var target = Text(item, "child_sheet");
                    if (target is null || !childrenById.TryGetValue(target, out var child))
                    {
                        Add("CHILD_UNRESOLVED", "sheet_symbol.child_sheet does not name a child.", sheet.PageKey, id);
                        continue;
                    }
                    if (!string.Equals(Text(item, "file_name"), child.DocName, StringComparison.OrdinalIgnoreCase))
                        Add("CHILD_FILE_MISMATCH", "sheet_symbol.file_name differs from child doc_name.", sheet.PageKey, id);
                    parentCount[target]++;
                    edgeMap[sheet.Id].Add(target);
                    var childPorts = child.Objects.OfType<JsonObject>().Where(x => Text(x, "kind") == "port" && Text(x, "name") is not null)
                        .GroupBy(x => Text(x, "name")!, StringComparer.Ordinal)
                        .ToDictionary(x => x.Key, x => new Entry(x.Key, Text(x.First(), "io_type") ?? "", Text(x.First(), "harness_type")), StringComparer.Ordinal);
                    var entryNames = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var entry in (item["entries"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                    {
                        var name = Text(entry, "name");
                        if (name is null || !entryNames.Add(name))
                            Add("SHEET_ENTRY_DUPLICATE", "Sheet-entry names must be unique per symbol.", sheet.PageKey, id);
                        else if (!childPorts.TryGetValue(name, out var port))
                            Add("SHEET_ENTRY_PORT_MISMATCH", $"Child has no port {name}.", sheet.PageKey, id);
                        else if (port.IoType != Text(entry, "io_type") || port.HarnessType != Text(entry, "harness_type"))
                            Add("SHEET_ENTRY_PORT_MISMATCH", $"Entry {name} I/O or harness type differs from child port.", sheet.PageKey, id);
                    }
                    foreach (var portName in childPorts.Keys.Except(entryNames, StringComparer.Ordinal))
                        Add("SHEET_ENTRY_PORT_MISMATCH", $"Child port {portName} has no parent sheet entry.", sheet.PageKey, id);
                }
            }
            provisionalCount += ValidateProvisionals(sheet, sheet.Objects.OfType<JsonObject>().Select(x => Text(x, "id")).OfType<string>().ToHashSet(StringComparer.Ordinal), Add);
            // A child port's parent entry is checked by the referencing sheet symbol.
        }
        if (multi)
        {
            foreach (var pair in parentCount)
                if (pair.Value != 1)
                    Add("HIERARCHY_PARENT_COUNT", $"Child {pair.Key} has {pair.Value} parent sheet symbols, expected one.");
            var reached = new HashSet<string>(StringComparer.Ordinal);
            void Walk(string id)
            {
                if (!reached.Add(id))
                    return;
                foreach (var child in edgeMap[id])
                    Walk(child);
            }
            Walk("__top__");
            foreach (var child in childrenById.Keys)
                if (!reached.Contains(child))
                    Add("HIERARCHY_ORPHAN", $"Child {child} is not reachable from the top sheet.");
            if (HasCycle("__top__", edgeMap, new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal)))
                Add("HIERARCHY_CYCLE", "Sheet-symbol references form a cycle.");
        }
        ValidateNetlist(plan["expected_netlist"], pageKeys.ToHashSet(StringComparer.Ordinal), multi, busRanges, Add);
        // Offline compile check: the naming errors Altium's compiler reports (BENCH1 B3, B5, B6).
        SheetNetNamingCore.Check(plan, sheets.Select(x => (x.PageKey, x.DocName, x.Objects)).ToList(), Add);
        return Result(plan, violations, objectCount, provisionalCount);
    }

    private static void ValidateLegacyProjection(JsonObject plan, Sheet sheet, JsonObject? publication, string? libraryPath, JsonObject? schlibBundle, Action<string, string, string?, string?> add)
    {
        var legacyObjects = new JsonArray();
        foreach (var source in sheet.Objects.OfType<JsonObject>())
        {
            var kind = Text(source, "kind");
            if (kind is null || !LegacyKinds.Contains(kind))
                continue;
            if (kind == "net_label" && Text(source, "target_kind") == "bus")
                continue;
            var copy = source.DeepClone().AsObject();
            copy.Remove("target_kind");
            copy.Remove("harness_type");
            legacyObjects.Add(copy);
        }
        var project = new JsonObject { ["project_ref"] = plan["project"]?["project_ref"]?.DeepClone(), ["page_key"] = sheet.PageKey, ["doc_name"] = sheet.DocName };
        var bindings = new JsonObject { ["schlib_content_hash"] = plan["bindings"]?["schlib_content_hash"]?.DeepClone(), ["prior_sheet_state"] = "new" };
        var projected = new JsonObject { ["schema"] = SheetDrawingPlanCore.Schema, ["version"] = "0.1.1", ["project"] = project, ["sheet"] = sheet.Options.DeepClone(), ["objects"] = legacyObjects, ["expected_netlist"] = new JsonArray(), ["bindings"] = bindings };
        var result = SheetDrawingPlanCore.Validate(projected, publication, libraryPath, schlibBundle);
        foreach (var violation in result["violations"]!.AsArray().OfType<JsonObject>())
            add(Text(violation, "code") ?? "PLAN_INVALID", Text(violation, "message") ?? "Legacy object validation failed.", sheet.PageKey, Text(violation, "object_id"));
    }

    private static void ValidateOrder(JsonNode? node, string[] pages, bool multi, Action<string, string, string?, string?> add)
    {
        if (!multi && node is null)
            return;
        if (node is not JsonArray order || order.Count != pages.Length || order.Any(x => x is not JsonValue scalar || !scalar.TryGetValue<string>(out _)))
        {
            add("APPLY_ORDER", "apply_order must list every page key exactly once.", null, null);
            return;
        }
        var names = order.Select(x => x!.GetValue<string>()).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length || !names.ToHashSet(StringComparer.Ordinal).SetEquals(pages))
            add("APPLY_ORDER", "apply_order must contain exactly the top and child page keys.", null, null);
    }

    private static Dictionary<string, HashSet<string>> ValidateDefinitions(JsonNode? node, bool multi, Action<string, string, string?, string?> add)
    {
        var names = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (node is null && !multi)
            return names;
        if (node is not JsonArray rows)
        {
            add("SCHEMA", "harness_definitions must be an array in a multi-sheet plan.", null, null);
            return names;
        }
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (row is not JsonObject entry)
            {
                add("SCHEMA", "Harness definition must be an object.", null, null);
                continue;
            }
            Closed(entry, ["name", "file_name", "entries", "meta"], "harness_definition", add);
            var name = Text(entry, "name");
            var file = Text(entry, "file_name");
            if (string.IsNullOrWhiteSpace(name) || names.ContainsKey(name))
                add("HARNESS_DEFINITION_DUPLICATE", "Harness names must be unique and nonempty.", null, null);
            if (file is null || !file.EndsWith(".Harness", StringComparison.OrdinalIgnoreCase) || file.Contains('/') || file.Contains('\\') || !files.Add(file))
                add("HARNESS_FILE_INVALID", "Harness file name must be a unique relative *.Harness leaf.", null, null);
            if (entry["entries"] is not JsonArray members || members.Count == 0 || members.Any(x => x is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text)))
            {
                add("HARNESS_DEFINITION_INVALID", "Harness entries must be a nonempty unique string array.", null, null);
                continue;
            }
            var memberNames = members.Select(x => x!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            if (memberNames.Count != members.Count)
                add("HARNESS_DEFINITION_INVALID", "Harness entries must be unique.", null, null);
            if (!string.IsNullOrWhiteSpace(name) && !names.ContainsKey(name))
                names.Add(name, memberNames);
        }
        return names;
    }

    private static void ValidateBindings(JsonNode? node, List<Sheet> sheets, bool multi, Action<string, string, string?, string?> add)
    {
        if (node is not JsonObject binding)
        {
            add("SCHEMA", "bindings must be an object.", null, null);
            return;
        }
        Closed(binding, ["schlib_content_hash", "prior_sheet_state", "prior_project_state", "prior_children"], "bindings", add);
        if (!Hash.IsMatch(Text(binding, "schlib_content_hash") ?? ""))
            add("SCHEMA", "schlib_content_hash must be qualified SHA-256.", null, null);
        if (!State(Text(binding, "prior_sheet_state")))
            add("SCHEMA", "prior_sheet_state must be new or qualified SHA-256.", null, null);
        if (!multi)
            return;
        if (!State(Text(binding, "prior_project_state")))
            add("SCHEMA", "prior_project_state must be new or qualified SHA-256.", null, null);
        if (binding["prior_children"] is not JsonObject children || children.Count != sheets.Count - 1 || !children.Select(x => x.Key).ToHashSet(StringComparer.Ordinal).SetEquals(sheets.Skip(1).Select(x => x.Id)))
            add("SCHEMA", "prior_children must bind every child id exactly once.", null, null);
        else
            foreach (var pair in children)
                if (pair.Value is not JsonValue value || !value.TryGetValue<string>(out var state) || !State(state))
                    add("SCHEMA", $"prior_children.{pair.Key} is invalid.", null, null);
    }

    private static void ValidateNewObject(JsonObject item, string kind, Sheet sheet, List<List<(long X, long Y)>> wires, List<List<(long X, long Y)>> buses, Dictionary<string, HashSet<string>> definitions, HashSet<string> expectedNames, Action<string, string, string?, string?> add)
    {
        var id = Text(item, "id");
        string[] required = kind switch
        {
            "sheet_symbol" => ["kind", "id", "at", "size", "designator", "file_name", "child_sheet", "entries"],
            "bus" or "signal_harness" => kind == "bus" ? ["kind", "id", "vertices"] : ["kind", "id", "harness_type", "vertices"],
            "bus_entry" => ["kind", "id", "bus_at", "wire_at"],
            "harness_connector" => ["kind", "id", "name", "harness_type", "at", "size", "side", "entries"],
            "net_class_directive" => ["kind", "id", "class_name", "net", "at"],
            "differential_pair_directive" => ["kind", "id", "pair_name", "positive_net", "negative_net", "at", "negative_at"],
            _ => []
        };
        var allowed = required.Append("meta").ToHashSet(StringComparer.Ordinal);
        Closed(item, allowed, $"{kind} {id}", add);
        foreach (var field in required)
            if (!item.ContainsKey(field))
                add("SCHEMA", $"{kind} {id} is missing {field}.", sheet.PageKey, id);
        if (string.IsNullOrWhiteSpace(id))
            add("SCHEMA", "New object kinds require a nonempty id.", sheet.PageKey, id);
        if (kind is "bus" or "signal_harness")
        {
            if (item["vertices"] is not JsonArray vertices || vertices.Count < 2)
                add("SCHEMA", "Polyline needs at least two vertices.", sheet.PageKey, id);
            else
            {
                var points = vertices.Select(x => Point(x, out var point) ? point : ((long X, long Y)?)null).ToArray();
                if (points.Any(x => x is null || !OnGrid(x.Value)))
                    add("GRID_VIOLATION", "Polyline vertices must be on-grid points.", sheet.PageKey, id);
                for (var n = 1; n < points.Length; n++)
                    if (points[n - 1] is { } a && points[n] is { } b && ((a.X == b.X) == (a.Y == b.Y)))
                        add("ORTHOGONALITY", "Polyline segments must be orthogonal and nonzero.", sheet.PageKey, id);
            }
        }
        if (kind == "signal_harness" && Text(item, "harness_type") is { } harness && !definitions.ContainsKey(harness))
            add("HARNESS_TYPE_UNRESOLVED", $"Signal harness type {harness} has no definition.", sheet.PageKey, id);
        if (kind == "bus_entry")
        {
            if (!Point(item["bus_at"], out var busAt) || !Point(item["wire_at"], out var wireAt) || !OnGrid(busAt) || !OnGrid(wireAt))
                add("GRID_VIOLATION", "Bus-entry endpoints must be on-grid.", sheet.PageKey, id);
            else
            {
                if (!Touches(busAt, buses) || !Touches(wireAt, wires))
                    add("BUS_ENTRY_UNCONNECTED", "Bus entry must meet explicit bus and wire vertices.", sheet.PageKey, id);
                if (Math.Abs(busAt.X - wireAt.X) != Grid || Math.Abs(busAt.Y - wireAt.Y) != Grid)
                    add("BUS_ENTRY_GEOMETRY", "Bus entry must be a one-grid diagonal.", sheet.PageKey, id);
            }
        }
        if (kind is "sheet_symbol" or "harness_connector" or "net_class_directive" or "differential_pair_directive")
            if (!Point(item["at"], out var at) || !OnGrid(at))
                add("GRID_VIOLATION", "Object at must be an on-grid point.", sheet.PageKey, id);
        // Altium needs a Differential Pair directive on each net of the pair:
        // at sits on the positive net, negative_at on the negative net.
        if (kind == "differential_pair_directive" && (!Point(item["negative_at"], out var negativeAt) || !OnGrid(negativeAt)))
            add("GRID_VIOLATION", "Differential pair negative_at must be an on-grid point.", sheet.PageKey, id);
        if (kind == "sheet_symbol")
        {
            if (!Size(item["size"], out var w, out var h) || w <= 0 || h <= 0 || w % Grid != 0 || h % Grid != 0)
                add("SCHEMA", "Sheet-symbol size must be positive on-grid dimensions.", sheet.PageKey, id);
            if (item["entries"] is not JsonArray entries)
                add("SCHEMA", "Sheet symbol entries must be an array.", sheet.PageKey, id);
            else
                foreach (var entry in entries.OfType<JsonObject>())
                    ValidateEntry(entry, w, h, true, definitions, sheet.PageKey, id, add);
        }
        if (kind == "harness_connector")
        {
            if (!Size(item["size"], out var connectorWidth, out var connectorHeight) || connectorWidth <= 0 || connectorHeight <= 0 || connectorWidth % Grid != 0 || connectorHeight % Grid != 0)
                add("SCHEMA", "Harness connector size must be positive on-grid dimensions.", sheet.PageKey, id);
            if (Text(item, "side") is not ("left" or "right"))
                add("SCHEMA", "Harness connector side must be left/right.", sheet.PageKey, id);
            if (Text(item, "name") != Text(item, "harness_type"))
                add("HARNESS_CONNECTOR_NAME_MISMATCH", "The native connector has one durable harness type/name; both fields must agree.", sheet.PageKey, id);
            HashSet<string>? declared = null;
            if (Text(item, "harness_type") is not { } type || !definitions.TryGetValue(type, out declared))
                add("HARNESS_TYPE_UNRESOLVED", "Harness connector type has no definition.", sheet.PageKey, id);
            if (item["entries"] is not JsonArray entries || entries.Count == 0)
                add("SCHEMA", "Harness connector needs entries.", sheet.PageKey, id);
            else
            {
                var actual = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in entries)
                {
                    if (entry is not JsonObject objectEntry)
                    {
                        add("SCHEMA", "Harness connector entry must be an object.", sheet.PageKey, id);
                        continue;
                    }
                    ValidateEntry(objectEntry, connectorWidth, connectorHeight, false, definitions, sheet.PageKey, id, add);
                    if (Text(objectEntry, "name") is { } entryName && !actual.Add(entryName))
                        add("HARNESS_ENTRY_DUPLICATE", $"Harness connector repeats entry {entryName}.", sheet.PageKey, id);
                }
                if (declared is not null && !declared.SetEquals(actual))
                    add("HARNESS_ENTRY_MISMATCH", "Harness connector entries must match its declared harness definition exactly.", sheet.PageKey, id);
            }
            // Altium's signal-harness contact is the connector tip, not the
            // connector's graphical anchor. The draft has no durable size/tip
            // property yet; native topology and compile must referee contact.
        }
        if (kind == "net_class_directive" && Text(item, "net") is { } net && !expectedNames.Contains(net))
            add("DIRECTIVE_NET_UNRESOLVED", $"Net class directive references absent net {net}.", sheet.PageKey, id);
        if (kind == "differential_pair_directive" && (Text(item, "positive_net") is not { } pos || Text(item, "negative_net") is not { } neg || pos == neg || !expectedNames.Contains(pos) || !expectedNames.Contains(neg)))
            add("DIRECTIVE_NET_UNRESOLVED", "Differential pair needs two distinct expected nets.", sheet.PageKey, id);
    }

    private static void ValidateEntry(JsonObject entry, long width, long height, bool sheetEntry, Dictionary<string, HashSet<string>> definitions, string page, string? owner, Action<string, string, string?, string?> add)
    {
        Closed(entry, sheetEntry ? ["id", "name", "side", "offset", "io_type", "harness_type", "meta"] : ["id", "name", "offset", "meta"], "entry", add);
        if (string.IsNullOrWhiteSpace(Text(entry, "id")) || string.IsNullOrWhiteSpace(Text(entry, "name")) || sheetEntry && (Text(entry, "io_type") is not { } io || !IoTypes.Contains(io)))
            add("SCHEMA", "Entry id/name or sheet-entry io_type is invalid.", page, owner);
        if (!Long(entry["offset"], out var offset) || offset < 0 || offset % Grid != 0)
            add("GRID_VIOLATION", "Entry offset must be a nonnegative grid multiple.", page, owner);
        if (sheetEntry)
        {
            var side = Text(entry, "side");
            if (side is null || !Sides.Contains(side) || offset > (side is "left" or "right" ? height : width))
                add("SHEET_ENTRY_GEOMETRY", "Entry side/offset is outside its sheet-symbol edge.", page, owner);
            if (Text(entry, "harness_type") is { } type && !definitions.ContainsKey(type))
                add("HARNESS_TYPE_UNRESOLVED", $"Sheet entry type {type} has no definition.", page, owner);
            if (Text(entry, "harness_type") is not null && Text(entry, "io_type") != "unspecified")
                add("HARNESS_IO_UNSPECIFIED_REQUIRED", "Altium fixes harness-typed sheet-entry I/O to Unspecified.", page, owner);
        }
        else if (offset > height)
            add("HARNESS_ENTRY_GEOMETRY", "Harness entry offset is outside the connector body.", page, owner);
    }

    private static int ValidateProvisionals(Sheet sheet, HashSet<string> objectIds, Action<string, string, string?, string?> add)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in sheet.Provisionals)
        {
            if (node is not JsonObject item)
            {
                add("SCHEMA", "Provisional entry must be an object.", sheet.PageKey, null);
                continue;
            }
            Closed(item, ["id", "reason", "owner", "replacement_key", "object_ids", "region", "meta"], "provisional", add);
            var id = Text(item, "id");
            if (string.IsNullOrWhiteSpace(id) || !ids.Add(id) || string.IsNullOrWhiteSpace(Text(item, "reason")) || string.IsNullOrWhiteSpace(Text(item, "owner")) || string.IsNullOrWhiteSpace(Text(item, "replacement_key")))
                add("PROVISIONAL_INVALID", "Provisional id/reason/owner/replacement_key must be unique and nonempty.", sheet.PageKey, id);
            if (item["object_ids"] is not JsonArray refs && item["region"] is null || item["object_ids"] is JsonArray emptyRefs && emptyRefs.Count == 0 && item["region"] is null)
                add("PROVISIONAL_INVALID", "Provisional needs nonempty object_ids or region.", sheet.PageKey, id);
            else if (item["object_ids"] is JsonArray references)
                foreach (var reference in references)
                    if (reference is not JsonValue value || !value.TryGetValue<string>(out var name) || !objectIds.Contains(name))
                        add("PROVISIONAL_OBJECT_UNRESOLVED", "Provisional references an absent object id.", sheet.PageKey, id);
            if (item["region"] is JsonObject region && (!Point(region["at"], out _) || !Size(region["size"], out var w, out var h) || w <= 0 || h <= 0))
                add("PROVISIONAL_INVALID", "Provisional region needs at and positive size.", sheet.PageKey, id);
        }
        return sheet.Provisionals.Count;
    }

    private static void ValidateNetlist(JsonNode? node, HashSet<string> pages, bool multi, HashSet<string> busRanges, Action<string, string, string?, string?> add)
    {
        if (node is not JsonArray rows)
        {
            add("SCHEMA", "expected_netlist must be an array.", null, null);
            return;
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        var members = new HashSet<string>(StringComparer.Ordinal);
        var expanded = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var rowNode in rows)
        {
            if (rowNode is not JsonObject row)
            {
                add("SCHEMA", "Each expected net must be an object.", null, null);
                continue;
            }
            Closed(row, ["net", "members", "scope", "expanded_from"], "expected_netlist row", add);
            var net = Text(row, "net");
            var scope = Text(row, "scope") ?? "local";
            if (string.IsNullOrWhiteSpace(net) || !names.Add(net))
                add("DUPLICATE_NET_NAME", "Expected net names must be unique and nonempty.", null, null);
            if (net is not null && (net.Equals("NC", StringComparison.OrdinalIgnoreCase) || net.StartsWith("NC_", StringComparison.OrdinalIgnoreCase)))
                add("NC_POLICY", "Placeholder NC nets are forbidden.", null, null);
            if (scope is not ("local" or "hierarchical" or "project") || multi && scope != "project")
                add("NET_SCOPE", "Multi-sheet expected nets must use project scope.", null, null);
            if (row["members"] is not JsonArray pins || pins.Count == 0)
            {
                add("SCHEMA", "Expected net needs members.", null, null);
                continue;
            }
            foreach (var pin in pins)
            {
                if (pin is not JsonValue value || !value.TryGetValue<string>(out var member))
                {
                    add("NET_MEMBER", "Net member must be a string.", null, null);
                    continue;
                }
                var match = QualifiedPin.Match(member);
                if (multi && (!match.Success || !pages.Contains(match.Groups[1].Value)) || !multi && !(match.Success && pages.Contains(match.Groups[1].Value) || LocalPin.IsMatch(member)))
                    add("NET_MEMBER", $"Invalid or unbound pin member {member}.", null, null);
                if (!members.Add(member))
                    add("DUPLICATE_NET_MEMBER", $"Pin {member} occurs in multiple nets.", null, null);
            }
            if (Text(row, "expanded_from") is { } range)
            {
                if (!busRanges.Contains(range) || !Range.IsMatch(range))
                    add("BUS_RANGE_UNRESOLVED", $"expanded_from {range} has no bus label.", null, null);
                else if (net is not null)
                {
                    if (!expanded.TryGetValue(range, out var set))
                        expanded[range] = set = new HashSet<string>(StringComparer.Ordinal);
                    set.Add(net);
                }
            }
        }
        foreach (var range in busRanges)
        {
            var match = Range.Match(range);
            if (!match.Success || !int.TryParse(match.Groups[2].Value, out var first) || !int.TryParse(match.Groups[3].Value, out var last) || Math.Abs((long)last - first) > 1024)
            {
                add("BUS_RANGE_INVALID", $"Bus range {range} is invalid or exceeds 1025 members.", null, null);
                continue;
            }
            var wanted = Enumerable.Range(Math.Min(first, last), Math.Abs(last - first) + 1).Select(index => match.Groups[1].Value + index).ToHashSet(StringComparer.Ordinal);
            if (!expanded.TryGetValue(range, out var actual) || !wanted.SetEquals(actual))
                add("BUS_EXPANSION_MISMATCH", $"Bus {range} needs one exact expected-net row per member.", null, null);
        }
    }

    private static JsonObject Result(JsonObject plan, JsonArray violations, int objects, int provisional)
    {
        var result = new JsonObject
        {
            ["schema"] = "org.etch.sheet-drawing-plan-validation",
            ["version"] = "2.0.0",
            ["status"] = violations.Count == 0 ? "valid" : "invalid",
            ["plan_hash"] = ProviderDocuments.QualifiedHash(plan),
            ["object_count"] = objects,
            ["provisional_count"] = provisional,
            ["violation_count"] = violations.Count,
            ["invalid_count"] = violations.Count,
            ["blocker_count"] = 0,
            ["error_code"] = violations.Count == 0 ? "" : "PLAN_INVALID",
            ["violations"] = violations,
            ["native_apply_promoted"] = false,
            ["authority"] = "shared Altium-free 0.2.0 hierarchy/bus/harness validator; native compiler remains the sole connectivity authority"
        };
        // Warning outside content_hash: pre-0.3.0 plan hashes stay unchanged (ruling main 14:54).
        result["content_hash"] = ProviderDocuments.QualifiedHash(result);
        if (SheetDrawingPlanCore.DesignatorIdWarning(plan) is { } warning)
            result["warnings"] = new JsonArray(warning);
        return result;
    }

    private static List<List<(long X, long Y)>> Vertices(JsonArray objects, string kind) => objects.OfType<JsonObject>().Where(x => Text(x, "kind") == kind && x["vertices"] is JsonArray).Select(x => x["vertices"]!.AsArray().Select(y => Point(y, out var p) ? ((long X, long Y)?)p : null).Where(y => y is not null).Select(y => y!.Value).ToList()).ToList();
    private static bool Touches((long X, long Y) point, List<List<(long X, long Y)>> polylines) => polylines.Any(line => line.Contains(point));
    private static bool TouchesSegment((long X, long Y) point, List<List<(long X, long Y)>> polylines) =>
        polylines.Any(line => line.Zip(line.Skip(1)).Any(pair =>
            pair.First.X == pair.Second.X && point.X == pair.First.X && point.Y >= Math.Min(pair.First.Y, pair.Second.Y) && point.Y <= Math.Max(pair.First.Y, pair.Second.Y) ||
            pair.First.Y == pair.Second.Y && point.Y == pair.First.Y && point.X >= Math.Min(pair.First.X, pair.Second.X) && point.X <= Math.Max(pair.First.X, pair.Second.X)));
    private static bool HasCycle(string id, Dictionary<string, List<string>> edges, HashSet<string> active, HashSet<string> finished)
    {
        if (active.Contains(id))
            return true;
        if (!finished.Add(id))
            return false;
        active.Add(id);
        foreach (var target in edges[id])
            if (HasCycle(target, edges, active, finished))
                return true;
        active.Remove(id);
        return false;
    }
    private static bool State(string? value) => value == "new" || value is not null && Hash.IsMatch(value);
    private static bool SchDoc(string? value) => value is not null && value.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) && !value.Contains('/') && !value.Contains('\\');
    private static bool OnGrid((long X, long Y) value) => value.X % Grid == 0 && value.Y % Grid == 0;
    private static bool Long(JsonNode? value, out long number)
    {
        number = 0;
        return value is JsonValue scalar && scalar.TryGetValue<long>(out number);
    }
    private static bool Point(JsonNode? value, out (long X, long Y) point)
    {
        point = default;
        if (value is not JsonObject row || row.Count != 2 || !Long(row["x"], out var x) || !Long(row["y"], out var y))
            return false;
        point = (x, y);
        return true;
    }
    private static bool Size(JsonNode? value, out long w, out long h)
    {
        w = h = 0;
        return value is JsonObject row && row.Count == 2 && Long(row["w"], out w) && Long(row["h"], out h);
    }
    private static string? Text(JsonObject row, string name) => row[name] is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
    private static void Closed(JsonObject row, IEnumerable<string> fields, string place, Action<string, string, string?, string?> add)
    {
        var allowed = fields.ToHashSet(StringComparer.Ordinal);
        foreach (var key in row.Select(x => x.Key).Where(x => !allowed.Contains(x)))
            add("SCHEMA", $"{place} has unknown field {key}.", null, null);
    }
}
