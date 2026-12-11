using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>
/// Altium-free validation and identity for org.etch.sheet-drawing-plan.
/// The in-process provider and standalone etch CLI share this implementation;
/// native connectivity remains an Altium compiler concern.
/// </summary>
public static class SheetDrawingPlanCore
{
    public const string Schema = "org.etch.sheet-drawing-plan";
    public const string Version = "0.1.1";
    public const long Grid = 1_000_000;
    private static readonly Regex Hash = new("^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex PinMember = new("^[A-Za-z][A-Za-z0-9_]*\\.[A-Za-z0-9_]+$", RegexOptions.CultureInvariant);
    private static readonly Regex PortMember = new("^port:[^:@\\s]+$", RegexOptions.CultureInvariant);
    private static readonly Regex PowerMember = new("^power:[^@\\s]+@[^@\\s]+$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> TopFields = ["schema", "version", "project", "sheet", "objects", "expected_netlist", "bindings"];
    private static readonly HashSet<string> TitleFields = ["Title", "Project", "DocumentNumber", "SheetNumber", "SheetTotal", "Revision", "DrawnBy", "GeneratedBy", "Date"];
    private static readonly HashSet<string> ObjectKinds = ["symbol", "wire", "junction", "net_label", "power_port", "port", "no_erc", "text"];

    public static JsonObject Validate(JsonObject plan, JsonObject? publication = null, string? libraryPath = null, JsonObject? schlibBundle = null)
    {
        if (plan["version"] is JsonValue versionNode && versionNode.TryGetValue<string>(out var versionText) && IsBookVersion(versionText))
            return SheetDrawingPlanV2Core.Validate(plan, publication, libraryPath, schlibBundle);
        var violations = new JsonArray();
        void Add(string code, string message, string? id = null, int? index = null)
        {
            var row = new JsonObject { ["code"] = code, ["message"] = message };
            if (id is not null)
                row["object_id"] = id;
            if (index is not null)
                row["object_index"] = index.Value;
            violations.Add(row);
        }

        RequireClosed(plan, TopFields, "plan", Add);
        if (Text(plan, "schema") != Schema)
            Add("SCHEMA", $"plan.schema must be {Schema}.");
        var version = Text(plan, "version");
        if (version is not ("0.1.0" or "0.1.1"))
            Add("SCHEMA", "plan.version must be 0.1.0 or 0.1.1.");
        ValidateProject(plan["project"], Add);
        ValidateSheet(plan["sheet"], Add);

        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var wireVertices = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var wires = new List<(int Index, string? Id, IReadOnlyList<(long X, long Y)> Vertices)>();
        var portNames = new Dictionary<string, int>(StringComparer.Ordinal);
        var symbolCatalog = SymbolCatalog(schlibBundle);
        var objects = plan["objects"] as JsonArray;
        if (objects is null)
            Add("SCHEMA", "plan.objects must be an array.");
        else
        {
            for (var index = 0; index < objects.Count; index++)
            {
                if (objects[index] is not JsonObject item)
                {
                    Add("SCHEMA", $"objects[{index}] must be an object.", index: index);
                    continue;
                }
                var kind = Text(item, "kind");
                var id = Text(item, "id");
                if (kind is null || !ObjectKinds.Contains(kind))
                {
                    Add("SCHEMA", $"objects[{index}].kind is unsupported.", id, index);
                    continue;
                }
                ValidateObjectShape(item, kind, index, Add);
                if (id is not null && !ids.TryAdd(id, index))
                    Add("DUPLICATE_ID", $"Object id {id} is already used by objects[{ids[id]}].", id, index);
                foreach (var point in ConnectivePoints(item, kind, index, Add))
                    if (point.X % Grid != 0 || point.Y % Grid != 0)
                        Add("GRID_VIOLATION", $"objects[{index}] point ({point.X},{point.Y}) is not on the 100-mil grid.", id, index);
                if (kind == "wire")
                {
                    var vertices = Points(item["vertices"], $"objects[{index}].vertices", Add);
                    wires.Add((index, id, vertices));
                    for (var vertex = 1; vertex < vertices.Count; vertex++)
                    {
                        var a = vertices[vertex - 1];
                        var b = vertices[vertex];
                        if ((a.X == b.X) == (a.Y == b.Y))
                            Add("ORTHOGONALITY", $"objects[{index}] segment {vertex - 1}->{vertex} must differ in exactly one axis.", id, index);
                    }
                    foreach (var point in vertices)
                    {
                        var key = Key(point);
                        if (!wireVertices.TryGetValue(key, out var owners))
                            wireVertices[key] = owners = [];
                        owners.Add(index);
                    }
                }
                if (kind == "symbol")
                {
                    var libRef = Text(item, "lib_ref");
                    if (libRef is not null && symbolCatalog is not null && !symbolCatalog.Contains(libRef))
                        Add("LIBRARY_BLOCKER", $"lib_ref {libRef} is absent from the bound SchLib bundle.", id, index);
                }
                if (kind == "port")
                {
                    var name = Text(item, "name");
                    if (name is not null && !portNames.TryAdd(name, index))
                        Add("SAME_SHEET_PORT_REUSE", $"Port {name} is repeated on one sheet; wire to the existing port instead of placing a second one.", id, index);
                    if (item["requires_parent_entry"]?.GetValue<bool?>() == false)
                        Add("SAME_SHEET_PORT_REUSE", "A sheet-plan port is a hierarchical boundary and cannot disable requires_parent_entry; for local connectivity wire to the existing port, or name the net with net labels only (never a port and a net label of one name on one sheet).", id, index);
                }
            }
            for (var index = 0; index < objects.Count; index++)
            {
                if (objects[index] is not JsonObject item)
                    continue;
                var kind = Text(item, "kind");
                var id = Text(item, "id");
                if (kind == "net_label" && TryPoint(item["at"], out var at) &&
                    !wireVertices.ContainsKey(Key(at)) &&
                    !wires.Any(wire => wire.Vertices.Zip(wire.Vertices.Skip(1)).Any(pair => PointOnSegment(at, pair.First, pair.Second))))
                    Add("LABEL_NOT_ON_WIRE", $"Net label at ({at.X},{at.Y}) is not on a wire segment.", id, index);
                if (kind == "junction" && TryPoint(item["at"], out at))
                    ValidateJunction(at, id, index, wires, Add);
            }
        }
        ValidateExpectedNetlist(plan["expected_netlist"], Add);

        var binding = plan["bindings"] as JsonObject;
        if (binding is null)
            Add("SCHEMA", "plan.bindings must be an object.");
        else
        {
            RequireClosed(binding, ["schlib_content_hash", "prior_sheet_state"], "plan.bindings", Add);
            var contentHash = Text(binding, "schlib_content_hash");
            if (contentHash is null || !Hash.IsMatch(contentHash))
                Add("SCHEMA", "bindings.schlib_content_hash is not a qualified SHA-256.");
            var prior = Text(binding, "prior_sheet_state");
            if (prior != "new" && (prior is null || !Hash.IsMatch(prior)))
                Add("SCHEMA", "bindings.prior_sheet_state must be new or a qualified SHA-256.");
            if (publication is not null && libraryPath is not null && contentHash is not null)
            {
                var published = Publication(publication, libraryPath);
                if (published is null)
                    Add("PLAN_STALE", $"No published library identity exists for {libraryPath}.");
                else if (!string.Equals(Text(published, "bundle_content_hash"), contentHash, StringComparison.Ordinal))
                    Add("PLAN_STALE", $"Plan SchLib hash {contentHash} does not match published hash {Text(published, "bundle_content_hash")}.");
            }
        }

        var blockerCount = violations.Count(value => value?["code"]?.GetValue<string>() is "PLAN_STALE" or "LIBRARY_BLOCKER");
        var invalidCount = violations.Count - blockerCount;
        var result = new JsonObject
        {
            ["schema"] = "org.etch.sheet-drawing-plan-validation",
            ["version"] = "1.0.0",
            ["status"] = violations.Count == 0 ? "valid" : "invalid",
            ["plan_hash"] = ProviderDocuments.QualifiedHash(plan),
            ["object_count"] = objects?.Count ?? 0,
            ["violation_count"] = violations.Count,
            ["invalid_count"] = invalidCount,
            ["blocker_count"] = blockerCount,
            ["error_code"] = ErrorCode(violations),
            ["violations"] = violations,
            ["meta_fragments_hash"] = MetaFragmentsHash(plan),
            ["same_sheet_named_connectivity"] = "net-label-only",
            ["authority"] = "shared Altium-free validator; native compiler remains the sole connectivity authority"
        };
        // The warning is derived from the plan alone and stays outside content_hash, so plan hashes of
        // pre-0.3.0 books are unchanged (ruling main 14:54: old books are not migrated).
        result["content_hash"] = ProviderDocuments.QualifiedHash(result);
        if (DesignatorIdWarning(plan) is { } warning)
            result["warnings"] = new JsonArray(warning);
        return result;
    }

    /// <summary>Book version whose symbols and sheet symbols must not use their designator as id (OWN-2, H165/H167).</summary>
    public const string StrictBookVersion = "0.3.0";

    /// <summary>Hierarchical book versions: 0.3.0 is the 0.2.0 schema plus the BOOK_ID_IS_DESIGNATOR refusal.</summary>
    public static bool IsBookVersion(string? version) => version is "0.2.0" or StrictBookVersion;

    /// <summary>Symbols and sheet symbols (top sheet, then children in order) whose id equals their designator:
    /// designators are never keys (H165). Returns (page key or null for the top sheet, id).</summary>
    public static List<(string? Sheet, string Id)> DesignatorIds(JsonObject plan)
    {
        var found = new List<(string? Sheet, string Id)>();
        void Scan(JsonNode? objects, string? sheet)
        {
            if (objects is not JsonArray rows)
                return;
            foreach (var row in rows.OfType<JsonObject>())
                if (Text(row, "kind") is "symbol" or "sheet_symbol" && Text(row, "id") is { Length: > 0 } id && id == Text(row, "designator"))
                    found.Add((sheet, id));
        }
        Scan(plan["objects"], null);
        if (plan["children"] is JsonArray children)
            foreach (var child in children.OfType<JsonObject>())
                Scan(child["objects"], Text(child, "page_key"));
        return found;
    }

    /// <summary>Non-blocking BOOK_ID_IS_DESIGNATOR warning for books older than 0.3.0 (ruling main 14:54); null when
    /// no id equals its designator or the book is 0.3.0 (where the same check is a refusal).</summary>
    public static JsonObject? DesignatorIdWarning(JsonObject plan)
    {
        if (Text(plan, "version") == StrictBookVersion)
            return null;
        var ids = DesignatorIds(plan);
        if (ids.Count == 0)
            return null;
        return new JsonObject
        {
            ["code"] = "BOOK_ID_IS_DESIGNATOR",
            ["severity"] = "warning",
            ["count"] = ids.Count,
            ["ids"] = new JsonArray(ids.Take(5).Select(value => (JsonNode?)JsonValue.Create(value.Id)).ToArray()),
            ["message"] = $"{ids.Count} symbol/sheet-symbol id(s) equal their designator; designators are not stable keys. Book version {StrictBookVersion} refuses this (use instance-path ids)."
        };
    }

    private static void ValidateJunction(
        (long X, long Y) point,
        string? junctionId,
        int junctionIndex,
        IReadOnlyList<(int Index, string? Id, IReadOnlyList<(long X, long Y)> Vertices)> wires,
        Action<string, string, string?, int?> add)
    {
        var participants = 0;
        var arms = 0;
        var endpoint = false;
        var implicitMidSegment = false;
        foreach (var wire in wires)
        {
            var vertexIndices = wire.Vertices.Select((value, index) => (value, index)).Where(value => value.value.Equals(point)).Select(value => value.index).ToArray();
            var contains = vertexIndices.Length > 0;
            if (!contains)
            {
                for (var segment = 1; segment < wire.Vertices.Count; segment++)
                    if (PointOnSegment(point, wire.Vertices[segment - 1], wire.Vertices[segment]))
                    {
                        contains = true;
                        implicitMidSegment = true;
                        break;
                    }
            }
            if (!contains)
                continue;
            participants++;
            foreach (var vertexIndex in vertexIndices)
            {
                if (vertexIndex > 0)
                    arms++;
                if (vertexIndex + 1 < wire.Vertices.Count)
                    arms++;
                if (vertexIndex == 0 || vertexIndex == wire.Vertices.Count - 1)
                    endpoint = true;
            }
        }
        if (participants < 2 || arms < 2)
            add("JUNCTION_UNGROUNDED", $"Junction at ({point.X},{point.Y}) must participate in at least two explicit wire vertex sets.", junctionId, junctionIndex);
        if (implicitMidSegment)
            add("JUNCTION_VERTEX_REQUIRED", $"Every wire participating at junction ({point.X},{point.Y}) must carry an explicit vertex there.", junctionId, junctionIndex);
        if (arms == 2)
            add("REDUNDANT_JUNCTION", $"Junction at ({point.X},{point.Y}) has only two wire arms; corners, continuations, and component-pin contacts do not use junction markers.", junctionId, junctionIndex);
        if (!endpoint || arms > 3)
            add("X_STYLE_JOIN", $"Junction at ({point.X},{point.Y}) has {arms} continuing wire arms and no unambiguous T endpoint; X-style joins are prohibited.", junctionId, junctionIndex);
    }

    private static bool PointOnSegment((long X, long Y) point, (long X, long Y) one, (long X, long Y) two)
    {
        static bool Between(long value, long a, long b) => value >= Math.Min(a, b) && value <= Math.Max(a, b);
        return one.X == two.X && point.X == one.X && Between(point.Y, one.Y, two.Y)
            || one.Y == two.Y && point.Y == one.Y && Between(point.X, one.X, two.X);
    }

    public static string MetaFragmentsHash(JsonObject plan)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var objects = plan["objects"] as JsonArray;
        if (objects is not null)
            for (var index = 0; index < objects.Count; index++)
                if (objects[index] is JsonObject item && item["meta"] is { } meta)
                {
                    var prefix = Encoding.UTF8.GetBytes(index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\0");
                    hash.AppendData(prefix);
                    hash.AppendData(Encoding.UTF8.GetBytes(meta.ToJsonString()));
                    hash.AppendData([0]);
                }
        return "sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public static string SheetStateHash(JsonObject plan)
    {
        var state = new JsonObject
        {
            ["project"] = plan["project"]?.DeepClone(),
            ["sheet"] = plan["sheet"]?.DeepClone(),
            ["objects"] = plan["objects"]?.DeepClone(),
            ["expected_netlist"] = plan["expected_netlist"]?.DeepClone()
        };
        return ProviderDocuments.QualifiedHash(state);
    }

    public static string ObjectAddress(JsonObject item)
    {
        if (Text(item, "id") is { Length: > 0 } id)
            return id;
        var kind = Text(item, "kind") ?? throw new InvalidDataException("Plan object has no kind.");
        if (!TryPoint(item["at"], out var point))
            throw new InvalidDataException($"Id-less {kind} has no valid at point.");
        return $"{kind}@{point.X},{point.Y}";
    }

    /// <summary>F15: the plan schematic.sheet_plan.pull hands back is bound to the sheet it came from, so
    /// pull -> plan is a no-op plan. Bindings are outside SheetStateHash, so rebinding keeps the state hash.</summary>
    public static JsonObject PulledPlan(JsonObject sourcePlan, string sheetStateHash)
    {
        if (!Hash.IsMatch(sheetStateHash))
            throw new InvalidDataException("sheet_state_hash must be a qualified SHA-256.");
        var actual = SheetStateHash(sourcePlan);
        if (!string.Equals(actual, sheetStateHash, StringComparison.Ordinal))
            throw new InvalidDataException($"sheet_state_hash {sheetStateHash} is not the source plan's sheet state {actual}.");
        if (sourcePlan["bindings"] is not JsonObject)
            throw new InvalidDataException("Source plan has no bindings object.");
        var result = sourcePlan.DeepClone().AsObject();
        result["bindings"]!["prior_sheet_state"] = sheetStateHash;
        return result;
    }

    public static JsonObject BindCandidate(JsonObject source, string schlibContentHash, bool replaceLocalPortsWithLabels, string priorSheetState = "new")
    {
        if (!Hash.IsMatch(schlibContentHash))
            throw new InvalidDataException("schlib_content_hash must be a qualified SHA-256.");
        if (priorSheetState != "new" && !Hash.IsMatch(priorSheetState))
            throw new InvalidDataException("prior_sheet_state must be 'new' or a qualified SHA-256.");
        var result = source.DeepClone().AsObject();
        result["bindings"]!["schlib_content_hash"] = schlibContentHash;
        result["bindings"]!["prior_sheet_state"] = priorSheetState;
        if (replaceLocalPortsWithLabels && result["objects"] is JsonArray objects)
        {
            foreach (var item in objects.OfType<JsonObject>().Where(value => Text(value, "kind") == "port"))
            {
                var motif = Text(item["meta"] as JsonObject ?? new JsonObject(), "motif");
                if (motif == "boundary-port-stub")
                {
                    item["requires_parent_entry"] = true;
                    continue;
                }
                var name = Text(item, "name") ?? throw new InvalidDataException("Port has no name.");
                item["kind"] = "net_label";
                item["net"] = name;
                item.Remove("name");
                item.Remove("io_type");
                item.Remove("width");
                item.Remove("side");
                item.Remove("requires_parent_entry");
            }
        }
        return result;
    }

    public static JsonObject? Publication(JsonObject publication, string libraryPath)
    {
        var key = NormalizeLibraryKey(libraryPath);
        foreach (var pair in publication)
            if (pair.Value is JsonObject value && string.Equals(NormalizeLibraryKey(pair.Key), key, StringComparison.OrdinalIgnoreCase))
                return value;
        return null;
    }

    // F30: a SchLib that was copied or moved keeps its published identity without editing the ledger. Order:
    // an explicit library_key wins (no fallback); else the library path's own key; else the ONE identity whose
    // native_sha256 equals the bound file's bytes (several keys with those bytes must agree on bundle_content_hash,
    // the lowest key is used). The bytes are the identity, so the native_sha256 check later in plan/apply still holds.
    public static (string Key, string MatchedBy) ResolvePublicationKey(JsonObject? publication, string libraryPath, string? explicitKey, string? nativeSha256)
    {
        if (!string.IsNullOrEmpty(explicitKey))
            return (explicitKey, "library_key");
        if (publication is null || Publication(publication, libraryPath) is not null || string.IsNullOrEmpty(nativeSha256))
            return (libraryPath, "library_path");
        var native = nativeSha256.StartsWith("sha256:", StringComparison.Ordinal) ? nativeSha256[7..] : nativeSha256;
        var matches = publication
            .Where(pair => pair.Value is JsonObject value && string.Equals(Text(value, "native_sha256"), native, StringComparison.OrdinalIgnoreCase))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToList();
        if (matches.Count == 0 || matches.Select(pair => Text(pair.Value!.AsObject(), "bundle_content_hash")).Distinct(StringComparer.Ordinal).Count() != 1)
            return (libraryPath, "library_path");
        return (matches[0].Key, "native_sha256");
    }

    public static JsonObject? RelocatedLibraryWarning(string libraryPath, string key, string matchedBy) =>
        matchedBy != "native_sha256" ? null : new JsonObject
        {
            ["code"] = "LIBRARY_RELOCATED",
            ["severity"] = "advisory",
            ["message"] = $"{libraryPath} is not in the library identity ledger; its bytes match the published identity of {key}, which is used.",
            ["hint"] = "Pass library_key to name the ledger entry explicitly, or republish the library at its new path.",
            ["library_key"] = key
        };

    public static JsonObject PublishLibraryHash(JsonObject publication, string libraryPath, string bundleContentHash, string nativeSha256, DateTimeOffset? publishedUtc = null)
    {
        var key = NormalizeLibraryKey(libraryPath);
        if (key.Length == 0)
            throw new InvalidDataException("library_path must be nonempty.");
        if (!Hash.IsMatch(bundleContentHash))
            throw new InvalidDataException("bundle_content_hash must be a qualified SHA-256.");
        var native = nativeSha256.StartsWith("sha256:", StringComparison.Ordinal) ? nativeSha256[7..] : nativeSha256;
        if (native.Length != 64 || native.Any(value => !Uri.IsHexDigit(value)) || native.Any(char.IsUpper))
            throw new InvalidDataException("native_sha256 must be 64 lowercase hexadecimal characters.");
        publication[key] = new JsonObject
        {
            ["bundle_content_hash"] = bundleContentHash,
            ["native_sha256"] = native,
            ["published_utc"] = (publishedUtc ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("O")
        };
        return publication;
    }

    public static HashSet<string>? SymbolCatalog(JsonObject? bundle)
    {
        if (bundle?["resources"] is not JsonArray resources)
            return null;
        return resources.OfType<JsonObject>().Where(item => Text(item, "kind") == "symbol").Select(item => Text(item, "name"))
            .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToHashSet(StringComparer.Ordinal);
    }

    private static string ErrorCode(JsonArray violations)
    {
        var codes = violations.Select(value => value?["code"]?.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        if (codes.Contains("PLAN_STALE"))
            return "PLAN_STALE";
        if (codes.Contains("LIBRARY_BLOCKER"))
            return "LIBRARY_BLOCKER";
        return codes.Count == 0 ? "" : "PLAN_INVALID";
    }

    private static void ValidateProject(JsonNode? node, Action<string, string, string?, int?> add)
    {
        if (node is not JsonObject value)
        {
            add("SCHEMA", "plan.project must be an object.", null, null);
            return;
        }
        RequireClosed(value, ["project_ref", "page_key", "doc_name"], "plan.project", add);
        foreach (var field in new[] { "project_ref", "page_key", "doc_name" })
            if (Text(value, field) is null)
                add("SCHEMA", $"plan.project.{field} must be a string.", null, null);
    }

    private static void ValidateSheet(JsonNode? node, Action<string, string, string?, int?> add)
    {
        if (node is not JsonObject value)
        {
            add("SCHEMA", "plan.sheet must be an object.", null, null);
            return;
        }
        RequireClosed(value, ["format", "custom_size", "orientation", "title_block"], "plan.sheet", add);
        var format = Text(value, "format");
        if (format is not ("A4" or "A3" or "A2" or "A1" or "A0" or "Letter" or "Custom"))
            add("SCHEMA", "plan.sheet.format is invalid.", null, null);
        if (Text(value, "orientation") is not ("landscape" or "portrait"))
            add("SCHEMA", "plan.sheet.orientation is invalid.", null, null);
        if (format == "Custom" && value["custom_size"] is not JsonObject)
            add("SCHEMA", "Custom sheet requires custom_size.", null, null);
        if (value["custom_size"] is JsonObject size)
        {
            RequireClosed(size, ["w", "h"], "plan.sheet.custom_size", add);
            if (!Integer(size["w"], out _) || !Integer(size["h"], out _))
                add("SCHEMA", "custom_size w/h must be integers.", null, null);
        }
        if (value["title_block"] is JsonObject title)
        {
            RequireClosed(title, TitleFields, "plan.sheet.title_block", add);
            foreach (var pair in title)
                if (pair.Value is not JsonValue scalar || !scalar.TryGetValue<string>(out _))
                    add("SCHEMA", $"title_block.{pair.Key} must be a string.", null, null);
        }
        else if (value["title_block"] is not null)
            add("SCHEMA", "title_block must be an object.", null, null);
    }

    private static void ValidateObjectShape(JsonObject item, string kind, int index, Action<string, string, string?, int?> add)
    {
        string[] required = kind switch
        {
            "symbol" => ["kind", "id", "lib_ref", "designator", "at", "rotation"],
            "wire" => ["kind", "id", "vertices"],
            "junction" or "no_erc" => ["kind", "at"],
            "net_label" => ["kind", "id", "net", "at"],
            "power_port" => ["kind", "id", "net", "style", "at"],
            "port" => ["kind", "id", "name", "io_type", "at", "width"],
            "text" => ["kind", "id", "value", "at"],
            _ => []
        };
        string[] optional = kind switch
        {
            "symbol" => ["part", "comment", "mirrored", "designator_text", "comment_text", "meta"],
            "wire" or "junction" or "no_erc" => ["meta"],
            "net_label" => ["rotation", "meta"],
            "power_port" => ["rotation", "show_net_name", "meta"],
            "port" => ["side", "requires_parent_entry", "meta"],
            "text" => ["rotation", "font_size_mil", "meta"],
            _ => []
        };
        var allowed = required.Concat(optional).ToHashSet(StringComparer.Ordinal);
        var id = Text(item, "id");
        foreach (var field in required)
            if (!item.ContainsKey(field))
                add("SCHEMA", $"objects[{index}] is missing {field}.", id, index);
        foreach (var field in item.Select(pair => pair.Key).Where(field => !allowed.Contains(field)))
            add("SCHEMA", $"objects[{index}] has unknown field {field}.", id, index);
        if (kind == "symbol")
        {
            if (Text(item, "lib_ref") is null || Text(item, "designator") is null)
                add("SCHEMA", $"objects[{index}] symbol string fields are invalid.", id, index);
            if (item["part"] is not null && (!Integer(item["part"], out var part) || part < 1))
                add("SCHEMA", $"objects[{index}].part must be positive.", id, index);
            if (!Integer(item["rotation"], out var rotation) || rotation is not (0 or 90 or 180 or 270))
                add("SCHEMA", $"objects[{index}].rotation is invalid.", id, index);
            if (item["comment"] is not null && Text(item, "comment") is null)
                add("SCHEMA", $"objects[{index}].comment must be a string.", id, index);
            ValidateAttachedText(item["designator_text"], $"objects[{index}].designator_text", id, index, add);
            ValidateAttachedText(item["comment_text"], $"objects[{index}].comment_text", id, index, add);
        }
        if (kind == "wire" && (item["vertices"] is not JsonArray vertices || vertices.Count < 2))
            add("SCHEMA", $"objects[{index}].vertices needs at least two points.", id, index);
        if (kind == "power_port" && Text(item, "style") is not ("bar" or "arrow" or "wave" or "power_gnd" or "signal_gnd" or "earth" or "circle"))
            add("SCHEMA", $"objects[{index}].style is invalid.", id, index);
        if (kind == "port" && Text(item, "io_type") is not ("input" or "output" or "bidirectional" or "unspecified"))
            add("SCHEMA", $"objects[{index}].io_type is invalid.", id, index);
        if (kind == "port" && item["side"] is not null && Text(item, "side") is not ("left" or "right"))
            add("SCHEMA", $"objects[{index}].side is invalid.", id, index);
        if (kind == "port" && !Integer(item["width"], out _))
            add("SCHEMA", $"objects[{index}].width must be an integer.", id, index);
        if (kind is "net_label" or "text" && item["rotation"] is not null && (!Integer(item["rotation"], out var labelRotation) || labelRotation is not (0 or 90)))
            add("SCHEMA", $"objects[{index}].rotation is invalid.", id, index);
        if (kind == "power_port" && item["rotation"] is not null && (!Integer(item["rotation"], out var powerRotation) || powerRotation is not (0 or 90 or 180 or 270)))
            add("SCHEMA", $"objects[{index}].rotation is invalid.", id, index);
        if (kind == "text" && item["font_size_mil"] is not null && !Integer(item["font_size_mil"], out _))
            add("SCHEMA", $"objects[{index}].font_size_mil must be an integer.", id, index);
    }

    private static void ValidateExpectedNetlist(JsonNode? node, Action<string, string, string?, int?> add)
    {
        if (node is not JsonArray rows)
        {
            add("SCHEMA", "expected_netlist must be an array.", null, null);
            return;
        }
        var netNames = new Dictionary<string, int>(StringComparer.Ordinal);
        var members = new Dictionary<string, (string Net, int Index)>(StringComparer.Ordinal);
        for (var index = 0; index < rows.Count; index++)
        {
            if (rows[index] is not JsonObject row)
            {
                add("SCHEMA", $"expected_netlist[{index}] must be an object.", null, null);
                continue;
            }
            RequireClosed(row, ["net", "members", "scope"], $"expected_netlist[{index}]", add);
            var net = Text(row, "net");
            if (string.IsNullOrWhiteSpace(net))
            {
                add("SCHEMA", $"expected_netlist[{index}].net must be nonempty.", null, null);
                continue;
            }
            if (net.Equals("NC", StringComparison.OrdinalIgnoreCase) || net.StartsWith("NC_", StringComparison.OrdinalIgnoreCase))
                add("NC_POLICY", $"Placeholder NC net {net} is forbidden; omit NC pins and place no_erc.", null, null);
            if (!netNames.TryAdd(net, index))
                add("DUPLICATE_NET_NAME", $"Net {net} appears in rows {netNames[net]} and {index}; merge it into one row.", null, null);
            var scope = Text(row, "scope") ?? "local";
            if (scope is not ("local" or "hierarchical"))
                add("SCHEMA", $"expected_netlist[{index}].scope is invalid.", null, null);
            if (row["members"] is not JsonArray list || list.Count == 0)
            {
                add("SCHEMA", $"expected_netlist[{index}].members must be nonempty.", null, null);
                continue;
            }
            var localPortMembers = 0;
            foreach (var memberNode in list)
            {
                var member = memberNode?.GetValue<string?>();
                if (member is null || !(PinMember.IsMatch(member) || PortMember.IsMatch(member) || PowerMember.IsMatch(member)))
                    add("SCHEMA", $"Invalid expected-netlist member {member ?? "<null>"}.", null, null);
                else
                {
                    if (PortMember.IsMatch(member))
                        localPortMembers++;
                    if (!members.TryAdd(member, (net, index)))
                        add("DUPLICATE_NET_MEMBER", $"Member {member} occurs on both {members[member].Net} and {net}.", null, null);
                }
            }
            if (scope == "local" && localPortMembers > 1)
                add("SAME_SHEET_PORT_REUSE", $"Local net {net} contains multiple sheet ports; wire to the existing port instead of placing a second one.", null, null);
        }
    }

    private static IEnumerable<(long X, long Y)> ConnectivePoints(JsonObject item, string kind, int index, Action<string, string, string?, int?> add)
    {
        if (kind == "text")
            yield break;
        if (kind == "wire")
        {
            foreach (var point in Points(item["vertices"], $"objects[{index}].vertices", add))
                yield return point;
            yield break;
        }
        if (TryPoint(item["at"], out var at))
            yield return at;
        else
            add("SCHEMA", $"objects[{index}].at must contain integer x/y.", Text(item, "id"), index);
    }

    private static List<(long X, long Y)> Points(JsonNode? node, string where, Action<string, string, string?, int?> add)
    {
        var result = new List<(long X, long Y)>();
        if (node is not JsonArray values)
        {
            add("SCHEMA", $"{where} must be an array.", null, null);
            return result;
        }
        for (var index = 0; index < values.Count; index++)
            if (TryPoint(values[index], out var point))
                result.Add(point);
            else
                add("SCHEMA", $"{where}[{index}] must contain integer x/y.", null, null);
        return result;
    }

    private static void ValidateAttachedText(JsonNode? node, string where, string? id, int index, Action<string, string, string?, int?> add)
    {
        if (node is null)
            return;
        if (node is not JsonObject value)
        {
            add("SCHEMA", $"{where} must be an object.", id, index);
            return;
        }
        RequireClosed(value, ["visible", "offset", "rotation"], where, add);
        if (value["visible"] is not null && (value["visible"] is not JsonValue visible || !visible.TryGetValue<bool>(out _)))
            add("SCHEMA", $"{where}.visible must be boolean.", id, index);
        if (value["offset"] is not null && !TryPoint(value["offset"], out _))
            add("SCHEMA", $"{where}.offset must contain integer x/y.", id, index);
        if (value["rotation"] is not null && (!Integer(value["rotation"], out var rotation) || rotation is not (0 or 90)))
            add("SCHEMA", $"{where}.rotation is invalid.", id, index);
    }

    private static void RequireClosed(JsonObject value, IEnumerable<string> fields, string where, Action<string, string, string?, int?> add)
    {
        var allowed = fields.ToHashSet(StringComparer.Ordinal);
        foreach (var field in value.Select(pair => pair.Key).Where(field => !allowed.Contains(field)))
            add("SCHEMA", $"{where} has unknown field {field}.", null, null);
    }

    private static string? Text(JsonObject value, string name) => value[name] is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
    private static bool Integer(JsonNode? node, out long value)
    {
        value = 0;
        return node is JsonValue scalar && scalar.TryGetValue<long>(out value);
    }
    private static bool TryPoint(JsonNode? node, out (long X, long Y) point)
    {
        point = default;
        if (node is not JsonObject value || value.Count != 2 || !Integer(value["x"], out var x) || !Integer(value["y"], out var y))
            return false;
        point = (x, y);
        return true;
    }
    private static string Key((long X, long Y) point) => point.X.ToString(System.Globalization.CultureInfo.InvariantCulture) + "," + point.Y.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static string NormalizeLibraryKey(string value) => value.Replace('\\', '/').Trim().TrimStart("./".ToCharArray());
}
