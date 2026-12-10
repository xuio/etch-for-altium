"""SchLib display modes (alternate graphics): inspect + plan/apply are registered and keep their safety rules."""
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = PLUGIN / "SchLibDisplayModeActions.cs"
ACTIONS = ("library.symbol.display_modes.inspect", "library.symbol.display_modes.plan", "library.symbol.display_modes.apply")


def test_display_mode_actions_are_catalogued_dispatched_and_compiled_into_the_worker():
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    dispatch = (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    from etch_for_altium.etch_mcp_capabilities import ACTIONS as DESCRIPTORS

    for action in ACTIONS:
        assert f'new("{action}", "library"' in catalog, action
        assert f'"{action}" => SchLibDisplayModeActions.' in dispatch, action
        assert action in DESCRIPTORS, action
    assert 'Include="..\\Etch.Plugin\\SchLibDisplayModeActions.cs"' in worker
    assert DESCRIPTORS["library.symbol.display_modes.apply"]["effect"] == "write-design"


def test_mode_zero_is_protected_and_removal_of_graphics_needs_allow_delete():
    text = SOURCE.read_text(encoding="utf-8")
    assert re.search(r"remove\.Contains\(0\)\)\s*throw new ApiException\(400, \"DISPLAY_MODE_NORMAL_PROTECTED\"", text)
    assert '"DELETE_NOT_CONFIRMED"' in text and "allowDelete" in text
    assert '"DISPLAY_MODE_COUNT_BELOW_KEPT"' in text, "a count below the kept modes must be refused, not truncate"


def test_apply_is_hash_bound_reads_back_after_reopen_and_rolls_back_byte_exact():
    text = SOURCE.read_text(encoding="utf-8")
    assert '"NATIVE_STATE_STALE"' in text and '"expected_sha256"' in text
    assert "SameCensus(census, change.ExpectedCensus)" in text and '"DISPLAY_MODES_READBACK_MISMATCH"' in text
    assert '"DISPLAY_MODES_APPLY_ROLLED_BACK"' in text and '"ROLLBACK_FAILED"' in text
    # The fault hook exists for the live rollback proof only: apply accepts it, plan does not.
    plan = re.search(r'JsonFields\.Only\(parameters, "library\.symbol\.display_modes\.plan params"[^;]*;', text)
    apply = re.search(r'JsonFields\.Only\(parameters, "library\.symbol\.display_modes\.apply params"[^;]*;', text)
    assert plan and apply and "inject_fault" not in plan.group(0) and '"inject_fault"' in apply.group(0)
    run = text[text.index("private static object Run("):]
    assert 'TryGetProperty("inject_fault"' not in run, "only Apply may read the fault hook"
    assert '"DISPLAY_MODES_INSPECT_MUTATED_FILE"' in text and '"DISPLAY_MODES_PLAN_MUTATED_FILE"' in text
    assert "research." not in text
