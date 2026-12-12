"""HOLESIZE1B: `etch copper check` judges HoleSize rules offline (HOLESIZEEV1 spec + HOLESIZEFIX1 native semantics).

Fixtures are cut from the native-checked boards: F1-F5 calib18 M (HoleSize All 1-100 mil), F6-F11 the holesizefix1 M
copy (rules2.RUL, native DRC 65d2ec52): equality passes (F6), a slot is judged by its length vs max (F7), percent mode =
hole / pad size on round pads (F8), via holes from the pull (F9), below min (F10), highest-priority rule only (F11)."""
from __future__ import annotations

import json

from etch_for_altium import copper_check

from test_copper_check import CALIB_C1_RUL, tr, via, write

COLS = ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape", "hole_mm", "hole_width_mm",
        "hole_rotation_deg", "plated", "hole_shape", "size_x_iu", "size_y_iu", "hole_iu", "hole_width_iu"]
ML = "Multi-Layer"
IU = 2.54


def hp(ref, x, y, size, hole_iu, *, shape="round", size_y=None, slot_iu=None, hole_shape=None, rot=0):
    """A drilled pad row of a routing.context 1.1.0 reply (exact iu columns), sizes in mm."""
    sy = size if size_y is None else size_y
    return [ref, None, x, y, ML, size, sy, rot, shape, round(hole_iu * IU / 1e6, 4),
            None if slot_iu is None else round(slot_iu * IU / 1e6, 4), 90 if slot_iu else 0, True,
            hole_shape or ("slot" if slot_iu else "round"), round(size * 1e6 / IU), round(sy * 1e6 / IU), hole_iu, slot_iu]


#: rows cut from holesizefix1/o/ctx1.json (ce9c26cd)
F_PADS = [hp("X1.NP#1", 28.11, 39.21, 2.54, 1000000), hp("X1.NP#2", 33.89, 39.21, 0.6, 7874),
          hp("X1.5#1", 26.675, 38.71, 0.9, 236220, size_y=3.4, slot_iu=1181102),
          hp("X1.5#2", 26.675, 42.89, 0.9, 236220, size_y=1.7, slot_iu=551181),
          hp("X2.1", 3.5, 27.08, 1.7, 393701, shape="rect"), hp("X2.2", 3.5, 24.54, 1.7, 393701),
          hp("X3.1", 55.345, 17.55, 1.6, 393701, shape="rect", rot=90), hp("X3.2", 52.805, 18.82, 1.6, 393701, rot=90),
          hp("X3.NP#1", 61.695, 16.285, 3.3, 1299213, rot=90), hp("X3.NP#2", 61.695, 27.715, 3.3, 1299213, rot=90),
          hp("X3.SH1", 58.645, 14.255, 2.5, 708661, rot=90), hp("X3.SH2", 58.645, 29.745, 2.5, 826772, rot=90),
          hp("X4.1", 4.73, 4, 1.7, 393701, shape="rect", rot=90), hp("X4.2", 7.27, 4, 1.7, 393701, rot=90)]

#: the 7 HoleSize records of holesizefix1/o/rules2.RUL (name, priority, scope, absolute, max, min)
RULES2 = [("HS_VIA", 1, "IsVia", "TRUE", "10mil"), ("HS_PCT", 2, "InComponent('X3')", "FALSE", "100mil"),
          ("HS_X2_HI", 3, "InComponent('X2')", "TRUE", "30mil"), ("HS_X2_LO", 4, "InComponent('X2')", "TRUE", "50mil"),
          ("HS_X4_HI", 5, "InComponent('X4')", "TRUE", "50mil"), ("HS_X4_LO", 6, "InComponent('X4')", "TRUE", "30mil"),
          ("HoleSize", 7, "All", "TRUE", "100mil")]


def _rul(tmp_path, records, name="hs"):
    rul = tmp_path / f"{name}.RUL"
    rul.write_bytes(open(CALIB_C1_RUL, "rb").read() + b"".join(
        (f"|RULEKIND=HoleSize|SCOPE1EXPRESSION={scope}|SCOPE2EXPRESSION=All|NAME={n}|ENABLED=TRUE|PRIORITY={p}"
         f"|ABSOLUTEVALUES={ab}|MAXLIMIT={mx}|MINLIMIT=1mil|MAXPERCENT=80.000|MINPERCENT=20.000\r\n").encode("latin-1")
        for n, p, scope, ab, mx in records))
    return str(rul)


def _check(tmp_path, pads, records, nets=None, rules=True):
    cp, xp = write(tmp_path, dict({"Z": [tr((90, 90), (91, 90))]}, **(nets or {})), [])
    ctx = json.loads(open(xp).read())
    ctx.update(version="1.1.0", iu_nm=IU, pads={"columns": COLS, "rows": pads})
    open(xp, "w").write(json.dumps(ctx))
    v = copper_check.check_files([cp], [xp], top=200, rules=_rul(tmp_path, records) if rules else None)
    got = {(r["objects"][0], r.get("rule"), r.get("detail")) for r in v["top"] if r["class"] == "HoleSize"}
    return got, v


def test_holesize_fboard_f6_f11(tmp_path):
    got, v = _check(tmp_path, F_PADS, RULES2, nets={"V": [via(40, 40, d=0.6, h=0.3)]})
    assert got == {("X1.5#1", "HoleSize", "118.11mil > 100mil"),  # F7 slot length vs max; F6 equality passes
                   ("X1.NP#2", "HoleSize", "0.787mil < 1mil"),  # F10
                   ("X3.NP#1", "HS_PCT", "100% > 80%"), ("X3.NP#2", "HS_PCT", "100% > 80%"),  # F8 percent
                   ("X3.SH2", "HS_PCT", "84% > 80%"),
                   ("X2.1", "HS_X2_HI", "39.37mil > 30mil"), ("X2.2", "HS_X2_HI", "39.37mil > 30mil"),  # F11
                   ("V:via@40.000,40.000", "HS_VIA", "11.811mil > 10mil")}  # F9 via hole from the pull
    assert v["counts"]["HoleSize"] == 8 and v.get("undecided", []) == [] and v["ok"] is False
    cov = v["coverage"]["hole_size"]
    assert cov["unprovable"] == {"percent_non_round_pad": 1} and cov["vias_without_hole"] == 0  # X3.1 rect
    assert cov["checked"] == {"pads": 13, "vias": 1} and "hole size" in v["coverage"]["summary"]
    assert any("HoleSize" in n and "X3.1" in n for n in v["notes"])


def test_holesize_calib18_m_f1_f5(tmp_path):
    pads = [p for p in F_PADS if p[0].startswith(("X3.", "X2.", "X1.NP#1"))]
    got, v = _check(tmp_path, pads, [("HoleSize", 1, "All", "TRUE", "100mil")])
    assert got == {("X3.NP#1", "HoleSize", "129.921mil > 100mil"), ("X3.NP#2", "HoleSize", "129.921mil > 100mil")}
    assert v["coverage"]["hole_size"]["unprovable"] == {}


def test_holesize_never_provable_objects_go_to_coverage_not_undecided(tmp_path):
    pads = [hp("S1", 0, 0, 1.0, 393701, hole_shape="square"),  # square hole: native side unknown
            hp("S2", 5, 0, 1.0, 1000, size_y=2.0, slot_iu=500000)]  # slot narrower than min, length above it
    got, v = _check(tmp_path, pads, [("HoleSize", 1, "All", "TRUE", "100mil")])
    assert got == set() and v.get("undecided", []) == [] and v["ok"] is True
    assert v["coverage"]["hole_size"]["unprovable"] == {"square_hole": 1, "slot_below_min": 1}


def test_holesize_needs_a_rules_file(tmp_path):
    got, v = _check(tmp_path, F_PADS, RULES2, rules=False)
    assert got == set() and "hole_size" not in v["coverage"]
