"""pcb.placement.from_file.plan: the SDK-free PlaceFileCore (ProviderDataCli placement-from-file-plan). Altium's Place
From File reads a pick-and-place file and moves the parts to its poses; here the file (Altium Pick Place CSV/TXT as etch's
pick-place output writes it, or a plain designator,x,y[,rotation][,side] CSV) becomes a per-component delta plan. Units
must be explicit (header suffix, 'Units used:' line, value suffix or the units parameter; conflicts are refused). Unknown,
duplicate and locked-and-moved designators are listed as refused; the plan hash binds board hash, file hash and moves."""
import json
import subprocess

from providerdata_cli import LAZY_CLI as CLI

MM = 1_000_000
SHA = "sha256:" + "ab" * 32
FILE_SHA = "sha256:" + "cd" * 32


def run(data, tmp_path):
    path = tmp_path / "placefile.json"
    path.write_text(json.dumps(data))
    done = subprocess.run(["dotnet", str(CLI), "placement-from-file-plan", "--input", str(path)], text=True, capture_output=True)
    assert done.returncode in (0, 2), done.stderr
    return json.loads(done.stdout) if done.returncode == 0 else {"error": done.stderr.strip()}


def comp(designator, x, y, rotation=0, side="top", locked=False, center=None):
    cx, cy = center if center else (x, y)
    return {"designator": designator, "at_nm": [round(x * MM), round(y * MM)], "center_nm": [round(cx * MM), round(cy * MM)],
            "rotation_udeg": round(rotation * 1_000_000), "side": side, "locked": locked}


BOARD = [comp("R1", 10, 10), comp("R2", 20, 10, 0, center=(21, 10)), comp("C1", 30.12345, 5, 180, "bottom", center=(30.5, 5.25)),
         comp("U1", 50, 50, locked=True)]


def plan_input(text, **extra):
    data = {"native_sha256": SHA, "file_sha256": FILE_SHA, "text": text, "components": BOARD}
    data.update(extra)
    return data


def altium_csv(components):
    """Altium's default Pick Place CSV (Record=PickPlaceView|Units=Metric|GenerateCSVFormat=True): preamble, then the
    Designator/Comment/Layer/Footprint/Center-X(mm)/Center-Y(mm)/Rotation/Description table."""
    lines = ["Altium Designer Pick and Place Locations", "C:\\work\\Project Outputs\\Pick Place for Demo.csv", "",
             "=" * 120, "File Design Information:", "", "Date:       10/12/26", "Time:       06:40",
             "Revision:   Not in VersionControl", "Variant:    No variations", "Units used: mm", "",
             '"Designator","Comment","Layer","Footprint","Center-X(mm)","Center-Y(mm)","Rotation","Description"']
    for c in components:
        layer = "TopLayer" if c["side"] == "top" else "BottomLayer"
        lines.append('"%s","10k, 1%%","%s","R0402","%.4f","%.4f","%g","Resistor"'
                     % (c["designator"], layer, c["center_nm"][0] / MM, c["center_nm"][1] / MM, c["rotation_udeg"] / 1_000_000))
    return "\r\n".join(lines) + "\r\n"


def test_round_trip_of_altium_export_is_zero_changes(tmp_path):
    plan = run(plan_input(altium_csv(BOARD)), tmp_path)
    assert plan["format"] == "altium-pick-place" and plan["units"] == "mm" and plan["anchor"] == "center"
    assert plan["moves"] == [] and plan["refused"] == [] and plan["unchanged"] == 4 and plan["applicable"] is True
    assert plan["plan_hash"].startswith("sha256:") and plan["native_sha256"] == SHA and plan["file_sha256"] == FILE_SHA


def test_plain_csv_moves_and_rotates_with_explicit_units(tmp_path):
    plan = run(plan_input("designator,x,y,rotation,side\nR1,12.5,10,90,top\nR2,20,10,0,top\n", units="mm"), tmp_path)
    assert plan["format"] == "plain-csv" and plan["anchor"] == "origin"
    assert plan["moves"] == [{"designator": "R1", "line": 2,
                              "from": {"at_nm": [10 * MM, 10 * MM], "rotation_udeg": 0, "side": "top"},
                              "to": {"at_nm": [12_500_000, 10 * MM], "rotation_udeg": 90_000_000, "side": "top"}}]
    assert plan["unchanged"] == 1 and plan["not_in_file"] == 2


def test_units_must_be_explicit_and_consistent(tmp_path):
    assert "PLACEFILE_UNITS_UNKNOWN" in run(plan_input("designator,x,y\nR1,1,1\n"), tmp_path)["error"]
    assert "PLACEFILE_UNITS_CONFLICT" in run(plan_input("Designator,X(mil),Y(mil)\nR1,1,1\n", units="mm"), tmp_path)["error"]
    plan = run(plan_input("Designator,X(mil),Y(mil)\nR1,500,400\n"), tmp_path)
    assert plan["units"] == "mil" and plan["moves"][0]["to"]["at_nm"] == [500 * 25_400, 400 * 25_400]


def test_missing_rotation_and_side_keep_the_current_pose(tmp_path):
    plan = run(plan_input("designator,x,y\nC1,31,5\n", units="mm"), tmp_path)
    assert plan["moves"][0]["to"] == {"at_nm": [31 * MM, 5 * MM], "rotation_udeg": 180_000_000, "side": "bottom"}


def test_unknown_duplicate_and_locked_rows_are_refused_or_skipped(tmp_path):
    text = "designator,x,y\nR9,1,1\nR1,1,1\nR1,2,2\nU1,60,60\nU1,50,50\nC1,40,5\n"
    plan = run(plan_input(text, units="mm"), tmp_path)
    reasons = sorted((row["designator"], row["reason"]) for row in plan["refused"])
    assert reasons == [("R1", "duplicate_in_file"), ("R1", "duplicate_in_file"), ("R9", "unknown_designator"),
                       ("U1", "duplicate_in_file"), ("U1", "duplicate_in_file")]
    assert plan["applicable"] is False and [m["designator"] for m in plan["moves"]] == ["C1"]
    plan = run(plan_input("designator,x,y\nU1,60,60\nR1,1,1\n", units="mm", skip_refused=True), tmp_path)
    assert plan["refused"] == [{"designator": "U1", "line": 2, "reason": "locked"}] and plan["applicable"] is True
    locked_unchanged = run(plan_input("designator,x,y\nU1,50,50\n", units="mm"), tmp_path)
    assert locked_unchanged["refused"] == [] and locked_unchanged["unchanged"] == 1


def test_center_anchor_rotation_keeps_the_center(tmp_path):
    plan = run(plan_input('"Designator","Center-X(mm)","Center-Y(mm)","Rotation","Layer"\n"R2","21.0000","10.0000","90","TopLayer"\n'), tmp_path)
    assert plan["anchor"] == "center"
    assert plan["moves"][0]["to"] == {"at_nm": [21 * MM, 9 * MM], "rotation_udeg": 90_000_000, "side": "top"}


def test_center_anchor_side_change_is_refused(tmp_path):
    plan = run(plan_input('"Designator","Center-X(mm)","Center-Y(mm)","Rotation","Layer"\n"R2","21","10","0","BottomLayer"\n'), tmp_path)
    assert plan["refused"] == [{"designator": "R2", "line": 2, "reason": "center_anchor_side_change"}]


def test_legacy_text_format_uses_ref_columns(tmp_path):
    text = ("Designator Footprint Mid X     Mid Y     Ref X     Ref Y     Pad X     Pad Y     TB Rotation Comment\n"
            "\n"
            "C1         C0402     30.50mm   5.25mm    30.10mm   5.00mm    30.00mm   5.00mm    B  180.00   100nF\n"
            "R1         R0402     10.00mm   10.00mm   10.00mm   10.00mm   9.50mm    10.00mm   T  0.00     10k\n")
    plan = run(plan_input(text), tmp_path)
    assert plan["format"] == "altium-pick-place" and plan["anchor"] == "origin" and plan["units"] == "mm"
    assert plan["moves"] == [{"designator": "C1", "line": 3,
                              "from": {"at_nm": [30_123_450, 5 * MM], "rotation_udeg": 180_000_000, "side": "bottom"},
                              "to": {"at_nm": [30_100_000, 5 * MM], "rotation_udeg": 180_000_000, "side": "bottom"}}]


def test_plan_hash_binds_the_moves_and_anchor_override(tmp_path):
    a = run(plan_input("designator,x,y\nR1,11,10\n", units="mm"), tmp_path)
    b = run(plan_input("designator,x,y\nR1,12,10\n", units="mm"), tmp_path)
    assert a["plan_hash"] != b["plan_hash"]
    assert "PLACEFILE_ANCHOR_UNAVAILABLE" in run(plan_input("designator,x,y\nR1,11,10\n", units="mm", anchor="center"), tmp_path)["error"]
    assert "PLACEFILE_HEADER_NOT_FOUND" in run(plan_input("hello\nworld\n", units="mm"), tmp_path)["error"]


SOT23_5 = [(-1.1625, 0.95), (-1.1625, 0), (-1.1625, -0.95), (1.1625, 0.95), (1.1625, -0.95)]
USB_C_16P = [(x, 0) for x in (-3.2, 3.2, -2.4, 2.4, -1.75, -1.25, -0.75, -0.25, 0.25, 0.75, 1.25, 1.75)] \
    + [(-4.325, 0.57), (-4.325, 4.75), (4.325, 0.57), (4.325, 4.75), (-2.89, 1.07), (2.89, 1.07)]
R0603 = [(-0.8, 0), (0.8, 0)]


def placed(designator, x, y, rotation, pads, bounds_center, altium_center):
    """A component as the plugin reads it: origin pose, the selection-rectangle centre (center_nm, silk and courtyard
    included) and the board pad centres; altium_center is what Altium 26 wrote to its own Pick Place file (live,
    pl4live/place: U1 = reference point, J1 = reference - 2.375 mm in x at rotation 90)."""
    turn = {0: (1, 0), 90: (0, 1), 180: (-1, 0), 270: (0, -1)}[rotation]
    record = comp(designator, x, y, rotation, center=bounds_center)
    record["pad_centers_nm"] = [[round((x + px * turn[0] - py * turn[1]) * MM), round((y + px * turn[1] + py * turn[0]) * MM)]
                                for px, py in pads]
    return record, altium_center


LIVE = [placed("U1", 20, 14.5, 270, SOT23_5, (20, 14.825), (20, 14.5)),
        placed("J1", 17, 18.5, 90, USB_C_16P, (13.61, 18.5), (14.625, 18.5)),
        placed("R5", 30, 10, 0, R0603, (30, 10.1), (30, 10))]


def test_center_is_altiums_pad_centre_midpoint_not_the_selection_rectangle(tmp_path):
    board = [record for record, _ in LIVE]
    exported = [dict(record, center_nm=[round(c * MM) for c in altium]) for record, altium in LIVE]
    plan = run(plan_input(altium_csv(exported), components=board), tmp_path)
    assert plan["moves"] == [] and plan["refused"] == [] and plan["unchanged"] == 3


def test_locked_parts_are_not_refused_for_centre_drift(tmp_path):
    board = [dict(record, locked=True) for record, _ in LIVE]
    exported = [dict(record, center_nm=[round(c * MM) for c in altium]) for record, altium in LIVE]
    plan = run(plan_input(altium_csv(exported), components=board), tmp_path)
    assert plan["refused"] == [] and plan["applicable"] is True


def test_pad_centre_anchor_moves_and_rotates_about_altiums_centre(tmp_path):
    record, _ = LIVE[1]
    text = "Designator,Center-X(mm),Center-Y(mm),Rotation\r\nJ1,15.625,19,270\r\n"
    plan = run(plan_input(text, components=[record]), tmp_path)
    move = plan["moves"][0]["to"]
    assert move["rotation_udeg"] == 270_000_000
    # origin sits 2.375 mm right of the centre at 90; at 270 it sits 2.375 mm left of the new centre (15.625, 19)
    assert move["at_nm"] == [round(13.25 * MM), 19 * MM]


def test_pad_centers_must_be_pairs(tmp_path):
    record = dict(LIVE[2][0], pad_centers_nm=[[1, 2, 3]])
    plan = run(plan_input("Designator,Center-X(mm),Center-Y(mm)\r\nR5,30,10\r\n", components=[record]), tmp_path)
    assert "PLACEFILE_INPUT_INVALID" in plan["error"]
