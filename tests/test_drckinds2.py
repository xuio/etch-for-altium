"""DRCKINDS2: offline copper check vs a native pcb.drc run with enable_kinds (DRCKINDSLIVE1 V2/D2 replies).

(a) the reply's main_pass.checked_kinds count as run (kinds 17/51 were batch-off before: 0 offline rows);
(b) a via touching an SMD pad (gap 0) is a row (V2 S1.1#1/#2), marked `touching`;
(c) one ViasUnderSMD row per pad like native (V2 U1.49: 1 native row, 25 vias);
(d) DiffPairsRouting rules are native only with the reason "diff-pair routing not checked offline".
"""
from __future__ import annotations

import json

from etch_for_altium import copper_check, drc_rules

from test_copper_check import TOP, clean_nets, tr, via
from test_drc_rules import BASE, rec, run

# V2 (calib16, DRCKINDSLIVE1): the board batch set (32 kinds, without 17/51) and what the enable_kinds pass checked
V2_BATCH = [0, 1, 2, 3, 4, 5, 7, 15, 16, 18, 19, 21, 22, 23, 26, 42, 45, 46, 47, 50, 52, 53, 54, 55, 56, 60, 62, 63,
            64, 67, 68, 69]
V2_CHECKED = sorted(V2_BATCH + [17, 51])


def reply(tmp_path, main_pass=None):
    p = tmp_path / "drc.json"
    body = {"options_census": {"batch_rule_kinds": V2_BATCH}}
    if main_pass is not None:
        body["main_pass"] = main_pass
    p.write_text(json.dumps({"result": body}))
    return str(p)


def rpad(ref, net, x, y, sx, sy):
    return [ref, net, x, y, TOP, sx, sy, 0, "rect"]


PADS = [rpad("A1", "A", 0, 0, 0.6, 0.6), rpad("A2", "A", 5, 0, 0.6, 0.6), rpad("B1", "B", 0, 2, 0.6, 0.6),
        rpad("B2", "B", 5, 2, 0.6, 0.6)]


def test_enable_kinds_reply_checks_vias_under_smd(tmp_path):
    nets = clean_nets()
    nets["A"] += [via(0, 0), tr((0, 0), (0, -1), layer="Bottom Layer")]
    # before DRCKINDS2: board batch only -> kind 17 batch-off, 0 rows although native reported them
    off = run(tmp_path, nets, PADS, BASE, drc_options=reply(tmp_path))
    assert "ViasUnderSMD" not in off["counts"] and off["coverage"]["batch_off_rules"] == ["ViasUnderSMD"]
    main = {"checked_kinds": V2_CHECKED, "enabled_kinds": [17, 51], "board_batch_rule_kinds": V2_BATCH,
            "batch_rule_kinds_after": V2_BATCH}
    on = run(tmp_path, nets, PADS, BASE, drc_options=reply(tmp_path, main))
    assert on["counts"]["ViasUnderSMD"] == 1 and "ViasUnderSMD" in on["coverage"]["checked_classes"]
    assert on["coverage"]["batch_off_rules"] == []
    # a reply without checked_kinds: the batch kinds plus enabled_kinds
    old = {"result": {"options_census": {"batch_rule_kinds": V2_BATCH}, "main_pass": {"enabled_kinds": [17]}}}
    rs = drc_rules.load(str(tmp_path / "r.rul"), old)
    assert rs.batch_kinds == set(V2_BATCH) | {17}


def test_diff_pairs_rule_is_native_only_with_reason(tmp_path):
    # D2: DiffPairsUSB_D (kind 51) is checked natively by the enable_kinds pass (104 rows); offline: native only
    records = BASE + [rec("DiffPairsRouting", "DiffPairsUSB_D", "InDifferentialPair('USB_D')", "All",
                          MAXUNCOUPLEDLENGTH="500mil")]
    main = {"checked_kinds": V2_CHECKED, "enabled_kinds": [17, 51]}
    v = run(tmp_path, clean_nets(), PADS, records, drc_options=reply(tmp_path, main))
    cov = v["coverage"]
    assert {"rule": "DiffPairsUSB_D", "kind": "DiffPairsRouting",
            "reason": "diff-pair routing not checked offline"} in cov["native_only"]
    assert "DiffPairsUSB_D" not in cov["batch_off_rules"] and "DiffPairsRouting" not in v["counts"]


def test_via_touching_smd_pad_is_a_row(tmp_path):
    # V2 S1.1#1: pad 1.1 x 0.8 mm at (18.45, 2.15), GND via 0.6 mm at (18.45, 2.85): via edge = pad edge (gap 0)
    pads = PADS + [rpad("S1.1", "GND", 18.45, 2.15, 1.1, 0.8)]
    nets = clean_nets()
    nets["GND"] = [via(18.45, 2.85), tr((18.45, 2.85), (18.45, 5), layer="Bottom Layer")]
    v = run(tmp_path, nets, pads, BASE)
    rows = [r for r in v["top"] if r["class"] == "ViasUnderSMD"]
    assert len(rows) == 1 and rows[0]["objects"][1] == "S1.1" and rows[0]["measured_mm"] == 0
    assert rows[0]["touching"] is True and "touching now" in rows[0]["hint"]
    # DRCKINDS2B: an exact touch cannot be decided offline: kept, grid_limited, blocking like any other row
    assert rows[0]["grid_limited"] is True and rows[0].get("blocking", True) is True
    assert v["counts"]["ViasUnderSMD"] == 1
    # a via inside the pad (gap < 0) is no tie: no touching/grid_limited
    nets["GND"] = [via(18.45, 2.75), tr((18.45, 2.75), (18.45, 5), layer="Bottom Layer")]
    row = [r for r in run(tmp_path, nets, pads, BASE)["top"] if r["class"] == "ViasUnderSMD"][0]
    assert "touching" not in row and "grid_limited" not in row
    # 0.1 mm clear of the pad: no row
    nets["GND"] = [via(18.45, 2.95), tr((18.45, 2.95), (18.45, 5), layer="Bottom Layer")]
    assert "ViasUnderSMD" not in run(tmp_path, nets, pads, BASE)["counts"]


def test_vias_under_one_pad_give_one_row(tmp_path):
    # V2 U1.49 (EP via array): native 1 row for the pad, offline was 1 row per via
    pads = PADS + [rpad("U1.49", "GND", 20, 10, 3.0, 3.0), rpad("C9.2", "GND", 30, 10, 0.6, 0.6)]
    nets = clean_nets()
    grid = [(19, 9), (20, 9), (21, 9), (19, 10), (20, 10)]
    nets["GND"] = [via(x, y, d=0.5, h=0.25) for x, y in grid] + [via(30, 10.1, d=0.5, h=0.25),
                                                                   tr((19, 9), (30, 10.1), layer="Bottom Layer")]
    v = run(tmp_path, nets, pads, BASE, via_in_pad_ok=["U1.49"])
    assert v["counts"]["ViasUnderSMD"] == 2 and v["non_blocking"]["ViasUnderSMD"] == 1
    one = next(r for r in v["top"] if r["class"] == "ViasUnderSMD")
    assert one["objects"][1] == "C9.2" and "vias" not in one and one["blocking"] is True
    # the merge itself (the reply lists non-blocking rows by count only)
    rows = [copper_check._row("ViasUnderSMD", ["GND"], [f"GND:via#{k}", "U1.49"], (0, 0), -300_000 + k, 0,
                              blocking=False) for k in range(5)] + [one]
    merged = copper_check._vias_per_pad(rows)
    ep = next(r for r in merged if r["objects"][1] == "U1.49")
    assert len(merged) == 2 and len(ep["vias"]) == 5 and ep["objects"][0] == "GND:via#0"
    assert copper_check._hint(ep).startswith("move 5 vias (GND:via#0 worst)")
