"""Behaviour of the assembly BOM report settings and the SchLib name rules (Etch.ProviderData, via ProviderDataCli)."""

from __future__ import annotations

from providerdata_cli import run_json


def _bom(*rows):
    return run_json("library-output-rules-check", {"bom": list(rows)})["bom"]


def _field(value: str, name: str) -> str:
    return dict(item.split("=", 1) for item in value.split("|") if "=" in item).get(name, "")


def test_bom_report_parameters_select_the_file_format():
    csv, xlsx = _bom({"batch_mode": 0}, {"batch_mode": 2})
    assert list(csv["parameters"]) == ["Filter", "General", "GroupOrder", "SortOrder", "VisibleOrder"]
    assert _field(csv["parameters"]["General"], "BatchMode") == "0"
    assert _field(xlsx["parameters"]["General"], "BatchMode") == "2"
    for row in (csv, xlsx):
        general = row["parameters"]["General"]
        assert _field(general, "OpenExported") == "False" and _field(general, "ShowExportOptions") == "False"
        assert row["parameters"]["GroupOrder"] == "Comment=True|Footprint=True|Manufacturer Part Number=True|Manufacturer Part 1=True"
        assert row["parameters"]["VisibleOrder"].startswith("Designator=100|Quantity=100|Comment=100")
    # A new report written with the preset has nothing to change.
    assert _bom({"batch_mode": 2, "general": xlsx["parameters"]["General"]})[0]["drift"] == []


def test_an_existing_excel_report_writing_csv_is_planned_for_update_and_patched_in_place():
    # A user's "Bill of Materials (Excel)" output: CSV, opens the file and shows the export dialog.
    general = "OpenExported=True|AddToProject=False|ShowExportOptions=True|TemplateFilename=|BatchMode=0|FormWidth=900"
    row = _bom({"batch_mode": 2, "general": general})[0]
    assert {(d["field"], d["expected"], d["actual"]) for d in row["drift"]} == {
        ("BatchMode", "2", "0"), ("OpenExported", "False", "True"), ("ShowExportOptions", "False", "True")}
    # Only the owned fields change, in place; the user's other settings stay.
    assert row["patched"] == "OpenExported=False|AddToProject=False|ShowExportOptions=False|TemplateFilename=|BatchMode=2|FormWidth=900"
    assert row["patched_drift"] == 0
    # Missing fields are added.
    missing = _bom({"batch_mode": 0, "general": "FormWidth=900"})[0]
    assert missing["patched"] == "FormWidth=900|BatchMode=0|OpenExported=False|ShowExportOptions=False"
    assert {d["field"] for d in missing["drift"]} == {"BatchMode", "OpenExported", "ShowExportOptions"}


def test_footprint_names_are_record_values_while_symbol_names_stay_storage_keys():
    rows = {row["value"]: row for row in run_json("library-output-rules-check", {"names": ["RB8/3.5", "A/B", "RES", " ", "X\u0001"]})["names"]}
    assert rows["RB8/3.5"]["record_text"] is True          # accepted as a footprint model name
    assert rows["A/B"]["storage_key"] is False              # refused as a symbol name or alias
    assert rows["RES"]["storage_key"] is True and rows["RES"]["record_text"] is True
    assert not rows[" "]["record_text"] and not rows["X\u0001"]["record_text"]


def test_ieee_glyph_numbers_are_limited_to_altiums_list():
    assert run_json("library-output-rules-check", {"glyphs": [-1, 0, 11, 36, 37, 255]})["glyphs"] == [False, True, True, True, False, False]


def test_alias_conflicts():
    cases = [
        {"name": "ADXL202E", "aliases": ["ADXL210"], "others": ["RES", "CAP"]},
        {"name": "ADXL202E", "aliases": ["ADXL210", "adxl210"]},
        {"name": "ADXL202E", "aliases": ["adxl202e"]},
        {"name": "ADXL202E", "aliases": ["RES"], "others": ["RES", "CAP"]},
        {"name": "ADXL202E", "aliases": ["OTHER-ALIAS"], "others": ["CAP", "other-alias"]},
        {"name": "ADXL202E", "aliases": ["A/B"]},
    ]
    result = run_json("library-output-rules-check", {"aliases": cases})["aliases"]
    assert result[0] == []
    assert result[1] == [{"alias": "adxl210", "code": "SYMBOL_ALIAS_DUPLICATE"}]
    assert result[2] == [{"alias": "adxl202e", "code": "SYMBOL_ALIAS_IS_OWN_NAME"}]
    assert result[3] == [{"alias": "RES", "code": "SYMBOL_ALIAS_NAME_TAKEN"}]          # another symbol's name
    assert result[4] == [{"alias": "OTHER-ALIAS", "code": "SYMBOL_ALIAS_NAME_TAKEN"}]  # another symbol's alias
    assert result[5] == [{"alias": "A/B", "code": "NATIVE_STORAGE_KEY_INVALID"}]
