"""BATCH-FIX4 (post-BENCH1R fixes, H212/H215).

A: an apply that plans 0 changes writes no ``.etch-backups`` copy (no write, no backup): pcb.planes.apply takes its
   backup only after it counted a change, right before the save; its "unchanged" reply carries backup null.
B: workspace.close_project takes the canonical ``project`` (wire ``project_path``, etch_naming) or ``project_handle``
   as an either-of; no wire ``path`` (BATCH-FIX4E, ruling Option 1).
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


def test_planes_noop_file_changed_is_returned_not_rollback_failed():
    # BATCH-FIX4B (main 11:27, flag 2): a no-op never saves; a disk hash that still differs after it is the
    # existing PLANES_NOOP_FILE_CHANGED error, not a ROLLBACK_FAILED 500 from DiscardUnsaved.
    body = _body("PcbTopologyActions.cs", "internal static object PlanesApply(")
    passthrough = body.index('"PLANES_NOOP_FILE_CHANGED" or "PLANES_INPUT_CHANGED_BEFORE_SAVE"')
    assert passthrough < body.index("when (backup is null) { DiscardUnsaved(")
    clause = body[passthrough:body.index("}", body.index("throw;", passthrough)) + 1]
    assert "Close(client, context.Path)" in clause and "throw;" in clause and "DiscardUnsaved" not in clause


def test_eco_noop_apply_takes_no_backup():
    # BATCH-FIX4B (main 11:27, flag 1): any apply that plans 0 changes takes no backup, ECO apply included.
    text = (PLUGIN / "PcbEcoActions.cs").read_text(encoding="utf-8")
    start = text.rindex("var beforeHash = Hash(pcbPath);", 0, text.index('status = "no-op"'))
    body = text[start:text.index("internal static object[] Describe(")]
    noop = body.index('status = "no-op"')
    assert "var backup = Backup(pcbPath);" not in body
    assert "string? backup = null;" in body
    backup = body.index("backup = Backup(pcbPath);")
    assert noop < backup < body.index("Action_PerformECOs(true)"), "backup after the no-op reply, before the write"
    rollback = body[body.index("catch (Exception error)"):]
    assert "if (backup is null)" in rollback and "beforeHash" in rollback


# --- B -------------------------------------------------------------------------------------------------------------

def test_close_project_takes_project_or_handle_not_path():
    body = _body("WorkspaceActions.cs", "internal static object CloseProject(")
    only = body[body.index("JsonFields.Only("):body.index(";", body.index("JsonFields.Only("))]
    assert '"project_path"' in only and '"project_handle"' in only and '"path"' not in only
    assert "PROJECT_PATH_ALIAS_CONFLICT" not in body
    assert "PROJECT_PATH_REQUIRED" in body


def test_close_project_params_are_an_either_of():
    import json
    params = json.loads((ROOT / "generated" / "action-params.json").read_text(encoding="utf-8"))
    entry = params.get("actions", params)["workspace.close_project"]["params"]
    assert "path" not in entry
    assert entry["project_path"].get("required") is not True
    assert entry["project_path"].get("required_unless") == "project_handle"
    assert entry["project_handle"].get("required_unless") == "project_path"


def test_close_project_capability_lists_project_not_path():
    from etch_for_altium import etch_mcp_capabilities as caps
    text = Path(caps.__file__).read_text(encoding="utf-8")
    line = next(row for row in text.splitlines() if "'workspace.close_project'" in row)
    assert '"path":' not in line and '"project_path": "design-doc"' in line and '"project_handle": "handle"' in line


def test_close_project_handle_is_never_path_checked():
    # D (TUNE-RE4 Flag 3): a handle is not a path; the ADS check (RequireAllowedPath) runs on project/project_path only.
    body = _body("WorkspaceActions.cs", "internal static object CloseProject(")
    handle_branch = body.index("return CloseOutsideProject(client, handle);")
    assert handle_branch < body.index("RequireAllowedPath(")
    outside = _body("WorkspaceActions.cs", "private static object CloseOutsideProject(")
    assert "RequireAllowedPath(" not in outside[:outside.index("DM_ProjectFullPath()")]
    import json
    params = json.loads((ROOT / "generated" / "action-params.json").read_text(encoding="utf-8"))["actions"]
    assert params["workspace.close_project"]["params"]["project_handle"]["type"] == "string"


def test_close_project_handle_given_as_project_is_named():
    # D: {project: "outside:1-..."} was refused as an NTFS stream (403 PATH_ALTERNATE_DATA_STREAM_NOT_ALLOWED);
    # it is refused as a handle in the path key, before the path check; a real ADS path still hits the path check.
    body = _body("WorkspaceActions.cs", "internal static object CloseProject(")
    named = body.index("PROJECT_HANDLE_AS_PATH")
    assert "OutsideProjectHandle.TryParse(supplied!)" in body
    assert named < body.index("RequireAllowedPath(")
    config = (ROOT / "native/managed-plugin/src/Etch.Plugin/ServerConfig.cs").read_text(encoding="utf-8")
    assert "PATH_ALTERNATE_DATA_STREAM_NOT_ALLOWED" in config
    from etch_for_altium import etch_errors
    assert "PROJECT_HANDLE_AS_PATH" in etch_errors.CODES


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


def test_mil_board_layer_width_read_back_is_no_change():
    # BATCH-FIX4E: Altium stores lengths in 1/10000 mil (2.54 nm, board_outline._NM_PER_INTERNAL); 0.4 mm is
    # 157480 units, which read back as 399999 nm on a mil board. Both sides round to that unit before the compare.
    board = _width({**TOP, "layers": [{"layer": "Bottom Layer", "min": "100000nm", "preferred": "250000nm",
                                        "max": "399999nm"}]})
    desired = _width({**TOP, "layers": [{"layer": "Bottom Layer", "min": "0.1mm", "preferred": "0.25mm",
                                          "max": "0.4mm"}]})
    assert etch_board.same_rule(board, desired)


def test_mil_board_top_value_filling_a_layer_rounds_to_the_unit():
    # BATCH-FIX4E: a layer field the book leaves out takes the top-level value (300000 nm, unrounded); the mil board
    # reads that layer back as 299999 nm (118110 units). Both round to 1/10000 mil before the compare.
    board = _width({**TOP, "max_nm": 299999, "layers": [{"layer": "Bottom Layer", "min": "100000nm",
                                                         "preferred": "250000nm", "max": "299999nm"}]})
    desired = _width({**TOP, "layers": [{"layer": "Bottom Layer", "min": "0.1mm", "preferred": "0.25mm"}]})
    assert etch_board.same_rule(board, desired)


def test_mil_board_layer_equal_to_the_unrounded_top_is_no_change():
    board = _width({**TOP, "max_nm": 299999, "layers": [{"layer": "Bottom Layer", "max": "299999nm"}]})
    assert etch_board.same_rule(board, _width(dict(TOP)))


def test_one_internal_unit_off_is_a_change():
    # 399997 nm is 157479 units, one unit below 0.4 mm: a real change, no tolerance beyond the unit rounding.
    board = _width({**TOP, "layers": [{"layer": "Bottom Layer", "min": "100000nm", "preferred": "250000nm",
                                        "max": "399997nm"}]})
    desired = _width({**TOP, "layers": [{"layer": "Bottom Layer", "min": "0.1mm", "preferred": "0.25mm",
                                          "max": "0.4mm"}]})
    assert not etch_board.same_rule(board, desired)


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


# BATCH-FIX4C (Flag 3): pcb.rules.apply resolves a layer by its name or by TOPLAYER/BOTTOMLAYER/MIDLAYERn
# (RenderLayerResolver.StackLayer) and the export writes the stack name, so the compare keys both through the
# board's stackup (layer id), not the upper-cased text. Live par8: applied "BOTTOMLAYER", exported "Bottom Layer".
STACK = [{"name": "Top Layer", "layer_id": 1, "layer_kind": "eV6_TopLayer"},
         {"name": "Internal Plane 1", "layer_id": 39, "layer_kind": "eV6_InternalPlane1"},
         {"name": "Mid-Layer 1", "layer_id": 2, "layer_kind": "eV6_MidLayer1"},
         {"name": "Bottom Layer", "layer_id": 32, "layer_kind": "eV6_BottomLayer"}]
EXPORTED = [{"layer": "Bottom Layer", "min": "100000nm", "preferred": "250000nm", "max": "400000nm"}]


def test_token_and_stack_name_are_one_layer():
    desired = _width({**TOP, "layers": [{"layer": "BOTTOMLAYER", "min": "0.1mm", "preferred": "0.25mm", "max": "0.4mm"}]})
    assert etch_board.same_rule(_width({**TOP, "layers": EXPORTED}), desired, stack=STACK)


def test_midlayer_token_and_spelling_resolve_by_layer_id():
    board = _width({**TOP, "layers": [{**EXPORTED[0], "layer": "Mid-Layer 1"}]})
    for name in ("MIDLAYER1", "mid-layer 1", "MidLayer1"):
        desired = _width({**TOP, "layers": [{**EXPORTED[0], "layer": name}]})
        assert etch_board.same_rule(board, desired, stack=STACK), name
    assert not etch_board.same_rule(board, _width({**TOP, "layers": EXPORTED}), stack=STACK)


def test_plan_uses_the_board_stackup_for_width_layers():
    rule = _width({**TOP, "layers": EXPORTED})
    current = {"stackup": STACK, "rules": [rule]}
    desired = {"rules": [_width({**TOP, "layers": [{**EXPORTED[0], "layer": "BOTTOMLAYER"}]})]}
    assert "rules" not in etch_board.plan(current, desired)
