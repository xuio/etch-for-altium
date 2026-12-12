"""CLOSEAUDIT4C: test-only fault_after="save" hooks so live units can reach six rollbacks (CLOSELIVE8: 13 of 14
closeaudit3 methods had no reachable failure). Same mechanism as pcb.via_types.apply / schematic.block.apply: the
forced fault is thrown inside the try right after the native save and goes through the method's normal rollback.
Source/registry level; the live proof is a VM unit."""
from __future__ import annotations

import json
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SAVE = '{ document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }'

HOOKS = [
    # (file, anchor inside the method, action, save statement)
    ("SchematicDocumentActions.cs", '"schematic.document.set-sheet params"', "schematic.document.set-sheet", "SchDocSave.Commit(document, path);"),
    ("SchematicPinSwapGroupActions.cs", '"schematic.pin_swap_groups.apply params"', "schematic.pin_swap_groups.apply", 'throw new ApiException(422, "SCHDOC_SAVE_REJECTED", path);'),
    ("PcbActions.cs", '"pcb.impedance.apply params"', "pcb.impedance.apply", SAVE),
    ("ConnectivityActions.cs", '"pcb.connectivity.apply params"', "pcb.connectivity.apply", SAVE),
    ("OutJobActions.cs", '"outjob.apply params"', "outjob.apply", SAVE),
]


def _method(text: str, anchor: str) -> str:
    at = text.index(anchor)
    start = text.rfind("\n    internal static", 0, at + 1)
    return text[start:text.index("\n    }\n", at)]


@pytest.mark.parametrize(("name", "anchor", "action", "save"), HOOKS, ids=[row[2] for row in HOOKS])
def test_apply_faults_after_the_save_inside_the_rolled_back_try(name, anchor, action, save):
    text = (PLUGIN / name).read_text(encoding="utf-8")
    body = _method(text, anchor)
    assert '"fault_after"' in body[body.index("JsonFields.Only("):], action
    check = body.index('faultAfter is not (null or "save")')
    assert '"INVALID_FIELD_VALUE"' in body[check:check + 300], action
    try_at = body.index("\n        try\n")
    assert check < try_at, action  # refused before anything is touched
    saved = body.index(save, try_at)
    fault = body.index('if (faultAfter == "save")', saved)
    assert '_FORCED_FAULT"' in body[fault:fault + 250], action
    assert fault < body.index("\n        catch (Exception", saved), action


@pytest.mark.parametrize("action", sorted({row[2] for row in HOOKS}))
def test_fault_after_is_a_test_only_role(action):
    from etch_for_altium.etch_mcp_capabilities import ACTIONS  # noqa: PLC0415

    assert ACTIONS[action]["params"]["fault_after"] == "test-only"


@pytest.mark.parametrize("action", sorted({row[2] for row in HOOKS}))
def test_generated_params_list_fault_after(action):
    params = json.loads((ROOT / "generated/action-params.json").read_text())["actions"][action]["params"]
    assert params["fault_after"]["type"] == "string"
