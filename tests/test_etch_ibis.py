"""IBIS model assignment: the client-side IBIS check and the host writer's contract (SI implementation on a placed
part, project-relative IBIS link, unchanged plans drop out, null removes)."""
from pathlib import Path

import pytest

from etch_for_altium import etch_ibis

ROOT = Path(__file__).resolve().parents[1]
IBIS = ROOT / "tests/fixtures/ibis/etch_demo_buffer.ibs"
SOURCE = (ROOT / "native/managed-plugin/src/Etch.Plugin/SchematicComponentLinkActions.cs").read_text(encoding="utf-8")


def test_parse_reads_component_pins_and_models():
    parsed = etch_ibis.parse(IBIS.read_text())
    assert [row["name"] for row in parsed["components"]] == ["ETCH_DEMO_BUF"]
    assert [row["pin"] for row in parsed["components"][0]["pins"]] == ["1", "2", "3", "4", "5"]
    assert parsed["models"] == ["DEMO_IN", "DEMO_OUT"]


def test_check_matches_symbol_pins():
    result = etch_ibis.check(IBIS, pins=["1", "2", "3", "4", "5"])
    assert result["ok"] and result["missing_in_ibis"] == [] and result["extra_in_ibis"] == []
    assert result["component"] == "ETCH_DEMO_BUF" and result["undefined_models"] == []


def test_check_reports_pin_map_mismatches():
    result = etch_ibis.check(IBIS, component="etch_demo_buf", pins=["1", "2", "3", "4", "6"])
    assert not result["ok"]
    assert result["missing_in_ibis"] == ["6"] and result["extra_in_ibis"] == ["5"]
    assert any("symbol pin 6" in line for line in etch_ibis.format_check(result))


def test_check_reports_undefined_models_and_comment_char(tmp_path):
    text = "[IBIS Ver] 5.0\n[Comment Char] #_char\n[Component] X # trailing\n[Pin] signal model\n1 A BUF\n2 B GND\n[Model] OTHER\n[End]\n"
    path = tmp_path / "x.ibs"
    path.write_text(text)
    result = etch_ibis.check(path)
    assert result["component"] == "X" and result["undefined_models"] == ["BUF"] and not result["ok"]


def test_check_needs_a_component_name_when_the_file_has_several(tmp_path):
    path = tmp_path / "two.ibs"
    path.write_text("[Component] A\n[Pin] s m\n1 a NC\n[Component] B\n[Pin] s m\n1 a NC\n")
    with pytest.raises(ValueError, match="name one with --component"):
        etch_ibis.check(path)
    with pytest.raises(ValueError, match="not in the file"):
        etch_ibis.check(path, component="C")
    with pytest.raises(ValueError, match="not an IBIS"):
        etch_ibis.parse("hello\n")


def test_fixture_is_synthetic_and_licensed():
    head = IBIS.read_text()[:600]
    assert "Synthetic test model" in head and "MIT-0" in head


def test_host_writer_contract():
    # One current SI implementation, IBIS [Component] as entity, project-relative link, null removes.
    assert '"si_model"' in SOURCE and 'AddImplementation(RequiredString(si, "model_name"), "SI"' in SOURCE
    assert "Path.GetRelativePath(Path.GetDirectoryName(schDoc)!, full)" in SOURCE
    assert "SI_MODEL_IBIS_NOT_RELATIVE" in SOURCE and "component.RemoveImplementation(existing)" in SOURCE
    # Plans drop operations that already match; an apply with nothing to change does not save.
    assert "unchanged = unchanged.ToArray()" in SOURCE and 'status = "unchanged"' in SOURCE
    assert "SiModelMatches(operation, actual, path)" in SOURCE
