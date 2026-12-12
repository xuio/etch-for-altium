"""SITE-1: fanout sites (copper_fanout) on synthetic SOIC-8, QFN with EP and a 0.5 mm pitch QFP side."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import copper_check, copper_fanout, drc_rules
from etch_for_altium.etch_lengths import LengthError

from test_drc_rules import rec, rul

COLS = ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape"]
RULES = {"clearance": {"columns": ["net", "gap", "rule"], "rows": [["GND", 0.15, "Clearance"]]},
         "via": {"columns": ["net", "min_d", "preferred_d", "max_d", "min_hole", "preferred_hole", "max_hole", "rule"],
                 "rows": [["GND", 0.6, 0.6, 0.6, 0.3, 0.3, 0.3, "RoutingVias"]]}}
LAYERS = {"columns": ["name", "kind"], "rows": [["Top Layer", "signal"], ["Bottom Layer", "signal"]]}


def ctx(rows):
    return {"units": "mm", "layers": LAYERS, "rules": RULES, "pads": {"columns": COLS, "rows": rows}}


def soic8(extra=()):
    rows = []
    for i in range(4):
        y = 1.905 - i * 1.27
        rows.append([f"U1.{i + 1}", f"N{i + 1}", -2.7, y, "Top Layer", 1.55, 0.6, 0, "rect"])
        rows.append([f"U1.{8 - i}", f"N{8 - i}", 2.7, y, "Top Layer", 1.55, 0.6, 0, "rect"])
    return ctx(rows + list(extra))


def qfn(n=6, pitch=0.5, ep=True):
    rows, half = [], (n - 1) * pitch / 2
    pin = 1
    for side, (fx, fy) in (("W", (-1, 0)), ("S", (0, -1)), ("E", (1, 0)), ("N", (0, 1))):
        for i in range(n):
            t = -half + i * pitch
            body = max(2.0, half + 0.75)  # corner pads of adjacent sides must not overlap
            x, y = (fx * body, t) if fx else (t, fy * body)
            sx, sy = (0.85, 0.25) if fx else (0.25, 0.85)
            rows.append([f"U2.{pin}", f"S{pin}", x, y, "Top Layer", sx, sy, 0, "round"]); pin += 1
    if ep:
        rows.append([f"U2.{pin}", "GND", 0.0, 0.0, "Top Layer", 2.6, 2.6, 0, "rect"])
    return ctx(rows)


def recheck(reply, context):
    rows = copper_check.check([{"resources": reply["resources"]}], [context], via_in_pad_ok=reply["ep"])["rows"]
    # pad-pad rows of the context are the board's own; only rows touching a fanout primitive count
    return [r for r in rows if r["class"] in copper_fanout.REFUSE_CLASSES and r.get("blocking", True)
            and any(":" in o for o in r["objects"])]


def test_soic8_dogbone_all_pins_clean():
    c = soic8()
    reply = copper_fanout.plan([c], "U1")
    assert reply["patterns"] == {"E": "dogbone", "W": "dogbone"}
    assert len(reply["sites"]) == 8 and reply["refused"] == [] and reply["ok"]
    west = [s for s in reply["sites"] if s["side"] == "W"]
    assert all(s["via_mm"][0] < -2.7 - 0.775 for s in west)  # outward of the pad edge
    assert recheck(reply, c) == []


def test_qfn_ep_via_array_and_alternate_escape():
    c = qfn()
    reply = copper_fanout.plan([c], "U2", tent="auto")
    assert reply["ep"] == ["U2.25"]
    assert reply["patterns"]["EP"] == "via-array" and reply["patterns"]["W"] == "alternate"
    ep_sites = [s for s in reply["sites"] if s["side"] == "EP"]
    assert len(ep_sites) == 4 and all(s.get("tent_bottom") for s in ep_sites)
    rows = [s for s in reply["sites"] if s["side"] == "W"]
    xs = sorted({round(s["via_mm"][0], 3) for s in rows})
    assert len(xs) in (2, 3)  # staggered rows in line with the pins (SITE-1A6: 3 at 0.5 mm pitch, 0.6 mm vias)
    assert recheck(reply, c) == []
    arcs = [m for r in reply["resources"] for m in r["members"] if m["kind"] == "arc"]
    assert arcs  # 45 degree legs joined by arcs where a leg turns (H197)
    north = copper_fanout.plan([c], "U2", sides=["N"])
    assert set(north["patterns"]) == {"N"} and north["ep"] == ["U2.25"]  # EP found, not planned unless asked
    assert set(copper_fanout.plan([c], "U2", sides=["EP"])["patterns"]) == {"EP"}


def test_qfp_side_half_mm_pitch_one_side_only():
    c = qfn(n=10, ep=False)
    reply = copper_fanout.plan([c], "U2", sides=["N"])
    assert set(reply["patterns"]) == {"N"} and reply["patterns"]["N"] == "alternate"
    assert {s["side"] for s in reply["sites"]} == {"N"}
    assert len(reply["sites"]) + len(reply["refused"]) == 10
    assert recheck(reply, c) == []


def test_refused_site_names_pin_and_rule():
    blocker = ["R9.1", "OTHER", -4.9532, 1.905, "Top Layer", 0.6, 0.6, 0, "rect"]  # 0.121 mm from U1.1's via
    c = soic8([blocker])
    reply = copper_fanout.plan([c], "U1")
    assert not reply["ok"]
    (ref,) = [r for r in reply["refused"] if r["pin"] == "U1.1"]
    assert ref["code"] == "FANOUT_SITE_REFUSED" and ref["rule"].startswith("Clearance") and ref["against"] == "R9.1"
    assert ref["measured_mm"] < ref["required_mm"]
    assert "U1.1" not in {s["pin"] for s in reply["sites"]}
    assert recheck(reply, c) == []


def test_mask_sliver_refused_or_tented():
    blocker = ["C9.1", "OTHER", -4.15, 2.755, "Top Layer", 0.5, 0.5, 0, "rect"]  # copper 0.3 mm, mask web < 0.254
    c = soic8([blocker])
    hard = copper_fanout.plan([c], "U1", nets=["N1"])
    assert [r["rule"].split()[0] for r in hard["refused"]] == ["MinimumSolderMaskSliver"]
    soft = copper_fanout.plan([c], "U1", nets=["N1"], tent="auto")
    assert soft["refused"] == [] and soft["sites"][0].get("tent_top")


def test_mask_sliver_via_moves_outward():
    """SITE-1A11: a via whose mask opening leaves a sliver below the rule against a foreign pad moves outward along
    its stub (at most one via diameter) and stays planned; a blocker that no such move clears refuses the site."""
    free = copper_fanout.plan([soic8()], "U1", nets=["N1"])
    (vx, vy) = free["sites"][0]["via_mm"]
    # 0.2 mm wide foreign pad above the via: copper gap 0.3 mm, mask web 0.3 - 2 x 0.1016 < 0.254
    blocker = ["C9.1", "OTHER", vx + 0.08, vy + 0.85, "Top Layer", 0.2, 0.5, 0, "rect"]
    c = soic8([blocker])
    reply = copper_fanout.plan([c], "U1", nets=["N1"])
    assert reply["refused"] == [] and reply["ok"]
    (site,) = reply["sites"]
    assert site["via_mm"][0] < vx and site["via_mm"][1] == pytest.approx(vy)  # outward (W), same row
    (mv,) = reply["moved"]
    assert mv["pin"] == "U1.1" and mv["rule"].startswith("MinimumSolderMaskSliver") and mv["against"] == "C9.1"
    assert 0 < mv["by_mm"] <= site["via_size_mm"][0] and mv["from_mm"] == pytest.approx([vx, vy])
    assert recheck(reply, c) == []
    wide = ["C9.1", "OTHER", vx - 1.0, vy + 0.85, "Top Layer", 2.5, 0.5, 0, "rect"]  # spans every outward position
    hard = copper_fanout.plan([soic8([wide])], "U1", nets=["N1"])
    (ref,) = hard["refused"]
    assert ref["rule"].startswith("MinimumSolderMaskSliver") and ref["move_mm"] == pytest.approx(0.6)
    assert hard["moved"] == [] and hard["sites"] == []


def test_mask_sliver_move_never_merges_assumed_openings():
    """SITE-1A14: an outward move toward a foreign pad that only merges the default-expansion openings (copper gap
    0.17 mm, native sliver 0.173 at zero expansion) is no clearance: the site keeps moving or is refused."""
    free = copper_fanout.plan([soic8()], "U1", nets=["N1"])
    (vx, vy) = free["sites"][0]["via_mm"]
    blocker = ["C9.1", "OTHER", vx - 0.67, vy, "Top Layer", 0.2, 0.5, 0, "rect"]  # copper gap 0.27 mm (W)
    c = soic8([blocker])
    reply = copper_fanout.plan([c], "U1", nets=["N1"])
    assert reply["moved"] == [] and reply["sites"] == []
    (ref,) = reply["refused"]
    assert ref["rule"].startswith("MinimumSolderMaskSliver") and ref["against"] == "C9.1"


def test_errors_and_units(tmp_path):
    with pytest.raises(copper_fanout.FanoutError) as exc:
        copper_fanout.plan([soic8()], "U9")
    assert exc.value.code == "FANOUT_PART_UNKNOWN"
    with pytest.raises(LengthError):
        copper_fanout.parse_options({"width": 0.2})
    p = tmp_path / "ctx.json"; p.write_text(json.dumps(soic8()))
    out = tmp_path / "fan.json"
    reply = copper_fanout.plan_files([str(p)], "U1", out=str(out), width="0.25mm")
    members = json.loads(out.read_text())["resources"][0]["members"]
    assert reply["ok"] and {m["width_nm"] for m in members if m["kind"] == "track"} == {250000}


def test_cli_and_mcp_twin_share_reply_and_exit(tmp_path, capsys):
    """`etch copper fanout` and etch_copper_fanout: same reply; exit 0 planned, 1 refused, 2 refused input."""
    from test_mcp_server import call, daily_server
    from etch_for_altium import etch_cli
    server = daily_server(object())[0]

    def first_json(text):
        return json.JSONDecoder().raw_decode(text[text.index("{"):])[0]

    ok = tmp_path / "ok.json"; ok.write_text(json.dumps(soic8()))
    bad = tmp_path / "bad.json"; bad.write_text(json.dumps(soic8([["R9.1", "OTHER", -4.75, 1.905, "Top Layer", 0.6, 0.6, 0, "rect"]])))
    for path, rc in ((ok, 0), (bad, 1)):
        mcp = call(server, "etch_copper_fanout", {"context": [str(path)], "part": "U1"})
        assert not mcp.get("isError") and mcp["value"]["ok"] is (rc == 0)
        assert etch_cli.main(["copper", "fanout", str(path), "--part", "U1"]) == rc
        assert first_json(capsys.readouterr().out) == mcp["value"]
    refused = call(server, "etch_copper_fanout", {"context": [str(ok)], "part": "U1", "width": "0.2"})
    assert refused.get("isError") and refused["value"]["error"]["code"] == "BARE_LENGTH"
    assert etch_cli.main(["copper", "fanout", str(ok), "--part", "U1", "--width", "0.2"]) == 2
    assert "BARE_LENGTH" in "".join(capsys.readouterr())
    refused = call(server, "etch_copper_fanout", {"context": [str(ok)], "part": "U9"})
    assert refused.get("isError") and refused["value"]["error"]["code"] == "FANOUT_PART_UNKNOWN"
    assert etch_cli.main(["copper", "fanout", str(ok), "--part", "U9"]) == 2
    assert "FANOUT_PART_UNKNOWN" in "".join(capsys.readouterr())


def _edge_dist(pad_row, via_mm):
    """Distance (mm) from a pad's rectangle edge to a via centre (0 inside)."""
    _, _, x, y, _, sx, sy, _, _ = pad_row
    dx = max(abs(via_mm[0] - x) - sx / 2, 0.0); dy = max(abs(via_mm[1] - y) - sy / 2, 0.0)
    return (dx * dx + dy * dy) ** 0.5


def _assert_rows_near_pads(reply, c, side):
    pads = {r[0]: r for r in c["pads"]["rows"]}
    d = copper_check.DEFAULTS_NM
    gap = max(reply["rules_mm"]["clearance"], (d["mask_sliver"] + 2 * d["mask_expansion"]) / copper_fanout.NM)
    sites = [s for s in reply["sites"] if s["side"] == side]
    assert sites and reply["patterns"][side] == "alternate"
    for s in sites:  # via rows within two via pitches (via diameter + clearance or mask sliver) of the pad edge
        assert _edge_dist(pads[s["pin"]], s["via_mm"]) <= 2 * (s["via_size_mm"][0] + gap) + 1e-6, s
    assert recheck(reply, c) == []


def test_alternate_rows_hug_a_08mm_connector_row():
    """X1-like: two columns of 9 pads at 0.8 mm pitch; vias must not spread over millimetres (SITE-1A3 flag 1)."""
    rows = []
    for i in range(9):
        y = i * 0.8
        rows.append([f"X1.{i + 1}", f"A{i}", -2.0, y, "Top Layer", 1.2, 0.45, 0, "rect"])
        rows.append([f"X1.{i + 10}", f"B{i}", 2.0, y, "Top Layer", 1.2, 0.45, 0, "rect"])
    c = ctx(rows)
    reply = copper_fanout.plan([c], "X1", sides=["E"], pattern="alternate")
    _assert_rows_near_pads(reply, c, "E")
    assert len({round(s["via_mm"][0], 3) for s in reply["sites"]}) == 2  # two staggered rows


def test_alternate_rows_hug_a_qfn_side():
    c = qfn(n=10, ep=False)
    mm = copper_fanout.NM
    reply = copper_fanout.plan([c], "U2", sides=["N"], via_diameter=int(0.4 * mm), via_hole=int(0.2 * mm),
                               clearance=int(0.1 * mm), width=int(0.15 * mm))
    _assert_rows_near_pads(reply, c, "N")
    assert len(reply["sites"]) == 10


def test_check_via_in_pad_ok_keeps_ep_array_rows_non_blocking(tmp_path):
    """`etch copper check --via-in-pad-ok <EP>`: the EP array's ViasUnderSMD rows stay in the reply as
    non-blocking (`non_blocking`), never counted in `blocking`; without the key they block."""
    c = qfn()
    reply = copper_fanout.plan([c], "U2", sides=["EP"])
    bundle, cpath = tmp_path / "fo.json", tmp_path / "ctx.json"
    bundle.write_text(json.dumps({"resources": reply["resources"]})); cpath.write_text(json.dumps(c))
    ok = copper_check.check_files([str(bundle)], [str(cpath)], via_in_pad_ok=reply["ep"])
    # DRCKINDS2 (c): one ViasUnderSMD row per pad like native DRC; `vias` lists the 4 EP vias
    assert ok["non_blocking"].get("ViasUnderSMD") == 1
    assert all(not r.get("blocking", True) for r in ok["top"] if r["class"] == "ViasUnderSMD")
    bad = copper_check.check_files([str(bundle)], [str(cpath)])
    assert bad["counts"].get("ViasUnderSMD") == 1 and bad["blocking"] >= 1
    vus = [r for r in bad["top"] if r["class"] == "ViasUnderSMD"]
    assert len(vus) == 1 and len(vus[0]["vias"]) == 4


def _lateral_mm(pad_row, via_mm, side):
    return abs(via_mm[1] - pad_row[3]) if side in ("E", "W") else abs(via_mm[0] - pad_row[2])


def test_fine_pitch_qfn_side_staggered_rows_near_pads_no_lateral_spread():
    """U1-like (SITE-1A6): 0.5 mm QFN side, 0.6 mm vias (pitch below via/2 + gap + width/2): 2-3 staggered via rows
    near the pad edge, every via in line with its pin, no lateral spread, no blocking rows."""
    c = qfn(n=8, ep=False)
    reply = copper_fanout.plan([c], "U2", sides=["N"])
    pads = {r[0]: r for r in c["pads"]["rows"]}
    assert reply["patterns"]["N"] == "alternate" and len(reply["sites"]) == 8, reply["refused"]
    assert not [n for n in reply["notes"] if "spread" in n], reply["notes"]
    for s in reply["sites"]:
        assert _lateral_mm(pads[s["pin"]], s["via_mm"], "N") <= 0.01, s
        assert _edge_dist(pads[s["pin"]], s["via_mm"]) <= 2.2, s  # row 0 + 2 x sqrt((via+sep)^2 - pitch^2)
    assert len({round(s["via_mm"][1], 3) for s in reply["sites"]}) in (2, 3)
    assert recheck(reply, c) == []


def test_usb_c_row_pitch_from_distinct_smd_pads():
    """X1-like (SITE-1A6): USB-C row with paired A/B pads (#1/#2 suffixes), a duplicate pad at one position, NP holes
    and shield pads beside the row; the side pitch comes from distinct SMD positions (0.5 mm, not 0.31 mm)."""
    rows = [["X1.1#1", "VBUS", 7.35, 10.1, "Top Layer", 1.14, 0.6, 90, "rect"],
            ["X1.1#2", "VBUS", 7.35, 14.9, "Top Layer", 1.14, 0.6, 90, "rect"],
            ["X1.4#1", "GND", 7.35, 9.3, "Top Layer", 1.14, 0.6, 90, "rect"],
            ["X1.4#2", "GND", 7.35, 15.7, "Top Layer", 1.14, 0.6, 90, "rect"],
            ["X1.4#3", "GND", 7.35, 15.7, "Top Layer", 1.14, 0.6, 90, "rect"],
            ["X1.5#1", "GND", 2.6, 8.175, "Multi-Layer", 1.7, 0.9, 90, "round"],
            ["X1.5#2", "GND", 2.6, 16.825, "Multi-Layer", 1.7, 0.9, 90, "round"],
            ["X1.NP#1", "", 6.28, 15.39, "Multi-Layer", 1.0, 1.0, 0, "round"],
            ["X1.NP#2", "", 6.28, 9.61, "Multi-Layer", 1.0, 1.0, 0, "round"]]
    for i, (pin, net) in enumerate((("3", "SBU2"), ("A8", "SBU1"), ("6#1", "DP"), ("7#1", "DN"), ("6#2", "DP"),
                                    ("7#2", "DN"), ("2", "CC2"), ("B8", "CC1"))):
        rows.append([f"X1.{pin}", net, 7.35, 14.25 - i * 0.5, "Top Layer", 1.14, 0.3, 90, "rect"])
    c = ctx(rows)
    reply = copper_fanout.plan([c], "X1", sides=["E"])
    pads = {r[0]: r for r in rows}
    assert not [n for n in reply["notes"] if "0.31" in n or "spread" in n], reply["notes"]
    assert reply["patterns"]["E"] == "alternate"
    assert len(reply["sites"]) == 12 and "X1.4#3" not in {s["pin"] for s in reply["sites"]}, reply["refused"]
    for s in reply["sites"]:
        assert _lateral_mm(pads[s["pin"]], s["via_mm"], "E") <= 0.01, s
        assert _edge_dist(pads[s["pin"]], s["via_mm"]) <= 2.2, s  # row 0 + 2 x sqrt((via+sep)^2 - pitch^2)
    assert recheck(reply, c) == []


def _power_qfn(nets):
    """12-pin 0.5 mm QFN N side with the given nets ('' = unconnected), 0.4 mm power stubs (min = preferred)."""
    c = qfn(n=12, ep=False)
    north = [r for r in c["pads"]["rows"] if r[3] > 3.0]  # N row (W/E reach 2.75)
    for r, net in zip(sorted(north, key=lambda r: r[2]), nets):
        r[1] = net
    c["rules"] = {**RULES, "width": {"columns": ["net", "min", "preferred", "max", "rule"],
                                     "rows": [["VCC", 0.4, 0.4, 0.4, "WidthPower"], ["GND", 0.4, 0.4, 0.4, "WidthPower"]]}}
    return c


def _assert_in_line_rows(reply, c):
    pads = {r[0]: r for r in c["pads"]["rows"]}
    assert reply["patterns"]["N"] == "alternate" and not reply["refused"], reply["refused"]
    assert not [n for n in reply["notes"] if "spread" in n], reply["notes"]
    assert [n for n in reply["notes"] if "staggered via rows" in n], reply["notes"]
    for s in reply["sites"]:
        assert _lateral_mm(pads[s["pin"]], s["via_mm"], "N") <= 0.01, s
        assert _edge_dist(pads[s["pin"]], s["via_mm"]) <= 2.2, s
    assert recheck(reply, c) == []
    return {s["pin"]: s for s in reply["sites"]}


def test_stagger_power_pin_own_width_in_row_zero():
    """U1-like (SITE-1A7): 0.4 mm power pins (first pin and mid-side) among 0.2 mm signals on a 0.5 mm side; each
    stub keeps its own width, the power vias sit in the first row and their stubs run straight (never pass a via)."""
    nets = ["VCC", "S2", "S3", "S4", "S5", "S6", "VCC", "S8", "S9", "S10", "S11", "S12"]
    c = _power_qfn(nets)
    reply = copper_fanout.plan([c], "U2", sides=["N"])
    sites = _assert_in_line_rows(reply, c)
    power = [s for s in sites.values() if s["net"] == "VCC"]
    assert {p["via_mm"][1] for p in power} == {min(s["via_mm"][1] for s in sites.values())}, power
    stub = [m for res in reply["resources"] if res["net"] == "VCC" for m in res["members"] if m["kind"] != "via"]
    assert {m["width_nm"] for m in stub} == {400_000}
    assert all(abs(m["start_nm"][0] - m["end_nm"][0]) < 1000 for m in stub if m["kind"] == "track"), stub


def test_stagger_adjacent_power_pair_mid_side_gets_rows():
    """U1 W-like (SITE-1A7): unconnected pins, an adjacent VCC/GND pair (0.4 mm min width) mid-side, signals and a
    lone VCC at the end: a row count fits (no lateral spread). Two 0.4 mm stubs 0.5 mm apart leave 0.1 mm < 0.15 mm
    at the pads whatever the rows, so exactly one pin of the pair is refused, naming the other's stub."""
    nets = ["", "", "", "VCC", "GND", "S6", "S7", "S8", "", "", "", "VCC"]
    c = _power_qfn(nets)
    reply = copper_fanout.plan([c], "U2", sides=["N"])
    pads = {r[0]: r for r in c["pads"]["rows"]}
    assert reply["patterns"]["N"] == "alternate"
    assert not [n for n in reply["notes"] if "spread" in n], reply["notes"]
    assert [n for n in reply["notes"] if "staggered via rows" in n], reply["notes"]
    assert len(reply["refused"]) == 1 and len(reply["sites"]) == 5, reply["refused"]
    bad = reply["refused"][0]
    assert {bad["net"], bad["against"].split(":")[0]} == {"VCC", "GND"} and bad["measured_mm"] == 0.1, bad
    for s in reply["sites"]:
        assert _lateral_mm(pads[s["pin"]], s["via_mm"], "N") <= 0.01, s
        assert _edge_dist(pads[s["pin"]], s["via_mm"]) <= 2.2, s
    assert recheck(reply, c) == []


def _neck_qfn(nets, w_min, w_pref):
    c = _power_qfn(nets)
    c["rules"]["width"]["rows"] = [[n, w_min, w_pref, 0.4, "WidthPower"] for n in ("VCC", "GND")]
    return c


def _stub_widths(reply, net):
    return [m["width_nm"] for res in reply["resources"] if res["net"] == net for m in res["members"] if m["kind"] != "via"]


def test_neck_adjacent_power_pair_both_get_sites():
    """SITE-1A8 (owner H206): min 0.2 / preferred 0.4 mm; the adjacent VCC/GND pair at 0.5 mm pitch gets two sites,
    the stub that does not fit at 0.4 mm necks (never below min) from the pad for as short as needed, then 0.4 mm."""
    nets = ["", "", "", "VCC", "GND", "S6", "S7", "S8", "", "", "", "VCC"]
    c = _neck_qfn(nets, 0.2, 0.4)
    reply = copper_fanout.plan([c], "U2", sides=["N"])
    assert not reply["refused"] and len(reply["sites"]) == 6, reply["refused"]
    necks = reply["necks"]
    assert necks and {n["pin"] for n in necks} <= {s["pin"] for s in reply["sites"] if s["net"] in ("VCC", "GND")}
    for n in necks:
        assert n["net"] in ("VCC", "GND") and n["count"] == 1, n
        assert 0.2 <= n["width_mm"] < 0.4 and 0 <= n["length_mm"] < 1.0, n
    sites = {s["pin"]: s for s in reply["sites"]}
    assert all(sites[n["pin"]]["neck"] == {k: n[k] for k in ("count", "width_mm", "length_mm")} for n in necks)
    for net in ("VCC", "GND"):
        widths = _stub_widths(reply, net)
        assert min(widths) >= 200_000 and 400_000 in widths, (net, widths)
    assert recheck(reply, c) == []


def test_neck_not_used_when_min_equals_preferred():
    """min = preferred: no neck, the old refusal naming the partner stays."""
    nets = ["", "", "", "VCC", "GND", "S6", "S7", "S8", "", "", "", "VCC"]
    reply = copper_fanout.plan([_neck_qfn(nets, 0.4, 0.4)], "U2", sides=["N"])
    assert reply["necks"] == [] and not [s for s in reply["sites"] if "neck" in s]
    assert len(reply["refused"]) == 1 and reply["refused"][0]["measured_mm"] == 0.1, reply["refused"]


def test_neck_never_below_min():
    """min 0.38 / preferred 0.4: a neck to 0.38 does not clear 0.15 mm at 0.5 mm pitch (needs 0.35 or less), so one
    pin of the pair is still refused naming its partner and no stub is narrower than 0.38 mm."""
    nets = ["", "", "", "VCC", "GND", "S6", "S7", "S8", "", "", "", "VCC"]
    reply = copper_fanout.plan([_neck_qfn(nets, 0.38, 0.4)], "U2", sides=["N"])
    assert len(reply["refused"]) == 1, reply["refused"]
    bad = reply["refused"][0]
    assert {bad["net"], bad["against"].split(":")[0]} == {"VCC", "GND"}, bad
    assert reply["necks"] == [] and min(_stub_widths(reply, "VCC") + _stub_widths(reply, "GND")) >= 380_000


# --- FANOUT-SCOPE1C: board Width rules (.RUL) judge each site (InRegion scope, per-layer keys, straddle) ---------

def _mil(mm):
    return f"{mm / 0.0254:.4f}"


def _region(x1, y1, x2, y2):
    return f"InRegion({_mil(x1)}, {_mil(y1)}, {_mil(x2)}, {_mil(y2)})"


W_POWER = dict(priority=2, MINLIMIT="0.4mm", PREFEREDWIDTH="0.4mm", MAXLIMIT="1mm")
W_ALL = rec("Width", "Width", priority=3, MINLIMIT="0.2mm", PREFEREDWIDTH="0.2mm", MAXLIMIT="1mm")
SCOPE_NETS = ["GND", "", "", "VCC", "", "", "GND", "", "", "VCC", "", ""]  # N row: 37 GND, 40 VCC, 43 GND, 46 VCC


def _rules_qfn():
    """_power_qfn without the context width table: the .RUL Width rules decide."""
    c = _power_qfn(SCOPE_NETS)
    c["rules"] = dict(RULES)
    return c


def _power_rule(**keys):
    return rec("Width", "WidthPower", "(InNet('VCC') Or InNet('GND'))", **{**W_POWER, **keys})


def _widths(reply):
    return {s["pin"]: (s["width_rule"], s["width_mm"]) for s in reply["sites"]}


def test_rules_region_scope_picks_width_per_site(tmp_path):
    """(a) Width_U1_GND = InNet('GND') And InRegion(N row + its vias, bare mil) p1 0.2/0.25/0.4 over WidthPower p2:
    N-row GND sites 0.25, VCC 0.4, a W-side GND pin outside the region 0.4."""
    c = _rules_qfn()
    next(r for r in c["pads"]["rows"] if r[0] == "U2.6")[1] = "GND"
    rs = drc_rules.load(rul(tmp_path, rec("Width", "Width_U1_GND", f"InNet('GND') And {_region(-3.0, 3.0, 3.0, 7.0)}",
                                          MINLIMIT="0.2mm", PREFEREDWIDTH="0.25mm", MAXLIMIT="0.4mm"),
                            _power_rule(), W_ALL))
    reply = copper_fanout.plan([c], "U2", nets=["GND", "VCC"], rules=rs)
    assert not reply["refused"], reply["refused"]
    assert _widths(reply) == {"U2.37": ("Width_U1_GND", 0.25), "U2.43": ("Width_U1_GND", 0.25),
                              "U2.40": ("WidthPower", 0.4), "U2.46": ("WidthPower", 0.4), "U2.6": ("WidthPower", 0.4)}
    gnd = {m["width_nm"] for r in reply["resources"] if r["net"] == "GND" for m in r["members"]
           if m["kind"] == "track" and m["start_nm"][1] > 3_000_000}
    assert gnd and gnd <= {200_000, 250_000}, gnd
    assert recheck(reply, c) == []


def test_rules_mask_sliver_from_rules_and_conflicts(tmp_path):
    """(b) MinimumSolderMaskSliver MINSOLDERMASKWIDTH -> rules_mm.mask_sliver; with an explicit mask_sliver too ->
    FANOUT_RULES_CONFLICT; an unreadable rules file -> FANOUT_RULES_INVALID."""
    c = _rules_qfn()
    rs = drc_rules.load(rul(tmp_path, rec("MinimumSolderMaskSliver", "Sliver", MINSOLDERMASKWIDTH="4mil"), _power_rule()))
    reply = copper_fanout.plan([c], "U2", sides=["N"], rules=rs)
    assert reply["rules_mm"]["mask_sliver"] == 0.1016
    with pytest.raises(copper_fanout.FanoutError) as exc:
        copper_fanout.plan([c], "U2", sides=["N"], rules=rs, mask_sliver=100_000)
    assert exc.value.code == "FANOUT_RULES_CONFLICT"
    ctx_path = tmp_path / "ctx.json"
    ctx_path.write_text(json.dumps(c))
    bad = tmp_path / "bad.rul"
    bad.write_bytes(b"not a rules file\r\n")
    with pytest.raises(copper_fanout.FanoutError) as exc:
        copper_fanout.plan_files([str(ctx_path)], "U2", sides="N", rules=str(bad))
    assert exc.value.code == "FANOUT_RULES_INVALID"
    ok = copper_fanout.plan_files([str(ctx_path)], "U2", sides="N", rules=rul(tmp_path, _power_rule(), name="ok.rul"))
    assert {w for _, w in _widths(ok).values()} == {0.4}


def test_rules_unsupported_scope_refuses_matching_sites(tmp_path):
    """(c) InComponentClass(..) And InNet('GND') p1 is outside the subset: GND sites it may match are refused
    FANOUT_RULE_SCOPE_UNSUPPORTED (never planned with a guessed width); VCC (ruled out) is planned by WidthPower."""
    c = _rules_qfn()
    rs = drc_rules.load(rul(tmp_path, rec("Width", "Width_U1_X", "InComponentClass('Big') And InNet('GND')",
                                          MINLIMIT="0.2mm", PREFEREDWIDTH="0.25mm", MAXLIMIT="0.4mm"), _power_rule()))
    reply = copper_fanout.plan([c], "U2", sides=["N"], rules=rs)
    assert {(r["pin"], r["code"], r["rule"]) for r in reply["refused"]} == {
        ("U2.37", "FANOUT_RULE_SCOPE_UNSUPPORTED", "Width_U1_X"), ("U2.43", "FANOUT_RULE_SCOPE_UNSUPPORTED", "Width_U1_X")}
    assert _widths(reply) == {"U2.40": ("WidthPower", 0.4), "U2.46": ("WidthPower", 0.4)}
    assert not reply["ok"]


def test_rules_straddling_stub_meets_both_rules(tmp_path):
    """(d) a region covering the pads but not the vias (y 3.0..4.0): the stub leaves it, so each segment must meet the
    rule it lies under. Region max 0.3 vs WidthPower min 0.4 -> FANOUT_RULE_SCOPE_STRADDLE naming both; max 0.4 -> 0.4."""
    def run(hi, name):
        rs = drc_rules.load(rul(tmp_path, rec("Width", "Width_U1_GND", f"InNet('GND') And {_region(-3.0, 3.0, 3.0, 4.0)}",
                                              MINLIMIT="0.2mm", PREFEREDWIDTH="0.25mm", MAXLIMIT=hi), _power_rule(),
                                name=name))
        return copper_fanout.plan([_rules_qfn()], "U2", sides=["N"], rules=rs)
    bad = run("0.3mm", "a.rul")
    assert {r["pin"] for r in bad["refused"]} == {"U2.37", "U2.43"}, bad["refused"]
    assert {r["code"] for r in bad["refused"]} == {"FANOUT_RULE_SCOPE_STRADDLE"}
    assert all(set(r["rules"]) == {"Width_U1_GND", "WidthPower"} for r in bad["refused"]), bad["refused"]
    assert _widths(bad) == {"U2.40": ("WidthPower", 0.4), "U2.46": ("WidthPower", 0.4)}
    good = run("0.4mm", "b.rul")
    assert not good["refused"], good["refused"]
    assert {w for _, w in _widths(good).values()} == {0.4}


def test_rules_per_layer_width_keys(tmp_path):
    """(e) TOPLAYER_* keys win over the board-wide values for Top stubs; (f) keys of a layer the context's signal stack
    does not have (MIDLAYER1 on a 2-layer context) are ignored: board-wide values."""
    top = drc_rules.load(rul(tmp_path, _power_rule(TOPLAYER_MINWIDTH="0.3mm", TOPLAYER_PREFWIDTH="0.3mm",
                                                   TOPLAYER_MAXWIDTH="1mm"), name="top.rul"))
    reply = copper_fanout.plan([_rules_qfn()], "U2", sides=["N"], rules=top)
    assert set(_widths(reply).values()) == {("WidthPower", 0.3)}, _widths(reply)
    mid = drc_rules.load(rul(tmp_path, _power_rule(MIDLAYER1_MINWIDTH="0.25mm", MIDLAYER1_PREFWIDTH="0.25mm",
                                                   MIDLAYER1_MAXWIDTH="0.25mm"), name="mid.rul"))
    reply = copper_fanout.plan([_rules_qfn()], "U2", sides=["N"], rules=mid)
    assert set(_widths(reply).values()) == {("WidthPower", 0.4)}, _widths(reply)
    rule = next(r for r in mid.rules if r.kind == "Width")
    wr = copper_fanout._WidthRules(mid, ["Top Layer", "Bottom Layer"])
    assert wr.limits(rule, "Mid-Layer 1") == (400_000, 400_000, 1_000_000)
    assert copper_fanout._WidthRules(mid, ["Top Layer", "Mid-Layer 1"]).limits(rule, "Mid-Layer 1") == (250_000,) * 3


def test_cli_and_mcp_rules_option(tmp_path, capsys):
    """--rules / MCP rules: same reply; with --mask-sliver FANOUT_RULES_CONFLICT, a missing file FANOUT_RULES_INVALID (exit 2)."""
    from test_mcp_server import call, daily_server
    from etch_for_altium import etch_cli
    server = daily_server(object())[0]
    path = tmp_path / "c.json"; path.write_text(json.dumps(_rules_qfn()))
    rules = rul(tmp_path, _power_rule())
    mcp = call(server, "etch_copper_fanout", {"context": [str(path)], "part": "U2", "sides": ["N"], "rules": rules})
    assert not mcp.get("isError") and set(_widths(mcp["value"]).values()) == {("WidthPower", 0.4)}
    assert etch_cli.main(["copper", "fanout", str(path), "--part", "U2", "--side", "N", "--rules", rules]) == 0
    out = capsys.readouterr().out
    assert json.JSONDecoder().raw_decode(out[out.index("{"):])[0] == mcp["value"]
    missing = str(tmp_path / "missing.RUL")
    for extra, code in ((["--rules", rules, "--mask-sliver", "0.1mm"], "FANOUT_RULES_CONFLICT"),
                        (["--rules", missing], "FANOUT_RULES_INVALID")):
        assert etch_cli.main(["copper", "fanout", str(path), "--part", "U2", *extra]) == 2
        assert code in "".join(capsys.readouterr())
        args = {"rules": extra[1], **({"mask_sliver": "0.1mm"} if len(extra) > 2 else {})}
        refused = call(server, "etch_copper_fanout", {"context": [str(path)], "part": "U2", **args})
        assert refused.get("isError") and refused["value"]["error"]["code"] == code


def test_rules_plane_layers_do_not_enable_per_layer_keys(tmp_path):
    """The context's layers table lists planes too (pcb.routing.context: kind plane); only signal layers count, so
    MIDLAYER1_* keys for a plane named Mid-Layer 1 are ignored and the board-wide width is used."""
    c = _rules_qfn()
    c["layers"] = {"columns": ["name", "kind"], "rows": [["Top Layer", "signal"], ["Mid-Layer 1", "plane"],
                                                         ["Bottom Layer", "signal"]]}
    assert copper_check._context([c])["layers"] == ["Top Layer", "Bottom Layer"]
    mid = drc_rules.load(rul(tmp_path, _power_rule(MIDLAYER1_MINWIDTH="0.25mm", MIDLAYER1_PREFWIDTH="0.25mm",
                                                   MIDLAYER1_MAXWIDTH="0.25mm")))
    reply = copper_fanout.plan([c], "U2", sides=["N"], rules=mid)
    assert set(_widths(reply).values()) == {("WidthPower", 0.4)}, _widths(reply)
