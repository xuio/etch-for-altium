using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Etch.Plugin;

/// <summary>Altium-free logic of the pcb.routing.topology.apply write guard: which pours a route write repours and
/// whether the DRC after the write has violations the board did not have before. Pure functions over plain rows so
/// the RenderLayerTests table runs exactly the code the Worker runs (PcbTopologyActions feeds the native rows).</summary>
internal static class RouteApplyGuard
{
    /// <summary>One DRC row: rule name, the violation's short descriptor (or description) and its objects (violation
    /// primitive1/primitive2: kind, net, bounds in mm) when the run reported them. The delta key is rule + text only.</summary>
    internal sealed record DrcRow(string? Rule, string? Text, IReadOnlyList<DrcObject>? Objects = null);

    /// <summary>One object a DRC row names (COPPER-MAP B25): kind (track/arc/via/pad/... from the native object id),
    /// net and bounding rectangle in mm, so the host maps the row to the IR member it wrote; component = designator of
    /// the component the object is or belongs to (COPPER-MAP2 B26), so an accepted entry matches a room row.</summary>
    internal sealed record DrcObject(string? Kind, string? Net, double[]? BoundsMm, string? Component = null);

    /// <summary>Per accepted entry (rule + object): the rows of <paramref name="rows"/> it matches (COPPER-MAP B26: an
    /// entry for a row the board already had is present, not stale). Rule names compare case-insensitively.</summary>
    internal static int[] CountAccepted(IReadOnlyList<DrcRow> rows, IReadOnlyList<(string Rule, string Object)> entries) =>
        entries.Select(entry => rows.Count(row => string.Equals(row.Rule ?? "", entry.Rule, StringComparison.OrdinalIgnoreCase)
            && AcceptedObjectMatches(entry.Object, row.Text, (row.Objects ?? []).Select(o => o.Component).OfType<string>().ToArray()))).ToArray();

    /// <summary>The object half of an accepted entry (COPPER-MAP2 B26; host twin copper_apply.accepted_object_matches,
    /// same rule): "*" matches every row; the whole descriptor (full violation key) matches its row; a row with
    /// component objects matches only an exact component (the object is the component or is owned by it: R1 never
    /// matches R10); a row without component objects matches the entry as a whole descriptor token ("R1" in
    /// "Pad R1-1", not in "Pad R10-1"). A room row names its component only in the object.</summary>
    internal static bool AcceptedObjectMatches(string entryObject, string? text, IReadOnlyCollection<string> components)
    {
        var descriptor = text ?? "";
        if (entryObject == "*" || string.Equals(entryObject, descriptor, StringComparison.Ordinal))
            return true;
        if (components.Count > 0)
            return components.Contains(entryObject, StringComparer.Ordinal);
        if (entryObject.Length == 0)
            return false;
        for (var at = descriptor.IndexOf(entryObject, StringComparison.Ordinal); at >= 0;
             at = descriptor.IndexOf(entryObject, at + 1, StringComparison.Ordinal))
        {
            var end = at + entryObject.Length;
            if ((at == 0 || !IsTokenChar(descriptor[at - 1])) && (end == descriptor.Length || !IsTokenChar(descriptor[end])))
                return true;
        }
        return false;
    }

    static bool IsTokenChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    static System.Text.Json.Nodes.JsonObject RowNode(DrcRow row)
    {
        var node = new System.Text.Json.Nodes.JsonObject { ["rule"] = row.Rule, ["descriptor"] = row.Text };
        if (row.Objects is { Count: > 0 } objects)
            node["primitives"] = new System.Text.Json.Nodes.JsonArray(objects.Select(o => (System.Text.Json.Nodes.JsonNode?)new System.Text.Json.Nodes.JsonObject
            {
                ["kind"] = o.Kind, ["net"] = o.Net, ["component"] = o.Component,
                ["bounds_mm"] = o.BoundsMm is null ? null : new System.Text.Json.Nodes.JsonArray(o.BoundsMm.Select(v => (System.Text.Json.Nodes.JsonNode?)v).ToArray())
            }).ToArray());
        return node;
    }

    /// <summary>One pour on the board: its index in the caller's list, net, layer name and bounding box (nm).</summary>
    internal sealed record Pour(int Index, string? Net, string? Layer, long[] Box);

    /// <summary>One piece of copper the write added, replaced or removed: net, layer name (Multi-Layer for a
    /// through via) and bounding box (nm).</summary>
    internal sealed record Copper(string? Net, string? Layer, long[] Box);

    internal sealed record Delta(int Before, int After, IReadOnlyList<DrcRow> Added, int RemovedCount,
        IReadOnlyDictionary<string, int> AddedByRule, int UnroutedBefore, int UnroutedAfter, bool Capped = false, int ExcludedCount = 0);

    /// <summary>One native DRC run: its rows, the violation limit it ran with and whether it hit that limit (a capped
    /// run lists a window of the violations, not all of them).</summary>
    internal sealed record DrcRun(IReadOnlyList<DrcRow> Rows, int MaxViolations, bool Capped);

    const string UnroutedHead = "Un-Routed Net Constraint: Net ";

    /// <summary>The row identity of a delta (same as etch_routing_paths.violation_key): rule + descriptor, never the
    /// per-run violation name. An unrouted connection is renamed when one end gets copper, so unrouted rows key by net.</summary>
    internal static string Key(DrcRow row)
    {
        var text = row.Text ?? "";
        if (text.StartsWith(UnroutedHead, StringComparison.Ordinal))
        {
            var rest = text[UnroutedHead.Length..];
            var cut = rest.IndexOf(" Between ", StringComparison.Ordinal);
            return (row.Rule ?? "") + "|unrouted|" + (cut < 0 ? rest : rest[..cut]);
        }
        return (row.Rule ?? "") + "|" + text;
    }

    /// <summary>Net of an unrouted-net row ("Un-Routed Net Constraint: Net X Between ..."), else null.</summary>
    internal static string? UnroutedNet(DrcRow row)
    {
        var text = row.Text ?? "";
        if (!text.StartsWith(UnroutedHead, StringComparison.Ordinal))
            return null;
        var rest = text[UnroutedHead.Length..];
        var cut = rest.IndexOf(" Between ", StringComparison.Ordinal);
        return cut < 0 ? rest : rest[..cut];
    }

    /// <summary>Delta of two runs (B15). Below the limit: the plain multiset delta. When either run hit its violation
    /// limit, the lists are windows, so rows can move in or out without any change on the board: the delta then keeps
    /// every non-unrouted row plus the unrouted rows on <paramref name="planNets"/> (all unrouted rows when null),
    /// reports the excluded count and is Capped, which <see cref="Refuses"/> never accepts as clean.</summary>
    internal static Delta Compare(DrcRun before, DrcRun after, IEnumerable<string?>? planNets)
    {
        if (!before.Capped && !after.Capped)
            return Compare(before.Rows, after.Rows);
        var nets = planNets?.Where(net => net is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Keep(DrcRow row) => nets is null || UnroutedNet(row) is not { } net || nets.Contains(net);
        var kept = after.Rows.Where(Keep).ToArray();
        var delta = Compare(before.Rows.Where(Keep).ToArray(), kept);
        return delta with { Before = before.Rows.Count, After = after.Rows.Count, Capped = true, ExcludedCount = after.Rows.Count - kept.Length };
    }

    /// <summary>Multiset delta: rows of <paramref name="after"/> beyond their key's count in <paramref name="before"/>.</summary>
    internal static Delta Compare(IReadOnlyList<DrcRow> before, IReadOnlyList<DrcRow> after)
    {
        var countBefore = before.GroupBy(Key).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var countAfter = after.GroupBy(Key).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        List<DrcRow> Surplus(IReadOnlyList<DrcRow> rows, Dictionary<string, int> other)
        {
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            var result = new List<DrcRow>();
            foreach (var row in rows)
            {
                var key = Key(row);
                seen[key] = seen.GetValueOrDefault(key) + 1;
                if (seen[key] > other.GetValueOrDefault(key))
                    result.Add(row);
            }
            return result;
        }
        var added = Surplus(after, countBefore);
        var removed = Surplus(before, countAfter);
        int Unrouted(Dictionary<string, int> counts) => counts.Where(pair => pair.Key.Contains("|unrouted|", StringComparison.Ordinal)).Sum(pair => pair.Value);
        var byRule = added.GroupBy(row => row.Rule ?? "", StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return new(before.Count, after.Count, added, removed.Count, byRule, Unrouted(countBefore), Unrouted(countAfter));
    }

    /// <summary>True when the write must be refused: more new rows than the plan declared (allowed), or a capped delta
    /// (a run at its violation limit cannot prove the board has no new rows, B15).</summary>
    internal static bool Refuses(Delta delta, int allowed) => delta.Capped || delta.Added.Count > Math.Max(0, allowed);

    /// <summary>Refusal text of a guarded write: the capped case names the limit and the excluded rows.</summary>
    internal static string RefusalMessage(Delta delta, int allowed, string what, int maxViolations) =>
        delta.Capped
            ? $"The DRC of the {what} reached the native violation limit ({maxViolations}): the delta is not complete ({delta.Added.Count} new row(s) on the checked rows, {delta.ExcludedCount} unrouted row(s) on other nets excluded), so it is not accepted as clean; the original was restored."
            : $"The {what} has {delta.Added.Count} DRC violation(s) the original did not have (the plan declared {allowed}); the original was restored.";

    /// <summary>The receipt fields every guarded write reports (copper apply, route apply, via fence).</summary>
    internal static System.Text.Json.Nodes.JsonObject Receipt(Delta delta, int allowed, int maxViolations, int rowLimit = 50) => new()
    {
        ["before"] = delta.Before, ["after"] = delta.After, ["added_count"] = delta.Added.Count, ["removed_count"] = delta.RemovedCount,
        ["allowed_new"] = allowed, ["added_by_rule"] = JsonSerializer.SerializeToNode(delta.AddedByRule),
        ["added"] = new System.Text.Json.Nodes.JsonArray(delta.Added.Take(rowLimit).Select(row => (System.Text.Json.Nodes.JsonNode?)RowNode(row)).ToArray()),
        ["unrouted_total"] = new System.Text.Json.Nodes.JsonArray(delta.UnroutedBefore, delta.UnroutedAfter),
        ["max_violations"] = maxViolations, ["capped"] = delta.Capped, ["excluded_count"] = delta.ExcludedCount
    };

    /// <summary>Indexes of the pours a route write repours: a pour whose box overlaps (with <paramref name="marginNm"/>)
    /// a piece of written copper on the pour's layer, or a Multi-Layer piece (through via) on any layer. The pour's net
    /// does not matter: a same-net pour reconnects to the new copper, another net's pour must clear it. Pours nothing
    /// touches keep their poured state (a whole-board repour would refresh unrelated stale pours).</summary>
    internal static int[] PoursToRepour(IReadOnlyList<Pour> pours, IReadOnlyList<Copper> copper, long marginNm, Func<string?, string?, bool> sameLayer)
    {
        return pours.Where(pour => copper.Any(piece =>
                (sameLayer(piece.Layer, "Multi-Layer") || sameLayer(piece.Layer, pour.Layer)) && Overlaps(piece.Box, pour.Box, marginNm)))
            .Select(pour => pour.Index).ToArray();
    }

    /// <summary>The copper box a route spec (pcb.routing.topology.apply family + properties, absolute nm) writes, known
    /// before the write: track = segment plus half width, arc = full circle plus half line width (a superset), via = pad
    /// on Multi-Layer (it touches the pours under it on every layer, as <see cref="PoursToRepour"/> reads it). Null for
    /// an unknown family or missing geometry (the write refuses those itself).</summary>
    internal static Copper? PlannedCopper(string? family, JsonElement props)
    {
        if (props.ValueKind != JsonValueKind.Object)
            return null;
        static bool Int(JsonElement value, out long number)
        {
            number = 0;
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out number);
        }
        string? Text(string name) => props.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        long? Number(string name) => props.TryGetProperty(name, out var value) && Int(value, out var number) ? number : null;
        long[]? Point(string name) => props.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 2
            && Int(value[0], out var x) && Int(value[1], out var y) ? [x, y] : null;
        static long[] Around(long[] a, long[] b, long half) =>
            [Math.Min(a[0], b[0]) - half, Math.Min(a[1], b[1]) - half, Math.Max(a[0], b[0]) + half, Math.Max(a[1], b[1]) + half];
        var net = Text("net_name");
        switch (family)
        {
            case "track" when Point("start_nm") is { } start && Point("end_nm") is { } end && Number("width_nm") is { } width:
                return new(net, Text("layer"), Around(start, end, (width + 1) / 2));
            case "arc" when Point("center_nm") is { } center && Number("radius_nm") is { } radius && Number("line_width_nm") is { } line:
                return new(net, Text("layer"), Around(center, center, radius + (line + 1) / 2));
            case "via" when Point("at_nm") is { } at && Number("diameter_nm") is { } diameter:
                return new(net, "Multi-Layer", Around(at, at, (diameter + 1) / 2));
            default:
                return null;
        }
    }

    internal static bool Overlaps(long[] a, long[] b, long margin) =>
        a[0] - margin <= b[2] && b[0] <= a[2] + margin && a[1] - margin <= b[3] && b[1] <= a[3] + margin;

    /// <summary>Stale-pour rule (STITCH4 ruling): a repoured DRC baseline with rows the board before did not have shows
    /// pours poured under older rules; refreshing them silently would leave the board with rows the write did not cause.
    /// Returns the refusal message (the caller throws STALE_POUR_DRC_ROWS inside its rollback try), or null when there are
    /// no stale rows or the caller opted in (allow_stale_pour_rows).</summary>
    internal static string? StalePourRefusal(int staleRows, bool allowed) =>
        staleRows <= 0 || allowed ? null
            : $"Repouring the pours this write touches adds {staleRows} DRC row(s) the write does not cause (stale pours, poured under older rules); the original was restored. Repour the board first, or pass allow_stale_pour_rows=true to accept them.";
}
