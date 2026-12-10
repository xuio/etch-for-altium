"""etch trace / etch spice over a synthetic export (no Altium, no customer design data)."""
from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

import pytest

from etch_for_altium import etch_circuit

GOLDEN = Path(__file__).parent / "fixtures" / "etch_spice"
SRC = Path(__file__).resolve().parents[1] / "src"


def cli_env():
    """Subprocess env that imports etch from this checkout, also without an installed package."""
    env = dict(os.environ)
    env["PYTHONPATH"] = os.pathsep.join(p for p in (str(SRC), env.get("PYTHONPATH", "")) if p)
    return env


def part(comment="", value=None, description="", fitted=True, sheet="IN.SchDoc"):
    params = {"Value": value} if value is not None else {}
    return {"comment": comment, "description": description, "library_reference": "", "footprint": "",
            "fitted": fitted, "parameters": params, "sheet": sheet}


# A CT-style input: J1 pads, bias divider R1/R2, series R3/R4, differential C1, ADC U1, plus edge cases.
DOC = {
    "schema": "org.etch.design-export", "version": "1.1.0", "content_sha256": "ab" * 32,
    "project": {"name": "Synthetic.PrjPcb"},
    "components": {
        "J1": part("2x3 Pads"), "R1": part("R-10k", "10k 0.1%"), "R2": part("R-10k", "10k"),
        "R3": part("R-1k", "1K 0.1%"), "R4": part("R-1k", "1k"), "C1": part("C-10n", "10n 25V ±2%"),
        "U1": part("ADS131M02", description="24-bit ADC"), "R5": part("R-DNP", "DNP"),
        "C2": part("C-?", "see note"), "R6": part("R-0", "0"), "D1": part("1N4148", description="Diode switching"),
        "L1": part("L-10u", "10uH"), "R7": part("R-1M", "1M", fitted=False, sheet="OTHER.SchDoc"),
    },
    "nets": {
        "IN_P": ["J1.1", "R3.1", "C2.1"], "IN_N": ["J1.2", "R1.2", "R2.1", "R4.1", "R5.1"],
        "A_P": ["R3.2", "C1.2", "U1.1"], "A_N": ["R4.2", "C1.1", "U1.2"],
        "GND": ["R2.2", "U1.3", "C2.2", "D1.2", "J1.3", "R7.2"], "+3V3": ["R1.1", "U1.4", "R6.1"],
        "SDO": ["U1.5", "R5.2"], "3V3_F": ["R6.2", "L1.1"], "LX": ["L1.2", "D1.1"], "FAR": ["R7.1", "J1.4"],
    },
}
CT = ["J1", "R1", "R2", "R3", "R4", "C1", "U1"]


def test_trace_stops_at_supply_and_ground_with_reasons():
    report = etch_circuit.trace(DOC, nets=["IN_N"], depth=2)
    by = {row["designator"]: row["depth"] for row in report["parts"]}
    assert by["R1"] == by["R2"] == by["J1"] == 1 and by["C1"] == by["U1"] == 2
    stops = {row["net"]: row["reason"] for row in report["stopped"]}
    assert stops["GND"].startswith("ground") and stops["+3V3"].startswith("supply")
    assert "R6" not in by                       # only reachable through +3V3, which is a stop
    walked = etch_circuit.trace(DOC, nets=["IN_N"], depth=2, through=["+3V3"])
    assert "R6" in {row["designator"] for row in walked["parts"]}
    fenced = etch_circuit.trace(DOC, nets=["IN_N"], depth=3, stop_kinds=["connector"])
    assert "R7" not in {row["designator"] for row in fenced["parts"]}
    assert any("connector" in row["reason"] for row in fenced["stopped"])
    assert "stop GND [ground (plain)" in "\n".join(etch_circuit.format_trace(report))


def test_spice_values_ports_ground_and_stubs():
    result = etch_circuit.spice(DOC, parts=CT, name="CT_IN")
    text = result["netlist"]
    assert result["incomplete"] is False and result["ground"] == ["GND"]
    assert [p["net"] for p in result["ports"]] == ["+3V3", "FAR", "IN_N", "IN_P", "SDO"]
    values = {e["designator"]: e["value_si"] for e in result["elements"] if e["status"] == "element"}
    assert values == {"C1": 1e-08, "R1": 10000.0, "R2": 10000.0, "R3": 1000.0, "R4": 1000.0}
    assert "R2 IN_N 0 10000" in text and "C1 A_N A_P 1e-08" in text
    assert ".subckt STUB_U1 p1 p2 p3 p4 p5" in text and "X_U1 A_P A_N 0 n_3V3 SDO STUB_U1" in text
    assert "*   +3V3 -> n_3V3" in text and "ground: GND -> node 0 (auto: the one plain ground name" in text
    assert "date" not in text.lower() and text == etch_circuit.spice(DOC, parts=CT, name="CT_IN")["netlist"]


def test_spice_never_invents_values():
    result = etch_circuit.spice(DOC, parts=["R5", "C2", "R6", "D1", "L1"])
    status = {e["designator"]: e["status"] for e in result["elements"]}
    assert status == {"C2": "omitted", "D1": "model_stub", "L1": "element", "R5": "omitted", "R6": "short"}
    assert result["incomplete"] is True
    kinds = {r["designator"]: r["kind"] for r in result["review"]}
    assert kinds["R5"] == "dnp" and kinds["C2"] == "no_value" and kinds["D1"] == "model_stub"
    assert "V_R6 n_3V3 n3V3_F 0" in result["netlist"] and "OMITTED (open)" in result["netlist"]
    assert etch_circuit.spice(DOC, sheets=["OTHER*"])["review"][0]["kind"] == "dnp"


def _values(text: str) -> dict[str, str]:
    return {m.group(1): m.group(2) for m in re.finditer(r"^([RCLV]\S*) \S+ \S+ (\S+)", text, re.MULTILINE)}


@pytest.mark.parametrize("dialect", ["ltspice", "ngspice", "spice3", "xyce"])
def test_dialect_golden_and_equal_values(dialect):
    text = etch_circuit.spice(DOC, parts=CT + ["R6", "L1", "D1"], name="CT_IN", dialect=dialect)["netlist"]
    golden = GOLDEN / f"ct_{dialect}.cir"
    assert text == golden.read_text(encoding="utf-8"), f"regenerate {golden} if the change is intended"
    reference = etch_circuit.spice(DOC, parts=CT + ["R6", "L1", "D1"], name="CT_IN")["netlist"]
    assert _values(text) == _values(reference) and len(_values(text)) == 7
    if dialect == "spice3":
        statements = [line for line in text.splitlines() if not line.startswith("*")]
        assert not any(";" in line or "$" in line for line in statements)


def test_dialect_alias_and_unknown():
    assert etch_circuit.spice(DOC, parts=CT, dialect="fastspice")["dialect"] == "ltspice"
    with pytest.raises(etch_circuit.CircuitError, match="valid: ltspice"):
        etch_circuit.spice(DOC, parts=CT, dialect="pspice")


def test_cli_exit_codes(tmp_path):
    export = tmp_path / "export.json"
    export.write_text(json.dumps(DOC), encoding="utf-8")
    run = lambda *a: subprocess.run([sys.executable, "-m", "etch_for_altium.etch_cli", *a], capture_output=True, text=True,
                                   env=cli_env())
    assert run("spice", str(export), "--parts", "R5").returncode == etch_circuit.INCOMPLETE_EXIT
    assert run("spice", str(export), "--parts", "R5", "--allow-incomplete").returncode == 0
    assert run("spice", str(export), "--parts", "R1", "--dialect", "pspice").returncode == 2
    out = run("trace", str(export), "--net", "IN_P", "--depth", "1", "--json")
    assert json.loads(out.stdout)["schema"] == etch_circuit.TRACE_SCHEMA


@pytest.mark.skipif(not shutil.which("ngspice"), reason="ngspice not installed")
def test_ngspice_runs_the_export(tmp_path):
    (tmp_path / "ct.cir").write_text(etch_circuit.spice(DOC, parts=CT, name="CT_IN", dialect="ngspice")["netlist"])
    (tmp_path / "bench.cir").write_text(
        "bench\n.include ct.cir\nX1 VDD FAR N P SDO CT_IN\nVDD VDD 0 3.3\nRP P 0 1e6\nRN N 0 1e6\n.op\n"
        ".control\nrun\nprint v(n)\n.endc\n.end\n")
    out = subprocess.run(["ngspice", "-b", "bench.cir"], cwd=tmp_path, capture_output=True, text=True, timeout=60)
    value = float(re.search(r"v\(n\) = ([-+0-9.e]+)", out.stdout).group(1))
    assert abs(value - 3.3 * (1 / (1 / 10e3 + 1 / 1e6)) / (10e3 + 1 / (1 / 10e3 + 1 / 1e6))) < 1e-3


def test_forced_ports_and_ascii_output():
    result = etch_circuit.spice(DOC, parts=CT, ports=["A_P", "A_N"])
    assert {"A_P", "A_N"} <= {p["net"] for p in result["ports"]} and "plus --port" in result["netlist"]
    assert result["netlist"].isascii() and "+/-2%" in result["netlist"]
    with pytest.raises(etch_circuit.CircuitError, match="ground node"):
        etch_circuit.spice(DOC, parts=CT, ports=["GND"])


# Review U11 findings: edge parts that must go to review instead of a guessed value / node / polarity.
EDGE = {
    "schema": "org.etch.design-export", "version": "1.1.0", "content_sha256": "cd" * 32,
    "project": {"name": "Edge.PrjPcb"},
    "components": {
        "L1": part("L", "4R7", description="Inductor 4.7uH 2A"), "L2": part("L", "4R7"), "C1": part("C", "4R7"),
        "C2": part("C", "0.1"), "C3": part("C", "104"), "L3": part("L", "100"), "C4": part("C", "0.1UF"),
        "C5": part("C", "100NF"), "L4": part("L", "10UH"), "C6": part("C", "1MF"), "C7": part("C", "10uH"),
        "R1": part("R", "1M"), "R2": part("R", "4R7"), "D1": part("1N4148", description="Diode"),
        "D2": part("BAT54", description="Schottky diode"), "JP1": part("Jumper 2p"), "NT1": part("Net tie"),
        "U1": part("IC"),
    },
    "nets": {
        "IN": ["L1.1", "L2.1", "C1.1", "C2.1", "C3.1", "L3.1", "C4.1", "C5.1", "L4.1", "C6.1", "C7.1", "R1.1", "R2.1",
               "D1.K", "D2.1", "JP1.1", "NT1.1", "U1.1"],
        "MID": ["L1.2", "L2.2", "C1.2", "C2.2", "C3.2", "L3.2", "C4.2", "C5.2", "L4.2", "C6.2", "C7.2", "R1.2", "R2.2",
                "D1.A", "D2.3", "JP1.2", "U1.2"],
        "GND": ["NT1.2", "U1.3"], "AGND": ["U1.4"], "VSS": ["U1.5"],
    },
}
ALL = sorted(EDGE["components"])


def test_reactive_values_refuse_r_notation_bare_numbers_and_wrong_units():
    result = etch_circuit.spice(EDGE, parts=ALL, ground=["AGND"])
    status = {e["designator"]: (e["status"], e["value_si"]) for e in result["elements"]}
    for refused in ("L2", "C1", "C2", "C3", "L3", "C7"):
        assert status[refused][0] == "omitted", refused
    assert status["C6"][0] == "omitted"                                   # 1MF = 1e6 F: outside the plausible range
    assert status["L1"] == ("element", 4.7e-6)                            # 4R7 refused, the description says 4.7uH
    assert abs(status["C4"][1] - 1e-7) < 1e-15 and abs(status["C5"][1] - 1e-7) < 1e-15
    assert status["L4"] == ("omitted", None)                              # parallel to L1: a DC loop of inductors
    alone = etch_circuit.spice(EDGE, parts=["L4"], ground=["AGND"])["elements"][0]
    assert alone["status"] == "element" and abs(alone["value_si"] - 1e-5) < 1e-12
    assert status["R1"] == ("element", 1e6) and status["R2"] == ("element", 4.7)   # resistor parsing unchanged
    kinds = {(r.get("designator"), r["kind"]) for r in result["review"]}
    assert ("L1", "value_from_description") in kinds and ("C6", "no_value") in kinds
    from etch_for_altium.netgraph import parse_si
    assert parse_si("4N35") is None and parse_si("10K") == 1e4 and parse_si("1MEG") == 1e6


def test_diode_polarity_by_pin_names_or_stub():
    text = etch_circuit.spice(EDGE, parts=["D1", "D2"], ground=["AGND"])
    assert "D1 MID IN D_D1" in text["netlist"] and "polarity by pin names A=anode K=cathode" in text["netlist"]
    status = {e["designator"]: e["status"] for e in text["elements"]}
    assert status == {"D1": "model_stub", "D2": "stub"}
    assert any(r["designator"] == "D2" and "anode" in r["issue"] for r in text["review"])
    numeric = etch_circuit.spice(DOC, parts=["D1"])["netlist"]
    assert "D1 LX 0 D_D1" not in numeric and "D1 0 LX D_D1" in numeric and "ASSUMED pin 1 = cathode" in numeric


def test_gnd_node_name_is_reserved_when_another_net_is_ground():
    result = etch_circuit.spice(EDGE, parts=["U1", "NT1"], ground=["AGND"])
    assert result["nodes"]["AGND"] == "0" and result["nodes"]["GND"] == "GND_2"
    statements = [line.split(";")[0] for line in result["netlist"].splitlines() if not line.startswith("*")]
    assert not any("GND" in line.split() for line in statements)


def test_jumpers_open_unless_closed_net_ties_short():
    result = etch_circuit.spice(EDGE, parts=["JP1", "NT1"], ground=["AGND"])
    status = {e["designator"]: e["status"] for e in result["elements"]}
    assert status == {"JP1": "omitted", "NT1": "short"} and result["incomplete"] is True
    assert any(r["kind"] == "jumper_open" and "--close JP1" in r["issue"] for r in result["review"])
    closed = etch_circuit.spice(EDGE, parts=["JP1", "NT1"], ground=["AGND"], close=["JP1"])
    assert {e["designator"]: e["status"] for e in closed["elements"]}["JP1"] == "short" and not closed["incomplete"]
    assert "V_JP1 IN MID 0" in closed["netlist"]


def test_auto_ground_only_plain_names():
    lone_vss = etch_circuit.spice({**EDGE, "nets": {"A": ["U1.1"], "VSS": ["U1.5"]}}, parts=["U1"])
    assert lone_vss["ground"] == [] and any(r["kind"] == "ground" and "VSS" in r["issue"] for r in lone_vss["review"])
    sense = etch_circuit.spice({**EDGE, "nets": {"A": ["U1.1"], "GND_SENSE": ["U1.5"]}}, parts=["U1"])
    assert sense["ground"] == []
    agnd = etch_circuit.spice({**EDGE, "nets": {"A": ["U1.1"], "AGND": ["U1.5"]}}, parts=["U1"])
    assert agnd["ground"] == ["AGND"]
    both = etch_circuit.spice(EDGE, parts=["U1"])
    assert both["ground"] == ["GND"] and any(r["kind"] == "ground" for r in both["review"])


def test_default_stop_kinds_and_none_and_unknown(tmp_path):
    default = {row["designator"] for row in etch_circuit.trace(DOC, nets=["IN_N"], depth=3)["parts"]}
    walked = {row["designator"] for row in etch_circuit.trace(DOC, nets=["IN_N"], depth=3, stop_kinds=["none"])["parts"]}
    assert "R7" not in default and "R7" in walked                        # R7 is reachable only through connector J1
    assert etch_circuit.trace(DOC, nets=["IN_N"])["stop_kinds"] == ["connector", "ic"]
    with pytest.raises(etch_circuit.CircuitError, match="unknown --stop-kinds chip"):
        etch_circuit.trace(DOC, nets=["IN_N"], stop_kinds=["ic,chip"])
    with pytest.raises(etch_circuit.CircuitError, match="cannot be combined"):
        etch_circuit.trace(DOC, nets=["IN_N"], stop_kinds=["none,ic"])
    assert {"R7"} <= set(etch_circuit.spice(DOC, nets=["IN_N"], depth=3, stop_kinds=["none"])["parts"])
    export = tmp_path / "export.json"
    export.write_text(json.dumps(DOC), encoding="utf-8")
    bad = subprocess.run([sys.executable, "-m", "etch_for_altium.etch_cli", "trace", str(export), "--net", "IN_N",
                          "--stop-kinds", "chip"], capture_output=True, text=True, env=cli_env())
    assert bad.returncode == 2 and "unknown --stop-kinds" in bad.stderr


def test_supply_names_without_false_positives():
    from etch_for_altium.netgraph import net_role
    for net in ("+3V3", "5V", "-12V", "3V3_ADC", "+3V3_ADC_A", "VCC", "+VCC", "AVDD", "VBUS", "VIN", "VREF"):
        assert net_role(net) == ("supply", "supply-like name"), net
    for net in ("+IN", "-IN_L", "-OUT", "3V3_EN", "5V_PG", "VIN_SENSE", "VCC_EN", "VDD_OK", "VBUS_DET", "SDO"):
        assert net_role(net) is None, net


def test_ground_glob_merging_several_or_odd_nets_is_reviewed():
    merged = etch_circuit.spice(EDGE, parts=["U1"], ground=["*GND"])
    assert merged["ground"] == ["AGND", "GND"]
    assert any(r["kind"] == "ground" and "merges AGND, GND" in r["issue"] for r in merged["review"])
    odd = etch_circuit.spice(EDGE, parts=["U1"], ground=["VSS"])
    assert not any(r["kind"] == "ground" and "--ground merges" in r["issue"] for r in odd["review"])
    shield = etch_circuit.spice({**EDGE, "nets": {**EDGE["nets"], "SHIELD": ["U1.6"]}}, parts=["U1"], ground=["SHIELD"])
    assert any("not a plain ground: SHIELD" in r["issue"] for r in shield["review"])


LOOPS = {
    "schema": "org.etch.design-export", "version": "1.1.0", "content_sha256": "ef" * 32, "project": {"name": "Loops"},
    "components": {"R1": part("R", "0R"), "R2": part("R", "0"), "R3": part("R", "0R"), "L1": part("L", "10uH"),
                   "L2": part("L", "1uH"), "C1": part("C", "100nF"),
                   "U1": part("IC"), "U2": part("IC")},
    "nets": {"A": ["R1.1", "R2.1", "R3.1", "R3.2", "L1.1", "U1.+", "C1.1"], "B": ["R1.2", "R2.2", "L1.2", "U1.-"],
             "C": ["L2.1", "C1.2"], "GND": ["L2.2", "U1._"],
             **{f"W{i:02d}": [f"U2.{i}"] for i in range(1, 31)}},
}


def test_zero_volt_and_inductor_loops_are_dropped_with_review():
    result = etch_circuit.spice(LOOPS, parts=["R1", "R2", "R3", "L1"], ground=["GND"])
    status = {e["designator"]: e["status"] for e in result["elements"]}
    assert status == {"R1": "short", "R2": "omitted", "R3": "omitted", "L1": "omitted"}
    kinds = {r["designator"]: r["kind"] for r in result["review"]}
    assert kinds == {"R2": "redundant_short", "R3": "redundant_short", "L1": "dc_loop"} and result["incomplete"]
    shorts_only = etch_circuit.spice(LOOPS, parts=["R1", "R2"], ground=["GND"])
    assert not shorts_only["incomplete"]


def test_leak_option_and_unique_stub_pins_and_wrapping():
    leaky = etch_circuit.spice(LOOPS, parts=["L2", "C1"], ground=["GND"], leak=1e12)["netlist"]
    assert "Rleak_C C 0 1e+12" in leaky and "Rleak_A A 0 1e+12" in leaky and "Rleak_0" not in leaky
    with pytest.raises(etch_circuit.CircuitError, match="--leak"):
        etch_circuit.spice(LOOPS, parts=["L2"], leak=0)
    stub = etch_circuit.spice(LOOPS, parts=["U1"], ground=["GND"])["netlist"]
    assert ".subckt STUB_U1 p_ p__2 p__3" in stub
    wide = etch_circuit.spice(LOOPS, parts=["U2"], ground=["GND"], name="WIDE")["netlist"]
    assert max(len(line) for line in wide.splitlines()) <= etch_circuit.WIDTH
    assert "\n+ " in wide and "W30" in wide


@pytest.mark.skipif(not shutil.which("ngspice"), reason="ngspice not installed")
@pytest.mark.parametrize("dialect", ["ltspice", "ngspice", "spice3", "xyce"])
def test_ngspice_parses_wrapped_leaky_netlists(tmp_path, dialect):
    text = etch_circuit.spice(LOOPS, parts=["U2", "L2", "C1"], ground=["GND"], name="WIDE", dialect=dialect,
                              leak=1e12)["netlist"]
    (tmp_path / "w.cir").write_text(text)
    ports = re.search(r"^\.subckt WIDE (.*?)\n(?!\+)", text, re.MULTILINE | re.DOTALL).group(1).replace("\n+", " ").split()
    (tmp_path / "bench.cir").write_text(f"bench\n.include w.cir\nX1 {' '.join(ports)} WIDE\nVA {ports[0]} 0 1\n"
                                        ".op\n.control\nrun\nprint v(x1.c)\n.endc\n.end\n")
    out = subprocess.run(["ngspice", "-b", "bench.cir"], cwd=tmp_path, capture_output=True, text=True, timeout=60)
    assert "error" not in (out.stdout + out.stderr).lower() and re.search(r"v\(x1\.c\) = ", out.stdout), out.stdout[-800:]


def test_depth_zero_empty_selection_and_tie_break():
    with pytest.raises(etch_circuit.CircuitError, match="depth >= 1"):
        etch_circuit.spice(DOC, nets=["IN_N"], depth=0)
    with pytest.raises(etch_circuit.CircuitError, match="selection is empty"):
        lonely = {**DOC, "components": {}, "nets": {"X": []}}
        etch_circuit.select(lonely, etch_circuit.Netlist(lonely), nets=["X"])
    assert sorted(["R1", "R01", "gnd", "GND"], key=etch_circuit._natural) == ["GND", "gnd", "R01", "R1"]
    names = etch_circuit._node_names(["gnd_x", "GND_X"], set())
    assert names == {"GND_X": "GND_X", "gnd_x": "gnd_x_2"}


def test_mcp_spice_is_read_only():
    from etch_for_altium import mcp_server
    tool = next(t for t in mcp_server.TOOLS if t["name"] == "etch_spice")
    assert "out" not in tool["inputSchema"]["properties"] and mcp_server._annotated(tool)["annotations"]["readOnlyHint"] is True


def test_close_only_two_pin_jumpers_and_value_unit_checks():
    from etch_for_altium.netgraph import net_role, parse_value
    for bad in (["C4"], ["NT1"], ["U*"]):
        with pytest.raises(etch_circuit.CircuitError, match="only closes jumpers"):
            etch_circuit.spice(EDGE, parts=["JP1", "C4", "U1"], ground=["AGND"], close=bad)
    three = {**EDGE, "components": {**EDGE["components"], "JP2": part("Jumper 3p")},
             "nets": {**EDGE["nets"], "IN": EDGE["nets"]["IN"] + ["JP2.1"], "MID": EDGE["nets"]["MID"] + ["JP2.2"],
                      "AGND": ["U1.4", "JP2.3"]}}
    result = etch_circuit.spice(three, parts=["JP2"], ground=["AGND"], close=["JP2"])
    assert result["incomplete"] and {e["designator"]: e["status"] for e in result["elements"]}["JP2"] == "omitted"
    assert any(r["kind"] == "jumper_open" and "3-pin" in r["issue"] for r in result["review"])
    assert parse_value("resistor", "100NF") is None and parse_value("resistor", "10uH") is None
    assert parse_value("resistor", "1M") == 1e6 and parse_value("resistor", "4k7") == 4700
    milli = {**EDGE, "components": {**EDGE["components"], "C9": part("C", "1m")},
             "nets": {**EDGE["nets"], "IN": EDGE["nets"]["IN"] + ["C9.1"], "MID": EDGE["nets"]["MID"] + ["C9.2"]}}
    m = etch_circuit.spice(milli, parts=["C9"], ground=["AGND"])
    assert any(r["kind"] == "ambiguous_milli" for r in m["review"]) and not m["incomplete"]
    for net in ("+V", "-VS", "+VA", "-V_BIAS", "VPOS", "VNEG"):
        assert net_role(net) == ("supply", "supply-like name"), net
    for net in ("+VOUT", "+IN", "VSENSE"):
        assert net_role(net) is None, net


def test_trace_takes_a_pin_in_either_spelling():
    for spelling in ("R1-1", "R1.1"):
        by_net = etch_circuit.trace(LOOPS, nets=[spelling], depth=0)
        by_part = etch_circuit.trace(LOOPS, parts=[spelling], depth=0)
        assert by_net["start"]["nets"] == ["A"] and by_part["start"]["parts"] == ["R1"]
