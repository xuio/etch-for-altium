"""Rules-driven offline copper check: .RUL parsing, scope subset, priority, coverage (DRC-1, owner H183)."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import copper_check, drc_rules
from etch_for_altium.drc_rules import Unsupported, parse_scope

from test_copper_check import CLEAN_PADS, clean_nets, pad, tr, via, write


def rec(kind, name, s1="All", s2="All", enabled=True, priority=1, **values):
    vals = "".join(f"|{k}={v}" for k, v in values.items())
    return (f"|RULEKIND={kind}|SCOPE1EXPRESSION={s1}|SCOPE2EXPRESSION={s2}|NAME={name}"
            f"|ENABLED={'TRUE' if enabled else 'FALSE'}|PRIORITY={priority}{vals}")


BASE = [rec("Clearance", "Clearance", GAP="5.9055mil"), rec("HoleToHoleClearance", "H2H", GAP="10mil"),
        rec("MinimumSolderMaskSliver", "Sliver", MINSOLDERMASKWIDTH="10mil"),
        rec("ViasUnderSMD", "ViasUnderSMD", ALLOWED="FALSE"), rec("UnRoutedNet", "UnRoutedNet")]


def rul(tmp_path, *records, name="r.rul"):
    p = tmp_path / name
    p.write_bytes(("\r\n".join(records) + "\r\n").encode("latin-1"))
    return str(p)


def drc_reply(tmp_path, kinds):
    p = tmp_path / "drc.json"
    p.write_text(json.dumps({"result": {"options_census": {"batch_rule_kinds": kinds}}}))
    return str(p)


def run(tmp_path, nets, pads, records, **kw):
    cp, xp = write(tmp_path, nets, pads)
    return copper_check.check_files([cp], [xp], rules=rul(tmp_path, *records), **kw)


# ---------------------------------------------------------------- scope subset
def test_scope_subset_parses_and_matches():
    node = parse_scope("InNet('GND') Or (InNetClass('PWR') And IsVia)")
    assert drc_rules.matches(node, {"net": "GND", "kind": "track"})
    assert drc_rules.matches(node, {"net": "X", "kind": "via", "net_classes": ["PWR"]})
    assert not drc_rules.matches(node, {"net": "X", "kind": "pad", "net_classes": ["PWR"]})
    assert parse_scope("All") == ("all",)
    assert drc_rules.matches(parse_scope("OnLayer('Top Layer')"), {"layers": frozenset({"Top Layer"})})
    assert drc_rules.matches(parse_scope("InComponent('U1')"), {"component": "U1"})


def test_scope_outside_subset_names_the_construct_with_bare_mil():
    with pytest.raises(Unsupported, match=r"InRegion.*25\.4000mm"):
        parse_scope("InNet('GND') And InRegion(1000, 409.4488, 1322.8346, 732.2835)")
    for text in ("IsBGA", "CompPinCount < 5", "InDifferentialPair('USB')"):
        with pytest.raises(Unsupported):
            parse_scope(text)


def test_values_bare_numbers_are_mil():
    assert drc_rules.length_nm("5.9055mil") == 150_000
    assert drc_rules.length_nm("0.15mm") == 150_000
    assert drc_rules.length_nm("10") == 254_000


# ---------------------------------------------------------------- rule set
def test_highest_priority_matching_rule_wins(tmp_path):
    rs = drc_rules.load(rul(tmp_path, rec("Clearance", "Wide", "InNet('A')", priority=1, GAP="0.5mm"),
                            rec("Clearance", "Board", priority=2, GAP="0.1mm")))
    a, b, c = ({"net": n, "kind": "track"} for n in ("A", "B", "C"))
    assert rs.pick("Clearance", a, b).name == "Wide"
    assert rs.pick("Clearance", b, a).name == "Wide"  # either order, as Altium
    assert rs.pick("Clearance", b, c).name == "Board"


def test_width_and_short_circuit_are_checked_classes(tmp_path):
    rs = drc_rules.load(rul(tmp_path, *BASE, rec("Width", "W", MINLIMIT="8mil"), rec("ShortCircuit", "S", ALLOWED="FALSE")))
    cov = rs.coverage()
    assert cov["native_only"] == [] and {"Width", "ShortCircuit"} <= set(cov["checked_classes"])


WIDTHS = [rec("Width", "WP", "InNet('B')", priority=1, MINLIMIT="0.3mm", MAXLIMIT="0.5mm", PREFEREDWIDTH="0.4mm"),
          rec("Width", "W", priority=2, MINLIMIT="0.15mm", MAXLIMIT="0.25mm", PREFEREDWIDTH="0.2mm")]


def width_rows(tmp_path, nets, records):
    cp, xp = write(tmp_path, nets, CLEAN_PADS)
    v = copper_check.check_files([cp], [xp], rules=rul(tmp_path, *records), out=str(tmp_path / "all.json"))
    rows = [r for r in json.loads((tmp_path / "all.json").read_text())["rows"] if r["class"] == "Width"]
    return v, sorted((r["rule"], r["limit"], r["measured_mm"], r["required_mm"]) for r in rows)


def test_width_min_and_max_per_rule_scope_and_priority(tmp_path):
    nets = {"A": [tr((0, 0), (5, 0), w=0.1), tr((0, 0), (0, 1), w=0.2), tr((5, 0), (5, 1), w=0.3)],
            "B": [tr((0, 2), (5, 2), w=0.2), tr((0, 2), (0, 3), w=0.4), tr((5, 2), (5, 3), w=0.6)]}
    v, rows = width_rows(tmp_path, nets, BASE + WIDTHS)
    assert rows == [("W", "max", 0.3, 0.25), ("W", "min", 0.1, 0.15), ("WP", "max", 0.6, 0.5), ("WP", "min", 0.2, 0.3)]
    assert v["counts"]["Width"] == 4
    assert "Width" not in run(tmp_path, nets, CLEAN_PADS, BASE)["counts"]  # no Width rule: not judged


def test_width_judged_per_layer_from_the_layer_values(tmp_path):
    # Altium stores per-layer limits; a layer without its own values falls back to MINLIMIT/MAXLIMIT
    per_layer = rec("Width", "W", MINLIMIT="0.15mm", MAXLIMIT="0.25mm", TOPLAYER_MINWIDTH="0.3mm",
                    TOPLAYER_MAXWIDTH="0.5mm", MIDLAYER1_MINWIDTH="0.1mm", MIDLAYER1_MAXWIDTH="0.12mm",
                    MIDLAYER2_MINWIDTH="0.21mm", MIDLAYER2_MAXWIDTH="0.3mm")
    nets = {"A": [tr((0, 0), (5, 0), w=0.2), tr((0, 0), (0, 1), w=0.2, layer="Bottom Layer"),
                  tr((5, 0), (5, 1), w=0.2, layer="Mid-Layer 1")],
            "B": [tr((0, 2), (5, 2), w=0.2, layer="GND_L03")]}
    cp, xp = write(tmp_path, nets, CLEAN_PADS)
    ctx = json.loads(open(xp).read())  # stack Top, Mid-Layer 1, GND_L03 (2nd mid signal layer), Bottom
    ctx["layers"]["rows"][1:1] = [["Mid-Layer 1", "signal"], ["GND_L03", "signal"]]
    open(xp, "w").write(json.dumps(ctx))
    copper_check.check_files([cp], [xp], rules=rul(tmp_path, *BASE, per_layer), out=str(tmp_path / "all.json"))
    rows = [r for r in json.loads((tmp_path / "all.json").read_text())["rows"] if r["class"] == "Width"]
    assert sorted((r["layer"], r["limit"], r["required_mm"]) for r in rows) == [
        ("GND_L03", "min", 0.21), ("Mid-Layer 1", "max", 0.12), ("Top Layer", "min", 0.3)]



PER_LAYER = rec("Width", "W", MINLIMIT="0.01mm", MAXLIMIT="1mm", TOPLAYER_MINWIDTH="0.3mm", TOPLAYER_MAXWIDTH="1mm",
                MIDLAYER1_MINWIDTH="0.01mm", MIDLAYER1_MAXWIDTH="0.11mm", MIDLAYER2_MINWIDTH="0.01mm",
                MIDLAYER2_MAXWIDTH="0.12mm", BOTTOMLAYER_MINWIDTH="0.01mm", BOTTOMLAYER_MAXWIDTH="0.13mm")


def stack_width_rows(tmp_path, stack, name):
    """Width rows (stack position, limit, required) of one 0.2 mm track per signal layer of `stack`."""
    nets = {f"N{i}": [tr((0, 2 * i), (5, 2 * i), w=0.2, layer=layer)] for i, layer in enumerate(stack)}
    cp, xp = write(tmp_path, nets, CLEAN_PADS, name=name)
    ctx = json.loads(open(xp).read())
    ctx["layers"]["rows"] = [[layer, "signal"] for layer in stack]
    open(xp, "w").write(json.dumps(ctx))
    out = tmp_path / f"{name}.json"
    copper_check.check_files([cp], [xp], rules=rul(tmp_path, *BASE, PER_LAYER, name=f"{name}.rul"), out=str(out))
    rows = [r for r in json.loads(out.read_text())["rows"] if r["class"] == "Width"]
    return sorted((stack.index(r["layer"]), r["limit"], r["required_mm"]) for r in rows)


def test_width_layer_class_follows_stack_position_not_layer_names(tmp_path):
    # first signal layer = TOPLAYER, last = BOTTOMLAYER, the n-th inner one = MIDLAYERn, whatever the names say:
    # user-named top/bottom (MiniPC 1_Top/16_Bottom) and an inner name that disagrees with its stack position
    default = stack_width_rows(tmp_path, ["Top Layer", "Mid-Layer 1", "Mid-Layer 2", "Bottom Layer"], "default")
    assert default == [(0, "min", 0.3), (1, "max", 0.11), (2, "max", 0.12), (3, "max", 0.13)]
    assert stack_width_rows(tmp_path, ["1_Top", "2_int1_(sign)", "3_int2_(sign)", "4_Bottom"], "user") == default
    assert stack_width_rows(tmp_path, ["Bottom Layer", "Mid-Layer 1", "Mid-Layer 2", "Top Layer"], "flipped") == default

def test_width_layer_key_follows_native_layer_id_not_stack_order(tmp_path):
    # DRC-3L case a/f (Inst, MiniPC stack): 5_int4 is native layer_id 2 (MidLayer1), 12_int11 is layer_id 5; Altium
    # resolves MIDLAYER4_MAXWIDTH to layer_id 5 (MIDLAYER<n> = layer_id n+1), never to the 4th or the n-th named layer
    stack = [("1_Top", 1), ("5_int4", 2), ("12_int11", 5), ("16_Bottom", 32)]
    rule = rec("Width", "DRC3E_W", MINLIMIT="0.01mm", MAXLIMIT="10mm", MIDLAYER4_MINWIDTH="0.01mm",
               MIDLAYER4_MAXWIDTH="0.2mm")
    nets = {f"N{i}": [tr((0, 2 * i), (5, 2 * i), w=0.3, layer=name)] for i, (name, _) in enumerate(stack)}
    cp, xp = write(tmp_path, nets, CLEAN_PADS, name="ids")
    ctx = json.loads(open(xp).read())
    ctx["layers"] = {"columns": ["name", "kind", "layer_id"], "rows": [[n, "signal", i] for n, i in stack]}
    open(xp, "w").write(json.dumps(ctx))
    out = tmp_path / "ids.json"
    copper_check.check_files([cp], [xp], rules=rul(tmp_path, *BASE, rule, name="ids.rul"), out=str(out))
    rows = [r for r in json.loads(out.read_text())["rows"] if r["class"] == "Width"]
    assert [(r["layer"], r["limit"], r["required_mm"]) for r in rows] == [("12_int11", "max", 0.2)]


def test_width_layer_key_without_ids_uses_default_mid_layer_numbers(tmp_path):
    # an older context without layer_id: a default "Mid-Layer n" name is its native MidLayer n, whatever its position
    assert stack_width_rows(tmp_path, ["1_Top", "Mid-Layer 2", "Mid-Layer 1", "16_Bottom"], "swapped") == [
        (0, "min", 0.3), (1, "max", 0.12), (2, "max", 0.11), (3, "max", 0.13)]


REGION_W = rec("Width", "WR", "InNet('A') And InRegion(0, 0, 400, 400)", priority=1, MINLIMIT="0.05mm",
               MAXLIMIT="0.08mm")  # 400 mil = 10.16 mm


def region_width_rows(tmp_path, nets, records):
    cp, xp = write(tmp_path, nets, CLEAN_PADS)
    v = copper_check.check_files([cp], [xp], rules=rul(tmp_path, *records), out=str(tmp_path / "all.json"))
    rows = [r for r in json.loads((tmp_path / "all.json").read_text())["rows"] if r["class"] == "Width"]
    return v, sorted((r["objects"][0], r["rule"], r["limit"]) for r in rows)


def test_width_inregion_judges_the_segment_inside_by_the_region_rule(tmp_path):
    nets = {"A": [tr((1, 1), (5, 1), w=0.1)], "B": [tr((1, 2), (5, 2), w=0.1)]}
    v, rows = region_width_rows(tmp_path, nets, BASE + [REGION_W, WIDTHS[1]])
    assert rows == [("A:track#0", "WR", "max"), ("B:track#0", "W", "min")]  # B: InNet('A') false, next rule
    assert v["coverage"]["native_only"] == []  # an InRegion Width rule is checked offline now


def test_width_inregion_leaves_a_segment_outside_to_the_next_rule(tmp_path):
    nets = {"A": [tr((12, 1), (15, 1), w=0.1)]}
    _, rows = region_width_rows(tmp_path, nets, BASE + [REGION_W, WIDTHS[1]])
    assert rows == [("A:track#0", "W", "min")]


def test_width_inregion_segment_crossing_the_edge_is_judged_by_the_region_rule_only(tmp_path):
    # native DRC: InRegion matches a segment that reaches into the region; the highest-priority match judges it alone
    # (BATCH-FIX7, r3nt: U1 supply legs crossing Width_U1_PWR's edge had no native Width rows)
    nets = {"A": [tr((8, 3), (12, 3), w=0.1)]}
    _, rows = region_width_rows(tmp_path, nets, BASE + [REGION_W, WIDTHS[1]])
    assert rows == [("A:track#0", "WR", "max")]  # 0.1 > WR max 0.08; W (min 0.15) does not judge it


def test_width_inregion_crossing_segment_legal_under_the_region_rule_has_no_rows(tmp_path):
    nets = {"A": [tr((8, 3), (12, 3), w=0.06)]}
    _, rows = region_width_rows(tmp_path, nets, BASE + [REGION_W, WIDTHS[1]])
    assert rows == []  # legal under WR (0.05..0.08), never measured against W


R3NT_W = [rec("Width", "W_U1_PWR", "(InNet('GND') Or InNet('P3')) And InRegion(0, 0, 400, 400)", priority=1,
              MINLIMIT="0.2mm", MAXLIMIT="0.4mm"),
          rec("Width", "W_PWR", "InNet('VB') Or InNet('P3') Or InNet('GND')", priority=2, MINLIMIT="0.4mm",
              MAXLIMIT="1mm"),
          rec("Width", "W_ALL", priority=3, MINLIMIT="0.2mm", MAXLIMIT="1mm")]


def test_width_highest_priority_matching_rule_judges_supply_legs_like_native(tmp_path):
    nets = {"P3": [tr((9, 3), (11, 3), w=0.25), tr((2, 2), (5, 2), w=0.25), tr((12, 5), (15, 5), w=0.25)],
            "GND": [tr((9, 6), (11, 6), w=0.5)]}
    _, rows = region_width_rows(tmp_path, nets, BASE + R3NT_W)
    # P3#0 crosses the edge, P3#1 inside: both legal under W_U1_PWR; P3#2 outside: W_PWR min; GND#0 crossing: max
    assert rows == [("GND:track#0", "W_U1_PWR", "max"), ("P3:track#2", "W_PWR", "min")]


def test_width_object_under_unsupported_higher_priority_rule_is_left_to_native(tmp_path):
    other = rec("Width", "WX", "InNet('A') And IsBGA", priority=1, MINLIMIT="0.05mm", MAXLIMIT="1mm")
    nets = {"A": [tr((0, 0), (5, 0), w=0.1)], "B": [tr((0, 2), (5, 2), w=0.1)]}
    v, rows = width_rows(tmp_path, nets, BASE + [other, WIDTHS[1]])
    assert rows == [("W", "min", 0.1, 0.15)]  # B only: WX cannot match B, may match A
    assert [r["rule"] for r in v["coverage"]["native_only"]] == ["WX"]


def short_nets():
    # A track runs onto pad B1 (track-pad); an A via sits on pad B2 (via-pad)
    return {"A": [tr((0, 0), (5, 0)), tr((0, 0), (0, 1.9)), via(5, 1.8, d=0.3, h=0.15)], "B": [tr((0, 2.5), (5, 2.5))]}


def short_pads():
    return [pad("A1", "A", 0, 0), pad("A2", "A", 5, 0), pad("B1", "B", 0, 2.2), pad("B2", "B", 5, 2.2)]


def test_short_circuit_track_pad_and_via_pad(tmp_path):
    rec_s = rec("ShortCircuit", "ShortCircuit", ALLOWED="FALSE")
    v = run(tmp_path, short_nets(), short_pads(), BASE + [rec_s], out=str(tmp_path / "all.json"))
    rows = [r for r in json.loads((tmp_path / "all.json").read_text())["rows"] if r["class"] == "ShortCircuit"]
    pairs = sorted(tuple(sorted(o.split(":")[1].split("#")[0].split("@")[0] if ":" in o else "pad" for o in r["objects"]))
                   for r in rows)
    assert pairs == [("pad", "track"), ("pad", "via")]
    assert {tuple(r["nets"]) for r in rows} == {("A", "B")} and {r["rule"] for r in rows} == {"ShortCircuit"}
    assert v["counts"]["ShortCircuit"] == 2
    cp, xp = write(tmp_path, short_nets(), short_pads(), name="d")
    assert copper_check.check_files([cp], [xp])["counts"]["ShortCircuit"] == 2  # no rules file: shorts still count


def test_short_circuit_allowed_between_named_nets(tmp_path):
    allow = [rec("ShortCircuit", "Tie", "InNet('A')", "InNet('B')", priority=1, ALLOWED="TRUE"),
             rec("ShortCircuit", "ShortCircuit", priority=2, ALLOWED="FALSE")]
    assert "ShortCircuit" not in run(tmp_path, short_nets(), short_pads(), BASE + allow)["counts"]


def test_coverage_batch_state_unknown_without_drc_options(tmp_path):
    cov = drc_rules.load(rul(tmp_path, *BASE)).coverage()
    assert cov["batch_state"] == "unknown" and "native batch state unknown" in cov["summary"]
    cov = drc_rules.load(rul(tmp_path, *BASE), {"options_census": {"batch_rule_kinds": [0, 15, 16, 52, 53]}}).coverage()
    assert cov["batch_state"] == "known" and cov["batch_off_rules"] == ["ViasUnderSMD"]
    assert "ViasUnderSMD" not in cov["checked_classes"] and "1 rules off in the native batch DRC" in cov["summary"]


def test_bad_rules_file_refused(tmp_path):
    bad = tmp_path / "bad.rul"; bad.write_text("not a rules file\n")
    with pytest.raises(drc_rules.RulesError):
        drc_rules.load(str(bad))


# ---------------------------------------------------------------- checker driven by rules
def test_clearance_limit_comes_from_the_rule(tmp_path):
    nets = {"A": [tr((0, 0), (5, 0))], "B": [tr((0, 0.7), (5, 0.7))]}  # pad/track 0.3 mm, track/track 0.5 mm
    pads = [pad("A1", "A", 0, 0), pad("A2", "A", 5, 0), pad("B1", "B", 0, 0.7), pad("B2", "B", 5, 0.7)]
    # 0.15 mm rule: only the two pad/pad pairs (A1/B1, A2/B2: two components, 0.1 mm; OFFCHK3 on by default)
    assert run(tmp_path, nets, pads, BASE)["counts"].get("Clearance") == 2
    tight = [rec("Clearance", "Wide", "InNet('B')", GAP="0.4mm")] + BASE
    v = run(tmp_path, nets, pads, tight, out=str(tmp_path / "all.json"))
    assert v["counts"]["Clearance"] >= 1
    rows = json.loads((tmp_path / "all.json").read_text())["rows"]
    assert {r["required_mm"] for r in rows if r["class"] == "Clearance"} == {0.4}
    assert {r["rule"] for r in rows if r["class"] == "Clearance"} == {"Wide"}


def test_disabled_rule_gives_no_rows(tmp_path):
    nets = {"A": [tr((0, 0), (5, 0))], "B": [tr((0, 0.2), (5, 0.2))]}
    pads = [pad("A1", "A", 0, 0), pad("A2", "A", 5, 0), pad("B1", "B", 0, 0.2), pad("B2", "B", 5, 0.2)]
    off = [rec("Clearance", "Clearance", enabled=False, GAP="0.15mm")] + BASE[1:]
    v = run(tmp_path, nets, pads, off)
    assert "Clearance" not in v["counts"] and v["coverage"]["disabled_rules"] == ["Clearance"]
    assert "Clearance" not in v["coverage"]["checked_classes"]


def test_via_under_smd_follows_rule_and_batch_state(tmp_path):
    nets = {"A": [tr((0, 0), (5, 0)), via(0, 0)], "B": [tr((0, 2), (5, 2))]}
    v = run(tmp_path, nets, CLEAN_PADS, BASE)
    assert v["counts"]["ViasUnderSMD"] == 1
    allowed = BASE[:3] + [rec("ViasUnderSMD", "ViasUnderSMD", ALLOWED="TRUE")] + BASE[4:]
    assert "ViasUnderSMD" not in run(tmp_path, nets, CLEAN_PADS, allowed)["counts"]
    v = run(tmp_path, nets, CLEAN_PADS, BASE, drc_options=drc_reply(tmp_path, [0, 15, 16, 52, 53]))
    assert "ViasUnderSMD" not in v["counts"] and v["coverage"]["batch_off_rules"] == ["ViasUnderSMD"]


def test_unrouted_only_for_nets_a_rule_matches(tmp_path):
    nets = {"A": [tr((0, 0), (2, 0))], "B": [tr((0, 2), (5, 2))]}  # A stops short of A2
    assert run(tmp_path, nets, CLEAN_PADS, BASE)["counts"].get("UnRoutedNet") == 1
    only_b = BASE[:4] + [rec("UnRoutedNet", "UnRoutedNet", "InNet('B')")]
    assert "UnRoutedNet" not in run(tmp_path, nets, CLEAN_PADS, only_b)["counts"]


def test_no_rules_file_keeps_flags_and_reports_defaults_coverage(tmp_path):
    cp, xp = write(tmp_path, clean_nets(), CLEAN_PADS)
    v = copper_check.check_files([cp], [xp], clearance="0.2mm")
    assert v["coverage"]["source"] == "defaults" and v["rules_mm"]["clearance_default"] == 0.2


def test_rules_and_length_flags_conflict(tmp_path):
    with pytest.raises(copper_check.CopperCheckError, match="--rules"):
        run(tmp_path, clean_nets(), CLEAN_PADS, BASE, clearance="0.2mm")
    cp, xp = write(tmp_path, clean_nets(), CLEAN_PADS)
    with pytest.raises(copper_check.CopperCheckError, match="--drc-options"):
        copper_check.check_files([cp], [xp], drc_options=drc_reply(tmp_path, [0]))


def test_inpolygon_scope_is_a_known_leaf_in_the_lenient_parse():
    with pytest.raises(Unsupported):
        parse_scope("InPolygon")
    node = parse_scope("InPolygon", True)
    assert drc_rules.tri(node, {"in_polygon": False}) is False and drc_rules.tri(node, {"in_polygon": True}) is True
    assert drc_rules.tri(node, {"net": "A"}) is None  # not told: may match


def test_inpolygon_clearance_rule_leaves_non_polygon_objects_to_the_next_rule(tmp_path):
    nets = {"A": [tr((0, 0), (5, 0))], "B": [tr((2, 2), (2, 0.3)), tr((2, 0.3), (3, 0.3)), tr((3, 0.3), (3, 2))]}
    pads = [pad("A1", "A", 0, 0), pad("A2", "A", 5, 0), pad("B1", "B", 2, 2), pad("B2", "B", 3, 2)]
    records = [rec("Clearance", "PolygonClearance", "InPolygon", priority=1, GAP="0.25mm"),
               rec("Clearance", "Clearance", priority=2, GAP="0.15mm")] + BASE[1:]
    v = run(tmp_path, nets, pads, records, out=str(tmp_path / "all.json"))
    rows = [r for r in json.loads((tmp_path / "all.json").read_text())["rows"] if r["class"] == "Clearance"]
    assert rows and {r["rule"] for r in rows} == {"Clearance"} and {r["required_mm"] for r in rows} == {0.15}
    assert [r["rule"] for r in v["coverage"]["native_only"]] == ["PolygonClearance"]
    nets["B"] = [dict(t, owner="polygon") for t in nets["B"]]  # pour strokes: InPolygon may judge them, native
    v = run(tmp_path, nets, pads, records)
    assert "Clearance" not in v["counts"]
