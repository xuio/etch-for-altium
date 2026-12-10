"""SchLib arcs use the host field names start_angle_deg/end_angle_deg; lint and docs agree with the host."""

from pathlib import Path

from etch_for_altium.library_form import expand_primitive
from etch_for_altium.symbol_lint import lint_symbol

ROOT = Path(__file__).resolve().parents[1]


def _arc(**angles):
    return {"kind": "arc", "at_internal": [0, 0], "radius_internal": 100000, "line_width": 1,
            "color": 0xFF0000, **angles}


def _field_findings(arc):
    designator = {"kind": "designator", "value": "S?", "at_internal": [0, 200000]}
    return [f for f in lint_symbol("BUTTON", [designator, arc]) if f["rule"] == "L-FIELD"]


def test_lint_flags_pcblib_arc_angle_names_on_a_symbol():
    found = _field_findings(_arc(start_deg="0", end_deg="360"))
    assert [f["severity"] for f in found] == ["error"]
    assert "start_angle_deg" in found[0]["message"] and "start_deg, end_deg" in found[0]["message"]


def test_lint_accepts_host_arc_angle_names():
    assert _field_findings(_arc(start_angle_deg="0", end_angle_deg="360")) == []


def test_short_form_symbol_arc_angles_become_decimal_strings():
    full = expand_primitive({"kind": "arc", "at": ["0mil", "0mil"], "radius": "10mil",
                             "start_angle_deg": 0, "end_angle_deg": 360}, "SchLib")
    assert (full["start_angle_deg"], full["end_angle_deg"]) == ("0", "360")
    assert "radius_internal" in full and "at_internal" in full
    assert full["area_color"] == 12632256  # the host reports this on every SchLib arc (else drift after apply)


def test_library_ir_doc_names_the_host_symbol_arc_fields():
    text = (ROOT / "docs" / "LIBRARY-IR.md").read_text(encoding="utf-8")
    row = next(line for line in text.splitlines() if line.startswith("| `arc`, `elliptical-arc`"))
    assert "`start_angle_deg`, `end_angle_deg`" in row
