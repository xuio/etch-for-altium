"""Source checks: portable OutJob board sources and the Rules Editor rule export."""
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
OUTPUTS = (PLUGIN / "OutJobOutputsActions.cs").read_text(encoding="utf-8")
EXPORT = (PLUGIN / "PcbRuleExportActions.cs").read_text(encoding="utf-8")
IMPORT = (PLUGIN / "PcbRuleImportActions.cs").read_text(encoding="utf-8")


def test_pcb_outputs_store_the_project_relative_pcb_document():
    assert 'PcbSource = "[PCB Document]"' in OUTPUTS
    stored = OUTPUTS[OUTPUTS.index("private static string StoredSource"):OUTPUTS.index("private static string[] ProjectBoards")]
    assert 'return "";' in stored and "DM_FullPath" not in stored
    assert "match.SetDocumentPath(StoredSource(project, want));" in OUTPUTS
    # An explicit outputs[].source (a project with a board and its panel) is stored as that board's full path.
    assert "if (want.Board is not null) return want.Board;" in stored
    assert "Path.GetFileName(boards[0])" not in OUTPUTS


def test_plan_reports_a_board_named_by_file_or_full_path_as_set_source():
    assert 'op = "set-source"' in OUTPUTS
    assert "DM_GetRawDocumentPath()" in OUTPUTS
    names = OUTPUTS[OUTPUTS.index("internal static bool NamesBoard"):]
    assert "StartsWith('[')" in names  # tokens such as [Project Physical Documents] are never rewritten


def test_rules_export_drives_the_rules_editor_not_the_typed_writer():
    assert "SaveRulesToFile" not in EXPORT
    assert "PcbRuleImportActions.RunEditor(Action" in EXPORT
    assert '"Export Rules..."' in EXPORT and '"TXPBitBtn", "Cancel"' in EXPORT
    assert "focusFirstNode: true" in EXPORT and "VkHome" in IMPORT
    assert '"PCB Rule Files (*.rul)"' in EXPORT
    episode = EXPORT[EXPORT.index("private static void RequireEpisode"):]
    assert "#32770:" in episode and "TSelectDesignRulesForm:Select Design Rules" in episode


def test_export_dialog_aliases_resolve_to_audited_profiles():
    profiles = json.loads((ROOT / "config/dialog-structural-identities.json").read_text(encoding="utf-8"))["profiles"]
    by_alias = {alias: profile for profile in profiles for alias in profile["aliases"]}
    save = by_alias[re.search(r'SaveFileAlias = "(sha256:[0-9a-f]{64})"', EXPORT).group(1)]
    assert save["class_name"] == "#32770" and save["normalized_title"] == "Export Rules to File"
    assert '["Button","1","","\\u0026Save"]' in save["skeleton"]
    selector = by_alias[re.search(r'SelectorAlias = "(sha256:[0-9a-f]{64})"', EXPORT).group(1)]
    assert selector["class_name"] == "TSelectDesignRulesForm" and any('"Export"' in row for row in selector["skeleton"])
    menu = by_alias[re.search(r'MenuAlias = "(sha256:[0-9a-f]{64})"', IMPORT).group(1)]
    assert '["menu-item","TClientDxBarItemLink","Export Rules..."]' in menu["skeleton"]


def test_export_never_saves_the_board_and_reads_the_file_back():
    assert "DoSafeFileSave" not in EXPORT
    assert "PCBDOC_CHANGED_BY_EXPORT" in EXPORT and "RulFileProjection.Read(temporary)" in EXPORT
    assert "ContentFingerprint" not in EXPORT  # file dialogs show local folder names; results carry no window content


def test_rules_import_and_export_take_expected_hashes_in_any_printed_form():
    # RULES-STALE1: import compared expected_sha256 with `!=`, so an upper-case hash (Get-FileHash) of an
    # unchanged board was refused NATIVE_STATE_STALE. Both actions use the one hash normalization.
    assert "if (input != expected)" not in IMPORT and "if (rulesHash != expectedRules)" not in IMPORT
    assert "Etch.ProviderData.FileSha256.Matches(expected, input)" in IMPORT
    assert "Etch.ProviderData.FileSha256.Matches(expectedRules, rulesHash)" in IMPORT
    assert "Etch.ProviderData.FileSha256.Matches(expected, input)" in EXPORT
    assert "string.Equals(expected, input, StringComparison.OrdinalIgnoreCase)" not in EXPORT
