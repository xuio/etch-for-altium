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


# COPPER-MAP2 (B26): the live Top/X1 row names no designator in its descriptor; the row's primitive (X1, a
# component) does. One rule for the native present count (RouteApplyGuard.CountAccepted) and the host match.
ROOM = {"rule": "Top", "descriptor": "Room Definition Between Component on TopLayer And Rule on TopLayer",
        "primitives": [{"kind": "component", "net": None, "bounds_mm": [26.0, 8.0, 31.0, 12.0], "component": "X1"}]}
ROOM_U1 = {**ROOM, "primitives": [{**ROOM["primitives"][0], "component": "U1"}]}
PAD_X1 = {**CLEARANCE, "primitives": [TRACK_PRIM, {**PAD_PRIM, "component": "X1"}]}


def test_accepted_entry_matches_a_room_row_by_its_component_primitive():
    entry = {"rule": "Top", "object": "X1", "reason": "USB receptacle overhang"}
    rep = report([ROOM, ROOM_U1], [entry])
    assert rep["accepted"][0]["matched"] == 1 and rep["accepted_unmatched"] == []
    assert [r["accepted"] for r in first_group(rep, "Top")] == [True, False]   # the U1 row stays unaccepted
    assert rep["unaccepted_count"] == 1


def test_accepted_entry_matches_a_pad_row_by_its_owner_component():
    entry = {"rule": "Clearance", "object": "X1", "reason": "fine pitch"}
    assert report([PAD_X1], [entry])["accepted"][0]["matched"] == 1
    assert report([CLEARANCE], [entry])["accepted"][0]["matched"] == 0   # no primitives, no X1 in the text


def test_host_and_native_share_the_object_rule():
    assert copper_apply.accepted_object_matches("X1", ROOM["descriptor"], ["X1"])
    assert not copper_apply.accepted_object_matches("X1", ROOM["descriptor"], ["U1"])
    assert copper_apply.accepted_object_matches("X1", "Clearance Between Pad X1-4 And Track", [])
    assert copper_apply.accepted_object_matches("*", "", [])


def first_group(rep, rule):
    return next(group["rows"] for group in rep["by_rule"] if group["rule"] == rule)


# COPPER-MAP2 (B28): plan-copper takes the pull-copper reply as written, resolves relative paths and names a
# missing or malformed input; a host-path pull without --bundle is refused before the bridge is made.
MEMBER = {"kind": "track", "layer": "Top Layer", "width_nm": 400_000, "start_nm": [0, 0], "end_nm": [1_000_000, 0]}
RES = {"address": GND, "grid_nm": 5, "net": "GND", "schema": copper_ir.SCHEMA, "members": [MEMBER], "version": 1}
PULL_REPLY = {"status": "pulled", "path": "C:\\Etch\\w\\Bench1.PcbDoc", "dirty_address_count": 154,
              "copper": {"scope": "pcb.copper", "resources": [RES], "missing": []}, "next": ["plan-copper"]}


def write(path, value):
    import json
    path.write_text(value if isinstance(value, str) else json.dumps(value), encoding="utf-8")
    return path


def test_raw_pull_reply_is_accepted_as_actual(tmp_path):
    write(tmp_path / "d.json", {"resources": [RES]}); write(tmp_path / "a.json", PULL_REPLY)
    value = copper_ir.plan_files(str(tmp_path / "d.json"), str(tmp_path / "a.json"))
    assert value["applicable"] is True


def test_raw_summary_pull_reply_is_summary_only(tmp_path):
    summary = {**PULL_REPLY, "copper": {**PULL_REPLY["copper"], "resources": [{k: v for k, v in RES.items() if k != "members"}
                                                                         | {"summary": {"tracks": 1}}]}}
    with pytest.raises(CopperInputError) as err:
        copper_ir.plan(desired={"resources": [RES]}, actual=summary)
    assert err.value.code == "COPPER_PULL_SUMMARY_ONLY"


def test_relative_paths_resolve_against_the_working_directory(tmp_path, monkeypatch):
    write(tmp_path / "d.json", {"resources": [RES]}); write(tmp_path / "a.json", PULL_REPLY)
    monkeypatch.chdir(tmp_path)
    assert copper_ir.plan_files("d.json", "a.json", output="plan.json")["applicable"] is True
    assert (tmp_path / "plan.json").is_file()


def test_missing_relative_path_names_the_resolved_path(tmp_path, monkeypatch):
    monkeypatch.chdir(tmp_path)
    write(tmp_path / "d.json", {"resources": [RES]})
    with pytest.raises(CopperInputError) as err:
        copper_ir.plan_files("d.json", "nope/a.json")
    assert err.value.code == "COPPER_INPUT_NOT_FOUND" and str(tmp_path / "nope" / "a.json") in str(err.value)
    assert "--actual" in str(err.value)


@pytest.mark.parametrize("garbage", ["not json {", "[1, 2]", '"text"', "42", '{"status": "pulled", "path": "x"}',
                                     '{"resources": "x"}', '{"a": "b"}'])
def test_garbage_actual_is_a_named_error(tmp_path, garbage):
    write(tmp_path / "d.json", {"resources": [RES]}); write(tmp_path / "a.json", garbage)
    with pytest.raises(CopperInputError) as err:
        copper_ir.plan_files(str(tmp_path / "d.json"), str(tmp_path / "a.json"))
    assert err.value.code == "COPPER_INPUT_INVALID" and "--actual" in str(err.value)


def test_garbage_actual_via_cli_is_a_coded_error_not_a_traceback(tmp_path, monkeypatch, capsys):
    from etch_for_altium import etch_cli
    monkeypatch.setenv("ETCH_ERRORS", "json")
    write(tmp_path / "d.json", {"resources": [RES]}); write(tmp_path / "a.json", {"status": "pulled", "copper": "x"})
    code = etch_cli.main(["plan-copper", "--desired", str(tmp_path / "d.json"), "--actual", str(tmp_path / "a.json")])
    assert code == 2 and '"COPPER_INPUT_INVALID"' in capsys.readouterr().err


def test_host_pcb_pull_without_bundle_is_refused_before_the_bridge(monkeypatch, capsys):
    from unittest.mock import patch
    from etch_for_altium import etch_cli
    monkeypatch.setenv("ETCH_ERRORS", "json")
    with patch("etch_for_altium.etch_cli._bridge", side_effect=AssertionError("bridge made")):
        code = etch_cli.main(["pull", r"C:\Etch\w\Bench1\Bench1.PcbDoc", "--scope", "pcb.copper", "--members"])
    err = capsys.readouterr().err
    assert code == 2 and '"BUNDLE_REQUIRED"' in err and "--bundle" in err and "Bench1" in err
