using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>
/// Native source-topology projection for buses and signal harnesses.  This is
/// deliberately separate from Altium's flattened compiler graph: both views
/// are retained so a review can distinguish a source-structure edit from its
/// compiled-net impact.
/// </summary>
internal static class SchematicTopologyActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.topology.inspect params", "project_path", "compile", "artifact_path");
        var project = WorkspaceActions.ResolveProject(parameters);
        var paths = Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Where(path => !string.IsNullOrWhiteSpace(path) && path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            .Select(path => path!).ToArray();
        AutomationModule.LeaseDocumentPaths(paths);
        if (JsonFields.Bool(parameters, "compile", true))
        {
            // The old direct DM_Compile returned correct topology but could
            // leave a newly opened candidate sheet dirty and unleased. Reuse
            // the guarded native compile/readback path so transient generated
            // parameters are checked against the saved bytes before cleanup.
            var compiled = JsonSerializer.SerializeToElement(WorkspaceActions.Compile(client,
                JsonSerializer.SerializeToElement(new
                {
                    project_path = project.DM_ProjectFullPath(),
                    load_mode = "shown_loaded",
                    require_nonvacuous = true,
                    include_connectivity = true,
                    include_harness_definitions = true
                }, JsonOptions.Default),
                includeDiagnostics: false), JsonOptions.Default);
            project = WorkspaceActions.ResolveProject(parameters);
            var topology = Build(client, project, paths, compiled.GetProperty("harness_definitions"), compiled.GetProperty("connectivity"));
            return InspectionArtifacts.Complete(parameters, topology);
        }
        return InspectionArtifacts.Complete(parameters, Build(client, project));
    }

    internal static object Build(IClient client, IProject project)
    {
        var logicalDocuments = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)).Where(value => value is not null).Cast<IDocument>().ToArray();
        var schematicPaths = logicalDocuments.Select(value => value.DM_FullPath()).Where(path => path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) && File.Exists(path)).ToArray();
        var harnessInspection = JsonSerializer.SerializeToElement(WorkspaceActions.BuildHarnessInspection(project, logicalDocuments), JsonOptions.Default);
        var connectivity = JsonSerializer.SerializeToElement(ConnectivityActions.BuildCompiledSchematic(project), JsonOptions.Default);
        return Build(client, project, schematicPaths, harnessInspection, connectivity);
    }

    /// <summary>Builds topology from caller-owned projections so project.review never repeats compiled-project walks.</summary>
    internal static object Build(IClient client, IProject project, IReadOnlyList<string> schematicPaths, JsonElement harnessInspection, JsonElement connectivity)
    {
        var documents = schematicPaths.Select(path => DocumentTopology(client, path)).ToList();
        var definitions = harnessInspection.TryGetProperty("definitions", out var definitionsValue) ? definitionsValue.EnumerateArray().Select(value => value.Clone()).OrderBy(Canonical, StringComparer.Ordinal).ToArray() : [];
        var compiledHarnessDocuments = harnessInspection.GetProperty("documents").EnumerateArray().Select(value => value.Clone()).OrderBy(Canonical, StringComparer.Ordinal).ToArray();
        var compiledHarnessNets = connectivity.GetProperty("nets").EnumerateArray().Where(IsHarnessNet).Select(NormalizeCompiledHarnessNet).OrderBy(Canonical, StringComparer.Ordinal).ToArray();
        var orderedDocuments = documents.OrderBy(Canonical, StringComparer.Ordinal).ToArray();
        var semantic = new
        {
            documents = orderedDocuments,
            harness_definitions = definitions,
            compiled_harness_documents = compiledHarnessDocuments,
            compiled_harness_nets = compiledHarnessNets
        };
        return new
        {
            schema = "org.etch.schematic-topology",
            version = "1.0.0",
            project_path = project.DM_ProjectFullPath(),
            compiled = true,
            semantic.documents,
            semantic.harness_definitions,
            harness_definitions_available = harnessInspection.GetProperty("definitions_available").GetBoolean(),
            harness_definition_error = Text(harnessInspection, "definition_error"),
            semantic.compiled_harness_documents,
            semantic.compiled_harness_nets,
            topology_hash = HashJson(JsonSerializer.SerializeToElement(semantic, JsonOptions.Default)),
            authority = "AD26 typed SchDoc buses/bus entries/signal harnesses/harness connectors plus IBoardProject harness definitions and compiled EDP harness nets"
        };
    }

    internal static object Diff(JsonElement before, JsonElement after)
    {
        RequireTopology(before);
        RequireTopology(after);
        var categories = new[] { "buses", "bus_entries", "signal_harnesses", "harness_connectors" };
        var changes = new List<object>();
        foreach (var category in categories)
        {
            var old = Entities(before, category);
            var current = Entities(after, category);
            foreach (var key in old.Keys.Union(current.Keys, StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal))
            {
                old.TryGetValue(key, out var left);
                current.TryGetValue(key, out var right);
                if (left.ValueKind == JsonValueKind.Undefined)
                {
                    changes.Add(Change(category, key, "added", null, right, []));
                    continue;
                }
                if (right.ValueKind == JsonValueKind.Undefined)
                {
                    changes.Add(Change(category, key, "removed", left, null, []));
                    continue;
                }
                if (Canonical(left) == Canonical(right))
                    continue;
                changes.Add(Change(category, key, "modified", left, right, ChangedFields(left, right)));
            }
        }
        AddFlatChanges(changes, "harness_definitions", before.GetProperty("harness_definitions"), after.GetProperty("harness_definitions"), "harness_id");
        AddFlatChanges(changes, "compiled_harness_documents", before.GetProperty("compiled_harness_documents"), after.GetProperty("compiled_harness_documents"), "path");
        AddFlatChanges(changes, "compiled_harness_nets", before.GetProperty("compiled_harness_nets"), after.GetProperty("compiled_harness_nets"), "full_name", "name");
        var byCategory = changes.GroupBy(value => Text(JsonSerializer.SerializeToElement(value, JsonOptions.Default), "category") ?? "").ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        return new
        {
            changed = changes.Count > 0,
            change_count = changes.Count,
            changes,
            summary = new
            {
                buses = byCategory.GetValueOrDefault("buses"),
                bus_entries = byCategory.GetValueOrDefault("bus_entries"),
                signal_harnesses = byCategory.GetValueOrDefault("signal_harnesses"),
                harness_connectors = byCategory.GetValueOrDefault("harness_connectors"),
                harness_definitions = byCategory.GetValueOrDefault("harness_definitions"),
                compiled_harness_documents = byCategory.GetValueOrDefault("compiled_harness_documents"),
                compiled_harness_nets = byCategory.GetValueOrDefault("compiled_harness_nets")
            },
            authority = "stable-ID, reorder-insensitive native source-topology diff with independent compiled-harness-net impact"
        };
    }

    private static object DocumentTopology(IClient client, string path)
    {
        var primitives = new List<JsonElement>();
        var offset = 0;
        string? sha256 = null;
        while (true)
        {
            var request = JsonSerializer.SerializeToElement(new
            {
                path,
                include_primitives = true,
                page_offset = offset,
                page_limit = 5000
            }, JsonOptions.Default);
            var page = JsonSerializer.SerializeToElement(SchematicActions.Inspect(client, request), JsonOptions.Default);
            sha256 ??= Text(page, "sha256");
            primitives.AddRange(page.GetProperty("primitives").EnumerateArray().Select(value => value.Clone()));
            var returned = page.GetProperty("primitive_page").GetProperty("returned").GetInt32();
            var total = page.GetProperty("primitive_page").GetProperty("total").GetInt32();
            offset += returned;
            if (offset >= total)
                break;
            if (returned == 0)
                throw new ApiException(422, "SCHEMATIC_TOPOLOGY_PAGING_STALLED", path, new
                {
                    offset,
                    total
                });
        }
        var buses = primitives.Where(value => Kind(value) == "bus").ToArray();
        var busEntries = primitives.Where(value => Kind(value) == "bus-entry").ToArray();
        var wires = primitives.Where(value => Kind(value) == "wire").ToArray();
        var signalHarnesses = primitives.Where(value => Kind(value) == "signal-harness").ToArray();
        var connectors = primitives.Where(value => Kind(value) == "harness-connector").ToArray();
        var labels = primitives.Where(value => Kind(value) is "net-label" or "port" or "power-port").Select(Label).OrderBy(Canonical, StringComparer.Ordinal).ToArray();
        var normalizedBuses = buses.Select(bus => new
        {
            stable_id = Identity(bus),
            vertices = Vertices(bus),
            bus_entries = busEntries.Where(entry => EntryPoints(entry).Any(point => OnPolyline(point, Vertices(bus)))).Select(Identity).OrderBy(value => value, StringComparer.Ordinal).ToArray(),
            labels = labels.Where(label => OnPolyline(Point(JsonSerializer.SerializeToElement(label, JsonOptions.Default).GetProperty("at")), Vertices(bus))).Select(label => JsonSerializer.SerializeToElement(label, JsonOptions.Default).GetProperty("name").GetString()).Where(value => !string.IsNullOrWhiteSpace(value)).OrderBy(value => value, StringComparer.Ordinal).ToArray()
        }).OrderBy(Canonical, StringComparer.Ordinal).ToArray();
        var normalizedEntries = busEntries.Select(entry => new
        {
            stable_id = Identity(entry),
            endpoints = EntryPoints(entry),
            buses = buses.Where(bus => EntryPoints(entry).Any(point => OnPolyline(point, Vertices(bus)))).Select(Identity).OrderBy(value => value, StringComparer.Ordinal).ToArray(),
            wires = wires.Where(wire => EntryPoints(entry).Any(point => OnPolyline(point, Vertices(wire)))).Select(Identity).OrderBy(value => value, StringComparer.Ordinal).ToArray(),
            labels = labels.Where(label => EntryPoints(entry).Contains(Point(JsonSerializer.SerializeToElement(label, JsonOptions.Default).GetProperty("at")))).Select(label => JsonSerializer.SerializeToElement(label, JsonOptions.Default).GetProperty("name").GetString()).Where(value => !string.IsNullOrWhiteSpace(value)).OrderBy(value => value, StringComparer.Ordinal).ToArray()
        }).OrderBy(Canonical, StringComparer.Ordinal).ToArray();
        var connectorEntries = connectors.SelectMany(connector => ConnectorEntries(connector).Select(entry => new { connector = Identity(connector), entry })).ToArray();
        string? EffectiveHarnessType(JsonElement signal)
        {
            var vertices = Vertices(signal);
            var types = connectors.Where(connector => OnPolyline(ConnectorPort(connector), vertices)).Select(connector => Text(connector.GetProperty("specific"), "harness_type") ?? Text(connector.GetProperty("specific"), "name")).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
            return types.Length == 1 ? types[0] : Text(signal.GetProperty("specific"), "harness_type");
        }
        var normalizedSignals = signalHarnesses.Select(signal => new
        {
            stable_id = Identity(signal),
            harness_type = EffectiveHarnessType(signal),
            native_harness_type = Text(signal.GetProperty("specific"), "harness_type"),
            vertices = Vertices(signal),
            connectors = connectors.Where(connector => OnPolyline(ConnectorPort(connector), Vertices(signal))).Select(Identity).OrderBy(value => value, StringComparer.Ordinal).ToArray(),
            connector_entries = connectorEntries.Where(value => OnPolyline(value.entry.Location, Vertices(signal))).Select(value => value.connector + "/" + value.entry.StableId).OrderBy(value => value, StringComparer.Ordinal).ToArray(),
            labels = labels.Where(label => OnPolyline(Point(JsonSerializer.SerializeToElement(label, JsonOptions.Default).GetProperty("at")), Vertices(signal))).Select(label => JsonSerializer.SerializeToElement(label, JsonOptions.Default).GetProperty("name").GetString()).Where(value => !string.IsNullOrWhiteSpace(value)).OrderBy(value => value, StringComparer.Ordinal).ToArray()
        }).OrderBy(Canonical, StringComparer.Ordinal).ToArray();
        var normalizedConnectors = connectors.Select(connector => new
        {
            stable_id = Identity(connector),
            name = Text(connector.GetProperty("specific"), "name"),
            harness_type = Text(connector.GetProperty("specific"), "harness_type"),
            at = Point(connector.GetProperty("location")),
            width_internal = Int(connector.GetProperty("specific"), "width_internal"),
            height_internal = Int(connector.GetProperty("specific"), "height_internal"),
            harness_port = ConnectorPort(connector),
            signal_harnesses = signalHarnesses.Where(signal => OnPolyline(ConnectorPort(connector), Vertices(signal))).Select(Identity).OrderBy(value => value, StringComparer.Ordinal).ToArray(),
            entries = ConnectorEntries(connector).Select(entry => new { stable_id = entry.StableId, name = entry.Name, location = entry.Location, side = entry.Side, distance_from_top_internal = entry.Distance }).OrderBy(Canonical, StringComparer.Ordinal).ToArray()
        }).OrderBy(Canonical, StringComparer.Ordinal).ToArray();
        return new
        {
            path,
            sha256,
            buses = normalizedBuses,
            bus_entries = normalizedEntries,
            signal_harnesses = normalizedSignals,
            harness_connectors = normalizedConnectors
        };
    }

    private static object Label(JsonElement value)
    {
        var specific = value.GetProperty("specific");
        var kind = Kind(value);
        var name = Text(specific, kind == "net-label" ? "text" : kind == "port" ? "name" : "name");
        return new
        {
            stable_id = Identity(value),
            kind,
            name,
            at = Point(value.GetProperty("location"))
        };
    }
    private static ConnectorEntry[] ConnectorEntries(JsonElement connector)
    {
        var entries = connector.GetProperty("specific").GetProperty("entries").EnumerateArray().Select(value => new ConnectorEntry(Text(value, "stable_id") ?? Text(value, "name") ?? "", Text(value, "name") ?? "", Point(value.GetProperty("location")), Int(value, "side"), Int(value, "distance_from_top_internal"))).ToArray();
        return entries;
    }
    private static P ConnectorPort(JsonElement connector)
    {
        var specific = connector.GetProperty("specific");
        if (specific.TryGetProperty("master_entry_location", out var native) && native.ValueKind == JsonValueKind.Object)
            return Point(native);
        throw new ApiException(422, "HARNESS_PRIMARY_CONTACT_NOT_OBSERVED", "Native harness topology requires Altium's actual master-entry location.", new
        {
            connector = Identity(connector)
        });
    }
    private static bool IsHarnessNet(JsonElement value) => !string.IsNullOrWhiteSpace(Text(value, "harness_type")) || value.GetProperty("pins").EnumerateArray().Any(pin => Bool(pin, "inferred_from_harness"));
    private static object NormalizeCompiledHarnessNet(JsonElement value) => new { name = Text(value, "name"), full_name = Text(value, "full_name"), harness_type = Text(value, "harness_type"), pins = value.GetProperty("pins").EnumerateArray().Select(pin => new { designator = Text(pin, "designator"), pin = Text(pin, "pin"), pin_name = Text(pin, "pin_name"), sheet = Text(pin, "sheet"), inferred_from_harness = Bool(pin, "inferred_from_harness") }).OrderBy(Canonical, StringComparer.Ordinal).ToArray() };
    private static Dictionary<string, JsonElement> Entities(JsonElement topology, string category)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var document in topology.GetProperty("documents").EnumerateArray())
            foreach (var entity in document.GetProperty(category).EnumerateArray())
            {
                var key = (Text(document, "path") ?? "") + "|" + (Text(entity, "stable_id") ?? HashJson(entity));
                if (!result.TryAdd(key, entity.Clone()))
                    throw new ApiException(409, "TOPOLOGY_IDENTITY_COLLISION", key, new
                    {
                        category
                    });
            }
        return result;
    }
    private static void AddFlatChanges(List<object> changes, string category, JsonElement before, JsonElement after, params string[] identityFields)
    {
        string Key(JsonElement value) => identityFields.Select(field => Text(value, field)).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? HashJson(value);
        var old = before.EnumerateArray().ToDictionary(Key, value => value.Clone(), StringComparer.Ordinal);
        var current = after.EnumerateArray().ToDictionary(Key, value => value.Clone(), StringComparer.Ordinal);
        foreach (var key in old.Keys.Union(current.Keys, StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal))
        {
            old.TryGetValue(key, out var left);
            current.TryGetValue(key, out var right);
            if (left.ValueKind == JsonValueKind.Undefined)
                changes.Add(Change(category, key, "added", null, right, []));
            else if (right.ValueKind == JsonValueKind.Undefined)
                changes.Add(Change(category, key, "removed", left, null, []));
            else if (Canonical(left) != Canonical(right))
                changes.Add(Change(category, key, "modified", left, right, ChangedFields(left, right)));
        }
    }
    private static object Change(string category, string identity, string change, JsonElement? before, JsonElement? after, string[] changedFields) => new { category, identity, change, changed_fields = changedFields, before, after };
    private static string[] ChangedFields(JsonElement before, JsonElement after) => before.EnumerateObject().Select(value => value.Name).Union(after.EnumerateObject().Select(value => value.Name), StringComparer.Ordinal).Where(name => !before.TryGetProperty(name, out var left) || !after.TryGetProperty(name, out var right) || Canonical(left) != Canonical(right)).OrderBy(value => value, StringComparer.Ordinal).ToArray();
    private static void RequireTopology(JsonElement value)
    {
        if (Text(value, "schema") != "org.etch.schematic-topology" || Text(value, "version") != "1.0.0")
            throw new ApiException(400, "SCHEMATIC_TOPOLOGY_SCHEMA_INVALID", "Expected org.etch.schematic-topology 1.0.0.");
    }
    private static string Kind(JsonElement value) => Text(value.GetProperty("specific"), "kind") ?? "other"; private static string Identity(JsonElement value) => Text(value, "unique_id") ?? HashJson(value);
    private static P[] Vertices(JsonElement value) => value.GetProperty("specific").GetProperty("vertices").EnumerateArray().Select(Point).ToArray(); private static P[] EntryPoints(JsonElement value) => [Point(value.GetProperty("location")), Point(value.GetProperty("specific").GetProperty("corner"))];
    private static P Point(JsonElement value) => new(IntEither(value, "x", "X"), IntEither(value, "y", "Y"));
    private static bool OnPolyline(P point, P[] vertices)
    {
        for (var index = 1; index < vertices.Length; index++)
            if (OnSegment(point, vertices[index - 1], vertices[index]))
                return true;
        return false;
    }
    private static bool OnSegment(P p, P a, P b)
    {
        var cross = (decimal)(p.X - a.X) * (b.Y - a.Y) - (decimal)(p.Y - a.Y) * (b.X - a.X);
        return cross == 0 && p.X >= Math.Min(a.X, b.X) && p.X <= Math.Max(a.X, b.X) && p.Y >= Math.Min(a.Y, b.Y) && p.Y <= Math.Max(a.Y, b.Y);
    }
    private static int IntEither(JsonElement value, string first, string second) => value.TryGetProperty(first, out var field) ? field.GetInt32() : value.GetProperty(second).GetInt32(); private static int Int(JsonElement value, string name) => value.GetProperty(name).GetInt32();
    private static string? Text(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null; private static bool Bool(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.True;
    private static string Canonical(object value) => JsonSerializer.Serialize(value, JsonOptions.Default); private static string Canonical(JsonElement value) => value.GetRawText(); private static string HashJson(JsonElement value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(value)))).ToLowerInvariant();
    private sealed record P(int X, int Y); private sealed record ConnectorEntry(string StableId, string Name, P Location, int Side, int Distance);
}
