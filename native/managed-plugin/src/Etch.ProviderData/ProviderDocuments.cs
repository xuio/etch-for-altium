using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization.Metadata;

namespace Etch.ProviderData;

public static class ProviderDocuments
{
    public const string PlanSchema = "org.etch.library-plan";
    public const string SummarySchema = "org.etch.library-plan-summary";
    public const string ApprovalSchema = "org.etch.library-plan-approvals";
    public const string Version = "1.0.0";
    // An explicit resolver keeps programmatically-created JsonValue<T> nodes
    // serializable after the options become read-only on every supported .NET
    // runtime. Parsed JsonElement-backed nodes otherwise mask this requirement.
    private static readonly JsonSerializerOptions Compact = new() { WriteIndented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = true };
    private static readonly HashSet<string> Volatile = ["content_hash", "generated_utc", "observed_utc", "applied_utc", "model_path", "native_path", "model_asset_sha256", "raw_sha256", "model_checksum", "unique_id"];
    private static readonly HashSet<string> SortedByPayload = ["primitives", "approvals", "risks", "required_approvals", "ignore_changes"];

    public static JsonObject Read(string path)
    {
        var value = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject
            ?? throw new InvalidDataException($"Expected a JSON object: {path}");
        return value;
    }

    public static JsonNode Canonicalize(JsonNode? node, string? key = null)
    {
        if (node is JsonObject obj)
        {
            var track = TextOrNull(obj["kind"]) == "track" && obj["x1_internal"] is JsonNode && obj["y1_internal"] is JsonNode && obj["x2_internal"] is JsonNode && obj["y2_internal"] is JsonNode;
            var first = track ? (X: obj["x1_internal"]!.GetValue<int>(), Y: obj["y1_internal"]!.GetValue<int>()) : default;
            var second = track ? (X: obj["x2_internal"]!.GetValue<int>(), Y: obj["y2_internal"]!.GetValue<int>()) : default;
            var reverseTrack = track && (first.X > second.X || first.X == second.X && first.Y > second.Y);
            var result = new JsonObject();
            var kind = TextOrNull(obj["kind"]);
            var fullCircleArc = kind == "arc" && EquivalentDirection(obj["start_deg"], obj["end_deg"]);
            var name = TextOrNull(obj["name"]);
            // Only a parameter primitive gives "value" a meaning (and must hold text); in any other JSON
            // object (e.g. a profile exception {"value": 2600}) it is plain data.
            var textValue = kind == "parameter" ? obj["value"]?.GetValue<string>() : null;
            var urlParameter = kind == "parameter" && (textValue?.StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true || textValue?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true);
            var autoPositionedText = (kind is "parameter" or "designator") && obj["autoposition"]?.GetValue<bool>() == true;
            var hasSemanticFont = obj["font_spec"] is JsonObject;
            // Paste sized by percent: Altium derives the expansion from the percent, so it is not identity.
            var pastePercent = obj["paste_mask_percent"] is JsonNode;
            foreach (var pair in obj.OrderBy(value => value.Key, StringComparer.Ordinal))
            {
                if (Volatile.Contains(pair.Key))
                    continue;
                if (pastePercent && pair.Key == "paste_mask_expansion_internal")
                    continue;
                if (autoPositionedText && pair.Key == "at_internal")
                    continue;
                if (hasSemanticFont && pair.Key == "font_id")
                    continue;
                if (kind == "designator" && pair.Key == "read_only_state")
                    result[pair.Key] = 1;
                else if (kind == "parameter" && name == "Comment" && pair.Key == "area_color")
                    result[pair.Key] = 12632256;
                else if (urlParameter && pair.Key == "color")
                    result[pair.Key] = 8388608;
                else if (reverseTrack && pair.Key == "x1_internal")
                    result[pair.Key] = second.X;
                else if (reverseTrack && pair.Key == "y1_internal")
                    result[pair.Key] = second.Y;
                else if (reverseTrack && pair.Key == "x2_internal")
                    result[pair.Key] = first.X;
                else if (reverseTrack && pair.Key == "y2_internal")
                    result[pair.Key] = first.Y;
                else if (fullCircleArc && pair.Key == "start_deg")
                    result[pair.Key] = "0";
                else if (fullCircleArc && pair.Key == "end_deg")
                    result[pair.Key] = "360";
                else
                    result[pair.Key] = Canonicalize(pair.Value, pair.Key);
            }
            return result;
        }
        if (node is JsonArray array)
        {
            var values = array.Select(value => Canonicalize(value, key)).ToList();
            if (key is not null && SortedByPayload.Contains(key))
                values = values.OrderBy(value => CanonicalText(value, key), StringComparer.Ordinal).ToList();
            else
            {
                var field = key switch
                {
                    "resources" or "operations" => "address",
                    "assets" => "sha256",
                    "blockers" => "id",
                    "moved" => "from",
                    _ => null
                };
                if (field is not null && values.All(value => value is JsonObject item && item[field] is not null))
                    values = values.OrderBy(value => value![field]!.GetValue<string>(), StringComparer.Ordinal).ToList();
            }
            return new JsonArray(values.Select(value => value?.DeepClone()).ToArray());
        }
        if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text))
        {
            if (AngleField(key))
                return JsonValue.Create(CanonicalAngle(text))!;
            if (key == "map_as_string")
                return JsonValue.Create(CanonicalPinMap(text))!;
        }
        return node?.DeepClone() ?? JsonValue.Create((string?)null)!;
    }

    /// <summary>The library-state number rule shared with the Python hash (library_state._normalize): rewrites every
    /// integral number literal in place as an integer, so 60.0, 6e1 and 60 hash alike; non-integral numbers keep their
    /// text. Applied only where a library bundle or desired file is read (library.state), never inside Hash/Serialize:
    /// the generic canonical form of every other document stays byte-identical (site golden, F05G).</summary>
    public static JsonNode? NormalizeIntegralNumbers(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(pair => pair.Key).ToList())
                {
                    var child = obj[key];
                    var normalized = NormalizeIntegralNumbers(child);
                    if (!ReferenceEquals(child, normalized))
                        obj[key] = normalized;
                }
                return obj;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    var child = array[i];
                    var normalized = NormalizeIntegralNumbers(child);
                    if (!ReferenceEquals(child, normalized))
                        array[i] = normalized;
                }
                return array;
            case JsonValue scalar when TryIntegralNumber(scalar, out var integral):
                return JsonNode.Parse(integral);
            default:
                return node;
        }
    }

    private static bool TryIntegralNumber(JsonValue scalar, out string raw)
    {
        raw = "";
        if (scalar.GetValueKind() != JsonValueKind.Number)
            return false;
        var text = scalar.ToJsonString();
        if (text.IndexOfAny(['.', 'e', 'E']) < 0)
            return false;
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value != decimal.Truncate(value))
            return false;
        raw = value == 0m ? "0" : decimal.Truncate(value).ToString("0", CultureInfo.InvariantCulture);
        return true;
    }

    public static string Serialize(JsonNode value) => CanonicalText(value, null);

    public static string Hash(JsonNode value)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var stream = new HashingStream(hasher))
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
            WriteCanonical(writer, value, null);
        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    public static string LegacyMaterializingHash(JsonNode value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonicalize(value).ToJsonString(Compact)))).ToLowerInvariant();

    public static string QualifiedHash(JsonNode value) => "sha256:" + Hash(value);

    // Hash of one sub-tree (a settings family, a row list) in a fixed envelope. The envelope key must be one the
    // canonical writer does not interpret: under "value" (parameter text, string or null only) any object or array
    // threw "The node must be of type 'JsonValue'".
    public static string QualifiedNodeHash(JsonNode value) => QualifiedHash(new JsonObject { { "node", value.DeepClone() } });

    public static void StampAndWrite(string path, JsonObject value)
    {
        value["content_hash"] = QualifiedHash(value);
        Write(path, value);
    }

    public static void Write(string path, JsonNode value)
    {
        OutputFolderCore.RefuseDesignFile(path, "path");           // a JSON document never replaces a design file
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, value.ToJsonString(Indented), new UTF8Encoding(false));
        File.Move(temporary, path, true);
    }

    public static void WriteCompact(string path, JsonNode value)
    {
        OutputFolderCore.RefuseDesignFile(path, "path");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, value.ToJsonString(Compact), new UTF8Encoding(false));
        File.Move(temporary, path, true);
    }

    /// <summary>
    /// Stamp and write a library bundle from per-resource files. Loads one
    /// resource at a time — never a full-document JsonNode tree.
    /// </summary>
    public static string HashAndWriteBundleFromParts(string path, JsonObject fields, IReadOnlyList<(string Address, string Path)> resources)
    {
        if (fields.ContainsKey("resources") || fields.ContainsKey("content_hash"))
            throw new InvalidDataException("Streaming bundle fields must omit resources and content_hash.");
        var ordered = resources.OrderBy(item => item.Address, StringComparer.Ordinal).ToArray();
        var hash = HashBundleFromParts(fields, ordered);
        WriteBundleFromParts(path, fields, ordered, "sha256:" + hash);
        return hash;
    }

    public static string HashBundleFromParts(JsonObject fields, IReadOnlyList<(string Address, string Path)> resources)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var stream = new HashingStream(hasher))
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            foreach (var key in fields.Select(pair => pair.Key).Append("resources").Distinct(StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal))
            {
                if (Volatile.Contains(key))
                    continue;
                writer.WritePropertyName(key);
                if (key == "resources")
                {
                    writer.WriteStartArray();
                    foreach (var resource in resources)
                    {
                        var node = JsonNode.Parse(File.ReadAllText(resource.Path, Encoding.UTF8));
                        WriteCanonical(writer, node, "resources");
                    }
                    writer.WriteEndArray();
                }
                else
                    WriteCanonical(writer, fields[key], key);
            }
            writer.WriteEndObject();
        }
        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    private static void WriteBundleFromParts(string path, JsonObject fields, IReadOnlyList<(string Address, string Path)> resources, string contentHash)
    {
        OutputFolderCore.RefuseDesignFile(path, "path");                      // a bundle never replaces a design file
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var file = File.Create(temporary))
        using (var writer = new Utf8JsonWriter(file, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", fields["schema"]?.GetValue<string>());
            writer.WriteString("version", fields["version"]?.GetValue<string>());
            foreach (var pair in fields.Where(item => item.Key is not ("schema" or "version")))
            {
                writer.WritePropertyName(pair.Key);
                pair.Value?.WriteTo(writer);
            }
            writer.WritePropertyName("resources");
            writer.WriteStartArray();
            foreach (var resource in resources)
                writer.WriteRawValue(File.ReadAllText(resource.Path, Encoding.UTF8), true);
            writer.WriteEndArray();
            writer.WriteString("content_hash", contentHash);
            writer.WriteEndObject();
        }
        File.Move(temporary, path, true);
    }

    public static JsonObject CreatePlanSummary(JsonObject plan, string? phase = null)
    {
        RequirePlan(plan);
        var operations = plan["operations"]!.AsArray();
        var blockers = plan["blockers"]!.AsArray();
        var actionCounts = new JsonObject();
        foreach (var group in operations.GroupBy(item => item!["action"]!.GetValue<string>(), StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
            actionCounts[group.Key] = group.Count();
        var required = RequiredApprovalTuples(plan);
        var summary = new JsonObject
        {
            ["schema"] = SummarySchema,
            ["version"] = Version,
            ["phase"] = phase ?? "plan",
            ["plan_hash"] = QualifiedHash(plan),
            ["plan_content_hash"] = plan["content_hash"]?.DeepClone(),
            ["library_kind"] = plan["library_kind"]?.DeepClone(),
            ["source_snapshot"] = plan["source_snapshot"]?.DeepClone(),
            ["desired_hash"] = plan["desired_hash"]?.DeepClone(),
            ["observed_hash"] = plan["observed_hash"]?.DeepClone(),
            ["prior_state_hash"] = plan["prior_state_hash"]?.DeepClone(),
            ["allow_delete"] = plan["allow_delete"]?.DeepClone(),
            ["operation_count"] = operations.Count,
            ["change_count"] = operations.Count(item => IsChange(item!["action"]!.GetValue<string>())),
            ["blocker_count"] = blockers.Count,
            ["required_approval_count"] = required.Count,
            ["action_counts"] = actionCounts,
            ["touched_addresses"] = new JsonArray(operations.Where(item => IsChange(item!["action"]!.GetValue<string>()) || item["action"]!.GetValue<string>() is "blocked" or "conflict").Select(item => (JsonNode?)JsonValue.Create(item!["address"]!.GetValue<string>())).DistinctBy(item => item!.GetValue<string>(), StringComparer.Ordinal).OrderBy(item => item!.GetValue<string>(), StringComparer.Ordinal).ToArray()),
            ["plan_summary"] = plan["summary"]?.DeepClone(),
            ["side_effect_free"] = true
        };
        summary["content_hash"] = QualifiedHash(summary);
        return summary;
    }

    public static JsonObject CreateApprovalLedger(JsonObject plan)
    {
        RequirePlan(plan);
        var approvals = ApprovalTuples(plan);
        var ledger = new JsonObject
        {
            ["schema"] = ApprovalSchema,
            ["version"] = Version,
            ["plan_hash"] = QualifiedHash(plan),
            ["approval_count"] = approvals.Count,
            ["approvals"] = approvals
        };
        ledger["content_hash"] = QualifiedHash(ledger);
        return ledger;
    }

    public static JsonArray RequiredApprovalTuples(JsonObject plan)
    {
        var result = new List<JsonObject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in plan["operations"]?.AsArray() ?? [])
            foreach (var item in operation?["required_approvals"]?.AsArray() ?? [])
            {
                var tuple = item!.AsObject();
                var key = string.Join("\n", tuple["address"]?.GetValue<string>() ?? "", tuple["risk"]?.GetValue<string>() ?? "", tuple["before_hash"]?.GetValue<string>() ?? "", tuple["after_hash"]?.GetValue<string>() ?? "");
                if (seen.Add(key))
                    result.Add(tuple.DeepClone().AsObject());
            }
        return new JsonArray(result.OrderBy(item => item["address"]?.GetValue<string>(), StringComparer.Ordinal).ThenBy(item => item["risk"]?.GetValue<string>(), StringComparer.Ordinal).ThenBy(item => item["before_hash"]?.GetValue<string>() ?? "", StringComparer.Ordinal).ThenBy(item => item["after_hash"]?.GetValue<string>() ?? "", StringComparer.Ordinal).Select(item => (JsonNode)item).ToArray());
    }

    public static JsonArray ApprovalTuples(JsonObject plan)
    {
        var result = new List<JsonObject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(JsonNode? item)
        {
            if (item is not JsonObject tuple)
                return;
            var key = string.Join("\n", tuple["address"]?.GetValue<string>() ?? "", tuple["risk"]?.GetValue<string>() ?? "", tuple["before_hash"]?.GetValue<string>() ?? "", tuple["after_hash"]?.GetValue<string>() ?? "");
            if (seen.Add(key))
                result.Add(tuple.DeepClone().AsObject());
        }
        foreach (var item in plan["approvals"]?.AsArray() ?? [])
            Add(item);
        foreach (var item in RequiredApprovalTuples(plan))
            Add(item);
        return new JsonArray(result.OrderBy(item => item["address"]?.GetValue<string>(), StringComparer.Ordinal).ThenBy(item => item["risk"]?.GetValue<string>(), StringComparer.Ordinal).ThenBy(item => item["before_hash"]?.GetValue<string>() ?? "", StringComparer.Ordinal).ThenBy(item => item["after_hash"]?.GetValue<string>() ?? "", StringComparer.Ordinal).Select(item => (JsonNode)item).ToArray());
    }

    public static JsonArray ReadApprovalLedger(string path, JsonObject plan)
    {
        var ledger = Read(path);
        RequireStamped(ledger, ApprovalSchema);
        var expected = QualifiedHash(plan);
        if (ledger["plan_hash"]?.GetValue<string>() != expected)
            throw new InvalidDataException($"Approval ledger is bound to {ledger["plan_hash"]}, expected {expected}.");
        return ledger["approvals"]?.DeepClone().AsArray() ?? [];
    }

    public static JsonArray ReadApprovalLedger(string path)
    {
        var ledger = Read(path);
        RequireStamped(ledger, ApprovalSchema);
        return ledger["approvals"]?.DeepClone().AsArray() ?? [];
    }

    public static string NormalizePinMap(string value) => CanonicalPinMap(value);

    public static void VerifySummary(JsonObject plan, JsonObject summary)
    {
        RequireStamped(summary, SummarySchema);
        var expected = CreatePlanSummary(plan, summary["phase"]?.GetValue<string>());
        if (Hash(summary) != Hash(expected))
            throw new InvalidDataException("Plan summary does not reproduce from the full plan.");
    }

    public static void RequireStamped(JsonObject document, string? schema = null)
    {
        if (schema is not null && !IrNamespace.Matches(document["schema"]?.GetValue<string>(), schema))
            throw new InvalidDataException($"Expected schema {schema}.");
        var supplied = document["content_hash"]?.GetValue<string>();
        var actual = QualifiedHash(document);
        if (supplied != actual)
            throw new InvalidDataException($"Stale content hash: supplied {supplied ?? "<missing>"}, actual {actual}.");
    }

    private static void RequirePlan(JsonObject plan)
    {
        if (!IrNamespace.Matches(plan["schema"]?.GetValue<string>(), PlanSchema))
            throw new InvalidDataException($"Expected schema {PlanSchema}.");
        RequireStamped(plan, PlanSchema);
        if (plan["operations"] is not JsonArray || plan["blockers"] is not JsonArray)
            throw new InvalidDataException("Plan operations/blockers must be arrays.");
    }

    private static bool IsChange(string action) => action is "create" or "update" or "move" or "delete" or "state-update";
    private static bool AngleField(string? key) => key is "rotation_deg" or "hole_rotation_deg" or "start_deg" or "end_deg" or "model_planar_rotation" or "model_rotation";
    private static string CanonicalText(JsonNode? node, string? key)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
            WriteCanonical(writer, node, key);
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    // Hot path of every content hash: avoid per-value string allocations (inside Altium the
    // resulting GC pressure made a 6 MB bundle hash ~5x slower than standalone). Output bytes
    // and exceptions must stay identical to the historical writer; hashes are persisted.
    private static void WriteCanonical(Utf8JsonWriter writer, JsonNode? node, string? key)
    {
        if (node is null || node.GetValueKind() == JsonValueKind.Null)
        {
            writer.WriteNullValue();
            return;
        }
        if (node is JsonObject obj)
        {
            WriteCanonicalObject(writer, obj);
            return;
        }
        if (node is JsonArray array)
        {
            WriteCanonicalArray(writer, array, key);
            return;
        }
        var scalar = (JsonValue)node;
        if ((AngleField(key) || key == "map_as_string") && scalar.TryGetValue<string>(out var text))
        {
            if (AngleField(key))
                writer.WriteRawValue(JsonValue.Create(CanonicalAngle(text))!.ToJsonString(Compact), true);
            else
                writer.WriteRawValue(JsonValue.Create(CanonicalPinMap(text))!.ToJsonString(Compact), true);
            return;
        }
        scalar.WriteTo(writer, Compact);
    }

    private static void WriteCanonicalObject(Utf8JsonWriter writer, JsonObject obj)
    {
        var kindNode = obj["kind"];
        var track = StringEquals(kindNode, "track") && obj["x1_internal"] is JsonNode && obj["y1_internal"] is JsonNode && obj["x2_internal"] is JsonNode && obj["y2_internal"] is JsonNode;
        var first = track ? (X: obj["x1_internal"]!.GetValue<int>(), Y: obj["y1_internal"]!.GetValue<int>()) : default;
        var second = track ? (X: obj["x2_internal"]!.GetValue<int>(), Y: obj["y2_internal"]!.GetValue<int>()) : default;
        var reverseTrack = track && (first.X > second.X || first.X == second.X && first.Y > second.Y);
        var isArc = StringEquals(kindNode, "arc");
        var isParameter = StringEquals(kindNode, "parameter");
        var isDesignator = StringEquals(kindNode, "designator");
        var fullCircleArc = isArc && EquivalentDirection(obj["start_deg"], obj["end_deg"]);
        var commentName = StringEquals(obj["name"], "Comment");
        var valueNode = obj["value"];
        if (isParameter)
            RequireStringOrNull(valueNode);
        var urlParameter = false;
        if (isParameter && valueNode is not null)
        {
            var textValue = valueNode.GetValue<string>();
            urlParameter = textValue.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || textValue.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }
        var autoPositionedText = (isParameter || isDesignator) && obj["autoposition"]?.GetValue<bool>() == true;
        var hasSemanticFont = obj["font_spec"] is JsonObject;
        var pastePercent = obj["paste_mask_percent"] is JsonNode;
        var pairs = new KeyValuePair<string, JsonNode?>[obj.Count];
        var count = 0;
        foreach (var pair in obj)
            pairs[count++] = pair;
        Array.Sort(pairs, static (left, right) => string.CompareOrdinal(left.Key, right.Key));
        writer.WriteStartObject();
        foreach (var pair in pairs)
        {
            if (Volatile.Contains(pair.Key))
                continue;
            if (pastePercent && pair.Key == "paste_mask_expansion_internal")
                continue;
            if (autoPositionedText && pair.Key == "at_internal")
                continue;
            if (hasSemanticFont && pair.Key == "font_id")
                continue;
            writer.WritePropertyName(pair.Key);
            if (isDesignator && pair.Key == "read_only_state")
                writer.WriteRawValue("1", true);
            else if (isParameter && commentName && pair.Key == "area_color")
                writer.WriteRawValue("12632256", true);
            else if (urlParameter && pair.Key == "color")
                writer.WriteRawValue("8388608", true);
            else if (reverseTrack && pair.Key == "x1_internal")
                writer.WriteNumberValue(second.X);
            else if (reverseTrack && pair.Key == "y1_internal")
                writer.WriteNumberValue(second.Y);
            else if (reverseTrack && pair.Key == "x2_internal")
                writer.WriteNumberValue(first.X);
            else if (reverseTrack && pair.Key == "y2_internal")
                writer.WriteNumberValue(first.Y);
            else if (fullCircleArc && pair.Key == "start_deg")
                writer.WriteStringValue("0");
            else if (fullCircleArc && pair.Key == "end_deg")
                writer.WriteStringValue("360");
            else
                WriteCanonical(writer, pair.Value, pair.Key);
        }
        writer.WriteEndObject();
    }

    private static void WriteCanonicalArray(Utf8JsonWriter writer, JsonArray array, string? key)
    {
        writer.WriteStartArray();
        if (key is not null && SortedByPayload.Contains(key))
        {
            // Order by the canonical text (ordinal UTF-16, then position), rendering each item once.
            var rendered = new (byte[] Bytes, string Text, int Index)[array.Count];
            for (var index = 0; index < rendered.Length; index++)
            {
                var buffer = new ArrayBufferWriter<byte>();
                using (var itemWriter = new Utf8JsonWriter(buffer, WriterOptions))
                    WriteCanonical(itemWriter, array[index], key);
                var bytes = buffer.WrittenSpan.ToArray();
                rendered[index] = (bytes, Encoding.UTF8.GetString(bytes), index);
            }
            Array.Sort(rendered, static (left, right) =>
            {
                var order = string.CompareOrdinal(left.Text, right.Text);
                return order != 0 ? order : left.Index.CompareTo(right.Index);
            });
            foreach (var item in rendered)
                writer.WriteRawValue(item.Bytes, true);
            writer.WriteEndArray();
            return;
        }
        var field = key switch
        {
            "resources" or "operations" => "address",
            "assets" => "sha256",
            "blockers" => "id",
            "moved" => "from",
            _ => null
        };
        JsonNode?[] items = [.. array];
        if (field is not null && items.All(value => value is JsonObject item && item[field] is not null))
            items = [.. items.OrderBy(value => value![field]!.GetValue<string>(), StringComparer.Ordinal)];
        foreach (var item in items)
            WriteCanonical(writer, item, key);
        writer.WriteEndArray();
    }

    // node?.GetValue<string>() == expected without allocating the string for parsed values;
    // non-string nodes still throw exactly as GetValue<string>() does.
    private static bool StringEquals(JsonNode? node, string expected)
    {
        if (node is null)
            return false;
        if (node is JsonValue value && value.TryGetValue<JsonElement>(out var element))
            return element.ValueKind == JsonValueKind.String && element.ValueEquals(expected);
        // A non-text "kind"/"name" is plain data, not a primitive marker (it used to throw).
        return TextOrNull(node) == expected;
    }

    private static string? TextOrNull(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static void RequireStringOrNull(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<JsonElement>(out var element) && element.ValueKind == JsonValueKind.String)
            return;
        _ = node?.GetValue<string>();
    }

    private sealed class HashingStream(IncrementalHash hash) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException(); set => throw new NotSupportedException();
        }
        public override void Flush()
        {
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => hash.AppendData(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) => hash.AppendData(buffer);
    }
    private static string CanonicalPinMap(string value)
    {
        if (!Regex.IsMatch(value, @"^\s*\([^():,]+:[^():,]+\)(\s*,\s*\([^():,]+:[^():,]+\))*\s*$"))
            return value;
        return string.Join(",", Regex.Matches(value, @"\(([^():,]+):([^():,]+)\)").Select(match => (Left: match.Groups[1].Value.Trim(), Right: match.Groups[2].Value.Trim())).OrderBy(pair => pair.Left, StringComparer.Ordinal).ThenBy(pair => pair.Right, StringComparer.Ordinal).Select(pair => $"({pair.Left}:{pair.Right})"));
    }
    private static string CanonicalAngle(string value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var source) || !double.IsFinite(source))
            return value;
        var normalized = source % 360d;
        if (normalized < 0d)
            normalized += 360d;
        if (normalized == 0d && source != 0d)
            normalized = 360d;
        return normalized.ToString("R", CultureInfo.InvariantCulture);
    }
    private static bool EquivalentDirection(JsonNode? left, JsonNode? right)
    {
        if (left is null || right is null)
            return false;
        if (!double.TryParse(left.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var a) || !double.TryParse(right.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var b) || !double.IsFinite(a) || !double.IsFinite(b))
            return false;
        var delta = (a - b) % 360d;
        return Math.Abs(delta) < 1e-12 || Math.Abs(Math.Abs(delta) - 360d) < 1e-12;
    }
}
