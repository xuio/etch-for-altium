"""etch cam compare: netlist compare of fab copper (Gerber + Excellon) or board copper against the board's pads (no host)."""
from __future__ import annotations

import copy
import json
import math

import pytest

from etch_for_altium import etch_cam_compare as cam, etch_cli

STACK = [{"name": "Top Layer", "kind": "signal"}, {"name": "Bottom Layer", "kind": "signal"}]
ALL = ["pads", "vias", "outline", "polygons", "regions", "fills", "tracks", "arcs", "components"]
BOTH = ["Top Layer", "Bottom Layer"]


def pad(designator, pin, net, x, y, layers=("Top Layer",), size=(0.6, 0.6), hole=None):
    return {"designator": designator, "pin": pin, "net": net, "x_mm": x, "y_mm": y, "rotation_deg": 0.0, "shape": "rectangular",
            "size_mm": list(size), "offset_mm": [0.0, 0.0], "layers": list(layers), "plane_layers": [], "hole": hole}


def track(uid, net, layer, start, end, width=0.2):
    return {"kind": "track", "copper": True, "unique_id": uid, "net": net, "layer": layer, "width_mm": width,
            "start_mm": list(start), "end_mm": list(end), "length_mm": math.dist(start, end)}


def geometry():
    """N1: P1.1 (1,1) - P2.1 (5,1) on top. N2: P1.2 (1,4) top -> via (3,4) -> P2.2 (5,4) bottom. GND: P3.1 (0.5,5.5) in a pour."""
    return {"schema": "org.etch.pcb-copper", "version": "1.5.0", "units": "mm", "frame": "board", "native_sha256": "sha256:abc",
            "read_only_unchanged": True, "board_origin_nm": [0, 0],
            "filter": {"include": ALL, "limit": 200000}, "layer_stack": copy.deepcopy(STACK), "truncated": False, "truncated_kinds": [],
            "counts": {}, "unavailable_fields": {}, "components": [],
            "pads": [pad("P1", "1", "N1", 1, 1), pad("P2", "1", "N1", 5, 1), pad("P1", "2", "N2", 1, 4),
                     pad("P2", "2", "N2", 5, 4, layers=("Bottom Layer",)), pad("P3", "1", "GND", 0.5, 5.5)],
            "vias": [{"unique_id": None, "net": "N2", "x_mm": 3, "y_mm": 4, "diameter_mm": 0.6, "hole_mm": 0.3, "layers": list(BOTH), "plane_layers": []}],
            "tracks": [track("T1", "N1", "Top Layer", (1, 1), (5, 1)), track("T2", "N2", "Top Layer", (1, 4), (3, 4)),
                       track("T3", "N2", "Bottom Layer", (3, 4), (5, 4))],
            "arcs": [], "polygons": [], "regions": [], "fills": []}


def coord(value: float) -> str:
    return str(round(value * 1_000_000))   # FSLAX26Y26, mm


def gerber(top: bool, *, drop_n1=False, stub=False, pour=True) -> str:
    lines = ["G04 test*", f"G04 Layer_Physical_Order={1 if top else 2}*", "%FSLAX26Y26*%", "%MOMM*%",
             "%ADD10C,0.2*%", "%ADD11R,0.6X0.6*%", "%ADD12C,0.6*%", "G01*", "G75*"]
    if top and pour:   # GND pour over everything, cleared around N1/N2 copper, then the copper drawn on top
        lines += ["%LPD*%", "G36*", f"X{coord(-0.5)}Y{coord(-0.5)}D02*", f"X{coord(6.5)}D01*", f"Y{coord(6.5)}D01*", f"X{coord(-0.5)}D01*", f"Y{coord(-0.5)}D01*", "G37*",
                  "%LPC*%", "G36*", f"X{coord(0.2)}Y{coord(0.2)}D02*", f"X{coord(5.8)}D01*", f"Y{coord(4.8)}D01*", f"X{coord(0.2)}D01*", f"Y{coord(0.2)}D01*", "G37*",
                  "%LPD*%"]
    lines.append("D11*")
    if top:
        lines += [f"X{coord(1)}Y{coord(1)}D03*", f"X{coord(5)}Y{coord(1)}D03*", f"X{coord(1)}Y{coord(4)}D03*", f"X{coord(0.5)}Y{coord(5.5)}D03*"]
    else:
        lines += [f"X{coord(5)}Y{coord(4)}D03*"]
    lines += ["D12*", f"X{coord(3)}Y{coord(4)}D03*", "D10*"]
    if top:
        if not drop_n1:
            lines += [f"X{coord(1)}Y{coord(1)}D02*", f"X{coord(5)}Y{coord(1)}D01*"]
        lines += [f"X{coord(1)}Y{coord(4)}D02*", f"X{coord(3)}Y{coord(4)}D01*"]
        if stub:   # N1 pad P2.1 up to the N2 line on top: a short
            lines += [f"X{coord(5)}Y{coord(1)}D02*", f"X{coord(5)}Y{coord(2.5)}D01*", f"G03X{coord(3.5)}Y{coord(4)}I{coord(-1.5)}J{coord(0)}D01*", "G01*",
                      f"X{coord(3)}Y{coord(4)}D01*"]
    else:
        lines += [f"X{coord(3)}Y{coord(4)}D02*", f"X{coord(5)}Y{coord(4)}D01*"]
    lines.append("M02*")
    return "\n".join(lines) + "\n"


DRILL = "M48\n;FILE_FORMAT=3:3\nMETRIC,LZ\n;TYPE=PLATED\nT01F00S00C0.3000\n%\nT01\nX003Y004\nM30\n"


def fab(tmp_path, *, drill=True, **kwargs):
    folder = tmp_path / "fab"
    folder.mkdir()
    (folder / "board.GTL").write_text(gerber(True, **kwargs))
    (folder / "board.GBL").write_text(gerber(False, **kwargs))
    (folder / "board.GTO").write_text("G04 silk, not copper*\nM02*\n")
    if drill:
        (folder / "board-RoundHoles.TXT").write_text(DRILL)
    return folder


def test_fab_package_matches_board(tmp_path):
    value = cam.compare(geometry(), fab_dir=fab(tmp_path), source_name="board.PcbDoc")
    assert value["status"] == "match", value
    assert value["counts"]["differences"] == 0 and value["counts"]["nets"] == 3 and value["counts"]["matched_nets"] == 3
    assert value["copper_source"] == "fab-package" and value["indeterminate_reasons"] == []
    roles = {row["name"]: row["role"] for row in value["inputs"]["fab_files"]}
    assert roles == {"board.GTL": "copper Top Layer", "board.GBL": "copper Bottom Layer", "board-RoundHoles.TXT": "nc-drill"}


def test_clear_polarity_keeps_the_pour_off_other_nets(tmp_path):
    """The LPC cut-out separates the GND pour from N1/N2: reading it as dark would short all three nets."""
    value = cam.compare(geometry(), fab_dir=fab(tmp_path))
    assert not value["shorts"]
    folder = tmp_path / "noclear"
    folder.mkdir()
    (folder / "board.GTL").write_text(gerber(True).replace("%LPC*%", "%LPD*%"))
    (folder / "board.GBL").write_text(gerber(False))
    (folder / "d.TXT").write_text(DRILL)
    shorted = cam.compare(geometry(), fab_dir=folder)
    assert [row["nets"] for row in shorted["shorts"]] == [["GND", "N1", "N2"]]


def test_open_reports_the_split_net_and_where(tmp_path):
    value = cam.compare(geometry(), fab_dir=fab(tmp_path, drop_n1=True))
    assert value["status"] == "differences" and value["counts"]["opens"] == 1 and not value["shorts"]
    row = value["opens"][0]
    assert row["net"] == "N1" and row["islands"] == 2
    assert [[p["pad"] for p in g["pads"]] for g in row["groups"]] == [["P1.1"], ["P2.1"]]
    assert row["nearest_unjoined_pads"]["distance_mm"] == 4.0
    gap = row["nearest_copper"][0]["approach"]
    assert gap["layer"] == "Top Layer" and gap["gap_mm"] == pytest.approx(3.4, abs=0.05)


def test_missing_drill_hit_opens_the_layer_change(tmp_path):
    value = cam.compare(geometry(), fab_dir=fab(tmp_path, drill=False))
    assert [row["net"] for row in value["opens"]] == ["N2"]
    assert any("no NC drill file" in reason for reason in value["indeterminate_reasons"])


def test_short_reports_nets_and_contact_from_the_board(tmp_path):
    board = geometry()
    board["tracks"].append(track("S1", "N1", "Top Layer", (5, 1), (5, 4.2)))   # database copy of a short: N1 track onto N2 copper
    board["pads"][3]["layers"] = list(BOTH)
    value = cam.compare(board, fab_dir=fab(tmp_path, stub=True))
    assert [row["nets"] for row in value["shorts"]] == [["N1", "N2"]]
    assert value["counts"]["opens"] == 0
    contacts = value["shorts"][0]["contacts"]
    assert contacts and contacts[0]["layer"] == "Top Layer"
    assert any("S1" in " ".join(c["between"]) for c in contacts)


def test_board_database_mode_open_and_match():
    assert cam.compare(geometry())["status"] == "match"
    board = geometry()
    board["tracks"] = [t for t in board["tracks"] if t["unique_id"] != "T3"]
    value = cam.compare(board)
    assert value["copper_source"] == "board-database"
    assert [row["net"] for row in value["opens"]] == ["N2"]


def test_pad_without_copper_is_unconnected(tmp_path):
    board = geometry()
    board["pads"].append(pad("P9", "1", "N1", 3, 2.5))
    value = cam.compare(board, fab_dir=fab(tmp_path))
    assert [row["pad"] for row in value["unconnected_pads"]] == ["P9.1"]


def test_deterministic_and_paths_redacted(tmp_path):
    folder = fab(tmp_path, drop_n1=True)
    one = json.dumps(cam.compare(geometry(), fab_dir=folder, source_name="board.PcbDoc"), sort_keys=True)
    two = json.dumps(cam.compare(geometry(), fab_dir=folder, source_name="board.PcbDoc"), sort_keys=True)
    assert one == two
    assert str(tmp_path) not in one and "/fab" not in one


def test_unaligned_package_is_indeterminate(tmp_path):
    board = geometry()
    for p in board["pads"]:
        p["x_mm"] += 50
    value = cam.compare(board, fab_dir=fab(tmp_path))
    assert any("does not line up" in reason for reason in value["indeterminate_reasons"])


def test_unsupported_gerber_constructs_are_reasons():
    g = cam.Gerber("%FSLAX26Y26*%\n%MOMM*%\n%SRX2Y2I5J5*%\n%ADD10C,0.2*%\nD10*\nG74*\nX0Y0D02*\nG02X1000000Y0I500000J0D01*\nM02*\n", "x.GTL")
    assert any("step and repeat" in r for r in g.reasons) and any("G74" in r for r in g.reasons)


def test_aperture_macro_and_formats():
    text = ("%FSTAX24Y24*%\n%MOIN*%\n%AMRR*21,1,$1,$2,0,0,0*1,1,$3,0,0*%\n%ADD20RR,0.04X0.02X0.01*%\nD20*\nX01Y01D03*\nM02*\n")
    g = cam.Gerber(text, "m.GTL")
    assert not g.reasons and len(g.ops) == 1 and g.ops[0][0][0] == "group"
    box = cam._bbox(g.ops[0][0])
    assert box == pytest.approx((25.4 - 0.508, 25.4 - 0.254, 25.4 + 0.508, 25.4 + 0.254))   # trailing zeros kept: X01 = 1 inch


def test_excellon_zero_modes():
    lz = cam.Drill("M48\n;FILE_FORMAT=4:4\nMETRIC,LZ\nT01C0.3\n%\nT01\nX0005Y0025525\nM30\n", "a.TXT")
    assert lz.hits == [(5.0, 25.525, 0.3, True)]   # leading zeros kept: 0025525 = 0025.525
    tz = cam.Drill("M48\nINCH,TZ\nT01C0.012\n%\nT01\nX10000Y5000\nM30\n", "b.TXT")
    assert tz.hits[0][:2] == pytest.approx((25.4, 12.7))
    slot = cam.Drill("M48\n;FILE_FORMAT=4:4\nMETRIC,LZ\n;TYPE=PLATED\nT02C0.6\n%\nG90\nG05\nT02\nG00X000251Y0010675\nM15\nG01X000171\nM16\nM30\n", "s.TXT")
    assert slot.slots == [(2.51, 10.675, 1.71, 10.675, 0.6, True)]
    assert cam.Drill("M48\nMETRIC\nT01C1.0\n%\nT01\nX1.5Y2.5\nM30\n", "n-NonPlated.TXT").hits == [(1.5, 2.5, 1.0, False)]


def test_ipc356_reference(tmp_path):
    lines = ["P  UNITS CUST 1", "P  NNAME1     A_VERY_LONG_NET_NAME_N1"]

    def rec(code, net, ref, pin, access, x, y):
        line = f"{code}{net:<14}   {ref:<6}-{pin:<4} {'D0000P' if code == '317' else '      '}A{access:02d}X{x:+07d}Y{y:+07d}"
        return line
    lines += [rec("327", "NNAME1", "P1", "1", 1, 1000, 1000), rec("327", "NNAME1", "P2", "1", 1, 5000, 1000),
              rec("327", "N2", "P1", "2", 1, 1000, 4000), rec("327", "N2", "P2", "2", 2, 5000, 4000),
              rec("327", "GND", "P3", "1", 1, 500, 5500), "999"]
    path = tmp_path / "board.ipc"
    path.write_text("\n".join(lines) + "\n")
    points, reasons = cam.parse_ipc356(path.read_text(), BOTH, path.name)
    assert not reasons and [p["net"] for p in points][:2] == ["A_VERY_LONG_NET_NAME_N1"] * 2
    assert points[3]["layers"] == ["Bottom Layer"] and points[3]["x"] == pytest.approx(5.0)
    value = cam.compare(geometry(), fab_dir=fab(tmp_path), ipc356=path)
    assert value["reference_source"] == "ipc-d-356" and value["status"] == "match", value
    assert value["inputs"]["ipc356"]["name"] == "board.ipc"


def test_cli_exit_codes(tmp_path):
    path = tmp_path / "geometry.json"
    path.write_text(json.dumps({"result": geometry()}))
    assert etch_cli.main(["cam", "compare", str(path), "--fab", str(fab(tmp_path)), "--json"]) == 0
    broken = tmp_path / "broken"
    broken.mkdir()
    for name in ("board.GTL", "board.GBL", "board-RoundHoles.TXT"):
        (broken / name).write_text((tmp_path / "fab" / name).read_text())
    (broken / "board.GTL").write_text(gerber(True, drop_n1=True))
    assert etch_cli.main(["cam", "compare", str(path), "--fab", str(broken)]) == 1
    assert etch_cli.main(["cam", "compare", str(path), "--fab", str(tmp_path / "missing")]) == 2


def test_altium_negative_plane_polarity_comment_marks_the_layer_negative():
    text = "G04 #@! TF.FilePolarity,Negative*\n%FSLAX25Y25*%\n%MOIN*%\n%ADD10C,0.01*%\nD10*\nX0Y0D03*\nM02*\n"
    g = cam.Gerber(text, "b.GP1")
    assert g.negative and any("negative image (plane layer)" in reason for reason in g.reasons)
    assert not cam.Gerber(text.replace("Negative", "Positive"), "b.GTL").negative
