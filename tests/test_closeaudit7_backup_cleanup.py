"""CLOSEAUDIT7: the CLOSEAUDIT6D backup cleanup (Etch.ProviderData.RollbackBackupCleanup) at the five remaining
*_ROLLED_BACK replies (TITLE_BLOCK, SHEETS, PCB_INITIALIZE, BOARD_SHAPE, ACTIVEBOM apply + create), same reply fields as
the 14 CLOSEAUDIT6D sites, cleanup only after a verified rollback; and a verified cleanup that leaves `.etch-backups`
empty removes the folder (a non-empty folder stays). Source pins per site + the helper through ProviderDataCli."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
HELPER = ROOT / "native/managed-plugin/src/Etch.ProviderData/RollbackBackupCleanup.cs"
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"

SITES = [
    # (file, rolled-back code, verdict expression, backups expression, verdict source)
    ("SchematicDocumentActions.cs", "TITLE_BLOCK_ROLLED_BACK", "rollbackVerified", "backup", "rollbackVerified = priorDoc.RollbackVerified(client, reloaded);"),
    ("SchematicDocumentActions.cs", "SHEETS_ROLLED_BACK", "verified.Values.All(value => value)", "backups.Values", "verified[priorDoc.Path] = priorDoc.RollbackVerified(client, reloaded);"),
    ("PcbActions.cs", "PCB_INITIALIZE_ROLLED_BACK", "rollbackVerified", "backup", "rollbackVerified = priorDoc.RollbackVerified(client, reloaded);"),
    ("PcbActions.cs", "BOARD_SHAPE_APPLY_ROLLED_BACK", "rollbackVerified", "backup", "rollbackVerified = priorDoc.RollbackVerified(client, reloaded);"),
    ("ActiveBomActions.cs", "ACTIVEBOM_APPLY_ROLLED_BACK", "rollbackVerified", "backup", "rollbackVerified = Etch.ProviderData.FileSha256.Matches(planned.BomSha256, FileSha256(bomPath));"),
    ("OutJobActions.cs", "ACTIVEBOM_CREATE_ROLLED_BACK", "rollbackVerified", "backup", "rollbackVerified = Etch.ProviderData.FileSha256.Matches(before, FileSha256(projectPath)) && !File.Exists(target);"),
]


@pytest.mark.parametrize(("name", "code", "verdict", "backups", "source"), SITES, ids=[row[1] for row in SITES])
def test_rolled_back_reply_cleans_up_or_names_backup(name: str, code: str, verdict: str, backups: str, source: str) -> None:
    text = (PLUGIN / name).read_text(encoding="utf-8")
    at = text.index(f'throw new ApiException(422, "{code}"')
    call = f"var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback({verdict}, {backups});"
    before = text.rfind(call, 0, at)
    assert before >= 0 and at - before < 400, "cleanup must run right before the rolled-back reply"
    rollback_failed = text.rfind('"ROLLBACK_FAILED"', 0, before)
    verdict_at = text.rfind(source, 0, before)
    assert 0 <= verdict_at < rollback_failed < before and before - verdict_at < 2500, "verdict is read inside the rollback, before the 500 path"
    reply = text[at:text.index("});", at)]
    assert "backup_cleanup = backupCleanup" in reply
    assert "backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup)" in reply
    assert "rollback_verified = " in reply


def test_helper_removes_only_empty_backup_folders() -> None:
    text = HELPER.read_text(encoding="utf-8")
    keep = text.index("if (!verified)")
    sweep = text.index("RemoveEmptyBackupFolders(paths);")
    assert keep < sweep, "unverified rollbacks never touch the folder"
    assert "EtchSidecars.Backups" in text and "Directory.Delete(folder!, recursive: false)" in text


def _cli(*args: str) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), "rollback-backup-cleanup", *args], text=True))


def test_verified_cleanup_removes_emptied_backup_folder(tmp_path: Path) -> None:
    folder = tmp_path / ".etch-backups"
    folder.mkdir()
    backup = folder / "a.SchDoc.1.bak"
    backup.write_bytes(b"x")
    reply = _cli("--verified", "true", "--backup", str(backup))
    assert reply == {"verified": True, "removed": [str(backup)], "cleanup_errors": [], "backup_path": None}
    assert not folder.exists() and tmp_path.exists()


def test_verified_cleanup_keeps_non_empty_backup_folder(tmp_path: Path) -> None:
    folder = tmp_path / ".etch-backups"
    folder.mkdir()
    backup = folder / "a.SchDoc.1.bak"
    other = folder / "b.PcbDoc.2.bak"
    backup.write_bytes(b"x")
    other.write_bytes(b"y")
    reply = _cli("--verified", "true", "--backup", str(backup))
    assert reply["removed"] == [str(backup)] and not backup.exists()
    assert folder.is_dir() and other.read_bytes() == b"y"


def test_unverified_rollback_keeps_backup_folder(tmp_path: Path) -> None:
    folder = tmp_path / ".etch-backups"
    folder.mkdir()
    backup = folder / "a.SchDoc.1.bak"
    backup.write_bytes(b"x")
    reply = _cli("--verified", "false", "--backup", str(backup))
    assert reply["backup_path"] == str(backup) and backup.exists() and folder.is_dir()


def test_verified_cleanup_leaves_other_folders(tmp_path: Path) -> None:
    folder = tmp_path / "plain"
    folder.mkdir()
    backup = folder / "a.SchDoc.1.bak"
    backup.write_bytes(b"x")
    _cli("--verified", "true", "--backup", str(backup))
    assert folder.is_dir(), "only an .etch-backups folder is removed"
