"""H170 lengths with units: etch_lengths.py and its C# twin LengthCore.cs (ProviderDataCli length-vectors) give
the same nm, text, coordinate or refusal code for every case of tests/fixtures/length_vectors.json."""
import json
import random
import subprocess
import sys
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))

from etch_for_altium import etch_errors  # noqa: E402
from etch_for_altium.etch_lengths import (  # noqa: E402
    UNIT_NM, Length, LengthError, coord_to_nm, format_for_altium, format_length, nm_to_coord, parse_altium_length,
    parse_length, parse_length_field, unit_of_field)
from providerdata_cli import LAZY_CLI  # noqa: E402

VECTORS = Path(__file__).resolve().parent / "fixtures/length_vectors.json"
CASES = json.loads(VECTORS.read_text(encoding="utf-8"))["cases"]
CODES = ("BARE_LENGTH", "FLOAT_QUANTITY", "LENGTH_UNIT_UNKNOWN", "LENGTH_SYNTAX", "QUANTITY_PRECISION",
         "LENGTH_OUT_OF_RANGE", "COORD_UNREPRESENTABLE")


def _run(case: dict) -> dict:
    op, value, strict = case["op"], case["value"], case.get("strict", False)
    try:
        if op == "parse":
            result = parse_length(value)
        elif op == "field":
            result = parse_length_field(case["field"], value)
        elif op == "format":
            result = format_length(value, case["unit"])
        elif op == "altium":
            text = format_for_altium(value, case["unit"], strict)
            result = {"text": text.text, "coord": text.coord, "rounding_nm": text.rounding_nm}
        elif op == "readback":
            result = parse_altium_length(value)
        elif op == "to_coord":
            result = nm_to_coord(value, strict)
        elif op == "from_coord":
            result = coord_to_nm(value, strict)
        else:
            raise AssertionError(f"unknown op {op}")
    except LengthError as error:
        return {"code": error.code}
    return {"result": result}


def _expected(case: dict) -> dict:
    return {"code": case["code"]} if "code" in case else {"result": case["expect"]}


def test_vectors_cover_every_refusal_and_op():
    assert len(CASES) >= 60
    assert {case["code"] for case in CASES if "code" in case} == set(CODES)
    assert {case["op"] for case in CASES} == {"parse", "field", "format", "altium", "readback", "to_coord",
                                                   "from_coord"}
    assert {case["op"] for case in CASES if case.get("strict")} == {"altium", "to_coord", "from_coord"}


@pytest.mark.parametrize("index", range(len(CASES)))
def test_python_twin_matches_vector(index):
    case = CASES[index]
    assert _run(case) == _expected(case), case


def test_csharp_twin_matches_every_vector():
    out = subprocess.run(["dotnet", str(LAZY_CLI), "length-vectors", "--vectors", str(VECTORS)],
                         capture_output=True, text=True, check=True)
    results = json.loads(out.stdout)
    assert len(results) == len(CASES)
    mismatches = [(case, got) for case, got in zip(CASES, results) if got != _expected(case)]
    assert mismatches == []


def test_format_parse_round_trip():
    rng = random.Random(170)
    values = [0, 1, -1, 127, 254, 12700, 250000, 10**12, -10**12] + [rng.randint(-10**12, 10**12) for _ in range(400)]
    values += [127 * rng.randint(-10**9, 10**9) for _ in range(200)]
    checked = 0
    for nm in values:
        for unit in UNIT_NM:
            try:
                text = format_length(nm, unit)
            except LengthError as error:
                assert error.code == "QUANTITY_PRECISION" and unit in ("mil", "in") and nm % 127
                continue
            assert parse_length(text) == nm, text
            checked += 1
        if nm % 127 == 0 and abs(nm * 50 // 127) <= 2**31 - 1:
            assert coord_to_nm(nm_to_coord(nm, strict=True), strict=True) == nm
            for unit in ("mm", "mil"):
                exact = format_for_altium(nm, unit, strict=True)
                assert parse_length(exact.text) == nm and exact.rounding_nm == 0
    assert checked > 1500


def test_altium_rounding_round_trip():
    """Rounding rule (main 15:34): nm -> coord within 1.27 nm, coord -> nm within 0.5 nm, readback within 1 nm."""
    rng = random.Random(1534)
    limit = 5_454_608_000  # |coord| <= int32 max
    values = [0, 1, -1, 2, 63, 64, 1_000_000, -1_000_000, 10_400_000, 25_400_000, limit, -limit]
    values += [rng.randint(-limit, limit) for _ in range(600)] + [rng.randint(-10**7, 10**7) for _ in range(300)]
    checked = 0
    for nm in values:
        coord = nm_to_coord(nm)
        assert abs(coord * 254 - nm * 100) <= 127, nm  # |coord x 2.54 - nm| <= 1.27
        assert abs(coord_to_nm(coord) * 50 - coord * 127) <= 25, coord  # <= 0.5 nm
        for unit in ("mm", "mil"):
            out = format_for_altium(nm, unit)
            back = parse_altium_length(out.text)
            assert out.coord == coord and out.rounding_nm in (-1, 0, 1)
            assert abs(back - nm) <= 1, (nm, unit, out)
            assert back == (nm if unit == "mm" else nm + out.rounding_nm), (nm, unit, out)
            checked += 1
    assert checked > 1500


def test_length_type():
    a = Length.of("0.25mm")
    assert a == Length(250000) and a + "10mil" == Length(504000) and 2 * a == Length(500000) and -a == Length(-250000)
    assert a.format("mm") == "0.25mm" and parse_length(a) == 250000 and Length.of(a) is a
    for bad, code in ((0.25, "FLOAT_QUANTITY"), ("1", "BARE_LENGTH"), (True, "BARE_LENGTH")):
        with pytest.raises(LengthError) as raised:
            Length(bad) if not isinstance(bad, str) else Length.of(bad)
        assert raised.value.code == code
    with pytest.raises(LengthError) as raised:
        a * 1.5
    assert raised.value.code == "FLOAT_QUANTITY"
    assert unit_of_field("grid_mil") == "mil" and unit_of_field("grid") is None and unit_of_field("pad_x_px") is None


def test_codes_are_registered_as_input_errors():
    for code in CODES:
        assert code in etch_errors.CODES, code
        retryable, kind, _ = etch_errors.CODES[code]
        assert retryable is False and kind == "describe", code
