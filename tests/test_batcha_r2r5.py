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
