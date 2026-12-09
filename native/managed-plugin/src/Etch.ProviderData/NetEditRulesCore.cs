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
}
