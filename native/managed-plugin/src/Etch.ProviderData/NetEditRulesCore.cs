using System;
using System.Collections.Generic;
using System.Linq;

namespace Etch.ProviderData;

/// <summary>Pure rules for netlist editing and convert (pcb.connectivity merge-nets, pcb.convert).
/// Source identity: an operation names its source primitive by exactly one of <c>unique_id</c>, <c>guid</c> or <c>fingerprint</c>
/// (pcb.query locator fields; vias and other free primitives have no unique id on real boards, and their guid regenerates on
/// every open, so the reopen-stable locator <c>fingerprint_sha256</c> is the working identity for them). A guid must parse and
/// must not be the empty guid (compared as values); a fingerprint is 64 hex digits.
/// Merge re-plan: once a merge is applied its source net is gone. A re-plan is an empty no-op when the source net is absent
/// and every former member (identity keys from the apply receipt) is on the target net; otherwise the source net is unknown
/// and the plan fails closed with NET_NOT_FOUND.</summary>
public static class NetEditRulesCore
{
    public sealed record SourceRef(string Field, string Value)
    {
        /// <summary>Key form used in plans and receipts: <c>uid:&lt;id&gt;</c> or <c>guid:&lt;canonical guid&gt;</c>.</summary>
        public string Key => Field switch { "guid" => "guid:", "fingerprint" => "fp:", _ => "uid:" } + Value;
    }

    public sealed class RuleException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    /// <summary>Canonical lower-case "D" form of a usable guid, or null (missing, unparsable or empty).</summary>
    public static string? CanonicalGuid(string? value)
        => Guid.TryParse(value?.Trim(), out var guid) && guid != Guid.Empty ? guid.ToString("D") : null;

    /// <summary>The source named by an operation: exactly one of unique_id or guid.</summary>
    public static SourceRef Source(string? uniqueId, string? guid, string? fingerprint = null)
    {
        var hasId = !string.IsNullOrWhiteSpace(uniqueId);
        if ((hasId ? 1 : 0) + (guid is null ? 0 : 1) + (fingerprint is null ? 0 : 1) != 1)
            throw new RuleException("CONVERT_SOURCE_IDENTITY", "Name the source by exactly one of unique_id, guid or fingerprint.");
        if (hasId)
            return new SourceRef("unique_id", uniqueId!);
        if (fingerprint is not null)
            return fingerprint.Length == 64 && fingerprint.All(Uri.IsHexDigit)
                ? new SourceRef("fingerprint", fingerprint.ToLowerInvariant())
                : throw new RuleException("CONVERT_SOURCE_FINGERPRINT_INVALID", "fingerprint must be the 64-hex locator fingerprint_sha256.");
        return new SourceRef("guid", CanonicalGuid(guid) ?? throw new RuleException("CONVERT_SOURCE_GUID_INVALID", $"guid '{guid}' is not a usable guid."));
    }

    /// <summary>Reopen-stable, net-independent identity key of a primitive for merge receipts: its unique id when it has one,
    /// else its geometry key (object type, layer, bounding rectangle), else null. Not a guid: guids regenerate per open.</summary>
    public static string? MemberKey(string? uniqueId, string? geometryKey)
        => !string.IsNullOrWhiteSpace(uniqueId) ? "uid:" + uniqueId : !string.IsNullOrWhiteSpace(geometryKey) ? "geo:" + geometryKey : null;

    /// <summary>Geometry key: object type id, layer id and bounding rectangle in native coordinates.</summary>
    public static string GeometryKey(int objectId, int layer, int x1, int y1, int x2, int y2) => $"{objectId}:{layer}:{x1},{y1},{x2},{y2}";

    public enum ConvertReplan { NotFound, AlreadyApplied, Ambiguous }

    /// <summary>Re-plan decision for a pad-to-via / via-to-pad op whose source is gone and whose replacement lost the derived
    /// unique id on save (free vias): <paramref name="appliedGeometry"/> is the apply receipt's created geometry key
    /// ("geo:" + GeometryKey), <paramref name="matches"/> the number of objects on the board with exactly that key.
    /// No key, a key of another object type or no match fails closed (NotFound); 2+ matches refuse (Ambiguous).</summary>
    public static ConvertReplan ConvertReplanDecision(string? appliedGeometry, int replacementObjectId, int matches)
    {
        if (appliedGeometry is null)
            return ConvertReplan.NotFound;
        var parts = appliedGeometry.StartsWith("geo:", StringComparison.Ordinal) ? appliedGeometry[4..].Split(':') : [];
        if (parts.Length != 3 || !int.TryParse(parts[0], out var objectId) || !int.TryParse(parts[1], out _)
            || parts[2].Split(',') is not { Length: 4 } box || !box.All(v => int.TryParse(v, out _)))
            throw new RuleException("CONVERT_APPLIED_GEOMETRY_INVALID", "applied_geometry must be a geometry key from the apply receipt (geo:<type>:<layer>:<x1>,<y1>,<x2>,<y2>).");
        if (objectId != replacementObjectId || matches == 0)
            return ConvertReplan.NotFound;
        return matches == 1 ? ConvertReplan.AlreadyApplied : ConvertReplan.Ambiguous;
    }

    /// <summary>Source check for explode-component / explode-polygon (IPCB_Group.FreePrimitives): the kind's group type
    /// only, not locked (Locked = not moveable), at least one child primitive. Returns "component" or "polygon".</summary>
    public static string ExplodeSource(string kind, string family, bool locked, int children)
    {
        var expected = kind switch
        {
            "explode-component" => "eComponentObject",
            "explode-polygon" => "ePolyObject",
            _ => throw new RuleException("CONVERT_OPERATION_UNKNOWN", kind)
        };
        var group = expected == "eComponentObject" ? "component" : "polygon";
        if (family != expected)
            throw new RuleException("CONVERT_SOURCE_KIND", $"source is {family}, not a {group}.");
        if (locked)
            throw new RuleException("CONVERT_SOURCE_LOCKED", $"the {group} is locked; unlock it before exploding.");
        if (children <= 0)
            throw new RuleException("CONVERT_GROUP_EMPTY", $"the {group} has no primitives to free (unpoured or shelved polygon?).");
        return group;
    }

    /// <summary>Explode readback: geometry keys planned as freed that are not present as free primitives after reopen.
    /// Per key, the free count after minus the free count before must reach the planned count (a free twin at the same
    /// geometry that existed before does not count). Each missing key is listed once.</summary>
    public static string[] ExplodeMissing(IEnumerable<string> planned, IReadOnlyDictionary<string, int> before, IReadOnlyDictionary<string, int> after)
        => planned.GroupBy(k => k, StringComparer.Ordinal)
            .Where(g => (after.TryGetValue(g.Key, out var a) ? a : 0) - (before.TryGetValue(g.Key, out var b) ? b : 0) < g.Count())
            .Select(g => g.Key).ToArray();

    public enum MergeReplan { Plan, AlreadyMerged, NetNotFound }

    /// <summary>Merge re-plan decision for one source net. <paramref name="memberNet"/> gives the current net of a member key
    /// (null when the primitive is gone or has no net).</summary>
    public static MergeReplan Replan(bool fromPresent, string into, IReadOnlyCollection<string>? formerMembers, Func<string, string?> memberNet)
    {
        if (fromPresent)
            return MergeReplan.Plan;
        if (formerMembers is null || formerMembers.Count == 0)
            return MergeReplan.NetNotFound;
        return formerMembers.All(k => string.Equals(memberNet(k), into, StringComparison.OrdinalIgnoreCase)) ? MergeReplan.AlreadyMerged : MergeReplan.NetNotFound;
    }

    /// <summary>Solder mask of a free via, carried from via-to-pad (plan effect and apply receipt <c>via_mask</c>) back to
    /// pad-to-via so a round trip restores the via's mask opening and tenting (live NETEDIT4: a tented via came back with rule
    /// expansion, a fab change DRC does not see). Mode rule | manual | none; ExpansionNm only for manual (else 0).</summary>
    public sealed record ViaMask(string Mode, long ExpansionNm, bool TentingTop, bool TentingBottom, bool FromHoleEdge);

    /// <summary>Validates a <c>via_mask</c> passed back on pad-to-via: mode rule|manual|none, both tenting flags present,
    /// manual needs expansion_nm (|value| &lt;= 10 mm); anything else refuses with CONVERT_VIA_MASK_INVALID.</summary>
    public static ViaMask ParseViaMask(string? mode, long? expansionNm, bool? tentingTop, bool? tentingBottom, bool? fromHoleEdge)
    {
        if (mode is not ("rule" or "manual" or "none"))
            throw new RuleException("CONVERT_VIA_MASK_INVALID", "via_mask.mode must be rule, manual or none (the via-to-pad receipt's via_mask).");
        if (tentingTop is null || tentingBottom is null)
            throw new RuleException("CONVERT_VIA_MASK_INVALID", "via_mask needs tenting_top and tenting_bottom.");
        if (mode == "manual" && expansionNm is null)
            throw new RuleException("CONVERT_VIA_MASK_INVALID", "via_mask mode manual needs expansion_nm.");
        if (expansionNm is { } e && Math.Abs(e) > 10_000_000)
            throw new RuleException("CONVERT_VIA_MASK_INVALID", "via_mask.expansion_nm must be within +-10 mm.");
        return new(mode, mode == "manual" ? expansionNm!.Value : 0, tentingTop.Value, tentingBottom.Value, fromHoleEdge ?? false);
    }

    /// <summary>Readback check of a restored via mask: equal flags and mode, manual expansion within 10 nm (coord rounding).</summary>
    public static bool ViaMaskMatches(ViaMask expected, ViaMask actual)
        => expected with { ExpansionNm = 0 } == actual with { ExpansionNm = 0 } && Math.Abs(expected.ExpansionNm - actual.ExpansionNm) <= 10;

    /// <summary>True when an operation's planned effect changes nothing: a converged convert re-plan (already_applied),
    /// assign-copper-nets with no assignment (every free island a conflict or unreached), remove-empty-nets with no net.
    /// An apply whose effects are all no-ops writes nothing (status unchanged, file hash unchanged; live NETEDIT4 rewrote
    /// the file for a 0-assignment apply).</summary>
    public static bool NoChange(string kind, bool alreadyApplied, int? assignmentCount, int? netCount)
        => alreadyApplied || (kind == "assign-copper-nets" && assignmentCount == 0) || (kind == "remove-empty-nets" && netCount == 0);

    /// <summary>Copper families assign-copper-nets may give a net: tracks, vias and pads. Free shapes (arcs, fills) still
    /// conduct in the flood, but the plan lists their assignments as <c>unsupported_free_shape</c> and the apply refuses the
    /// job (<c>ASSIGN_COPPER_FREE_SHAPE_UNSUPPORTED</c>): live NETEDIT5, a netted outline arc was gone after save/reopen.</summary>
    public static bool AssignSupported(string family) => family is "track" or "via" or "pad";

    /// <summary>Whether a re-netted primitive is also added to its net's member list. A component's pad that had no net
    /// needs it (SetState_Net alone leaves it outside every net and the save drops the net, #60), and so does an identified
    /// primitive that is not yet a member. Free copper without a unique id (route tracks, outline tracks) must not be added:
    /// live B11-ASSIGN-READBACK, the save dropped such tracks after net.AddPCBObject and the reopened board had no shape
    /// within 1000 coords of them; their membership cannot be checked by identity either (no unique id). SetState_Net
    /// alone keeps their net, as the reconnect actions do.</summary>
    public static bool AddToNetMembers(bool hasUniqueId, bool inComponent, bool member) => !member && (hasUniqueId || inComponent);

    /// <summary>Whether a re-netted primitive is replaced by a replica that gets its net before board.AddPCBObject: free
    /// copper without a unique id (outside components). Live B11-FIX1/FIX2: such copper lost its net on save with
    /// SetState_Net alone and with a minted id plus net member, and net.AddPCBObject dropped it.</summary>
    public static bool RecreateForNet(bool hasUniqueId, bool inComponent) => !hasUniqueId && !inComponent;

    /// <summary>Geometry of a free-copper shape id from the assign-copper-nets plan (<c>family@layer:x1,y1,x2,y2</c>, optional
    /// <c>#n</c> suffix); null for a unique-id key. Readback uses it when the key is gone after save/reopen (live NETEDIT5: a
    /// free arc keyed by geometry at plan time did not resolve after reopen).</summary>
    public sealed record ShapeKey(string Family, int Layer, long X1, long Y1, long X2, long Y2);

    public static ShapeKey? ShapeGeometry(string id)
    {
        var at = id.IndexOf('@');
        var colon = id.IndexOf(':');
        if (at <= 0 || colon < at)
            return null;
        var hash = id.IndexOf('#');
        var box = (hash > colon ? id[(colon + 1)..hash] : id[(colon + 1)..]).Split(',');
        if (!int.TryParse(id[(at + 1)..colon], out var layer) || box.Length != 4 || !box.All(v => long.TryParse(v, out _)))
            return null;
        return new(id[..at], layer, long.Parse(box[0]), long.Parse(box[1]), long.Parse(box[2]), long.Parse(box[3]));
    }

    /// <summary>Indices of the rectangles that tile the planned straight track <paramref name="key"/> as two or more collinear
    /// pieces (same minor-axis bounds within <paramref name="tolerance"/>, inside it along the major axis, no gap); null
    /// otherwise. Live B11-FIX4: AD26 board.AddPCBObject split a re-netted track's replica where another track ends on it,
    /// so the planned single-track key is gone and its pieces carry the net. A diagonal track (its pieces' rectangles are
    /// smaller on both axes) never matches.</summary>
    public static int[]? SplitPieces(ShapeKey key, IReadOnlyList<long[]> rects, long tolerance = 4)
    {
        var alongX = key.X2 - key.X1 >= key.Y2 - key.Y1;
        (long lo, long hi, long minLo, long minHi) Axes(long x1, long y1, long x2, long y2) => alongX ? (x1, x2, y1, y2) : (y1, y2, x1, x2);
        var want = Axes(key.X1, key.Y1, key.X2, key.Y2);
        var pieces = rects.Select((r, i) => (i, a: Axes(r[0], r[1], r[2], r[3])))
            .Where(t => Math.Abs(t.a.minLo - want.minLo) <= tolerance && Math.Abs(t.a.minHi - want.minHi) <= tolerance
                && t.a.lo >= want.lo - tolerance && t.a.hi <= want.hi + tolerance)
            .OrderBy(t => t.a.lo).ToArray();
        if (pieces.Length < 2)
            return null;
        var reach = want.lo;
        foreach (var (_, a) in pieces)
        {
            if (a.lo > reach + tolerance)
                return null;
            reach = Math.Max(reach, a.hi);
        }
        return reach >= want.hi - tolerance ? pieces.Select(t => t.i).Order().ToArray() : null;
    }

    /// <summary>Same family and layer and every rectangle edge within <paramref name="tolerance"/> coords.</summary>
    public static bool ShapeMatches(ShapeKey key, string family, int layer, long x1, long y1, long x2, long y2, long tolerance = 4)
        => key.Family == family && key.Layer == layer && Math.Abs(key.X1 - x1) <= tolerance && Math.Abs(key.Y1 - y1) <= tolerance
            && Math.Abs(key.X2 - x2) <= tolerance && Math.Abs(key.Y2 - y2) <= tolerance;
}
