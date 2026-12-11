"""BATCH-FIX4 (post-BENCH1R fixes, H212/H215).

A: an apply that plans 0 changes writes no ``.etch-backups`` copy (no write, no backup): pcb.planes.apply takes its
   backup only after it counted a change, right before the save; its "unchanged" reply carries backup null.
B: workspace.close_project accepts ``path`` like the other document actions; ``project_path`` stays as an alias.
C: the rules export (PcbRuleActions.Specs, read by pcb.board_setup.inspect / ``etch board export``) writes a Width
   rule's per-layer values in properties.layers, and the board plan compares them, so export -> apply round-trips.
"""
from __future__ import annotations

import re
from pathlib import Path

from etch_for_altium import etch_board

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin"


def _body(file: str, start: str) -> str:
    text = (PLUGIN / file).read_text(encoding="utf-8")
    index = text.index(start)
    nxt = re.compile(r"^    (?:internal|private|public) static ", re.M).search(text, index + 10)
    return text[index:nxt.start() if nxt else len(text)]


# --- A -------------------------------------------------------------------------------------------------------------

def test_planes_noop_apply_takes_no_backup():
    body = _body("PcbTopologyActions.cs", "internal static object PlanesApply(")
    unchanged = body.index('status = "unchanged"')
    backup = body.index("Backup(context.Path, inputSha)")
    assert unchanged < backup < body.index("SaveReopen(client, context)"), \
        "the backup belongs after the no-change reply and before the save"
    reply = body[unchanged:body.index("};", unchanged)]
    assert "backup = (string?)null" in reply


def test_planes_failure_before_the_backup_discards_unsaved_memory():
    body = _body("PcbTopologyActions.cs", "internal static object PlanesApply(")
    assert "when (backup is null)" in body and "DiscardUnsaved(" in body
    helper = _body("PcbTopologyActions.cs", "internal static void DiscardUnsaved(")
    assert "inputSha256" in helper and "ROLLBACK_FAILED" in helper


# --- B -------------------------------------------------------------------------------------------------------------

def test_close_project_accepts_path_alias():
    body = _body("WorkspaceActions.cs", "internal static object CloseProject(")
    only = body[body.index("JsonFields.Only("):body.index(";", body.index("JsonFields.Only("))]
    assert '"path"' in only and '"project_path"' in only
    assert "PROJECT_PATH_ALIAS_CONFLICT" in body


def test_close_project_capability_lists_path():
    from etch_for_altium import etch_mcp_capabilities as caps
    text = Path(caps.__file__).read_text(encoding="utf-8")
    line = next(row for row in text.splitlines() if "'workspace.close_project'" in row)
    assert '"path": "design-doc"' in line and '"project_path": "design-doc"' in line


# --- C -------------------------------------------------------------------------------------------------------------

def test_specs_write_width_layers():
    body = _body("PcbRuleActions.cs", "internal static (object[] Managed, object[] Unmanaged) Specs(")
    assert "WidthLayerSpecs(" in body
    helper = _body("PcbRuleActions.cs", "internal static object[] WidthLayerSpecs(")
    assert "SignalLayerRows(board)" in helper and 'nm"' in helper


def _width(props: dict) -> dict:
    return {"name": "W", "kind": "width", "scope1": "All", "scope2": "All", "enabled": True, "comment": "",
            "priority": 1, "properties": props}


TOP = {"min_nm": 150000, "preferred_nm": 200000, "max_nm": 300000, "impedance_driven": False,
       "check_connected_copper": True}


def test_exported_layers_round_trip_as_no_change():
    board = _width({**TOP, "layers": [{"layer": "Bottom Layer", "min": "100000nm", "preferred": "250000nm",
                                        "max": "400000nm"}]})
    desired = _width({**TOP, "layers": [{"layer": "Bottom Layer", "min": "0.1mm", "preferred": "0.25mm",
                                          "max": "0.4mm"}]})
    assert etch_board.same_rule(board, desired)


def test_dropping_layers_is_a_change():
    board = _width({**TOP, "layers": [{"layer": "Bottom Layer", "min": "100000nm", "preferred": "250000nm",
                                        "max": "400000nm"}]})
    assert not etch_board.same_rule(board, _width(dict(TOP)))


def test_a_layer_equal_to_the_top_values_is_no_change():
    desired = _width({**TOP, "layers": [{"layer": "Bottom Layer", "min": "0.15mm"}]})
    assert etch_board.same_rule(_width(dict(TOP)), desired)


def test_different_layer_value_is_a_change():
    board = _width({**TOP, "layers": [{"layer": "Bottom Layer", "min": "100000nm", "preferred": "250000nm",
                                        "max": "400000nm"}]})
    desired = _width({**TOP, "layers": [{"layer": "Bottom Layer", "min": "0.1mm", "preferred": "0.26mm",
                                          "max": "0.4mm"}]})
    assert not etch_board.same_rule(board, desired)
