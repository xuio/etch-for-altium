"""schematic.coords.round.plan pure core (SchCoordRoundCore via ProviderDataCli round-coords-plan)."""

from providerdata_cli import run_json

G = 100000  # 10 mil internal


def plan(points=(), wires=()):
    return run_json("round-coords-plan", {"grid": G, "points": list(points), "wires": list(wires)})


def test_on_grid_document_plans_nothing():
    result = plan([{"kind": "component", "id": "U1", "x": 2 * G, "y": -3 * G}], [{"id": "W1", "vertices": [[0, 0], [5 * G, 0]]}])
    assert result["off_grid_count"] == 0 and result["conflict_count"] == 0


def test_off_grid_point_and_vertex_snap_to_nearest_halves_away_from_zero():
    result = plan([{"kind": "port", "id": "P1", "x": G + G // 2, "y": -(G + G // 2)}], [{"id": "W1", "vertices": [[0, 0], [3 * G + 40000, 0]]}])
    assert result["points"] == [{"kind": "port", "id": "P1", "from": [150000, -150000], "to": [200000, -200000]}]
    assert result["wire_vertices"] == [{"id": "W1", "index": 2, "from": [340000, 0], "to": [300000, 0]}]
    assert result["conflict_count"] == 0


def test_snap_that_collapses_a_segment_is_a_conflict():
    result = plan(wires=[{"id": "W1", "vertices": [[0, 0], [20000, 0]]}])
    assert [c["code"] for c in result["conflicts"]] == ["SEGMENT_COLLAPSED"]


def test_snap_that_overlaps_two_wires_is_a_conflict():
    wires = [{"id": "A", "vertices": [[0, 0], [5 * G, 0]]}, {"id": "B", "vertices": [[G, 30000], [4 * G, 30000]]}]
    result = plan(wires=wires)
    assert [c["code"] for c in result["conflicts"]] == ["WIRE_OVERLAP"]


def test_snap_that_lands_a_wire_end_on_another_wire_is_a_new_touch():
    wires = [{"id": "A", "vertices": [[0, 0], [5 * G, 0]]}, {"id": "B", "vertices": [[2 * G, 3 * G], [2 * G, 30000]]}]
    result = plan(wires=wires)
    assert [c["code"] for c in result["conflicts"]] == ["WIRE_NEW_TOUCH"]


def test_existing_touch_is_not_a_conflict():
    wires = [{"id": "A", "vertices": [[0, 0], [5 * G, 0]]}, {"id": "B", "vertices": [[2 * G, 3 * G + 1], [2 * G, 0]]}]
    assert plan(wires=wires)["conflict_count"] == 0


# schematic.coords.round.apply gate, readback and rollback (SchCoordRoundCore.Decide / Verify / Restore)

H = "ab" * 32


def decide(plan_result, if_hash=H, actual=H):
    return run_json("round-coords-decide", {"if_hash": if_hash, "actual_sha256": actual, "plan": plan_result})


def test_apply_refuses_if_hash_mismatch_before_anything_else():
    conflicted = plan(wires=[{"id": "W1", "vertices": [[0, 0], [20000, 0]]}])
    result = decide(conflicted, if_hash="cd" * 32)
    assert (result["decision"], result["http"], result["code"]) == ("refuse", 409, "SHA256_MISMATCH")


def test_apply_accepts_upper_case_and_prefixed_if_hash():
    assert decide(plan(), if_hash="sha256:" + H.upper())["decision"] == "noop"


def test_apply_refuses_a_plan_with_conflicts():
    result = decide(plan(wires=[{"id": "W1", "vertices": [[0, 0], [20000, 0]]}]))
    assert (result["decision"], result["http"], result["code"]) == ("refuse", 422, "ROUND_CONFLICTS")
    assert [c["code"] for c in result["conflicts"]] == ["SEGMENT_COLLAPSED"]


def test_apply_on_grid_document_is_noop():
    assert decide(plan([{"kind": "component", "id": "U1", "x": G, "y": G}]))["decision"] == "noop"


def test_apply_off_grid_document_applies():
    assert decide(plan([{"kind": "port", "id": "P1", "x": G + 1, "y": G}]))["decision"] == "apply"


def _moved():
    points = [{"kind": "port", "id": "P1", "x": G + 30000, "y": G}]
    wires = [{"id": "W1", "vertices": [[0, 0], [3 * G + 40000, 0]]}]
    return plan(points, wires)


def test_readback_at_targets_verifies():
    readback = {"points": [{"kind": "port", "id": "P1", "x": G, "y": G}], "wires": [{"id": "W1", "vertices": [[0, 0], [3 * G, 0]]}]}
    assert run_json("round-coords-verify", {"plan": _moved(), "readback": readback})["mismatch_count"] == 0


def test_readback_mismatch_is_reported():
    readback = {"points": [{"kind": "port", "id": "P1", "x": G + 30000, "y": G}], "wires": [{"id": "W1", "vertices": [[0, 0], [3 * G, 0]]}]}
    result = run_json("round-coords-verify", {"plan": _moved(), "readback": readback})
    assert result["mismatches"][0] == {"id": "P1", "expected": [G, G], "actual": [G + 30000, G]}
    assert result["mismatches"][-1]["code"] == "OFF_GRID_REMAINS"


def test_readback_missing_wire_is_a_mismatch():
    readback = {"points": [{"kind": "port", "id": "P1", "x": G, "y": G}], "wires": []}
    result = run_json("round-coords-verify", {"plan": _moved(), "readback": readback})
    assert result["mismatches"] == [{"id": "W1", "index": 2, "expected": [3 * G, 0], "actual": None}]


def test_fault_rollback_restores_bytes_exactly(tmp_path):
    import hashlib

    original = bytes(range(256)) * 4
    doc, backup = tmp_path / "a.SchDoc", tmp_path / "a.SchDoc.bak"
    doc.write_bytes(original)
    backup.write_bytes(original)
    doc.write_bytes(b"saved by a faulted apply")
    digest = hashlib.sha256(original).hexdigest()
    result = run_json("round-coords-restore", {"path": str(doc), "backup": str(backup), "sha256": digest})
    assert result == {"sha256": digest} and doc.read_bytes() == original


def test_rollback_with_wrong_expected_hash_fails_closed(tmp_path):
    doc, backup = tmp_path / "a.SchDoc", tmp_path / "a.SchDoc.bak"
    doc.write_bytes(b"x")
    backup.write_bytes(b"y")
    assert run_json("round-coords-restore", {"path": str(doc), "backup": str(backup), "sha256": "00" * 32})["code"] == "ROLLBACK_FAILED"
