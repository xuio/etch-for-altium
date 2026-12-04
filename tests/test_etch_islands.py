"""etch islands / netgraph over synthetic export documents (no Altium)."""
from __future__ import annotations

import json
import subprocess
import sys
from pathlib import Path

import pytest

from etch_for_altium import etch_islands, netgraph


def part(comment="", description="", value=None, fitted=True, library_reference="", **parameters):
    params = dict(parameters)
    if value is not None:
        params["Value"] = value
    return {"comment": comment, "description": description, "library_reference": library_reference,
            "footprint": "", "fitted": fitted, "parameters": params}


def design(components, nets):
    return {"schema": "org.etch.design-export", "components": components, "nets": nets}


def isolated_board():
    """GND side: U1 (MCU) + R1 10k; ISO side: GND_ISO via U3 (isolator); C1 barrier cap; J1 on each side."""
    return design(
        {"U1": part("STM32", "MCU"), "R1": part("10k", value="10k"), "U2": part("ISO7741", "Quad digital isolator"),
         "U3": part("THVD", "RS-485 transceiver"), "C1": part("1nF", "CAP Y2", value="1n"),
         "J1": part("HDR", "Header 2 pin"), "J2": part("TB", "Terminal block 2 pin")},
        {"GND": ["U1.1", "R1.2", "U2.2", "C1.2", "J1.2"], "VCC": ["U1.2", "U2.1", "J1.1"], "SIG": ["U1.3", "R1.1", "U2.3"],
         "GND_ISO": ["U2.5", "U3.1", "C1.1", "J2.2"], "VISO": ["U2.6", "U3.2"], "BUS": ["U3.3", "J2.1"],
         "ISIG": ["U2.4", "U3.4"]})


def summary_parts(report, island):
    return sorted(p.split(" ")[0] for row in report["summary"] if row["island"] == island for p in row["parts"])


def test_parse_si():
    assert netgraph.parse_si("2.2M") == pytest.approx(2.2e6)
    assert netgraph.parse_si("2M2") == pytest.approx(2.2e6)
    assert netgraph.parse_si("4k7") == pytest.approx(4700)
    assert netgraph.parse_si("0R") == 0
    assert netgraph.parse_si("100nF") == pytest.approx(1e-7)
    assert netgraph.parse_si("1.5n 500V") == pytest.approx(1.5e-9)
    assert netgraph.parse_si("1 MOhm") == pytest.approx(1e6)
    assert netgraph.parse_si("DNP") is None
    assert netgraph.parse_si("STM32F4") is None


def test_value_from_description_when_comment_is_a_part_number():
    nl = netgraph.Netlist(design({"R1": part("RC0805-2M2", "RES 2.2 MOhms 1% 0805")}, {"A": ["R1.1"], "B": ["R1.2"]}))
    assert nl.parts["R1"].value == pytest.approx(2.2e6)


def test_isolator_splits_two_islands():
    report = etch_islands.analyse(isolated_board())
    names = {i["name"] for i in report["islands"] if i["significant"]}
    assert names == {"GND", "GND_ISO"}
    assert summary_parts(report, "GND_ISO") == ["C1", "U2"]
    assert report["parts"]["U2"]["kind"] == "isolator" and report["parts"]["U2"]["role"] == "bridge"
    iso = next(i for i in report["islands"] if i["name"] == "GND_ISO")
    assert iso["connectors"] == {"J2": ["1", "2"]}
    assert report["parts"]["U3"]["role"] == "merge"


def test_zero_ohm_merges_and_high_value_resistor_bridges():
    doc = design({"R1": part("0R", value="0R"), "R2": part("2.2M", value="2.2M"), "U1": part("IC"), "U2": part("IC")},
                 {"GND": ["U1.1", "R1.1", "R2.1"], "GND2": ["R1.2", "U2.1"], "HV": ["R2.2", "U2.2"]})
    report = etch_islands.analyse(doc)
    assert [i["name"] for i in report["islands"] if i["significant"]] == ["GND"]      # 0R merged GND2 and HV via U2
    doc["nets"]["HV"] = ["R2.2", "U3.1"]
    doc["components"]["U3"] = part("IC")
    doc["nets"]["HV_GND"] = ["U3.2"]
    report = etch_islands.analyse(doc)
    assert summary_parts(report, "HV_GND") == ["R2"]
    assert "r-bridge 1M" in report["parts"]["R2"]["reason"]
    assert etch_islands.analyse(doc, r_bridge=etch_islands.parse_threshold("4.7M"))["summary"] == []


def test_resistor_chain_is_one_barrier():
    doc = design({"U1": part("IC"), "U2": part("IC"), "R1": part(value="2.2M"), "R2": part(value="2.2M")},
                 {"GND": ["U1.1", "R1.1"], "MID": ["R1.2", "R2.1"], "HV_GND": ["R2.2", "U2.1"], "HV": ["U2.2"]})
    report = etch_islands.analyse(doc)
    assert summary_parts(report, "HV_GND") == ["R1", "R2"]
    assert report["barriers"][0]["via_floating"]


def test_connector_pins_do_not_merge():
    doc = design({"J1": part("CONN", "Connector 2 pin"), "U1": part("IC"), "U2": part("IC")},
                 {"GND": ["J1.1", "U1.1"], "GND_EXT": ["J1.2", "U2.1"]})
    report = etch_islands.analyse(doc)
    assert {i["name"] for i in report["islands"] if i["significant"]} == {"GND", "GND_EXT"}
    assert report["split_connectors"] == [{"part": "J1", "islands": ["I1", "I2"], "names": ["GND", "GND_EXT"]}]


def test_parameter_and_rules_override(tmp_path):
    doc = isolated_board()
    doc["components"]["U2"] = part("XYZ123", "Quad buffer")       # no keyword: merges both sides
    report = etch_islands.analyse(doc)
    assert [i["name"] for i in report["islands"] if i["significant"]] == ["GND"]
    doc["components"]["U2"]["parameters"]["ETCH_ISOLATION"] = "bridge"
    report = etch_islands.analyse(doc)
    assert summary_parts(report, "GND_ISO") == ["C1", "U2"]
    assert report["parts"]["U2"]["source"] == "parameter"
    rules = tmp_path / "rules.yaml"
    rules.write_text("parts:\n  U2: merge\n  'lib:ycap*': open\n", encoding="utf-8")
    doc["components"]["C1"]["library_reference"] = "YCAP_1n"
    report = etch_islands.analyse(doc, rules=etch_islands.load_rules(rules))
    assert report["parts"]["U2"]["source"] == "rules" and report["parts"]["U2"]["role"] == "merge"
    assert report["parts"]["C1"]["role"] == "open"
    with pytest.raises(etch_islands.IslandsError):
        etch_islands.analyse(doc, rules=[("U2", "teleporter")])


def test_unclassified_and_rj45_review():
    doc = design({"ZZ1": part("?"), "X1": part("RJ45", "CONN MOD JACK RJ45 SHIELDED"), "U1": part("IC")},
                 {"GND": ["ZZ1.1", "U1.1", "X1.SH"], "A": ["ZZ1.2", "X1.1"]})
    report = etch_islands.analyse(doc)
    issues = {row["part"]: row["issue"] for row in report["review"]}
    assert "unclassified" in issues["ZZ1"] and report["parts"]["ZZ1"]["role"] == "merge"
    assert "magnetics" in issues["X1"]
    doc["components"]["X1"]["description"] = "RJ45 jack with integrated magnetics"
    report = etch_islands.analyse(doc)
    assert report["parts"]["X1"]["kind"] == "magnetics_connector" and "X1" not in {r["part"] for r in report["review"]}


def test_not_fitted_part_is_open():
    doc = design({"R1": part(value="0R", fitted=False), "U1": part("IC"), "U2": part("IC")},
                 {"GND": ["U1.1", "R1.1"], "GND_B": ["R1.2", "U2.1"]})
    report = etch_islands.analyse(doc)
    assert report["parts"]["R1"]["role"] == "open"
    assert len([i for i in report["islands"] if i["significant"]]) == 2


def test_cli_on_saved_export(tmp_path):
    path = tmp_path / "board.json"
    path.write_text(json.dumps(isolated_board()), encoding="utf-8")
    root = Path(__file__).resolve().parents[1]
    run = subprocess.run([sys.executable, "-m", "etch_for_altium.etch_cli", "islands", str(path)], capture_output=True,
                         text=True, env={"PYTHONPATH": str(root / "src"), "PATH": "/usr/bin:/bin"}, check=False)
    assert run.returncode == 0, run.stderr
    assert "GND_ISO -> GND : C1 (capacitor 1n), U2 (isolator)" in run.stdout
    run = subprocess.run([sys.executable, "-m", "etch_for_altium.etch_cli", "islands", str(path), "--json",
                          "--r-bridge", "nonsense"], capture_output=True, text=True,
                         env={"PYTHONPATH": str(root / "src"), "PATH": "/usr/bin:/bin"}, check=False)
    assert run.returncode == 2 and "ISLANDS_" in run.stderr


# --- review fixes (sessionH2): one test per finding, cases from the independent review probes ---

def test_f1_mains_inlet_to_transformer_and_ycap_is_a_barrier():
    """J1 L/N only reach T1 and a Y-cap: L and N are islands, the barrier to the secondary GND is listed."""
    doc = design({"J1": part("Inlet"), "CY1": part("2.2nF", "Y1 cap"), "T1": part("Trafo", "Transformer"),
                  "D1": part("Bridge", "rectifier"), "U1": part("LDO"), "J2": part("XLR"),
                  "R1": part("1M", value="1M"), "R2": part("1M", value="1M")},
                 {"L": ["J1.1", "T1.1", "CY1.1"], "N": ["J1.2", "T1.2"], "SEC_A": ["T1.3", "D1.1"],
                  "SEC_B": ["T1.4", "D1.2"], "GND": ["D1.3", "U1.2", "CY1.2", "J2.1", "R2.2"], "V5": ["D1.4", "U1.1"],
                  "MID": ["R1.2", "R2.1"], "VX": ["R1.1", "U1.3"]})
    report = etch_islands.analyse(doc)
    names = {i["name"] for i in report["islands"] if i["significant"]}
    assert {"GND", "L", "N"} <= names and "MID" not in names          # divider midpoint stays floating
    assert summary_parts(report, "L") == ["CY1", "T1"] and summary_parts(report, "N") == ["T1"]
    text = "\n".join(etch_islands.format_text(report))
    assert "connectors J1.1" in text and "connectors J1.2" in text and "connectors J2.1" in text


def test_f2_parse_si_is_anchored():
    for bad in ("0603WAF1004T5E", "1206 2M2", "4N35", "1,000", "1k-10k", "10k1%", "STM32F4"):
        assert netgraph.parse_si(bad) is None, bad
    for text, value in (("2.2e6", 2.2e6), ("1meg", 1e6), ("1MEG", 1e6), ("1 Meg", 1e6), ("1m", 1e-3), ("R47", 0.47),
                        ("1,5k", 1500), ("10k/1%", 1e4), ("100n/250V", 1e-7), ("220p 250VAC", 2.2e-10),
                        ("1uF_16V", 1e-6), ("2.2 MΩ", 2.2e6), ("1M0", 1e6)):
        assert netgraph.parse_si(text) == pytest.approx(value), text
    with pytest.raises(etch_islands.IslandsError):
        etch_islands.parse_threshold("2.2Mx")
    assert etch_islands.parse_threshold("2.2e6") == pytest.approx(2.2e6)
    # An MPN-as-comment 1M resistor across the barrier: description value, bridge, review.
    doc = design({"U1": part("MCU"), "U2": part("Si8641"), "R9": part("0603WAF1004T5E", "RES 1M OHM 1% 0603"),
                  "U3": part("ADC")},
                 {"GND": ["U1.1", "U2.1", "R9.1"], "GND_ISO": ["U2.2", "U3.1", "R9.2"], "V": ["U3.2", "U2.3"]})
    report = etch_islands.analyse(doc)
    assert report["parts"]["R9"]["role"] == "bridge" and report["parts"]["R9"]["value_si"] == pytest.approx(1e6)
    assert summary_parts(report, "GND_ISO") == ["R9", "U2"]
    assert any(r["part"] == "R9" and "not parsed" in r["issue"] for r in report["review"])


def test_f3_isolator_families_and_ground_merge_safety_net():
    for comment, desc, kind in (("4N35", "", "optocoupler"), ("EL817", "", "optocoupler"), ("FOD817", "", "optocoupler"),
                                ("MOC3021", "", "optocoupler"), ("H11L1", "", "optocoupler"),
                                ("UCC21520", "4A/6A 5.7kVrms dual-channel gate driver", "isolator"),
                                ("AMC1301", "", "isolator"), ("X1", "reinforced isolated amp", "isolator")):
        assert netgraph.classify("U1", {"comment": comment, "description": desc})[0] == kind, comment
    doc = design({"U1": part("MCU"), "U2": part("4N35"), "U3": part("ADC")},
                 {"GND": ["U1.1", "U2.1"], "GND_ISO": ["U2.4", "U3.1"], "X": ["U3.2", "U2.5"]})
    assert {i["name"] for i in etch_islands.analyse(doc)["islands"] if i["significant"]} == {"GND", "GND_ISO"}
    # 0 ohm across the barrier: merged, but loudly reviewed.
    doc = design({"U1": part("MCU"), "U2": part("ISO7741", "Digital isolator"), "R5": part("0R", value="0R")},
                 {"GND": ["U1.1", "U2.1", "R5.1"], "PE": ["U2.2", "R5.2"]})
    report = etch_islands.analyse(doc)
    row = next(r for r in report["review"] if r["part"] == "R5")
    assert row["ground_merge"] and row["nets"] == ["GND", "PE"] and "merges two ground-like nets" in row["issue"]
    assert any(line.startswith("WARNING R5 merges two ground-like nets") for line in etch_islands.format_text(report))


def test_f4_prefix_fallbacks_relay_ps_fuse_holder():
    assert netgraph.classify("RL1", {"description": "SPDT"})[0] == "relay"
    assert netgraph.classify("RLY2", {})[0] == "relay" and netgraph.classify("REL3", {})[0] == "relay"
    assert netgraph.classify("PS1", {"description": "Isolated DC/DC converter 5V"})[0] == "isolator"
    assert netgraph.classify("PS2", {"description": "Buck module"})[0] == "ic"
    assert netgraph.classify("XF1", {"description": "Fuse holder 5x20"})[0] == "fuse"
    doc = design({"J1": part("Inlet"), "XF1": part("", "Fuse holder"), "RL1": part("G5V-1", "Relay SPDT"),
                  "U1": part("MCU")},
                 {"L": ["J1.1", "XF1.1"], "L_FUSED": ["XF1.2", "RL1.3"], "COIL": ["RL1.1", "U1.1"],
                  "GND": ["RL1.2", "U1.2"], "LOAD": ["RL1.4"]})
    report = etch_islands.analyse(doc)
    assert report["parts"]["RL1"]["role"] == "bridge" and report["parts"]["XF1"]["role"] == "merge"
    island = next(i for i in report["islands"] if "L" in i["nets"])
    assert "L_FUSED" in island["nets"]
    assert any(r["part"] == "RL1" and "relay" in r["issue"] for r in report["review"])


def test_f5_isolator_regex_not_too_broad():
    for desc in ("Isolated flyback controller", "Flyback controller for isolated power supplies", "Nonisolated buck",
                 "Non-isolated buck converter", "LDO regulator 3.3V, isolated tab"):
        assert netgraph.classify("U1", {"description": desc})[0] == "ic", desc
    for desc in ("Digital isolator", "Isolation amplifier", "Isolated gate driver", "Isolated RS-485 transceiver",
                 "Isolated DC-DC converter", "Gate driver, isolated"):
        assert netgraph.classify("U1", {"description": desc})[0] == "isolator", desc


def test_f6_clamps_bridge_and_show_in_barrier():
    assert netgraph.classify("D1", {"description": "TVS DIODE 3.6VWM"})[0] == "clamp"
    assert netgraph.classify("GDT1", {})[0] == "clamp"
    doc = design({"U1": part("MCU"), "U2": part("ISO7741", "Digital isolator"), "RV1": part("", "VARISTOR 430V"),
                  "D9": part("", "TVS diode"), "U3": part("ADC")},
                 {"GND": ["U1.1", "U2.1", "D9.1"], "GND_ISO": ["U2.2", "U3.1", "D9.2"], "L": ["RV1.1", "U3.2"],
                  "PE": ["RV1.2"]})
    report = etch_islands.analyse(doc)
    assert report["parts"]["RV1"]["role"] == "bridge" and report["parts"]["D9"]["kind"] == "clamp"
    to_gnd = next(r for r in report["summary"] if r["island"] == "GND_ISO" and r["to"] == ["GND"])
    assert sorted(p.split(" ")[0] for p in to_gnd["parts"]) == ["D9", "U2"]
    assert any(r["to"] == ["PE"] and r["parts"] == ["RV1 (varistor)"] for r in report["summary"])
    assert not any(r.get("ground_merge") for r in report["review"])


def test_f7_main_island_prefers_plain_ground_and_warns():
    doc = design({"U1": part("MCU"), "U2": part("Si8641"), "U3": part("ADC"), "U4": part("ADC2")},
                 {"DGND": ["U1.1", "U2.1"], "GND_ISO": ["U2.2", "U3.1", "U4.1"], "A": ["U3.2", "U4.2", "U2.3"]})
    report = etch_islands.analyse(doc)
    main = next(i for i in report["islands"] if i["main"])
    assert main["name"] == "DGND" and report["warnings"] == []
    doc = design({"U1": part("MCU"), "U2": part("Si8641"), "U3": part("ADC")},
                 {"AGND": ["U1.1", "U2.1"], "DGND": ["U2.2", "U3.1", "U3.3"], "A": ["U3.2", "U2.3"]})
    report = etch_islands.analyse(doc)
    assert report["warnings"] and "--main" in report["warnings"][0] and "AGND" in report["warnings"][0]
    assert any(line.startswith("WARNING: no net named GND") for line in etch_islands.format_text(report))


def test_f8_classify_does_not_mutate_netlist_and_comment_rule_matches_comment():
    doc = design({"U1": part("MYISO", "something", value="X"), "U2": part("MCU")},
                 {"GND": ["U1.1", "U2.1"], "GND_ISO": ["U1.2"]})
    netlist = netgraph.Netlist(doc)
    classes = etch_islands.classify_parts(netlist, rules=[("comment:MYISO", "isolator")])
    assert classes["U1"]["kind"] == "isolator" and netlist.parts["U1"].kind == "ic"
    assert netlist.match("comment:myiso") == ["U1"]


def test_f9_mcp_inline_rules_win_and_no_cache(tmp_path, monkeypatch):
    from etch_for_altium import mcp_server
    path = tmp_path / "board.json"
    path.write_text(json.dumps(isolated_board()), encoding="utf-8")
    rules = tmp_path / "rules.json"
    rules.write_text(json.dumps({"U2": "merge"}), encoding="utf-8")
    result = mcp_server._daily_islands(None, {"project": str(path), "rules": {"U2": "isolator"},
                                              "rules_path": str(rules)}, None)
    assert result["parts"]["U2"]["role"] == "bridge"
    tool = next(t for t in mcp_server.DAILY_TOOLS + mcp_server.TOOLS if t["name"] == "etch_islands")
    assert "no_cache" in tool["inputSchema"]["properties"]


# --- sessionH3 delta review (h1..h9) ---

def test_h1_standard_numbers_and_reinforced_esd_are_not_isolators():
    for desc in ("TJA1051 CAN transceiver ISO11898-2", "L9637D ISO9141", "LIN transceiver ISO17987",
                 "load dump protection ISO7637-2", "SN65HVD230 CAN, reinforced ESD", "reinforced plastic housing buck"):
        assert netgraph.classify("U1", {"description": desc})[0] == "ic", desc
    for comment in ("ISO7741", "ISOW7841", "ISO1050", "ISO5852S", "ISO121"):
        assert netgraph.classify("U1", {"comment": comment})[0] == "isolator", comment
    assert netgraph.classify("U1", {"description": "reinforced isolation quad channel"})[0] == "isolator"


def test_h2_missed_isolators_and_narrow_not_isolator():
    for desc in ("AQY212EH PhotoMOS", "TLP3547 photorelay", "SSR 1A", "PVT412", "G3VM-61A1", "CPC1017N",
                 "AQV252G"):
        assert netgraph.classify("U1", {"description": desc})[0] == "relay", desc
    for desc in ("DGTL ISO 5KV 4CH GEN PURP 16SOIC", "5000VRMS 2ch", "Isolated module 5V", "iCoupler 2ch",
                 "isoPower DC-DC", "IL717-3E", "CA-IS3720", "π121U31", "ISOM8710", "PS2801-1", "VO615A", "EL357N",
                 "KPC357", "AMC3330", "B0505S-1WR3", "R1SE-0505", "DC/DC converter 1W 5V isolated",
                 "5kV isolation amplifier", "Isolated CAN transceiver with integrated controller",
                 "Isolated gate driver with PWM input", "Isolated 1W DC-DC regulator module",
                 "ACS712ELCTR-05B", "Hall effect current sensor 20A"):
        assert netgraph.classify("U1", {"description": desc})[0] == "isolator", desc
    for desc in ("Isolated flyback controller", "Isolated flyback regulator", "AMC7836 analog monitor"):
        assert netgraph.classify("U1", {"description": desc})[0] == "ic", desc
    doc = design({"U1": part("MCU"), "U2": part("ACS712ELCTR-05B", "current sensor"), "J1": part("TB", "Terminal block")},
                 {"GND": ["U1.1", "U2.5"], "OUT": ["U1.2", "U2.6"], "IP_P": ["U2.1", "J1.1"], "IP_N": ["U2.3", "J1.2"]})
    report = etch_islands.analyse(doc)
    assert any(r["part"] == "U2" and "hall" in r["issue"] for r in report["review"])
    report = etch_islands.analyse(design({"U1": part("MCU"), "K1": part("AQY212EH", "PhotoMOS")},
                                         {"GND": ["U1.1", "K1.2"], "A": ["U1.2", "K1.1"], "LOAD": ["K1.3", "K1.4"]}))
    assert report["parts"]["K1"]["role"] == "bridge" and any(r["part"] == "K1" for r in report["review"])


def test_h3_structural_ground_merge_net():
    for net, cls in (("GND", "plain"), ("AGND", "plain"), ("24V_RTN", "plain"), ("ISO_0V", "ISO"), ("0V_ISO", "ISO"),
                     ("ISO_RTN", "ISO"), ("GND_ISO2", "ISO2"), ("HV_GND", "HV"), ("PE", "shield"), ("VCC", None)):
        assert etch_islands.ground_class(net) == cls, net
    # A missed PhotoMOS (unclassified -> merge) plus a 0R chain across GND / GND_ISO: warned with the path.
    doc = design({"U1": part("MCU"), "U2": part("ISO7741", "Digital isolator"), "U5": part("XYZ123", "switch"),
                  "R1": part("0R", value="0R"), "U3": part("ADC")},
                 {"GND": ["U1.1", "U2.1", "U5.1"], "MID": ["U5.2", "R1.1"], "GND_ISO": ["R1.2", "U2.2", "U3.1"]})
    report = etch_islands.analyse(doc)
    row = next(r for r in report["review"] if r.get("ground_merge"))
    assert row["nets"] == ["GND", "GND_ISO"] and row["path"] == ["U5", "R1"]
    assert any(line.startswith("WARNING U5 merges two ground-like nets") and "R1" in line
               for line in etch_islands.format_text(report))
    # AGND/DGND alone: no warning. A choke on a plain pair: no warning; a choke into GND_ISO: worded as a winding path.
    doc = design({"U1": part("MCU"), "R1": part("0R", value="0R"), "L1": part("CMC", "Common mode choke")},
                 {"AGND": ["U1.1", "R1.1"], "DGND": ["R1.2", "L1.1"], "GND_P": ["L1.2"]})
    assert not any(r.get("ground_merge") for r in etch_islands.analyse(doc)["review"])
    doc = design({"U1": part("MCU"), "L1": part("CMC", "Common mode choke")}, {"GND": ["U1.1", "L1.1"], "GND_ISO": ["L1.2"]})
    row = next(r for r in etch_islands.analyse(doc)["review"] if r.get("ground_merge"))
    assert row["path"] == ["L1"] and "DC path via winding" in row["issue"]


def test_h4_dnp_value_never_merges():
    for text in ("0R DNP", "DNP", "10k NC", "N/C", "NF", "1k no pop", "DNF"):
        assert netgraph.parse_si(text) is None, text
    assert netgraph.parse_si("100 nF") == pytest.approx(1e-7)
    doc = design({"U1": part("MCU"), "U2": part("ISO7741", "Digital isolator"), "R5": part("0R DNP", value="0R DNP"),
                  "U3": part("ADC")},
                 {"GND": ["U1.1", "U2.1", "R5.1"], "GND_ISO": ["U2.2", "R5.2", "U3.1"]})
    report = etch_islands.analyse(doc)
    assert report["parts"]["R5"]["role"] == "open"
    assert {i["name"] for i in report["islands"] if i["significant"]} == {"GND", "GND_ISO"}
    assert any(r["part"] == "R5" and "fitted flag vs DNP value" in r["issue"] for r in report["review"])


def test_h5_rules_precedence():
    doc = isolated_board()
    netlist = netgraph.Netlist(doc)
    classes = etch_islands.classify_parts(netlist, rules=[("U2", "merge"), ("U*", "open")])
    assert classes["U2"]["role"] == "merge" and classes["U1"]["role"] == "open"
    classes = etch_islands.classify_parts(netlist, rules=[("U2*", "merge"), ("U*", "open")])
    assert classes["U2"]["role"] == "merge"
    with pytest.raises(etch_islands.IslandsError, match="conflicting"):
        etch_islands.classify_parts(netlist, rules=[("U?", "merge"), ("?2", "open")])


def test_h6_mcp_sections_keep_warnings_and_ground_merges(tmp_path):
    from etch_for_altium import mcp_server
    doc = design({"U1": part("MCU"), "R5": part("0R", value="0R"), "U9": part("XYZ", "unknown thing")},
                 {"GND": ["U1.1", "R5.1", "U9.1"], "PE": ["R5.2"]})
    path = tmp_path / "board.json"
    path.write_text(json.dumps(doc), encoding="utf-8")
    result = mcp_server._daily_islands(None, {"project": str(path), "sections": ["summary"]}, None)
    assert "warnings" in result and [r["part"] for r in result["review"]] == ["R5"]


def test_h7_clamps_refine_ic_but_esd_rated_ic_stays_ic():
    for comment in ("SMAJ5.0A", "PESD5V0S1BA", "USBLC6-2SC6", "TPD4E05U06", "SP0503BAHT", "ESD9B5.0ST5G"):
        assert netgraph.classify("U1", {"comment": comment})[0] == "clamp", comment
    assert netgraph.classify("U1", {"description": "RS-485 transceiver, 15kV ESD protection"})[0] == "ic"


def test_h9_si84_mosfet_and_lowercase_milli_resistor():
    assert netgraph.classify("U1", {"description": "Si8410DB MOSFET"})[0] == "ic"
    assert netgraph.classify("Q1", {"comment": "Si8805EDB", "description": "N-channel MOSFET"})[0] == "transistor"
    assert netgraph.classify("U1", {"comment": "Si8641BB-B-IS1"})[0] == "isolator"
    doc = design({"U1": part("MCU"), "R7": part("1m", value="1m"), "U3": part("ADC")},
                 {"GND": ["U1.1", "R7.1"], "HV_SENSE": ["R7.2", "U3.1"]})
    assert any(r["part"] == "R7" and "milli" in r["issue"] for r in etch_islands.analyse(doc)["review"])


def test_n1_pad_only_mains_solder_pads_are_a_cable_exit_not_mechanical():
    """Recheck N1: PAD1 = two solder pads for the mains L/N wires (prefix PAD, no connector keyword). Its pads carry
    nets, so it is a connector; L and N stay apart and both show as cable exits. A real mounting hole (MH1 on GND)
    and a net-less fiducial stay mechanical, and a mechanical part never merges distinct nets."""
    doc = design({"PAD1": {**part("Soldering Pads", "Soldering pads for metal threads or any custom solder connection"),
                           "footprint": "PAD_THT5.08_1x2Pin"},
                  "T1": part("Trafo", "Transformer"), "RV1": part("S10K275", "Varistor"),
                  "D1": part("Bridge", "rectifier"), "U1": part("LDO"), "C1": part("2.2nF", "Y1 cap", value="2.2n"),
                  "MH1": {**part("Hole", "Mounting hole M3"), "footprint": "MountingHole_3.2mm"},
                  "MH2": {**part("Hole", "Mounting hole M3"), "footprint": "MountingHole_3.2mm"},
                  "FID1": part("Fiducial")},
                 {"L": ["PAD1.1", "T1.1", "RV1.1"], "N": ["PAD1.2", "T1.2", "RV1.2"], "SEC_A": ["T1.3", "D1.1"],
                  "SEC_B": ["T1.4", "D1.2"], "GND": ["D1.3", "U1.2", "C1.2", "MH1.1"], "V5": ["D1.4", "U1.1"],
                  "SHIELD": ["MH2.1", "C1.1"], "VX": ["MH2.2", "U1.3"]})
    report = etch_islands.analyse(doc)
    parts = report["parts"]
    assert parts["PAD1"]["kind"] == "connector" and parts["PAD1"]["role"] == "connector", parts["PAD1"]
    assert parts["MH1"]["kind"] == "mechanical" and parts["FID1"]["kind"] == "mechanical"
    assert parts["MH2"]["kind"] == "mechanical" and parts["MH2"]["role"] != "merge"
    by_net = {net: i for i in report["islands"] for net in i["nets"]}
    assert by_net["L"]["id"] != by_net["N"]["id"]                          # never one net
    assert by_net["SHIELD"]["id"] != by_net["VX"]["id"]                    # mechanical MH2 did not merge them
    assert by_net["L"]["connectors"] == {"PAD1": ["1"]} and by_net["N"]["connectors"] == {"PAD1": ["2"]}
    assert any(r["part"] == "MH2" and "unverified bridge" in r["issue"] for r in report["review"])
    text = "\n".join(etch_islands.format_text(report))
    assert "connectors PAD1.1" in text and "connectors PAD1.2" in text
    # MH2 (mechanical on SHIELD + VX) is an unverified bridge on that barrier, never a clean separation
    mh2 = next(b for b in report["bridges"] if b["part"] == "MH2")
    assert mh2["unverified"] and mh2["role"] == "unverified (mechanical, 2 nets)" and parts["MH2"]["role"] == "bridge"
    assert any("MH2" in barrier["parts"] for barrier in report["barriers"]) or len(mh2["islands"]) == 2
    # The rules file still wins: forcing PAD1 back to mechanical keeps L and N apart (no merge), drops the exit
    # and lists PAD1 as an unverified bridge between them.
    forced = etch_islands.analyse(doc, rules=[("PAD1", "mechanical")])
    assert forced["parts"]["PAD1"]["source"] == "rules" and forced["parts"]["PAD1"]["role"] == "bridge"
    by_net = {net: i for i in forced["islands"] for net in i["nets"]}
    assert by_net["L"]["id"] != by_net["N"]["id"] and not by_net["L"]["connectors"]
    assert next(b for b in forced["bridges"] if b["part"] == "PAD1")["unverified"]
    assert etch_islands.analyse(doc, rules=[("PAD*", "connector")])["parts"]["PAD1"]["source"] == "rules"
