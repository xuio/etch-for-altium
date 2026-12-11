"""ROUTE-DSL1B3: the resolver lock file (owner H199). Solve once, store the paths, re-solve only legs whose area
changed; ``frozen`` refuses instead of re-solving, ``relock`` re-solves all."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import copper_preview
from etch_for_altium.design import DesignError
from etch_for_altium.design.route import BOTTOM, TOP, Placement, Routes, compile_routes, pad
from etch_for_altium.design.route_lock import LOCK_SCHEMA, LOCK_VERSION, load_lock, lock_change_copper, write_lock

NM = 1_000_000
LEFT = [("A.1", "N1", 2, 5, 1, 1), ("B.1", "N1", 18, 5, 1, 1), ("C.1", "N2", 10, 5, 2, 2)]
RIGHT = [("D.1", "N4", 42, 5, 1, 1), ("F.1", "N4", 58, 5, 1, 1)]


def _ctx(pads):
    nets = sorted({p[1] for p in pads})
    return {
        "units": "mm", "board_outline_mm": [0, 0, 60, 10],
        "layers": {"columns": ["name", "kind"], "rows": [[TOP, "signal"], [BOTTOM, "signal"]]},
        "pads": {"columns": ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape"],
                 "rows": [[n, net, x, y, TOP, sx, sy, 0, "rect"] for n, net, x, y, sx, sy in pads]},
        "obstacles": {"columns": ["kind", "net", "layer", "l", "b", "r", "t", "ref"], "rows": []},
        "rules": {"clearance": {"columns": ["net", "gap", "rule"], "rows": [[n, 0.2, "Clearance"] for n in nets]}},
    }


def _board(e_y=5):
    return _ctx(LEFT + RIGHT + [("E.1", "N5", 50, e_y, 2, 2)])


def _routes():
    r = Routes(width="0.2mm")
    r.path("N1", pad("A.1")).auto(pad("B.1"))
    r.path("N4", pad("D.1")).auto(pad("F.1"))
    return r


def _run(ctx, lock=None, **kw):
    return compile_routes(_routes(), Placement.from_context(ctx), context=ctx, lock=lock, **kw)


def _dump(ir):
    return json.dumps(ir["resources"], sort_keys=True)


def _ids(rep, key):
    return sorted(k.split("#")[0] for k in rep[key])


def test_first_run_writes_lock_and_reuse_is_byte_identical(tmp_path):
    lock = tmp_path / "b.routes.lock.json"
    fresh = _run(_board())
    first = _run(_board(), lock)
    assert first["lock"]["counts"] == {"resolved": 2, "reused": 0, "stale": 0, "dropped": 0}
    data = lock.read_bytes()
    second = _run(_board(), lock)
    assert second["lock"]["counts"] == {"resolved": 0, "reused": 2, "stale": 0, "dropped": 0}
    assert _dump(fresh) == _dump(first) == _dump(second)
    assert lock.read_bytes() == data


def test_moving_one_obstacle_resolves_only_legs_in_its_area(tmp_path):
    lock = tmp_path / "b.routes.lock.json"
    _run(_board(), lock)
    moved = _run(_board(e_y=6), lock)["lock"]
    assert _ids(moved, "resolved") == ["N4"] and _ids(moved, "stale") == ["N4"] and _ids(moved, "reused") == ["N1"]
    assert _dump(_run(_board(e_y=6))) == _dump(_run(_board(e_y=6), lock))
    ch = moved["changes"]
    assert [c["net"] for c in ch] == ["N4"] and ch[0]["old"] != ch[0]["new"]


def test_unrelated_change_reuses_all(tmp_path):
    lock = tmp_path / "b.routes.lock.json"
    _run(_board(), lock)
    far = _ctx(LEFT + RIGHT + [("E.1", "N5", 50, 5, 2, 2), ("G.1", "N6", 30, 5, 1, 1)])
    rep = _run(far, lock)["lock"]
    assert rep["counts"]["reused"] == 2 and rep["resolved"] == []


def test_frozen_refuses_naming_stale_legs_and_writes_nothing(tmp_path):
    lock = tmp_path / "b.routes.lock.json"
    _run(_board(), lock)
    data = lock.read_bytes()
    with pytest.raises(DesignError) as e:
        _run(_board(e_y=6), lock, frozen=True)
    assert e.value.code == "ROUTE_LOCK_STALE"
    assert "N4" in str(e.value) and "N1" not in str(e.value)
    assert lock.read_bytes() == data
    assert _run(_board(), lock, frozen=True)["lock"]["counts"]["reused"] == 2


def test_frozen_without_lock_file_is_stale(tmp_path):
    with pytest.raises(DesignError) as e:
        _run(_board(), tmp_path / "none.routes.lock.json", frozen=True)
    assert e.value.code == "ROUTE_LOCK_STALE"


def test_relock_resolves_all(tmp_path):
    lock = tmp_path / "b.routes.lock.json"
    _run(_board(), lock)
    rep = _run(_board(), lock, relock=True)["lock"]
    assert rep["counts"]["resolved"] == 2 and rep["reused"] == []
    with pytest.raises(DesignError) as e:
        _run(_board(), lock, relock=True, frozen=True)
    assert e.value.code == "ROUTE_LOCK_MODE"


def test_lock_schema_round_trip_and_units(tmp_path):
    lock = tmp_path / "b.routes.lock.json"
    _run(_board(), lock)
    doc = json.loads(lock.read_text())
    assert doc["schema"] == LOCK_SCHEMA and doc["version"] == LOCK_VERSION
    leg = next(iter(doc["legs"].values()))
    assert leg["width"] == "0.2mm" and all(v.endswith("mm") for p in leg["points"] for v in p)
    assert leg["fingerprint"].startswith("sha256:")
    again = tmp_path / "again.routes.lock.json"
    write_lock(again, load_lock(lock))
    assert again.read_bytes() == lock.read_bytes()
    assert lock.read_bytes() == json.dumps(doc, sort_keys=True, indent=1).encode() + b"\n"
    doc["version"] = LOCK_VERSION + 1
    lock.write_text(json.dumps(doc))
    with pytest.raises(DesignError) as e:
        load_lock(lock)
    assert e.value.code == "ROUTE_LOCK_INVALID"


def test_changes_feed_the_preview_diff(tmp_path):
    lock = tmp_path / "b.routes.lock.json"
    _run(_board(), lock)
    rep = _run(_board(e_y=6), lock)["lock"]
    before, after = lock_change_copper(rep)
    assert [r["net"] for r in before["resources"]] == ["N4"] == [r["net"] for r in after["resources"]]
    out = copper_preview.diff(before, after, [_board(e_y=6)], out_dir=str(tmp_path / "d"), rasterize=False)
    assert out["counts"]["unchanged"] < sum(out["counts"].values())
