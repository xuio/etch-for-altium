"""PULLTINY1: the copper pull reports the native pieces it folds into longer members (count, native index, layer,
net, length, reason, member id, offset) instead of folding them silently; members, hashes and plans are unchanged."""
from __future__ import annotations

import copy

from etch_for_altium import copper_apply, copper_ir

# Reduced from the BENCH1R calibration board (native sha f8b4ffa7, pcb.query of +3V3 near 32.39, 9.95 mm): two
# 130 nm native tracks, each collinear with a long neighbour, plus the corner tracks and split arcs that meet there.
# Track end points are the query bounds minus half the width (AD26 stores 2.54 nm coordinates, hence 399999).
D0_3V3 = [
    {"kind": "track", "layer": "Top Layer", "width_nm": 399999, "start_nm": [32403539, 9953541], "end_nm": [33993930, 11543929]},
    {"kind": "track", "layer": "Top Layer", "width_nm": 399999, "start_nm": [32403448, 9953450], "end_nm": [32403540, 9953541]},
    {"kind": "track", "layer": "Top Layer", "width_nm": 399999, "start_nm": [32386460, 9946460], "end_nm": [32386552, 9946551]},
    {"kind": "track", "layer": "Top Layer", "width_nm": 399999, "start_nm": [32359999, 9920000], "end_nm": [32386461, 9946460]},
    {"kind": "track", "layer": "Top Layer", "width_nm": 399999, "start_nm": [32359999, 9920001], "end_nm": [32642841, 9637159]},
    {"kind": "track", "layer": "Top Layer", "width_nm": 250000, "start_nm": [32250000, 10030000], "end_nm": [32360000, 9920000]},
    {"kind": "arc", "layer": "Top Layer", "width_nm": 399999, "center_nm": [32395000, 9937930], "radius_nm": 12070,
     "start_angle_udeg": 90000000, "end_angle_udeg": 134418000},
    {"kind": "arc", "layer": "Top Layer", "width_nm": 399999, "center_nm": [32395000, 9937930], "radius_nm": 12070,
     "start_angle_udeg": 134418000, "end_angle_udeg": 135000000},
]


def _pull(segments, net="+3V3"):
    raw = {"status": "pulled", "native_sha256": "sha256:" + "0" * 64, "copper_scope": "pcb.copper",
           "copper_routes": [{"net": net, "segments": copy.deepcopy(segments)}], "copper_missing": []}
    return copper_ir.pull_reply(raw, None, members=True)


def test_d0_tiny_tracks_are_reported_as_folded_not_dropped():
    copper = _pull(D0_3V3)["copper"]
    assert copper["folded_native_count"] == 4
    rows = copper["folded_native"]
    assert [r["native_index"] for r in rows] == [0, 1, 2, 3]
    tiny = [r for r in rows if r["length_nm"] < 1000]
    assert [(r["native_index"], r["length_nm"]) for r in tiny] == [(1, 129), (2, 129)]
    assert {r["reason"] for r in rows} == {"folded_collinear_track"}
    assert all(r["net"] == "+3V3" and r["layer"] == "Top Layer" and r["offset_nm"] <= 10 for r in rows)
    assert copper["fold_warnings"] == [] and copper["folded_native_truncated"] is False
    members = copper["resources"][0]["members"]
    ids = {copper_ir.member_id("pcb.copper.net[\"+3V3\"]", m) for m in members}
    assert {r["into"] for r in rows} <= ids
    # The tiny pieces live on inside the folded members (same end points as the RESEG2 state of this board).
    tracks = {(tuple(m["start_nm"]), tuple(m["end_nm"])) for m in members if m["kind"] == "track"}
    assert ((32403450, 9953450), (33993930, 11543930)) in tracks
    assert ((32360000, 9920000), (32386550, 9946550)) in tracks


def test_report_does_not_change_members_hash_or_second_plan():
    copper = _pull(D0_3V3)["copper"]
    plain = copper_ir.from_route_rows([{"net": "+3V3", "segments": copy.deepcopy(D0_3V3)}])
    assert copper["resources"][0]["members"] == plain["resources"][0]["members"]
    assert copper["resources"][0]["summary"]["hash"] == plain["resources"][0]["summary"]["hash"]
    assert set(copper["resources"][0]) == set(plain["resources"][0])  # no new resource field: states unchanged
    # Convergence (H259/H260): the folded members pull again with no new folds and plan as a noop.
    again = _pull(copper["resources"][0]["members"])["copper"]
    assert again["folded_native_count"] == 0 and "folded_native" not in again
    plan = copper_ir.plan(copper["resources"], again["resources"])
    assert plan["ops"] == []


def _chain(points, width):
    return [{"kind": "track", "layer": "Top Layer", "width_nm": width, "start_nm": list(a), "end_nm": list(b)}
            for a, b in zip(points, points[1:])]


DRIFT = [(0, 0), (5000, 10), (5020, 0), (5040, -10), (5090, -20)]  # found by search: each joint within 10 nm at merge


def test_chain_drift_beyond_the_grid_warns():
    # Every joint passes the 10 nm merge tolerance when it is merged, but earlier joints end 30 nm off the final
    # member: reported as COPPER_FOLD_OFFSET (not covered within the grid, still inside the 200 um copper).
    copper = _pull(_chain(DRIFT, 200000), "N1")["copper"]
    assert len(copper["resources"][0]["members"]) == 1 and copper["folded_native_count"] == 4
    assert max(r["offset_nm"] for r in copper["folded_native"]) == 30
    assert copper["fold_warnings"] and {w["code"] for w in copper["fold_warnings"]} == {"COPPER_FOLD_OFFSET"}


def test_chain_drift_beyond_half_width_warns_joint_lost():
    # The same chain on 40 nm copper: a 30 nm offset leaves the piece end outside the member's copper.
    copper = _pull(_chain(DRIFT, 40), "N1")["copper"]
    assert "COPPER_FOLD_JOINT_LOST" in {w["code"] for w in copper["fold_warnings"]}


def test_report_is_capped_but_counted():
    rows = [{"covered": True, "joint_lost": False, "native_index": i} for i in range(5)]
    report = copper_ir.fold_report(rows, limit=2)
    assert report["folded_native_count"] == 5 and len(report["folded_native"]) == 2 and report["folded_native_truncated"]
    assert copper_ir.fold_report([]) == {"folded_native_count": 0}


def test_compact_pull_keeps_the_fold_count():
    raw = {"status": "pulled", "copper_routes": [{"net": "+3V3", "segments": copy.deepcopy(D0_3V3)}], "copper_missing": []}
    reply = copper_ir.pull_reply(raw, None)
    assert reply["copper"]["folded_native_count"] == 4 and "members" not in reply["copper"]["resources"][0]


def test_apply_pull_hands_the_fold_report_to_the_receipt():
    class Bridge:
        def call(self, action, params):
            return {"status": "pulled", "native_sha256": "sha256:" + "1" * 64, "copper_scope": "pcb.copper",
                    "copper_routes": [{"net": "+3V3", "segments": copy.deepcopy(D0_3V3)}], "copper_missing": []}
    folds: dict = {}
    index, sha = copper_apply._pull(Bridge(), "C:/b.PcbDoc", "C:/bundle", ["pcb.copper"], 10, None, folds)
    assert sha == "1" * 64 and folds["folded_native_count"] == 4 and folds["fold_warnings"] == []
