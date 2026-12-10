"""PCB-only reuse block placement (gap U02): plan onto parts already on the board, receipt/if_hash-bound apply."""
from __future__ import annotations

import pytest

from etch_for_altium import etch_reuse as r
from test_etch_reuse import block

MAP = {"U2": "U12", "C3": "C13", "R4": "R14", "R5": "R15", "R6": "R16"}
BOARD = {d: {"at_nm": [90_000_000 + i * 1_000_000, 90_000_000], "rotation_udeg": 0, "side": "top", "locked": False}
         for i, d in enumerate(sorted(MAP.values()))}
BOARD["R99"] = {"at_nm": [5_000_000, 5_000_000], "rotation_udeg": 0, "side": "top", "locked": False}
PLACE = [{"instance": "B", "at_nm": [10_000_000, 38_000_000], "rotation": 90, "designators": MAP, "nets": {"SDA": "SDA_B"}}]
PCB = "sha256:" + "a" * 64


def plan(**kw):
    return r.pcb_plan(block(), placements=kw.get("placements", PLACE), board_components=kw.get("board", BOARD),
                      target_sha256={"pcb": kw.get("pcb", PCB)})


def test_pcb_plan_maps_onto_board_parts_and_is_sealed():
    p = plan()
    assert p["schema"] == r.PCB_PLAN_SCHEMA and p["applicable"] and p["target"]["pcb"] == PCB
    ops = p["room_plan"]["operations"]
    placed = {o["properties"]["designator"] for o in ops if o["family"] == "component-placement"}
    assert placed == set(MAP.values())
    u = next(o for o in ops if o["properties"].get("designator") == "U12")
    assert u["properties"]["at_nm"] == [10_000_000, 38_000_000] and u["properties"]["rotation_udeg"] == 270_000_000
    assert any(o["family"] == "track" and o["properties"]["net_name"] == "SDA_B" for o in ops)
    assert r.verify_pcb_plan(p) is p and plan() == p  # deterministic


@pytest.mark.parametrize("placements, board, code", [
    ([{**PLACE[0], "designators": {k: v for k, v in MAP.items() if k != "R6"}}], BOARD, "REUSE_PCB_DESIGNATOR_MAP"),
    ([{**PLACE[0], "designators": {**MAP, "X1": "X1"}}], BOARD, "REUSE_PCB_DESIGNATOR_MAP"),
    (PLACE, {k: v for k, v in BOARD.items() if k != "R16"}, "REUSE_PCB_COMPONENT_MISSING"),
    (PLACE + [{**PLACE[0], "instance": "C", "at_nm": [60_000_000, 38_000_000]}], BOARD, "REUSE_PCB_DESIGNATOR_REUSED"),
    ([], BOARD, "REUSE_NO_PLACEMENTS"),
])
def test_pcb_plan_refusals(placements, board, code):
    with pytest.raises(r.ReuseError) as e:
        plan(placements=placements, board=board)
    assert e.value.code == code


def test_pcb_plan_reports_board_overlap_as_conflict():
    board = {**BOARD, "R99": {**BOARD["R99"], "at_nm": [10_000_000, 38_000_000]}}
    p = plan(board=board)
    assert not p["applicable"] and p["conflicts"][0]["code"] == "REUSE_BOARD_OVERLAP"
    with pytest.raises(r.ReuseError) as e:
        r.verify_pcb_plan(p)
    assert e.value.code == "REUSE_PLAN_HAS_CONFLICTS"


class Bridge:
    def __init__(self, sha=PCB, verify=True):
        self.sha, self.verify, self.calls = sha, verify, []

    def call(self, action, params):
        self.calls.append(action)
        if action == "pcb.room.apply":
            self.sha = "sha256:" + "b" * 64
            return {"result": {"status": "applied", "applied_count": len(params["plan"]["operations"]),
                               "output_sha256": self.sha}}
        if action == "pcb.room.verify":
            return {"result": {"passed": self.verify, "difference_count": 0 if self.verify else 1}}
        return {"result": {"status": "ok"}}


def apply(p, bridge, **kw):
    return r.live_pcb_apply(bridge, p, pcb="C:/b.PcbDoc", current_sha256=lambda: bridge.sha,
                            receipt=kw.pop("receipt", p["plan_sha256"]), **kw)


@pytest.mark.parametrize("mutate, kw, code", [
    (lambda p: {**p, "schema": "x"}, {}, "REUSE_PCB_PLAN_SCHEMA"),
    (lambda p: {**p, "applicable": False}, {}, "REUSE_PLAN_HASH_MISMATCH"),
    (lambda p: p, {"receipt": "sha256:" + "0" * 64}, "REUSE_RECEIPT_MISMATCH"),
    (lambda p: p, {"if_hash": "sha256:" + "c" * 64}, "REUSE_IF_HASH_MISMATCH"),
])
def test_pcb_apply_refusals_write_nothing(mutate, kw, code):
    bridge = Bridge()
    with pytest.raises(r.ReuseError) as e:
        apply(mutate(plan()), bridge, **kw)
    assert e.value.code == code and "pcb.room.apply" not in bridge.calls


def test_pcb_apply_refuses_a_stale_target_and_dry_run_writes_nothing():
    with pytest.raises(r.ReuseError) as e:
        apply(plan(), Bridge(sha="sha256:" + "d" * 64))
    assert e.value.code == "REUSE_PLAN_STALE"
    bridge = Bridge()
    out = apply(plan(), bridge, dry_run=True, if_hash=PCB.upper().replace("SHA256:", "sha256:"))
    assert out["status"] == "dry-run" and out["receipt"] == plan()["plan_sha256"] and out["operations"] > 0
    assert bridge.calls == []


def test_pcb_apply_writes_verifies_and_returns_receipt():
    bridge = Bridge()
    out = apply(plan(), bridge, if_hash=PCB)
    assert out["status"] == "applied" and out["input_sha256"] == PCB and out["pcb_sha256"] == "sha256:" + "b" * 64
    assert bridge.calls[:3] == ["pcb.room.apply", "pcb.maintenance.run", "pcb.room.verify"]
    with pytest.raises(r.ReuseError) as e:
        apply(plan(), Bridge(verify=False))
    assert e.value.code == "REUSE_VERIFY_FAILED"


def test_pcb_apply_is_an_mcp_write_design_verb_refused_read_only_and_restricted(tmp_path, monkeypatch):
    from etch_for_altium import etch_cli
    from etch_for_altium import etch_mcp_catalog as catalog
    monkeypatch.chdir(tmp_path)
    (tmp_path / "p.json").write_text("{}", encoding="utf-8")
    params = {"plan": "p.json", "pcb": "C:\\W\\T.PcbDoc", "receipt": "sha256:" + "0" * 64}
    assert catalog.declaration("verb", "reuse pcb-apply")["effect"] == "write-design"
    assert catalog.declaration("verb", "reuse pcb-plan")["effect"] == "read"
    assert isinstance(catalog.authorize(catalog.Call("verb", "reuse pcb-apply", params), "full"), catalog.Allowed)
    for mode in ("read-only", "restricted"):
        assert isinstance(catalog.authorize(catalog.Call("verb", "reuse pcb-apply", params), mode), catalog.Refusal)
    assert "etch reuse pcb-apply" in catalog.HUMAN_ONLY["reuse pcb-apply"]
    args = etch_cli.build_parser().parse_args(["reuse", "pcb-apply", "p.json", "--pcb", "T.PcbDoc", "--receipt", "x",
                                               "--if-hash", "y", "--dry-run"])
    assert args.reuse_mode == "pcb-apply" and args.dry_run and args.if_hash == "y"
