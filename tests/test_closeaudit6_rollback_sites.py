"""CLOSEAUDIT6: the remaining rollback sites without rollback_verified/reloaded report them the CLOSEAUDIT5 way
(keep the ReloadRestored result, Settle, RollbackVerified; SCH sheets reload from disk through ReloadRestored),
library.apply on a .SchLib gets a test-only fault_after="save" hook (CLOSEAUDIT4C shape) and pcb.impedance.apply
never runs PostProcess twice (CLOSEAUDIT5 Flag 1). Source level; the live proof is a VM unit."""
from __future__ import annotations

import re
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"

SINGLE = [
    # (file, rolled-back code): one-line catch with one PriorDocumentState
    ("PcbConstructionActions.cs", "PCB_CONSTRUCTION_ROLLED_BACK"),
    ("PcbAdvancedActions.cs", "PCB_MAINTENANCE_ROLLED_BACK"),
    ("PcbRuleActions.cs", "PCB_RULES_APPLY_ROLLED_BACK"),
    ("PcbExchangeActions.cs", "PCB_IMPORT_ROLLED_BACK"),
]
MULTI = [
    # (file, rolled-back code, per-document map)
    ("BomActions.cs", "BOM_APPLY_ROLLED_BACK", "documents_verified"),
    ("SchematicDocumentActions.cs", "PORT_CROSS_REF_ROLLED_BACK", "sheets_verified"),
]


def _src(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def _catch_before(text: str, code: str) -> str:
    at = text.index(f'"{code}"')
    start = max(text.rfind("catch (Exception error)", 0, at), text.rfind("catch (Exception applyError)", 0, at))  # outer catch
    return text[start:text.index("});", at) + 3]


@pytest.mark.parametrize(("name", "code"), SINGLE, ids=[row[1] for row in SINGLE])
def test_single_document_rollback_reports_verdict(name: str, code: str) -> None:
    body = _catch_before(_src(name), code)
    reload_at = body.index("reloaded &= priorDoc.ReloadRestored(client);")
    settle_at = body.index("priorDoc.Settle(client);", reload_at)
    verify_at = body.index("rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);", settle_at)
    reply = body[body.index(f'"{code}"'):]
    assert reload_at < settle_at < verify_at < body.index(f'"{code}"')
    assert "rollback_verified = rollbackVerified" in reply and re.search(r"\breloaded\b", reply)
    assert "_ = priorDoc.ReloadRestored(client)" not in body


@pytest.mark.parametrize(("name", "code", "field"), MULTI, ids=[row[1] for row in MULTI])
def test_multi_document_rollback_reports_verdict_per_document(name: str, code: str, field: str) -> None:
    body = _catch_before(_src(name), code)
    loop = body.index("foreach (var priorDoc in priorDocs)")
    reload_at = body.index("var reloaded = priorDoc.ReloadRestored(client);", loop)
    settle_at = body.index("priorDoc.Settle(client);", reload_at)
    verify_at = body.index("verified[priorDoc.Path] = priorDoc.RollbackVerified(client, reloaded);", settle_at)
    assert verify_at < body.index("verified[priorDoc.Path] = false;", verify_at)  # a failed settle is not verified
    reply = body[body.index(f'"{code}"'):]
    assert "rollback_verified = verified.Values.All(value => value)" in reply and f"{field} = verified" in reply
    assert "_ = priorDoc.ReloadRestored(client)" not in body


def test_pvlib_export_rollback_reports_verdict_and_keeps_code() -> None:
    text = _src("PadViaLibraryActions.cs")
    at = text.index("priorTarget.ReloadRestored(client)")
    body = text[text.rfind("catch", 0, at):text.index("\n            }\n", at)]
    assert "var reloaded = priorTarget.ReloadRestored(client);" in body
    assert body.index("priorTarget.Settle(client)") < body.index("File.Delete(target)") < body.index("priorTarget.RollbackVerified(client, reloaded)")
    assert "rollback_verified = rollbackVerified, reloaded" in body and "api?.Code" in body
    assert "throw;" not in body


def test_constraint_migration_restore_returns_verdict() -> None:
    text = _src("PcbBoardConstraintMigration.cs")
    assert "internal static (bool Reloaded, bool Verified) Restore(" in text
    start = text.index("internal static (bool Reloaded, bool Verified) Restore(")
    restore = text[start:text.index("\n    }\n", start)]
    assert "return (reloaded, prior.RollbackVerified(client, reloaded));" in restore
    body = _catch_before(text, "CONSTRAINT_BOARD_MIGRATION_ROLLED_BACK")
    assert "restored = Restore(client, folder, backup, filesBefore, path, project, priorBoard);" in body
    assert "rollback_verified = restored.Verified, reloaded = restored.Reloaded" in body


def test_constraint_rule_write_uses_restore_verdict() -> None:
    # CLOSEAUDIT6B (CLOSEAUDIT6 item 4): the CM rule write no longer drops the Restore result.
    body = _catch_before(_src("PcbConstraintRuleWrite.cs"), "CONSTRAINT_WRITE_ROLLED_BACK")
    assert "var restored = PcbBoardConstraintMigration.Restore(" in body
    assert "rollback_verified = restored.Verified, reloaded = restored.Reloaded" in body


def test_schlib_apply_fault_after_save_inside_rolled_back_try() -> None:
    text = _src("SchLibMutationActions.cs")
    start = text.index("internal static object Apply(IClient client, JsonElement parameters)")
    body = text[start:text.index("\n    }\n", start)]
    check = body.index('faultAfter is not (null or "save")')
    assert '"INVALID_FIELD_VALUE"' in body[check:check + 300]
    try_at = body.index("\n        try\n")
    assert check < try_at
    saved = body.index('{ document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }', try_at)
    fault = body.index('if (faultAfter == "save")', saved)
    assert '"SCHLIB_FORCED_FAULT"' in body[fault:fault + 250]
    assert fault < body.index("\n        catch (Exception applyError)", saved)
    assert "Parse(parameters, apply: true)" in body
    plan = text[text.index("internal static object Plan(JsonElement parameters)"):start]
    assert "Parse(parameters)" in plan  # plan never takes the hook
    parse = text[text.index("private static Request Parse(JsonElement parameters, bool apply = false)"):]
    assert '"SchLib apply params", "path", "expected_sha256", "operations", "allow_delete", "fault_after"' in parse


def test_impedance_postprocess_never_runs_twice() -> None:
    text = _src("PcbActions.cs")
    at = text.index('"pcb.impedance.apply params"')
    body = text[at:text.index("\n    }\n", at)]
    loop = body.index("applied.Add(ApplyStackProfile(board, profile)!);")
    cleared = body.index("preprocessed = false;", loop)
    call = body.index("try { server.PostProcess(); }", loop)
    assert loop < cleared < call
