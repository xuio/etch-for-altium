using System;
using System.Collections.Generic;
using System.Linq;

namespace Etch.ProviderData;

/// <summary>Pure rules for netlist editing and convert (pcb.connectivity merge-nets, pcb.convert).
/// Source identity: an operation names its source primitive by exactly one of <c>unique_id</c> or <c>guid</c> (the locator
/// identity of pcb.query; vias and other free primitives have no unique id on real boards). A guid must parse and must not be
/// the empty guid; guids compare as values (case and braces do not matter).
/// Merge re-plan: once a merge is applied its source net is gone. A re-plan is an empty no-op when the source net is absent
/// and every former member (identity keys from the apply receipt) is on the target net; otherwise the source net is unknown
/// and the plan fails closed with NET_NOT_FOUND.</summary>
public static class NetEditRulesCore
{
    public sealed record SourceRef(string Field, string Value)
    {
        /// <summary>Key form used in plans and receipts: <c>uid:&lt;id&gt;</c> or <c>guid:&lt;canonical guid&gt;</c>.</summary>
        public string Key => Field == "guid" ? "guid:" + Value : "uid:" + Value;
    }

    public sealed class RuleException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    /// <summary>Canonical lower-case "D" form of a usable guid, or null (missing, unparsable or empty).</summary>
    public static string? CanonicalGuid(string? value)
        => Guid.TryParse(value?.Trim(), out var guid) && guid != Guid.Empty ? guid.ToString("D") : null;

    /// <summary>The source named by an operation: exactly one of unique_id or guid.</summary>
    public static SourceRef Source(string? uniqueId, string? guid)
    {
        var hasId = !string.IsNullOrWhiteSpace(uniqueId);
        var hasGuid = guid is not null;
        if (hasId == hasGuid)
            throw new RuleException("CONVERT_SOURCE_IDENTITY", "Name the source by exactly one of unique_id or guid.");
        if (hasId)
            return new SourceRef("unique_id", uniqueId!);
        return new SourceRef("guid", CanonicalGuid(guid) ?? throw new RuleException("CONVERT_SOURCE_GUID_INVALID", $"guid '{guid}' is not a usable guid."));
    }

    /// <summary>Identity key of a primitive for plans and receipts: its unique id when it has one, else its guid, else null.</summary>
    public static string? MemberKey(string? uniqueId, string? guid)
        => !string.IsNullOrWhiteSpace(uniqueId) ? "uid:" + uniqueId : CanonicalGuid(guid) is { } g ? "guid:" + g : null;

    /// <summary>True when the primitive (unique id, guid) is the source.</summary>
    public static bool Matches(SourceRef source, string? uniqueId, string? guid)
        => source.Field == "guid" ? CanonicalGuid(guid) == source.Value : uniqueId == source.Value;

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
