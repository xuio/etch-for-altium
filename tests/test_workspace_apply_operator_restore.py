"""WORKSPACE-APPLY-OPERATOR-RESTORE: design.workspace.apply reopens the operator workspace at its ORIGINAL path (the copy
under out_dir is a content backup only), the job lifecycle declares .dsnwrk documents, and workspace.inspect shows a
current workspace below the work root."""

from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"


def _state() -> str:
    return (SRC / "Etch.Plugin/WorkspaceStateActions.cs").read_text(encoding="utf-8")


def test_operator_workspace_is_reopened_from_its_original_file_never_from_the_backup_copy():
    source = _state()
    assert "RestoreOperator(active, operatorBackup, operatorVerify, operatorHash)" not in source
    assert source.count("RestoreOperator(active, operatorSource(), operatorBackup, operatorVerify, operatorHash, operatorOriginal)") == 3
    assert "var operatorOriginal = OperatorOriginalPath(activePathBefore, journalPath, input.Path);" in source
    # The original is the source only while its bytes are unchanged; else the backup copy (content reference).
    assert ("var operatorSource = () => operatorOriginal is not null && QualifiedHash(operatorOriginal) == operatorOriginalHash "
            "? operatorOriginal : operatorBackup;") in source
    restore = source[source.index("private static bool RestoreOperator("):source.index("private static string NormalizedWorkspace(")]
    assert "workspace.Import_FromFile(source, true);" in restore
    assert '"OPERATOR_WORKSPACE_PATH_DRIFT"' in restore
    assert '{ "operator_workspace_reopened_at_original_path", ' in source


def test_original_path_excludes_missing_relative_target_and_journal_artefacts():
    source = _state()
    helper = source[source.index("internal static string? OperatorOriginalPath("):source.index("private static bool RestoreOperator(")]
    assert "!Path.IsPathRooted(activePath) || !File.Exists(activePath)" in helper
    assert "Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase" in helper
    assert 'full.StartsWith(Path.GetFullPath(journalPath) + ".", StringComparison.OrdinalIgnoreCase)' in helper


def test_lifecycle_declares_dsnwrk_and_inspect_reports_the_current_workspace():
    keys = (SRC / "Etch.ProviderData/DeclaredPathKeys.cs").read_text(encoding="utf-8")
    assert '".dsnwrk"]' in keys
    inspect = (SRC / "Etch.Plugin/WorkspaceActions.cs").read_text(encoding="utf-8")
    assert "workspace_path = EtchPaths.IsInWorkRoot(workspacePath) ? workspacePath : null," in inspect
    assert "workspace_in_work_root = EtchPaths.IsInWorkRoot(workspacePath)," in inspect


def test_unsaved_operator_workspace_is_refused_before_any_change():
    """Ruling P10-FIX1: an operator workspace with no file on disk has no original to reopen; apply refuses at start
    (OPERATOR_WORKSPACE_UNSAVED) instead of leaving the journal backup copy as Altium's current workspace."""
    source = _state()
    apply = source[source.index("var activePathBefore = active.DM_WorkspaceFullPath();"):]
    refusal = apply.index('"OPERATOR_WORKSPACE_UNSAVED"')
    # Refused before the first write of the job: journal directory, native backup, staged input, operator export.
    for first_change in ("Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);", "File.Copy(input.Path, backup, true);",
                         "File.WriteAllText(staged,", "active.Export_ToFile(operatorBackup);"):
        assert refusal < apply.index(first_change), first_change
    assert "if (OperatorWorkspaceUnsaved(activePathBefore))" in apply[:refusal]
    helper = source[source.index("internal static bool OperatorWorkspaceUnsaved("):]
    helper = helper[:helper.index("\n    }") + 6]
    assert "string.IsNullOrWhiteSpace(activePath) || !Path.IsPathRooted(activePath) || !File.Exists(activePath)" in helper
    params = (ROOT / "generated/action-params.json").read_text(encoding="utf-8")
    apply_params = next(line for line in params.splitlines() if line.lstrip().startswith('"design.workspace.apply"'))
    assert '"OPERATOR_WORKSPACE_UNSAVED":409' in apply_params
