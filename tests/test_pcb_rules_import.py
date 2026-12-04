"""Source contract for pcb.rules.import (C2): Altium's own Rules Editor import chain only."""
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (POC / "PcbRuleImportActions.cs").read_text()
PROJECTION = (POC / "RulFileProjection.cs").read_text()


def test_action_is_registered_mutating_and_compiled_into_the_worker():
    catalog = (POC / "CapabilityCatalog.cs").read_text()
    assert re.search(r'new\("pcb\.rules\.import", "pcb", "available", true,', catalog)
    assert '"pcb.rules.import" => PcbRuleImportActions.Import(client, parameters)' in (POC / "ManagedActions.cs").read_text()
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text()
    assert "PcbRuleImportActions.cs" in worker and "RulFileProjection.cs" in worker
    actions = json.loads((ROOT / "generated/actions.json").read_text())["actions"]
    assert any(row["action"] == "pcb.rules.import" and row["mutating"] for row in actions)


def test_default_mode_is_replace_all_and_modes_map_to_the_exact_ui_choices():
    assert 'JsonFields.String(parameters, "mode") ?? "replace-all"' in SOURCE
    assert '["replace-all"] = "Replace all"' in SOURCE
    assert '["add"] = "Add to existing rules"' in SOURCE
    assert '["add-replace"] = "Add and replace matching rules"' in SOURCE
    assert '"RULES_IMPORT_MODE_INVALID"' in SOURCE


def test_every_dialog_is_declared_with_one_audited_identity_and_one_control():
    allows = re.findall(r'new(?:\s*ActionDialogPolicy\.Allow)?\((\w+Alias), "([^"]+)", ([^,]+), "([^"]+)", ([^,\n]+)', SOURCE)
    declared = {(alias, cls, control_class) for alias, cls, _title, control_class, _text in allows}
    assert declared == {
        ("EditorAlias", "TForm_DesignRules", "TXPBitBtn"),
        ("MenuAlias", "TdxBarSubMenuControl", "TClientDxBarItemLink"),
        ("ImportFileAlias", "#32770", "Button"),
        ("SelectorAlias", "TSelectDesignRulesForm", "TXPBitBtn"),
        ("ConflictAlias", "TThemedTaskDialog", "TVistaSpeedButton"),
    }
    assert '"Import Rules...", Activation: ActionDialogPolicy.ControlActivation.MenuItemMouse' in SOURCE
    assert 'ConflictTitle, "TVistaSpeedButton", choice,\n                    Activation: ActionDialogPolicy.ControlActivation.ExactControlMouse' in SOURCE
    assert "Deferred: true" in SOURCE and "policy.HandleDeclared(window, editor)" in SOURCE
    assert "Variants: [ImportFileLateAlias]" in SOURCE
    # Never a Cancel/Yes/Save/sign-in style control, never an empty allow-list.
    assert not re.search(r'"(Cancel|&Yes|Yes|&Save|Save|Sign in)"', SOURCE)


def test_aliases_resolve_to_the_audited_profiles_including_mm_editor_title():
    profiles = json.loads((ROOT / "config/dialog-structural-identities.json").read_text())["profiles"]
    by_alias = {alias: profile for profile in profiles for alias in profile["aliases"]}
    for name in ("EditorAlias", "MenuAlias", "ImportFileAlias", "ImportFileLateAlias", "SelectorAlias", "ConflictAlias"):
        alias = re.search(name + r' = "(sha256:[0-9a-f]{64})"', SOURCE).group(1)
        assert alias in by_alias, name
    editor = by_alias[re.search(r'EditorAlias = "(sha256:[0-9a-f]{64})"', SOURCE).group(1)]
    pattern = re.compile(editor["title_pattern"])
    assert pattern.match("PCB Rules and Constraints Editor [mil]") and pattern.match("PCB Rules and Constraints Editor [mm]")
    assert not pattern.match("PCB Rules and Constraints Editor [cm]") and not pattern.match("PCB Rules and Constraints Editor [mm] x")
    selector = by_alias[re.search(r'SelectorAlias = "(sha256:[0-9a-f]{64})"', SOURCE).group(1)]
    assert selector["sha256"].startswith("sha256:e33d2bbe") and selector["class_name"] == "TSelectDesignRulesForm"


def test_public_editor_route_only_and_no_engine_or_research_paths():
    assert "RunDesignRulesDialog(" in SOURCE and ', true, "", true);' in SOURCE
    for forbidden in ('"PCB:EditRules"', "rul.engine", "rul.gui", "NativeBindings", "research", "Gaps", "codex-research", "SendInput", "SetForegroundWindow"):
        assert forbidden not in SOURCE, forbidden
    assert "ForegroundLease.Acquire()" in SOURCE
    assert "PrepareSelector" in SOURCE and "projection.NamesSha256" in SOURCE and '"Default Rule Set"' in SOURCE


def test_mutation_is_saved_reopened_read_back_and_rolled_back_byte_exactly():
    assert "PcbRuleActions.Backup(path)" in SOURCE
    assert "EtchSelfWriteGuard.BeginSelfSave()" in SOURCE and 'DoSafeFileSave("")' in SOURCE
    assert "ReadCensus(reopened)" in SOURCE and "Oracle(mode, cold, census, projection, expectedNames)" in SOURCE
    assert "File.Copy(backup, path, true)" in SOURCE and '"PCB_RULES_IMPORT_ROLLED_BACK"' in SOURCE and '"ROLLBACK_FAILED"' in SOURCE
    assert "cold != beforeJson" in SOURCE


def test_rules_file_projection_is_read_only_and_public():
    assert "[OptionalRe(" not in PROJECTION  # owner D3a 2026-12-04: .RUL text parser is public
    for writer in ("File.Write", "WriteAll", "File.Create", "StreamWriter"):
        assert writer not in PROJECTION
