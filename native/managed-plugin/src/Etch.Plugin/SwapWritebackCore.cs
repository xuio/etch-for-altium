using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>FP3-SWAP-WRITEBACK2: the schematic write-back of a PCB-origin swap and the plan-time fixture health.
/// A PCB-origin swap (typed-pad-net, native-pin-pairs, selection-command) changes pad nets on the board and relies on
/// Update Schematics to carry them back; an Update Schematics that ran no action, or left the compiled netlist
/// unchanged, refuses SWAP_SCHEMATIC_WRITEBACK_EMPTY (FP3-CHAIN-LIVE3 got a bare NETLIST_MISMATCH). The journal
/// records the sync counts either way. The plan runs the apply's fixture-health checks and turns each failed check
/// into a blocker, except the checks the apply establishes itself (PCB swap ids, native differential pair objects)
/// and the link check the plan already blocks (COMPONENT_LINK_INCOMPLETE). Pure (no Altium types) so
/// tools/SwapWritebackCoreTests runs the exact source.</summary>
internal static class SwapWritebackCore
{
    internal readonly record struct HealthCheck(string Name, bool Passed);

    internal const int MaxJournalDifferences = 50;

    private static readonly HashSet<string> PlanTimeExcluded = new(StringComparer.Ordinal)
    {
        "links_resolved", "pcb_swap_groups_advertised", "native_differential_pair_objects_complete",
    };

    private static readonly Dictionary<string, string> BlockerCodes = new(StringComparer.Ordinal)
    {
        ["two_ended_target_nets"] = "SWAP_TARGET_NET_NOT_TWO_ENDED",
        ["explicit_net_labels"] = "SWAP_TARGET_NET_LABEL_MISSING",
        ["schematic_swap_groups_advertised"] = "SWAP_SCHEMATIC_GROUP_MISSING",
        ["pcb_pad_mapping_complete"] = "SWAP_PCB_PAD_MAPPING_INCOMPLETE",
        ["ownership_confirmed"] = "SWAP_PAD_OWNERSHIP_UNCONFIRMED",
        ["pads_bound"] = "SWAP_PAD_NET_UNBOUND",
        ["pads_unrouted"] = "SWAP_PAD_ROUTED",
    };

    /// <summary>True when a PCB-origin swap's Update Schematics wrote nothing back: no sync action, or a declared
    /// non-empty delta whose compiled delta stayed empty. A partial delta stays with NETLIST_MISMATCH.</summary>
    internal static bool WritebackEmpty(bool pcbOriginRoute, int swapCount, int actionCount, int expectedDeltaCount, int actualDeltaCount) =>
        pcbOriginRoute && swapCount > 0 && (actionCount == 0 || (expectedDeltaCount > 0 && actualDeltaCount == 0));

    internal static JsonObject WritebackJournal(bool pcbOriginRoute, int differenceCount, int actionCount, string reportPath, JsonArray differences) => new()
    {
        { "direction", pcbOriginRoute ? "update-schematic" : "update-pcb" },
        { "difference_count", differenceCount },
        { "action_count", actionCount },
        { "report_path", reportPath },
        { "differences", new JsonArray(differences.Take(MaxJournalDifferences).Select(value => value?.DeepClone()).ToArray()) },
        { "differences_truncated", differences.Count > MaxJournalDifferences },
    };

    internal static bool HealthPassed(IEnumerable<HealthCheck> checks) => checks.All(check => check.Passed);

    internal static JsonArray PlanBlockers(IEnumerable<HealthCheck> checks) => new(checks
        .Where(check => !check.Passed && !PlanTimeExcluded.Contains(check.Name))
        .Select(check => (JsonNode?)new JsonObject
        {
            { "code", BlockerCodes.TryGetValue(check.Name, out var code) ? code : "SWAP_FIXTURE_HEALTH_FAILED" },
            { "detail", "fixture-health check " + check.Name + " failed at plan time; the apply would refuse SWAP_FIXTURE_HEALTH_FAILED" },
        }).ToArray());
}
