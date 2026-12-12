"""ROLLBACKSITES2: the ROLLBACKSITES1 census gaps. library.make_from_board answers a named *_ROLLED_BACK reply with a
verdict instead of rethrowing the raw error; every census rolled-back reply carries rollback_verified and reloaded
(reloaded=false + reload_reason where nothing is reopened); every site that leaves a .bak runs
RollbackBackupCleanup.AfterRollback in its catch only (success keeps the backup, LINKSBAK retention; the per-site
cleanup pins live in test_closeaudit6d SITES). Source level; the live proof is a VM unit."""
from __future__ import annotations

import re
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"

VERDICT = [
    # (file, rolled-back code, reply never reloads -> reloaded=false + reload_reason)
    ("LibraryProcessActions.cs", "LIBRARY_MAKE_FROM_BOARD_ROLLED_BACK", True),
    ("LibraryModelActions.cs", "MA1_BOARD_EXPORT_PROBE_ROLLED_BACK", False),
    ("LibraryTransferActions.cs", "LIBRARY_TRANSFER_ROLLED_BACK", False),
    ("LibrarySchemaActions.cs", "LIBRARY_MIGRATION_APPLY_ROLLED_BACK", True),
    ("LibrarySchemaActions.cs", "LIBRARY_JSON_APPLY_ROLLED_BACK", True),
    ("LibraryMutationActions.cs", "LIBRARY_APPLY_ROLLED_BACK", False),
    ("LibraryReleaseActions.cs", "LIBRARY_RELEASE_ROLLED_BACK", True),
    ("ProjectScaffoldActions.cs", "SCAFFOLD_APPLY_ROLLED_BACK", False),
]

# Sites that clean up a .bak, per file (catch only; any further AfterRollback call would also hit a success path).
CLEANUP_COUNT = {
    "ReusableBlockHierarchy.cs": 2, "LibraryMutationActions.cs": 2, "LibraryModelActions.cs": 2,
    "LibraryUpdateActions.cs": 2, "ChannelActions.cs": 1, "EnclosureActions.cs": 1, "McadActions.cs": 1,
    "LibraryProcessActions.cs": 1, "LibraryTransferActions.cs": 1, "LibrarySchemaActions.cs": 1,
    "LibraryReleaseActions.cs": 1, "ProjectScaffoldActions.cs": 0,
}


def _src(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def _reply(text: str, code: str) -> str:
    at = text.index(f'throw new ApiException(422, "{code}"')
    return text[at:re.compile(r"\}\);(?=[ \t]*(\n|\}))").search(text, at).start()]


@pytest.mark.parametrize(("name", "code", "no_reload"), VERDICT, ids=[row[1] for row in VERDICT])
def test_rolled_back_reply_carries_verdict(name: str, code: str, no_reload: bool) -> None:
    reply = _reply(_src(name), code)
    assert "rollback_verified = " in reply, code
    assert "reloaded" in reply, code
    if no_reload:
        assert "reloaded = false" in reply and "reload_reason = " in reply, code


def test_make_from_board_replies_rolled_back_instead_of_rethrowing() -> None:
    text = _src("LibraryProcessActions.cs")
    start = text.index("internal static object MakeFromBoard(")
    body = text[start:text.index("private static object MakeFromBoardCore(", start)]
    catch = body[body.index("catch (Exception error) when (displaced is not null)"):]
    assert "throw;" not in catch
    restore = catch.index("RestoreDisplaced();")
    verify = catch.index("rollbackVerified &= Etch.ProviderData.FileSha256.Hex(output)", restore)
    cleanup = catch.index("RollbackBackupCleanup.AfterRollback(rollbackVerified, displaced)", verify)
    assert cleanup < catch.index('"LIBRARY_MAKE_FROM_BOARD_ROLLED_BACK"')
    assert '"ROLLBACK_FAILED"' in catch[verify:cleanup]


def test_board_export_probe_verifies_board_and_outjob_hashes() -> None:
    text = _src("LibraryModelActions.cs")
    at = text.index('"MA1_BOARD_EXPORT_PROBE_ROLLED_BACK"')
    catch = text[text.rfind("catch (Exception error)", 0, at):at]
    assert "rollbackVerified &= Hash(boardPath) == boardBefore && Hash(outjobPath) == outjobBefore;" in catch
    assert "reloaded = true;" in catch


def test_transfer_verdict_follows_the_hash_checked_restore() -> None:
    text = _src("LibraryTransferActions.cs")
    at = text.index('"LIBRARY_TRANSFER_ROLLED_BACK"')
    catch = text[text.rfind("catch (Exception applyError)", 0, at):at]
    assert catch.index('throw new IOException("restored hash mismatch")') < catch.index("rollbackVerified = true;")
    assert "reloaded = IClientHelper.OpenDocument(" in catch


def test_scaffold_reloaded_is_true_only_after_a_real_reload() -> None:
    reply = _reply(_src("ProjectScaffoldActions.cs"), "SCAFFOLD_APPLY_ROLLED_BACK")
    assert "reloaded = loaded > 0 && reloadedAll" in reply


@pytest.mark.parametrize(("name", "count"), sorted(CLEANUP_COUNT.items()))
def test_cleanup_runs_only_at_rolled_back_replies(name: str, count: int) -> None:
    assert _src(name).count("RollbackBackupCleanup.AfterRollback(") == count, name


def test_sheet_book_keeps_its_own_cleanup() -> None:
    text = _src("SheetDrawingBookActions.cs")
    assert "RollbackBackupCleanup.AfterRollback(" not in text
    assert "CleanupAfterVerifiedRollback" in text
