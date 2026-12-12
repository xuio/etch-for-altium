"""RULESFOCUS1: a job that closes and re-shows an operator document leaves the operator's focus as it found it.

RULESIMP2LIVE R5: the PcbDoc was open in the background and TOP.SchDoc focused; after pcb.rules.import the focused
document was None (PriorDocumentState.Settle restored only the board's own open/shown state). PriorDocumentState now
captures the focused document at job start and Settle focuses it again through ForegroundLease when the job changed it.
Shapes: R5 (background board, other document focused) -> refocus; R4 (board focused, shown again) -> no extra call;
cold job (nothing focused) -> no focus call."""
import re as _re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
RULES = (PLUGIN / "PcbRuleActions.cs").read_text(encoding="utf-8")
WORKSPACE = (PLUGIN / "WorkspaceActions.cs").read_text(encoding="utf-8")


def _body(text: str, signature: str) -> str:
    start = text.index(signature)
    depth, index = 0, text.index("{", start)
    for position in range(index, len(text)):
        depth += {"{": 1, "}": -1}.get(text[position], 0)
        if depth == 0:
            return text[start:position + 1]
    raise AssertionError(signature)


STATE = _body(RULES, "internal sealed record PriorDocumentState(")


def test_capture_records_the_operators_focused_document():
    assert "internal sealed record PriorDocumentState(string Path, bool WasOpen, bool WasShown, string? FocusedPath, string Kind)" in RULES
    capture = _body(STATE, "internal static PriorDocumentState Capture(")
    assert "WorkspaceActions.FocusedDocumentPath()" in capture
    helper = WORKSPACE[WORKSPACE.index("internal static string? FocusedDocumentPath()"):]
    helper = helper[:helper.index(";") + 1]
    assert "IWorkspaceHelper.DM_FocusedDocument(" in helper and "DM_FullPath()" in helper  # same source as inspect


def test_settle_restores_focus_after_every_branch():
    settle = _body(STATE, "internal void Settle(")
    assert "return;" not in settle  # no branch skips the focus restore (before: each branch returned early)
    for branch in ("Close(client, Path);", "OpenShownDocument(client, Kind, Path, hideOthers: false);", "throw new IOException("):
        assert settle.index(branch) < settle.index("RestoreFocus(client);")


def test_restore_focus_cold_and_unchanged_make_no_call_and_r5_shows_through_the_lease():
    restore = _body(STATE, "private void RestoreFocus(")
    show = restore.index("ForegroundLease.ShowDocument(client, focused);")
    cold = restore.index("if (string.IsNullOrWhiteSpace(FocusedPath))")
    unchanged = restore.index("string.Equals(WorkspaceActions.FocusedDocumentPath(), FocusedPath, StringComparison.OrdinalIgnoreCase)")
    assert cold < unchanged < show
    assert restore[cold:unchanged].count("return;") == 1 and restore[unchanged:show].count("return;") == 1
    assert "IClientHelper.GetDocumentByPath(client, FocusedPath) is { } focused" in restore  # only a still-open document
    assert "IClientHelper.ShowDocument(" not in restore and "WorkspaceActions.ShowDocument(" not in restore
    assert restore.count("ShowDocument(") == 1


def test_every_settle_path_uses_the_shared_capture():
    for name in ("PcbRuleImportActions.cs", "McadActions.cs", "EnclosureActions.cs"):
        source = (PLUGIN / name).read_text(encoding="utf-8")
        assert "PcbRuleActions.PriorDocumentState.Capture(client, " in source and "prior.Settle(client);" in source, name


# CLOSEAUDIT1: a rollback (catch block) that closes a document must give the operator's document back
# (PriorDocumentState.Settle, or a reopen in the same block). The bare closes left today are pinned per method
# (CLOSEAUDIT1 audit, 2026-12-12); a new one, or one more in a pinned method, fails.

_CLOSE = _re.compile(r"(?<![\w.])(?:\w+\.)?(?:Close|CloseDocument|ClosePath|ClosePcbPath|CloseDiscarding|CloseSheet)\s*\(\s*\w*[cC]lient\b")
_GIVEN_BACK = _re.compile(r"\.Settle\s*\(|OpenDocument\s*\(|OpenShownDocument\s*\(|Reopen\w*\s*\(")
_JOB_OPENED_ONLY = _re.compile(r"\bwhen\s*\(\s*\w+\s+is\s+null\s*\)")
_MEMBER = _re.compile(r"^ {4,8}(?:(?:internal|private|public|protected|static|async)\s+)+[\w<>\[\],?. ]+\s+(\w+)\s*\(", _re.M)


def _block_end(text: str, open_brace: int) -> int:
    depth = 0
    for position in range(open_brace, len(text)):
        depth += {"{": 1, "}": -1}.get(text[position], 0)
        if depth == 0:
            return position
    return len(text)


def bare_rollback_closes() -> dict[str, int]:
    found: dict[str, int] = {}
    for source in sorted(PLUGIN.glob("*.cs")):
        text = _re.sub(r"//[^\n]*", "", source.read_text(encoding="utf-8"))
        members = [(m.start(), m.group(1)) for m in _MEMBER.finditer(text)]
        for catch in _re.finditer(r"\bcatch\b\s*(?:\([^)]*\))?\s*(?:when\s*\([^)]*\)\s*)?\{", text):
            if _JOB_OPENED_ONLY.search(catch.group(0)):
                continue  # CLOSEAUDIT2: `catch ... when (preexisting is null)` closes only a document the job opened
            end = _block_end(text, catch.end() - 1)
            block = text[catch.end():end]
            for call in _CLOSE.finditer(block):
                if _GIVEN_BACK.search(block[call.end():]):
                    continue
                member = next((name for start, name in reversed(members) if start < catch.start()), "?")
                key = f"{source.stem}.{member}"
                found[key] = found.get(key, 0) + 1
    return found


PINNED_BARE_ROLLBACK_CLOSES = {
    'ActiveBomActions.Apply': 1,
    'ChangeSetActions.Apply': 1,
    'DbLibCreateActions.Create': 1,
    'DraftsmanDrawingActions.Apply': 1,
    'ForegroundLease.CloseDocument': 1,
    'LibraryStateActions.ConvergeCoreFrozen': 2,
    'LibraryTransferActions.Apply': 1,
    'MultiBoardActions.Apply': 1,
    'MultiBoardAssemblyActions.Apply': 2,
    'MultiBoardAssemblyActions.InitializeCore': 1,
    'MultiBoardProjectActions.ImportChildren': 1,
    'MultiBoardSystemActions.SystemApply': 1,
    'OutJobActions.CreateActiveBom': 1,
    'PadViaLibraryActions.PvLibExport': 1,
    'PanelActions.Apply': 1,
    'PcbBoardConstraintMigration.Restore': 1,
    'PcbTopologyActions.PlanesApply': 1,
    'ProjectScaffoldActions.Apply': 1,
    'SheetDrawingBookActions.Apply': 1,
}


def test_no_new_bare_close_on_a_rollback_path():
    grown = {key: count for key, count in bare_rollback_closes().items() if count > PINNED_BARE_ROLLBACK_CLOSES.get(key, 0)}
    assert not grown, f"bare document close in a catch block (use PriorDocumentState.Capture/Settle): {grown}"


FIXED = {  # CLOSEAUDIT1: PCB rollbacks that now give an operator-open board back
    "PcbRuleActions.cs": ("internal static object Apply(", "path"),
    "PcbAdvancedActions.cs": ("internal static object Maintain(", "path"),
    "PcbConstructionActions.cs": ("internal static object Apply(", "path"),
    "PcbStackupActions.cs": ("internal static object Apply(", "path"),
    "PcbExchangeActions.cs": ("internal static object Import(", "boardPath"),
}


def test_fixed_pcb_rollbacks_capture_before_open_and_settle_after_restore():
    for name, (signature, path) in FIXED.items():
        body = _body((PLUGIN / name).read_text(encoding="utf-8"), signature)
        capture = body.index(f"PriorDocumentState.Capture(client, {path})")
        assert capture < body.index(f"OpenDocument(client, \"PCB\", {path})"), name
        rollback = body[body.rindex("catch (Exception error)"):]
        assert rollback.index(f"File.Copy(backup, {path}, true)") < rollback.index("priorDoc.Settle(client)") < rollback.index("catch (Exception rollback)"), name
        assert f"{name[:-3]}.{signature.split()[-1][:-1]}" not in bare_rollback_closes(), name


def test_prior_document_state_records_its_kind_and_settle_reopens_that_kind():
    """CLOSEAUDIT2: Settle reopened every document as "PCB"; a SchDoc/library/OutJob rollback needs its own kind."""
    assert "internal sealed record PriorDocumentState(string Path, bool WasOpen, bool WasShown, string? FocusedPath, string Kind)" in RULES
    capture = _body(STATE, "internal static PriorDocumentState Capture(")
    assert "string? kind = null" in capture and "WorkspaceActions.KnownDocumentKind(path)" in capture
    settle = _body(STATE, "internal void Settle(")
    assert '"PCB"' not in settle
    assert "OpenShownDocument(client, Kind, Path" in settle and "OpenDocument(client, Kind, Path)" in settle
    helper = WORKSPACE[WORKSPACE.index("internal static string? KnownDocumentKind(string path)"):]
    helper = helper[:helper.index("};") + 2]
    for extension, kind in {".schdoc": "SCH", ".schlib": "SCHLIB", ".pcbdoc": "PCB", ".pcblib": "PCBLIB", ".outjob": "OUTPUTJOB"}.items():
        assert f'"{extension}" => "{kind}"' in helper, extension
    assert "_ => null" in helper


def test_the_pin_is_exact_so_every_fix_lowers_it():
    found = bare_rollback_closes()
    stale = {key: (count, found.get(key, 0)) for key, count in PINNED_BARE_ROLLBACK_CLOSES.items() if found.get(key, 0) < count}
    assert not stale, f"fixed rollback rows: lower PINNED_BARE_ROLLBACK_CLOSES (pinned, found): {stale}"


FIXED2 = [  # CLOSEAUDIT2: (file, method, path variable, error catch, rollback catch)
    ("PcbActions.cs", "internal static object Initialize(", "path", "catch (Exception initializeError)", "catch (Exception rollbackError)"),
    ("PcbActions.cs", "internal static object ApplyImpedance(", "path", "catch (Exception applyError)", "catch (Exception rollbackError)"),
    ("PcbActions.cs", "internal static object ApplyBoardShape(", "path", "catch (Exception applyError)", "catch (Exception rollbackError)"),
    ("PcbEcoActions.cs", "internal static object Apply(", "pcbPath", "catch (Exception error)", "catch (Exception rollback)"),
    ("SchematicActions.cs", "internal static object Apply(", "request.Path", "catch (Exception applyError)", "catch (Exception rollbackError)"),
    ("SchematicUnionActions.cs", "internal static object Apply(", "path", "catch (Exception error)", "catch (Exception rollback)"),
    ("SchematicPinSwapGroupActions.cs", "internal static object Apply(", "path", "catch (Exception error)", "catch (Exception rollback)"),
    ("SchematicComponentLinkActions.cs", "internal static object Apply(", "path", "catch (Exception error)", "catch (Exception rollback)"),
    ("RoomActions.cs", "internal static object Apply(", "path", "catch (Exception applyError)", "catch (Exception rollbackError)"),
    ("SchematicDocumentActions.cs", "internal static object SetSheet(", "path", "catch (Exception applyError)", "catch (Exception rollbackError)"),
    ("SchematicDocumentActions.cs", "internal static object ApplyTitleBlock(", "path", "catch (Exception applyError)", "catch (Exception rollbackError)"),
    ("HarnessWiringActions.cs", "internal static object Apply(", "path", "catch (Exception error)", "catch (Exception rollback)"),
    ("ConnectivityActions.cs", "internal static object Apply(", "path", "catch (Exception error)", "catch (Exception rollback)"),
    ("ReusableBlockActions.cs", "internal static object Apply(", "path", "catch (Exception applyError)", "catch (Exception rollbackError)"),
    ("SnippetActions.cs", "internal static object PlaceApply(", "request.Path", "catch (Exception error)", "catch (Exception rollback)"),
]


def test_job_opened_only_catch_filters_are_not_bare_rollback_closes():
    for name in ("SchematicJunctionCrossActions.cs", "SchematicCoordRoundActions.cs"):
        text = (PLUGIN / name).read_text(encoding="utf-8")
        assert "catch (Exception) when (preexisting is null)" in text, name
        assert f"{name[:-3]}.Apply" not in bare_rollback_closes(), name
    assert _JOB_OPENED_ONLY.search("catch (Exception) when (preexisting is null)")
    assert not _JOB_OPENED_ONLY.search("catch (Exception error) when (error is not ApiException)")


def test_closeaudit2_rollbacks_capture_before_the_lookup_and_settle_after_restore():
    for name, signature, path, error_catch, rollback_catch in FIXED2:
        body = _body((PLUGIN / name).read_text(encoding="utf-8"), signature)
        capture = body.index(f"PriorDocumentState.Capture(client, {path}")
        assert capture < body.index(f"GetDocumentByPath(client, {path})"), (name, signature)
        assert capture < body.index("\n        try\n"), (name, signature)  # method level, before the guarded work
        rollback = body[body.rindex(error_catch):]
        assert rollback.index(f"File.Copy(backup, {path}, true)") < rollback.index("priorDoc.Settle(client)") < rollback.index(rollback_catch), (name, signature)
        assert f"{name[:-3]}.{signature.split()[-1][:-1]}" not in bare_rollback_closes(), (name, signature)


def test_harness_wiring_rollback_reopens_its_own_kind():
    body = _body((PLUGIN / "HarnessWiringActions.cs").read_text(encoding="utf-8"), "internal static object Apply(")
    assert 'PriorDocumentState.Capture(client, path, "HarnessWiringDiagram")' in body
    assert 'OpenDocument(client, "HarnessWiringDiagram", path)' in body  # the kind the action itself opens


FIXED3 = [  # CLOSEAUDIT3: library + single-document rollbacks (file, method, path variable, error catch, rollback catch)
    ("SchLibMutationActions.cs", "internal static object Apply(", "request.Path", "catch (Exception applyError)", "catch (Exception rollbackError)"),
    ("LibraryModelActions.cs", "private static object ApplyRaw(", "path", "catch (Exception applyError)", "catch (Exception error) { rollback = error; }"),
    ("LibraryMutationActions.cs", "internal static object Initialize(", "path", "catch (Exception initializeError)", "catch (Exception error) { rollbackError = error; }"),
    ("LibraryMutationActions.cs", "internal static object Apply(", "request.Path", "catch (Exception applyError)", "catch (Exception rollbackError)"),
    ("LibraryUpdateActions.cs", "internal static object SchematicApply(", "path", "catch (Exception error)", "catch (Exception rollback)"),
    ("LibraryUpdateActions.cs", "internal static object PcbApply(", "path", "catch (Exception error)", "catch (Exception rollback)"),
]


def test_closeaudit3_single_document_rollbacks_capture_before_the_lookup_and_settle_after_restore():
    for name, signature, path, error_catch, rollback_catch in FIXED3:
        body = _body((PLUGIN / name).read_text(encoding="utf-8"), signature)
        capture = body.index(f"PriorDocumentState.Capture(client, {path}")
        assert capture < body.index(f"GetDocumentByPath(client, {path})"), (name, signature)
        assert capture < body.index("\n        try\n"), (name, signature)
        rollback = body[body.rindex(error_catch):]
        assert rollback.index(f"File.Copy(backup, {path}, true)") < rollback.index("priorDoc.Settle(client)") < rollback.index(rollback_catch), (name, signature)
        assert f"{name[:-3]}.{signature.split()[-1][:-1]}" not in bare_rollback_closes(), (name, signature)


FIXED3_MULTI = [  # CLOSEAUDIT3: multi-document rollbacks: one PriorDocumentState per path, each settled after every restore
    ("SchematicDocumentActions.cs", "internal static object PortCrossRefsApply(", "var modified = sheets.Where(", "catch (Exception applyError)", "File.Copy(projectBackup, projectPath, true)"),
    ("SchematicDocumentActions.cs", "internal static object SheetsApply(", "var modified = sheets.Where(", "catch (Exception applyError)", "File.Copy(backup, sheet, true)"),
]


def test_closeaudit3_multi_document_rollbacks_settle_every_captured_path_after_the_restore_loop():
    for name, signature, first_lookup, error_catch, last_restore in FIXED3_MULTI:
        body = _body((PLUGIN / name).read_text(encoding="utf-8"), signature)
        assert body.index("PriorDocumentState.Capture(client,") < body.index(first_lookup), (name, signature)
        rollback = body[body.rindex(error_catch):]
        settle = rollback.index("foreach (var priorDoc in priorDocs)")
        assert rollback.rindex(last_restore, 0, settle) < settle < rollback.index("priorDoc.Settle(client)"), (name, signature)
        assert "settleError" in rollback[settle:], (name, signature)  # a failed reopen is a rollback error, never swallowed
        assert f"{name[:-3]}.{signature.split()[-1][:-1]}" not in bare_rollback_closes(), (name, signature)


FIXED3_SETTLE = [  # CLOSEAUDIT3: (file, method, text the capture precedes, last restore in the rollback, rollback catch)
    ("ChannelActions.cs", "internal static object Apply(", "foreach (var path in documents)", "DM_CloseProject(projectPath)", "catch (Exception rollback)"),
    ("ReusableBlockHierarchy.cs", "private static object SheetFromSymbolCore(", "ReadPorts(sheets, childPath", "File.Copy(projectBackup, projectPath, true)", "catch (Exception rollbackError)"),
    ("ReusableBlockHierarchy.cs", "private static object SyncCore(", "var read = ReadSync(client", "File.Copy(parentBackup, path, true)", "catch (Exception rollbackError)"),
    ("BomActions.cs", "internal static object Apply(", "\n        try\n", "File.Copy(backups[path], path, true)", "BOM_APPLY_ROLLED_BACK"),
    ("OutJobActions.cs", "internal static object Apply(", "IClientHelper.OpenDocument(client, \"OUTPUTJOB\"", "File.Copy(backup, path, true)", "catch (Exception rollback)"),
    ("OutJobOutputsActions.cs", "internal static object Apply(", "\n        try\n", "_ = WorkspaceActions.ResolveProject(", "catch (Exception rollback)"),
]


def test_closeaudit3_rollbacks_capture_before_the_job_opens_and_settle_after_the_last_restore():
    for name, signature, opens, last_restore, rollback_catch in FIXED3_SETTLE:
        text = (PLUGIN / name).read_text(encoding="utf-8")
        body = _body(text, signature)
        capture = body.index("PriorDocumentState.Capture(client,")
        assert capture < body.index(opens), (name, signature)
        rollback = body[body.rindex("catch (Exception applyError)" if "Hierarchy" in name else "catch (Exception error)"):]
        assert rollback.index(last_restore) < rollback.index(".Settle(client)") < rollback.index(rollback_catch), (name, signature)
        assert f"{name[:-3]}.{signature.split()[-1][:-1]}" not in bare_rollback_closes(), (name, signature)
    sync = (PLUGIN / "ReusableBlockHierarchy.cs").read_text(encoding="utf-8")
    sync = _body(sync, "private static object SyncCore(")
    assert sync.index("priorChild = PcbRuleActions.PriorDocumentState.Capture(client, childPath") < sync.index("var childHash"), "child captured in beforeChildOpen"


def test_bom_rollback_reports_a_failed_reopen_or_restore_never_swallows_it():
    # CLOSEAUDIT3B (ruling Flag 4): a failed reopen is a warning in the reply; a failed restore is a rollback error.
    body = _body((PLUGIN / "BomActions.cs").read_text(encoding="utf-8"), "internal static object Apply(")
    rollback = body[body.rindex("catch (Exception error)"):]
    rollback = rollback[:rollback.index("BOM_APPLY_ROLLED_BACK") + 400]
    assert "catch { }" not in rollback
    settle = rollback.index("priorDoc.Settle(client)")
    assert "catch (Exception settleError)" in rollback[settle:]
    assert "warnings.Add(" in rollback[settle:] and "warnings" in rollback[rollback.index("BOM_APPLY_ROLLED_BACK"):]
    assert "rollbackErrors.Add(" in rollback[:settle] and "ROLLBACK_FAILED" in rollback
