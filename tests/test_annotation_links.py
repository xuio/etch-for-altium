"""design.annotation_swap.apply link check per side (ProviderData AnnotationLinkCore, run offline)."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
pytestmark = pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")

# Native values from test machine design.annotation_swap.inspect of a multipart fixture: multipart G3FPGA01
# is schematic "U1A" (part 1 of 3) and PCB "U1"; its DM_LogicalDesignator (annotation_source_parts) is "U1".
MULTI = "G3FPGA01=U1A,U1"
SINGLE = "R7UID=R7,R7"


def verify(before, after, annotate=()):
    args = ["dotnet", str(CLI), "annotation-link-verify"]
    for flag, rows in (("--before", before), ("--after", after), ("--annotate", annotate)):
        for row in rows:
            args += [flag, row]
    result = subprocess.run(args, capture_output=True, text=True)
    assert result.returncode in (0, 3), result.stderr
    return json.loads(result.stdout)


def test_single_part_annotate_still_expects_to_on_both_sides():
    assert verify([SINGLE, MULTI], ["R7UID=R9,R9", MULTI], ["R7UID=R7,R9"])["status"] == "match"
    body = verify([SINGLE], ["R7UID=R9,R7"], ["R7UID=R7,R9"])
    assert body["status"] == "mismatch" and (body["expected"], body["expected_pcb"]) == ("R9", "R9")


def test_multipart_annotate_keeps_the_part_suffix_on_the_schematic_side_only():
    assert verify([MULTI], ["G3FPGA01=U9A,U9"], ["G3FPGA01=U1,U9"])["status"] == "match"


@pytest.mark.parametrize("after,expected", [
    ("G3FPGA01=U9,U9", ("U9A", "U9")),       # schematic lost its part suffix
    ("G3FPGA01=U9A,U9A", ("U9A", "U9")),     # PCB took the part suffix
    ("G3FPGA01=U1A,U1", ("U9A", "U9")),      # annotate never reached the board
    ("G3FPGA01=U8A,U8", ("U9A", "U9")),      # wrong designator
])
def test_a_real_multipart_mismatch_still_fails(after, expected):
    body = verify([MULTI], [after], ["G3FPGA01=U1,U9"])
    assert body["status"] == "mismatch" and body["code"] == "COMPONENT_LINK_MISMATCH" and body["uid"] == "G3FPGA01"
    assert (body["expected"], body["expected_pcb"]) == expected


def test_unannotated_multipart_keeps_each_side_exactly():
    assert verify([MULTI, SINGLE], [MULTI, "R7UID=R9,R9"], ["R7UID=R7,R9"])["status"] == "match"
    body = verify([MULTI], ["G3FPGA01=U1A,U1A"])
    assert body["status"] == "mismatch" and (body["expected"], body["expected_pcb"]) == ("U1A", "U1")


def keys(pcb, schematic):
    args = ["dotnet", str(CLI), "annotation-link-keys"]
    for flag, rows in (("--pcb", pcb), ("--schematic", schematic)):
        for row in rows:
            args += [flag, row]
    result = subprocess.run(args, capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)["keys"]


def test_hierarchical_pcb_uid_links_by_its_leaf():
    # Live census (PINSWAP15): a 3-level board stores "CMNQHMEI\BDQPYOIJ\FWFXDAGW"; the schematic part is "FWFXDAGW".
    got = keys(["CMNQHMEI\\BDQPYOIJ\\FWFXDAGW", "\\R7UID", "XFLAT1"], ["FWFXDAGW", "R7UID", "XFLAT1"])
    assert got == {"CMNQHMEI\\BDQPYOIJ\\FWFXDAGW": "FWFXDAGW", "R7UID": "R7UID", "XFLAT1": "XFLAT1"}


def test_repeated_channel_leaf_stays_unlinked():
    got = keys(["CHA\\X1", "CHB\\X1"], ["X1"])
    assert got == {"CHA\\X1": "CHA\\X1", "CHB\\X1": "CHB\\X1"}


def test_exact_pcb_uid_wins_over_a_path_sharing_its_leaf():
    got = keys(["X1", "SHEET\\X1", "SHEET\\NOPE"], ["X1"])
    assert got == {"SHEET\\NOPE": "SHEET\\NOPE", "SHEET\\X1": "SHEET\\X1", "X1": "X1"}


def sibling(uid, parts, pcb):
    args = ["dotnet", str(CLI), "annotation-link-sibling", "--uid", uid]
    for flag, rows in (("--part", parts), ("--pcb", pcb)):
        for row in rows:
            args += [flag, row]
    result = subprocess.run(args, capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)["linked"]


# Live census (PINSWAP17, par3 canary mb12, 3-level board): 37 "schematic UID .. has no PCB link" blockers, all
# unlinked gates of multipart parts (U1 = 31 gates, U11 = 2) whose one linked gate the board names "U1" / "U11".
U1 = ["JUMLOEDH=U1A,1,31", "UDNBJJIE=U1C,3,31", "QEUAHAWP=U1AA,27,31", "LINKED01=U1B,2,31"]


@pytest.mark.parametrize("uid", ["JUMLOEDH", "UDNBJJIE", "QEUAHAWP"])
def test_multipart_gate_links_through_its_one_linked_sibling(uid):
    assert sibling(uid, U1, ["LINKED01=U1"]) is True


def test_two_gate_part_links_through_the_other_gate():
    assert sibling("AYJIFATV", ["AYJIFATV=U11A,1,2", "U11B0001=U11B,2,2"], ["U11B0001=U11"]) is True


def test_sibling_link_still_refuses_a_wrong_designator_or_two_linked_gates():
    assert sibling("JUMLOEDH", U1, ["LINKED01=U7"]) is False
    assert sibling("JUMLOEDH", U1, ["LINKED01=U1", "UDNBJJIE=U1"]) is False
    assert sibling("R7UID", ["R7UID=R7,1,1"], ["LINKED01=R7"]) is False


def targets(pins, target, schematic):
    args = ["dotnet", str(CLI), "annotation-link-target", "--target", target]
    for flag, rows in (("--pin", pins), ("--schematic", schematic)):
        for row in rows:
            args += [flag, row]
    result = subprocess.run(args, capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)["target"]


def test_compiled_net_pin_with_a_sheet_path_matches_the_schematic_target():
    # Live PINSWAP20 apply (SWAP_FIXTURE_HEALTH_FAILED): compiled net TRD1_N carries "MQJMXSTQ\AYJIFATV" (U11A)
    # and "MQJMXSTQ\VUJHGWLU" (J11); the plan target is the schematic part "AYJIFATV".
    pins = ["MQJMXSTQ\\VUJHGWLU", "MQJMXSTQ\\AYJIFATV"]
    assert targets(pins, "AYJIFATV", ["AYJIFATV", "VUJHGWLU"]) == [False, True]


def test_compiled_net_target_exact_and_flat_uids_still_match():
    assert targets(["\\R7UID", "XFLAT1"], "R7UID", ["R7UID", "XFLAT1"]) == [True, False]
    assert targets(["X1", "SHEET\\X1"], "X1", ["X1"]) == [True, False]


def test_compiled_net_target_on_a_repeated_channel_leaf_stays_unmatched():
    assert targets(["CHA\\X1", "CHB\\X1"], "X1", ["X1"]) == [False, False]


def reverse_blocking(rows, preflight):
    args = ["dotnet", str(CLI), "reverse-sync-blocking"]
    for row in rows:
        args += ["--row", row]
    for row in preflight:
        args += ["--preflight", row]
    result = subprocess.run(args, capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)["blocking"]


def test_preexisting_board_only_mounting_holes_do_not_block_update_schematics():
    # Live PINSWAP21 apply (NATIVE_REVERSE_SYNC_MAPPING_UNSUPPORTED): rows 0-3 = MH1-MH4 "Extra Pins in Nets" on GND,
    # PCB-only (object2), no schematic action, already in the preflight; rows 4-7 = the swap's U11 pins (actionable).
    mh = ["1127bd58", "6ab69dd7", "08d011c4", "999e345c"]
    rows = [f"{i},1,1" for i in mh] + ["9887f5e1,0,1", "fa2ba22d,0,1", "ecf6b037,0,1", "68e7c94c,0,1"]
    assert reverse_blocking(rows, [f"{i},0" for i in mh]) == []


def test_new_or_preflight_actionable_unsupported_connectivity_rows_still_block():
    rows = ["1127bd58,1,1", "NEW00001,1,1", "AAAA0001,1,1", "BBBB0001,1,0"]
    # AAAA0001 had a schematic action in the preflight, so it is not a kept target-only row.
    assert reverse_blocking(rows, ["1127bd58,0", "AAAA0001,1"]) == [1, 2]
    assert reverse_blocking(rows, []) == [0, 1, 2]
