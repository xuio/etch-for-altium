"""fpga.pins.compare: constraint parsers (XDC, PDC, CST, LPF), port-to-net mapping and the compare (FpgaPinCompareCore)."""
from __future__ import annotations

import json
import re
import shutil
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
FIXTURES = ROOT / "fixtures/fpga-pins"
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
FORMATS = ("xdc", "pdc", "cst", "lpf")
EXPECTED = {("clk", "A1"), ("led[0]", "A2"), ("led[1]", "B1"), ("uart_tx", "B2"), ("uart_rx", "C1")}

needs_cli = pytest.mark.skipif(not CLI.exists() or shutil.which("dotnet") is None, reason="ProviderDataCli not built")


def run(*args: object) -> dict:
    done = subprocess.run(["dotnet", str(CLI), "fpga-pins-compare", *map(str, args)], capture_output=True, text=True, check=False)
    assert done.returncode == 0, done.stderr
    return json.loads(done.stdout)


def compare(tmp_path: Path, constraint: Path, pins: list[dict] | None = None, net_map: dict | None = None) -> dict:
    spec = json.loads((FIXTURES / "schematic-pins.json").read_text())
    if pins is not None:
        spec["pins"] = pins
    if net_map is not None:
        spec["net_map"] = net_map
    path = tmp_path / "spec.json"
    path.write_text(json.dumps(spec))
    return run("--constraint", constraint, "--spec", path)


def edited(tmp_path: Path, name: str, text: str) -> Path:
    path = tmp_path / name
    path.write_text(text)
    return path


@needs_cli
@pytest.mark.parametrize("fmt", FORMATS)
def test_every_format_reads_the_same_assignments(fmt):
    parsed = run("--constraint", FIXTURES / f"board.{fmt}")
    assert parsed["format"] == fmt
    assert {(row["port"], row["pin"]) for row in parsed["assignments"]} == EXPECTED
    clk = next(row for row in parsed["assignments"] if row["port"] == "clk")
    assert clk["io_standard"] == "LVCMOS33"
    assert clk["line"] > 1  # comment lines are skipped, line numbers kept


@needs_cli
def test_xdc_continuation_keeps_the_first_line():
    led1 = next(row for row in run("--constraint", FIXTURES / "board.xdc")["assignments"] if row["port"] == "led[1]")
    assert led1["line"] == 5 and led1["io_standard"] == "LVCMOS33"


@needs_cli
@pytest.mark.parametrize("fmt", FORMATS)
def test_matching_file_is_clean(tmp_path, fmt):
    result = compare(tmp_path, FIXTURES / f"board.{fmt}")
    assert result["status"] == "match"
    assert result["pins"] == [] and result["conflicts"] == []
    summary = result["summary"]
    assert (summary["matched"], summary["power_pins"], summary["unconnected_pins"], summary["part_pins"]) == (5, 1, 1, 7)
    rules = {row["port"]: (row["rule"], row["case_differs"]) for row in result["matched_pins"]}
    assert rules["clk"] == ("exact", True)          # CLK vs clk: case-insensitive, flagged
    assert rules["led[0]"] == ("bus-index", True)   # led[0] -> led0 = LED0
    assert rules["uart_tx"] == ("exact", False)
    assert [row["pin"] for row in result["matched_pins"]] == ["A1", "A2", "B1", "B2", "C1"]


@needs_cli
def test_swapped_pair_and_missing_pin_report_exactly_those(tmp_path):
    text = (FIXTURES / "board.xdc").read_text()
    text = text.replace("B2 [get_ports uart_tx]", "B2 [get_ports uart_rx]").replace('C1 [get_ports "uart_rx"]', 'C1 [get_ports "uart_tx"]')
    text = text.replace("set_property PACKAGE_PIN A1 [get_ports clk]\n", "")
    result = compare(tmp_path, edited(tmp_path, "swapped.xdc", text))
    assert result["status"] == "mismatch"
    rows = {row["pin"]: row for row in result["pins"]}
    assert set(rows) == {"A1", "B2", "C1"}
    assert rows["B2"]["status"] == rows["C1"]["status"] == "mismatch"
    assert rows["B2"]["port"] == "uart_rx" and rows["B2"]["schematic_net"] == "uart_tx" and rows["B2"]["schematic_pins_for_port"] == ["C1"]
    assert rows["C1"]["schematic_pins_for_port"] == ["B2"]
    assert rows["A1"]["status"] == "schematic-only" and rows["A1"]["schematic_net"] == "CLK"
    assert result["summary"]["mismatch"] == 2 and result["summary"]["schematic_only"] == 1 and result["summary"]["matched"] == 2


@needs_cli
def test_constraint_only_pins_and_conflicts(tmp_path):
    text = (FIXTURES / "board.cst").read_text() + 'IO_LOC "spare" D1;\nIO_LOC "ghost" Z9;\nIO_LOC "dup" A2;\nIO_LOC "uart_rx" C2;\n'
    result = compare(tmp_path, edited(tmp_path, "extra.cst", text))
    rows = {row["pin"]: row for row in result["pins"]}
    assert rows["D1"]["status"] == "constraint-only" and rows["D1"]["reason"] == "pin-unconnected"
    assert rows["Z9"]["status"] == "constraint-only" and rows["Z9"]["reason"] == "pin-not-on-part"
    assert rows["C2"]["status"] == "mismatch" and rows["C2"]["schematic_net_kind"] == "power"
    kinds = sorted(row["kind"] for row in result["conflicts"])
    assert kinds == ["pin-assigned-twice", "port-on-several-pins"]
    assert [row["pin"] for row in result["pins"]] == ["C2", "D1", "Z9"]


@needs_cli
def test_net_map_wins_and_is_used_alone(tmp_path):
    pins = json.loads((FIXTURES / "schematic-pins.json").read_text())["pins"]
    pins[0]["net"] = "SYS_CLK_25M"
    result = compare(tmp_path, FIXTURES / "board.lpf", pins=pins, net_map={"clk": "SYS_CLK_25M"})
    assert result["status"] == "match"
    clk = next(row for row in result["matched_pins"] if row["port"] == "clk")
    assert clk["rule"] == "net-map" and clk["expected_nets"] == ["SYS_CLK_25M"]


@needs_cli
def test_wildcards_and_non_port_objects_are_notes_not_guesses(tmp_path):
    text = "set_property PACKAGE_PIN A1 [get_ports led*]\nset_property PACKAGE_PIN A2 [get_cells x]\n"
    parsed = run("--constraint", edited(tmp_path, "wild.xdc", text))
    assert parsed["assignments"] == []
    assert [note["line"] for note in parsed["notes"]] == [1, 2]


@needs_cli
def test_format_override_and_unknown_extension(tmp_path):
    path = edited(tmp_path, "pins.txt", 'IO_LOC "clk" A1;\n')
    assert run("--constraint", path, "--format", "cst")["assignments"][0]["pin"] == "A1"
    done = subprocess.run(["dotnet", str(CLI), "fpga-pins-compare", "--constraint", str(path)], capture_output=True, text=True, check=False)
    assert done.returncode != 0 and "Unknown constraint format" in done.stderr


@needs_cli
def test_result_is_deterministic(tmp_path):
    first = compare(tmp_path, FIXTURES / "board.pdc")
    second = compare(tmp_path, FIXTURES / "board.pdc")
    assert first == second


def test_action_is_read_only_and_registered():
    source = (PLUGIN / "FpgaPinActions.cs").read_text()
    assert '"fpga.pins.compare" => FpgaPinActions.Compare(parameters)' in (PLUGIN / "ManagedActions.cs").read_text()
    assert 'new("fpga.pins.compare", "schematic", "available", false,' in (PLUGIN / "CapabilityCatalog.cs").read_text()
    # No saves, no document writes, no Altium interface type tests (they always pass on 26.12).
    for banned in ("DoFileSave", "SetModified", "DM_SetModified", "File.Write", "GraphicallyInvalidate"):
        assert banned not in source
    assert not re.search(r"\b(is|as)\s+(I[A-Z]\w+|EDP\.|DXP\.|PCB\.|SCH\.)", source)
