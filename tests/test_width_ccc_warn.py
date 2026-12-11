"""WIDTH-CCC-WARN1 (H213): a scoped Width rule left at the writer's check_connected_copper default while a competing
Width rule that also matches its objects sets it False gives one RULE_WIDTH_CCC_DEFAULT warning (never an error)."""
from __future__ import annotations

import json
import textwrap
from pathlib import Path

from etch_for_altium import etch_board, etch_errors
from etch_for_altium.design import canonical_bytes, compile_file
from etch_for_altium.rule_lint import width_ccc_warnings

POWER = "InNet('VBUS') Or InNet('+3V3') Or InNet('GND')"
U1 = "(InNet('GND') Or InNet('+3V3')) And InRegion(25.4mm, 10.4mm, 33.6mm, 18.6mm)"


def _w(name, scope="All", priority=1, **props):
    return {"name": name, "kind": "width", "scope1": scope, "priority": priority, "enabled": True, "constraints": props}


def test_scoped_default_with_competing_false_warns_once_naming_both():
    rules = [_w("Width", priority=3), _w("WidthPower", POWER, 2, check_connected_copper=False),
             _w("Width_U1_PWR", U1, 1)]
    out = width_ccc_warnings(rules, sites={"Width_U1_PWR": "b.py:12", "WidthPower": "b.py:9"})
    assert len(out) == 1
    assert out[0].startswith("RULE_WIDTH_CCC_DEFAULT")
    for text in ("'Width_U1_PWR'", "'WidthPower'", "b.py:12", "b.py:9", "check_connected_copper"):
        assert text in out[0]


def test_both_explicit_or_no_competitor_or_disjoint_nets_give_none():
    assert width_ccc_warnings([_w("WidthPower", POWER, 2, check_connected_copper=False),
                               _w("Width_U1_PWR", U1, 1, check_connected_copper=True)]) == []
    assert width_ccc_warnings([_w("WidthPower", POWER, 2), _w("Width_U1_PWR", U1, 1)]) == []
    assert width_ccc_warnings([_w("Width", "All", 2, check_connected_copper=False)]) == []
    assert width_ccc_warnings([_w("WidthSig", "InNet('SDA')", 2, check_connected_copper=False),
                               _w("Width_U1_PWR", U1, 1)]) == []
    assert width_ccc_warnings([_w("Clr", POWER, 2, check_connected_copper=False) | {"kind": "clearance"},
                               _w("Width_U1_PWR", U1, 1)]) == []


def test_board_file_form_classes_and_all_competitor():
    rows = [{"name": "WPow", "kind": "eRule_MaxMinWidth", "scope1": "InNetClass('PWR')", "priority": 2,
             "enabled": True, "properties": {"check_connected_copper": False}},
            {"name": "WU1", "kind": "eRule_MaxMinWidth", "scope1": "InNet('GND') And InRegion(1, 1, 2, 2)",
             "priority": 1, "enabled": True, "properties": {}}]
    assert len(width_ccc_warnings(rows, net_classes={"PWR": ["GND"]})) == 1
    assert width_ccc_warnings(rows, net_classes={"PWR": ["VBUS"]}) == []
    allrule = [_w("Width", "All", 2, check_connected_copper=False), _w("WU1", "InComponent('U1')", 1)]
    assert len(width_ccc_warnings(allrule)) == 1


def test_board_plan_carries_the_warning():
    desired = {"rules": [_w("WidthPower", POWER, 2, check_connected_copper=False), _w("Width_U1_PWR", U1, 1)]}
    for row in desired["rules"]:
        row["properties"] = row.pop("constraints")
    changes = etch_board.plan({"rules": []}, desired)
    assert [w for w in changes["warnings"] if w.startswith("RULE_WIDTH_CCC_DEFAULT")]


def test_warning_code_is_registered_as_warning_only():
    assert etch_errors.CODES["RULE_WIDTH_CCC_DEFAULT"][0] is False
    assert "RULE_WIDTH_CCC_DEFAULT" in (Path(__file__).resolve().parents[1] / "docs" / "ERROR-CODES.md").read_text()


SOURCE = '''
from etch_for_altium.design import Board, Rule


class Mini(Board):
    unit = "mm"
    rules = [
        Rule("WidthPower", "width", priority=2, scope1="InNet('GND')", min="0.4mm", preferred="0.4mm", max="1mm",
             check_connected_copper=CCC),
        Rule("Width_U1_PWR", "width", priority=1, scope1="InNet('GND') And InRegion(1mm, 1mm, 2mm, 2mm)",
             min="0.2mm", preferred="0.2mm", max="0.4mm"),
    ]

    def build(self):
        pass
'''


def _compile(tmp_path, ccc: str, name: str):
    from etch_for_altium import etch_cli
    src = tmp_path / f"{name}.py"
    src.write_text(textwrap.dedent(SOURCE).replace("CCC", ccc), encoding="utf-8")
    out = tmp_path / name / "mini.ir.json"
    rc = etch_cli.main(["design", "compile", str(src), "-o", str(out)])
    return rc, src, out


def test_compile_warns_without_changing_exit_code_or_files(tmp_path, capsys):
    rc, src, out = _compile(tmp_path, "False", "warn")
    captured = capsys.readouterr()
    assert rc == 0
    text = captured.out + captured.err
    assert text.count("RULE_WIDTH_CCC_DEFAULT") == 1
    assert "'Width_U1_PWR'" in text and "'WidthPower'" in text and "warn.py:" in text
    assert out.read_bytes() == canonical_bytes(compile_file(str(src))) + b"\n"
    assert "RULE_WIDTH_CCC_DEFAULT" not in "".join(p.read_text() for p in out.parent.iterdir())
    rc2, _, _ = _compile(tmp_path, "True", "quiet")
    captured = capsys.readouterr()
    assert rc2 == 0 and "RULE_WIDTH_CCC_DEFAULT" not in captured.out + captured.err
    assert "warnings" not in json.loads(captured.out)
