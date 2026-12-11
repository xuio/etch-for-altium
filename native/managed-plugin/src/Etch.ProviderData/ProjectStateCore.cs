using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Project state file (OWN-1, owner H165): ownership of design.pcb resources of the state-backed kinds lives in
/// <c>&lt;project dir&gt;/.etch/state.json</c> (address -&gt; native id, readable name, last-applied hash) instead of an
/// "etch:" marker in the native object. Twin of src/etch_for_altium/project_state.py.
/// </summary>
public static class ProjectStateCore
{
    public const string Schema = "org.etch.project-state";
    public const string Version = "1.0.0";
    /// <summary>Kinds whose ownership is stored in the state file only (no "etch:" UniqueID is written for them).</summary>
    public static readonly IReadOnlySet<string> StateBacked = new SortedSet<string>(StringComparer.Ordinal) { "layer-stack", "polygon", "room" };

    public static bool IsStateBacked(string resourceType) => StateBacked.Contains(resourceType);

    /// <summary>The nearest directory at or above the PcbDoc (up to three levels) holding a .PrjPcb, else the PcbDoc's
    /// own directory; the state file is <c>.etch/state.json</c> in it.</summary>
    public static string DefaultPath(string pcbDocPath)
    {
        var start = Path.GetDirectoryName(Path.GetFullPath(pcbDocPath))!;
        var directory = start;
        for (var level = 0; level < 4 && directory is not null; level++)
        {
            if (Directory.EnumerateFiles(directory, "*.PrjPcb").Any())
                return Path.Combine(directory, ".etch", "state.json");
            directory = Path.GetDirectoryName(directory);
        }
        return Path.Combine(start, ".etch", "state.json");
    }

    public static JsonObject Empty() => new() { ["schema"] = Schema, ["version"] = Version, ["serial"] = 0L, ["resources"] = new JsonArray() };

    /// <summary>B12: the serial as a non-negative JSON integer, whatever CLR type backs the node. A JsonValue built in
    /// memory from an int (the empty state) answers TryGetValue&lt;long&gt; false, so the check reads the JSON number text.</summary>
    public static bool TrySerial(JsonNode? node, out long serial)
    {
        serial = 0;
        return node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.Number
            && long.TryParse(value.ToJsonString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out serial);
    }

    public static long Serial(JsonObject state) => TrySerial(state["serial"], out var serial) ? serial
        : throw new InvalidDataException("PROJECT_STATE_INVALID: serial must be a non-negative integer and resources a list");

    public static JsonObject Validate(JsonObject state)
    {
        if (state["schema"]?.GetValue<string>() != Schema || state["version"]?.GetValue<string>() != Version)
            throw new InvalidDataException("PROJECT_STATE_INVALID: unsupported project state schema or version");
        if (!TrySerial(state["serial"], out _) || state["resources"] is not JsonArray rows)
            throw new InvalidDataException("PROJECT_STATE_INVALID: serial must be a non-negative integer and resources a list");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in rows)
        {
            var address = node?["address"]?.GetValue<string>();
            if (string.IsNullOrEmpty(address) || !seen.Add(address))
                throw new InvalidDataException("PROJECT_STATE_INVALID: every resource row needs a unique address");
            if (!IsStateBacked(node!["resource_type"]?.GetValue<string>() ?? "") || node["ownership"]?.GetValue<string>() != "managed")
                throw new InvalidDataException($"PROJECT_STATE_INVALID: row {address} must be a managed state-backed resource");
        }
        return state;
    }

    /// <summary>The state at <paramref name="path"/>; a missing file is the empty state (serial 0).</summary>
    public static JsonObject Load(string? path)
    {
        if (path is null || !File.Exists(path))
            return Empty();
        return Validate(JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject
            ?? throw new InvalidDataException("PROJECT_STATE_INVALID: not a JSON object"));
    }

    private static JsonObject Body(JsonObject state)
    {
        var body = new JsonObject();
        foreach (var (key, value) in state)
            if (key != "content_hash")
                body[key] = value?.DeepClone();
        body["resources"] = new JsonArray(Rows(state).OrderBy(row => row["address"]!.GetValue<string>(), StringComparer.Ordinal)
            .Select(row => (JsonNode?)row.DeepClone()).ToArray());
        return body;
    }

    public static string Hash(JsonObject state) => DesignMerkle.QualifiedHash(Body(state));

    /// <summary>Canonical state (sorted rows, content hash) written through a temp file + replace; returns the hash.</summary>
    public static string Write(string path, JsonObject state)
    {
        var body = Body(Validate(state));
        var hash = DesignMerkle.QualifiedHash(body);
        body["content_hash"] = hash;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, DesignMerkle.CanonicalBytes(body).Concat("\n"u8.ToArray()).ToArray());
        File.Move(temporary, path, true);
        return hash;
    }

    private static IEnumerable<JsonObject> Rows(JsonObject state) => (state["resources"] as JsonArray ?? []).OfType<JsonObject>();

    public static string? NativeId(JsonObject resource) =>
        resource["altium"]?["properties"]?["native_unique_id"] is JsonValue value && value.TryGetValue<string>(out var id) && id.Length != 0 ? id : null;

    /// <summary>Observed index with ownership read from the state (state-backed kinds only); a state-backed resource the
    /// pull reports managed from an "etch:" marker without a state row is imported in memory and listed.</summary>
    public static (Dictionary<string, JsonObject> Index, List<string> Imported) Overlay(Dictionary<string, JsonObject> observed, JsonObject state)
    {
        var rows = Rows(state).ToDictionary(row => row["address"]!.GetValue<string>(), StringComparer.Ordinal);
        var index = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var imported = new List<string>();
        foreach (var (address, resource) in observed)
        {
            var current = resource;
            if (IsStateBacked(resource["resource_type"]?.GetValue<string>() ?? ""))
            {
                var nativeId = rows.TryGetValue(address, out var row) ? row["native_id"]?.GetValue<string>() : null;
                if (row is not null && (nativeId is null || nativeId == NativeId(resource)))
                {
                    if (resource["ownership"]?.GetValue<string>() != "managed")
                    {
                        current = resource.DeepClone().AsObject();
                        current["ownership"] = "managed";
                    }
                }
                else if (resource["ownership"]?.GetValue<string>() == "managed")
                    imported.Add(address);
            }
            index[address] = current;
        }
        imported.Sort(StringComparer.Ordinal);
        return (index, imported);
    }

    private static JsonObject Row(JsonObject resource) => new()
    {
        ["address"] = resource["address"]!.GetValue<string>(),
        ["resource_type"] = resource["resource_type"]!.GetValue<string>(),
        ["ownership"] = "managed",
        ["native_id"] = NativeId(resource),
        ["name"] = resource["spec"]?["name"] is JsonValue name && name.TryGetValue<string>(out var text) ? text : null,
        ["last_applied_hash"] = DesignMerkle.QualifiedHash(resource)
    };

    private static JsonObject With(JsonObject state, Dictionary<string, JsonObject> rows)
    {
        var result = state.DeepClone().AsObject();
        result["resources"] = new JsonArray(rows.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (JsonNode?)pair.Value).ToArray());
        result["serial"] = Serial(state) + 1;
        return result;
    }

    /// <summary>The state after an apply: every applied operation of a state-backed kind gets a managed row from the
    /// read-back resource (native id and name as found after save/reopen); plan imports are written too.</summary>
    public static JsonObject AfterApply(JsonObject state, JsonObject plan, Dictionary<string, JsonObject> after)
    {
        var rows = Rows(state).ToDictionary(row => row["address"]!.GetValue<string>(), row => row.DeepClone().AsObject(), StringComparer.Ordinal);
        var changed = false;
        foreach (var operation in (plan["operations"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var address = operation["address"]?.GetValue<string>();
            if (address is not null && operation["action"]?.GetValue<string>() == "delete" && !after.ContainsKey(address) && rows.Remove(address))
            {
                changed = true;  // an owned resource the apply removed leaves the state with it (POUR-WRITE1C)
                continue;
            }
            if (address is null || !after.TryGetValue(address, out var resource) || !IsStateBacked(resource["resource_type"]?.GetValue<string>() ?? ""))
                continue;
            rows[address] = Row(resource);
            changed = true;
        }
        foreach (var node in plan["state"]?["imported_in_memory"] as JsonArray ?? [])
        {
            var address = node?.GetValue<string>();
            if (address is not null && after.TryGetValue(address, out var resource) && !rows.ContainsKey(address))
            {
                rows[address] = Row(resource);
                changed = true;
            }
        }
        return changed ? With(state, rows) : state.DeepClone().AsObject();
    }

    /// <summary>The plan's state section (hashed with the plan).</summary>
    public static JsonObject PlanSection(JsonObject state, List<string> imported, bool importState) => new()
    {
        ["serial"] = Serial(state),
        ["hash"] = Hash(state),
        ["state_backed"] = new JsonArray(StateBacked.Select(kind => (JsonNode?)kind).ToArray()),
        ["imported_in_memory"] = new JsonArray(imported.Select(address => (JsonNode?)address).ToArray()),
        ["import_required"] = imported.Count != 0 && !importState
    };

    /// <summary>Whether every operation only writes ownership of a state-backed kind (adopt): the apply then writes the
    /// state file and never touches the native document.</summary>
    public static bool StateOnly(JsonObject plan) =>
        (plan["operations"] as JsonArray ?? []).OfType<JsonObject>().All(operation =>
            operation["action"]?.GetValue<string>() == "adopt"
            && operation["address"]?.GetValue<string>() is string address
            && (address == "pcb/layer-stack/physical" || address.StartsWith("pcb/room/", StringComparison.Ordinal)));
}
