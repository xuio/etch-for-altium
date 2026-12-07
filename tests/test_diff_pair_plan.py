"""Differential pairs from nets (DiffPairCore, used by pcb.diff_pairs.plan/apply), driven through the ProviderDataCli
`diff-pairs-plan` command."""
from providerdata_cli import run_json

NETS = ["USB_D+", "USB_D-", "LVDS0_P", "LVDS0_N", "CLK_DP", "CLK_DN", "GND", "VBUS", "TX_P", "SDA"]


def plan(**request):
    return run_json("diff-pairs-plan", [{"nets": NETS, **request}])[0]


def ops(result):
    return {(change["op"], change["name"]) for change in result["changes"]}


def test_patterns_create_one_pair_per_suffix_rule():
    result = plan(patterns=["_P/_N", "+/-", "_DP/_DN"])
    assert ops(result) == {("create", "USB_D"), ("create", "LVDS0"), ("create", "CLK")}
    assert result["change_count"] == 3 and result["blockers"] == []
    lvds = next(change for change in result["changes"] if change["name"] == "LVDS0")
    assert (lvds["positive_net"], lvds["negative_net"], lvds["source"]) == ("LVDS0_P", "LVDS0_N", "pattern _P/_N")


def test_existing_pairs_are_noop_and_replan_is_empty():
    pairs = [{"name": "USB_D", "positive_net": "USB_D+", "negative_net": "USB_D-"},
             {"name": "LVDS0", "positive_net": "LVDS0_P", "negative_net": "LVDS0_N"}]
    result = plan(patterns=["_P/_N", "+/-"], pairs=pairs)
    assert result["change_count"] == 0 and ops(result) == {("noop", "USB_D"), ("noop", "LVDS0")}


def test_unpaired_look_alikes_and_single_legs_are_reported_without_patterns():
    result = plan()
    assert result["changes"] == []
    assert {candidate["name"] for candidate in result["unpaired_candidates"]} == {"USB_D", "LVDS0", "CLK"}
    assert [(leg["net"], leg["missing_partner"]) for leg in result["single_legs"]] == [("TX_P", "TX_N")]


def test_swapped_polarity_is_an_update():
    pairs = [{"name": "LVDS0", "positive_net": "LVDS0_N", "negative_net": "LVDS0_P"}]
    change = plan(patterns=["_P/_N"], pairs=pairs)["changes"][0]
    assert (change["op"], change["reasons"], change["positive_net"]) == ("update", ["polarity"], "LVDS0_P")


def test_pattern_keeps_a_user_name_but_an_explicit_name_renames():
    pairs = [{"name": "Video", "positive_net": "LVDS0_P", "negative_net": "LVDS0_N"}]
    kept = plan(patterns=["_P/_N"], pairs=pairs)["changes"][0]
    assert (kept["op"], kept["name"]) == ("noop", "Video")
    renamed = plan(explicit=[{"name": "LVDS_VIDEO", "positive_net": "LVDS0_P", "negative_net": "LVDS0_N"}], pairs=pairs)["changes"][0]
    assert (renamed["op"], renamed["name"], renamed["existing_name"], renamed["reasons"]) == ("update", "LVDS_VIDEO", "Video", ["name"])


def test_explicit_pair_overrides_the_pattern_and_derives_its_name():
    result = plan(patterns=["_P/_N"], explicit=[{"positive_net": "GND", "negative_net": "VBUS", "name": "ODD"},
                                                 {"positive_net": "LVDS0_P", "negative_net": "LVDS0_N"}])
    assert ops(result) == {("create", "ODD"), ("create", "LVDS0")}
    assert next(change for change in result["changes"] if change["name"] == "LVDS0")["source"] == "explicit"


def test_delete_by_name_and_absent_delete_is_noop():
    pairs = [{"name": "CLK", "positive_net": "CLK_DP", "negative_net": "CLK_DN"}]
    result = plan(pairs=pairs, explicit=[{"name": "CLK", "present": False}, {"name": "GONE", "present": False}])
    assert ops(result) == {("delete", "CLK"), ("noop", "GONE")} and result["change_count"] == 1
    assert {candidate["name"] for candidate in result["unpaired_candidates"]} >= {"CLK"}


def test_blockers():
    pairs = [{"name": "USB_D", "positive_net": "GND", "negative_net": "VBUS"},
             {"name": "OTHER", "positive_net": "LVDS0_P", "negative_net": "SDA"}]
    result = plan(patterns=["+/-", "_P/_N"], pairs=pairs,
                  explicit=[{"positive_net": "NOPE_P", "negative_net": "NOPE_N", "name": "X"},
                            {"positive_net": "GND", "negative_net": "GND", "name": "Y"},
                            {"positive_net": "SDA", "negative_net": "VBUS"}])
    codes = {blocker["code"] for blocker in result["blockers"]}
    assert codes == {"NET_NOT_FOUND", "PAIR_NETS_IDENTICAL", "PAIR_NAME_REQUIRED", "PAIR_NAME_TAKEN", "NET_ALREADY_PAIRED"}


def test_explicit_delete_wins_over_a_pattern_but_not_over_an_explicit_pair():
    pairs = [{"name": "Video", "positive_net": "LVDS0_P", "negative_net": "LVDS0_N"}]
    deleted = plan(patterns=["_P/_N"], pairs=pairs, explicit=[{"name": "Video", "present": False}])
    assert deleted["blockers"] == [] and ops(deleted) == {("delete", "Video")}
    assert {candidate["name"] for candidate in deleted["unpaired_candidates"]} >= {"LVDS0"}
    # With patterns, a delete by nets (or by the pattern's name) keeps the re-plan empty; a user name alone cannot.
    by_nets = {"positive_net": "LVDS0_P", "negative_net": "LVDS0_N", "present": False}
    assert ops(plan(patterns=["_P/_N"], pairs=pairs, explicit=[by_nets])) == {("delete", "Video")}
    assert plan(patterns=["_P/_N"], explicit=[by_nets])["change_count"] == 0
    assert plan(patterns=["_P/_N"], explicit=[{"name": "Video", "present": False}])["change_count"] == 1
    both = plan(pairs=pairs, explicit=[{"name": "Video", "positive_net": "LVDS0_P", "negative_net": "LVDS0_N"}, {"name": "Video", "present": False}])
    assert [blocker["code"] for blocker in both["blockers"]] == ["PAIR_BOTH_KEPT_AND_DELETED"]


def test_class_membership_adds_new_pairs_and_drops_deleted_ones():
    pairs = [{"name": "CLK", "positive_net": "CLK_DP", "negative_net": "CLK_DN"}]
    created = plan(patterns=["_P/_N", "+/-"], class_name="HighSpeed")["class"]
    assert (created["op"], created["members"]) == ("create", ["LVDS0", "USB_D"])
    updated = plan(patterns=["_P/_N"], pairs=pairs, class_name="HighSpeed", class_members=["CLK", "Manual"],
                   explicit=[{"name": "CLK", "present": False}])["class"]
    assert (updated["op"], updated["add"], updated["remove"], updated["members"]) == ("update", ["LVDS0"], ["CLK"], ["LVDS0", "Manual"])
    same = plan(patterns=["_P/_N"], pairs=[{"name": "LVDS0", "positive_net": "LVDS0_P", "negative_net": "LVDS0_N"}],
                class_name="HighSpeed", class_members=["LVDS0"])
    assert same["class"]["op"] == "noop" and same["change_count"] == 0


def test_case_insensitive_names_and_deterministic_output():
    request = {"nets": ["usb_dp", "USB_DN", "a_p", "A_N"], "patterns": ["_DP/_DN", "_P/_N"]}
    first, second = run_json("diff-pairs-plan", [request, request])
    assert first == second and ops(first) == {("create", "usb"), ("create", "a")}


def test_invalid_pattern_fails():
    import pytest
    import subprocess
    with pytest.raises(subprocess.CalledProcessError):
        plan(patterns=["_P"])
