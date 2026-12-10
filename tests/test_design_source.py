"""IR-1: typed Python design source -> canonical IR (parts, netlist, hierarchy, source map), offline checks."""
from __future__ import annotations

import json
from pathlib import Path

import pytest

from etch_for_altium.design import (Board, DesignError, Interface, Module, Net, Part, altium_auto_net_name,
                                    canonical_bytes, compile_design, compile_file, lint_source, mil, mm, parse_value)

ROOT = Path(__file__).resolve().parents[1]
BENCH1 = ROOT / "examples" / "test-boards" / "bench1"


class R(Part):
    symbol, prefix = "RES", "R"
    pins = (("1", "1"), ("2", "2"))


class Chip(Part):
    pins = (("1", "VCC"), ("2", "GND"), ("3", "IO"), ("4", "IO"))


def _board(build):
    class B(Board):
        name = "T"

        def build(self):
            build(self)
    return B()


def _codes(exc: DesignError) -> list[str]:
    return [f["code"] for f in exc.findings]


def test_bench1_parity_with_book_expected_netlist():
    ir = compile_file(str(BENCH1 / "bench1.py"))
    expected = {r["net"]: r for r in json.loads((BENCH1 / "expected_netlist.json").read_text())["expected_netlist"]}
    got = {r["net"]: r for r in ir["netlist"]}
    mismatches = [k for k in sorted(set(expected) | set(got)) if expected.get(k) != got.get(k)]
    assert mismatches == []
    assert len(got) == 50
    assert len(ir["parts"]) == 37
    assert len(ir["no_connects"]) == 29  # the book's 29 single-pin nets are explicit nc() in the source
    assert ir["parts"]["power.c_out[0]"]["designator"] == "C3"
    assert {h["sheet"] for h in ir["hierarchy"]} == {"TOP", "POWER", "MCU"}


def test_compile_is_deterministic_and_hash_excludes_source_map():
    a = compile_file(str(BENCH1 / "bench1.py"))
    b = compile_file(str(BENCH1 / "bench1.py"))
    assert canonical_bytes(a) == canonical_bytes(b)
    assert a["content_hash"].startswith("sha256:") and len(a["content_hash"]) == 71
    c = dict(a, source_map={"x": "elsewhere.py:1"})
    from etch_for_altium.design import content_hash
    assert content_hash(c) == a["content_hash"]
    assert not any(v.startswith("/") or ":\\" in v for v in a["source_map"].values())  # no host paths


def test_source_map_points_at_instantiation_lines():
    ir = compile_file(str(BENCH1 / "bench1.py"))
    lines = (BENCH1 / "bench1.py").read_text().splitlines()
    file, line = ir["source_map"]["power.u"].split(":")
    assert file == "bench1.py" and "Ap2112k33(" in lines[int(line) - 1]
    file, line = ir["source_map"]["mcu"].split(":")
    assert "Mcu(" in lines[int(line) - 1]
    file, line = ir["source_map"]["nc:power.u.4"].split(":")
    assert "u.NC.nc()" in lines[int(line) - 1]


def test_addresses_are_instance_paths_not_designators():
    class Inner(Module):
        def build(self, a, b):
            for i in range(2):
                self.add(f"r[{i}]", R("1k")).connect(a, b)

    def build(self):
        a, b = Net("A"), Net("B")
        self.add("blk", Inner(a, b))
        self.add("r_top", R("2k")).connect(a, b)

    ir = compile_design(_board(build))
    assert sorted(ir["parts"]) == ["blk.r[0]", "blk.r[1]", "r_top"]
    assert {p["designator"] for p in ir["parts"].values()} == {"R1", "R2", "R3"}
    assert ir["parts"]["blk.r[0]"]["designator_source"] == "auto"
    assert ir["parts"]["blk.r[0]"]["sheet"] == "BLK"


def test_float_rejected_in_quantities_values_and_source():
    with pytest.raises(DesignError) as e:
        mm(0.3)
    assert e.value.code == "FLOAT_QUANTITY"
    with pytest.raises(DesignError) as e:
        R(4.7)
    assert e.value.code == "FLOAT_QUANTITY"
    assert mm("0.3") == 300_000 and mil("10") == 254_000
    with pytest.raises(DesignError) as e:
        mm("0.0000001")
    assert e.value.code == "QUANTITY_PRECISION"
    assert parse_value("10uF") == {"text": "10uF", "mantissa": 1, "exp10": -5, "unit": "F"}
    assert parse_value("4k7")["mantissa"] == 47 and parse_value("4k7")["exp10"] == 2
    assert parse_value("22R")["unit"] == "Ω"


def test_lint_rejects_float_literals_and_host_access(tmp_path):
    src = tmp_path / "bad.py"
    src.write_text("import os\nimport time\nX = 0.5\nopen('f')\n")
    assert sorted(f["code"] for f in lint_source(str(src))) == [
        "FLOAT_QUANTITY", "SOURCE_CALL_FORBIDDEN", "SOURCE_IMPORT_FORBIDDEN", "SOURCE_IMPORT_FORBIDDEN"]
    with pytest.raises(DesignError) as e:
        compile_file(str(src))
    assert e.value.code == "SOURCE_LINT"


def test_unconnected_pin_needs_nc():
    def build(self):
        c = self.add("u", Chip())
        c.connect(Net("VCC", allow_single=True), Net("GND", allow_single=True))
        c.pin(3).nc()

    with pytest.raises(DesignError) as e:
        compile_design(_board(build))
    assert _codes(e.value) == ["PIN_UNCONNECTED"]
    assert "u.4" in e.value.findings[0]["message"]


def test_nc_pin_on_a_net_is_an_error():
    def build(self):
        c = self.add("u", Chip())
        n = Net("IO")
        n += c.pins_named("IO")
        c.connect(Net("VCC", allow_single=True), Net("GND", allow_single=True))
        c.pin(3).nc()

    with pytest.raises(DesignError) as e:
        compile_design(_board(build))
    assert _codes(e.value) == ["NC_PIN_CONNECTED"]


def test_single_member_net_is_an_error_unless_allowed():
    def build(self):
        self.add("r", R("1k")).connect(Net("A"), Net("B", allow_single=True))

    with pytest.raises(DesignError) as e:
        compile_design(_board(build))
    assert _codes(e.value) == ["NET_SINGLE_MEMBER"]
    assert e.value.findings[0]["source"].startswith("test_design_source.py:")


def test_duplicate_net_names_and_name_conflicts():
    def dup(self):
        a1, a2 = Net("A"), Net("A")
        self.add("r[0]", R()).connect(a1, a1)
        self.add("r[1]", R()).connect(a2, a2)

    with pytest.raises(DesignError) as e:
        compile_design(_board(dup))
    assert "DUPLICATE_NET_NAME" in _codes(e.value)

    def conflict(self):
        r = self.add("r", R())
        Net("A").connect(r.pin(1), r.pin(2))
        Net("B").connect(r.pin(1), r.pin(2))

    with pytest.raises(DesignError) as e:
        compile_design(_board(conflict))
    assert _codes(e.value) == ["NET_NAME_CONFLICT"]


def test_duplicate_address_and_ambiguous_pin():
    def build(self):
        self.add("r", R())
        self.add("r", R())

    with pytest.raises(DesignError) as e:
        compile_design(_board(build))
    assert e.value.code == "DUPLICATE_ADDRESS"
    with pytest.raises(DesignError) as e:
        Chip().IO
    assert e.value.code == "PIN_AMBIGUOUS"


def test_interface_nets_use_harness_names_and_anonymous_nets_altium_names():
    class Bus(Interface):
        signals = ("SDA", "SCL")

    def build(self):
        bus = Bus("I2C")
        r1, r2 = self.add("r[0]", R()), self.add("r[1]", R())
        bus.SDA += (r1.pin(1), r2.pin(1))
        mid = Net()
        mid += (r1.pin(2), r2.pin(2))

    ir = compile_design(_board(build))
    assert [r["net"] for r in ir["netlist"]] == ["I2C.SDA", "NetR1_2"]


# ---------------------------------------------------------------- IR-2A: Altium auto net names, etch design compile

@pytest.mark.parametrize(("members", "name"), [
    # Altium 26 schematic.connectivity.inspect readback (unnamed multi-pin nets)
    (["Q1.3", "R11.2", "R12.2"], "NetQ1_3"),
    (["LCD1.16", "R11.1", "R12.1"], "NetLCD1_16"),
    (["LED9.2", "RA10.5"], "NetLED9_2"),
    (["C33.1", "R8.2", "U4.8"], "NetC33_1"),
    (["D1.2", "F1.2", "S2.3"], "NetD1_2"),
    (["R9.2", "U4.2"], "NetR9_2"),
    # Altium compiler message: NetC5_2 also holds C14-2 (plain string order would pick C14)
    (["C14.2", "C5.2", "FL1.4"], "NetC5_2"),
    # natural order on designator numbers and pins; letters and digits never compare as mixed types
    (["R10.1", "R9.2"], "NetR9_2"),
    (["LED1.K", "LED1.2"], "NetLED1_2"),
    (["L101.3", "LED1.1"], "NetL101_3"),
])
def test_altium_auto_net_name_rule(members, name):
    assert altium_auto_net_name([f"sheet:P::{m}" for m in members]) == name
    assert altium_auto_net_name([f"sheet:P::{m}" for m in reversed(members)]) == name


def test_cli_design_compile_round_trip_and_check(tmp_path, capsys):
    from etch_for_altium import etch_cli
    out = tmp_path / "ir" / "bench1.ir.json"
    src = str(BENCH1 / "bench1.py")
    assert etch_cli.main(["design", "compile", src, "-o", str(out), "--json"]) == 0
    summary = json.loads(capsys.readouterr().out)
    data = out.read_bytes()
    assert data == canonical_bytes(compile_file(src)) + b"\n"
    assert summary["content_hash"] == json.loads(data)["content_hash"] and summary["nets"] == 50
    assert etch_cli.main(["design", "compile", src, "-o", str(out), "--check", "--json"]) == 0
    assert out.read_bytes() == data
    out.write_bytes(data.replace(b"NetLED1_2", b"NetLED1_9"))
    capsys.readouterr()
    assert etch_cli.main(["design", "compile", src, "-o", str(out), "--check", "--json"]) == 1
    assert "DESIGN_IR_STALE" in capsys.readouterr().err


def test_cli_design_compile_reports_check_findings(tmp_path, capsys):
    from etch_for_altium import etch_cli
    src = tmp_path / "bad.py"
    src.write_text("from etch_for_altium.design import Board, Part\n\n\nclass R(Part):\n    pins = ((\"1\", \"1\"), (\"2\", \"2\"))\n\n\n"
                   "class B(Board):\n    def build(self):\n        self.add(\"r\", R())\n", encoding="utf-8")
    out = tmp_path / "bad.json"
    assert etch_cli.main(["design", "compile", str(src), "-o", str(out), "--json"]) == 1
    err = capsys.readouterr().err
    assert "DESIGN_CHECK_FAILED" in err and "PIN_UNCONNECTED" in err and not out.exists()
    assert etch_cli.main(["design", "compile", str(tmp_path / "missing.py"), "-o", str(out)]) == 2
    assert "DESIGN_SOURCE_UNREADABLE" in capsys.readouterr().err
