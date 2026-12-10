"""pcb.groups.derive / pcb.groups.plan: the SDK-free GroupsCore (ProviderDataCli groups-derive / groups-plan) on a
synthetic mixed-signal board: a buck regulator with its inductor, bootstrap, feedback and input/output capacitors; an MCU
with decoupling, a crystal with load capacitors, a pull-up and an LED with its resistor; a USB connector with an ESD
array and a ferrite filter. The plan keeps courtyards apart, puts each satellite next to the pin it serves with its pad
turned towards that pin, drops groups inside the rectangle, never moves locked parts and is deterministic."""
import json
import subprocess

import pytest

from providerdata_cli import LAZY_CLI as CLI

MM = 1_000_000


def run(command, data, tmp_path):
    path = tmp_path / (command + ".json")
    path.write_text(json.dumps(data))
    done = subprocess.run(["dotnet", str(CLI), command, "--input", str(path)], text=True, capture_output=True)
    assert done.returncode in (0, 2), done.stderr
    return json.loads(done.stdout) if done.returncode == 0 else {"error": done.stderr.strip()}


def comp(designator, comment, pins, size=(1.0, 0.5), at=(100, 100), block="Main", locked=False):
    """pins: (name, net, dx_mm, dy_mm) at the current pose; courtyard = centred box of size (mm)."""
    x, y = at[0] * MM, at[1] * MM
    w, h = int(size[0] * MM) // 2, int(size[1] * MM) // 2
    return {"designator": designator, "comment": comment, "footprint": "", "classes": [block], "side": "top",
            "locked": locked, "at_nm": [x, y], "rotation_udeg": 0,
            "courtyard_points_nm": [[x - w, y - h], [x + w, y + h]],
            "pins": [{"pin": n, "net": net, "at_nm": [x + int(dx * MM), y + int(dy * MM)]} for n, net, dx, dy in pins]}


def two(designator, comment, a, b, block="Main", size=(1.0, 0.5)):
    return comp(designator, comment, [("1", a, -0.4, 0), ("2", b, 0.4, 0)], size=size, block=block)


def board():
    mcu_pins = [("1", "+3V3", -3.5, 2), ("2", "OSC_IN", -3.5, 0), ("3", "OSC_OUT", -3.5, -1), ("4", "GND", -3.5, -2),
                ("5", "+3V3", 3.5, 2), ("6", "NRST", 3.5, 0), ("7", "LED_K", 3.5, -1), ("8", "GND", 3.5, -2),
                ("9", "USB_DP", 0, 3.5), ("10", "USB_DM", 1, 3.5)]
    return [
        comp("U1", "STM32", mcu_pins, size=(8, 8), block="MCU"),
        comp("U2", "TPS62133", [("1", "VIN", -1.5, 1), ("2", "SW", 1.5, 1), ("3", "BST", 1.5, 0), ("4", "FB", 1.5, -1),
                                ("5", "GND", -1.5, -1), ("6", "EN", -1.5, 0)], size=(3, 3), block="Power"),
        two("L1", "2.2uH", "SW", "+3V3", block="Power", size=(4, 4)),
        two("C10", "100nF", "SW", "BST", block="Power"),
        two("C11", "10uF", "VIN", "GND", block="Power"),
        two("C12", "22uF", "+3V3", "GND", block="Power"),
        two("R10", "100k", "+3V3", "FB", block="Power"),
        two("R11", "22k", "FB", "GND", block="Power"),
        two("R12", "100k", "VIN", "EN", block="Power"),
        two("C1", "100nF", "+3V3", "GND", block="MCU"),
        two("C2", "100nF", "+3V3", "GND", block="MCU"),
        comp("Y1", "8MHz", [("1", "OSC_IN", -1, 0), ("2", "GND", 0, 0.6), ("3", "OSC_OUT", 1, 0), ("4", "GND", 0, -0.6)], size=(3, 2), block="MCU"),
        two("C3", "12pF", "OSC_IN", "GND", block="MCU"),
        two("C4", "12pF", "OSC_OUT", "GND", block="MCU"),
        two("R1", "10k", "+3V3", "NRST", block="MCU"),
        two("C5", "100nF", "NRST", "GND", block="MCU"),
        two("D1", "LED green", "LED_A", "LED_K", block="MCU"),
        two("R2", "1k", "+3V3", "LED_A", block="MCU"),
        comp("J1", "USB-C", [("A4", "VBUS", -2, 1), ("A6", "USB_DP", -1, 1), ("A7", "USB_DM", 0, 1), ("A1", "GND", 1, 1), ("A8", "NRST", 2, 1)], size=(9, 7), block="USB"),
        comp("U3", "USBLC6-2SC6", [("1", "USB_DP", -1, 0.5), ("2", "GND", 0, 0.5), ("3", "USB_DM", 1, 0.5), ("5", "VBUS", 0, -0.5)], size=(3, 2), block="USB"),
        two("FB1", "600R", "VBUS", "VIN", block="USB"),
        comp("H1", "M3", [("1", "", 0, 0)], size=(6, 6), block="Main"),
    ]


def derived(tmp_path):
    return run("groups-derive", {"components": board()}, tmp_path)


def member(result, designator):
    for group in result["groups"]:
        for m in group["members"]:
            if m["designator"] == designator:
                return group["anchor"], m
    return None, None


def test_derive_groups_satellites_by_rule(tmp_path):
    result = derived(tmp_path)
    expect = {
        "L1": ("U2", "regulator-inductor", "U2", "2"),
        "C10": ("U2", "regulator-bootstrap", "U2", "3"),
        "R10": ("U2", "regulator-feedback", "U2", "4"),
        "R11": ("U2", "regulator-feedback", "U2", "4"),
        "C12": ("U2", "regulator-output", "L1", "2"),
        "Y1": ("U1", "clock", "U1", "2"),
        "C3": ("U1", "clock-load", "Y1", "1"),
        "C4": ("U1", "clock-load", "Y1", "3"),
        "U3": ("J1", "protection", "J1", "A7"),
        "FB1": ("J1", "filter", "J1", "A4"),
        "R2": ("D1", "led-resistor", "D1", "1"),
        "R1": ("U1", "pull-up", "U1", "6"),
        "R12": ("U2", "pull-up", "U2", "6"),
        "C5": ("U1", "filter", "U1", "6"),
    }
    for designator, (anchor, role, target, pin) in expect.items():
        got_anchor, m = member(result, designator)
        assert (got_anchor, m["role"], m["serves"]["designator"], m["serves"]["pin"]) == (anchor, role, target, pin), (designator, m)
        assert m["reason"]
    # Small decoupling capacitors spread over the MCU rail pins, one per pin.
    pins = sorted(member(result, c)[1]["serves"]["pin"] for c in ("C1", "C2"))
    assert pins == ["1", "5"] and all(member(result, c)[0] == "U1" for c in ("C1", "C2"))
    # The input capacitor stays at the regulator (the VIN rail feeds no other IC).
    assert member(result, "C11")[0] == "U2"
    assert [u["designator"] for u in result["unassigned"]] == ["H1"]
    assert "GND" in result["nets"]["ground"] and "+3V3" in result["nets"]["power"]
    assert any(line.startswith("U1 [ic, MCU]") for line in result["table"])


def test_derive_is_deterministic_and_reports_blocks(tmp_path):
    a, b = derived(tmp_path), derived(tmp_path)
    assert a == b
    blocks = {g["anchor"]: g["block"] for g in a["groups"]}
    assert blocks["U1"] == "MCU" and blocks["U2"] == "Power" and blocks["J1"] == "USB"


def plan_input(groups, rect=(0, 0, 60, 40), comps=None):
    return {"components": comps or board(), "groups": groups, "rectangle_nm": [v * MM for v in rect],
            "native_sha256": "sha256:" + "0" * 64}


def world_boxes(result, comps):
    by = {c["designator"]: c for c in comps}
    out = {}
    for move in result["moves"]:
        c = by[move["designator"]]
        (x0, y0), (x1, y1) = c["courtyard_points_nm"][0], c["courtyard_points_nm"][1]
        ox, oy = c["at_nm"]
        rel = [x0 - ox, y0 - oy, x1 - ox, y1 - oy]
        turn = (move["to"]["rotation_udeg"] - c["rotation_udeg"]) // 1_000_000 % 360
        if turn in (90, 270):
            rel = [-rel[3], rel[0], -rel[1], rel[2]] if turn == 90 else [rel[1], -rel[2], rel[3], -rel[0]]
        elif turn == 180:
            rel = [-rel[2], -rel[3], -rel[0], -rel[1]]
        tx, ty = move["to"]["at_nm"]
        out[move["designator"]] = [rel[0] + tx, rel[1] + ty, rel[2] + tx, rel[3] + ty]
    return out


def test_plan_places_satellites_beside_their_pins_without_overlap(tmp_path):
    groups = derived(tmp_path)["groups"]
    result = run("groups-plan", plan_input(groups), tmp_path)
    assert result["overflow"] == [] and result["plan_hash"].startswith("sha256:")
    boxes = world_boxes(result, board())
    names = sorted(boxes)
    gap = 200_000
    for i, a in enumerate(names):
        for b in names[i + 1:]:
            A, B = boxes[a], boxes[b]
            assert not (A[0] < B[2] + gap and B[0] < A[2] + gap and A[1] < B[3] + gap and B[1] < A[3] + gap), (a, b)
    for box in boxes.values():
        assert 0 <= box[0] and box[2] <= 60 * MM and 0 <= box[1] and box[3] <= 40 * MM
    moves = {m["designator"]: m for m in result["moves"]}
    # C1 serves U1 pin 1 on the left edge: it sits left of U1, close, with its +3V3 pad nearest the pin.
    u1 = moves["U1"]["to"]["at_nm"]
    pin1 = (u1[0] - 3.5 * MM, u1[1] + 2 * MM)
    c1 = moves["C1"]["to"]
    assert boxes["C1"][2] <= boxes["U1"][0] and boxes["U1"][0] - boxes["C1"][2] <= MM
    assert abs(c1["at_nm"][1] - pin1[1]) <= MM
    # Rotation turns the +3V3 pad (pin 1, at dx -0.4 mm) towards the IC: 180 degrees puts it on the right.
    assert c1["rotation_udeg"] == 180_000_000
    # The group box is the union of its members' courtyards.
    g = next(g for g in result["groups"] if g["anchor"] == "U1")
    members = [boxes[d] for d in g["members"]]
    assert g["box_nm"] == [min(b[0] for b in members), min(b[1] for b in members), max(b[2] for b in members), max(b[3] for b in members)]


def test_plan_is_deterministic_and_hash_covers_moves(tmp_path):
    groups = derived(tmp_path)["groups"]
    a = run("groups-plan", plan_input(groups), tmp_path)
    b = run("groups-plan", plan_input(groups), tmp_path)
    assert a == b
    c = run("groups-plan", plan_input(groups, rect=(10, 0, 70, 40)), tmp_path)
    assert c["plan_hash"] != a["plan_hash"]


def test_plan_refuses_locked_and_duplicate_members(tmp_path):
    comps = board()
    next(c for c in comps if c["designator"] == "C1")["locked"] = True
    groups = derived(tmp_path)["groups"]
    assert "GROUPS_COMPONENT_LOCKED" in run("groups-plan", plan_input(groups, comps=comps), tmp_path)["error"]
    allowed = run("groups-plan", dict(plan_input(groups, comps=comps), allow_locked=True), tmp_path)
    assert next(m for m in allowed["moves"] if m["designator"] == "C1")["locked"] is True
    twice = groups + [{"name": "again", "anchor": "U1", "members": []}]
    assert "GROUPS_COMPONENT_IN_TWO_GROUPS" in run("groups-plan", plan_input(twice), tmp_path)["error"]


def test_plan_reports_overflow_for_a_small_drop_area(tmp_path):
    groups = derived(tmp_path)["groups"]
    result = run("groups-plan", plan_input(groups, rect=(0, 0, 12, 12)), tmp_path)
    assert result["overflow"]


@pytest.mark.parametrize("text,farads", [("100nF", 1e-7), ("4u7", 4.7e-6), ("10uF 25V", 1e-5), ("12pF", 1.2e-11)])
def test_capacitance_parser(text, farads, tmp_path):
    comps = [comp("U1", "X", [("1", "+3V3", 0, 0), ("2", "GND", 1, 0), ("3", "A", 2, 0), ("4", "B", 3, 0)], size=(4, 2)),
             two("C1", text, "+3V3", "GND"), two("C2", "100nF", "+3V3", "GND"), two("C3", "100nF", "+3V3", "GND")]
    result = run("groups-derive", {"components": comps}, tmp_path)
    bulk = "bulk" in member(result, "C1")[1]["reason"]
    assert bulk == (farads >= 1e-6)


def test_cross_block_parts_stay_unassigned_when_ambiguous(tmp_path):
    """Multichannel: a capacitor in the top block on a rail that feeds one IC per channel has no honest owner."""
    opamp = [("1", "OUT", 0, 0), ("4", "GND", 1, 0), ("5", "+3V3", 2, 0), ("3", "IN", 3, 0)]
    comps = [comp("U1A", "OPA", [(n, net + ("A" if net in ("OUT", "IN") else ""), dx, dy) for n, net, dx, dy in opamp], size=(4, 2), block="CH1"),
             comp("U1B", "OPA", [(n, net + ("B" if net in ("OUT", "IN") else ""), dx, dy) for n, net, dx, dy in opamp], size=(4, 2), block="CH2"),
             two("C5A", "100nF", "+3V3", "GND", block="CH1"), two("C5B", "100nF", "+3V3", "GND", block="CH2"),
             two("C1", "100nF", "+3V3", "GND", block="Top")]
    result = run("groups-derive", {"components": comps}, tmp_path)
    assert member(result, "C5A")[0] == "U1A" and member(result, "C5B")[0] == "U1B"
    c1 = next(u for u in result["unassigned"] if u["designator"] == "C1")
    assert "shared by blocks CH1, CH2" in c1["reason"]
