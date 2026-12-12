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
    /// <summary>1.1.0 (AUTH2F, M3): board-rule rows. Reads 1.0.0 and 1.1.0, always writes 1.1.0 (project_state.VERSION);
    /// a build from before 1.1.0 refuses a 1.1.0 file, so the etch CLI and the host plugin are updated together.</summary>
    public const string Version = "1.1.0";

    public static readonly IReadOnlyList<string> ReadableVersions = ["1.0.0", Version];
    /// <summary>Kinds whose ownership is stored in the state file only (no "etch:" UniqueID is written for them).</summary>
    public static readonly IReadOnlySet<string> StateBacked = new SortedSet<string>(StringComparer.Ordinal) { "layer-stack", "polygon", "room" };

    public static bool IsStateBacked(string resourceType) => StateBacked.Contains(resourceType);

    /// <summary>A board design rule etch created on <c>etch board apply</c> (AUTH2, H254 authority): a record only, never a
    /// design.pcb resource, so it stays out of <see cref="StateBacked"/> (the plan hashes that set). Twin of
    /// project_state.BOARD_RULE.</summary>
    public const string BoardRule = "board-rule";

    /// <summary>Every kind a state row may hold (Validate): the state-backed kinds plus <see cref="BoardRule"/>.</summary>
    public static readonly IReadOnlySet<string> RecordedKinds = new SortedSet<string>(StateBacked, StringComparer.Ordinal) { BoardRule };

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
        if (state["schema"] is not JsonValue schema || !schema.TryGetValue<string>(out var schemaText) || schemaText != Schema)
            throw new InvalidDataException("PROJECT_STATE_INVALID: unsupported project state schema or version");
        var version = state["version"] is JsonValue versionNode && versionNode.TryGetValue<string>(out var versionText) ? versionText : null;
        if (version is null || !ReadableVersions.Contains(version))
            throw new InvalidDataException($"PROJECT_STATE_INVALID: project state version '{version}' is not one this etch reads "
                + $"({string.Join(", ", ReadableVersions)}); a newer etch wrote it: update the etch CLI and the host plugin together");
        if (!TrySerial(state["serial"], out _) || state["resources"] is not JsonArray rows)
            throw new InvalidDataException("PROJECT_STATE_INVALID: serial must be a non-negative integer and resources a list");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in rows)
        {
            var address = node?["address"]?.GetValue<string>();
            if (string.IsNullOrEmpty(address) || !seen.Add(address))
                throw new InvalidDataException("PROJECT_STATE_INVALID: every resource row needs a unique address");
            if (!RecordedKinds.Contains(node!["resource_type"]?.GetValue<string>() ?? "") || node["ownership"]?.GetValue<string>() != "managed")
                throw new InvalidDataException($"PROJECT_STATE_INVALID: row {address} must be a managed state-backed resource");
            if (node["resource_type"]?.GetValue<string>() == BoardRule)
                CheckBoardRuleRow(node.AsObject(), address);
        }
        return state;
    }

    /// <summary>AUTH2F L4: a board-rule row has a non-empty name and pcb, a fingerprint and the address they give
    /// (project_state._check_board_rule_row).</summary>
    private static void CheckBoardRuleRow(JsonObject row, string address)
    {
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var (name, pcb, fingerprint) = (Text(row["name"]), Text(row["pcb"]), Text(row["fingerprint"]));
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(pcb) || string.IsNullOrEmpty(fingerprint)
            || address != $"{BoardRule}/{pcb}/{name}")
            throw new InvalidDataException($"PROJECT_STATE_INVALID: board-rule row {address} needs a name, pcb and fingerprint "
                + "and the address board-rule/<pcb>/<name>");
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
        body["version"] = Version;
        body["resources"] = new JsonArray(Rows(state).OrderBy(row => row["address"]!.GetValue<string>(), StringComparer.Ordinal)
            .Select(row => (JsonNode?)row.DeepClone()).ToArray());
        return body;
    }

    public static string Hash(JsonObject state) => DesignMerkle.QualifiedHash(Body(state));

    /// <summary>Canonical state (sorted rows, content hash) written through a temp file + replace; returns the hash.
    /// The file carries <c>content_hash</c> like Python's project_state.write (its reader takes the hash from the file):
    /// both writers produce the same bytes (AUTH2D; Python writes design_merkle.canonical_bytes too, AUTH2F L1).</summary>
    public static string Write(string path, JsonObject state)
    {
        var body = Body(Validate(state));
        var hash = DesignMerkle.QualifiedHash(body);
        body["content_hash"] = hash;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, DesignMerkle.CanonicalBytes(body, false).Concat("\n"u8.ToArray()).ToArray());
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
        var pours = BindPolygons(observed, rows);
        var index = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var imported = new List<string>();
        foreach (var (address, resource) in observed)
        {
            var current = resource;
            if (IsStateBacked(resource["resource_type"]?.GetValue<string>() ?? ""))
            {
                var rowAddress = pours.TryGetValue(address, out var bound) ? bound
                    : resource["resource_type"]?.GetValue<string>() == "polygon" ? null : address;
                JsonObject? row = null;
                if (rowAddress is not null) rows.TryGetValue(rowAddress, out row);
                var nativeId = row?["native_id"]?.GetValue<string>();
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

    private static JsonObject Row(JsonObject resource, string? address = null)
    {
        var row = new JsonObject
        {
            ["address"] = address ?? resource["address"]!.GetValue<string>(),
            ["resource_type"] = resource["resource_type"]!.GetValue<string>(),
            ["ownership"] = "managed",
            ["native_id"] = NativeId(resource),
            ["name"] = resource["spec"]?["name"] is JsonValue name && name.TryGetValue<string>(out var text) ? text : null,
            ["last_applied_hash"] = DesignMerkle.QualifiedHash(resource)
        };
        if (resource["resource_type"]?.GetValue<string>() == "polygon")
            row["fingerprint"] = PolygonFingerprint(resource);
        return row;
    }

    /// <summary>A pour's identity (H165/H166, POUR-WRITE1E): net + layer + outline; never its name or address.
    /// Outline lengths (*_nm) count on the native grid (2.54 nm, POURCONV1): a declared 8000000 nm vertex reads back as
    /// 7999999 nm and is the same pour (the plan's SameNativeLength agrees); a read-back value snaps to itself.</summary>
    public static string PolygonFingerprint(JsonObject resource) => DesignMerkle.QualifiedHash(new JsonObject
    {
        ["net_address"] = resource["spec"]?["net_address"]?.DeepClone(),
        ["layer_id"] = resource["spec"]?["layer_id"]?.DeepClone(),
        ["boundary"] = SnapNativeLengths(resource["spec"]?["boundary"]?.DeepClone(), false)
    });

    /// <summary>The fingerprint before POURCONV1 (raw *_nm, no grid snap; twin of project_state._legacy_polygon_fingerprint).
    /// A state row written then still binds through it (BindPolygons) when the read-back value does not snap to itself;
    /// every state write re-keys it (AfterApply, RekeyLegacyRows).</summary>
    private static string LegacyPolygonFingerprint(JsonObject resource) => DesignMerkle.QualifiedHash(new JsonObject
    {
        ["net_address"] = resource["spec"]?["net_address"]?.DeepClone(),
        ["layer_id"] = resource["spec"]?["layer_id"]?.DeepClone(),
        ["boundary"] = resource["spec"]?["boundary"]?.DeepClone()
    });

    /// <summary>Every integer under a *_nm key rounded to the nearest native coordinate and back (twin of
    /// project_state._snap_native_lengths); values beyond the coordinate range stay as they are.</summary>
    private static JsonNode? SnapNativeLengths(JsonNode? node, bool length)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(pair => pair.Key).ToList())
                    obj[key] = SnapNativeLengths(obj[key]?.DeepClone(), length || key.EndsWith("_nm", StringComparison.Ordinal));
                return obj;
            case JsonArray array:
                for (var index = 0; index < array.Count; index++)
                    array[index] = SnapNativeLengths(array[index]?.DeepClone(), length);
                return array;
            case JsonValue value when length && value.GetValueKind() == System.Text.Json.JsonValueKind.Number && value.TryGetValue<long>(out var nm):
                try { return JsonValue.Create(LengthCore.CoordToNm(LengthCore.NmToCoord(nm))); }
                catch (LengthException) { return value; }
            default:
                return node;
        }
    }

    private static Dictionary<string, int> PourOrder(Dictionary<string, JsonObject> index)
    {
        var manager = index.Values.FirstOrDefault(resource => resource["resource_type"]?.GetValue<string>() == "polygon-manager");
        var order = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in manager?["spec"]?["order"] as JsonArray ?? [])
            if (node?.GetValue<string>() is { } address)
                order.TryAdd(address, order.Count);
        return order;
    }

    /// <summary>Observed polygon address -&gt; state row address (H215/H220, POUR-WRITE1G): by fingerprint first, then by
    /// address. A row keyed by a polygon's legacy raw-outline fingerprint (POURCONV2) keeps that polygon: legacy rows bind
    /// first, then grid-keyed rows (POURCONV3); within each pass equal fingerprints pair up in pour order with the rows in address order. A polygon held by one row
    /// is never taken by another. Plan (Overlay), removal and AfterApply bind through this one step (Python twin
    /// project_state.bind_polygons); the pull stays a pure board read.</summary>
    public static Dictionary<string, string> BindPolygons(Dictionary<string, JsonObject> observed, IReadOnlyDictionary<string, JsonObject> rows)
    {
        var order = PourOrder(observed);
        var polygons = observed.Where(pair => pair.Value["resource_type"]?.GetValue<string>() == "polygon").Select(pair => pair.Key)
            .OrderBy(a => order.GetValueOrDefault(a, order.Count)).ThenBy(a => a, StringComparer.Ordinal).ToList();
        var free = rows.Where(pair => pair.Value["resource_type"]?.GetValue<string>() == "polygon").Select(pair => pair.Key)
            .OrderBy(a => a, StringComparer.Ordinal).ToList();
        var bound = new Dictionary<string, string>(StringComparer.Ordinal);
        var grid = polygons.ToDictionary(a => a, a => PolygonFingerprint(observed[a]), StringComparer.Ordinal);
        foreach (var legacyPass in new[] { true, false })  // a row keyed before POURCONV1 (raw outline) first; AfterApply re-keys it
        {
            foreach (var address in polygons)
            {
                if (bound.ContainsKey(address)) continue;
                var fingerprint = legacyPass ? LegacyPolygonFingerprint(observed[address]) : grid[address];
                if (legacyPass && fingerprint == grid[address]) continue;
                var match = free.FirstOrDefault(a => RowFingerprint(rows[a]) == fingerprint);
                if (match is null) continue;
                bound[address] = match;
                free.Remove(match);
            }
        }
        foreach (var address in polygons)
        {
            if (bound.ContainsKey(address) || !free.Contains(address)) continue;
            bound[address] = address;
            free.Remove(address);
        }
        return bound;
    }

    private static string? RowFingerprint(JsonObject row) =>
        row["fingerprint"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>Every polygon row bound (BindPolygons) through its polygon's legacy raw-outline fingerprint gets the grid
    /// fingerprint in place, untouched pours too (POURCONV3; Python twin project_state.rekey_legacy_rows). Returns the count.</summary>
    public static int RekeyLegacyRows(Dictionary<string, JsonObject> rows, Dictionary<string, JsonObject> observed)
    {
        var count = 0;
        foreach (var (address, rowAddress) in BindPolygons(observed, rows))
        {
            var fingerprint = PolygonFingerprint(observed[address]);
            var current = RowFingerprint(rows[rowAddress]);
            if (current is null || current == fingerprint || current != LegacyPolygonFingerprint(observed[address])) continue;
            rows[rowAddress]["fingerprint"] = fingerprint;
            count++;
        }
        return count;
    }

    /// <summary>Declared pour address -&gt; read-back polygon, matched by fingerprint; equal fingerprints pair up in pour
    /// order (desired order with read-back order). Read-back polygons other state rows hold are never taken.</summary>
    private static Dictionary<string, JsonObject> BindPours(JsonObject plan, Dictionary<string, JsonObject> after,
        Dictionary<string, JsonObject> desired, HashSet<string> held)
    {
        var wanted = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var operation in (plan["operations"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var address = operation["address"]?.GetValue<string>();
            if (address is null || operation["action"]?.GetValue<string>() == "delete" || !desired.TryGetValue(address, out var source)
                || source["resource_type"]?.GetValue<string>() != "polygon")
                continue;
            var key = PolygonFingerprint(source);
            if (!wanted.TryGetValue(key, out var list)) wanted[key] = list = [];
            list.Add(address);
        }
        var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (address, resource) in after)
        {
            if (resource["resource_type"]?.GetValue<string>() != "polygon" || held.Contains(address))
                continue;
            var key = PolygonFingerprint(resource);
            if (!found.TryGetValue(key, out var list)) found[key] = list = [];
            list.Add(address);
        }
        var wantOrder = PourOrder(desired);
        var foundOrder = PourOrder(after);
        var bound = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var (key, addresses) in wanted)
        {
            var mine = addresses.OrderBy(a => wantOrder.GetValueOrDefault(a, wantOrder.Count)).ThenBy(a => a, StringComparer.Ordinal).ToList();
            var theirs = (found.GetValueOrDefault(key) ?? []).OrderBy(a => foundOrder.GetValueOrDefault(a, foundOrder.Count)).ThenBy(a => a, StringComparer.Ordinal).ToList();
            for (var i = 0; i < Math.Min(mine.Count, theirs.Count); i++)
                bound[mine[i]] = after[theirs[i]];
        }
        return bound;
    }

    private static JsonObject With(JsonObject state, Dictionary<string, JsonObject> rows)
    {
        var result = state.DeepClone().AsObject();
        result["resources"] = new JsonArray(rows.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (JsonNode?)pair.Value).ToArray());
        result["serial"] = Serial(state) + 1;
        return result;
    }

    /// <summary>The state after an apply: every applied operation of a state-backed kind gets a managed row from the
    /// read-back resource (native id and name as found after save/reopen); plan imports are written too.
    /// With the desired index, a pour (polygon) binds its read-back by fingerprint, never by name or address (POUR-WRITE1E).
    /// With the pre-apply observed index (<paramref name="before"/>), a pour operation on an observed polygon writes or
    /// drops the state row that polygon was bound to (BindPolygons): an update refreshes the row's fingerprint in place,
    /// a removal drops it (POUR-WRITE1G). Whenever the state is written, every row still keyed by a legacy raw-outline
    /// fingerprint is re-keyed to the grid one (RekeyLegacyRows against the read-back, POURCONV3).</summary>
    public static JsonObject AfterApply(JsonObject state, JsonObject plan, Dictionary<string, JsonObject> after,
        Dictionary<string, JsonObject>? desired = null, Dictionary<string, JsonObject>? before = null) =>
        AfterApply(state, plan, after, desired, before, out _);

    /// <summary>AfterApply with its rekeyed_rows count (Python twin project_state.after_apply_counted).</summary>
    public static JsonObject AfterApply(JsonObject state, JsonObject plan, Dictionary<string, JsonObject> after,
        Dictionary<string, JsonObject>? desired, Dictionary<string, JsonObject>? before, out int rekeyed)
    {
        rekeyed = 0;
        var rows = Rows(state).ToDictionary(row => row["address"]!.GetValue<string>(), row => row.DeepClone().AsObject(), StringComparer.Ordinal);
        var target = before is not null ? BindPolygons(before, rows) : new Dictionary<string, string>(StringComparer.Ordinal);
        string RowAddress(string address) => target.TryGetValue(address, out var row) ? row : address;
        var changed = false;
        Dictionary<string, JsonObject>? pours = null;
        if (desired is not null)
        {
            var planned = (plan["operations"] as JsonArray ?? []).OfType<JsonObject>().Select(op => op["address"]?.GetValue<string>())
                .Where(a => a is not null).Select(a => RowAddress(a!)).ToHashSet(StringComparer.Ordinal);
            var held = rows.Where(pair => pair.Value["resource_type"]?.GetValue<string>() == "polygon" && !planned.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            pours = BindPours(plan, after, desired, BindPolygons(after, held).Keys.ToHashSet(StringComparer.Ordinal));
        }
        foreach (var operation in (plan["operations"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var address = operation["address"]?.GetValue<string>();
            if (pours is not null && address is not null && operation["action"]?.GetValue<string>() != "delete"
                && desired!.TryGetValue(address, out var declared) && declared["resource_type"]?.GetValue<string>() == "polygon")
            {
                if (pours.TryGetValue(address, out var bound))
                {
                    rows[RowAddress(address)] = Row(bound, RowAddress(address));
                    changed = true;
                }
                continue;
            }
            if (address is not null && operation["action"]?.GetValue<string>() == "delete" && !after.ContainsKey(address) && rows.Remove(RowAddress(address)))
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
        if (changed) rekeyed = RekeyLegacyRows(rows, after);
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

    /// <summary>A board rule row's address: PcbDoc file name (lower case) + rule name (unique per board); never a
    /// designator. Twin of project_state.board_rule_address.</summary>
    public static string BoardRuleAddress(string pcb, string name) => $"{BoardRule}/{pcb.ToLowerInvariant()}/{name}";

    private static JsonNode? ScopeOrAll(JsonObject rule, string key) => rule.ContainsKey(key) ? rule[key]?.DeepClone() : "All";

    /// <summary>A board rule's identity beside its name: kind + both scopes as written (project_state.board_rule_fingerprint).</summary>
    public static string BoardRuleFingerprint(JsonObject rule) => DesignMerkle.QualifiedHash(new JsonObject
    {
        ["kind"] = rule["kind"]?.DeepClone(),
        ["scope1"] = ScopeOrAll(rule, "scope1"),
        ["scope2"] = ScopeOrAll(rule, "scope2")
    });

    /// <summary>The row etch records for a board rule it created (project_state.board_rule_row).</summary>
    public static JsonObject BoardRuleRow(string pcb, JsonObject rule)
    {
        var name = rule["name"]?.GetValue<string>() ?? throw new InvalidDataException("PROJECT_STATE_INVALID: a board rule needs a name");
        return new JsonObject
        {
            ["address"] = BoardRuleAddress(pcb, name), ["resource_type"] = BoardRule, ["ownership"] = "managed",
            ["native_id"] = null, ["name"] = name, ["kind"] = rule["kind"]?.DeepClone(), ["pcb"] = pcb.ToLowerInvariant(),
            ["fingerprint"] = BoardRuleFingerprint(rule)
        };
    }

    /// <summary>Rule name -&gt; row of the board rules etch created on this PcbDoc (project_state.board_rules).</summary>
    public static Dictionary<string, JsonObject> BoardRules(JsonObject? state, string pcb)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (state is null)
            return result;
        foreach (var row in Rows(state))
            if (row["resource_type"]?.GetValue<string>() == BoardRule && row["pcb"]?.GetValue<string>() == pcb.ToLowerInvariant()
                && row["name"]?.GetValue<string>() is { } name)
                result[name] = row;
        return result;
    }

    /// <summary>The state after <c>etch board apply</c> wrote rules: a row per rule etch created, the row of each removed
    /// rule dropped; serial + 1 only when a row changed (project_state.with_board_rules).</summary>
    public static JsonObject WithBoardRules(JsonObject state, string pcb, IEnumerable<JsonObject> created, IEnumerable<string> removed)
    {
        var rows = Rows(state).ToDictionary(row => row["address"]!.GetValue<string>(), row => (JsonObject)row.DeepClone(), StringComparer.Ordinal);
        var before = rows.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var name in removed)
            rows.Remove(BoardRuleAddress(pcb, name));
        foreach (var rule in created)
        {
            var row = BoardRuleRow(pcb, rule);
            rows[row["address"]!.GetValue<string>()] = row;
        }
        var changed = rows.Count != before.Count
            || rows.Any(pair => !before.TryGetValue(pair.Key, out var old) || !JsonNode.DeepEquals(old, pair.Value));
        return changed ? With(state, rows) : state.DeepClone().AsObject();
    }
}
