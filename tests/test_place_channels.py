"""PLACE-AUDIT1B: routing channels, congestion and escape feasibility (etch pcb place-audit, placement-plan.json)."""
from __future__ import annotations

import json

from etch_for_altium import place_audit as pa

STACK = [{"name": "Top Layer", "kind": "signal"}, {"name": "Bottom Layer", "kind": "signal"}]


def pad(designator, pin, net, x, y, size=(0.5, 0.5)):
    return {"designator": designator, "pin": pin, "net": net, "x_mm": x, "y_mm": y, "rotation_deg": 0.0, "shape": "rectangular",
            "size_mm": list(size), "offset_mm": [0.0, 0.0], "layers": ["Top Layer"], "side": "top"}


def comp(designator, pattern):
    return {"designator": designator, "layer": "Top Layer", "pattern": pattern}


def geo(pads, components, regions=()):
    return {"schema": "org.etch.pcb-copper", "version": "1.5.0", "units": "mm", "layer_stack": STACK, "truncated": False,
            "components": components, "pads": pads, "vias": [], "tracks": [], "arcs": [], "regions": list(regions)}


def two_blocks(gap, nets=1):
    """A (x 0..2) and B (x 2+gap..), both 4 mm tall; `nets` nets cross the gap south to north."""
    pads = []
    for i in range(4):
        pads += [pad("U1", str(i + 1), f"A{i}", 1.0, 0.5 + i), pad("U2", str(i + 1), f"B{i}", 2 + gap + 1.0, 0.5 + i)]
    pads[0]["size_mm"] = [2.0, 0.5]
    pads[1]["size_mm"] = [2.0, 0.5]
    for n in range(nets):  # each net: a pad south-east and one north-west; every MST edge passes the gap centre
        cx, k = 2 + gap / 2, 3.0 * n
        pads += [pad(f"J{n + 1}", "1", f"N{n}", cx + k, -6.0), pad(f"K{n + 1}", "1", f"N{n}", cx - k, 10.0)]
    comps = [comp("U1", "SOIC"), comp("U2", "SOIC")] + [comp(f"{p}{n + 1}", "HDR") for n in range(nets) for p in "JK"]
    return geo(pads, comps)


def codes(value):
    return sorted(f["code"] for f in value["findings"])


def channel(value, a, b):
    rows = [c for c in value["plan"]["channels"] if {a, b} <= set(c["between"]) and c["layer"] == "Top Layer"]
    assert rows, value["plan"]["channels"]
    return rows[0]


def test_open_channel_has_no_finding():
    value = pa.audit(two_blocks(1.5, nets=1))
    row = channel(value, "U1", "U2")
    assert row["width_mm"] == 1.5 and row["capacity"] == 3 and row["demand"] == 1 and row["nets"] == ["N0"]
    assert "PLACE_CHANNEL_CONGESTION" not in codes(value)


def test_channel_narrower_than_demand_is_congested():
    value = pa.audit(two_blocks(0.7, nets=3))
    row = channel(value, "U1", "U2")
    assert row["capacity"] == 1 and row["demand"] == 3 and row["overflow"] == 2
    found = [f for f in value["findings"] if f["code"] == "PLACE_CHANNEL_CONGESTION"]
    assert len(found) == 1 and "U1" in found[0]["part"] and "U2" in found[0]["part"]
    assert value["plan"]["congestion_score"] == 2


def qfn(blocker_gap):
    """0.5 mm pitch QFN U3: 4 pads per side (0.25 x 0.8); a keepout region west of the west row, blocker_gap mm away."""
    pads = []
    for i in range(4):
        o = -0.75 + 0.5 * i
        pads += [pad("U3", str(i + 1), f"W{i}", -1.9, o, (0.8, 0.25)), pad("U3", str(i + 5), f"S{i}", o, -1.9, (0.25, 0.8)),
                 pad("U3", str(i + 9), f"E{i}", 1.9, o, (0.8, 0.25)), pad("U3", str(i + 13), f"N{i}", o, 1.9, (0.25, 0.8))]
    pads.append(pad("U3", "17", "GND", 0, 0, (2.0, 2.0)))
    edge = -2.3 - blocker_gap
    ring = [[edge - 1.0, -2.0], [edge, -2.0], [edge, 2.0], [edge - 1.0, 2.0]]
    keepout = {"kind": "region", "layer": "Top Layer", "keepout": True, "copper": False, "net": None,
               "contours": [{"points_mm": ring}]}
    return geo(pads, [comp("U3", "QFN50P400X400X80-17N")], [keepout])


def test_qfn_west_row_without_top_escape_is_blocked():
    value = pa.audit(qfn(0.3))
    row = next(r for r in value["plan"]["escape"] if r["ic"] == "U3")
    assert row["pitch_mm"] == 0.5 and row["fine_pitch"] is True
    assert row["blocked"] == ["U3.1", "U3.2", "U3.3", "U3.4"] and row["top"] == 12
    assert codes(value).count("PLACE_ESCAPE_BLOCKED") == 4


def test_qfn_west_row_needs_vias_when_only_a_via_fits():
    value = pa.audit(qfn(1.2))
    row = next(r for r in value["plan"]["escape"] if r["ic"] == "U3")
    assert row["via"] == ["U3.1", "U3.2", "U3.3", "U3.4"] and row["blocked"] == []
    assert codes(value).count("PLACE_ESCAPE_VIA") == 1 and "PLACE_ESCAPE_BLOCKED" not in codes(value)


def test_open_qfn_escapes_on_top_and_plan_is_written(tmp_path):
    value = pa.audit(qfn(5.0))
    row = next(r for r in value["plan"]["escape"] if r["ic"] == "U3")
    assert row["top"] == 16 and row["via"] == [] and row["blocked"] == []
    assert not [c for c in codes(value) if c.startswith("PLACE_")]
    plan = value["plan"]
    assert plan["schema"] == "org.etch.placement-plan"
    assert plan["rules"] == {"track_width_mm": 0.2, "clearance_mm": 0.2, "via_diameter_mm": 0.6, "escape_length_mm": 1.5,
                             "max_channel_width_mm": 2.0, "fine_pitch_max_mm": 0.8}
    out = tmp_path / "placement-plan.json"
    pa.write_plan(value, str(out))
    assert json.loads(out.read_text())["schema"] == "org.etch.placement-plan"


def test_plans_validate_against_placement_plan_schema():
    from pathlib import Path

    import jsonschema

    root = Path(__file__).resolve().parents[1]
    schema = json.loads((root / "schemas" / "placement-plan.schema.json").read_text())
    jsonschema.Draft202012Validator.check_schema(schema)
    for geometry in (two_blocks(0.7, nets=3), qfn(0.3), qfn(1.2), qfn(5.0)):
        jsonschema.validate(pa.audit(geometry)["plan"], schema)


def test_default_profile_carries_channel_and_escape_keys():
    from pathlib import Path

    import jsonschema

    root = Path(__file__).resolve().parents[1]
    profile = json.loads((root / "src" / "etch_for_altium" / "profiles" / "etch-default.json").read_text())
    jsonschema.validate(profile, json.loads((root / "schemas" / "drawing-profile.schema.json").read_text()))
    from etch_for_altium import drawing_profile

    thresholds = pa.profile_thresholds(drawing_profile.load(drawing_profile.DEFAULT))
    for name in ("track_width", "clearance", "max_channel_width", "via_diameter", "escape_length", "fine_pitch_max"):
        assert thresholds[name] == pa.DEFAULTS[name], name


def test_free_pads_do_not_merge_into_one_board_wide_obstacle():
    g = two_blocks(0.7, nets=1)
    for x, y in ((-8.0, -9.0), (14.0, 14.0)):  # far apart, outside the gap: their union box would cover it
        free = pad(None, "", "GND", x, y)
        free["designator"] = None
        g["pads"].append(free)
    row = channel(pa.audit(g), "U1", "U2")
    assert row["capacity"] == 1 and row["demand"] == 1
