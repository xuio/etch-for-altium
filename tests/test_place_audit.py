"""PLACE-AUDIT1A: offline decoupling + passive-size placement audit (etch pcb place-audit)."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import drawing_profile
from etch_for_altium import place_audit as pa

STACK = [{"name": "Top Layer", "kind": "signal"}, {"name": "Bottom Layer", "kind": "signal"}]


def pad(designator, pin, net, x, y, size=(0.5, 0.5), side="top"):
    layer = "Top Layer" if side == "top" else "Bottom Layer"
    return {"designator": designator, "pin": pin, "net": net, "x_mm": x, "y_mm": y, "rotation_deg": 0.0, "shape": "rectangular",
            "size_mm": list(size), "offset_mm": [0.0, 0.0], "layers": [layer], "side": side}


def comp(designator, pattern, side="top", **extra):
    return {"designator": designator, "layer": "Top Layer" if side == "top" else "Bottom Layer", "pattern": pattern, **extra}


def via(x, y, net="GND", d=0.45):
    return {"unique_id": f"V{x}_{y}", "net": net, "x_mm": x, "y_mm": y, "diameter_mm": d, "layers": ["Top Layer", "Bottom Layer"]}


def board(cap_x=1.6, cap_side="top", gnd_via=True, cap_pattern="CAPC1005X55N", **cap_extra):
    """U1 pin 1 (+3V3) at (0,0), 0.5 mm square; cap C1 pads 0.5 mm square, +3V3 pad at cap_x, GND pad 1 mm further."""
    pads = [pad("U1", "1", "+3V3", 0, 0), pad("U1", "2", "GND", 0, -2), pad("U1", "3", "SIG", 0, 2),
            pad("C1", "1", "+3V3", cap_x, 0, side=cap_side), pad("C1", "2", "GND", cap_x + 1.0, 0, side=cap_side),
            pad("R1", "1", "SIG", 5, 5), pad("R1", "2", "X", 6, 5)]
    return {"schema": "org.etch.pcb-copper", "version": "1.5.0", "units": "mm", "layer_stack": STACK, "truncated": False,
            "components": [comp("U1", "SOIC127P600X175-8N"), comp("C1", cap_pattern, cap_side, **cap_extra), comp("R1", "RESC1005X40N")],
            "pads": pads, "vias": [via(cap_x + 1.0, 0.7)] if gnd_via else [], "tracks": [], "arcs": []}


def codes(value):
    return sorted(f["code"] for f in value["findings"])


def test_cap_close_same_side_with_gnd_via_is_ok():
    value = pa.audit(board(cap_x=1.1))          # pad edges 0.6 mm apart; via edge 0.225 mm from the GND pad
    row = value["decoupling"][0]
    assert row["cap"] == "C1" and row["served"] == "U1.1" and row["net"] == "+3V3"
    assert row["pin_distance_mm"] == pytest.approx(0.6) and row["same_side"] is True
    assert row["gnd_via_distance_mm"] == pytest.approx(0.225, abs=1e-3)
    assert value["findings"] == [] and value["status"] == "advisory"


def test_cap_far_is_a_finding():
    value = pa.audit(board(cap_x=3.5))          # 3.0 mm edge to edge
    assert codes(value) == ["DECOUPLING_PIN_DISTANCE"]
    assert value["decoupling"][0]["pin_distance_mm"] == pytest.approx(3.0)


def test_cap_on_opposite_side_is_a_finding():
    assert "DECOUPLING_SIDE" in codes(pa.audit(board(cap_x=1.1, cap_side="bottom")))


def test_cap_without_gnd_via_is_a_finding():
    value = pa.audit(board(cap_x=1.1, gnd_via=False))
    assert codes(value) == ["DECOUPLING_GND_VIA"] and value["decoupling"][0]["gnd_via_distance_mm"] is None


def test_0603_without_reason_is_a_finding_with_reason_none():
    value = pa.audit(board(cap_x=1.1, cap_pattern="CAPC1608X87N"))
    assert codes(value) == ["PASSIVE_SIZE"] and value["passives"]["by_size"] == {"0402": 1, "0603": 1}
    value = pa.audit(board(cap_x=1.1, cap_pattern="C0603", size_reason="bulk 10uF/10V"))
    assert codes(value) == [] and value["passives"]["reasoned"] == 1


def test_size_from_names_and_annotations():
    assert [pa.passive_size(n) for n in ("RESC1005X40N", "CAPC2012X125N", "INDC1608X95N", "0805", "R_0603_1608Metric", "SOT23")] == \
        ["0402", "0805", "0603", "0805", "0603", None]
    value = pa.audit(board(cap_x=1.1, cap_pattern="CAPC1608X87N"), annotations={"parts": {"C1": {"size_reason": "rating"}}})
    assert codes(value) == []


def test_smallest_value_nearest_and_value_parse():
    geometry = board(cap_x=1.1, value="10uF")
    geometry["pads"] += [pad("C2", "1", "+3V3", 3.1, 0), pad("C2", "2", "GND", 4.1, 0)]
    geometry["components"].append(comp("C2", "CAPC1005X55N", value="100nF"))
    geometry["vias"].append(via(4.1, 0.7))
    value = pa.audit(geometry)
    assert "DECOUPLING_VALUE_ORDER" in codes(value)
    assert [pa.parse_farads(v) for v in ("100nF", "0.1uF", "4.7u/10V", "10µF", "1n")] == \
        pytest.approx([1e-7, 1e-7, 4.7e-6, 1e-5, 1e-9])
    assert pa.parse_farads("x") is None


def test_thresholds_come_from_the_profile():
    profile = drawing_profile.load("etch-default")
    assert profile.get("placement.decoupling.max_pin_distance") == "1.0mm"
    assert profile.get("placement.passive_size.default") == "0402"
    value = pa.audit(board(cap_x=3.5), thresholds={"max_pin_distance": "5mm"})
    assert codes(value) == [] and value["thresholds"]["max_pin_distance_mm"] == 5.0


def test_cli_exit_0_with_findings(tmp_path, capsys):
    from etch_for_altium import etch_cli
    path = tmp_path / "g.json"
    path.write_text(json.dumps(board(cap_x=3.5)))
    assert etch_cli.main(["pcb", "place-audit", str(path), "--json"]) == 0
    out = json.loads(capsys.readouterr().out)
    assert out["schema"] == "org.etch.pcb-place-audit" and out["summary"]["findings"] == 1


def _with_signal_caps():
    """board() plus an NRST cap (C2) and an OSC load cap (C3): GND to a non-supply IC net."""
    b = board()
    b["pads"] += [pad("U1", "7", "NRST", 0, 4), pad("C2", "1", "NRST", 1.6, 4), pad("C2", "2", "GND", 2.6, 4),
                  pad("U1", "5", "OSC_IN", 0, 6), pad("C3", "1", "OSC_IN", 1.6, 6), pad("C3", "2", "GND", 2.6, 6)]
    b["components"] += [comp("C2", "CAPC1005X55N"), comp("C3", "CAPC1005X55N")]
    return b


def test_decoupling_needs_a_supply_net():
    value = pa.audit(_with_signal_caps())
    assert [r["cap"] for r in value["decoupling"]] == ["C1"]
    assert "VCC*" in drawing_profile.load("etch-default").get("placement.decoupling.supply_net_patterns")


def test_supply_patterns_from_profile_and_electrical_type():
    value = pa.audit(_with_signal_caps(), thresholds={"supply_net_patterns": ["nrst"]})
    assert [r["cap"] for r in value["decoupling"]] == ["C2"]
    b = _with_signal_caps()
    for p in b["pads"]:
        if p["designator"] == "U1":
            p["electrical_type"] = "Power" if p["net"] == "OSC_IN" else "IO"
    assert [r["cap"] for r in pa.audit(b)["decoupling"]] == ["C3"]
