"""SITE-1A9: fanout context coverage (G1), several parts in one plan (G2), stored pull replies as copper input (G3)."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import copper_check, copper_fanout, copper_ir

from test_copper_fanout import ctx, recheck, soic8

NM = 1_000_000


def _area(c, area):
    return dict(c, obstacle_area_mm=area)


def test_component_scoped_context_refused_naming_the_area():
    # the scoped context's area hugs the pads: the dog-bone vias outside it would be planned through unseen pads
    c = _area(soic8(), [-3.6, -2.3, 3.6, 2.3])
    with pytest.raises(copper_fanout.FanoutError) as exc:
        copper_fanout.plan([c], "U1")
    assert exc.value.code == "FANOUT_CONTEXT_UNCOVERED"
    assert "mm outside the context's obstacle area [-3.6, -2.3, 3.6, 2.3] mm" in str(exc.value)
    assert "U1.1" in str(exc.value)


def test_covered_context_plans_around_the_neighbour_pad():
    bare = copper_fanout.plan([soic8()], "U1")
    via = next(s["via_mm"] for s in bare["sites"] if s["pin"] == "U1.1")
    neighbour = ["C9.2", "P3V3", via[0], via[1], "Top Layer", 0.6, 0.6, 0, "rect"]
    c = _area(soic8([neighbour]), [-10, -10, 10, 10])
    reply = copper_fanout.plan([c], "U1")
    assert all(not (s["pin"] == "U1.1" and s["via_mm"] == via) for s in reply["sites"])
    assert recheck(reply, c) == []


def _two_parts():
    # U1 (SOIC-8, N1..N8) and J1 (2 pins) 6 mm east; J1.1 shares net N5 with U1.5
    return soic8([["J1.1", "N5", 9.0, 0.635, "Top Layer", 1.55, 0.6, 0, "rect"],
                  ["J1.2", "J2", 9.0, -0.635, "Top Layer", 1.55, 0.6, 0, "rect"]])


def test_two_parts_one_plan_shared_net_once_no_duplicate():
    c = _two_parts()
    reply = copper_fanout.plan([c], ["U1", "J1"])
    assert reply["parts"] == ["U1", "J1"] and reply["shared_nets"] == ["N5"]
    nets = [r["net"] for r in reply["resources"]]
    assert len(nets) == len(set(nets)) and "N5" in nets and "J2" in nets
    n5 = next(r for r in reply["resources"] if r["net"] == "N5")
    keys = [json.dumps(m, sort_keys=True) for m in n5["members"]]
    assert len(keys) == len(set(keys)) and sum(m["kind"] == "via" for m in n5["members"]) == 2
    assert {s["part"] for s in reply["sites"]} == {"U1", "J1"}
    assert recheck(reply, c) == []
    one = copper_fanout.plan([c], ["U1", "U1"])  # a part given twice is planned once
    assert "parts" not in one and one == copper_fanout.plan([c], "U1")


def test_sites_of_one_part_are_obstacles_for_the_next():
    c = _two_parts()
    first = copper_fanout.plan([c], "U1")
    via = next(s["via_mm"] for s in first["sites"] if s["pin"] == "U1.5")
    # J1.2 sits where its own dog-bone would land on U1.5's via unless U1's sites are obstacles
    c = soic8([["J1.2", "J2", via[0] + 1.6, via[1], "Top Layer", 1.55, 0.6, 0, "rect"]])
    reply = copper_fanout.plan([c], ["U1", "J1"])
    assert recheck(reply, c) == []


def _raw_pull():
    seg = {"kind": "track", "layer": "Top Layer", "width_nm": 200_000, "start_nm": [0, 0], "end_nm": [5 * NM, 0]}
    return {"status": "pulled", "copper_scope": "pcb.copper", "copper_missing": ["N2"],
            "copper_routes": [{"net": "N1", "segments": [seg]}]}


def test_plan_copper_accepts_stored_pull_forms(tmp_path):
    raw = _raw_pull()
    norm = copper_ir.pull_reply(raw, None, members=True)
    desired = tmp_path / "desired.json"; desired.write_text(json.dumps({"resources": norm["copper"]["resources"]}))
    (tmp_path / "norm.json").write_text(json.dumps(norm))
    want = copper_ir.plan_files(str(desired), str(tmp_path / "norm.json"))
    job = {"id": "j1", "action": "design.pcb.pull", "status": "succeeded",
           "params": {"select": ['pcb.copper.net["N1"]', 'pcb.copper.net["N2"]']}, "result": raw}
    (tmp_path / "raw.json").write_text(json.dumps(raw))
    spill = {"id": "j1", "action": "design.pcb.pull", "status": "succeeded", "result_inline": False,
             "result_file": {"path": "C:\\x\\design.pcb.pull.json", "local_path": str(tmp_path / "raw.json")}}
    for name, value in (("job", job), ("rawonly", raw), ("spill", spill)):
        (tmp_path / f"{name}.json").write_text(json.dumps(value))
        got = copper_ir.plan_files(str(desired), str(tmp_path / f"{name}.json"))
        assert got == want, name
    gone = dict(spill, result_file={"local_path": str(tmp_path / "nope.json")})
    (tmp_path / "gone.json").write_text(json.dumps(gone))
    with pytest.raises(copper_ir.CopperInputError) as exc:
        copper_ir.plan_files(str(desired), str(tmp_path / "gone.json"))
    assert exc.value.code == "COPPER_INPUT_NOT_FOUND"


def test_fanout_copper_input_accepts_stored_pull(tmp_path):
    c = soic8()
    (tmp_path / "ctx.json").write_text(json.dumps(c))
    (tmp_path / "raw.json").write_text(json.dumps(_raw_pull()))
    a = copper_fanout.plan_files([str(tmp_path / "ctx.json")], ["U1"], copper=[str(tmp_path / "raw.json")])
    norm = copper_ir.pull_reply(_raw_pull(), None, members=True)
    (tmp_path / "norm.json").write_text(json.dumps(norm))
    b = copper_fanout.plan_files([str(tmp_path / "ctx.json")], "U1", copper=[str(tmp_path / "norm.json")])
    assert a == b


def test_cli_repeated_part(tmp_path, capsys):
    from etch_for_altium import etch_cli
    (tmp_path / "ctx.json").write_text(json.dumps(_two_parts()))
    rc = etch_cli.main(["copper", "fanout", str(tmp_path / "ctx.json"), "--part", "U1", "--part", "J1"])
    out = json.loads(capsys.readouterr().out)
    assert rc == 0 and out["parts"] == ["U1", "J1"] and out["shared_nets"] == ["N5"]
