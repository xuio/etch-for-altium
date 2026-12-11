using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Offline schematic compile check for a sheet-drawing book: the naming rules Altium's compiler applies,
/// so the errors a live compile reports (eError_MultipleNamesForNet, a misnamed harness definition file)
/// show before any document is written. One net-naming model for every sheet of the hierarchy
/// (Automatic net-identifier scope resolves to Hierarchical in a book with sheet symbols): a net is
/// named by every net label, power port, port and sheet entry on it, and each wire that meets a harness
/// connector entry is a harness member net named carrier.entry by the harness port or harness sheet entry
/// the connector's signal harness reaches. Sheets connect only through a port and its sheet entry, which
/// carry the same name (SHEET_ENTRY_PORT_MISMATCH), so a net that is consistently named on every sheet is
/// consistently named across the hierarchy, and the check runs per sheet.
/// </summary>
public static class SheetNetNamingCore
{
    private sealed record Name(string Value, string Source, string? ObjectId);

    public static void Check(JsonObject plan, IReadOnlyList<(string PageKey, string DocName, JsonArray Objects)> sheets, Action<string, string, string?, string?> add)
    {
        CheckHarnessFiles(plan, sheets, add);
        foreach (var sheet in sheets)
            CheckSheet(sheet.PageKey, sheet.Objects, Members(plan), add);
    }

    // B3: Altium stores a harness definition in <source sheet>.Harness; any other leaf name is not found at compile.
    private static void CheckHarnessFiles(JsonObject plan, IReadOnlyList<(string PageKey, string DocName, JsonArray Objects)> sheets, Action<string, string, string?, string?> add)
    {
        if (plan["harness_definitions"] is not JsonArray rows)
            return;
        foreach (var row in rows.OfType<JsonObject>())
        {
            if (Text(row, "name") is not { } name || Text(row, "file_name") is not { } file || !file.EndsWith(".Harness", StringComparison.OrdinalIgnoreCase))
                continue;
            var sources = sheets.Where(s => s.Objects.OfType<JsonObject>().Any(o => Text(o, "kind") == "harness_connector" && Text(o, "harness_type") == name))
                .Select(s => Path.GetFileNameWithoutExtension(s.DocName) + ".Harness").ToList();
            if (sources.Count > 0 && !sources.Contains(file, StringComparer.OrdinalIgnoreCase))
                add("HARNESS_FILE_NOT_SHEET_NAMED", $"Harness definition {name} is in {file}; Altium reads it from its source sheet's definition file ({string.Join(" or ", sources)}).", null, name);
        }
    }

    private static Dictionary<string, List<string>> Members(JsonObject plan) =>
        (plan["harness_definitions"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Where(x => Text(x, "name") is not null && x["entries"] is JsonArray)
            .GroupBy(x => Text(x, "name")!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => ((JsonArray)g.First()["entries"]!).Select(e => e is JsonValue v && v.TryGetValue<string>(out var t) ? t : null).Where(t => t is not null).Select(t => t!).ToList(), StringComparer.Ordinal);

    // B5/B6: every naming object on one sheet net must give it the same name.
    private static void CheckSheet(string page, JsonArray objects, Dictionary<string, List<string>> members, Action<string, string, string?, string?> add)
    {
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        string Find(string key)
        {
            if (!parent.TryGetValue(key, out var up))
                return parent[key] = key;
            return up == key ? key : parent[key] = Find(up);
        }
        void Union(string a, string b) => parent[Find(a)] = Find(b);

        var segments = new List<(string Wire, (long X, long Y) A, (long X, long Y) B)>();
        foreach (var wire in objects.OfType<JsonObject>().Where(x => Text(x, "kind") == "wire"))
        {
            var key = "w:" + (Text(wire, "id") ?? segments.Count.ToString());
            var points = (wire["vertices"] as JsonArray ?? new JsonArray()).Select(v => Point(v, out var p) ? p : ((long, long)?)null).Where(p => p is not null).Select(p => p!.Value).ToList();
            Find(key);
            for (var n = 0; n < points.Count; n++)
            {
                Union(key, PointKey(points[n]));
                if (n > 0)
                    segments.Add((key, points[n - 1], points[n]));
            }
        }
        // A wire end on another wire's segment is an Altium auto-junction; so is a junction on crossing wires.
        void Attach(string node, (long X, long Y) at)
        {
            Union(node, PointKey(at));
            foreach (var segment in segments.Where(s => OnSegment(at, s.A, s.B)))
                Union(node, segment.Wire);
        }
        foreach (var segment in segments.ToList())
        {
            Attach(segment.Wire, segment.A);
            Attach(segment.Wire, segment.B);
        }
        foreach (var junction in objects.OfType<JsonObject>().Where(x => Text(x, "kind") == "junction"))
            if (Point(junction["at"], out var at))
                Attach(PointKey(at), at);

        var names = new List<(string Node, Name Name)>();
        var harnessTypesWithHarness = objects.OfType<JsonObject>().Where(x => Text(x, "kind") == "signal_harness").Select(x => Text(x, "harness_type")).Where(x => x is not null).ToHashSet(StringComparer.Ordinal);
        var carriers = new List<(string Type, string Name, string? Id, string Source)>();
        var index = 0;
        foreach (var item in objects.OfType<JsonObject>())
        {
            var kind = Text(item, "kind");
            var id = Text(item, "id");
            var node = $"o:{index++}";
            switch (kind)
            {
                case "net_label" when Text(item, "target_kind") != "bus" && Text(item, "net") is { } net && Point(item["at"], out var at):
                    Attach(node, at);
                    names.Add((node, new Name(net, $"net label {id}", id)));
                    break;
                case "power_port" when Text(item, "net") is { } net && Point(item["at"], out var at):
                    Attach(node, at);
                    names.Add((node, new Name(net, $"power port {id}", id)));
                    break;
                case "port" when Text(item, "name") is { } portName && Point(item["at"], out var at):
                    if (Text(item, "harness_type") is { } portType)
                    {
                        carriers.Add((portType, portName, id, $"harness port {portName}"));
                        break;
                    }
                    Attach(node, at);
                    if (Long(item["width"], out var width))
                        Attach(node, (at.X + width, at.Y));
                    names.Add((node, new Name(portName, $"port {portName}", id)));
                    break;
                case "sheet_symbol" when Point(item["at"], out var at) && item["size"] is JsonObject size && Long(size["w"], out var w) && Long(size["h"], out var h):
                    foreach (var entry in (item["entries"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                    {
                        if (Text(entry, "name") is not { } entryName || !Long(entry["offset"], out var offset))
                            continue;
                        if (Text(entry, "harness_type") is { } entryType)
                        {
                            carriers.Add((entryType, entryName, id, $"harness sheet entry {id}.{entryName}"));
                            continue;
                        }
                        (long X, long Y)? contact = Text(entry, "side") switch
                        {
                            "left" => (at.X, at.Y + h - offset),
                            "right" => (at.X + w, at.Y + h - offset),
                            "top" => (at.X + offset, at.Y + h),
                            "bottom" => (at.X + offset, at.Y),
                            _ => null
                        };
                        if (contact is null)
                            continue;
                        var entryNode = $"{node}:{entryName}";
                        Attach(entryNode, contact.Value);
                        names.Add((entryNode, new Name(entryName, $"sheet entry {id}.{entryName}", id)));
                    }
                    break;
            }
        }
        // Harness connector entries: member nets, named by the carrier the signal harness reaches.
        foreach (var connector in objects.OfType<JsonObject>().Where(x => Text(x, "kind") == "harness_connector"))
        {
            if (Text(connector, "harness_type") is not { } type || !Point(connector["at"], out var at) || connector["size"] is not JsonObject size || !Long(size["w"], out var w))
                continue;
            var linked = harnessTypesWithHarness.Contains(type) ? carriers.Where(c => c.Type == type).ToList() : [];
            foreach (var entry in (connector["entries"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                if (Text(entry, "name") is not { } member || !Long(entry["offset"], out var offset))
                    continue;
                var node = $"hc:{Text(connector, "id")}:{member}";
                Attach(node, (Text(connector, "side") == "right" ? at.X + w : at.X, at.Y - offset));
                foreach (var carrier in linked)
                    if (!members.TryGetValue(type, out var declared) || declared.Contains(member))
                        names.Add((node, new Name($"{carrier.Name}.{member}", $"{carrier.Source} member {member}", carrier.Id)));
            }
        }

        foreach (var net in names.GroupBy(x => Find(x.Node), StringComparer.Ordinal))
        {
            var distinct = net.Select(x => x.Name).GroupBy(x => x.Value, StringComparer.Ordinal).ToList();
            if (distinct.Count < 2)
                continue;
            // Point at the label or power port that disagrees with the structural (port/entry/harness) name.
            static bool Placed(Name x) => x.Source.StartsWith("net label", StringComparison.Ordinal) || x.Source.StartsWith("power port", StringComparison.Ordinal);
            var structural = net.Select(x => x.Name).Where(x => !Placed(x)).Select(x => x.Value).ToHashSet(StringComparer.Ordinal);
            var explicitName = net.Select(x => x.Name).FirstOrDefault(x => Placed(x) && !structural.Contains(x.Value))
                ?? net.Select(x => x.Name).FirstOrDefault(Placed) ?? net.First().Name;
            var listing = string.Join("; ", distinct.Select(g => $"{g.Key} ({string.Join(", ", g.Select(x => x.Source).Distinct())})"));
            add("NET_MULTIPLE_NAMES", $"Net has {distinct.Count} names, Altium compile reports eError_MultipleNamesForNet: {listing}. Keep one naming object per net (drop labels where a harness, port or sheet entry names it).", page, explicitName.ObjectId);
        }
        CheckPortLabelNames(page, names, Find, add);
    }

    // SHEET-PORT3 (BENCH1R-1H Flag 3): Altium does not join a port and a net label of the same name on one
    // sheet (the live compile kept them apart), so a same-name label is joined to the port only by a wire.
    private static void CheckPortLabelNames(string page, List<(string Node, Name Name)> names, Func<string, string> find, Action<string, string, string?, string?> add)
    {
        var portNets = names.Where(x => x.Name.Source.StartsWith("port ", StringComparison.Ordinal))
            .GroupBy(x => x.Name.Value, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => find(x.Node)).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var (node, name) in names.Where(x => x.Name.Source.StartsWith("net label", StringComparison.Ordinal)))
            if (portNets.TryGetValue(name.Value, out var roots) && !roots.Contains(find(node)))
                add("PORT_LABEL_SAME_NAME", $"{name.Source} and port {name.Value} share a name on one sheet but are not joined: Altium does not connect a port and a net label by name on the same sheet. Draw a wire from the label's net to the port, or use the one port and drop the label.", page, name.ObjectId);
    }

    private static string PointKey((long X, long Y) p) => $"p:{p.X},{p.Y}";

    private static bool OnSegment((long X, long Y) p, (long X, long Y) a, (long X, long Y) b) =>
        (a.X == b.X && p.X == a.X && p.Y >= Math.Min(a.Y, b.Y) && p.Y <= Math.Max(a.Y, b.Y))
        || (a.Y == b.Y && p.Y == a.Y && p.X >= Math.Min(a.X, b.X) && p.X <= Math.Max(a.X, b.X));

    private static string? Text(JsonObject row, string name) => row[name] is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;

    private static bool Long(JsonNode? value, out long number)
    {
        number = 0;
        return value is JsonValue scalar && scalar.TryGetValue(out number);
    }

    private static bool Point(JsonNode? value, out (long X, long Y) point)
    {
        point = default;
        if (value is not JsonObject row || !Long(row["x"], out var x) || !Long(row["y"], out var y))
            return false;
        point = (x, y);
        return true;
    }
}
