"""BATCHA-R2R5: refused routes, duplicate copper addresses, absolute DRC readiness."""
import pytest

from etch_for_altium import copper_apply, copper_checkpoint, copper_ir


@pytest.fixture(autouse=True)
def isolated(tmp_path, monkeypatch):
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "config.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    monkeypatch.setenv("ETCH_STANDALONE", "1")
    monkeypatch.setenv("ETCH_REPLY_INLINE_MAX_BYTES", "32768")


def test_delta_preserves_absolute_unrouted_count():
    native = {"before": 52, "after": 52, "added_count": 0, "unrouted_total": [3, 3]}
    assert copper_apply.drc_report(native, [], [], "gate").get("unrouted_total") == [3, 3]


def test_no_drc_is_not_a_verified_checkpoint():
    assert copper_checkpoint.clean_reason({"status": "applied", "output_sha256": "a" * 64, "drc": None})


def test_refused_route_does_not_authorize_deleting_last_good_copper():
    from test_design_route_verify import _compile, pad
    last = _compile(lambda r: r.path("N1", pad("A.1")).go("E", "2mm"))
    failed = _compile(lambda r: r.path("N1", pad("A.1")).go("E", "16mm"))
    assert failed["refused"][0]["code"] == "ROUTE_VERIFY_SHORT"
    try:
        plan = copper_ir.plan(failed, last, last)
    except copper_ir.CopperInputError:
        return
    assert not plan["applicable"] or not any(op["op"] == "remove" for op in plan["ops"])


def test_duplicate_copper_addresses_do_not_silently_discard_a_fragment():
    from test_design_route_verify import _compile, pad
    left = _compile(lambda r: r.path("N1", pad("A.1")).go("E", "2mm"))
    right = _compile(lambda r: r.path("N1", pad("B.1")).go("W", "2mm"))
    both = {"resources": left["resources"] + right["resources"]}
    try:
        plan = copper_ir.plan(both, {"resources": []})
    except copper_ir.CopperInputError:
        return
    assert not plan["applicable"] or sum(len(op.get("add_members", [])) for op in plan["ops"]) == 2


# R2R5FIX (review r2r5 S1/S2): exact asserts on status, clean, the blocked op, the error code, write_ops and apply.

@pytest.mark.parametrize("native, status, clean, unrouted", [
    ({"added_count": 0, "unrouted_total": [3, 3]}, "unrouted", False, 3),
    ({"added_count": 0, "unrouted_total": [3, 0]}, "clean", True, 0),
    ({"added_count": 0}, "clean", True, None),  # older worker: no unrouted_total -> the delta alone decides
    ({"added_count": 1, "added": [{"rule": "Width"}], "unrouted_total": [0, 0]}, "new_violations", False, 0),
])
def test_drc_status_and_clean_agree(native, status, clean, unrouted):
    report = copper_apply.drc_report(native, [], [], "report")
    assert (report["status"], report["clean"], report["unrouted"]) == (status, clean, unrouted)


def test_no_drc_reason_and_ir_only_exemption():
    assert copper_checkpoint.clean_reason({"status": "applied", "output_sha256": "a" * 64, "drc": None}) == "no_drc"
    assert copper_checkpoint.clean_reason({"status": "ir-only", "output_sha256": "a" * 64, "drc": None}) is None


def _refused_pair():
    from test_design_route_verify import _compile, pad
    last = _compile(lambda r: r.path("N1", pad("A.1")).go("E", "2mm"))
    failed = _compile(lambda r: r.path("N1", pad("A.1")).go("E", "16mm"))
    return last, failed


def test_refused_route_plans_a_blocked_op():
    last, failed = _refused_pair()
    plan = copper_ir.plan(failed, last, last)
    assert plan["ops"] == [{"op": "blocked", "address": copper_ir.address("N1"), "reason": "route_refused",
                            "codes": ["ROUTE_VERIFY_SHORT"]}]
    assert plan["counts"].get("blocked") == 1 and not plan["counts"].get("remove")


def test_refused_key_survives_the_plan_copper_file_route(tmp_path):
    import json
    last, failed = _refused_pair()
    files = {}
    for name, value in (("desired", failed), ("actual", last), ("last", last)):
        files[name] = tmp_path / f"{name}.json"; files[name].write_text(json.dumps(value), encoding="utf-8")
    plan = copper_ir.plan_files(str(files["desired"]), str(files["actual"]), str(files["last"]), full=True)
    assert [(op["op"], op["address"]) for op in plan["ops"]] == [("blocked", copper_ir.address("N1"))]


def test_duplicate_address_code():
    from test_design_route_verify import _compile, pad
    left = _compile(lambda r: r.path("N1", pad("A.1")).go("E", "2mm"))
    right = _compile(lambda r: r.path("N1", pad("B.1")).go("W", "2mm"))
    with pytest.raises(copper_ir.CopperInputError) as caught:
        copper_ir.plan({"resources": left["resources"] + right["resources"]}, {"resources": []})
    assert caught.value.code == "COPPER_ADDRESS_DUPLICATE"


def _blocked_setup():
    from test_copper_apply import BOARD, DESIRED, FakeBridge, resources
    desired = {**resources({n: s for n, s in DESIRED.items() if n != "C"}),
               "refused": [{"code": "ROUTE_VERIFY_SHORT", "net": "C", "path": 0}]}
    last = resources(BOARD)
    return FakeBridge(BOARD), desired, last, copper_ir.plan(desired, resources(BOARD), last)


def test_write_ops_skip_blocked():
    _, _, _, plan = _blocked_setup()
    assert {op["op"] for op in plan["ops"]} == {"update", "add", "blocked"}
    nets, adopted = copper_apply.write_ops(plan)
    assert copper_ir.address("C") not in {n["address"] for n in nets} and not adopted


def test_apply_keeps_blocked_net_copper_and_state(tmp_path):
    import json
    from test_copper_apply import BOARD, native_writes
    bridge, desired, last, plan = _blocked_setup()
    state = tmp_path / "state.json"
    receipt = copper_apply.apply(bridge, "C:/canary/b.PcbDoc", plan, plan["plan_hash"], desired, last_applied=last,
                                 state_path=str(state), work_dir=str(tmp_path / "w"))
    assert receipt["status"] == "applied" and copper_ir.address("C") in receipt["unchanged_nets"]
    assert [n["net"] for n in native_writes(bridge)[0][1]["nets"]] == ["A", "B"]
    assert bridge.board["C"] == BOARD["C"]
    kept = copper_ir._index(json.loads(state.read_text(encoding="utf-8")), "state")
    assert kept[copper_ir.address("C")] == copper_ir._index(last, "last")[copper_ir.address("C")]
