"""CLOSEAUDIT6D: after a VERIFIED rollback the action deletes the backup it made; an UNVERIFIED rollback keeps it and
names it in the reply (backup_path). One shared helper (Etch.ProviderData.RollbackBackupCleanup), used at every
*_ROLLED_BACK reply of the CLOSEAUDIT5/CLOSEAUDIT6 site list. Source pins per site + the helper through ProviderDataCli
`rollback-backup-cleanup`; the live proof is a VM unit."""
from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
HELPER = ROOT / "native/managed-plugin/src/Etch.ProviderData/RollbackBackupCleanup.cs"
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"

SITES = [
    # (file, rolled-back code, verdict expression, backups expression)
    ("SchematicDocumentActions.cs", "SHEET_FORMAT_ROLLED_BACK", "rollbackVerified", "backup"),
    ("SchematicDocumentActions.cs", "PORT_CROSS_REF_ROLLED_BACK", "verified.Values.All(value => value)", "backups.Values.Append(projectBackup)"),
    ("SchematicPinSwapGroupActions.cs", "PIN_SWAP_GROUP_APPLY_ROLLED_BACK", "rollbackVerified", "backup"),
    ("PcbActions.cs", "IMPEDANCE_APPLY_ROLLED_BACK", "rollbackVerified", "backup"),
    ("ConnectivityActions.cs", "CONNECTIVITY_APPLY_ROLLED_BACK", "rollbackVerified", "backup"),
    ("OutJobActions.cs", "OUTJOB_APPLY_ROLLED_BACK", "rollbackVerified", "backup"),
    ("PcbConstructionActions.cs", "PCB_CONSTRUCTION_ROLLED_BACK", "rollbackVerified", "backup"),
    ("PcbAdvancedActions.cs", "PCB_MAINTENANCE_ROLLED_BACK", "rollbackVerified", "backup"),
    ("PcbRuleActions.cs", "PCB_RULES_APPLY_ROLLED_BACK", "rollbackVerified", "backup"),
    ("PcbExchangeActions.cs", "PCB_IMPORT_ROLLED_BACK", "rollbackVerified", "backup"),
    ("BomActions.cs", "BOM_APPLY_ROLLED_BACK", "verified.Values.All(value => value)", "backups.Values"),
    ("PcbBoardConstraintMigration.cs", "CONSTRAINT_BOARD_MIGRATION_ROLLED_BACK", "restored.Verified", "backup"),
    ("PcbConstraintRuleWrite.cs", "CONSTRAINT_WRITE_ROLLED_BACK", "restored.Verified", "backup"),
    ("SchLibMutationActions.cs", "SCHLIB_APPLY_ROLLED_BACK", "rollbackVerified", "backup"),
    # LINKSBAK2: schematic component links + the SCH single-backup sites with the same omission
    ("SchematicComponentLinkActions.cs", "SCHEMATIC_COMPONENT_LINK_APPLY_ROLLED_BACK", "rollbackVerified", "backup"),
    ("SchematicActions.cs", "SCHEMATIC_APPLY_ROLLED_BACK", "verified", "backup"),
    ("SchematicUnionActions.cs", "SCH_UNION_APPLY_ROLLED_BACK", "verified", "backup"),
    ("SnippetActions.cs", "SNIPPET_PLACE_ROLLED_BACK", "verified", "backup"),
    ("ReusableBlockActions.cs", "SCHEMATIC_BLOCK_APPLY_ROLLED_BACK", "verified", "backup"),
    # ROLLBACKSITES1: harness wiring now rolls back like the links model
    ("HarnessWiringActions.cs", "HARNESS_WIRING_APPLY_ROLLED_BACK", "rollbackVerified", "backup"),
    # ROLLBACKSITES2: the census sites that roll back and leave a .bak (sheet_book.apply keeps its own BOOKFIX1 cleanup)
    ("ReusableBlockHierarchy.cs", "SHEET_FROM_SYMBOL_ROLLED_BACK", "rollbackVerified", "projectBackup"),
    ("ReusableBlockHierarchy.cs", "BLOCK_SYNC_ROLLED_BACK", "rollbackVerified", "new[] { parentBackup, childBackup }"),
    ("LibraryMutationActions.cs", "LIBRARY_INITIALIZE_ROLLED_BACK", "rollbackVerified", "backup"),
    ("LibraryMutationActions.cs", "LIBRARY_APPLY_ROLLED_BACK", "rollbackVerified", "backup"),
    ("LibraryModelActions.cs", "MODEL_ALIGNMENT_ROLLED_BACK", "rollbackVerified", "backup"),
    ("LibraryModelActions.cs", "MA1_BOARD_EXPORT_PROBE_ROLLED_BACK", "rollbackVerified", "backup"),
    ("LibraryUpdateActions.cs", "PARTS_UPDATE_ROLLED_BACK", "rollbackVerified", "backup"),
    ("LibraryUpdateActions.cs", "FOOTPRINTS_UPDATE_ROLLED_BACK", "rollbackVerified", "backup"),
    ("ChannelActions.cs", "CHANNELS_APPLY_ROLLED_BACK", "rollbackVerified", "backups.Values"),
    ("EnclosureActions.cs", "PCB_ENCLOSURE_APPLY_ROLLED_BACK", "rollbackVerified", "backup"),
    ("McadActions.cs", "PCB_MCAD_APPLY_ROLLED_BACK", "rollbackVerified", "backup"),
    ("LibraryProcessActions.cs", "LIBRARY_MAKE_FROM_BOARD_ROLLED_BACK", "rollbackVerified", "displaced"),
    ("LibraryTransferActions.cs", "LIBRARY_TRANSFER_ROLLED_BACK", "rollbackVerified", "backup"),
    ("LibrarySchemaActions.cs", "LIBRARY_JSON_APPLY_ROLLED_BACK", "rollbackVerified", "backup"),
    ("LibraryReleaseActions.cs", "LIBRARY_RELEASE_ROLLED_BACK", "failures.Count == 0", "backups.Values"),
]


@pytest.mark.parametrize(("name", "code", "verdict", "backups"), SITES, ids=[row[1] for row in SITES])
def test_rolled_back_reply_cleans_up_or_names_backup(name: str, code: str, verdict: str, backups: str) -> None:
    text = (PLUGIN / name).read_text(encoding="utf-8")
    at = text.index(f'throw new ApiException(422, "{code}"')
    call = f"var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback({verdict}, {backups});"
    before = text.rfind(call, 0, at)
    assert before >= 0 and at - before < 400, "cleanup must run right before the rolled-back reply"
    reply = text[at:re.compile(r"\}\);(?=[ \t]*(\n|\}))").search(text, at).start()]   # not "({x}); ..." inside a message
    assert "backup_cleanup = backupCleanup" in reply
    assert "backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup)" in reply


def test_helper_deletes_only_when_verified() -> None:
    text = HELPER.read_text(encoding="utf-8")
    keep = text.index("if (!verified)")
    delete = text.index("File.Delete(path)")
    assert keep < delete and "return new JsonObject" in text[keep:delete]
    assert "Directory.Delete(path, recursive: true)" in text


def _cli(*args: str) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), "rollback-backup-cleanup", *args], text=True))


def test_verified_rollback_removes_file_and_folder_backups(tmp_path: Path) -> None:
    file_backup = tmp_path / "a.SchDoc.1.bak"
    file_backup.write_bytes(b"x")
    folder_backup = tmp_path / "constraint-board-migration-1"
    (folder_backup / "sub").mkdir(parents=True)
    (folder_backup / "sub" / "b.PcbDoc").write_bytes(b"y")
    reply = _cli("--verified", "true", "--backup", str(file_backup), "--backup", str(folder_backup))
    assert reply["verified"] is True and reply["cleanup_errors"] == []
    assert reply["removed"] == [str(file_backup), str(folder_backup)]
    assert reply["backup_path"] is None
    assert not file_backup.exists() and not folder_backup.exists()


def test_unverified_rollback_keeps_backup_and_names_it(tmp_path: Path) -> None:
    backup = tmp_path / "a.PcbDoc.1.bak"
    backup.write_bytes(b"x")
    reply = _cli("--verified", "false", "--backup", str(backup))
    assert reply["verified"] is False and reply["kept"] == [str(backup)]
    assert reply["backup_path"] == str(backup) and backup.read_bytes() == b"x"


def test_unverified_rollback_with_several_backups_lists_them(tmp_path: Path) -> None:
    paths = [tmp_path / f"s{index}.SchDoc.1.bak" for index in range(2)]
    for path in paths:
        path.write_bytes(b"x")
    reply = _cli("--verified", "false", *[arg for path in paths for arg in ("--backup", str(path))])
    assert reply["backup_path"] == [str(path) for path in paths]
    assert all(path.exists() for path in paths)
