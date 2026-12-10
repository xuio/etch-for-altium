"""H170 U5: every CLI length option states its unit; a bare number is refused with BARE_LENGTH naming the option."""
from __future__ import annotations

import pytest

from etch_for_altium import etch_cli, etch_lengths

ROUTE = ["pcb", "route", "corridors", "B.PcbDoc"]
VIAS = ["pcb", "route", "vias", "B.PcbDoc"]
CONTEXT = ["pcb", "route", "context", "B.PcbDoc"]
# (argv prefix, option, text with unit, dest, expected nm)
CASES = [
    (ROUTE, "--width", "0.2mm", "width_nm", 200_000),
    (ROUTE, "--search", "2mm", "search_nm", 2_000_000),
    (ROUTE, "--from", "10mm,-5mil", "start_nm", [10_000_000, -127_000]),
    (ROUTE, "--to", "1in,0mm", "end_nm", [25_400_000, 0]),
    (VIAS, "--max-escape", "2mm", "max_escape_nm", 2_000_000),
    (VIAS, "--step", "50um", "step_nm", 50_000),
    (VIAS, "--via", "0.6mm/12mil", "via_nm", [600_000, 304_800]),
    (CONTEXT, "--area", "0mm,0mm,20mm,10mm", "area_nm", [0, 0, 20_000_000, 10_000_000]),
    (["pcb", "under", "g.json", "--part", "U1", "--layer", "L1"], "--margin", "0.5mm", "margin_nm", 500_000),
    (["pcb", "gaps", "g.json", "--net", "A"], "--within", "0.5mm", "within_nm", 500_000),
    (["pcb", "pair", "g.json", "--nets", "A,B"], "--coupled-within", "8mil", "coupled_within_nm", 203_200),
    (["view", "near", "U1", "d.json"], "--within", "5mm", "within_nm", 5_000_000),
    (["render", "B.PcbDoc"], "--margin", "3mm", "margin_nm", 3_000_000),
    (["model", "preview", "x.PcbLib", "FP"], "--grid", "0.5mm", "grid_nm", 500_000),
    (["cam", "compare", "g.json"], "--resolution", "0.02mm", "resolution_nm", 20_000),
]


def _parse(argv):
    args = etch_cli.build_parser().parse_args(argv)
    etch_cli._resolve_lengths(args)
    return args


@pytest.mark.parametrize("prefix,option,text,dest,nm", CASES, ids=[f"{c[0][0]}-{c[1]}" for c in CASES])
def test_length_option_with_unit_is_integer_nm(prefix, option, text, dest, nm):
    assert getattr(_parse(prefix + [option, text]), dest) == nm


@pytest.mark.parametrize("prefix,option,text,dest,nm", CASES, ids=[f"{c[0][0]}-{c[1]}" for c in CASES])
def test_bare_length_option_is_refused_naming_the_option(prefix, option, text, dest, nm):
    bare = ",".join("1" for _ in text.split(",")) if "/" not in text else "0.6/0.3"
    with pytest.raises(etch_lengths.LengthError) as error:
        _parse(prefix + [option, bare])
    assert error.value.code == "BARE_LENGTH" and str(error.value).startswith(option + ":")


@pytest.mark.parametrize("text,code", [("2", "BARE_LENGTH"), ("2 furlong", "LENGTH_UNIT_UNKNOWN"), (".5mm", "LENGTH_SYNTAX"),
                                       ("0.0000001mm", "QUANTITY_PRECISION"), ("2mm,3mm", "LENGTH_SYNTAX")])
def test_refusal_codes_follow_etch_lengths(text, code):
    with pytest.raises(etch_lengths.LengthError) as error:
        _parse(ROUTE + ["--width", text])
    assert error.value.code == code


@pytest.mark.parametrize("option,text", [("--from", "1mm"), ("--from", "1mm;2mm"), ("--area", "0mm,0mm,1mm"), ("--via", "0.6mm")])
def test_list_option_needs_its_count(option, text):
    with pytest.raises(etch_lengths.LengthError) as error:
        _parse((CONTEXT if option == "--area" else VIAS if option == "--via" else ROUTE) + [option, text])
    assert error.value.code == "LENGTH_SYNTAX"


@pytest.mark.parametrize("text", ["amm/0.3mm", "0.6mm/x", "a/0.3", "0.6mm/0.3mm/0.1mm"])
def test_malformed_via_is_refused_by_the_parser_naming_the_option(text):
    with pytest.raises(etch_lengths.LengthError) as error:
        _parse(VIAS + ["--via", text])
    assert str(error.value).startswith("--via:")


def test_defaults_are_nm_and_unset_lengths_stay_none():
    assert _parse(["render", "B.PcbDoc"]).margin_nm == 3_000_000
    assert _parse(["pcb", "under", "g.json", "--part", "U1", "--layer", "L1"]).margin_nm == 0
    args = _parse(ROUTE)
    assert args.width_nm is None and args.start_nm is None and args.search_nm is None


def test_pixel_options_stay_plain_integers():
    parser = etch_cli.build_parser()
    help_text = " ".join(a.help or "" for p in parser._subparsers._group_actions[0].choices.values()
                         for a in p._actions if "--height" in a.option_strings)
    assert "px" in help_text


def test_main_reports_bare_length_with_code_and_exit_2(monkeypatch, capsys, tmp_path):
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: pytest.fail("contacted the host"))
    (tmp_path / "g.json").write_text("{}", encoding="utf-8")
    assert etch_cli.main(["pcb", "gaps", str(tmp_path / "g.json"), "--net", "A", "--within", "0.5"]) == 2
    err = capsys.readouterr().err
    assert "BARE_LENGTH" in err and "--within" in err and "0.5mm" in err
