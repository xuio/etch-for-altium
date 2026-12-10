"""COPPER-MAP (B25-B27): DRC rows of a copper apply map to IR members from the native row objects (coordinates as
fallback, an explicit reason otherwise), accepted_drc entries match rows present after the write, and a
summaries-only pull is refused at plan input. Rows and the member are the COPPER-LIVE par4 fixtures (Bench1 copy)."""
import pytest

from etch_for_altium import copper_apply, copper_ir
from etch_for_altium.copper_ir import CopperInputError, address
from test_copper_iterative import drc_setup, run, DrcBridge

MM = 1_000_000
GND = address("GND")
# The COPPER-LIVE test track: GND, Top Layer, 0.4 mm, (27.6, 9.73) -> (28.0, 9.73) mm.
LIVE = {"kind": "track", "layer": "Top Layer", "width_nm": 400_000, "start_nm": [27_600_000, 9_730_000],
        "end_nm": [28_000_000, 9_730_000]}
NETS = [{"address": GND, "net": "GND", "remove_members": [], "add_members": [LIVE]}]
LIVE_ID = copper_apply.member_id(GND, LIVE)
CLEARANCE = {"rule": "Clearance", "descriptor": "Clearance Constraint (0.08mm < 0.15mm)  Between Track on TopLayer And Pad on TopLayer"}
UNROUTED = {"rule": "UnRoutedNet", "descriptor": "Un-Routed Net Constraint: Net GND Between Via (27.9,12.9mm) And Track on layer TopLayer (28,9.73mm)"}
ANTENNA = {"rule": "NetAntennae", "descriptor": "Net Antennae: Track (27.6mm,9.73mm)(28mm,9.73mm) on Top Layer"}
# What the native row now carries (violation primitive1/primitive2: kind, net, bounding rectangle in mm).
TRACK_PRIM = {"kind": "track", "net": "GND", "bounds_mm": [27.4, 9.53, 28.2, 9.93]}
PAD_PRIM = {"kind": "pad", "net": "LED_R", "bounds_mm": [28.1, 9.2, 28.9, 10.4]}
HIT = [{"object": "track", "address": GND, "member_id": LIVE_ID}]


def drc(rows, **extra):
    return {"before": 453, "after": 453 + len(rows), "added_count": len(rows), "capped": False, "added": rows,
            "added_by_rule": {r["rule"]: sum(1 for x in rows if x["rule"] == r["rule"]) for r in rows}, **extra}


def report(rows, accepted=(), **extra):
    return copper_apply.drc_report(drc(rows, **extra), NETS, list(accepted), "report")


def first(rep, rule):
    return next(row for group in rep["by_rule"] if group["rule"] == rule for row in group["rows"])


def test_live_net_antennae_row_keeps_its_member():
    assert first(report([ANTENNA]), "NetAntennae")["members"] == HIT


def test_clearance_track_vs_pad_maps_the_track_from_the_native_primitives():
    row = first(report([{**CLEARANCE, "primitives": [TRACK_PRIM, PAD_PRIM]}]), "Clearance")
    assert row["members"] == HIT and "unmapped" not in row


def test_clearance_without_primitives_says_why_it_is_unmapped():
    row = first(report([CLEARANCE]), "Clearance")
    assert row["members"] == [] and row["unmapped"] == "no_object_geometry"


def test_primitive_of_another_net_or_place_does_not_map():
    other = {**TRACK_PRIM, "net": "VBUS"}
    far = {**TRACK_PRIM, "bounds_mm": [1.0, 1.0, 1.8, 1.4]}
    for prim in (other, far):
        row = first(report([{**CLEARANCE, "primitives": [prim, PAD_PRIM]}]), "Clearance")
        assert row["members"] == [] and row["unmapped"] == "objects_not_written"


def test_unrouted_endpoint_row_maps_the_track_at_that_endpoint():
    row = first(report([UNROUTED]), "UnRoutedNet")
    assert row["members"] == HIT and "unmapped" not in row


def test_accepted_entry_whose_row_is_present_is_matched_not_unmatched():
    entry = {"rule": "Top", "object": "X1", "reason": "USB receptacle overhang, accepted BUILD5C3/H172"}
    rep = report([ANTENNA, UNROUTED, CLEARANCE], [entry], accepted_present=[1])
    assert rep["accepted_unmatched"] == [] and rep["accepted"] == [{**entry, "matched": 0, "present": 1}]
    assert rep["unaccepted_count"] == 3   # a present pre-existing row never accepts a new one
    gone = report([ANTENNA], [entry], accepted_present=[0])
    assert gone["accepted_unmatched"] == [entry]


def test_apply_sends_object_entries_and_reads_present_counts(tmp_path):
    seen = {}

    class Present(DrcBridge):
        def call(self, action, params):
            reply = super().call(action, params)
            if "drc_accepted" in params:
                seen["sent"] = params["drc_accepted"]
                reply["drc"]["accepted_present"] = [1 for _ in params["drc_accepted"]]
            return reply

    _, desired, last, p = drc_setup(tmp_path)
    by_object = {"rule": "Top", "object": "X1", "reason": "overhang"}
    by_address = {"rule": "Width", "address": address("B"), "reason": "neck"}
    desired = {**desired, "accepted_drc": [by_address, by_object]}
    bridge = Present(drc_setup(tmp_path)[0].board)
    receipt = run(bridge, desired, last, p, tmp_path)
    assert seen["sent"] == [{"rule": "Top", "object": "X1"}]
    assert receipt["drc"]["accepted"][1]["present"] == 1 and by_object not in receipt["drc"]["accepted_unmatched"]
    assert receipt["drc"]["accepted"][0]["present"] is None


def test_summary_only_pull_is_refused_at_plan_input():
    summary = {"resources": [{"address": GND, "grid_nm": 5, "net": "GND", "schema": copper_ir.SCHEMA,
                              "summary": {"tracks": 12}, "version": 1}]}
    desired = {"resources": [{"address": GND, "grid_nm": 5, "net": "GND", "schema": copper_ir.SCHEMA, "members": []}]}
    with pytest.raises(CopperInputError) as err:
        copper_ir.plan(desired, summary, None, {})
    assert err.value.code == "COPPER_PULL_SUMMARY_ONLY" and "--members" in str(err.value)
