"""Layout contract for drawn sheets (etch sheets lint)."""
from etch_for_altium.etch_sheet_lint import lint, svg_text_boxes

M = 10_000


def _pt(x, y):
    return {"x": x * M, "y": y * M}


def _wire(uid, *points, width=1):
    return {"unique_id": uid, "location": _pt(*points[0]),
            "specific": {"kind": "wire", "vertices": [_pt(*p) for p in points], "line_width": width}}


def _rules(report):
    return sorted({finding["rule"] for finding in report["findings"] if finding["severity"] == "error"})


def test_clean_fragment_passes():
    primitives = [
        _wire("W1", (1000, 1000), (2000, 1000)),
        {"unique_id": "L1", "location": _pt(2000, 1000), "specific": {"kind": "net-label", "text": "SDA", "orientation": 0}},
        _wire("W2", (3000, 1000), (3000, 900)),
        {"unique_id": "G1", "location": _pt(3000, 900),
         "specific": {"kind": "power-port", "name": "GND", "style_name": "power_gnd", "orientation": 270}},
    ]
    assert lint(primitives)["status"] == "clean"


def test_contract_violations_are_named():
    primitives = [
        _wire("W1", (1000, 1000), (2000, 1000), width=0),                     # Smallest wire
        {"unique_id": "L1", "location": _pt(1500, 1000),
         "specific": {"kind": "net-label", "text": "SDA", "orientation": 90}},  # vertical, mid-wire
        {"unique_id": "L2", "location": _pt(1550, 1200), "specific": {"kind": "net-label", "text": "SCL", "orientation": 0}},
        {"unique_id": "G1", "location": _pt(2000, 1000),
         "specific": {"kind": "power-port", "name": "GND", "style_name": "power_gnd", "orientation": 90}},
    ]
    assert _rules(lint(primitives)) == ["grid", "label-horizontal", "label-on-wire", "power-direction", "wire-width"]


SVG = ('<svg viewBox="0 -1000 6400 1000"><g id = "DocumentItemsGroup" >'
       '<g id = "U1" ><rect x = "640" y="-640" width="1280" height="640" fill="#FFFFB0"/>'
       '<text  x = "700" y="-700" font-size="577px">U1</text></g>'
       '<g id = "R1" ><text  x = "700" y="-300" font-size="577px">R1</text></g>'
       '<g id = "ETBLAAAA" ><text  x = "4000" y="-100" font-size="577px">A</text></g>'
       '</g></svg>')


def test_text_checks_use_altiums_painted_text():
    boxes = svg_text_boxes(SVG)
    assert [(owner, text) for owner, text, _ in boxes] == [("U1", "U1"), ("R1", "R1"), ("ETBLAAAA", "A")]
    primitives = [{"unique_id": "U1", "location": _pt(100, 100), "specific": {"kind": "component"}},
                  {"unique_id": "R1", "location": _pt(100, 100), "specific": {"kind": "component"}}]
    report = lint(primitives, SVG, title_fields=("Title",))
    assert "text-in-body" in _rules(report)   # R1's designator sits inside U1's body
    assert "title-block" not in _rules(report)
    assert "title-block" in _rules(lint(primitives, SVG, title_fields=("Title", "Revision")))


def test_rotated_text_uses_altiums_transform_form():
    # Altium writes the rotation after the font attributes, with a space after "transform=".
    svg = ('<svg viewBox="0 -1000 6400 1000"><g id = "DocumentItemsGroup" ><g id = "C1" >'
           '<text  x = "640" y="-640" font-size="577px" font-family="Times New Roman" fill="#000080"  '
           'transform= "rotate(-90 640 -640)" xml:space="preserve">10uF 10V</text></g></g></svg>')
    [(owner, text, (x0, y0, x1, y1))] = svg_text_boxes(svg)
    assert (owner, text) == ("C1", "10uF 10V")
    assert x1 - x0 < y1 - y0  # runs upward: taller than wide
