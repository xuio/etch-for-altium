// SwapWritebackCore tests: a PCB-origin swap whose Update Schematics wrote nothing back refuses
// (SWAP_SCHEMATIC_WRITEBACK_EMPTY), the journal records the sync counts, and the plan turns failed fixture-health
// checks into blockers (apply-established checks excluded). Prints one JSON line {"passed":[...],"failed":[...]}
// (tests/test_swap_writeback.py reads it).
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.Plugin;
using static Etch.Plugin.SwapWritebackCore;

var passed = new List<string>();
var failed = new List<string>();
void Case(string name, Func<bool> body)
{
    try { (body() ? passed : failed).Add(name); }
    catch (Exception error) { failed.Add(name + ": " + error.GetType().Name + ": " + error.Message); }
}

// FP3-CHAIN-LIVE3 journal 4fee00e4: typed-pad-net, method "pin", U1 13/14 swapped on the PCB, the SchDoc stayed
// unchanged (compiled delta []) while the declared delta had two members.
Case("live3_zero_sync_actions_refuses", () => WritebackEmpty(pcbOriginRoute: true, swapCount: 1, actionCount: 0, expectedDeltaCount: 2, actualDeltaCount: 0));
Case("live3_actions_but_empty_compiled_delta_refuses", () => WritebackEmpty(true, 1, 3, 2, 0));
Case("converged_pair_route_passes", () => !WritebackEmpty(true, 1, 8, 4, 4));
Case("pcb_origin_partial_delta_left_to_netlist_mismatch", () => !WritebackEmpty(true, 1, 2, 2, 1));
Case("schematic_origin_zero_actions_passes", () => !WritebackEmpty(false, 1, 0, 2, 0));
Case("no_swap_passes", () => !WritebackEmpty(true, 0, 0, 0, 0));
Case("journal_records_counts_and_direction", () =>
{
    var differences = new JsonArray(new JsonObject { { "kind", "SwapPin" } });
    var row = WritebackJournal(true, 1, 0, "C:/r/sync.txt", differences);
    return row["direction"]!.GetValue<string>() == "update-schematic" && row["difference_count"]!.GetValue<int>() == 1
        && row["action_count"]!.GetValue<int>() == 0 && row["report_path"]!.GetValue<string>() == "C:/r/sync.txt"
        && row["differences"]!.AsArray().Count == 1 && row["differences_truncated"]!.GetValue<bool>() == false;
});
Case("journal_caps_differences", () =>
{
    var differences = new JsonArray(Enumerable.Range(0, MaxJournalDifferences + 5).Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());
    var row = WritebackJournal(false, differences.Count, 0, "", differences);
    return row["direction"]!.GetValue<string>() == "update-pcb" && row["differences"]!.AsArray().Count == MaxJournalDifferences
        && row["differences_truncated"]!.GetValue<bool>() && row["difference_count"]!.GetValue<int>() == MaxJournalDifferences + 5;
});
Case("health_all_passed", () => HealthPassed(new[] { new HealthCheck("two_ended_target_nets", true), new HealthCheck("pads_bound", true) }));
Case("health_one_failed", () => !HealthPassed(new[] { new HealthCheck("two_ended_target_nets", false), new HealthCheck("pads_bound", true) }));
// FP3-CHAIN-LIVE2: the apply refused SWAP_FIXTURE_HEALTH_FAILED (target net not two-ended) after a 0-blocker plan.
Case("plan_blocker_two_ended", () =>
{
    var blockers = PlanBlockers(new[] { new HealthCheck("two_ended_target_nets", false), new HealthCheck("explicit_net_labels", true) });
    return blockers.Count == 1 && blockers[0]!["code"]!.GetValue<string>() == "SWAP_TARGET_NET_NOT_TWO_ENDED"
        && blockers[0]!["detail"]!.GetValue<string>().Contains("two_ended_target_nets");
});
Case("plan_blocker_codes_per_check", () =>
{
    var names = new[] { "explicit_net_labels", "schematic_swap_groups_advertised", "pcb_pad_mapping_complete", "ownership_confirmed", "pads_bound", "pads_unrouted" };
    var codes = PlanBlockers(names.Select(name => new HealthCheck(name, false))).Select(value => value!["code"]!.GetValue<string>()).ToArray();
    return codes.SequenceEqual(new[] { "SWAP_TARGET_NET_LABEL_MISSING", "SWAP_SCHEMATIC_GROUP_MISSING", "SWAP_PCB_PAD_MAPPING_INCOMPLETE", "SWAP_PAD_OWNERSHIP_UNCONFIRMED", "SWAP_PAD_NET_UNBOUND", "SWAP_PAD_ROUTED" });
});
Case("plan_skips_apply_established_and_link_checks", () =>
{
    var checks = new[] { new HealthCheck("pcb_swap_groups_advertised", false), new HealthCheck("native_differential_pair_objects_complete", false), new HealthCheck("links_resolved", false) };
    return PlanBlockers(checks).Count == 0 && !HealthPassed(checks);
});
Case("plan_unknown_check_falls_back", () => PlanBlockers(new[] { new HealthCheck("future_check", false) })[0]!["code"]!.GetValue<string>() == "SWAP_FIXTURE_HEALTH_FAILED");
Console.WriteLine(JsonSerializer.Serialize(new { passed, failed }));
return failed.Count == 0 ? 0 : 1;
