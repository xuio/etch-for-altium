"""schematic.junctions.cross plan/apply pure core (SchCoordRoundCore.Crossings + SchCrossJunctionCore via ProviderDataCli)."""

from providerdata_cli import run_json

G = 100000  # 10 mil internal

# A horizontal through (5G, 0), B vertical through it: one interior-interior 4-way crossing.
A = {"id": "A", "vertices": [[0, 0], [10 * G, 0]]}
B = {"id": "B", "vertices": [[5 * G, -5 * G], [5 * G, 5 * G]]}
J = {"id": "J1", "x": 5 * G, "y": 0}


def plan(wires, junctions=()):
    return run_json("cross-junctions-plan", {"wires": list(wires), "junctions": list(junctions)})


def decide(mode, wires, junctions=(), grid=G):
    return run_json("cross-junctions-decide", {"mode": mode, "grid": grid, "wires": list(wires), "junctions": list(junctions)})


def test_plan_lists_crossing_without_junction():
    result = plan([A, B])
    assert result["crossing_count"] == 1 and result["without_junction"] == 1 and result["with_junction"] == 0
    c = result["crossings"][0]
    assert (c["x"], c["y"], c["wire_a"], c["segment_a"], c["wire_b"], c["segment_b"], c["junction"]) == (5 * G, 0, "A", 1, "B", 1, None)


def test_plan_lists_crossing_with_junction():
    result = plan([A, B], [J])
    assert result["with_junction"] == 1 and result["crossings"][0]["junction"] == "J1"


def test_t_and_end_to_end_touches_are_not_crossings():
    t = {"id": "T", "vertices": [[5 * G, 0], [5 * G, 5 * G]]}
    corner = {"id": "C", "vertices": [[10 * G, 0], [10 * G, 3 * G]]}
    parallel = {"id": "P", "vertices": [[0, G], [10 * G, G]]}
    assert plan([A, t, corner, parallel])["crossing_count"] == 1  # T crosses P at (5G, G); ends and Ts do not count
    assert plan([A, t, corner])["crossing_count"] == 0


def test_junction_mode_adds_junctions_only_where_missing():
    other = {"id": "C", "vertices": [[8 * G, -G], [8 * G, G]]}
    result = decide("junction", [A, B, other], [J])
    assert result["status"] == "apply" and result["add_junctions"] == [[8 * G, 0]] and result["remove_junctions"] == []
    assert sorted(result["expected"]["junctions"]) == ["500000,0", "800000,0"]


def test_unjunction_mode_removes_crossing_junctions():
    result = decide("unjunction", [A, B], [J])
    assert result["remove_junctions"] == ["J1"] and result["expected"]["junctions"] == []


def test_noop_when_nothing_to_do():
    assert decide("unjunction", [A, B])["status"] == "noop"
    assert decide("junction", [A, B], [J])["status"] == "noop"
    assert decide("split_t", [A, B])["status"] == "noop"


def test_split_t_turns_a_junctioned_cross_into_two_tees_one_grid_apart():
    result = decide("split_t", [A, B], [J])
    assert result["status"] == "apply"
    split = result["splits"][0]
    assert split["wire"] == "B" and split["keep"] == [[5 * G, -5 * G], [5 * G, 0]]
    assert split["add"] == [[6 * G, 0], [6 * G, G], [5 * G, G], [5 * G, 5 * G]]
    assert result["add_junctions"] == [[6 * G, 0]]
    after = plan([A, {"id": "B1", "vertices": split["keep"]}, {"id": "B2", "vertices": split["add"]}])
    assert after["crossing_count"] == 0


def test_split_t_without_room_is_a_conflict():
    short = {"id": "S", "vertices": [[5 * G, -5 * G], [5 * G, G // 2]]}
    result = decide("split_t", [A, short], [J])
    assert result["code"] == "CROSS_CONFLICTS" and [c["code"] for c in result["conflicts"]] == ["CROSS_NO_ROOM"]


def test_split_t_jog_touching_a_third_wire_is_a_conflict():
    third = {"id": "X", "vertices": [[5 * G + G // 2, G], [5 * G + G // 2, 3 * G]]}
    result = decide("split_t", [A, B, third], [J])
    assert [c["code"] for c in result["conflicts"]] == ["CROSS_NEW_TOUCH"]


def test_invalid_mode_and_grid_are_refused():
    assert decide("bogus", [A, B])["code"] == "CROSS_MODE_INVALID"
    assert decide("split_t", [A, B], [J], grid=0)["code"] == "CROSS_GRID_INVALID"


def test_verify_compares_wire_and_junction_multisets():
    expected = decide("unjunction", [A, B], [J])["expected"]
    ok = run_json("cross-junctions-verify", {"expected": expected, "readback": {"wires": [A, B], "junctions": []}})
    assert ok["ok"] is True
    bad = run_json("cross-junctions-verify", {"expected": expected, "readback": {"wires": [A, B], "junctions": [J]}})
    assert bad["ok"] is False and bad["extra_junctions"] == ["500000,0"]


def test_split_t_new_wire_copies_source_wire_style():
    # Live finding S13-JUNCTIONS-LIVE1: the new wire came back with Altium's default style (8388608 / 1).
    source = {**B, "color": 255, "line_width": 2}
    result = decide("split_t", [A, source], [J])
    split = result["splits"][0]
    assert split["style"] == {"color": 255, "line_width": 2}
    key = ";".join(f"{x},{y}" for x, y in split["add"])
    assert result["expected"]["styles"] == [{"wire": key, "color": 255, "line_width": 2}]
    expected = result["expected"]
    junctions = [{"id": f"J{i}", "x": int(k.split(",")[0]), "y": int(k.split(",")[1])} for i, k in enumerate(expected["junctions"])]
    keep = {"id": "B1", "vertices": split["keep"], "color": 255, "line_width": 2}
    added = {"id": "B2", "vertices": split["add"], "color": 255, "line_width": 2}
    ok = run_json("cross-junctions-verify", {"expected": expected, "readback": {"wires": [A, keep, added], "junctions": junctions}})
    assert ok["ok"] is True and ok["style_mismatches"] == []
    assert ok["new_wires"] == [{"wire": key, "color": 255, "line_width": 2, "source_color": 255, "source_line_width": 2}]
    default = {**added, "color": 8388608, "line_width": 1}
    bad = run_json("cross-junctions-verify", {"expected": expected, "readback": {"wires": [A, keep, default], "junctions": junctions}})
    assert bad["ok"] is False
    assert bad["style_mismatches"] == [{"wire": key, "color": 8388608, "line_width": 1, "source_color": 255, "source_line_width": 2}]


def test_split_t_unstyled_source_expects_no_style():
    assert decide("split_t", [A, B], [J])["splits"][0]["style"] is None
