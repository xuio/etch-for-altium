"""Client side of altium.settings.get|apply and the native catalog/safety guards."""
import re
from pathlib import Path

import pytest

from etch_for_altium import etch_settings

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "native/managed-plugin/src/Etch.Plugin/SettingsActions.cs"

CENSUS = {
    "altium_version": "26.10.1.5", "fingerprint": "sha256:" + "a" * 64, "engine_fingerprint": "sha256:" + "b" * 64,
    "settings": [
        {"section": "advanced", "key": "PCB.Rules.RuleSets", "type": "bool", "value": False, "default_value": False, "beta": True, "writable": True},
        {"section": "pcb_editor", "key": "PolygonRepour", "type": "int", "value": 0, "default_value": None, "beta": None, "writable": True},
        {"section": "pcb_editor", "key": "RotationStep", "type": "double", "value": 90.0, "default_value": None, "beta": None, "writable": True},
        {"section": "pcb_editor", "key": "UndoRedoStackSize", "type": "int", "value": 30, "default_value": None, "beta": None, "writable": False},
        {"section": "pcb_editor", "key": "DefaultPrimsPermanent", "type": "bool", "value": False, "writable": True},
        {"section": "sch_editor", "key": "DefaultPrimsPermanent", "type": "bool", "value": True, "writable": True},
    ],
}


def test_plan_binds_each_change_to_the_current_value_and_drops_no_ops():
    changes = etch_settings.plan(CENSUS, ["PCB.Rules.RuleSets=on", "PolygonRepour=2", "pcb_editor/RotationStep=45", "sch_editor/DefaultPrimsPermanent=true"])
    assert changes == [
        {"section": "advanced", "key": "PCB.Rules.RuleSets", "from": False, "to": True},
        {"section": "pcb_editor", "key": "PolygonRepour", "from": 0, "to": 2},
        {"section": "pcb_editor", "key": "RotationStep", "from": 90.0, "to": 45.0},
    ]


@pytest.mark.parametrize("assignment,message", [
    ("Nope=1", "not a reviewed setting"),
    ("DefaultPrimsPermanent=true", "several sections"),
    ("UndoRedoStackSize=10", "no public setter"),
    ("PolygonRepour=two", "expects a int"),
    ("RotationStep=nan", "expects a double"),
    ("PCB.Rules.RuleSets=maybe", "expects a bool"),
    ("PolygonRepour", "expected [section/]key=value"),
])
def test_plan_rejects_unknown_ambiguous_read_only_and_mistyped_settings(assignment, message):
    with pytest.raises(ValueError, match=re.escape(message)):
        etch_settings.plan(CENSUS, [assignment])


def test_apply_without_changes_does_not_touch_the_host():
    class Bridge:
        def call(self, *_):
            pytest.fail("no-op apply must not call the host")
    assert etch_settings.apply(Bridge(), []) == {"status": "unchanged", "changes": []}


def test_native_side_reads_only_the_reviewed_catalog_and_denies_account_names_first():
    source = NATIVE.read_text() + (NATIVE.parent / "SettingsCatalogue.cs").read_text()
    assert source.count('"PCB.Rules.RuleSets"') == 2          # catalog + engine set
    assert "System.MBAEngine.UseOpenCascade" in source
    assert "if (SettingsCensus.Denied(key) || !options.OptionExists(key))" in source
    assert "license|licence|licensing" in source and "workspace" in source and "altium.?365" in source
    assert "_ => (null, null)   // strings need their own semantic review" in source
    for forbidden in ("Registry", "DXPPrf", "File.Write", "BindingFlags.NonPublic"):
        assert forbidden not in source, forbidden


def test_native_apply_is_value_guarded_read_back_rolled_back_and_single_instance():
    source = NATIVE.read_text()
    assert '"SETTINGS_STALE"' in source and '"SETTINGS_WRITE_NOT_ADOPTED"' in source and '"SETTINGS_ROLLBACK_FAILED"' in source
    assert 'Process.GetProcessesByName("X2").Length' in source and '"SETTINGS_OTHER_ALTIUM_RUNNING"' in source
    apply = source[source.index("internal static object Apply("):source.index("internal static object EngineSummary(")]
    assert apply.index("SETTINGS_OTHER_ALTIUM_RUNNING") < apply.index("Write(client, current, to)")
    assert apply.index("SETTINGS_STALE") < apply.index("Write(client, current, to)")
