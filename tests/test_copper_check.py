"""`etch copper check`: offline copper checker, one known violation per class + a clean case."""
from __future__ import annotations

import json
import math

import pytest

from etch_for_altium import copper_check, copper_ir
from etch_for_altium.etch_lengths import LengthError

MM = 1_000_000
TOP, BOT = "Top Layer", "Bottom Layer"


def _p(x, y):
    return [round(x * MM), round(y * MM)]


def tr(a, b, w=0.2, layer=TOP):
    return {"kind": "track", "layer": layer, "width_nm": round(w * MM), "start_nm": _p(*a), "end_nm": _p(*b)}


def via(x, y, d=0.6, h=0.3, **extra):
    return dict({"kind": "via", "at_nm": _p(x, y), "diameter_nm": round(d * MM), "hole_diameter_nm": round(h * MM),
                 "start_layer": TOP, "stop_layer": BOT}, **extra)


def pad(ref, net, x, y, size=0.6, layer=TOP):
    return [ref, net, x, y, layer, size, size, 0, "rect"]


def write(tmp_path, nets, pads, *, mask=None, name="c", grid=10):
    copper = {"resources": [{"schema": "org.etch.pcb-copper-net", "version": 1, "address": copper_ir.address(n),
                             "net": n, "grid_nm": grid, "members": m} for n, m in nets.items()]}
    ctx = {"units": "mm", "layers": {"columns": ["name", "kind"], "rows": [[TOP, "signal"], [BOT, "signal"]]},
           "pads": {"columns": ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape"], "rows": pads},
           "rules": [{"rule": "Clearance", "gap": 0.15}], "mask": mask or {"via_expansion": 0.05, "sliver": 0.254}}
    cp, xp = tmp_path / f"{name}-copper.json", tmp_path / f"{name}-ctx.json"
    cp.write_text(json.dumps(copper)); xp.write_text(json.dumps(ctx))
    return str(cp), str(xp)


CLEAN_PADS = [pad("A1", "A", 0, 0), pad("A2", "A", 5, 0), pad("B1", "B", 0, 2), pad("B2", "B", 5, 2)]


def clean_nets():
    return {"A": [tr((0, 0), (5, 0))], "B": [tr((0, 2), (5, 2))]}


def run(tmp_path, nets, pads, mask=None, **kw):
    cp, xp = write(tmp_path, nets, pads, mask=mask)
    return copper_check.check_files([cp], [xp], **kw)


def test_clean_board_has_no_rows(tmp_path):
    v = run(tmp_path, clean_nets(), CLEAN_PADS)
    assert v["ok"] is True and v["blocking"] == 0 and v["counts"] == {} and v["top"] == []
    assert v["schema"] == "org.etch.pcb-copper-check" and v["units"] == "mm" and v["truncated"] is False
    assert v["rules_mm"]["clearance_default"] == 0.15


def test_clearance_track_to_track(tmp_path):
    nets = clean_nets()
    nets["B"] = [tr((2, 2), (2, 0.3)), tr((2, 0.3), (3, 0.3)), tr((3, 0.3), (3, 2))]
    v = run(tmp_path, nets, [pad("A1", "A", 0, 0), pad("A2", "A", 5, 0), pad("B1", "B", 2, 2), pad("B2", "B", 3, 2)])
    assert v["ok"] is False and v["counts"]["Clearance"] >= 1
    row = v["top"][0]
    assert row["class"] == "Clearance" and row["nets"] == ["A", "B"]
    assert row["measured_mm"] == pytest.approx(0.1) and row["required_mm"] == 0.15 and row["at_mm"] is not None


def test_arc_samples_merge_into_one_clearance_row(tmp_path):
    """An arc is checked as many chords with one label: one row per (rule, object pair), worst gap kept."""
    arc = {"kind": "arc", "layer": TOP, "width_nm": round(0.2 * MM), "center_nm": _p(0, 0), "radius_nm": MM,
           "start_angle_udeg": 0, "end_angle_udeg": 90_000_000}
    nets = {"A": [arc]}
    pads = [pad("A1", "A", 1, 0, 0.2), pad("A2", "A", 0, 1, 0.2), pad("B1", "B", 1.025, 1.025, 0.3)]
    cp, xp = write(tmp_path, nets, pads)
    v = copper_check.check_files([cp], [xp], top=50)
    rows = [r for r in v["top"] if r["class"] == "Clearance"]
    assert v["counts"]["Clearance"] == 1 and len(rows) == 1
    row = rows[0]
    assert "A:arc#0" in row["objects"] and row["nets"] == ["A", "B"]
    assert row["samples"] > 1
    # the worst sample: outer arc edge r=1.1 mm to the pad corner (0.875, 0.875) mm
    assert row["measured_mm"] == pytest.approx(math.hypot(0.875, 0.875) - 1.1, abs=2e-4)
    assert row["at_mm"] is not None


def test_via_under_smd_and_via_in_pad_ok(tmp_path):
    nets = clean_nets()
    nets["A"] += [via(0, 0), tr((0, 0), (0, -1), layer=BOT)]
    v = run(tmp_path, nets, CLEAN_PADS)
    assert v["counts"] == {"ViasUnderSMD": 1} and v["blocking"] == 1
    assert v["top"][0]["objects"][1] == "A1" and v["top"][0]["measured_mm"] < 0
    ok = run(tmp_path, nets, CLEAN_PADS, via_in_pad_ok=["A1"])
    assert ok["ok"] is True and ok["non_blocking"] == {"ViasUnderSMD": 1}


def test_hole_to_hole(tmp_path):
    nets = clean_nets()
    nets["A"] += [via(2.5, -1), via(3.0, -1)]
    v = run(tmp_path, nets, CLEAN_PADS)
    rows = [r for r in v["top"] if r["class"] == "HoleToHoleClearance"]
    assert v["counts"]["HoleToHoleClearance"] == 1 and rows[0]["measured_mm"] == pytest.approx(0.2)
    assert rows[0]["required_mm"] == 0.254


def test_mask_sliver_blocks_and_tenting_clears_it(tmp_path):
    nets = clean_nets()
    nets["B"] += [via(5, 0.9), tr((5, 0.9), (5, 2))]
    v = run(tmp_path, nets, CLEAN_PADS, top=20)
    rows = [r for r in v["top"] if r["class"] == "MinimumSolderMaskSliver"]
    assert len(rows) == 1 and rows[0]["blocking"] is True and rows[0]["layer"] == TOP
    assert rows[0]["measured_mm"] == pytest.approx(0.2) and rows[0]["nets"] == ["A", "B"]
    nets["B"][1] = via(5, 0.9, tent_top=True, tent_bottom=True)
    t = run(tmp_path, nets, CLEAN_PADS, top=20)
    assert "MinimumSolderMaskSliver" not in t["counts"]
    assert "MinimumSolderMaskSliver" not in run(tmp_path, clean_nets() | {"B": nets["B"]}, CLEAN_PADS,
                                                tented=True)["counts"]


def test_mask_sliver_assumed_expansion_keeps_the_copper_web(tmp_path):
    """SITE-1A14 (par7 Bench1, native MinimumSolderMaskSliver 0.173 mm): with no mask facts in the context the
    default expansion (2 x 0.1016) merges the openings of a via 0.1728 mm off an oval pad, but the board's real
    expansion may be 0: the sliver is judged at the assumed and at zero expansion. Known expansions stay exact."""
    pads = CLEAN_PADS + [["U3.3", "USB_D_N", 9.55, 13.2, TOP, 0.6, 1.3, 0, "round"]]
    nets = clean_nets() | {"USB_D_P": [via(8.7772, 13.25), tr((8.7772, 13.25), (8.7772, 15))]}
    sl = lambda v: [r for r in v["top"] if r["class"] == "MinimumSolderMaskSliver"]
    (row,) = sl(run(tmp_path, nets, pads, mask={"tented": False}, top=50))
    assert row["blocking"] is True and "U3.3" in row["objects"] and row["layer"] == TOP
    assert row["measured_mm"] == pytest.approx(0.173, abs=0.01) and row["required_mm"] == 0.254
    (row,) = sl(run(tmp_path, nets, pads, mask={"via_expansion": 0, "sliver": 0.2}, top=50))
    assert row["measured_mm"] == pytest.approx(0.173, abs=0.01) and row["required_mm"] == 0.2
    assert sl(run(tmp_path, nets, pads, mask={"via_expansion": 0.1016, "sliver": 0.2}, top=50)) == []


def test_unrouted_net(tmp_path):
    nets = clean_nets()
    nets["A"] = [tr((0, 0), (3, 0))]
    v = run(tmp_path, nets, CLEAN_PADS)
    assert v["counts"] == {"UnRoutedNet": 1}
    assert v["top"][0]["nets"] == ["A"] and "A2" in v["top"][0]["objects"]


def _ended_nets():
    """Net A split at x=1 so both tracks END inside the via (DanglingVia only; NetAntennae silent)."""
    nets = clean_nets()
    nets["A"] = [tr((0, 0), (1, 0)), tr((1, 0), (5, 0)), via(1, 0, d=0.2, h=0.1)]
    return nets


def test_dangling_via(tmp_path):
    v = run(tmp_path, _ended_nets(), CLEAN_PADS)  # OFFCHK3C: always advisory (counted, not blocking, not in top)
    assert v["counts"] == {"DanglingVia": 1} and v["non_blocking"] == {"DanglingVia": 1} and v["ok"] is True
    assert v["top"] == [] and v["coverage"]["dangling_via"]["advisory"] == 1


def _antennae(tmp_path, scope="All", enabled="TRUE", name="Ant"):
    rul = tmp_path / f"ant-{name}.rul"
    rul.write_bytes(open(CALIB_C1_RUL, "rb").read() + (
        f"|RULEKIND=NetAntennae|SCOPE1EXPRESSION={scope}|SCOPE2EXPRESSION=All|NAME={name}|ENABLED={enabled}"
        "|PRIORITY=1|NETANTENNAETOLERANCE=0mil\r\n").encode("latin-1"))
    return str(rul)


def _dangle(tmp_path, rules):
    cp, xp = write(tmp_path, _ended_nets(), CLEAN_PADS)
    v = copper_check.check_files([cp], [xp], top=50, rules=rules)
    return [r for r in v["top"] if r["class"] == "DanglingVia"], v


@pytest.mark.parametrize("scope", ["All", "InNet('A')"])
def test_dangling_via_advisory_under_an_enabled_net_antennae_rule(tmp_path, scope):
    """OFFCHK3C ruling + VIAROWS2 (Flag 4): the track ENDS inside the via, so an enabled NetAntennae rule covering
    it stays silent (ANTVIA1) and DanglingVia stays advisory: ok True, only DanglingVia rows, no rule named;
    NetAntennae is now checked offline, not native only."""
    top, v = _dangle(tmp_path, _antennae(tmp_path, scope))
    assert top == [] and v["ok"] is True and v["blocking"] == 0
    assert v["counts"] == {"DanglingVia": 1} and v["non_blocking"] == {"DanglingVia": 1}
    cov = v["coverage"]
    assert cov["dangling_via"] == dict(cov["dangling_via"], blocking=0, advisory=1, etch_only=True, native_rule=None)
    assert "DanglingVia" not in cov["checked_classes"] and "etch-only" in cov["dangling_via"]["summary"]
    assert "NetAntennae" in cov["checked_classes"] and not any("Ant" in str(n) for n in cov["native_only"])
    assert cov["net_antennae"]["vias_flagged"] == 0 and cov["net_antennae"]["pour_plane_silent"] == 0


def test_mid_track_via_is_a_net_antennae_row(tmp_path):
    """Offline rule per VIAROWS1 (ANTVIA1), CALIB12 confirms live: a via placed MID-track (no track end inside it)
    is a NetAntennae row [via] under an enabled rule, plus the advisory DanglingVia."""
    nets = clean_nets()
    nets["A"] += [via(1, 0, d=0.2, h=0.1)]
    cp, xp = write(tmp_path, nets, CLEAN_PADS)
    v = copper_check.check_files([cp], [xp], top=50, rules=_antennae(tmp_path))
    ant = [r for r in v["top"] if r["class"] == "NetAntennae"]
    assert len(ant) == 1 and ant[0]["nets"] == ["A"] and len(ant[0]["objects"]) == 1 and ant[0]["rule"] == "Ant"
    assert v["counts"] == {"DanglingVia": 1, "NetAntennae": 1} and v["coverage"]["net_antennae"]["vias_flagged"] == 1
    assert "inside via" in ant[0]["hint"]


def test_dangling_via_row_is_etch_only_and_never_blocking(tmp_path):
    cp, xp = write(tmp_path, _ended_nets(), CLEAN_PADS)
    out = tmp_path / "rows.json"
    copper_check.check_files([cp], [xp], top=50, rules=_antennae(tmp_path), out=str(out))
    rows = [r for r in json.loads(out.read_text())["rows"] if r["class"] == "DanglingVia"]
    assert [(r["blocking"], r["etch_only"], "rule" in r) for r in rows] == [(False, True, False)]


def test_dangling_via_advisory_without_rule_disabled_rule_or_scope_miss(tmp_path):
    for rules in (CALIB_C1_RUL, _antennae(tmp_path, enabled="FALSE", name="Off"),
                  _antennae(tmp_path, "InNet('B')", name="Miss")):
        top, v = _dangle(tmp_path, rules)
        assert top == [] and v["non_blocking"].get("DanglingVia") == 1, rules
        assert v["coverage"]["dangling_via"] == dict(v["coverage"]["dangling_via"], blocking=0, advisory=1)


def _width_rule(tmp_path, scope="All", enabled="TRUE", connected="TRUE", name="W", antennae=False):
    rul = tmp_path / f"w-{name}-{connected}.rul"
    rul.write_bytes(open(_antennae(tmp_path, name="Ant") if antennae else CALIB_C1_RUL, "rb").read() + (
        f"|RULEKIND=Width|SCOPE1EXPRESSION={scope}|SCOPE2EXPRESSION=All|NAME={name}|ENABLED={enabled}|PRIORITY=1"
        f"|MINLIMIT=0.2mm|MAXLIMIT=1mm|PREFEREDWIDTH=0.2mm|CHECKCONNECTEDCOPPER={connected}\r\n").encode("latin-1"))
    return str(rul)


def _side_via(tmp_path, y, rules, extra=()):
    """VIAROWS1 S/T/U/V shapes: a 0.6 mm via at (2.5, y) beside net A's 0.2 mm track on y=0 (touch at y=0.4)."""
    nets = clean_nets()
    nets["A"] = list(extra) or nets["A"]
    nets["A"] += [via(2.5, y)]
    cp, xp = write(tmp_path, nets, CLEAN_PADS, name=f"side{y}")
    v = copper_check.check_files([cp], [xp], top=50, rules=rules)
    return [r for r in v["top"] if r["class"] == "Width"], [r for r in v["top"] if r["class"] == "NetAntennae"], v


@pytest.mark.parametrize("y,neck", [(0.40, 0.0), (0.39, 0.1536), (0.37, None), (0.45, None)],
                         ids=["tangent-S", "chord0.154-V", "chord0.262-U", "gap-T"])
def test_via_side_contact_neck_is_a_width_row(tmp_path, y, neck):
    """VIANECK1 (VIAROWS1 live S/T/U/V): a track touching a via only from the side is judged by its Width rule
    (CHECKCONNECTEDCOPPER=TRUE) on the contact chord; every shape is a NetAntennae row (no track end inside)."""
    width, ant, _ = _side_via(tmp_path, y, _width_rule(tmp_path, antennae=True))
    if neck is None:
        assert width == []
    else:
        assert [(r["measured_mm"], r["required_mm"], r["neck"], r["rule"]) for r in width] == [(neck, 0.2, True, "W")]
        assert len(width[0]["objects"]) == 2 and "side contact" in width[0]["hint"]
    assert len(ant) == 1 and ant[0]["nets"] == ["A"]


def test_via_neck_needs_check_connected_copper_and_a_matching_enabled_rule(tmp_path):
    for rules in (_width_rule(tmp_path, connected="FALSE"), _width_rule(tmp_path, enabled="FALSE", name="Off"),
                  _width_rule(tmp_path, "InNet('B')", name="Miss")):
        width, ant, _ = _side_via(tmp_path, 0.39, rules)
        assert width == [] and ant == [], rules


def test_via_neck_skips_a_track_chained_to_an_arc_ending_in_the_via(tmp_path):
    """calib C1 NRST: an arc continues the side track into the via, so the joint is not a neck (native silent)
    and the arc's end inside the via keeps NetAntennae silent."""
    arc = {"kind": "arc", "layer": TOP, "width_nm": round(0.2 * MM), "center_nm": _p(2.0, 0.39),
           "radius_nm": round(0.39 * MM), "start_angle_udeg": 270_000_000, "end_angle_udeg": 360_000_000}
    width, ant, v = _side_via(tmp_path, 0.39, _width_rule(tmp_path, antennae=True),
                              extra=[tr((0, 0), (2, 0)), arc, tr((2, 0), (5, 0))])
    assert width == [] and ant == [] and v["coverage"]["net_antennae"]["vias_flagged"] == 0


def _ant_rows(tmp_path, nets, pads=CLEAN_PADS, **kw):
    cp, xp = write(tmp_path, nets, pads, mask=kw.pop("mask", None))
    v = copper_check.check_files([cp], [xp], top=50, rules=_antennae(tmp_path), **kw)
    return [r for r in v["top"] if r["class"] == "NetAntennae"], v["coverage"]["net_antennae"]


def test_via_inside_a_pad_only_is_a_net_antennae_row(tmp_path):
    """CALIB12 PA (live): a via inside pad Y1.1 with no track end in it is flagged; a pad does not end an antenna."""
    nets = clean_nets()
    nets["A"] = [tr((0, 0), (4.75, 0)), via(5.1, 0, d=0.3, h=0.15)]
    ant, cov = _ant_rows(tmp_path, nets)
    assert [r["objects"] for r in ant] == [["A:via@5.100,0.000"]] and cov["vias_flagged"] == 1 and cov["pour_plane_silent"] == 0


def test_via_joined_only_by_another_via_is_a_net_antennae_row(tmp_path):
    """CALIB12 PC (live): a 2nd via overlapping a via whose tracks end in it is flagged (the new via only)."""
    nets = clean_nets()
    nets["A"] = [tr((0, 0), (1, 0)), tr((1, 0), (5, 0)), via(1, 0), via(1, 0.4, d=0.3, h=0.15)]
    ant, cov = _ant_rows(tmp_path, nets)
    assert [r["objects"] for r in ant] == [["A:via@1.000,0.400"]] and cov["vias_flagged"] == 1


def test_via_on_an_own_net_plane_or_pour_ends_the_antenna(tmp_path):
    """CALIB12 PB (live): a GND via in the bottom pour (+ inner planes) gives no row; pour vs plane stays unresolved."""
    ant, cov = _ant_rows(tmp_path, {"GND": [via(29, 14)]}, [], mask={"sliver": 0.2}, plane_net=["GND"])
    assert ant == [] and cov["pour_plane_silent"] == 1 and cov["pour_plane_vias"] == ["GND:via@29.000,14.000"]
    assert "pour vs plane" in cov["unresolved"]
    pour = dict(tr((0, 0), (5, 0)), owner="polygon")
    ant, cov = _ant_rows(tmp_path, {"A": [tr((0, 0), (1, 0)), tr((1, 0), (5, 0)), pour, via(2.5, 0)],
                                    "B": [tr((0, 2), (5, 2))]})
    assert ant == [] and cov["pour_plane_silent"] == 1


def test_net_antennae_disabled_or_scope_miss_has_no_rows(tmp_path):
    nets = clean_nets()
    nets["A"] += [via(1, 0, d=0.2, h=0.1)]
    cp, xp = write(tmp_path, nets, CLEAN_PADS)
    for rules in (_antennae(tmp_path, enabled="FALSE", name="Off"), _antennae(tmp_path, "InNet('B')", name="Miss")):
        v = copper_check.check_files([cp], [xp], top=50, rules=rules)
        assert "NetAntennae" not in v["counts"] and v["coverage"]["net_antennae"]["vias_flagged"] == 0, rules


PAIR_PADS = [pad("P1", "P", 0, 0, 0.3), pad("P2", "P", 10, 0, 0.3), pad("N1", "N", 0, 0.45, 0.3),
             pad("N2", "N", 10, 0.45, 0.3)]


def pair_nets():
    return {"P": [tr((0, 0), (10, 0)), tr((5, 0), (5, -3))],
            "N": [tr((0, 0.45), (6, 0.45)), tr((6, 0.45), (6, 1.45)), tr((6, 1.45), (10, 1.45)),
                  tr((10, 1.45), (10, 0.45))]}


@pytest.mark.parametrize("ends", [[], ["P=P1,P2", "N=N1,N2"]])
def test_diff_pair_through_path(tmp_path, ends):
    v = run(tmp_path, pair_nets(), PAIR_PADS, pair=["P,N"], pair_gap="0.25mm", pair_max_uncoupled="5mm",
            pair_end=ends, pair_total=True)
    (p,) = v["diff_pairs"]
    assert p["through_mm"] == {"P": 10.0, "N": 12.0} and p["coupled_mm"] == {"P": 6.0, "N": 6.0}
    assert p["uncoupled_by_net_mm"] == {"P": 4.0, "N": 6.0} and p["uncoupled_mm"] == 6.0 and p["skew_mm"] == 2.0
    assert p["uncoupled_total_mm"] == 7.0  # max total 13 (stub counted) - coupled 6
    assert p["violation"] is True and v["ok"] is False and v["blocking"] == 1
    assert v["counts"] == {"DiffPairsRouting": 1, "MinimumSolderMaskSliver": 2}  # pad/pad P1-N1, P2-N2 (native too)
    assert v["non_blocking"] == {"MinimumSolderMaskSliver": 2}
    assert run(tmp_path, pair_nets(), PAIR_PADS, pair=["P,N"], pair_gap="0.25mm",
               pair_max_uncoupled="6.5mm")["ok"] is True


def test_bad_pair_end_refused(tmp_path):
    with pytest.raises(copper_check.CopperCheckError) as e:
        run(tmp_path, pair_nets(), PAIR_PADS, pair=["P,N"], pair_end=["P=P1"])
    assert e.value.code == "COPPER_CHECK_INPUT_INVALID"


@pytest.mark.parametrize("value,code", [("0.2", "BARE_LENGTH"), (7, "BARE_LENGTH"), (0.2, "FLOAT_QUANTITY")])
def test_lengths_need_units(tmp_path, value, code):
    with pytest.raises(LengthError) as e:
        run(tmp_path, clean_nets(), CLEAN_PADS, clearance=value)
    assert e.value.code == code


def test_clearance_option_with_unit(tmp_path):
    v = run(tmp_path, clean_nets(), CLEAN_PADS, clearance="2mm")
    assert v["rules_mm"]["clearance_default"] == 2.0 and v["counts"] == {"Clearance": 7}  # track-track + 4 track-pad at 1.7-1.8 mm
    # + 2 pad-pad (A1/B1, A2/B2: two components, 1.4 mm; OFFCHK3 inter-component pad pairs on by default)


def test_truncation_and_out_file(tmp_path):
    nets = {"A": [tr((0, 0), (20, 0))]}
    pads = [pad("A1", "A", 0, 0), pad("A2", "A", 20, 0)]
    for k in range(8):
        n = f"S{k}"
        nets[n] = [tr((2 * k + 1, 0.3), (2 * k + 1.5, 0.3))]
    out = tmp_path / "all.json"
    v = run(tmp_path, nets, pads, top=2, out=str(out))
    assert v["truncated"] is True and len(v["top"]) == 2 and "--out" in v["more"] and v["blocking"] == 8
    full = json.loads(out.read_text())
    assert full["truncated"] is False and len([r for r in full["rows"] if r["class"] == "Clearance"]) == 8
    assert v["out"] == str(out) and len(json.dumps(v)) < 3000


def test_missing_and_bad_inputs(tmp_path):
    with pytest.raises(copper_check.CopperCheckError) as e:
        copper_check.check_files([str(tmp_path / "nope.json")])
    assert e.value.code == "PATH_NOT_FOUND"
    bad = tmp_path / "bad.json"; bad.write_text("{")
    with pytest.raises(copper_check.CopperCheckError) as e:
        copper_check.check_files([str(bad)])
    assert e.value.code == "COPPER_CHECK_INPUT_INVALID"
    with pytest.raises(copper_check.CopperCheckError) as e:
        copper_check.check_files([])
    assert e.value.code == "COPPER_CHECK_INPUT_INVALID"


def _blocking_files(tmp_path):
    nets = clean_nets()
    nets["B"] = [tr((2, 2), (2, 0.3)), tr((2, 0.3), (3, 0.3)), tr((3, 0.3), (3, 2))]
    return write(tmp_path, nets, [pad("A1", "A", 0, 0), pad("A2", "A", 5, 0), pad("B1", "B", 2, 2), pad("B2", "B", 3, 2)])


def test_cli_and_mcp_twin_share_reply_and_exit(tmp_path, capsys):
    """`etch copper check` and etch_copper_check: same reply; CLI exit 0 clean, 1 blocking, 2 refused."""
    from test_mcp_server import call, daily_server
    from etch_for_altium import etch_cli
    server = daily_server(object())[0]

    def first_json(text):
        return json.JSONDecoder().raw_decode(text[text.index("{"):])[0]

    clean = write(tmp_path, clean_nets(), CLEAN_PADS, name="ok")
    bad = _blocking_files(tmp_path)
    for (cp, xp), rc in ((clean, 0), (bad, 1)):
        mcp = call(server, "etch_copper_check", {"copper": [cp], "context": [xp]})
        assert not mcp.get("isError") and mcp["value"]["ok"] is (rc == 0)
        assert etch_cli.main(["copper", "check", cp, "--context", xp]) == rc
        assert first_json(capsys.readouterr().out) == mcp["value"]
    cp, xp = bad
    refused = call(server, "etch_copper_check", {"copper": [cp], "context": [xp], "clearance": "0.15"})
    assert refused.get("isError") and refused["value"]["error"]["code"] == "BARE_LENGTH"
    assert etch_cli.main(["copper", "check", cp, "--context", xp, "--clearance", "0.15"]) == 2
    assert "BARE_LENGTH" in "".join(capsys.readouterr())
    missing = str(tmp_path / "missing.json")
    refused = call(server, "etch_copper_check", {"copper": [missing], "context": [xp]})
    assert refused.get("isError") and refused["value"]["error"]["code"] == "PATH_NOT_FOUND"
    assert etch_cli.main(["copper", "check", missing, "--context", xp]) == 2
    assert "PATH_NOT_FOUND" in "".join(capsys.readouterr())  # CLI input-path pre-check, as for digest/freemap


# ---------------------------------------------------------------- CHECK-2: BENCH1 native DRC cases
def _ctx_extra(xp, **blocks):
    ctx = json.loads(open(xp).read()); ctx.update(blocks)
    open(xp, "w").write(json.dumps(ctx))


def test_unrouted_copperless_net_from_context_connections(tmp_path):
    pads = CLEAN_PADS + [pad("C1", "C", 0, 6), pad("C2", "C", 5, 6), pad("D1", "D", 0, 9), pad("D2", "D", 3, 9),
                         pad("D3", "D", 6, 9)]
    cp, xp = write(tmp_path, clean_nets(), pads)
    _ctx_extra(xp, connections={"columns": ["net", "from", "x1", "y1", "to", "x2", "y2", "length"],
                                "rows": [["C", "C1", 0, 6, "C2", 5, 6, 5.0]]})
    v = copper_check.check_files([cp], [xp], top=20)
    rows = [r for r in v["top"] if r["class"] == "UnRoutedNet"]
    assert v["counts"] == {"UnRoutedNet": 3} and v["checked"]["nets"] == 4
    assert [r["objects"] for r in rows if r["nets"] == ["C"]] == [["C1", "C2"]]  # the context's connection
    assert len([r for r in rows if r["nets"] == ["D"]]) == 2  # no connection rows for D: pad islands - 1
    only = copper_check.check_files([cp], [xp], net=["C"])
    assert only["counts"] == {"UnRoutedNet": 1}


def test_obstacle_pads_keep_shape_and_duplicate_refs(tmp_path):
    obst = {"columns": ["kind", "net", "layer", "l", "b", "r", "t", "ref"],
            "rows": [["pad", None, TOP, 9.6, 0, 10.4, 0.2, "U1.2"],  # sibling U1.1 has the same size: round
                     ["pad", None, "Multi-Layer", 9.5, 5, 10.5, 6, "X1.NP"],
                     ["pad", None, "Multi-Layer", 9.5, 8, 10.5, 9, "X1.NP"]]}
    ctx = {"units": "mm", "pads": {"columns": ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape"],
                                    "rows": [["U1.1", "A", 10, -1, TOP, 0.8, 0.2, 0, "round"]]}, "obstacles": obst}
    pads = copper_check._context([ctx])["pads"]
    assert pads["U1.2"]["core"][0] == "seg" and pads["U1.2"]["r"] == 0.1 * MM
    assert sorted(k for k in pads if k.startswith("X1.NP")) == ["X1.NP#1", "X1.NP#2"]
    assert all(pads[k]["core"][0] == "seg" and pads[k]["r"] == 0.5 * MM for k in ("X1.NP#1", "X1.NP#2"))
    obst["columns"].append("shape"); obst["rows"][0].append("rect"); obst["rows"][1].append(None); obst["rows"][2].append(None)
    assert copper_check._context([ctx])["pads"]["U1.2"]["core"][0] == "rect"  # the row's own shape wins


def _box_board(tmp_path):
    """Net A on Top (track edge at y=0.1) and pads that are only obstacle rows (not in the pads block), each 0.05-0.1
    from the track: X3.7 and X3.NP (Multi-Layer: the bounding box is not the copper), R9.1 (SMD, no same-size sibling:
    shape unknown) and U1.2 (SMD, sibling U1.1 has the same size: round, a real shape)."""
    cp, xp = write(tmp_path, {"A": [tr((0, 0), (5, 0))]},
                   [pad("A1", "A", 0, 0), pad("A2", "A", 5, 0), ["U1.1", None, 10, 5, TOP, 0.8, 0.2, 0, "round"]])
    _ctx_extra(xp, obstacles={"columns": ["kind", "net", "layer", "l", "b", "r", "t", "ref"], "rows": [
        ["pad", None, "Multi-Layer", 2, 0.15, 3, 1.15, "X3.7"], ["pad", None, "Multi-Layer", 3.5, -1.15, 4.5, -0.15, "X3.NP"],
        ["pad", None, TOP, 3.5, 0.2, 4.0, 0.9, "R9.1"], ["pad", None, TOP, 0.6, 0.2, 1.4, 0.4, "U1.2"]]})
    return copper_check.check_files([cp], [xp], top=20)


def test_obstacle_box_pads_give_no_clearance_rows(tmp_path):
    v = _box_board(tmp_path)
    boxed = {o for r in v["top"] if r["class"] == "Clearance" for o in r["objects"]} & {"X3.7", "X3.NP", "R9.1"}
    assert boxed == set()  # bounding boxes are not copper: no rows from them
    note = [n for n in v.get("notes", []) if n.startswith("Clearance/ShortCircuit:")]
    assert len(note) == 1 and all(ref in note[0] for ref in ("X3.7", "X3.NP", "R9.1")) and "U1.2" not in note[0]


def test_obstacle_pad_with_a_known_shape_is_judged(tmp_path):
    rows = [r for r in _box_board(tmp_path)["top"] if r["class"] == "Clearance"]
    assert len(rows) == 1 and "U1.2" in rows[0]["objects"] and rows[0]["nets"] == ["A"]
    assert rows[0]["measured_mm"] == pytest.approx(0.1) and rows[0]["required_mm"] == 0.15


def test_mask_sliver_pad_pairs_on_by_default(tmp_path):
    pads = CLEAN_PADS + [pad("C1", "C", 0, 4), pad("D1", "D", 0.7, 4)]  # 0.1 mm apart: sliver 0.06 at 0.02 exp
    nets = clean_nets() | {"C": [tr((0, 4), (0, 5))], "D": [tr((0.7, 4), (0.7, 5))]}
    v = run(tmp_path, nets, pads, mask_expansion="0.02mm", top=20)
    # OFFCHK3 (u-r855): pads of two components (C1, D1) are judged for clearance by default
    assert v["non_blocking"] == {"MinimumSolderMaskSliver": 1} and v["counts"].get("Clearance") == 1
    assert run(tmp_path, nets, pads, mask_expansion="0.02mm", pad_pairs=True)["counts"].get("Clearance") == 1


def test_pad_pairs_within_one_component_follow_the_rule_scope(tmp_path):
    """OFFCHK3: U1.1/U1.2 (one footprint, two nets, 0.1 mm apart): no rules file -> skipped; the real export
    (IGNOREPADTOPADCLEARANCEINFOOTPRINT=FALSE) -> judged; the flag TRUE -> skipped; pad_pairs -> always judged."""
    pads = CLEAN_PADS + [pad("U1.1", "C", 0, 4), pad("U1.2", "D", 0.7, 4)]
    nets = clean_nets() | {"C": [tr((0, 4), (0, 5))], "D": [tr((0.7, 4), (0.7, 5))]}
    assert "Clearance" not in run(tmp_path, nets, pads)["counts"]
    assert run(tmp_path, nets, pads, pad_pairs=True)["counts"].get("Clearance") == 1
    cp, xp = write(tmp_path, nets, pads)
    for flag, want in (("FALSE", [["U1.1", "U1.2"]]), ("TRUE", [])):  # the board Clearance record of calib C4
        rul = tmp_path / f"ignore-{flag}.rul"
        rul.write_bytes(open(CALIB_C1_RUL, "rb").read() + (
            "|RULEKIND=Clearance|NETSCOPE=DifferentNets|LAYERKIND=SameLayer|SCOPE1EXPRESSION=All|SCOPE2EXPRESSION=All"
            "|NAME=Clearance|ENABLED=TRUE|PRIORITY=1|GAP=5.9055mil|GENERICCLEARANCE=5.9055mil"
            f"|IGNOREPADTOPADCLEARANCEINFOOTPRINT={flag}\r\n").encode("latin-1"))
        v = copper_check.check_files([cp], [xp], top=50, rules=str(rul))
        assert [r["objects"] for r in v["top"] if r["class"] == "Clearance"] == want, flag


def test_via_in_smd_follows_context_rule_enable(tmp_path):
    nets = clean_nets()
    nets["A"] += [via(0, 0), tr((0, 0), (0, -1), layer=BOT)]
    cp, xp = write(tmp_path, nets, CLEAN_PADS)
    _ctx_extra(xp, rule_enabled={"ViasUnderSMD": False})
    v = copper_check.check_files([cp], [xp])
    assert v["ok"] is True and v["counts"] == {} and v["disabled_classes"] == ["ViasUnderSMD"]
    _ctx_extra(xp, rule_enabled={"ViasUnderSMD": True})
    assert copper_check.check_files([cp], [xp])["counts"] == {"ViasUnderSMD": 1}


def _envelope(xp, **over):
    ctx = json.loads(open(xp).read())
    env = dict({"instance_id": "par9", "id": "job1", "action": "pcb.routing.context", "status": "succeeded",
                "result": ctx, "error": None, "warnings": None}, **over)
    open(xp, "w").write(json.dumps(env))


def test_wrapped_context_is_unwrapped_with_a_note(tmp_path):
    nets = clean_nets()
    nets["B"] = [tr((2, 2), (2, 0.3)), tr((2, 0.3), (3, 0.3)), tr((3, 0.3), (3, 2))]
    pads = [pad("A1", "A", 0, 0), pad("A2", "A", 5, 0), pad("B1", "B", 2, 2), pad("B2", "B", 3, 2)]
    cp, xp = write(tmp_path, nets, pads)
    plain = copper_check.check_files([cp], [xp], top=50)
    _envelope(xp)
    wrapped = copper_check.check_files([cp], [xp], top=50)
    assert wrapped["checked"] == plain["checked"] and wrapped["checked"]["pads"] == 4
    assert wrapped["top"] == plain["top"] and wrapped["counts"] == plain["counts"]
    assert "notes" not in plain
    assert wrapped["notes"] == ["context 1: etch job envelope (pcb.routing.context) unwrapped; read its result"]


@pytest.mark.parametrize("over", [{"status": "failed"}, {"error": {"code": "X"}}, {"result": None}])
def test_failed_or_empty_envelope_refused(tmp_path, over):
    cp, xp = write(tmp_path, clean_nets(), CLEAN_PADS)
    _envelope(xp, **over)
    with pytest.raises(copper_check.CopperCheckError) as e:
        copper_check.check_files([cp], [xp])
    assert e.value.code == "COPPER_CHECK_INPUT_INVALID" and "envelope" in str(e.value)


def test_context_without_known_keys_refused(tmp_path):
    cp, xp = write(tmp_path, clean_nets(), CLEAN_PADS)
    open(xp, "w").write(json.dumps({"units": "mm", "status": "ok", "path": "x.PcbDoc"}))
    with pytest.raises(copper_check.CopperCheckError) as e:
        copper_check.check_files([cp], [xp])
    assert e.value.code == "COPPER_CHECK_INPUT_INVALID" and "no context block" in str(e.value)


# ---------------------------------------------------------------- PADHOLE-H2H: pad holes in HoleToHoleClearance
HOLE_COLS = ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape", "hole_mm", "hole_width_mm",
             "hole_rotation_deg", "plated", "hole_shape"]
ML = "Multi-Layer"


def hpad(ref, net, x, y, size=0.7, hole=0.6, layer=ML, slot=None, size_x=None, hole_rot=0):
    """A pad row with the PADHOLE-H2H hole columns (hole None: no hole, an SMD pad)."""
    return [ref, net, x, y, layer, size_x or size, size, 0, "round", hole, slot, hole_rot,
            None if hole is None else True, None if hole is None else ("slot" if slot else "round")]


def _hole_pads():
    return [hpad("TH1", "P", 10, 0), hpad("TH2", "Q", 10.8, 0),  # pad/pad: 0.8 - 0.6 = 0.2 < 0.254
            hpad("SL1", "R", 20, 0, size=1.0, size_x=2.4, slot=2.0),  # slot 19.3..20.7 along x
            hpad("S1", "B", 30, 0, hole=None, layer=TOP),  # SMD: no hole
            hpad("S2", "B", 40, 0, hole=0.3, layer=TOP)]  # a stale hole size on a single-layer pad: no hole


def _hole_nets():
    nets = clean_nets()
    nets["A"] += [via(10, 0.7), via(21.2, 0), via(30, 0.5), via(40, 0.5)]
    return nets


def test_pad_holes_join_hole_to_hole(tmp_path):
    cp, xp = write(tmp_path, _hole_nets(), CLEAN_PADS)
    _ctx_extra(xp, pads={"columns": HOLE_COLS, "rows": [hpad(r[0], r[1], r[2], r[3], hole=None, layer=TOP)
                                                         for r in CLEAN_PADS] + _hole_pads()})
    v = copper_check.check_files([cp], [xp], top=50)
    rows = sorted(sorted(r["objects"]) for r in v["top"] if r["class"] == "HoleToHoleClearance")
    assert rows == [["A:via@10.000,0.700", "TH1"], ["A:via@21.200,0.000", "SL1"], ["TH1", "TH2"]]
    got = {tuple(sorted(r["objects"])): r["measured_mm"] for r in v["top"] if r["class"] == "HoleToHoleClearance"}
    assert got[("TH1", "TH2")] == pytest.approx(0.2) and got[("A:via@21.200,0.000", "SL1")] == pytest.approx(0.05)
    assert got[("A:via@10.000,0.700", "TH1")] == pytest.approx(0.25)
    assert not [n for n in v.get("notes", []) if "pad holes" in n]


def test_context_without_hole_columns_keeps_vias_only_and_notes_it(tmp_path):
    cp, xp = write(tmp_path, _hole_nets(), CLEAN_PADS + [r[:9] for r in _hole_pads()])
    v = copper_check.check_files([cp], [xp], top=50)
    assert not [r for r in v["top"] if r["class"] == "HoleToHoleClearance"]
    note = [n for n in v.get("notes", []) if n.startswith("HoleToHoleClearance:")]
    assert len(note) == 1 and "3 through-hole pads" in note[0] and "pad holes" in note[0]


def test_routing_context_pad_rows_carry_the_hole_with_units():
    from pathlib import Path
    src = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbRoutingPathActions.cs").read_text()
    cols = '"size_x", "size_y", "rotation", "shape", "hole_mm", "hole_width_mm", "hole_rotation_deg", "plated", "hole_shape"'
    assert cols in src
    assert "GetState_HoleSize()" in src and "GetState_HoleWidth()" in src and "Internal_GetState_HoleType()" in src


# ---------------------------------------------------------------- PADHOLE-FIX2: the hole shape from Altium's number
def _ms4_slot_row(shape, slot=1.7):
    """X1.5#1 of the ms4 board: a 0.6 mm hole at (26.675, 38.71), pad 0.9 x 2.0 at 90 deg; slot 0.6 x 1.7 vertical."""
    return ["X1.5", "SHLD", 26.675, 38.71, ML, 0.9, 2.0, 90, "round", 0.6, slot if shape == "slot" else None, 0, True,
            shape]


def _ms4_h2h(tmp_path, row):
    nets = clean_nets()
    nets["A"] += [via(27.15, 38.15)]  # the via native DRC flags against X1.5#1 (hole 0.3 mm)
    cp, xp = write(tmp_path, nets, CLEAN_PADS)
    _ctx_extra(xp, pads={"columns": HOLE_COLS, "rows": [hpad(r[0], r[1], r[2], r[3], hole=None, layer=TOP)
                                                         for r in CLEAN_PADS] + [row]})
    v = copper_check.check_files([cp], [xp], top=50)
    return [r for r in v["top"] if r["class"] == "HoleToHoleClearance" and "X1.5" in r["objects"]]


def test_ms4_slot_pad_hole_violates_hole_to_hole(tmp_path):
    rows = _ms4_h2h(tmp_path, _ms4_slot_row("slot"))
    assert len(rows) == 1 and rows[0]["measured_mm"] == pytest.approx(0.0251, abs=1e-3)
    assert rows[0]["required_mm"] == 0.254


def test_ms4_pad_hole_read_as_round_passes(tmp_path):
    assert _ms4_h2h(tmp_path, _ms4_slot_row("round")) == []  # 0.7343 - 0.30 - 0.15 = 0.284 >= 0.254


def test_square_pad_hole_is_judged_like_a_round_hole_of_its_side(tmp_path):
    row = _ms4_slot_row("square")
    row[2:4] = [27.15, 38.15 + 0.7]  # centres 0.7 apart: 0.7 - 0.3 - 0.15 = 0.25 < 0.254
    rows = _ms4_h2h(tmp_path, row)
    assert len(rows) == 1 and rows[0]["measured_mm"] == pytest.approx(0.25)


def test_routing_context_pad_hole_shape_reads_the_hole_type_number_by_name():
    """Internal_GetState_HoleType() returns Int32: its ToString() is "0"/"1"/"2", never "Slot" (PADHOLE-FIX1)."""
    import re
    from pathlib import Path
    src = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbRoutingPathActions.cs").read_text()
    body = re.search(r"static object\?\[\] PadHole\(PadRow p\)\n    \{\n(.*?)\n    \}\n", src, re.S).group(1)
    assert "ToString()" not in body and "Contains(" not in body
    assert "AltiumEnum.KindName<PCB.TExtendedHoleType>(" in src
    assert '"eSlotHole" => "slot"' in src and '"eSquareHole" => "square"' in src


def test_obstacle_box_pad_over_a_foreign_track_gives_no_short(tmp_path):
    """OFFCHK1 M1 (interim): a Multi-Layer pad known only as an obstacle box (box incl. the relief ring) that a
    foreign track crosses is no ShortCircuit row (the box is not copper); the note names it."""
    cp, xp = write(tmp_path, {"A": [tr((0, 0), (5, 0))]}, [pad("A1", "A", 0, 0), pad("A2", "A", 5, 0)])
    _ctx_extra(xp, obstacles={"columns": ["kind", "net", "layer", "l", "b", "r", "t", "ref"], "rows": [
        ["pad", "GND", "Multi-Layer", 2, -0.5, 3, 0.5, "X1.5"]]})
    v = copper_check.check_files([cp], [xp], top=20)
    assert "ShortCircuit" not in v["counts"] and "Clearance" not in v["counts"]
    (note,) = [n for n in v.get("notes", []) if n.startswith("Clearance/ShortCircuit:")]
    assert "X1.5" in note


def _mask_rul(tmp_path, *extra):
    recs = ["|RULEKIND=MinimumSolderMaskSliver|SCOPE1EXPRESSION=All|SCOPE2EXPRESSION=All|NAME=Sliver|ENABLED=TRUE"
            "|PRIORITY=1|MINSOLDERMASKWIDTH=7.874mil", *extra]
    p = tmp_path / "m.rul"
    p.write_bytes(("\r\n".join(recs) + "\r\n").encode("latin-1"))
    return str(p)


def _mask_rec(name, expansion, s1="All", priority=1, **tent):
    return (f"|RULEKIND=SolderMaskExpansion|SCOPE1EXPRESSION={s1}|SCOPE2EXPRESSION=All|NAME={name}|ENABLED=TRUE"
            f"|PRIORITY={priority}|EXPANSION={expansion}" + "".join(f"|{k}={v}" for k, v in tent.items()))


def _mask_board(tmp_path):
    """Via (0.6) on net B whose copper edge is 0.3 mm from pad A1's edge, no mask facts in the context."""
    nets = clean_nets() | {"B": [tr((0, 2), (5, 2)), via(0, 0.9), tr((0, 0.9), (0, 2))]}
    return write(tmp_path, nets, CLEAN_PADS, mask={"sliver": 0.2})


def test_mask_expansion_rule_zero_keeps_the_web(tmp_path):
    """OFFCHK1B M2: the board's SolderMaskExpansion rule (EXPANSION=0mil, ISTENTINGTOP=FALSE) sets each pad/via
    opening: 0.3 mm copper gap = 0.3 mm web, no sliver. Without a rules file the assumed 0.1016 mm and the coverage
    says so; a 4mil rule gives the row (named by the sliver rule)."""
    cp, xp = _mask_board(tmp_path)
    sl = lambda v: [r for r in v["top"] if r["class"] == "MinimumSolderMaskSliver"]
    v = copper_check.check_files([cp], [xp], top=50, rules=_mask_rul(tmp_path, _mask_rec("SME", "0mil",
                                                                                         ISTENTINGTOP="FALSE")))
    assert sl(v) == [] and v["coverage"]["mask_expansion"]["source"] == "rule"
    assert "SolderMaskExpansion" not in {r["kind"] for r in v["coverage"]["native_only"]}
    assert "mask expansion from SolderMaskExpansion rules" in v["coverage"]["summary"]
    (row,) = sl(copper_check.check_files([cp], [xp], top=50, rules=_mask_rul(tmp_path, _mask_rec("SME", "4mil"))))
    assert row["measured_mm"] == pytest.approx(0.3 - 2 * 0.1016, abs=1e-4) and row["rule"] == "Sliver"
    d = copper_check.check_files([cp], [xp], top=50)
    assert len(sl(d)) == 1 and d["coverage"]["mask_expansion"]["source"] == "fallback"
    assert "assumed default 0.1016 mm" in d["coverage"]["mask_expansion"]["summary"]


def test_mask_expansion_rule_tents_vias_and_flag_wins(tmp_path):
    cp, xp = _mask_board(tmp_path)
    sl = lambda v: [r for r in v["top"] if r["class"] == "MinimumSolderMaskSliver"]
    tent = _mask_rul(tmp_path, _mask_rec("SME", "4mil", ISTENTINGTOP="TRUE", ISTENTINGBOTTOM="TRUE"))
    assert sl(copper_check.check_files([cp], [xp], top=50, rules=tent)) == []  # tented via opens no mask
    zero = _mask_rul(tmp_path, _mask_rec("SME", "0mil"))
    v = copper_check.check_files([cp], [xp], top=50, rules=zero, mask_expansion="0.1016mm",
                                 via_mask_expansion="0.1016mm")
    assert len(sl(v)) == 1 and v["coverage"]["mask_expansion"]["source"] == "fallback"
    # a higher-priority rule scoped to vias wins for the via only: 0.2 mm via opening + 0 pad opening -> web 0.1
    pri = _mask_rul(tmp_path, _mask_rec("SME", "0mil", priority=2), _mask_rec("ViaSME", "0.2mm", s1="IsVia"))
    (row,) = sl(copper_check.check_files([cp], [xp], top=50, rules=pri))
    assert row["measured_mm"] == pytest.approx(0.1, abs=1e-4)


SHAPE_COLS = ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape", "hole_mm", "hole_width_mm",
              "hole_rotation_deg", "plated", "hole_shape", "corner_radius_mm", "layers"]


def _shape_pad(ref, net, x, y, size=0.5, layer=TOP, corner=None, layers=None, hole=None):
    return [ref, net, x, y, layer, size, size, 0, "rect", hole, None, None, True if hole else None,
            "round" if hole else None, corner, layers]


def _slivers(v):
    return [r for r in v["top"] if r["class"] == "MinimumSolderMaskSliver"]


def test_rounded_corner_pads_open_no_sliver_at_the_corner(tmp_path):
    """OFFCHK2A: two QFN-like 0.5 mm pads corner to corner (0.15 mm along each axis): as plain rects the 0.212 mm
    corner web is a sliver; with corner_radius_mm 0.15 the rounded corners are 0.336 mm apart. Mask expansion 0.05 mm
    per side: webs 0.112 mm (sharp) and 0.236 mm (rounded), so the sliver limit is 0.2 mm (the 0.254 default would
    rightly flag the rounded web too)."""
    nets = {"A": [tr((0, 0), (0, 2))], "B": [tr((0.65, 0.65), (2, 0.65))]}
    sharp = [_shape_pad("U1.1", "A", 0, 0), _shape_pad("U1.2", "B", 0.65, 0.65)]
    cp, xp = write(tmp_path, nets, [], mask={"via_expansion": 0.05, "sliver": 0.2})
    _ctx_extra(xp, pads={"columns": SHAPE_COLS, "rows": sharp})
    # pad/pad slivers are non-blocking (H177: blocking only with a foreign via), so they are counted, not in "top"
    assert copper_check.check_files([cp], [xp], top=50)["counts"] == {"MinimumSolderMaskSliver": 1}
    _ctx_extra(xp, pads={"columns": SHAPE_COLS, "rows": [r[:14] + [0.15, None] for r in sharp]})
    v = copper_check.check_files([cp], [xp], top=50)
    assert _slivers(v) == [] and v["counts"] == {}
    item = copper_check._pad("U1.1", "A", TOP, 0, 0, 500_000, 500_000, "rect", 150_000)
    assert item["shape"] == "roundrect" and item["r"] == 150_000 and item["core"][1] == (-100_000, -100_000, 100_000, 100_000)


def test_per_layer_pad_shapes_are_judged_per_layer(tmp_path):
    """OFFCHK2A: a through-hole pad 1.6 mm on top but 0.8 mm on the bottom (layers column) next to a foreign bottom
    track 0.6 mm from its centre: no Clearance row on the bottom (the top size would overlap it); the bottom item is
    the same pad for connectivity (no UnRoutedNet); a removed bottom layer is no copper at all."""
    nets = {"A": [tr((0, 0), (3, 0))], "B": [tr((0.6 + 0.1, -2), (0.6 + 0.1, 2), layer=BOT)]}
    pads = [_shape_pad("J1.1", "A", 0, 0, size=1.6, layer="Multi-Layer", hole=0.5,
                       layers=[[BOT, 0.8, 0.8, "round", None, False]]),
            _shape_pad("J1.2", "A", 3, 0)]
    cp, xp = write(tmp_path, nets, [])
    _ctx_extra(xp, pads={"columns": SHAPE_COLS, "rows": pads})
    v = copper_check.check_files([cp], [xp], top=50)
    assert v["counts"] == {} and v["checked"]["pads"] == 2  # the reply carries stats as "checked"
    full = [p[:15] + [None] for p in pads]
    _ctx_extra(xp, pads={"columns": SHAPE_COLS, "rows": full})
    assert "ShortCircuit" in copper_check.check_files([cp], [xp], top=50)["counts"]
    gone = [pads[0][:15] + [[[BOT, 1.6, 1.6, "rect", None, True]]], pads[1]]
    _ctx_extra(xp, pads={"columns": SHAPE_COLS, "rows": gone})
    assert copper_check.check_files([cp], [xp], top=50)["counts"] == {}


def test_boxed_pad_gives_no_sliver_and_is_counted(tmp_path):
    """OFFCHK2A: a pad known only as a Multi-Layer obstacle box 0.15 mm from a pad of another net (a sliver as copper)
    gives no MinimumSolderMaskSliver row; coverage.boxed counts the pad and the skipped pair."""
    cp, xp = write(tmp_path, {"A": [tr((0, 0), (5, 0))]}, [pad("A1", "A", 0, 0), pad("A2", "A", 5, 0)])
    _ctx_extra(xp, obstacles={"columns": ["kind", "net", "layer", "l", "b", "r", "t", "ref"], "rows": [
        ["pad", "GND", "Multi-Layer", 0.45, -0.3, 1.05, 0.3, "X1.5"]]})
    v = copper_check.check_files([cp], [xp], top=50)
    assert _slivers(v) == []
    assert v["coverage"]["boxed"]["pads"] == 1 and v["coverage"]["boxed"]["sliver_pairs_skipped"] >= 1


def test_routing_context_lists_area_pads_with_shape_columns():
    """OFFCHK2A (source): the pads block lists every pad overlapping the obstacle area and carries corner_radius_mm +
    layers from PcbCopperActions.Pad (per-layer ShapeOnLayer/XSizeOnLayer/IsPadRemoved/CRPercentageOnLayer)."""
    import pathlib
    root = pathlib.Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
    src = (root / "PcbRoutingPathActions.cs").read_text()
    assert '"hole_shape", "corner_radius_mm", "layers",' in src and '"corner_radius_iu", "layers_iu",' in src  # PADNM1B
    assert '"pad_size_x", "pad_size_y", "pad_size_x_iu", "pad_size_y_iu"]' in src  # PADGEOM1B (1.2.0)
    assert "l.Removed, R(l.Own.Item1), R(l.Own.Item2))" in src and "Iu(l.Own.Item1), Iu(l.Own.Item2))" in src
    assert "Overlaps(Box(p.Native), absArea, 0)" in src and "PcbCopperActions.Pad(board, p.Native, stack)" in src
    assert "internal static JsonObject Pad(" in (root / "PcbCopperActions.cs").read_text()


CALIB_C1_RUL = str(__import__("pathlib").Path(__file__).parent / "fixtures" / "copper_check" / "calib-c1-rules.RUL")


def test_real_exported_rules_file_sets_mask_and_plane_connect(tmp_path):
    """OFFCHK2B M2 + M3: records copied from a real pcb.rules.export (bench calib C1, AD26 terminator byte): the
    SolderMaskExpansion record without ISTENTINGBOTTOM is read (0 mil, not tented), and each GND via takes its
    PlaneConnect rule: the U1_EP rule (IsVia And InNet('GND') And InRegion, bare mil) inside its region, the board
    rule elsewhere; both styles join the plane, so the net is routed."""
    nets = {"GND": [via(29, 14), via(5, 5)]}
    cp, xp = write(tmp_path, nets, [], mask={"sliver": 0.2})
    v = copper_check.check_files([cp], [xp], top=50, rules=CALIB_C1_RUL, plane_net=["GND"])
    assert v["counts"] == {} and v["ok"] is True
    cov = v["coverage"]
    assert cov["mask_expansion"]["source"] == "rule" and cov["mask_expansion"]["objects_rule"] == 2
    pc = cov["plane_connect"]
    assert pc["source"] == "rule" and pc["styles"] == {"Direct": 1, "Relief": 1} and pc["no_connect"] == 0
    assert pc["rules"]["PlaneConnect"] == {"style": "Relief", "conductor_width_mm": 0.254, "air_gap_mm": 0.254,
                                           "expansion_mm": 0.508, "entries": 4}
    assert pc["rules"]["PlaneConnect_U1_EP"]["style"] == "Direct"
    assert "PlaneConnect" not in {r["kind"] for r in cov["native_only"]}


def test_plane_connect_no_connect_leaves_the_via_off_the_plane(tmp_path):
    nets = {"GND": [via(29, 14), via(5, 5)]}
    cp, xp = write(tmp_path, nets, [], mask={"sliver": 0.2})
    rul = tmp_path / "nc.rul"
    rul.write_bytes(open(CALIB_C1_RUL, "rb").read() + (
        "|RULEKIND=PlaneConnect|SCOPE1EXPRESSION=IsVia And InNet('GND')|SCOPE2EXPRESSION=All|NAME=NoGnd|ENABLED=TRUE"
        "|PRIORITY=0|PLANECONNECTSTYLE=NoConnect|RELIEFEXPANSION=20mil|RELIEFENTRIES=4|RELIEFCONDUCTORWIDTH=10mil"
        "|RELIEFAIRGAP=10mil\r\n").encode("latin-1"))
    v = copper_check.check_files([cp], [xp], top=50, rules=str(rul), plane_net=["GND"])
    assert v["counts"] == {"UnRoutedNet": 1} and v["coverage"]["plane_connect"]["no_connect"] == 2
    d = copper_check.check_files([cp], [xp], top=50, plane_net=["GND"])  # no rules: joined, coverage says so
    assert d["counts"] == {} and d["coverage"]["plane_connect"]["source"] == "assumed"


def _plane_stack(xp):
    _ctx_extra(xp, layers={"columns": ["name", "kind", "layer_id"], "rows": [[TOP, "signal", 1], ["Mid", "signal", 2],
                                                                           ["GND1", "plane", 39], [BOT, "signal", 32]]})


def test_plane_reach_joins_only_vias_whose_span_covers_a_plane_layer(tmp_path):
    """OFFCHK3 (u-r855): the context names plane layers; a GND via Top..Bottom reaches GND1 and is connected, a GND
    via Top..Mid does not: it stays dangling and off the plane (an island). No plane layers named: assumed joined."""
    nets = {"GND": [via(5, 5), via(9, 9), via(29, 14, stop_layer="Mid")]}
    cp, xp = write(tmp_path, nets, [])
    legacy = copper_check.check_files([cp], [xp], top=50, plane_net=["GND"])
    assert legacy["counts"] == {} and "plane reach assumed" in legacy["coverage"]["plane_connect"]["summary"]
    _plane_stack(xp)
    v = copper_check.check_files([cp], [xp], top=50, plane_net=["GND"])
    assert v["counts"] == {"DanglingVia": 1, "UnRoutedNet": 1}
    assert v["non_blocking"] == {"DanglingVia": 1} and v["coverage"]["dangling_via"]["advisory"] == 1  # OFFCHK3C
    assert v["coverage"]["plane_connect"]["plane_layers"] == ["GND1"]
    reach = copper_check.check_files([cp], [xp], top=50, plane_net=["GND"], net=["GND"])
    assert reach["counts"] == v["counts"]
    full = {"GND": [via(5, 5), via(9, 9), via(29, 14)]}
    cp2, xp2 = write(tmp_path, full, [], name="full"); _plane_stack(xp2)
    assert copper_check.check_files([cp2], [xp2], top=50, plane_net=["GND"])["counts"] == {}


def _truncated_ctx(tmp_path, **block):
    cp, xp = write(tmp_path, clean_nets(), CLEAN_PADS)
    ctx = json.loads(open(xp).read())
    for key, value in block.items():
        if key == "paging":
            ctx["paging"] = value
        else:
            ctx[key]["total"] = value
    open(xp, "w").write(json.dumps(ctx))
    return cp, xp


@pytest.mark.parametrize("block,key,shape", [({"pads": 9}, "context 1 pads", [4, 9]),
                                             ({"paging": {"truncated": True}}, "context 1 paging", [None, None])])
def test_truncated_context_is_never_clean(tmp_path, block, key, shape):
    """OFFCHK2B T1: a context table cut short (total > rows) or a paging.truncated reply: coverage.truncated names it,
    the summary says so, and the reply is not ok even with no rows (exit 1, never clean)."""
    cp, xp = _truncated_ctx(tmp_path, **block)
    v = copper_check.check_files([cp], [xp], top=50)
    assert v["counts"] == {} and v["blocking"] == 0 and v["ok"] is False
    assert v["coverage"]["truncated"] == {key: shape} and "context truncated" in v["coverage"]["summary"]
    full = copper_check.check_files([cp], [write(tmp_path, clean_nets(), CLEAN_PADS, name="ok")[1]], top=50)
    assert full["ok"] is True and "truncated" not in full["coverage"]


def test_mask_coverage_labels_each_kind_and_says_mode_is_not_read(tmp_path):
    """OFFCHK2B M1 + L1: a via value from --via-mask-expansion is a flag, not an assumed default; flag-set objects are
    counted apart; per-object manual mask modes are not read (coverage says so)."""
    cp, xp = _mask_board(tmp_path)
    v = copper_check.check_files([cp], [xp], top=50, rules=_mask_rul(tmp_path, _mask_rec("SME", "0mil")),
                                 via_mask_expansion="0.1016mm")
    me = v["coverage"]["mask_expansion"]
    assert "assumed default 0.1016 mm (vias)" not in me["summary"] and "flag 0.1016 mm (vias)" in me["summary"]
    assert me["objects_flag"] == 1 and me["objects_fallback"] == 0 and me["objects_rule"] == 4
    assert me["per_object_mode"] == "not read"
    d = copper_check.check_files([cp], [xp], top=50)
    assert "assumed default 0.1016 mm (pads)" in d["coverage"]["mask_expansion"]["summary"]


def test_mask_rule_bottom_tent_one_flag_and_negative_expansion(tmp_path):
    """OFFCHK2B L4: ISTENTINGBOTTOM alone keeps the top row; one flag alone acts for its kind only; a negative
    EXPANSION shrinks the opening (no crash, no row)."""
    cp, xp = _mask_board(tmp_path)
    sl = lambda v: [r for r in v["top"] if r["class"] == "MinimumSolderMaskSliver"]
    (row,) = sl(copper_check.check_files([cp], [xp], top=50, rules=_mask_rul(
        tmp_path, _mask_rec("SME", "4mil", ISTENTINGBOTTOM="TRUE"))))
    assert row["measured_mm"] == pytest.approx(0.3 - 2 * 0.1016, abs=1e-4)
    (row,) = sl(copper_check.check_files([cp], [xp], top=50, rules=_mask_rul(tmp_path, _mask_rec("SME", "0mil")),
                                         mask_expansion="0.1016mm"))
    assert row["measured_mm"] == pytest.approx(0.3 - 0.1016, abs=1e-4)
    assert sl(copper_check.check_files([cp], [xp], top=50, rules=_mask_rul(tmp_path, _mask_rec("SME", "-1mil")))) == []


# ---------------------------------------------------------------- PLANEAUTO1: plane nets from the board, full context
def _derived_stack(xp, net="GND"):
    _ctx_extra(xp, layers={"columns": ["name", "kind", "layer_id", "net"],
                           "rows": [[TOP, "signal", 1, None], ["Mid", "signal", 2, None], ["GND1", "plane", 39, net],
                                    [BOT, "signal", 32, None]]})


def test_plane_nets_come_from_the_plane_layer_net_without_plane_net(tmp_path):
    """CALIB3 Flag 2: a C1/C3/C4-shaped board (GND vias on an internal GND plane) needs no --plane-net: the context's
    plane layer names its net. --plane-net still overrides; the reply names each plane net and its source."""
    nets = {"GND": [via(5, 5), via(9, 9), via(29, 14)]}
    cp, xp = write(tmp_path, nets, [])
    _plane_stack(xp)  # an older context (no net column): no plane net known -> the islands show
    old = copper_check.check_files([cp], [xp], top=50)
    assert old["counts"].get("UnRoutedNet") and "plane_nets" not in old
    _derived_stack(xp)
    v = copper_check.check_files([cp], [xp], top=50)
    assert v["counts"] == {} and v["plane_nets"] == {"GND": "plane layer GND1"}
    o = copper_check.check_files([cp], [xp], top=50, plane_net=["GND"])
    assert o["counts"] == {} and o["plane_nets"] == {"GND": "--plane-net"}
    _derived_stack(xp, net="VCC")  # the plane carries another net: GND vias do not join it
    assert copper_check.check_files([cp], [xp], top=50)["counts"].get("UnRoutedNet")


def test_plane_nets_come_from_poured_polygons_on_the_via_layers(tmp_path):
    nets = {"GND": [via(5, 5), via(9, 9), via(29, 14, stop_layer="Mid")]}
    cp, xp = write(tmp_path, nets, [])
    _ctx_extra(xp, layers={"columns": ["name", "kind", "layer_id", "net"],
                           "rows": [[TOP, "signal", 1, None], ["Mid", "signal", 2, None], [BOT, "signal", 32, None]]},
               pours={"columns": ["net", "layer", "pieces"], "rows": [["GND", BOT, 12]]})
    v = copper_check.check_files([cp], [xp], top=50)  # the Top..Mid via misses the Bottom pour: one island
    assert v["counts"].get("UnRoutedNet") == 1 and v["plane_nets"] == {"GND": f"pour {BOT}"}
    _ctx_extra(xp, pours={"columns": ["net", "layer", "pieces"], "rows": [["GND", BOT, 12], ["GND", TOP, 3]]})
    v = copper_check.check_files([cp], [xp], top=50)
    assert "UnRoutedNet" not in v["counts"] and "DanglingVia" not in v["counts"]
    assert v["plane_nets"] == {"GND": f"pour {BOT}, pour {TOP}"}


def test_full_821_row_context_is_clean_and_a_cut_one_is_refused(tmp_path):
    """CALIB3 Flag 1: 821 obstacles; the complete reply (rows = total) is judged, a 400-row cut is never clean."""
    cp, xp = write(tmp_path, clean_nets(), CLEAN_PADS)
    rows = [["via", "Z", "Multi-Layer", 100 + i, 100, 100.5 + i, 100.5, None] for i in range(821)]
    cols = ["kind", "net", "layer", "l", "b", "r", "t", "ref"]
    _ctx_extra(xp, obstacles={"columns": cols, "rows": rows, "total": 821})
    assert copper_check.check_files([cp], [xp], top=5)["ok"] is True
    _ctx_extra(xp, obstacles={"columns": cols, "rows": rows[:400], "total": 821})
    cut = copper_check.check_files([cp], [xp], top=5)
    assert cut["ok"] is False and list(cut["coverage"]["truncated"].values()) == [[400, 821]]


def test_c1_shaped_planes_and_polygon_pour_need_no_plane_net(tmp_path):
    """CALIB4 data (C1/C2/C4): planes GND1 and GND2 both GND, polygon GND_BOTTOM (net GND) on Bottom with 29 region
    pieces. The pours row carries the polygon's net, so GND vias join without --plane-net."""
    nets = {"GND": [via(5, 5), via(9, 9), via(29, 14)]}
    cp, xp = write(tmp_path, nets, [])
    _ctx_extra(xp, layers={"columns": ["name", "kind", "layer_id", "net"],
                           "rows": [[TOP, "signal", 1, None], ["GND1", "plane", 39, "GND"], ["GND2", "plane", 40, "GND"],
                                    [BOT, "signal", 32, None]]},
               pours={"columns": ["net", "layer", "pieces"], "rows": [["GND", BOT, 29]]})
    v = copper_check.check_files([cp], [xp], top=50)
    assert "UnRoutedNet" not in v["counts"] and "DanglingVia" not in v["counts"]
    assert v["plane_nets"] == {"GND": f"plane layer GND1, plane layer GND2, pour {BOT}"}


# ---------------------------------------------------------------- POURJOIN1: a pour joins only where a piece covers
def _sq(x0, y0, x1, y1, hole=False):
    return {"hole": hole, "points": [[x0, y0], [x1, y0], [x1, y1], [x0, y1]]}


def _pour_case(tmp_path, shapes, island=(29, 14)):
    """CALIB5 C2: GND vias A/B inside the Bottom pour piece, the island via I spans Bottom but sits outside it."""
    cp, xp = write(tmp_path, {"GND": [via(5, 5), via(9, 9), via(*island)]}, [])
    cols = ["net", "layer", "pieces"] + ([] if shapes is ... else ["shapes"])
    _ctx_extra(xp, pours={"columns": cols, "rows": [["GND", BOT, 1] + ([] if shapes is ... else [shapes])]})
    return copper_check.check_files([cp], [xp], top=50)


def test_pour_net_via_outside_the_poured_piece_is_an_island(tmp_path):
    """POURJOIN1 (CALIB5 Flag 1): copper_check joined any pour-net via spanning the pour layer; C2 offline 0 vs native 3
    rows. A via outside every poured piece is not joined: 1 UnRoutedNet row (offline counts islands, native lines)."""
    v = _pour_case(tmp_path, [[_sq(0, 0, 20, 20)]])
    assert v["counts"].get("UnRoutedNet") == 1
    row = next(r for r in v["top"] if r["class"] == "UnRoutedNet")
    assert row["nets"] == ["GND"] and row["island_objects"] == 1 and row["island"] == ["GND:via@29.000,14.000"]
    assert row["at_mm"] == [29.0, 14.0]
    assert not any("pour coverage unknown" in n for n in v.get("notes", []))


def test_pour_net_via_covered_by_a_piece_still_joins(tmp_path):
    """POURJOIN1: inside the piece (or overlapping its edge by the via radius) the pour joins as before."""
    assert "UnRoutedNet" not in _pour_case(tmp_path, [[_sq(0, 0, 40, 40)]])["counts"]
    assert "UnRoutedNet" not in _pour_case(tmp_path, [[_sq(0, 0, 20, 20), _sq(29.2, 10, 35, 20)]])["counts"]


def test_pour_hole_and_unpoured_pour_do_not_join(tmp_path):
    """POURJOIN1: a via inside a hole of the piece (a void) is not joined; a pour without pieces joins nothing."""
    assert _pour_case(tmp_path, [[_sq(0, 0, 40, 40), _sq(25, 10, 33, 18, hole=True)]])["counts"].get("UnRoutedNet") == 1
    cp, xp = write(tmp_path, {"GND": [via(5, 5), via(9, 9)]}, [])
    _ctx_extra(xp, pours={"columns": ["net", "layer", "pieces", "shapes"], "rows": [["GND", BOT, 0, []]]})
    assert copper_check.check_files([cp], [xp], top=50)["counts"].get("UnRoutedNet") == 1


def _smd_pour_case(tmp_path, at=(12, 12), pour_layers=(TOP, BOT), name="smd"):
    """CALIB13 P2D: SMD pad U1.2 (Top) with its own track, GND vias in the poured pieces, no plane layer."""
    x, y = at
    cp, xp = write(tmp_path, {"GND": [via(5, 5), via(9, 9), tr((x, y), (x + 2, y))]},
                   [pad("U1.2", "GND", x, y)], name=name)
    _ctx_extra(xp, pours={"columns": ["net", "layer", "pieces", "shapes"],
                          "rows": [["GND", L, 1, [[_sq(0, 0, 20, 20)]]] for L in pour_layers]})
    return copper_check.check_files([cp], [xp], top=50)


def test_smd_pad_in_its_own_layer_pour_joins(tmp_path):
    """CALFIX1 (CALIB13 P2D, native connected): offline flagged UnRoutedNet U1.2 -> GND track because a pour joined
    only drilled objects. An own-net poured piece on the SMD pad's layer covering it joins it; a pad outside every
    piece or a pour on another layer only does not."""
    assert "UnRoutedNet" not in _smd_pour_case(tmp_path)["counts"]
    assert _smd_pour_case(tmp_path, at=(30, 30), name="out")["counts"].get("UnRoutedNet") == 1
    v = _smd_pour_case(tmp_path, pour_layers=(BOT,), name="bot")
    row = next(r for r in v["top"] if r["class"] == "UnRoutedNet")
    assert v["counts"]["UnRoutedNet"] == 1 and "U1.2" in row["island"]


# ---------------------------------------------------------------- POURJOIN1B: a pour joins per piece and per layer
def _pieces_case(tmp_path, nets, pads, rows, name):
    cp, xp = write(tmp_path, nets, pads, name=name)
    _ctx_extra(xp, pours={"columns": ["net", "layer", "pieces", "shapes"], "rows": rows})
    return copper_check.check_files([cp], [xp], top=50)


def test_separate_pieces_of_one_pour_do_not_join(tmp_path):
    """POURJOIN1B (CALFIX1 Flag 3): vias in two separate poured pieces of one pour are two islands (native: each piece
    is its own copper); a track touching both pieces joins them."""
    two = [["GND", BOT, 2, [[_sq(0, 0, 20, 20)], [_sq(29.2, 10, 35, 20)]]]]
    nets = {"GND": [via(5, 5), via(9, 9), via(32, 14)]}
    v = _pieces_case(tmp_path, nets, [], two, "two")
    row = next(r for r in v["top"] if r["class"] == "UnRoutedNet")
    assert v["counts"]["UnRoutedNet"] == 1 and row["island"] == ["GND:via@32.000,14.000"]
    nets["GND"].append(tr((15, 15), (31, 15), layer=BOT))
    assert "UnRoutedNet" not in _pieces_case(tmp_path, nets, [], two, "bridge")["counts"]
    split = [["GND", BOT, 1, [[_sq(0, 0, 20, 20)]]], ["GND", BOT, 1, [[_sq(29.2, 10, 35, 20)]]]]
    assert _pieces_case(tmp_path, {"GND": nets["GND"][:3]}, [], split, "rows")["counts"].get("UnRoutedNet") == 1


def test_abutting_pieces_are_one_island(tmp_path):
    """POURJOIN1B (CALIB9A C2 replay: the Bottom pour's 29 region pieces share edges; native 3 UnRoutedNet): pieces
    that touch or overlap are one copper island; a piece inside another piece's hole is not."""
    nets = {"GND": [via(5, 5), via(9, 9), via(32, 14)]}
    rows = [["GND", BOT, 2, [[_sq(0, 0, 20, 20)], [_sq(20, 0, 40, 20)]]]]
    assert "UnRoutedNet" not in _pieces_case(tmp_path, nets, [], rows, "abut")["counts"]
    rows = [["GND", BOT, 2, [[_sq(0, 0, 40, 40)], [_sq(10, 10, 30, 30)]]]]
    assert "UnRoutedNet" not in _pieces_case(tmp_path, nets, [], rows, "over")["counts"]
    rows = [["GND", BOT, 2, [[_sq(0, 0, 40, 40), _sq(25, 5, 39, 25, hole=True)], [_sq(30, 10, 34, 18)]]]]
    assert _pieces_case(tmp_path, nets, [], rows, "void")["counts"].get("UnRoutedNet") == 1


def test_same_net_pours_on_two_layers_join_only_through_a_via(tmp_path):
    """POURJOIN1B: an SMD pad in the Top pour and one in the Bottom pour of the same net are not joined by the pours
    (other layers); a through via covered by both pieces joins them."""
    rows = [["GND", L, 1, [[_sq(0, 0, 20, 20)]]] for L in (TOP, BOT)]
    pads = [pad("U1.1", "GND", 5, 5), pad("U2.1", "GND", 12, 5, layer=BOT)]
    assert _pieces_case(tmp_path, {"GND": []}, pads, rows, "nov")["counts"].get("UnRoutedNet") == 1
    assert "UnRoutedNet" not in _pieces_case(tmp_path, {"GND": [via(9, 9)]}, pads, rows, "via")["counts"]


def test_own_net_track_in_a_poured_piece_joins(tmp_path):
    """POURJOIN1B (CALFIX1 Flag 4): an own-net track lying in a poured piece on its layer joins that piece; outside
    every piece, or on a layer without that pour, it stays an island."""
    rows = [["GND", TOP, 1, [[_sq(0, 0, 20, 20)]]]]
    vias = [via(5, 5), via(9, 9)]
    assert "UnRoutedNet" not in _pieces_case(tmp_path, {"GND": vias + [tr((12, 12), (14, 12))]}, [], rows, "in")["counts"]
    assert "UnRoutedNet" not in _pieces_case(tmp_path, {"GND": vias + [tr((19, 12), (25, 12))]}, [], rows, "edge")["counts"]
    for name, t in (("out", tr((30, 30), (32, 30))), ("bot", tr((12, 12), (14, 12), layer=BOT))):
        v = _pieces_case(tmp_path, {"GND": vias + [t]}, [], rows, name)
        assert v["counts"].get("UnRoutedNet") == 1, name


def test_track_in_an_isolated_pour_island_is_unrouted(tmp_path):
    """POURISLAND1 (CALIB15 TWO/BR live: native 2 / 1 UnRoutedNet, offline 0 / 0): a track joins only the poured
    piece it lies in; with no plane layers in the context it does not also join the net-wide plane node. Two
    isolated own-net islands with one track each = 2 rows; a track bridging the two islands = 1 row."""
    rows = [["GND", TOP, 3, [[_sq(0, 10, 40, 30)], [_sq(11.5, 0.7, 14.5, 3.7)], [_sq(16.5, 0.7, 19.5, 3.7)]]]]
    vias = [via(5, 20), via(30, 20)]
    one = vias + [tr((12.5, 2.2), (13.5, 2.2))]
    v = _pieces_case(tmp_path, {"GND": one}, [], rows, "one")
    assert v["counts"].get("UnRoutedNet") == 1
    two = one + [tr((17.5, 2.2), (18.5, 2.2))]
    assert _pieces_case(tmp_path, {"GND": two}, [], rows, "two")["counts"].get("UnRoutedNet") == 2
    br = two + [tr((13.5, 2.2), (17.5, 2.2))]
    assert _pieces_case(tmp_path, {"GND": br}, [], rows, "br")["counts"].get("UnRoutedNet") == 1
    main = vias + [tr((12, 20), (14, 20))]  # a track in the main piece still joins the vias there (CALIB15 TP: 0)
    assert "UnRoutedNet" not in _pieces_case(tmp_path, {"GND": main}, [], rows, "tp")["counts"]


def test_blind_via_ends_an_antenna_only_on_a_plane_in_its_span(tmp_path):
    """CALFIX1 (CALIB13 PL1 live: blind Top->GND1 on the GND1 plane = silent): a blind via that does not span the
    plane layer (Top->Mid) is not ended by it: NetAntennae row."""
    nets = {"GND": [via(5, 5, stop_layer="GND1"), via(9, 9, stop_layer="Mid")]}
    cp, xp = write(tmp_path, nets, [], mask={"sliver": 0.2})
    _plane_stack(xp)
    v = copper_check.check_files([cp], [xp], top=50, rules=_antennae(tmp_path), plane_net=["GND"])
    ant = [r for r in v["top"] if r["class"] == "NetAntennae"]
    cov = v["coverage"]["net_antennae"]
    assert [r["objects"] for r in ant] == [["GND:via@9.000,9.000"]] and cov["pour_plane_vias"] == ["GND:via@5.000,5.000"]


def test_pour_without_shapes_joins_with_a_note(tmp_path):
    """POURJOIN1: an older context (no shapes column) or a hatched pour (pieces, no region shapes): coverage unknown,
    joined as before and said in a note."""
    for shapes in (..., [], None):
        v = _pour_case(tmp_path, shapes)
        assert "UnRoutedNet" not in v["counts"]
        assert any("pour coverage unknown" in n and "GND " + BOT in n for n in v.get("notes", []))


def test_routing_context_pours_carry_region_shapes():
    """POURJOIN1: pcb.routing.context's pours table has a shapes column from the poured REGION pieces (board mm)."""
    from pathlib import Path
    src = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbRoutingPathActions.cs").read_text()
    assert 'Table(["net", "layer", "pieces", "shapes"], poured)' in src
    body = src[src.index("static JsonArray? PourShapes("):src.index("static string? PourNet(")]
    assert "RegionContours(" in body and "origin[0]" in body and "return null;" in body


def test_pours_take_the_net_of_the_owning_polygon_not_of_its_region_pieces():
    """CALIB4: pcb.query reads the polygon's REGION pieces with a null net; only the POLYGON record carries GND. The
    pours table must name the owner's net (PourNet: polygon record -> its net; piece -> GetState_Polygon owner's net
    first) and count the polygon record itself, so a pour of null-net regions is never dropped."""
    import re
    from pathlib import Path
    src = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbRoutingPathActions.cs").read_text()
    body = re.search(r"static string\? PourNet\(PCB\.IPCB_Primitive p, int polyId\)\n    \{\n(.*?)\n    \}\n", src, re.S).group(1)
    owner = body.index("GetState_Polygon(p)")
    assert body.index("== polyId") < owner < body.rindex("return RoomActions.NetName(p);")
    pours = src[src.index("var poured = "):src.index('result["pours"]')]
    assert "PourNet(p, polyId)" in pours and "CopperNet(" not in pours and "== polyId" in pours
    assert "g.Sum(t => t.Piece)" in pours


def test_board_context_is_read_complete_and_a_cut_one_is_still_refused(tmp_path, monkeypatch):
    """PLANEAUTO1B: `etch copper check --board B` reads the routing context itself (etch_ops.read_complete) and lists
    it as host:B; a reply still cut (over COMPLETE_MAX) is refused like a cut file (ok False, coverage.truncated)."""
    import argparse
    from etch_for_altium import etch_copper_digest_cli, etch_daily, etch_ops
    cp, xp = write(tmp_path, {"GND": [via(5, 5)]}, [])
    seen = []

    def fake(bridge, settings, action, params):
        seen.append((action, params))
        return {"status": "succeeded", "result": {"layers": {"columns": ["name", "kind", "layer_id", "net"], "rows": [
            [TOP, "signal", 1, None], [BOT, "signal", 32, None]]}, "obstacles": {"columns": ["kind"], "rows": [],
            "total": 30000}, "paging": {"truncated": True, "returned": 20000, "total": 30000}}}
    monkeypatch.setattr(etch_ops, "read_complete", fake)
    monkeypatch.setattr(etch_daily, "load_settings", lambda: None)
    args = argparse.Namespace(copper=[cp], context=[], top=5, out=None, board="b.PcbDoc",
                              **{k: None for k in etch_copper_digest_cli.CHECK_OPTIONS})
    rc = etch_copper_digest_cli.check_main(args, lambda: object())
    assert rc == 1 and seen == [("pcb.routing.context", {"path": "b.PcbDoc"})]
    v = copper_check.check_files([cp], host_contexts=[("b.PcbDoc", {"action": "pcb.routing.context", **fake(None, None, "", {})})])
    assert v["ok"] is False and v["coverage"]["truncated"] and v["inputs"]["context"][0]["path"] == "host:b.PcbDoc"


# ---------------------------------------------------------------- PLANECLR1 fixtures (C2 shape)
PLANE_CLEARANCE_REC = ("|RULEKIND=PlaneClearance|NETSCOPE=AnyNet|LAYERKIND=SameLayer|SCOPE1EXPRESSION=All"
                       "|SCOPE2EXPRESSION=All|NAME=PlaneClearance|ENABLED=TRUE|PRIORITY=1|CLEARANCE=7.874mil\r\n")


def _c2_rules(tmp_path, name, record=True, board_rule=False, style=None):
    """calib C1 rules; C2 lacks the board PlaneConnect rule (All, Relief): only PlaneConnect_U1_EP remains.
    ``style``: the board rule's PLANECONNECTSTYLE (CALIB8 D: Direct)."""
    lines = open(CALIB_C1_RUL, "rb").read().split(b"\r\n")
    board = lambda x: b"RULEKIND=PlaneConnect|" in x and b"|NAME=PlaneConnect|" in x
    if not board_rule:
        lines = [x for x in lines if not board(x)]
    elif style:
        lines = [x.replace(b"PLANECONNECTSTYLE=Relief", b"PLANECONNECTSTYLE=" + style.encode()) if board(x) else x
                 for x in lines]
    rul = tmp_path / f"{name}.rul"
    rul.write_bytes(b"\r\n".join(lines) + (PLANE_CLEARANCE_REC.encode("latin-1") if record else b""))
    return str(rul)


def _c2_shaped(tmp_path, v33_x, record=True, board_rule=False, style=None):
    """PLANECONN1 (native C2): GND via (34.85, 18.00) whose Top track stops short of U1.35; a +3V3 through via whose
    plane void (copper r 0.30 + PlaneClearance 0.2 mm) on GND1/GND2 cuts the GND via's land; planes GND1+GND2 = GND."""
    nets = {"GND": [via(34.85, 18.0), tr((34.85, 18.0), (34.85, 17.6)), via(33.0, 15.0), tr((33.0, 15.0), (34.85, 17.2)),
                    via(20.0, 10.0)],
            "+3V3": [via(v33_x, 18.25 if v33_x == 34.10 else 18.0), via(25.0, 30.0)]}
    cp, xp = write(tmp_path, nets, [pad("U1.35", "GND", 34.85, 17.2, size=0.4)], name=f"c2-{v33_x}")
    _ctx_extra(xp, layers={"columns": ["name", "kind", "layer_id", "net"],
                           "rows": [[TOP, "signal", 1, None], ["GND1", "plane", 39, "GND"], ["GND2", "plane", 40, "GND"],
                                    [BOT, "signal", 32, None]]})
    rul = _c2_rules(tmp_path, f"c2-{v33_x}-{record}-{board_rule}-{style}", record, board_rule, style)
    return copper_check.check_files([cp], [xp], top=50, rules=rul, net=["GND"])


# ---------------------------------------------------------------- PLANERULE1: a plane join needs a PlaneConnect rule
@pytest.mark.parametrize("v33_x", [34.10, 34.04])
def test_via_without_a_plane_connect_rule_gets_no_plane_join(tmp_path, v33_x):
    """PLANERULE1 (native CALIB7): C2's only PlaneConnect rule is scoped to the U1 EP vias; a GND via outside it gets
    NO plane join, whatever its gap to a foreign PlaneClearance void (0.1906 or 0.21 mm): its group is UnRoutedNet."""
    v = _c2_shaped(tmp_path, v33_x)
    pc = v["coverage"]["plane_connect"]
    assert pc["source"] == "none" and pc["objects_unruled"] == 3 and "refused" not in pc
    assert pc["unruled"] == ["GND:via@20.000,10.000", "GND:via@33.000,15.000", "GND:via@34.850,18.000"]
    assert "3 with no PlaneConnect rule: not joined to a plane" in pc["summary"]
    assert v["counts"].get("UnRoutedNet") == 2


@pytest.mark.parametrize("style", [None, "Direct"])
def test_rule_covered_via_joins_inside_a_foreign_plane_clearance(tmp_path, style):
    """PLANERULE1 (native CALIB8 A2 Relief / D Direct): under a PlaneConnect rule the via joins at an edge gap of
    0.1906 mm < PlaneClearance 0.2 mm: no UnRoutedNet, no refusal."""
    v = _c2_shaped(tmp_path, 34.10, board_rule=True, style=style)
    pc = v["coverage"]["plane_connect"]
    assert "UnRoutedNet" not in v["counts"] and pc["source"] == "rule" and pc["objects_unruled"] == 0
    assert pc["styles"] == {style or "Relief": 3} and "refused" not in pc


def test_plane_connect_without_a_rules_file_joins_and_says_rules_unknown(tmp_path):
    nets = {"GND": [via(34.85, 18.0), via(20.0, 10.0)], "+3V3": [via(34.10, 18.25)]}
    cp, xp = write(tmp_path, nets, [], name="norules")
    _ctx_extra(xp, layers={"columns": ["name", "kind", "layer_id", "net"],
                           "rows": [[TOP, "signal", 1, None], ["GND1", "plane", 39, "GND"], [BOT, "signal", 32, None]]})
    d = copper_check.check_files([cp], [xp], top=50, net=["GND"])
    assert "UnRoutedNet" not in d["counts"] and d["coverage"]["plane_connect"]["source"] == "assumed"
    assert any(n.startswith("plane connect rules unknown (no rules file)") for n in d["notes"])


# ---------------------------------------------------------------- MSTROWS1: UnRoutedNet rows = ratsnest MST edges
def _c2_gnd():
    """Reduced CALIB9 C2 (S05-b) GND: a main subnet with U1.35, subnet B = C6.1 + track 79 + via 34.85,18.00, A = R1.1
    + tracks 80/81 + via 35.43,20.78, C = U3.2 + track 82 + via 36.60,15.76 (native: 3 UnRoutedNet rows, 4 subnets)."""
    nets = {"GND": [tr((30, 14), (30, 16.75)), tr((30, 16.75), (32.1, 16.75)), tr((32.1, 16.75), (32.925, 16.75)),
                    tr((34.85, 17.5), (34.85, 18.0), w=0.4), via(34.85, 18.0),
                    tr((35.25, 20.2), (35.25, 20.6), w=0.4), tr((35.25, 20.6), (35.43, 20.78), w=0.4), via(35.43, 20.78),
                    tr((36.6, 15.76), (37.2, 15.76), w=0.4), via(36.6, 15.76)]}
    pads = [pad("G1", "GND", 30, 14), pad("G2", "GND", 30, 16.75), pad("U1.35", "GND", 32.925, 16.75, size=0.25),
            pad("C6.1", "GND", 34.82, 17.5, size=0.3), pad("R1.1", "GND", 35.25, 20.2, size=0.4),
            pad("U3.2", "GND", 37.2, 15.76, size=0.4)]
    return nets, pads


def _unrouted(v):
    return [r for r in v["top"] if r["class"] == "UnRoutedNet"]


def test_unrouted_rows_are_the_mst_edges_between_subnets(tmp_path):
    """MSTROWS1: one row per minimum-spanning-tree edge over the subnets (nearest end points: pad/via centres, track
    ends), oriented away from the main subnet: main-B, B-A, B-C as natively, not every island to the main one. The
    island count stays (3 rows, 3 isolated groups); a pad named before a track ending on the same point (U1.35)."""
    nets, pads = _c2_gnd()
    rows = _unrouted(run(tmp_path, nets, pads, top=50))
    assert [r["objects"] for r in rows] == [["U1.35", "C6.1"], ["GND:via@34.850,18.000", "R1.1"],
                                            ["GND:track#3", "GND:via@36.600,15.760"]]
    assert [r["island_objects"] for r in rows] == [3, 4, 3]
    assert rows[0]["island"] == ["C6.1", "GND:track#3", "GND:via@34.850,18.000"]
    assert rows[1]["mst_mm"] == pytest.approx(math.hypot(0.4, 2.2), abs=1e-3)
    assert rows[1]["hint"].startswith("route GND: join R1.1 to GND:via@34.850,18.000")


def test_unrouted_mst_ties_are_deterministic(tmp_path):
    """MSTROWS1: an island equidistant from two main objects names the first one; the same input gives the same rows."""
    nets = {"N": [tr((0, 0), (0, 2))]}
    pads = [pad("M1", "N", 0, 0), pad("M2", "N", 0, 2), pad("X1", "N", 3, 1), pad("Y1", "N", -3, 1)]
    a = _unrouted(run(tmp_path, nets, pads, top=50))
    b = _unrouted(run(tmp_path, nets, pads, top=50))
    assert a == b and [r["objects"] for r in a] == [["M1", "X1"], ["M1", "Y1"]]


def test_renamed_multilayer_pad_reads_as_through_hole(tmp_path):
    """CTXHOLE1: a renamed board shows the Multi-Layer as "MultiLayer" (board S); the reader maps the alias on read, so
    the drilled pad is through-hole (not SMD), joins the top and the bottom track (no UnRoutedNet) and keeps its hole
    for the hole checks."""
    from pathlib import Path
    nets = {"A": [tr((0, 0), (3, 0)), tr((0, 0), (0, -3), layer=BOT)]}
    pads = [_shape_pad("J1.1", "A", 0, 0, size=1.6, layer="MultiLayer", hole=0.8),
            _shape_pad("J1.2", "A", 3, 0), _shape_pad("J1.3", "A", 0, -3, layer=BOT)]
    cp, xp = write(tmp_path, nets, [])
    _ctx_extra(xp, pads={"columns": SHAPE_COLS, "rows": pads})
    assert copper_check.check_files([cp], [xp], top=50)["counts"] == {}
    ctx = copper_check._context([json.loads(Path(xp).read_text())])
    pad = ctx["pads"]["J1.1"]
    assert pad["layer"] == "Multi-Layer" and not pad["smd"] and pad.get("drill")


def test_layer_alias_maps_fixed_names_only():
    """CTXHOLE1: only fixed-layer spellings map; renamed copper layers (L1..L4) keep the names the layers table uses."""
    assert [copper_ir.canonical_layer(n) for n in ("MultiLayer", "Multi Layer", "multi-layer", "Multi-Layer")] == ["Multi-Layer"] * 4
    assert [copper_ir.canonical_layer(n) for n in ("L1", "Top Layer", "Multi_Layer", None)] == ["L1", "Top Layer", "Multi_Layer", None]


def test_routing_context_multilayer_decisions_use_the_layer_id():
    """CTXHOLE1: PadHole and the context layer columns test the Multi-Layer by V6 id, never the board's display name."""
    import re
    from pathlib import Path
    base = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
    src = (base / "PcbRoutingPathActions.cs").read_text()
    body = re.search(r"static object\?\[\] PadHole\(PadRow p\)\n    \{\n(.*?)\n    \}\n", src, re.S).group(1)
    assert "RoomActions.OnMultiLayer(pad)" in body and '"Multi-Layer"' not in body
    assert "RoomActions.LayerName(" not in src and "holeWarnings.Add(" in src
    room = (base / "RoomActions.cs").read_text()
    assert re.search(r'OnMultiLayer\(PCB\.IPCB_Primitive primitive\)\s*\{\s*try \{ return primitive\.Internal_GetState_Layer\(\) == '
                     r'\(int\)AltiumEnum\.Value<PCB\.TV6_Layer>\("eV6_MultiLayer"\)', room)
    assert 'OnMultiLayer(primitive) ? "Multi-Layer" : LayerName(board, primitive)' in room


def test_other_readers_decide_multilayer_by_layer_id():
    """CTXHOLE1B: tuning, topology, routing quality, DFM fix and churn pad capture no longer decide the Multi-Layer from
    the board's display name (a renamed stack calls it e.g. "MultiLayer")."""
    from pathlib import Path
    base = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
    tuning = (base / "PcbTuningActions.cs").read_text()
    assert '(family == "ePadObject" && RoomActions.OnMultiLayer(value))' in tuning
    assert '"ePadObject" && string.Equals(name, "Multi-Layer"' not in tuning
    topology = (base / "PcbTopologyActions.cs").read_text()
    assert "return RoomActions.OnMultiLayer(value) || string.Equals(layer, RoomActions.StackLayerName(" in topology
    quality = (base / "PcbRoutingQualityActions.cs").read_text()
    assert "/ 2.0, RoomActions.ContextLayerName(board, p)));" in quality
    dfm = (base / "PcbDfmFixActions.cs").read_text()
    assert dfm.count("Layers(RoomActions.ContextLayerName(board, p))") == 3 and "Layers(RoomActions.LayerName(" not in dfm
    state = (base / "DesignPcbStateActions.cs").read_text()
    assert "new DesignChurnCore.PadArea(key, net, RoomActions.ContextLayerName(board, primitive)" in state


# ---------------------------------------------------------------- POURSTALE1: pour poured under an older rule
def _ring(cx, cy, r, n=64, hole=True):
    """A poured hole as the host lists it: arc vertices on the true circle."""
    return {"hole": hole, "points": [[cx + r * math.cos(2 * math.pi * k / n), cy + r * math.sin(2 * math.pi * k / n)]
                                     for k in range(n)]}


def _stale_case(tmp_path, hole_r, name, **blocks):
    cp, xp = write(tmp_path, {"S": [via(10, 10)], "GND": [via(3, 3)]}, [], name=name)
    _ctx_extra(xp, pours={"columns": ["net", "layer", "pieces", "shapes"],
                          "rows": [["GND", BOT, 1, [[_sq(0, 0, 20, 20), _ring(10, 10, hole_r)]]]]}, **blocks)
    out = tmp_path / f"{name}-rows.json"
    v = copper_check.check_files([cp], [xp], top=50, out=str(out))
    return v, [r for r in json.loads(out.read_text())["rows"] if r["class"] == "StalePour"]


def test_pour_hole_closer_than_the_rule_is_one_advisory_stale_pour_row(tmp_path):
    """POURSTALE1 (CALIB16 B: native Clearance-Poly rows vanish on repour): a GND pour hole 0.4 mm around an S via
    (radius 0.3) leaves 0.1 < 0.15 mm: ONE StalePour row, never blocking, never a Clearance row; hint says repour."""
    v, rows = _stale_case(tmp_path, 0.4, "stale")
    assert v["counts"].get("StalePour") == 1 and "Clearance" not in v["counts"] and len(rows) == 1
    assert v["non_blocking"].get("StalePour") == 1 and all(r["class"] != "StalePour" for r in v["top"])
    row = rows[0]
    assert row["blocking"] is False and row["pour"] == f"GND pour on {BOT}" and row["layer"] == BOT
    assert row["objects"][1].startswith("S:via") and row["measured_mm"] == pytest.approx(0.1, abs=1e-3)
    assert row["required_mm"] == pytest.approx(0.15) and row["hint"].startswith(f"repour GND pour on {BOT}")
    assert v["coverage"]["stale_pour"]["advisory"] == 1 and v["coverage"]["stale_pour"]["pours_judged"] == 1


def test_ctxfix1_unplated_zero_size_hole_is_no_copper(tmp_path):
    """CTXFIX1 R1 (CTXDRC1 native S: no row for X600.SH#1 / free.#2): an unplated, no-net hole with pad size 0 is
    no copper object: no ShortCircuit/Clearance row against the shield pad it sits in. A plated twin (a no-net land) still shorts (MIXGAPS1)."""
    def rows(plated, name):
        nets = clean_nets(); nets["A"] = nets["A"] + [via(20.9, 0)]
        free = hpad("free.#2", None, 10.25, 11.27, size=0, hole=1.7); free[12] = plated
        sh = hpad("X600.SH#1", "SH", 10, 10, size=2.9, hole=None, layer=TOP); sh[8] = "rect"
        free1 = hpad("free.#1", None, 20, 0, size=0, hole=1.7); free1[12] = plated
        cp, xp = write(tmp_path, nets, CLEAN_PADS, name=name)
        _ctx_extra(xp, pads={"columns": HOLE_COLS, "rows": [hpad(r[0], r[1], r[2], r[3], hole=None, layer=TOP)
                                                             for r in CLEAN_PADS] + [sh, free, free1]})
        v = copper_check.check_files([cp], [xp], top=100)
        return {(r["class"], tuple(sorted(r["objects"]))) for r in v["top"] if any("free" in o for o in r["objects"])}
    got = rows(False, "npth")
    assert not [k for k in got if k[0] in ("ShortCircuit", "Clearance")]
    assert ("ShortCircuit", ("X600.SH#1", "free.#2")) in rows(True, "land")


def test_pour_hole_at_the_rule_or_clearance_disabled_has_no_stale_pour(tmp_path):
    v, rows = _stale_case(tmp_path, 0.5, "fresh")
    assert rows == [] and "StalePour" not in v["counts"] and v["coverage"]["stale_pour"]["advisory"] == 0
    v, rows = _stale_case(tmp_path, 0.4, "off", rule_enabled={"Clearance": False})
    assert rows == [] and "stale_pour" not in v["coverage"]


def _tangent_disc(cx, cy, r, n=32):
    """A poured disc as the host lists a pour inside an arc's bend: edges TANGENT to the true circle, vertices
    r / cos(pi / n) out (CALIB10 H SWCLK arc#6: edges 150.000 um from the centre, vertices up to 150.78 um)."""
    rv = r / math.cos(math.pi / n)
    return {"hole": False, "points": [[cx + rv * math.cos(2 * math.pi * (k + 0.3) / n),
                                       cy + rv * math.sin(2 * math.pi * (k + 0.3) / n)] for k in range(n)]}


def _arc_stale_case(tmp_path, pour_r, name, arc_approx_nm=None):
    arc = {"kind": "arc", "layer": BOT, "width_nm": round(0.2 * MM), "center_nm": _p(10, 10), "radius_nm": 4 * MM // 10,
           "start_angle_udeg": 180_000_000, "end_angle_udeg": 225_000_000}
    cp, xp = write(tmp_path, {"S": [arc], "GND": [via(3, 3)]}, [], name=name)
    cols, row = ["net", "layer", "pieces", "shapes"], ["GND", BOT, 1, [[_tangent_disc(10, 10, pour_r)]]]
    if arc_approx_nm is not None:  # POURSTALE1D: the pour's own Arc Approximation column
        cols, row = cols + ["arc_approximation_nm"], row + [arc_approx_nm]
    _ctx_extra(xp, pours={"columns": cols, "rows": [row]})
    out = tmp_path / f"{name}-rows.json"
    v = copper_check.check_files([cp], [xp], top=50, out=str(out))
    return v, [r for r in json.loads(out.read_text())["rows"] if r["class"] == "StalePour"]


def test_pour_inside_an_arc_bend_is_measured_to_its_true_outline(tmp_path):
    """POURSTALE1C (POURSTALE1B false positive on 25 of 28 fixtures): a pour on an arc's concave side is listed with
    tangent edges whose vertices stand ~0.7 um into the clearance; native measures the true outline (5.906 mil).
    Poured at the rule: no row; poured 2 um closer: one StalePour row measured to the true arc (0.148 mm)."""
    v, rows = _arc_stale_case(tmp_path, 0.15, "arc-fresh")
    assert rows == [] and "StalePour" not in v["counts"]
    v, rows = _arc_stale_case(tmp_path, 0.152, "arc-stale")
    assert len(rows) == 1 and rows[0]["objects"][1].startswith("S:arc#")
    assert rows[0]["measured_mm"] == pytest.approx(0.148, abs=2e-4)
    assert rows[0]["arc_approx_nm"] == 12_700 and rows[0]["arc_approx_source"].startswith("default 12.7 um")


def test_stale_pour_uses_the_pours_own_arc_approximation(tmp_path):
    """POURSTALE1D (POURSTALE1C Flag 2 ruling): the centre-side vertex allowance is the pour's own Arc Approximation
    when the context lists arc_approximation_nm (source stated in the row); 12.7 um only as the fallback. A pour at
    the rule whose tangent vertices stand ~0.7 um out: allowance 12.7 um (listed) -> clean; allowance 0.1 um
    (listed) -> the vertices are measured as they are -> one StalePour row naming the context source."""
    v, rows = _arc_stale_case(tmp_path, 0.15, "arc-own-default", arc_approx_nm=12_700)
    assert rows == [] and "StalePour" not in v["counts"]
    v, rows = _arc_stale_case(tmp_path, 0.15, "arc-own-fine", arc_approx_nm=100)
    assert len(rows) == 1 and rows[0]["arc_approx_nm"] == 100
    assert rows[0]["arc_approx_source"] == "pour arc_approximation_nm (context)"
    assert rows[0]["measured_mm"] < 0.15 - 0.000254
    v, rows = _arc_stale_case(tmp_path, 0.152, "arc-own-null", arc_approx_nm=0)  # 0/absent -> fallback
    assert len(rows) == 1 and rows[0]["arc_approx_nm"] == 12_700


# ---------------------------------------------------------------- PADGEOM1: rotated pads as their own shape + pour join by area
def _rot_pad(ref, net, x, y, box, rot, own=None, corner=None):
    """A pads-block row as the routing context writes it: size_x/size_y = the board-axis box; 1.1.0 adds the own size."""
    row = [ref, net, x, y, TOP, box[0], box[1], rot, "rect", None, None, None, None, None, corner, None]
    return row + ([own[0], own[1]] if own else [])


_ROT_COLS = ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape", "hole_mm", "hole_width_mm",
             "hole_rotation_deg", "plated", "hole_shape", "corner_radius_mm", "layers"]


def _rot_case(tmp_path, nets, rows, own_cols=False, name="rot"):
    cp, xp = write(tmp_path, nets, [], name=name)
    _ctx_extra(xp, pads={"columns": _ROT_COLS + (["pad_size_x", "pad_size_y"] if own_cols else []), "rows": rows})
    return copper_check.check_files([cp], [xp], top=50)


def test_rotated_pad_is_its_own_shape_not_its_box(tmp_path):
    """PADGEOM1 (CALIB19 Flag 2: 74 offline ShortCircuit FPs, all at non-orthogonal pad rotations): size_x/size_y are
    the rotated pad's board-axis box (R514.2 rot 70 3.3242 x 3.9816 = a 3.40 x 2.30 pad; X600.2 rot 315). A track
    inside the box corner but clear of the pad is no short; a track through the pad still is."""
    corner = {"N": [tr((0.55, 0.65), (3, 0.65), w=0.1)]}
    for own_cols, rows in ((False, [_rot_pad("P1.1", "P", 0, 0, (1.4142, 1.4142), 45)]),
                           (True, [_rot_pad("P1.1", "P", 0, 0, (1.4142, 1.4142), 45, own=(1.0, 1.0))])):
        v = _rot_case(tmp_path, corner, rows, own_cols, name=f"c{own_cols}")
        assert "ShortCircuit" not in v["counts"] and "Clearance" not in v["counts"], v["counts"]
    through = _rot_case(tmp_path, {"N": [tr((0.3, 0), (3, 0), w=0.1)]},
                        [_rot_pad("P1.1", "P", 0, 0, (1.4142, 1.4142), 45)], name="through")
    assert through["counts"].get("ShortCircuit") == 1
    # R514.2 (rot 70): solved own size 3.40 x 2.30; a track 0.2 mm off the box corner region is clear of the pad
    box = (3.3242, 3.9816)
    assert copper_check._own_size(round(box[0] * MM), round(box[1] * MM), 70, "rect") == pytest.approx(
        (3.4 * MM, 2.3 * MM), abs=0.01 * MM)
    r514 = _rot_case(tmp_path, {"N": [tr((1.55, 1.9), (4, 1.9), w=0.1)]}, [_rot_pad("R514.2", "P", 0, 0, box, 70)],
                     name="r514")
    assert "ShortCircuit" not in r514["counts"]


def test_rotated_pad_pair_at_225_deg_is_not_a_short(tmp_path):
    """PADGEOM1: ANT300.1/.2 (rot 225, box 1.0253 = a 0.725 mm square pad) 0.95 mm apart along their diagonal: the
    boxes overlap (offline ShortCircuit), the pads keep 0.225 mm."""
    rows = [_rot_pad("ANT300.1", "A", -6.5455, 33.7828, (1.0253, 1.0253), 225, corner=0.065),
            _rot_pad("ANT300.2", "GND", -7.2172, 34.4545, (1.0253, 1.0253), 225)]
    far = {"Z": [tr((50, 50), (51, 50))]}
    v = _rot_case(tmp_path, far, rows)
    assert "ShortCircuit" not in v["counts"] and "Clearance" not in v["counts"], v["counts"]
    near = [r[:5] + [1.0253 * 1.5, 1.0253 * 1.5] + r[7:] for r in rows]  # 1.5x the pads: they overlap
    assert _rot_case(tmp_path, far, near, name="near")["counts"].get("ShortCircuit") == 1


def _spoke_case(tmp_path, reach, name):
    """FINEPULLX2 (GND X3.SH2-C10.1): sharp SMD rect U1.2 (0.6 mm at 12,12) reached by its Top pour piece only as a
    0.12 mm spoke ending at x = reach (pad edge 11.7); the GND vias sit in the piece."""
    ring = [[0, 0], [10, 0], [10, 11.94], [reach, 11.94], [reach, 12.06], [0, 12.06]]
    cp, xp = write(tmp_path, {"GND": [via(5, 5), via(9, 9), tr((12, 12), (14, 12))]}, [pad("U1.2", "GND", 12, 12)],
                   name=name)
    _ctx_extra(xp, pours={"columns": ["net", "layer", "pieces", "shapes"],
                          "rows": [["GND", TOP, 1, [[{"hole": False, "points": ring}]]]]})
    return copper_check.check_files([cp], [xp], top=50)


def test_pad_joins_a_pour_piece_by_area_not_centre(tmp_path):
    """PADGEOM1 (POURJOIN by area): a pad joins a poured piece its copper touches (a thermal spoke at its edge), not
    only a piece covering its centre point; a spoke stopping 50 um short does not join."""
    assert "UnRoutedNet" not in _spoke_case(tmp_path, 11.7, "spoke")["counts"]
    assert _spoke_case(tmp_path, 11.65, "short")["counts"].get("UnRoutedNet") == 1


def _poly_sides(pad):
    pts = pad["core"][1]
    return tuple(round(math.dist(pts[i], pts[i + 1])) for i in (0, 1))


def test_own_size_columns_1_2_0_win_over_the_box_iu_first(tmp_path):
    """PADGEOM1B: routing.context 1.2.0 writes the pad's own size (pad_size_x/_y + exact _iu twins; per-layer
    entries append [.., own_x, own_y], layers_iu entries [.., own_x_iu, own_y_iu]). A 1.2 x 0.8 pad at 45 deg has a
    square box (1.4142) that the box solver reads as a 1.0 square; the own size columns give the true pad, the IU
    twin wins over the 4-decimal mm column (472440 IU * 2.54 = 1199998 nm, mm 1.2)."""
    cols = _ROT_COLS + ["pad_size_x", "pad_size_y", "pad_size_x_iu", "pad_size_y_iu", "layers_iu"]
    row = ["P1.1", "P", 0, 0, TOP, 1.4142, 1.4142, 45, "rect", None, None, None, None, None, None,
           [[BOT, 1.4142, 1.4142, "rect", None, False, 1.0, 0.6]], 1.2, 0.8, 472440, 314961,
           [[556770, 556770, None, 393701, 236220]]]
    ctx = copper_check._context([{"iu_nm": 2.54, "pads": {"columns": cols, "rows": [row]}}])
    assert _poly_sides(ctx["pads"]["P1.1"]) == (1199998, 799998)  # whole-IU halves (u-r1128)
    assert _poly_sides(ctx["pads"][f"P1.1@{BOT}"]) == (999998, 599999)
    old = copper_check._context([{"pads": {"columns": cols[:-5], "rows": [row[:16]]}}])  # 1.0.0: box solved
    assert _poly_sides(old["pads"]["P1.1"]) == pytest.approx((1_000_000, 1_000_000), abs=20)
    # a track 0.44 mm off the centre on the short axis: inside the solved square, clear of the 1.2 x 0.8 pad
    near = {"N": [tr((-0.3182, 0.3182), (-1, 1), w=0.02)]}
    assert _rot_case(tmp_path, near, [_rot_pad("P1.1", "P", 0, 0, (1.4142, 1.4142), 45)], name="sq")[
        "counts"].get("ShortCircuit") == 1
    own = _rot_case(tmp_path, near, [_rot_pad("P1.1", "P", 0, 0, (1.4142, 1.4142), 45, own=(1.2, 0.8))], True, "own")
    assert "ShortCircuit" not in own["counts"], own["counts"]
# ORIGIN1: pcb.routing.context is in the board frame (pads minus board_origin_nm), a members pull is absolute nm.
ORIGIN = (247.04, 116.16)


def _shift(nets, dx, dy):
    def mv(m):
        m = dict(m)
        for k in ("start_nm", "end_nm", "at_nm", "center_nm"):
            if k in m:
                m[k] = [m[k][0] + round(dx * MM), m[k][1] + round(dy * MM)]
        return m
    return {n: [mv(m) for m in ms] for n, ms in nets.items()}


def _origin_ctx(tmp_path, nets, pads, origin=ORIGIN, frame="board", name="o"):
    cp, xp = write(tmp_path, _shift(nets, *(origin or ORIGIN)), pads, name=name)
    ctx = json.loads(open(xp).read())
    if frame is not None:
        ctx["frame"] = frame
    if origin is not None:
        ctx["board_origin_nm"] = [round(origin[0] * MM), round(origin[1] * MM)]
    open(xp, "w").write(json.dumps(ctx))
    return cp, xp


def test_offset_origin_board_reads_pull_in_the_board_frame(tmp_path):
    cp, xp = _origin_ctx(tmp_path, clean_nets(), CLEAN_PADS)
    v = copper_check.check_files([cp], [xp])
    assert v["counts"] == {} and v["ok"] is True
    assert v["frame"] == "board" and v["board_origin_mm"] == [247.04, 116.16]


def test_offset_origin_rows_are_in_the_board_frame(tmp_path):
    nets = clean_nets()
    nets["B"] = [tr((0, 2), (5, 2)), tr((2.5, 2), (2.5, 0.25))]  # B reaches 0.15 mm toward A: Clearance at x 2.5
    cp, xp = _origin_ctx(tmp_path, nets, CLEAN_PADS)
    v = copper_check.check_files([cp], [xp], top=20)
    rows = [r for r in v["top"] if r["class"] in ("Clearance", "ShortCircuit")]
    assert rows and all(0 <= r["at_mm"][0] <= 5 and -1 <= r["at_mm"][1] <= 3 for r in rows)
    assert "UnRoutedNet" not in v["counts"]


def test_board_frame_context_without_origin_is_refused(tmp_path):
    cp, xp = _origin_ctx(tmp_path, clean_nets(), CLEAN_PADS, origin=None)
    with pytest.raises(copper_check.CopperCheckError) as exc:
        copper_check.check_files([cp], [xp])
    assert exc.value.code == "COPPER_FRAME_UNKNOWN"


def test_contexts_with_two_origins_are_refused(tmp_path):
    cp, xp = _origin_ctx(tmp_path, clean_nets(), CLEAN_PADS)
    _, xp2 = _origin_ctx(tmp_path, clean_nets(), CLEAN_PADS, origin=(10, 10), name="o2")
    with pytest.raises(copper_check.CopperCheckError) as exc:
        copper_check.check_files([cp], [xp, xp2])
    assert exc.value.code == "COPPER_FRAME_MISMATCH"


def test_no_context_reply_states_the_absolute_frame(tmp_path):
    cp, _ = write(tmp_path, clean_nets(), CLEAN_PADS)
    v = copper_check.check_files([cp], [])
    assert v["frame"] == "absolute" and "board_origin_mm" not in v


def _shorts(tmp_path, nets, pads, grid=10):
    cp, xp = write(tmp_path, nets, pads, grid=grid)
    return [r for r in copper_check.check_files([cp], [xp], top=50)["top"] if r["class"] == "ShortCircuit"]


@pytest.mark.parametrize("layer, shorts", [(ML, 1), (TOP, 0)])
def test_no_net_multilayer_pad_shorts_the_netted_pad_it_overlaps(tmp_path, layer, shorts):
    """MIXGAPS1B (CALIB17B live, MixSig4L X3 NP pads over C10/C11/R6/U3): a no-net Multi-Layer pad shorts every
    netted pad its copper overlaps (native "Pad on MultiLayer And Pad on TopLayer"); a no-net SMD pad does not."""
    pads = CLEAN_PADS + [pad("C1.1", "A", 2.5, 1.0, size=0.3), pad("X3.NP", None, 2.5, 1.0, size=0.5, layer=layer)]
    rows = _shorts(tmp_path, clean_nets(), pads)
    assert len(rows) == shorts
    if shorts:
        assert sorted(rows[0]["objects"]) == ["C1.1", "X3.NP"] and rows[0]["nets"] == ["A"]


@pytest.mark.parametrize("dy_nm, grid, short, limited", [(2, 1, False, False), (0, 1, True, False),
                                                          (2, 10, True, True), (-50, 10, True, False)])
def test_short_gap_in_whole_internal_units_and_grid_limited_rows(tmp_path, dy_nm, grid, short, limited):
    """MIXGAPS1B (CALIB17B live LEDG_A/R6.2, main ruling): a short is a gap <= 0 whole internal units (2.54 nm): +2 nm
    is no short on a 1 nm pull; on a coarser pull a gap under one pull step stays a short marked grid_limited."""
    nets = clean_nets()
    y = (200_000 + dy_nm) / MM
    nets["B"] += [tr((1, y), (4, y))]
    rows = _shorts(tmp_path, nets, CLEAN_PADS, grid=grid)
    assert len(rows) == int(short)
    if short:
        assert rows[0].get("grid_limited", False) is limited and rows[0].get("grid_nm") == (grid if limited else None)


def test_via_via_mask_sliver_is_one_multilayer_row_per_pair(tmp_path):
    """MIXGAPS1B (CALIB17B live, MixSig4L X ETH_CS/LED_N): a via-via sliver is ONE native row (MultiLayer vs
    MultiLayer), not one per mask side."""
    nets = clean_nets()
    nets["A"] += [via(2.5, 0)]
    nets["B"] += [via(2.5, 0.9)]
    cp, xp = write(tmp_path, nets, CLEAN_PADS)
    res = copper_check.check([json.load(open(cp))], [json.load(open(xp))])
    rows = [r for r in res["rows"] if r["class"] == "MinimumSolderMaskSliver"]
    assert len(rows) == 1 and rows[0]["layer"] == "Multi-Layer" and rows[0]["measured_mm"] == pytest.approx(0.2)


def test_track_end_touching_no_own_net_copper_is_a_net_antennae_row(tmp_path):
    """MIXGAPS1B (CALIB17B live, MixSig4L X +3V3): a track starting on a via whose far end touches nothing of its net
    is a NetAntennae row (the via is not: a track ends in it); tracks ending on pads give none."""
    nets = clean_nets()
    nets["A"] += [via(1, 1), tr((1, 1), (2, 1)), tr((0, 0), (1, 1))]  # VIAANT1: via has 2 contacts
    ant, cov = _ant_rows(tmp_path, nets)
    assert [(r["objects"], r["end"]) for r in ant] == [(["A:track#2"], "free")]
    assert cov["tracks_flagged"] == 1 and cov["vias_flagged"] == 0 and "free end" in ant[0]["hint"]
    assert _ant_rows(tmp_path, clean_nets())[0] == []


def test_track_ending_just_outside_a_via_is_no_neck_row(tmp_path):
    """MIXGAPS1B (CALIB17B live, MixSig4L X 7 rows, native 0): a track whose END cap overlaps a via (nearest point =
    its end, e.g. 0.403 mm from a 0.6 mm via) is no Width neck; the same chord mid-track (VIAROWS1 V) still is."""
    width, _, _ = _side_via(tmp_path, 0, _width_rule(tmp_path), extra=[tr((0, 0), (2.11, 0)), tr((2.5, 0), (5, 0))])
    assert width == []


@pytest.mark.parametrize("shapes,rows", [([[_sq(1.8, 0.8, 2.5, 1.5)]], 0), ([[_sq(3, 3, 4, 4)]], 1), (None, 1), (..., 1)],
                         ids=["known-covers", "known-elsewhere", "unknown-null", "no-shapes-column"])
def test_track_end_in_a_known_own_net_pour_only_ends_the_antenna(tmp_path, shapes, rows):
    """MIXGAPS1C (main ruling on MIXGAPS1B Flag 2): an own-net pour on the track's layer ends a free track end only
    where its KNOWN poured geometry covers the end; unknown shapes (null / older context) keep the row."""
    nets = clean_nets()
    nets["A"] += [via(1, 1), tr((1, 1), (2, 1)), tr((0, 0), (1, 1))]  # VIAANT1: via has 2 contacts
    cp, xp = write(tmp_path, nets, CLEAN_PADS)
    cols = ["net", "layer", "pieces"] + ([] if shapes is ... else ["shapes"])
    _ctx_extra(xp, pours={"columns": cols, "rows": [["A", TOP, 1] + ([] if shapes is ... else [shapes])]})
    v = copper_check.check_files([cp], [xp], top=50, rules=_antennae(tmp_path))
    ant = [(r["objects"], r.get("end")) for r in v["top"] if r["class"] == "NetAntennae"]
    assert ant == [(["A:track#2"], "free")] * rows


def test_dangling_via_touched_only_by_a_track_end_is_an_antenna_not_a_neck(tmp_path):
    """MIXGAPS1C (main ruling on MIXGAPS1B Flag 3, side effect kept; no native case yet): a via whose only contact is
    a track END cap overlapping it (end 0.39 mm from a 0.6 mm via) gives no Width neck row; the via itself is still
    a NetAntennae row (no centreline end inside it)."""
    width, ant, _ = _side_via(tmp_path, 0, _width_rule(tmp_path, antennae=True),
                              extra=[tr((0, 0), (2.11, 0))])
    assert width == [] and [r["objects"] for r in ant] == [["A:via@2.500,0.000"]]


def _one_contact_nets(*extra):
    """VIAEND1 cases (live, par8 DRC 4f2350ea): pad A1 -> track -> via at (0,-2), the track ENDS at the via centre."""
    return {"A": [tr((0, 0), (5, 0)), tr((0, 0), (0, -2)), via(0, -2), *extra], "B": [tr((0, 2), (5, 2))]}


def test_via_whose_only_contact_is_a_track_end_is_a_net_antennae_row(tmp_path):
    """VIAANT1 (VIAEND1 case a live: native NetAntennae on the via, offline had DanglingVia only): a via with exactly
    one copper contact and no own-net pour/plane is a blocking NetAntennae row at the via centre (contacts=1)."""
    ant, cov = _ant_rows(tmp_path, _one_contact_nets())
    assert [r["objects"] for r in ant] == [["A:via@0.000,-2.000"]] and ant[0]["contacts"] == 1
    assert "only 1 contact" in ant[0]["hint"] and cov["vias_flagged"] == 1 and cov["vias_one_contact"] == 1


@pytest.mark.parametrize("extra", [
    [dict(tr((-1, -2), (1, -2)), owner="polygon")],  # case b: via in its own pour
    [tr((0, -2), (5, 0))],                           # case d: via between two track ends
    [via(0, -2.4, d=0.3, h=0.15)],                   # a 2nd own-net via touching it is a 2nd contact
])
def test_via_with_one_track_end_plus_pour_or_second_contact_has_no_row(tmp_path, extra):
    """VIAEND1 cases b and d (live: no via row): a pour contact or a 2nd copper contact keeps the via silent."""
    ant, cov = _ant_rows(tmp_path, _one_contact_nets(*extra))
    assert "A:via@0.000,-2.000" not in [o for r in ant for o in r["objects"]] and cov["vias_one_contact"] == 0


def test_one_contact_via_at_a_main_island_ratsnest_end_keeps_its_row(tmp_path):
    """VIAANT1B (VIAEND3B case b live: SWDIO_X via is an UnRoutedNet end AND a native NetAntennae): a one-contact via
    in the MAIN island keeps its row although the ratsnest ends at it (island variant shipped)."""
    nets = clean_nets()
    nets["A"] = [tr((0, 0), (4, 0)), via(4, 0)]
    ant, cov = _ant_rows(tmp_path, nets)
    assert [r["objects"] for r in ant] == [["A:via@4.000,0.000"]] and ant[0]["contacts"] == 1
    assert cov["one_contact_unrouted"]["variant"] == "island"
    assert (cov["one_contact_unrouted"]["endpoint"], cov["one_contact_unrouted"]["island"]) == (1, 0)


def _island_via_nets():
    """CALIB9A/MSTENDS1 C2 shape: pad A2 -> track -> via form a side island; the main island (A1 + 3 tracks) is larger."""
    return {"A": [tr((0, 0), (0, -1)), tr((0, -1), (1, -1)), tr((1, -1), (1, -1.5)), tr((5, 0), (5, -2)), via(5, -2)],
            "B": [tr((0, 2), (5, 2))]}


def test_one_contact_via_in_a_side_island_has_no_row(tmp_path):
    """VIAANT1B (C2 GND via@36.600,15.760, native silent): a one-contact via in a non-main island gets no row."""
    ant, cov = _ant_rows(tmp_path, _island_via_nets())
    assert "A:via@5.000,-2.000" not in [o for r in ant for o in r["objects"]] and cov["vias_one_contact"] == 0
    assert cov["one_contact_unrouted"]["island"] == 1


def test_one_contact_via_endpoint_variant_drops_a_ratsnest_end(tmp_path, monkeypatch):
    """VIAANT1B endpoint variant (behind VIA_ANT_UNROUTED, not shipped): a ratsnest end loses its row."""
    monkeypatch.setattr(copper_check, "VIA_ANT_UNROUTED", "endpoint")
    nets = clean_nets()
    nets["A"] = [tr((0, 0), (4, 0)), via(4, 0)]
    ant, _ = _ant_rows(tmp_path, nets)
    assert "A:via@4.000,0.000" not in [o for r in ant for o in r["objects"]]


@pytest.mark.parametrize("ends, dangling", [(1, True), (2, True), (3, False)])
def test_via_junction_of_track_ends_on_one_layer_is_no_dangling_via(tmp_path, ends, dangling):
    """VIAEND3B (live, LED_R 29.75,9.322 / USB_D_P 34.786,15.75: 3 Top track ends, native silent): a via where 2+
    own-net tracks end is no DanglingVia even on one layer; 1 or 2 track ends on one layer still are (advisory)."""
    nets = clean_nets()
    nets["A"] += [via(2.5, -1)] + [tr((2.5, -1), e) for e in [(2.5, 0), (4, -1), (1, -1)][:ends]]
    v = run(tmp_path, nets, CLEAN_PADS, top=50)
    assert v["counts"].get("DanglingVia", 0) == int(dangling)  # advisory: counted, never in top


def test_routed_one_contact_via_is_no_ratsnest_end(tmp_path):
    """VIAANT1B: VIAEND1 case a (net routed pad to pad) has no UnRoutedNet end at the via: still a row."""
    ant, cov = _ant_rows(tmp_path, _one_contact_nets())
    assert [r["objects"] for r in ant] == [["A:via@0.000,-2.000"]]
    assert (cov["one_contact_unrouted"]["endpoint"], cov["one_contact_unrouted"]["island"]) == (0, 0)


@pytest.mark.parametrize("case", ["e", "f", "g1", "g2"])
def test_viaend2_cases_match_native_net_antennae(tmp_path, case):
    """VIAEND2 (live par8, DRC 6d4e3e4f, ruling main 17:20): contact = track end, track body or rim overlap; exactly
    one contact and no pour = NetAntennae on the via; contacts on two layers = no via row.
    e: via on a routed track body = via row; f: end cap overlaps the rim only (end 0.38 mm off, w 0.25) = via row;
    g1: one Top end, nothing on Bottom = via row (contacts=1); g2: Top end + free Bottom stub = stub row only."""
    v = "A:via@0.000,-2.000"
    if case == "e":
        nets, v = clean_nets(), "A:via@2.500,0.000"
        nets["A"].append(via(2.5, 0))
    elif case == "f":
        nets = {"A": [tr((0, 0), (5, 0)), tr((0, 0), (0, -1.62), w=0.25), via(0, -2)], "B": [tr((0, 2), (5, 2))]}
    elif case == "g1":
        nets = _one_contact_nets()
    else:
        nets = _one_contact_nets(tr((0, -2), (2, -2), layer=BOT))
    ant, cov = _ant_rows(tmp_path, nets)
    got = sorted(o for r in ant for o in r["objects"])
    if case == "g2":
        assert v not in got and [(r["objects"], r.get("end")) for r in ant] == [(["A:track#3"], "free")]
    else:
        assert got == [v] and ant[0].get("contacts") == (1 if case == "g1" else None)


def test_via_with_no_contact_keeps_its_row(tmp_path):
    """VIAEND1 case c (live: NetAntennae + UnRoutedNet): unchanged, a row without contacts=1."""
    nets = clean_nets()
    nets["A"] += [via(2.5, -2)]
    ant, cov = _ant_rows(tmp_path, nets)
    assert [r["objects"] for r in ant] == [["A:via@2.500,-2.000"]] and "contacts" not in ant[0]
    assert cov["vias_one_contact"] == 0


# ---------------------------------------------------------------- SPLITPLANE1: split plane regions join per region
def _rect(l, b, r, t):
    return [[l, b], [r, b], [r, t], [l, t]]


def _split_board(tmp_path, name, splits=True):
    """SPLITPLANE1 (native CALIB18B, EtchBga6 B): plane layer P2 (layer net +3V3) with a +1V0 split; the +1V0 via and
    the +1V0 TH pad X1.3 (no tracks) both sit in the split; GND TH pad X1.4 inside the split overlaps the via (short);
    one +3V3 via in the split, one in the +3V3 remainder."""
    nets = {"+1V0": [via(35.0, 20.0)], "+3V3": [via(34.0, 25.0), via(10.0, 10.0)]}
    pads = [pad("X1.3", "+1V0", 37.0, 20.0, size=0.8, layer="Multi-Layer"),
            pad("X1.4", "GND", 35.5, 20.0, size=0.8, layer="Multi-Layer"),
            pad("X1.5", "GND", 10.0, 40.0, size=0.8, layer="Multi-Layer")]
    cp, xp = write(tmp_path, nets, pads, name=name)
    extra = {"layers": {"columns": ["name", "kind", "layer_id", "net"],
                        "rows": [[TOP, "signal", 1, None], ["P2", "plane", 40, "+3V3"], [BOT, "signal", 32, None]]}}
    if splits:
        extra["splits"] = {"columns": ["net", "layer", "points"],
                           "rows": [["+3V3", "P2", _rect(0, 0, 50, 50)], ["+1V0", "P2", _rect(30, 10, 40, 30)]]}
    _ctx_extra(xp, **extra)
    return cp, xp


def _sp_unrouted(d, net):
    return [r for r in d["top"] if r["class"] == "UnRoutedNet" and r["nets"] == [net]]


def test_split_plane_joins_its_net_inside_the_region(tmp_path):
    """SPLITPLANE1: the +1V0 via and X1.3 join through the +1V0 split (no UnRoutedNet); without split data (whole-layer
    net +3V3) they stay apart, as offline did before (CALIB18 B FP)."""
    d = copper_check.check_files(*map(lambda x: [x], _split_board(tmp_path, "sp")), top=50)
    assert not _sp_unrouted(d, "+1V0")
    old = copper_check.check_files(*map(lambda x: [x], _split_board(tmp_path, "sp0", splits=False)), top=50)
    assert len(_sp_unrouted(old, "+1V0")) == 1


def test_split_plane_cuts_the_layer_net_out_of_the_region(tmp_path):
    """SPLITPLANE1: a +3V3 via inside the +1V0 split is not on the +3V3 plane there; GND pads in the split never join."""
    d = copper_check.check_files(*map(lambda x: [x], _split_board(tmp_path, "sp")), top=50)
    assert len(_sp_unrouted(d, "+3V3")) == 1
    old = copper_check.check_files(*map(lambda x: [x], _split_board(tmp_path, "sp0", splits=False)), top=50)
    assert not _sp_unrouted(old, "+3V3")
    assert d["plane_nets"]["+1V0"] == "split P2" and "split P2" in d["plane_nets"]["+3V3"]


def test_via_shorted_to_another_nets_pad_keeps_its_own_net(tmp_path):
    """SPLITPLANE1 (native CALIB18B): the +1V0 via overlapping GND X1.4 is a ShortCircuit (+ Clearance) only: it stays a
    +1V0 node (joined to X1.3 by the split), GND gets no edge from it (X1.4 and X1.5 stay apart: GND has no plane)."""
    d = copper_check.check_files(*map(lambda x: [x], _split_board(tmp_path, "sp")), top=50)
    shorts = [r for r in d["top"] if r["class"] == "ShortCircuit"]
    assert len(shorts) == 1 and sorted(shorts[0]["nets"]) == ["+1V0", "GND"]
    assert not _sp_unrouted(d, "+1V0") and len(_sp_unrouted(d, "GND")) == 1


@pytest.mark.parametrize("style,joined", [("Relief", True), ("Direct", True), ("NoConnect", False)])
def test_split_plane_respects_the_plane_connect_style(tmp_path, style, joined):
    """SPLITPLANE1: under a PlaneConnect rule only Direct/Relief join a split region; NoConnect leaves both apart."""
    cp, xp = _split_board(tmp_path, f"sp-{style}")
    rul = _c2_rules(tmp_path, f"sp-{style}", board_rule=True, style=style)
    d = copper_check.check_files([cp], [xp], top=50, rules=rul, net=["+1V0"])
    assert bool(_sp_unrouted(d, "+1V0")) is not joined
    assert not [r for r in d["top"] if r["class"] == "NetAntennae"] or not joined
