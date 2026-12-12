"""DIRTYFIX1: a rolled-back SCH job leaves the document clean in memory, not only on disk.

CLOSELIVE5 (par8 gen 5): SchematicUnion.Apply (closed d3cd0512, open d5105089) and SnippetPlace (open 0157059e) restored
the file bytes (95c23d3f) but left MCU.SchDoc modified in memory: the server keeps a project document loaded after its
client close. close_documents force_modified (ebc2e9b6) did not clear it; the snippet closed path (132e1709) refused
UNSAVED_DOCUMENT_CHANGES on a clean document because its check ran after its own open (load-time flag).
Source-level pins; the in-memory effect is live-only (CLOSELIVE5 drivers run5a/run5c/run5e)."""
from pathlib import Path

from test_prior_document_focus import FIXED2, PLUGIN, RULES, STATE, WORKSPACE, _body

RELOAD = _body(WORKSPACE, "internal static bool ReloadFromDisk(")
UNION = _body((PLUGIN / "SchematicUnionActions.cs").read_text(encoding="utf-8"), "internal static object Apply(")
SNIPPET = _body((PLUGIN / "SnippetActions.cs").read_text(encoding="utf-8"), "internal static object PlaceApply(")
CLOSE_DOCUMENTS = WORKSPACE[WORKSPACE.index("\"workspace.close_documents params\""):]


def test_reload_clears_the_flag_reloads_from_the_file_and_never_saves():
    assert RELOAD.index("File.Exists(path)") < RELOAD.index("GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, kind, path)")
    first_clear = RELOAD.index("document.SetModified(false)")
    load = RELOAD.index("document.DoFileLoad()")
    assert first_clear < load < RELOAD.index("document.SetModified(false)", load) < RELOAD.index("return !document.GetModified()")
    assert "DoSafeFileSave" not in RELOAD and "DoFileSave" not in RELOAD


def test_prior_document_state_reloads_only_sch_and_verifies_after_settle():
    reload = STATE[STATE.index("internal bool ReloadRestored("):]
    reload = reload[:reload.index("\n        }\n")]
    # DIRTYFIX2: non-SCH kinds unchanged; SCH reloads first (closed case continues in test_rollback_closed_dirty.py).
    assert reload.index("if (!Kind.Equals(\"SCH\", StringComparison.OrdinalIgnoreCase))") < reload.index("return true;")
    assert reload.index("return true;") < reload.index("WorkspaceActions.ReloadFromDisk(client, Kind, Path)")
    verified = STATE[STATE.index("internal bool RollbackVerified("):]
    assert "LifecycleRecovery.RollbackVerified(reloaded," in verified[:verified.index("\n        }\n")]


def test_every_closeaudit2_rollback_reloads_between_restore_and_settle():
    for name, signature, path, error_catch, rollback_catch in FIXED2:
        body = _body((PLUGIN / name).read_text(encoding="utf-8"), signature)
        rollback = body[body.rindex(error_catch):]
        copy = rollback.index(f"File.Copy(backup, {path}, true)")
        reload = rollback.index("priorDoc.ReloadRestored(client)")
        assert copy < reload < rollback.index("priorDoc.Settle(client)") < rollback.index(rollback_catch), (name, signature)


def test_union_and_snippet_rollback_replies_carry_rollback_verified():
    for name, body, code in (("union", UNION, "SCH_UNION_APPLY_ROLLED_BACK"), ("snippet", SNIPPET, "SNIPPET_PLACE_ROLLED_BACK")):
        rollback = body[body.rindex("catch (Exception error)"):]
        settle = rollback.index("priorDoc.Settle(client)")
        assert settle < rollback.index("priorDoc.RollbackVerified(client, reloaded)"), name
        reply = rollback[rollback.index(code):].split("\n")[0]
        assert "rollback_verified" in reply, name


def test_reusable_block_rollback_reply_carries_rollback_verified():
    # CLOSELIVE6 (ops 2da4406b4): ReusableBlock.Apply fault_after=save left MCU dirty, open and closed.
    body = _body((PLUGIN / "ReusableBlockActions.cs").read_text(encoding="utf-8"), "internal static object Apply(")
    rollback = body[body.rindex("catch (Exception applyError)"):]
    copy = rollback.index("File.Copy(backup, path, true)")
    reload = rollback.index("reloaded = priorDoc.ReloadRestored(client)")
    settle = rollback.index("priorDoc.Settle(client)")
    assert copy < reload < settle < rollback.index("verified = priorDoc.RollbackVerified(client, reloaded)")
    reply = rollback[rollback.index("SCHEMATIC_BLOCK_APPLY_ROLLED_BACK"):]
    assert "rollback_verified = verified" in reply[:reply.index("});")]


def test_snippet_checks_unsaved_changes_before_its_own_open():
    unsaved = SNIPPET.index("\"UNSAVED_DOCUMENT_CHANGES\"")
    assert SNIPPET.index("GetDocumentByPath(client, request.Path)") < unsaved
    assert unsaved < SNIPPET.index("Open(client, request.Kind, request.Path)")
    assert "target.GetModified()" not in SNIPPET[:SNIPPET.index("var backup = Backup(")]


def test_snippet_early_returns_close_a_document_the_job_opened():
    for marker in ("\"SNIPPET_PLACE_PLAN_BLOCKED\"", "status = \"noop\""):
        before = SNIPPET[:SNIPPET.index(marker)]
        assert "ReleaseJobOpened();" in before[-160:], marker
    assert "if (!priorDoc.WasOpen)" in SNIPPET[SNIPPET.index("void ReleaseJobOpened()"):][:200]


def test_force_modified_reloads_a_schdoc_before_the_discarding_close_and_warns_when_it_stays_dirty():
    discard = CLOSE_DOCUMENTS[CLOSE_DOCUMENTS.index("if (decision == \"discard\")"):]
    # DIRTYFIX4: the steps live in WorkspaceActions.ForceModifiedClose (shared with the rollback reopen probe).
    assert "switch (ForceModifiedClose(client, document, path))" in discard
    routine = WORKSPACE[WORKSPACE.index("internal static ForceCloseFailure? ForceModifiedClose("):]
    assert routine.index("ReloadFromDisk(client, \"SCH\", path)") < routine.index("ProjectScaffoldActions.CloseDiscarding(client, document)")
    assert "discardWarnings.Add(" in discard[:discard.index("closed.Add(path)")]
    assert discard.index("case { Code: \"SCHDOC_RELOAD_FAILED\" }") < discard.index("discardWarnings.Add(")
    assert "discard_warnings = discardWarnings" in CLOSE_DOCUMENTS


# CLOSEAUDIT4 (ROLLBACKVERIFY): every rollback (catch block) that gives a document back through Settle reloads the
# restored file first; ReloadRestored is a no-op for non-SCH kinds, so the rule holds for every site, not a kind list.
import re as _re

from test_prior_document_focus import _MEMBER, _block_end

_SETTLE = _re.compile(r"\b(\w+)(\??)\.Settle\s*\(\s*client\s*\)")


def rollback_settles_without_reload() -> list[str]:
    missing = []
    for source in sorted(PLUGIN.glob("*.cs")):
        text = _re.sub(r"//[^\n]*", "", source.read_text(encoding="utf-8"))
        members = [(m.start(), m.group(1)) for m in _MEMBER.finditer(text)]
        for catch in _re.finditer(r"\bcatch\b\s*(?:\([^)]*\))?\s*(?:when\s*\([^)]*\)\s*)?\{", text):
            block = text[catch.end():_block_end(text, catch.end() - 1)]
            for settle in _SETTLE.finditer(block):
                if f"{settle.group(1)}{settle.group(2)}.ReloadRestored(client)" not in block[:settle.start()]:
                    member = next((name for start, name in reversed(members) if start < catch.start()), "?")
                    missing.append(f"{source.stem}.{member}")
    return missing


def test_every_rollback_settle_reloads_the_restored_document_first():
    assert rollback_settles_without_reload() == []


def test_closeaudit4_rows_give_the_document_back_after_the_restore():
    state = _body((PLUGIN / "LibraryStateActions.cs").read_text(encoding="utf-8"), "private static object ConvergeCoreFrozen(")
    assert state.index("PriorDocumentState.Capture(client, path)") < state.index("catch (Exception error)")
    rollback = state[state.index("catch (Exception error)"):]
    assert rollback.index("File.Copy(backup, path, true)") < rollback.index("priorDoc.ReloadRestored(client)") < rollback.index("priorDoc.Settle(client)")
    pvlib = _body((PLUGIN / "PadViaLibraryActions.cs").read_text(encoding="utf-8"), "internal static object PvLibExport(")
    assert pvlib.index("PriorDocumentState.Capture(client, target, \"PVLIB\")") < pvlib.index("CreateNativeDocument(client, \"PVLIB\"")
    migration = (PLUGIN / "PcbBoardConstraintMigration.cs").read_text(encoding="utf-8")
    restore = _body(migration, "internal static (bool Reloaded, bool Verified) Restore(")
    assert restore.index("File.Copy(Path.Combine(backup, file)") < restore.index("prior.ReloadRestored(client)") < restore.index("prior.Settle(client)")
    assert "Restore(client, folder, backup, filesBefore, path, project, priorBoard)" in migration
    write = (PLUGIN / "PcbConstraintRuleWrite.cs").read_text(encoding="utf-8")
    assert "Restore(client, folder, backup, filesBefore, request.Path, project, priorBoard)" in write


def test_sheets_apply_reloads_and_verifies_every_restored_sheet():
    # CLOSELIVE8 (ops 34967fb12): MCU/TOP/POWER all dirty after the rollback, pre- and post-save, open and closed.
    body = _body((PLUGIN / "SchematicDocumentActions.cs").read_text(encoding="utf-8"), "internal static object SheetsApply(")
    assert "sheets.Select(sheet => PcbRuleActions.PriorDocumentState.Capture(client, sheet, \"SCH\"))" in body
    rollback = body[body.index("catch (Exception applyError)"):]
    loop = rollback.index("foreach (var priorDoc in priorDocs)")
    assert rollback.index("File.Copy(backup, sheet, true)") < loop
    reload = rollback.index("var reloaded = priorDoc.ReloadRestored(client);", loop)
    assert reload < rollback.index("priorDoc.Settle(client);", reload) < rollback.index("priorDoc.RollbackVerified(client, reloaded)", reload)
    ok = rollback[rollback.index("\"SHEETS_ROLLED_BACK\""):]
    assert "rollback_verified = verified.Values.All(value => value)" in ok and "sheets_verified = verified" in ok


def test_closeaudit4b_scaffold_and_book_rollbacks_settle_every_page_and_report_rollback_verified():
    # CLOSEAUDIT4B: the last two B rows. Each page is captured before the try; the rollback reloads a still-loaded page,
    # gives it back (Settle closes a job-opened page, reopens an operator page, restores focus) and reports verified.
    for name, signature, catch, last_step, code in (
        ("ProjectScaffoldActions.cs", "internal static object Apply(", "catch (Exception applyError)", "Directory.Delete(destination, true)", "\"SCAFFOLD_APPLY_ROLLED_BACK\""),
        ("SheetDrawingBookActions.cs", "internal static object Apply(", "catch (Exception error)", "RestoreCandidateDirectory(destination, snapshot)", "\"BOOK_APPLY_ROLLED_BACK\""),
    ):
        body = _body((PLUGIN / name).read_text(encoding="utf-8"), signature)
        assert body.index("PcbRuleActions.PriorDocumentState.Capture(client,") < body.index("\n        try\n"), name
        rollback = body[body.rindex(catch):]
        loop = rollback.index("foreach (var priorDoc in priorDocs)")
        reload = rollback.index("priorDoc.ReloadRestored(client)", loop)
        settle = rollback.index("priorDoc.Settle(client);", reload)
        assert settle < rollback.index("priorDoc.RollbackVerified(client, reloaded)", settle), name
        if "Book" in name:
            assert rollback.index(last_step) < loop, name  # pages come back after the snapshot restore
        else:
            assert settle < rollback.index(last_step), name  # job-created pages close before their folder goes
        assert "rollback_verified" in rollback[settle:rollback.index(code) + 400], name


def test_closeaudit4c_rollbackverify_sites_report_rollback_verified():
    # CLOSEAUDIT4C: every `// CLOSEAUDIT4 (ROLLBACKVERIFY)` reload keeps its result, verifies after Settle and the
    # *_ROLLED_BACK reply carries rollback_verified + reloaded (pattern = ReusableBlockActions / SheetDrawingBook).
    sites = 0
    for source in sorted(PLUGIN.glob("*.cs")):
        text = source.read_text(encoding="utf-8")
        for marker in _re.finditer(r"[^\n]*// CLOSEAUDIT4 \(ROLLBACKVERIFY\)", text):
            sites += 1
            line = marker.group(0)
            assert "_ = " not in line and "reloaded &= " in line, (source.stem, line)
            doc = _re.search(r"reloaded &= (\w+\??)\.ReloadRestored", line).group(1)
            after = text[marker.end():]
            settle = after.index(f"{doc}.Settle(client);")
            assert after.index(f"rollbackVerified &= {doc}.RollbackVerified(client, reloaded)") > settle, (source.stem, doc)
            reply = after[after.index("_ROLLED_BACK\""):]
            reply = reply[:reply.index(";\n")]
            assert "rollback_verified = rollbackVerified" in reply and "reloaded" in reply, (source.stem, doc)
            head = text[:marker.start()]
            outer = head[[m.end() for m in _re.finditer(r"\n\s*catch \(Exception \w+\)\s*\n", head)][-1]:]
            assert "var reloaded = true;" in outer and "var rollbackVerified = true;" in outer, source.stem
    assert sites >= 16
    imports = _body((PLUGIN / "PcbRuleImportActions.cs").read_text(encoding="utf-8"), "internal static object Import(")
    assert "_ = prior.ReloadRestored(client)" not in imports
