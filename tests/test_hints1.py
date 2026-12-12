"""HINTS-1: per-row fix hints in the copper check, one not-found code (PATH_NOT_FOUND) on CLI and MCP,
schematic.apply accepts if_hash."""
from __future__ import annotations

import json
from pathlib import Path

import pytest

from etch_for_altium import copper_check, schematic_plan_ir

ROOT = Path(__file__).resolve().parents[1]


def _report(*rows):
    result = {"rows": list(rows), "stats": {}, "rules": {}, "tented": False, "layers": [], "planes": []}
    return copper_check.report(result, top=50)


def _row(cls, objects, measured, required, nets=("A", "B"), **extra):
    return dict({"class": cls, "nets": list(nets), "objects": list(objects), "at_mm": [1.0, 2.0],
                 "measured_mm": measured, "required_mm": required}, **extra)


def test_every_blocking_row_carries_a_hint_with_action_and_number():
    v = _report(_row("Clearance", ["A:track#0", "B:via#1"], 0.1, 0.2),
                _row("Width", ["A:track#3"], 0.1, 0.2, nets=("A",), limit="min", layer="Top Layer"),
                _row("Width", ["A:track#4"], 0.6, 0.5, nets=("A",), limit="max", layer="Top Layer"),
                _row("HoleToHoleClearance", ["A:via#0", "B:via#2"], 0.15, 0.254),
                _row("ViasUnderSMD", ["A:via#5", "U1.3"], -0.05, 0, nets=("A",), blocking=True),
                _row("ShortCircuit", ["A:track#0", "B:track#1"], -0.02, 0),
                _row("MinimumSolderMaskSliver", ["A:via#0", "U1.4"], 0.04, 0.1, layer="Top Layer", blocking=True),
                _row("UnRoutedNet", ["U1.1", "U2.1"], None, None, nets=("A",), island_objects=2),
                _row("DanglingVia", ["A:via#9"], None, None, nets=("A",), layers_touched=1),
                _row("DiffPairsRouting", ["P", "N"], 3.0, 2.0, nets=("P", "N"), violation=True))
    hints = {(r["class"], r.get("limit")): r["hint"] for r in v["top"]}
    assert hints[("Clearance", None)] == "move B:via#1 by >= 0.1 mm from A:track#0 (gap 0.1 < 0.2 mm)"
    assert hints[("Width", "min")] == "widen A:track#3 to >= 0.2 mm (now 0.1 mm)"
    assert hints[("Width", "max")] == "narrow A:track#4 to <= 0.5 mm (now 0.6 mm)"
    assert hints[("HoleToHoleClearance", None)].startswith("move A:via#0 or B:via#2 apart by >= 0.104 mm")
    assert "move via A:via#5 off pad U1.3 by >= 0.05 mm" in hints[("ViasUnderSMD", None)]
    assert "B:track#1" in hints[("ShortCircuit", None)] and ">= 0.02 mm" in hints[("ShortCircuit", None)]
    assert "by >= 0.06 mm" in hints[("MinimumSolderMaskSliver", None)]
    assert hints[("UnRoutedNet", None)].startswith("route A: join U2.1 to U1.1")
    assert hints[("DanglingVia", None)].startswith("connect via A:via#9")
    assert "by >= 1 mm" in hints[("DiffPairsRouting", None)]
    assert all(len(h) <= 160 for h in hints.values())


def test_hint_deficit_rounds_up_and_out_file_rows_carry_it(tmp_path):
    out = tmp_path / "rows.json"
    v = copper_check.report({"rows": [_row("Clearance", ["a", "b"], 0.12341, 0.2)], "stats": {}, "rules": {},
                             "tented": False, "layers": [], "planes": []}, out=str(out))
    assert "by >= 0.0766 mm" in v["top"][0]["hint"]          # 0.07659 rounded up: the move is enough
    assert json.loads(out.read_text())["rows"][0]["hint"] == v["top"][0]["hint"]


def test_passing_pair_row_has_no_hint():
    v = _report(_row("DiffPairsRouting", ["P", "N"], 1.0, 2.0, nets=("P", "N"), violation=False))
    assert v["top"] == [] and "hint" not in json.dumps(v["diff_pairs"])


# ---------------------------------------------------------------- (B) one not-found code
def test_missing_input_is_path_not_found_in_the_library(tmp_path):
    with pytest.raises(copper_check.CopperCheckError) as e:
        copper_check.check_files([str(tmp_path / "nope.json")])
    assert e.value.code == "PATH_NOT_FOUND"
    copper = tmp_path / "copper.json"; copper.write_text("{}", encoding="utf-8")
    with pytest.raises(copper_check.CopperCheckError) as e:
        copper_check.check_files([str(copper)], rules=str(tmp_path / "nope.RUL"))
    assert e.value.code == "PATH_NOT_FOUND"


def test_old_not_found_code_is_gone():
    from etch_for_altium import etch_errors
    assert "COPPER_CHECK_INPUT_NOT_FOUND" not in etch_errors.reference_markdown()
    assert "COPPER_CHECK_INPUT_NOT_FOUND" not in (ROOT / "docs" / "COPPER-WORKFLOW.md").read_text(encoding="utf-8")


# ---------------------------------------------------------------- (C) schematic.apply if_hash
def _observe(sha):
    return lambda path: {"native_sha256": sha}


@pytest.mark.parametrize("key", ["if_hash", "expected_sha256"])
def test_schematic_apply_stale_hash_refused_for_either_name(key):
    with pytest.raises(ValueError, match="SCHDOC_HASH_STALE"):
        schematic_plan_ir.apply_via_plan(lambda a, p: {}, {"path": "C:/x.SchDoc", key: "a" * 64, "operations": []},
                                         observe=_observe("b" * 64))


def test_schematic_apply_refuses_two_different_hashes():
    with pytest.raises(ValueError, match="if_hash"):
        schematic_plan_ir.apply_via_plan(lambda a, p: {}, {"path": "C:/x.SchDoc", "if_hash": "a" * 64,
                                                           "expected_sha256": "b" * 64, "operations": []},
                                         observe=_observe("a" * 64))


def test_schematic_apply_declares_if_hash():
    from etch_for_altium import etch_mcp_capabilities
    assert etch_mcp_capabilities.ACTIONS["schematic.apply"]["params"]["if_hash"] == "handle"
    params = json.loads((ROOT / "generated" / "action-params.json").read_text(encoding="utf-8"))["actions"]["schematic.apply"]
    assert "if_hash" in params["params"] and not params["params"]["expected_sha256"].get("required")
    src = (ROOT / "native/managed-plugin/src/Etch.Plugin/SchematicActions.cs").read_text(encoding="utf-8")
    assert '"compare", "if_hash"' in src


def test_stale_pour_hint_says_repour():
    hint = copper_check._hint(_row("StalePour", ["GND pour on Bottom Layer", "S:via#0"], 0.1, 0.15, nets=("GND",),
                                   pour="GND pour on Bottom Layer", objects_near=2, blocking=False))
    assert hint.startswith("repour GND pour on Bottom Layer (poured 0.1 < 0.15 mm from S:via#0") and len(hint) <= 160
