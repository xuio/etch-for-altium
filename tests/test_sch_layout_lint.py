"""SCH-LINT2B: advisory schematic layout rows (text over body/pin/wire/text, part overlap, manual position)."""
from etch_for_altium import sch_layout_lint
from etch_for_altium.etch_sheet_lint import format_findings, lint

M = 10_000

# A 400 x 300 mil box; pin 1 points left from (0,-100), pin 2 right from (400,-100); length 200 mil.
BOX = {"primitives": [
    {"kind": "rectangle", "at": ["0mil", "0mil"], "corner": ["400mil", "-300mil"]},
    {"kind": "pin", "designator": "1", "at": ["0mil", "-100mil"], "orientation": "180 Degrees", "length": "200mil"},
    {"kind": "pin", "designator": "2", "at": ["400mil", "-100mil"], "length": "200mil"},
]}
SYMBOLS = {"BOX": BOX}


def _text(x, y, autoposition=True):
    return {"visible": True, "at_internal": [x * M, y * M], "rotation": 0, "justification": 0, "autoposition": autoposition}


def _part(des, x, y, *, rot=0, mirrored=False, dt=None, ct=None, comment="BOX"):
    return {"unique_id": des, "location": {"x": x * M, "y": y * M},
            "specific": {"kind": "component", "designator": des, "comment": comment, "lib_reference": "BOX",
                         "rotation": rot, "mirrored": mirrored,
                         "designator_text": dt or _text(x, y), "comment_text": ct or _text(x, y - 400)}}


def _wire(uid, *points):
    return {"unique_id": uid, "location": {"x": points[0][0] * M, "y": points[0][1] * M},
            "specific": {"kind": "wire", "line_width": 1, "vertices": [{"x": x * M, "y": y * M} for x, y in points]}}


def _rows(primitives):
    return sch_layout_lint.advisory(primitives, SYMBOLS, sheet="Power.SchDoc")


def _kinds(rows):
    return sorted({row["kind"] for row in rows})


def test_clean_sheet_has_no_rows():
    assert _rows([_part("U1", 1000, 1000), _wire("W1", (3000, 1000), (3000, 2000))]) == []


def test_text_over_body_pin_wire_and_text():
    # U2's designator sits inside U1's body; U1's comment is crossed by pin 1 of U3 and a wire; U4/U5 texts coincide.
    rows = _rows([
        _part("U1", 1000, 1000),
        _part("U2", 3000, 1000, dt=_text(1100, 800)),
        _part("U3", 6000, 3000, ct=_text(5750, 2850)),
        _wire("W1", (9000, 950), (10000, 950)),
        _part("U4", 9000, 3000, dt=_text(9100, 900)),
        _part("U5", 12000, 3000, dt=_text(9150, 920)),
    ])
    assert {"text-over-body", "text-over-pin", "text-over-wire", "text-over-text"} <= set(_kinds(rows))
    body = next(row for row in rows if row["kind"] == "text-over-body")
    assert body["designators"] == ["U2", "U1"] and body["sheet"] == "Power.SchDoc"
    assert set(body["location"]) == {"x_mil", "y_mil"} and body["fix"]
    assert all(row["severity"] == "advisory" and row["fix"] for row in rows)


def test_two_bodies_overlap_with_a_move_hint():
    rows = [row for row in _rows([_part("U1", 1000, 1000), _part("U2", 1100, 1000, dt=_text(1100, 2000),
                                                                      ct=_text(1100, 2500))])
            if row["kind"] == "body-overlap"]
    assert len(rows) == 1 and rows[0]["designators"] == ["U1", "U2"]
    assert "move part U2 by >= 300 mil" in rows[0]["fix"]


def test_manual_position_is_advisory():
    rows = _rows([_part("U1", 1000, 1000, dt=_text(1000, 1000, autoposition=False))])
    assert _kinds(rows) == ["manual-position"]
    assert "drop designator_text offset_internal" in rows[0]["fix"]


def test_mirrored_rot90_body_is_rotate_then_flip():
    box, pins = sch_layout_lint.place(BOX, (1000 * M, 1000 * M), 90, True)
    assert box == (700 * M, 1000 * M, 1000 * M, 1400 * M)
    assert pins["1"] == ((900 * M, 1000 * M), (900 * M, 800 * M))
    # A text at (720, 1100) lies inside the rotate-then-flip body (flip-then-rotate would put it at x 1000..1300).
    rows = _rows([_part("U1", 1000, 1000, rot=90, mirrored=True, dt=_text(1100, 1500), ct=_text(1100, 1700)),
                  _part("U2", 3000, 3000, dt=_text(720, 1100))])
    assert [row["designators"] for row in rows if row["kind"] == "text-over-body"] == [["U2", "U1"]]


def test_sheet_lint_keeps_status_and_lists_advisory_rows():
    report = lint([_part("U1", 1000, 1000), _part("U2", 1100, 1000)], symbols=SYMBOLS)
    assert report["status"] == "clean" and report["errors"] == 0
    assert "body-overlap" in {row["kind"] for row in report["advisory"]}
    lines = format_findings({**report, "text_checks": False})
    assert any(line.startswith("advisory: body-overlap") for line in lines)


def test_symbols_from_a_pull_bundle():
    bundle = {"resources": [{"kind": "symbol", "name": "BOX", "spec": BOX}, {"kind": "footprint", "name": "F", "spec": {}}]}
    assert sch_layout_lint.symbols_from_bundle(bundle) == {"BOX": BOX}


def test_cli_lint_symbols_flag_feeds_advisory(monkeypatch, capsys, tmp_path):
    import json
    from unittest.mock import Mock
    from etch_for_altium import etch_cli
    bridge = Mock()
    bridge.call.return_value = {"primitives": [_part("U1", 1000, 1000), _part("U2", 1200, 1000)]}
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: bridge)
    bundle = tmp_path / "Lib.SchLib.observed.json"
    bundle.write_text(json.dumps({"resources": [{"kind": "symbol", "name": "BOX", "spec": BOX}]}), encoding="utf-8")
    sheet = "C:/work/Power.SchDoc"
    etch_cli.main(["lint", sheet, "--symbols", str(bundle), "--json"])
    out = capsys.readouterr().out
    report = json.JSONDecoder().raw_decode(out[out.index("{"):])[0]
    body = [row for row in report["advisory"] if row["kind"] == "body-overlap"]
    assert body and body[0]["sheet"] == "Power.SchDoc" and body[0]["fix"]
    # Without --symbols the CLI still lints; bodies are unknown, so no body rows.
    etch_cli.main(["lint", sheet, "--json"])
    out = capsys.readouterr().out
    report = json.JSONDecoder().raw_decode(out[out.index("{"):])[0]
    assert not [row for row in report["advisory"] if row["kind"] == "body-overlap"]
