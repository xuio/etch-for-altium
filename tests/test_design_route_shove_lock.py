"""ROUTE-DSL1D-B: shove + route lock (dependencies), net-class modes, shove limits (owner H200, ruling 01:02).

Same synthetic board as test_design_route_shove: N1 (the head) shoves N2 down under keepout KA.
"""
from __future__ import annotations

import json

import pytest

from etch_for_altium.design import DesignError, NetClass
from etch_for_altium.design.route import Placement, Routes, ViaStyle, compile_routes, pad
from etch_for_altium.design.route_lock import load_lock
from test_design_route_shove import _ctx, _head, _n2, _net


def _routes(mode="shove", **kw):
    r = Routes(width="0.2mm", style="45-arc", vias={"v": ViaStyle("0.6mm", "0.3mm")}, **kw)
    _n2(r)
    _head(r, mode)
    return r


def _run(r, ctx=None, **kw):
    ctx = ctx or _ctx()
    return compile_routes(r, Placement.from_context(ctx), context=ctx, **kw)


def _dump(ir):
    return json.dumps({k: v for k, v in ir.items() if k != "lock"}, sort_keys=True)


def test_lock_with_shove_second_run_reuses_all_legs(tmp_path):
    lock = tmp_path / "b.routes.lock.json"
    fresh = _run(_routes())
    first = _run(_routes(), lock=lock)
    assert first["shove"][0]["status"] == "shoved"
    assert _dump(first) == _dump(fresh)
    legs = load_lock(lock)["legs"]
    deps = {k: v["shoved_by"] for k, v in legs.items() if "shoved_by" in v}
    assert deps and set(deps.values()) == {"N1#0"} and all(k.startswith("N2#0") for k in deps), deps
    second = _run(_routes(), lock=lock)
    assert second["lock"]["resolved"] == [] and second["lock"]["written"] is False
    assert sorted(second["lock"]["reused"]) == sorted(legs)
    assert _dump(second) == _dump(fresh)
    assert second["lock"]["shoved"] == deps
    frozen = _run(_routes(), lock=lock, frozen=True)
    assert _dump(frozen) == _dump(fresh)


def test_lock_head_change_resolves_displaced_route(tmp_path):
    lock = tmp_path / "b.routes.lock.json"
    _run(_routes(), lock=lock)
    walk = _run(_routes(None), lock=lock)  # head no longer shoves: the displaced legs drop, N2 keeps its own leg
    assert "shove" not in walk
    assert _dump(walk) == _dump(_run(_routes(None)))
    assert any("^by" in k for k in walk["lock"]["dropped"]) and "N2#0.0>pad D.1" in walk["lock"]["reused"]
    _run(_routes(), lock=lock)
    ctx = _ctx(keepouts=[("KA", 7, 5.55, 13, 8), ("KB", 15.2, 6.6, 15.8, 7.4)])  # the head's area changes
    moved = _run(_routes(), ctx, lock=lock)
    assert _dump(moved) == _dump(_run(_routes(), ctx))
    assert moved["lock"]["resolved"], moved["lock"]


def test_lock_mode_narrowed_to_frozen_relock_without_lock():
    r = _routes()
    for kw in ({"frozen": True}, {"relock": True}):
        with pytest.raises(DesignError) as e:
            _run(r, **kw)
        assert e.value.code == "ROUTE_LOCK_MODE"


def test_net_class_modes():
    by_net = _run(_routes(None, modes={"N1": "shove"}))
    by_class = _run(_routes(None, modes={NetClass("HEADS", "N1"): "shove"}))
    assert _dump(by_class) == _dump(by_net) and by_class["shove"][0]["status"] == "shoved"
    net_wins = _run(_routes(None, modes={NetClass("ALL", "N1", "N2"): "shove", "N1": "walkaround"}))
    assert net_wins["resources"] == _run(_routes(None))["resources"]
    assert [rec["net"] for rec in net_wins["shove"]] == ["N2"]  # N1 kept its own key: walkaround
    with pytest.raises(DesignError) as e:
        Routes(width="0.2mm", modes={NetClass("A", "N1"): "shove", NetClass("B", "N1"): "walkaround"})
    assert e.value.code == "ROUTE_MODE" and "N1" in str(e.value)
    with pytest.raises(DesignError) as e:
        Routes(width="0.2mm", modes={3: "shove"})
    assert e.value.code == "ROUTE_MODE"


def test_shove_limits_fall_back_with_report():
    ok = _run(_routes())["shove"][0]
    assert ok["status"] == "shoved" and ok["displaced"][0]["displacement_nm"] > 0
    for limits, name in (({"max_routes": 0}, "max_routes"), ({"max_displacement": "0.01mm"}, "max_displacement")):
        ir = _run(_routes(shove_limits=limits))
        rec = ir["shove"][0]
        assert rec["status"] == "walkaround" and rec["limit"]["name"] == name, rec
        assert name in rec["reason"] and rec["displaced"] == []
        assert _dump({"resources": ir["resources"]}) == _dump({"resources": _run(_routes(None))["resources"]})
    with pytest.raises(DesignError) as e:
        Routes(width="0.2mm", shove_limits={"max_depth": 9})
    assert e.value.code == "ROUTE_SHOVE_LIMIT"
    with pytest.raises(DesignError) as e:
        Routes(width="0.2mm", shove_limits={"max_routes": -1})
    assert e.value.code == "ROUTE_SHOVE_LIMIT"
