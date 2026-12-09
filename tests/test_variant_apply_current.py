"""design.variant.apply keeps the user's current variant (VARIANT-APPLY-SETS-CURRENT).

The apply used to select the last managed variant (DM_SetWasSelected + DM_SetCurrentProjectVariant)
and never restore it, so a later design.variant.delete of that variant refused with
VARIANT_CURRENT_DELETE_DENIED. Now the apply records the current variant (null = [No Variations]) and
every variant's WasSelected flag before the writes, restores them in a finally block, re-reads the
current variant after save/reopen and quotes both in the receipt; a different current variant after
reopen fails the apply (and rolls it back) with VARIANT_CURRENT_NOT_RESTORED."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
STATE = (ROOT / "native/managed-plugin/src/Etch.Plugin/VariantStateActions.cs").read_text()
MANAGED_API = (ROOT / "docs/MANAGED-API.md").read_text()


def _body(name: str) -> str:
    start = STATE.index(f"private static {name}") if f"private static {name}" in STATE else STATE.index(name)
    depth, i = 0, STATE.index("{", start)
    for j in range(i, len(STATE)):
        depth += {"{": 1, "}": -1}.get(STATE[j], 0)
        if depth == 0:
            return STATE[start : j + 1]
    raise AssertionError(name)


def test_apply_records_the_current_variant_before_the_writes_and_restores_it_in_finally():
    body = _body("CurrentVariantRestore ApplyResources(")
    record = body.index("IProjectHelper.DM_CurrentProjectVariant(project)")
    core = body.index("ApplyResourcesCore(")
    assert record < core
    restore = body.index("RestoreCurrentVariant(")
    assert re.search(r"finally\s*\{\s*RestoreCurrentVariant\(", body[core:]), "restore must run in a finally after the writes"
    assert core < restore


def test_restore_sets_the_recorded_variant_and_was_selected_flags():
    body = _body("void RestoreCurrentVariant(")
    assert "IProjectHelper.DM_SetCurrentProjectVariant(project, " in body
    assert "DM_SetWasSelected(" in body


def test_receipt_quotes_before_and_after_and_a_changed_current_variant_fails():
    assert '["current_variant_before"]' in STATE
    assert '["current_variant_after"]' in STATE
    assert "VARIANT_CURRENT_NOT_RESTORED" in STATE
    after = STATE.index("project = WorkspaceActions.ResolveProject(")
    check = STATE.index("VARIANT_CURRENT_NOT_RESTORED")
    assert after < check < STATE.index('["current_variant_after"]')


def test_managed_api_documents_that_apply_keeps_the_current_variant():
    assert "VARIANT_CURRENT_NOT_RESTORED" in MANAGED_API
    assert "current_variant_before" in MANAGED_API
