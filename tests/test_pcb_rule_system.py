"""Classic rules versus the Constraint Manager (PcbRuleSystem.cs): detect, read, refuse, migrate only on confirm."""
from pathlib import Path

from etch_for_altium.etch_mcp_capabilities import ACTIONS

ROOT = Path(__file__).resolve().parents[1] / "native/managed-plugin"
PLUGIN = ROOT / "src/Etch.Plugin"
SOURCE = (PLUGIN / "PcbRuleSystem.cs").read_text()


def _between(text: str, start: str, end: str) -> str:
    return text[text.index(start):text.index(end, text.index(start))]


def test_detection_uses_typed_board_and_project_switches():
    assert "((RT_PCB.IPCB_BoardEx)(object)board).GetState_UseConstraintManager()" in SOURCE
    assert "properties.DM_ConstraintManagerFlow()" in SOURCE
    assert 'internal const string Classic = "classic";' in SOURCE
    assert 'internal const string ConstraintManager = "constraint_manager";' in SOURCE


def test_etch_never_switches_a_board_or_project_by_itself():
    # Only the confirmed migration calls Altium's switch, and no board setter is used anywhere.
    for path in PLUGIN.glob("*.cs"):
        text = path.read_text()
        assert "SetState_UseConstraintManager" not in text, path.name
        assert "SetIsConstraintManagerFlowEnabled" not in text, path.name
        if path.name != "PcbRuleSystem.cs":
            assert "DM_MigrateToConstraintManagerFlow" not in text, path.name
    for forbidden in ("ReOverlay", "File.WriteAllBytes", "File.WriteAllText", "SendInput", "PostMessage"):
        assert forbidden not in SOURCE, forbidden


def test_inspect_is_read_only_and_checks_the_file():
    inspect = _between(SOURCE, "internal static object Inspect(", "internal static object ProjectReadback(")
    for forbidden in ("DoSafeFileSave", "SetModified", "SetState_", "AddOrUpdate", "Remove"):
        assert forbidden not in inspect, forbidden
    assert 'throw new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", path);' in inspect
    assert "board_migration_pending" in inspect


def test_migration_needs_literal_true_confirm_and_hash_and_backs_up():
    migrate = _between(SOURCE, "internal static object Migrate(", "private static string[] PcbPaths(")
    confirm = migrate.index("confirm.ValueKind != JsonValueKind.True")
    assert confirm < migrate.index("DM_MigrateToConstraintManagerFlow()")
    assert '"MIGRATION_CONFIRM_REQUIRED"' in migrate
    assert '"NATIVE_STATE_STALE"' in migrate
    assert migrate.index("File.Copy(Path.Combine(folder, file), Path.Combine(backup, file), false)") < migrate.index(
        "DM_MigrateToConstraintManagerFlow()")
    assert '"CONSTRAINT_MIGRATION_ROLLED_BACK"' in migrate and "Restore(client, folder, backup" in migrate
    assert 'status = "already_constraint_manager"' in migrate


def test_every_classic_rule_writer_refuses_a_constraint_manager_board():
    rules = (PLUGIN / "PcbRuleActions.cs").read_text()
    apply = _between(rules, "internal static object Apply(", "var server = PCB.GlobalVars.PCBServer")
    assert 'PcbRuleSystem.RequireClassic(board, "pcb.rules.apply", path);' in apply
    for name in ("PcbRuleImportActions.cs", "PcbRuleExportActions.cs"):
        text = (PLUGIN / name).read_text()
        guard = text.index("PcbRuleSystem.RequireClassicAt(client, path, Action);")
        assert guard < text.index("ForegroundLease.Acquire();"), name
    design = (PLUGIN / "DesignPcbStateActions.cs").read_text()
    guard = design.index('PcbRuleSystem.RequireClassic(board, "design.pcb.apply", input.Path);')
    assert design.index("if (ruleResources.Length > 0)") < guard < design.index("ApplyRules(board, server, ruleResources")
    assert 'RefusalCode = "PCB_RULE_SYSTEM_CONSTRAINT_MANAGER"' in SOURCE


def test_inspect_actions_report_the_rule_system():
    assert "rule_system = PcbRuleSystem.Of(board)," in (PLUGIN / "BoardSetupActions.cs").read_text()
    pcb = (PLUGIN / "PcbActions.cs").read_text()
    snapshot = _between(pcb, "var canonical = JsonSerializer.Serialize(payload);", "private static BoardOutlineReadback")
    # Outside the native_state_hash: the canonical payload is hashed before rule_system is set.
    assert "rule_system = PcbRuleSystem.Of(board)" in snapshot
    assert "rule_system = PcbRuleSystem.ProjectRuleSystem(project)," in (PLUGIN / "ProjectScaffoldActions.cs").read_text()


def test_registered_in_catalogue_dispatch_worker_and_mcp():
    catalogue = (PLUGIN / "CapabilityCatalog.cs").read_text()
    assert 'new("pcb.constraints.inspect", "pcb", "available", false,' in catalogue
    assert 'new("project.constraint_manager.migrate", "project", "available", true,' in catalogue
    dispatch = (PLUGIN / "ManagedActions.cs").read_text()
    assert '"pcb.constraints.inspect" => PcbRuleSystem.Inspect(client, parameters),' in dispatch
    assert '"project.constraint_manager.migrate" => PcbRuleSystem.Migrate(client, parameters),' in dispatch
    assert "PcbRuleSystem.cs" in (ROOT / "src/Etch.Worker/Etch.Worker.csproj").read_text()
    assert ACTIONS["pcb.constraints.inspect"]["effect"] == "read"
    migrate = ACTIONS["project.constraint_manager.migrate"]
    assert migrate["effect"] == "write-design"
    assert migrate["params"]["confirm_migration"] == "restricted-flag"


BOARD = (PLUGIN / "PcbBoardConstraintMigration.cs").read_text()


def test_board_scope_is_dispatched_and_other_scopes_refused():
    migrate = _between(SOURCE, "internal static object Migrate(", "private static string[] PcbPaths(")
    assert 'if (scope == "board")\n            return PcbBoardConstraintMigration.Migrate(client, parameters);' in migrate
    assert '"SCOPE_INVALID"' in migrate
    assert migrate.index('"SCOPE_INVALID"') < migrate.index("DM_MigrateToConstraintManagerFlow()")
    assert "PcbBoardConstraintMigration.cs" in (ROOT / "src/Etch.Worker/Etch.Worker.csproj").read_text()


def test_board_migration_guards_run_before_any_change():
    body = _between(BOARD, "internal static object Migrate(", "private sealed record BoardSnapshot(")
    first_change = body.index("Directory.CreateDirectory(backup);")
    for guard in ('"MIGRATION_CONFIRM_REQUIRED"', '"CANDIDATE_TARGET_REQUIRED"', "ServerConfig.IsCandidateOrDaily(path)",
                  '"NATIVE_STATE_STALE"', '"BOARD_NOT_IN_PROJECT"', '"UNSAVED_DOCUMENT_CHANGES"', '"PROJECT_NOT_CONSTRAINT_MANAGER"',
                  'status = "already_constraint_manager"'):
        assert body.index(guard) < first_change, guard
    assert body.index("confirm.ValueKind != JsonValueKind.True") < body.index("config.RequireAllowedPath")


def test_board_migration_uses_altiums_registered_commands_under_one_declared_dialog():
    body = _between(BOARD, "internal static object Migrate(", "private sealed record BoardSnapshot(")
    assert 'OpenProcess = "ConstraintsManager:OpenPcbConstraintsManager"' in BOARD
    assert 'SaveProcess = "ConstraintsManager:Save"' in BOARD
    assert 'CloseProcess = "WorkspaceManager:CloseObject"' in BOARD
    session = body.index("ActionDialogPolicy.Start(PcbRuleSystem.MigrateAction, AdvancedKeyErrorOnly")
    assert session < body.index("NativeProcessPolicy.Dispatch(client, OpenProcess") < body.index("NativeProcessPolicy.Dispatch(client, SaveProcess")
    # The Constraint Manager document closes through its own File menu command before the board closes.
    assert body.index("NativeProcessPolicy.Dispatch(client, CloseProcess") < body.index("CloseBoardWithConstraintViews(client, path);")
    # Exactly one declaration: Altium's own error, pressed only on Close, only after an exact registry fingerprint check.
    declared = _between(BOARD, "AdvancedKeyErrorOnly =", "internal static string VerifyAdvancedKeyError(")
    # Two declarations of the same dialog: the H67 form pressed only on Close, the H87 crash-report form closed only
    # with WM_CLOSE (its "Send and Close" button is never pressed); both after an exact registry fingerprint check.
    assert declared.count("new(") == 4 and '"TShowException", "Error", "TXPSplitButton", "Close"' in declared
    assert 'Prepare: new("exact-registry-fingerprint", VerifyAdvancedKeyError)' in declared
    send = declared[declared.index("AdvancedKeyErrorSendVariantAlias"):]
    assert '"TShowException", "Error", "TXPSplitButton", "Send and Close"' in send
    assert "Activation: ActionDialogPolicy.ControlActivation.WindowClose" in send
    assert 'Prepare: new("exact-registry-fingerprint", VerifyAdvancedKeyErrorSendVariant)' in send
    assert "Deferred" not in declared and "HandleDeclared(" not in BOARD
    for forbidden in ("SetState_UseConstraintManager", "SetState_ConstraintManagerData", "ReOverlay", "SendInput", "PostMessage",
                      "File.WriteAllBytes", "File.WriteAllText", "wsm.Save"):
        assert forbidden not in BOARD, forbidden
    # The only activation the board code names is the WM_CLOSE of the crash-report form (no button press).
    assert BOARD.count("ControlActivation") == 1 and "ControlActivation.WindowClose" in BOARD


def test_board_migration_admits_the_error_only_after_the_constraint_manager_document_closes():
    body = _between(BOARD, "internal static object Migrate(", "private sealed record BoardSnapshot(")
    assert body.index("_admitAdvancedKeyError = false;") < body.index("NativeProcessPolicy.Dispatch(client, OpenProcess")
    assert body.index('phase = "close-constraint-manager-view";') < body.index("_admitAdvancedKeyError = true;") < body.index("NativeProcessPolicy.Dispatch(client, CloseProcess")
    verify = _between(BOARD, "internal static string VerifyAdvancedKeyError(", "private static string? RegistryFingerprint(")
    assert verify.index("if (!_admitAdvancedKeyError)") < verify.index("ActionDialogPolicy.ContentSha256(window)")
    assert '"CONSTRAINT_DIALOG_OUT_OF_SCOPE"' in verify and '"CONSTRAINT_DIALOG_FINGERPRINT_MISMATCH"' in verify and '"CONSTRAINT_DIALOG_POLICY_MISSING"' in verify
    assert 'status = "dialog_absorbed"' in verify
    # The receipt reaches both the result and the rollback details; the rollback runs under the same declaration.
    assert body.count("dialog_absorbed = Absorbed.ToArray()") == 2
    rollback = _between(body, "catch (Exception error)", '"CONSTRAINT_BOARD_MIGRATION_ROLLED_BACK"')
    assert rollback.index("ActionDialogPolicy.Start(PcbRuleSystem.MigrateAction, AdvancedKeyErrorOnly") < rollback.index("Restore(client, folder, backup, filesBefore, path, project, priorBoard);")
    assert "finally { _admitAdvancedKeyError = false; }" in rollback


def test_board_migration_reads_back_from_a_fresh_open_and_restores_on_mismatch():
    body = _between(BOARD, "internal static object Migrate(", "private sealed record BoardSnapshot(")
    reopen = body.index("after = Snapshot(OpenBoard(client, path));")
    assert body.index("CloseBoardWithConstraintViews(client, path);") < reopen
    assert "IClientHelper.CloseDocument" not in BOARD  # the CM document closes with its board only
    for check in ("after.RuleSystem != PcbRuleSystem.ConstraintManager", "after.Data.Length == 0",
                  "after.RulesSha256 != before.RulesSha256", "advanced.Except(after.RuleNames"):
        assert reopen < body.index(check), check
    assert '"CONSTRAINT_BOARD_MIGRATION_ROLLED_BACK"' in body and "Restore(client, folder, backup, filesBefore, path, project, priorBoard);" in body
    restore = _between(BOARD, "internal static (bool Reloaded, bool Verified) Restore(", "internal static object Describe(")
    assert "File.Copy(Path.Combine(backup, file), Path.Combine(folder, file), true);" in restore


def test_advanced_rule_names_come_from_the_constraint_document():
    assert 'element.Name.LocalName == "RuleData"' in BOARD
    assert "data.IndexOf('<')" in BOARD and "XDocument.Parse(data[start..])" in BOARD
    assert '"CONSTRAINT_DATA_UNREADABLE"' in BOARD


def test_board_scope_params_in_mcp():
    migrate = ACTIONS["project.constraint_manager.migrate"]
    assert migrate["params"]["scope"] == "value"
    assert migrate["params"]["path"] == "design-doc"


def test_inspect_can_open_the_schematic_constraint_manager_opt_in():
    # CMWRITE14: the schematic-side Constraint Manager (CstrSchDoc view) only exists while Altium's own command has
    # opened it; inspect opens it on request, reads every logical document's manager again, closes it, hashes the folder.
    inspect = _between(SOURCE, "internal static object Inspect(", "internal static object ProjectReadback(")
    assert '"open_schematic_manager"' in inspect
    assert 'JsonFields.Bool(parameters, "open_schematic_manager", false)' in inspect
    assert '"SCHEMATIC_MANAGER_NEEDS_PROJECT"' in inspect
    assert "schematic_manager" in inspect
    opener = _between(SOURCE, "internal static object SchematicManagerOpen(", "private static int? SafeCount(")
    assert 'internal const string SchematicManagerOpenProcess = "ConstraintsManager2:OpenSchConstraintsManager";' in SOURCE
    assert "NativeProcessPolicy.Dispatch(client, SchematicManagerOpenProcess" in opener
    # No dialog is admitted: a session needs one exact declaration, so the 'Advanced' key error's is passed DISARMED
    # (out of scope -> closed unpressed, action failed); inspect never arms it (no H88 grant for inspect).
    start = opener.index("ActionDialogPolicy.Start(action ?? InspectAction, PcbBoardConstraintMigration.AdvancedKeyErrorOnly,")
    assert opener.index("PcbBoardConstraintMigration.DisarmAdvancedKeyError();") < start
    assert "ArmAdvancedKeyError(" not in opener.replace("DisarmAdvancedKeyError(", "")
    assert '"PROJECT_NOT_CONSTRAINT_MANAGER"' in opener
    assert "ProjectReadback(project)" in opener
    assert "PcbBoardConstraintMigration.Files(folder)" in opener
    assert '"READ_ONLY_INSPECTION_MUTATED_FILE"' in opener
    for forbidden in ("DoSafeFileSave", "SetModified", "AddOrUpdate", "Remove", "SaveConstraintsXml", "StartTransaction"):
        assert forbidden not in opener, forbidden


def test_schematic_manager_probe_reports_poll_views_and_interfaces():
    # CSTRSCH2: with the CstrSCH view open the manager stayed null (CSTRSCH1); the opt-in path now reports (a) a 10 s
    # poll of DM_GetSchConstraintsManager, (b) the opened view's own objects and (c) their interop interfaces.
    opener = _between(SOURCE, "internal static object SchematicManagerOpen(", "private static string ViewKey(")
    assert "probe = SchematicManagerProbe(client, project, views, policy);" in opener
    assert opener.index("SchematicManagerProbe(client, project, views, policy)") < opener.index("readback = ProjectReadback(project);")
    assert "manager_probe = probe," in opener
    probe = _between(SOURCE, "internal static object SchematicManagerProbe(", "internal static string[] InterfaceNames(")
    assert "internal const int SchematicManagerPollMilliseconds = 10000;" in SOURCE
    assert "DM_GetSchConstraintsManager()" in probe
    assert "first_non_null_ms" in probe and "polled_ms" in probe
    assert "IServerDocumentHelper.GetView(view, index)" in probe
    assert "DM_GetDocumentFromPath(fileName)" in probe
    assert "server_document_interfaces = InterfaceNames(view)" in probe
    assert '"RT_SchConstraintsManager"' in probe
    # Diagnostic only: nothing is written, saved or marked.
    for forbidden in ("DoSafeFileSave", "SetModified", "AddOrUpdate", "Remove", "SaveConstraintsXml", "StartTransaction", "Dispatch("):
        assert forbidden not in probe, forbidden


def test_schematic_manager_probe_reads_the_flattened_document_after_a_compile():
    # CSTRSCH4: the host's own exporter takes the schematic manager from the project's FLATTENED document, not from the
    # logical documents (CSTRSCH3); the probe compiles the project and asks DM_DocumentFlattened for it (read-only).
    opener = _between(SOURCE, "internal static object SchematicManagerOpen(", "private static string ViewKey(")
    assert "probe = SchematicManagerProbe(client, project, views, policy);" in opener
    probe = _between(SOURCE, "internal static object SchematicManagerProbe(", "internal static string[] InterfaceNames(")
    assert "flattened = FlattenedManager(client, project)," in probe
    flat = _between(SOURCE, "internal static object FlattenedManager(", "private static (RT_SchConstraintsManager.ISchConstraintsManager? Manager")
    assert "WorkspaceActions.CompileLeased(project, client)" in flat
    assert "IProjectHelper.DM_DocumentFlattened(project)" in flat
    assert flat.index("CompileLeased(") < flat.index("DM_DocumentFlattened(")
    assert "DM_GetSchConstraintsManager()" in flat
    assert "Manager(manager, " in flat
    for field in ("compiled", "compile_error", "flattened_present", "has_constraints_manager", "constraint_manager_data_count"):
        assert field in flat, field
    # Guard-safe: no type tests on Altium interfaces, nothing written.
    assert " is RT_" not in flat and " as RT_" not in flat
    for forbidden in ("DoSafeFileSave", "SetModified", "AddOrUpdate", "Remove", "SaveConstraintsXml", "StartTransaction", "Dispatch("):
        assert forbidden not in flat, forbidden


def test_open_schematic_manager_param_in_mcp():
    assert ACTIONS["pcb.constraints.inspect"]["params"]["open_schematic_manager"] == "value"
    assert ACTIONS["pcb.constraints.inspect"]["effect"] == "read"


def test_schematic_write_probe_follows_host_exporter_order():
    # CSTRSCH5: opt-in write probe on the open_schematic_manager path, its own function, the host exporter's order
    # (SchRuleExporterService): rule from IPCB_Board4.CreateRuleObject, ExportToParameters, 24 non-required names
    # removed, AsWideString; StartTransaction -> AddOrUpdateConstraint -> BeforeConstraintsXmlSave ->
    # FinishTransaction -> SaveConstraintsXml.
    # CSTRSCH6 (main ruling 00:39): a write never rides on the read action; inspect carries no write parameter.
    inspect = _between(SOURCE, "internal static object Inspect(", "internal const string SchematicManagerOpenProcess")
    assert "schematic_write_probe" not in inspect and "writeProbe" not in inspect
    write = _between(SOURCE, "internal static object SchematicConstraintWriteProbe(", "internal static object Migrate(")
    assert "CreateRuleObject(" in write and "SetState_Board(" in write
    assert "((RT_PCB.IPCB_PrimitiveSerialize)(object)rule).ExportToParameters(list)" in write
    assert "SetState_RemoveParameter(" in write and "AsWideString()" in write
    order = ["StartTransaction(false)", "AddOrUpdateConstraint(", "BeforeConstraintsXmlSave()", "FinishTransaction()", "SaveConstraintsXml()"]
    positions = [write.index(token) for token in order]
    assert positions == sorted(positions), positions
    assert 'RT_PCB.Consts.cRuleStrings' in write
    assert "RemoveConstraint(" in write  # mode remove: only constraints carrying the probe comment
    assert "WriteProbeComment" in write
    assert " is RT_" not in write and " as RT_" not in write and " is PCBInterfaces" not in write
    names = _between(SOURCE, "internal static readonly string[] NonRequiredParameterNames", ";")
    assert names.count('"') == 48
    # The read-only opener and FlattenedManager stay write-free; the probe is only called when requested.
    opener = _between(SOURCE, "internal static object SchematicManagerOpen(", "internal const int SchematicManagerPollMilliseconds")
    assert "SchematicConstraintWriteProbe(" in opener and "writeProbe is not null" in opener
    assert "schematic_write_probe" not in ACTIONS["pcb.constraints.inspect"]["params"]


def test_schematic_probe_apply_is_its_own_mutating_action():
    # CSTRSCH6: the write probe is pcb.constraints.schematic_probe.apply, declared mutating (journal + rollback like
    # other applies): hash-checked project, folder backup, restore on failure, its own dialog-policy action name.
    assert 'internal const string SchematicProbeApplyAction = "pcb.constraints.schematic_probe.apply";' in SOURCE
    apply = _between(SOURCE, "internal static object SchematicProbeApply(", "internal static object Migrate(")
    assert 'JsonFields.Only(parameters, SchematicProbeApplyAction + " params", "path", "project", "mode", "expected_sha256", "baseline", "net")' in apply
    assert "WriteProbeModes.Contains(mode)" in apply and "NATIVE_STATE_STALE" in apply
    assert "EtchSidecars.Backups" in apply and "Restore(client, folder, backup, filesBefore, pcbs)" in apply
    assert "SchematicManagerOpen(client, project, projectPath, mode, board, SchematicProbeApplyAction, ledger, net)" in apply
    assert "SCHEMATIC_PROBE_ROLLED_BACK" in apply
    opener = _between(SOURCE, "internal static object SchematicManagerOpen(", "internal const int SchematicManagerPollMilliseconds")
    assert "ActionDialogPolicy.Start(action ?? InspectAction," in opener
    managed = (PLUGIN / "ManagedActions.cs").read_text()
    assert '"pcb.constraints.schematic_probe.apply" => PcbRuleSystem.SchematicProbeApply(client, parameters),' in managed
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text()
    assert 'new("pcb.constraints.schematic_probe.apply", "pcb", "available", true,' in catalog
    action = ACTIONS["pcb.constraints.schematic_probe.apply"]
    assert action["effect"] == "write-design"
    assert set(action["params"]) == {"path", "project", "mode", "expected_sha256", "baseline", "net"}


def test_schematic_probe_apply_declares_constraints_xml_and_leaves_project_clean():
    # CSTRSCH13 (CM-WRITE-UNDECLARED-XML): the write's first save creates <folder>\\Constraints.xml, which Altium opens
    # as a project document and which dirties the PrjPCB. The apply must lease that path before the write (else
    # reconciliation reports UNEXPECTED_DOCUMENT_OPENED) and save the project afterwards (else close refuses with
    # UNSAVED_DOCUMENT_CHANGES), and report both.
    assert 'internal const string SchematicConstraintsXml = "Constraints.xml";' in SOURCE
    apply = _between(SOURCE, "internal static object SchematicProbeApply(", "internal static object Migrate(")
    assert "var constraintsXml = Path.Combine(folder, SchematicConstraintsXml);" in apply
    assert "AutomationModule.LeaseDocumentPaths([projectPath, path, constraintsXml, .. pcbs]);" in apply
    assert apply.index("LeaseDocumentPaths([projectPath, path, constraintsXml") < apply.index("SchematicManagerOpen(client")
    write = apply[apply.index("SchematicManagerOpen(client"):apply.index("catch (Exception error)")]
    assert "projectModifiedAfterWrite = PcbBoardConstraintMigration.ProjectModified(project);" in write
    assert "SaveProjectAfterWrite(project, projectPath);" in write
    assert "project_sha256_after" in apply and "project_saved" in apply and "constraints_xml" in apply
    save = _between(SOURCE, "internal static void SaveProjectAfterWrite(", "internal static object SchematicProbeApply(")
    assert "DoSafeFileSave" in save and "SealSaved()" in save and "PROJECT_SAVE_FAILED" in save



def test_schematic_probe_remove_deletes_an_empty_constraints_xml_and_reports_project_documents():
    # CSTRSCH14 (ruling main 02:45): remove restores the pre-write state of what etch wrote. Constraints.xml (created
    # by add_width) is deleted by remove when the manager holds no other constraint; the PrjPCB is compared
    # semantically (declared documents), not by bytes, so the result reports the project documents before and after.
    apply = _between(SOURCE, "internal static object SchematicProbeApply(", "internal static object Migrate(")
    assert "var documentsBefore = ProjectDocuments(project);" in apply
    assert apply.index("var documentsBefore = ProjectDocuments(project);") < apply.index("SchematicManagerOpen(client")
    write = apply[apply.index("SchematicManagerOpen(client"):apply.index("catch (Exception error)")]
    assert "remaining = ledger.KeysAfter.Length;" in write
    assert write.index("SaveProjectAfterWrite(project, projectPath);") < write.index("DeleteConstraintsXml(client, constraintsXml);")
    assert "project_documents_before = documentsBefore" in apply and "project_documents_after = ProjectDocuments(project)" in apply
    assert "deleted = constraintsXmlDeleted" in apply and "constraints_remaining = remaining" in apply
    total = _between(SOURCE, "internal static int ManagerConstraintTotal(", "internal static void DeleteConstraintsXml(")
    for getter in ("GetConstraintNet(", "GetConstraintNetClass(", "GetConstraintDifferentialPairClass(",
                   "GetConstraintxNetClass(", "GetConstraintxSignalClass(", "GetCreepageConstraintCount()",
                   "GetZAxisClearanceConstraintCount()", "GetOtherConstraintCount()"):
        assert getter in total
    delete = _between(SOURCE, "internal static void DeleteConstraintsXml(", "internal static object SchematicProbeApply(")
    assert "SetModified(false)" in delete and "File.Delete(path)" in delete and "CONSTRAINTS_XML_DELETE_FAILED" in delete

def test_schematic_probe_counts_rows_and_rolls_back_on_row_loss():
    # CSTRSCH18 (ruling main 03:43, CM-REMOVE-DROPS-ROWS): StartTransaction(argInRemovalMode: true) drops every row the
    # transaction does not touch; CSTRSCH17's remove took 7 -> 0 (the 6 persisted All Nets rows lost). Both modes use
    # StartTransaction(false); after the write total_after == total_before + added - removed, else byte-exact rollback.
    probe = _between(SOURCE, "internal static object SchematicConstraintWriteProbe(", "internal static RT_SchConstraintsManager.ISchConstraintsManager FlattenedManager(IProject project)")
    assert "StartTransaction(true)" not in probe
    assert probe.count("manager.StartTransaction(false);") == 2
    assert "ledger.Added = addedId is null ? 0 : 1;" in probe
    assert "public int Added { get; set; }" in SOURCE
    apply = _between(SOURCE, "internal static object SchematicProbeApply(", "internal static object Migrate(")
    write = apply[apply.index("SchematicManagerOpen(client"):apply.index("catch (Exception error)")]
    check = write.index('"SCHEMATIC_PROBE_ROW_COUNT_MISMATCH"')
    assert write.index("if (!ledger.Consistent)") < check < write.index("SaveProjectAfterWrite(project, projectPath);")
    assert "total_before = ledger.KeysBefore.Length" in write and "total_after = ledger.KeysAfter.Length" in write

def test_schematic_probe_remove_deletes_only_on_the_supplied_add_baseline_and_restores_project_documents():
    # CSTRSCH15 (ruling main 03:03): the 6 Altium-seeded "All Nets" defaults exist with no Constraints.xml on disk, so
    # "count 0" never held; CSTRSCH14's remove read 0 on an unloaded manager. Count on the write's own manager before
    # and after the transaction. CSTRSCH16 (ruling main 03:11, Option A, stateless): add_width returns a baseline
    # block, remove takes it back as a parameter like expected_sha256; no receipt file is written. Delete
    # Constraints.xml only when the baseline says etch created it, the counter is consistent and what remains equals
    # the pre-add set row for row; then take add's documents off the project natively.
    probe = _between(SOURCE, "internal static object SchematicConstraintWriteProbe(", "internal static RT_SchConstraintsManager.ISchConstraintsManager FlattenedManager(IProject project)")
    assert probe.index("var keysBefore = ManagerConstraintKeys(manager);") < probe.index("StartTransaction(")
    assert probe.rindex("SaveConstraintsXml();") < probe.index("var keysAfter = ManagerConstraintKeys(manager);")
    assert "ledger.Removed = removed.Count;" in probe
    assert "public bool Consistent => KeysAfter.Length == KeysBefore.Length + Added - Removed;" in SOURCE
    assert "Receipt" not in SOURCE and "schematic-probe-receipt" not in SOURCE
    may = _between(SOURCE, "internal static bool MayDeleteConstraintsXml(", "internal static string? KeepReason(")
    for part in ("ConstraintsXmlExisted: false", "ledger.Consistent", "ConstraintKeysDigest(ledger.KeysAfter)", "baseline.ConstraintsSha256", "baseline.ConstraintsCount"):
        assert part in may, part
    read = _between(SOURCE, "internal static WriteProbeBaseline? ReadBaseline(", "internal static bool MayDeleteConstraintsXml(")
    for part in ('"constraints_xml_existed"', '"project_documents"', '"constraints_sha256"', '"constraints_count"', "BASELINE_INVALID"):
        assert part in read, part
    apply = _between(SOURCE, "internal static object SchematicProbeApply(", "internal static object Migrate(")
    assert '"path", "project", "mode", "expected_sha256", "baseline"' in apply
    assert "BASELINE_NOT_ALLOWED" in apply
    # a baseline that does not match the current state is a 409 before any write (and before the backup)
    assert apply.index('"SCHEMATIC_PROBE_BASELINE_MISMATCH"') < apply.index("Directory.CreateDirectory(backup);")
    assert apply.index('ApiException(409, "SCHEMATIC_PROBE_BASELINE_MISMATCH"') > 0
    write = apply[apply.index("SchematicManagerOpen(client"):apply.index("catch (Exception error)")]
    assert "remaining == 0" not in write and "WriteAllText" not in apply
    assert "if (mode == WriteProbeRemove && MayDeleteConstraintsXml(baseline, ledger) && File.Exists(constraintsXml))" in write
    keep = _between(SOURCE, "internal static string? KeepReason(", "internal static string[] RestoreProjectDocuments(")
    for reason in ('"BASELINE_NOT_SUPPLIED"', '"CONSTRAINTS_XML_PREEXISTED"', '"COUNTER_INCONSISTENT"', '"REMAINING_DIFFERS_FROM_BASELINE"'):
        assert reason in keep, reason
    restore = _between(SOURCE, "internal static string[] RestoreProjectDocuments(", "internal static void DeleteConstraintsXml(")
    assert "project.DM_RemoveSourceDocument(full);" in restore
    assert "PROJECT_DOCUMENTS_NOT_RESTORED" in restore
    # add's baseline block and remove's reasons
    for field in ("constraints_xml_existed = filesBefore.ContainsKey(SchematicConstraintsXml)", "constraints_sha256 = ConstraintKeysDigest(ledger.KeysBefore)",
                  "constraints_count = ledger.KeysBefore.Length", "project_documents = documentsBefore",
                  "reason = KeepReason(mode, baseline, ledger, constraintsXmlDeleted, File.Exists(constraintsXml))",
                  "counter_consistent", "remaining_equals_pre_add_baseline", "project_documents_removed", "constraints_remaining_after_view_close"):
        assert field in apply, field


def test_manager_readback_lists_constraints_attached_to_nets_and_classes():
    # CSTRSCH11: the write probe adds its constraint to an ISchConstraintObject (a net, else the 'All Nets' class);
    # the readback must enumerate those per-object constraints, not only sets/creepage/z-axis/other.
    manager = _between(SOURCE, "private static object Manager(", "private static string[] Names(")
    assert "object_constraints = ObjectConstraints(manager)," in manager
    objects = _between(SOURCE, "private static object[] ObjectConstraints(", "private static string[] Names(")
    for getter in ("GetConstraintNet(", "GetConstraintNetClass(", "GetConstraintDifferentialPairClass(",
                   "GetConstraintxNetClass(", "GetConstraintxSignalClass("):
        assert getter in objects, getter
    assert "ConstraintObject(read(index)) is not { } owner" in objects and "(RT_SchConstraintsManager.ISchConstraintObject?)value" in objects
    assert "GetConstraintCount()" in objects and "GetConstraint(" in objects
    for forbidden in ("AddOrUpdate", "RemoveConstraint", "SaveConstraintsXml", "StartTransaction", "SetModified"):
        assert forbidden not in objects, forbidden


def test_schematic_probe_apply_net_targets_one_constraint_net():
    # CSTRSCH20: params.net picks the constraint net, so remove can take one of several probe rows and keep the rest.
    assert 'SchematicConstraintWriteProbe(client, project, board, writeProbe, ledger, net);' in SOURCE
    assert 'SchematicManagerOpen(client, project, projectPath, mode, board, SchematicProbeApplyAction, ledger, net);' in SOURCE
    assert '"SCHEMATIC_CONSTRAINT_NET_NOT_FOUND"' in SOURCE
    assert '"NET_INVALID"' in SOURCE


def test_schematic_probe_remove_saves_the_project_natively_and_checks_what_the_disk_declares():
    # CSTRSCH20: the removal stayed in memory; the PrjPCB on disk still listed Constraints.xml.
    restore = _between(SOURCE, "internal static string[] RestoreProjectDocuments(", "internal static void DeleteConstraintsXml(")
    assert '?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", projectPath)' in restore
    assert "server.SetModified(true);" in restore
    assert 'Etch.ProviderData.RestartRollbackCore.Sealed(server.DoSafeFileSave(""))' in restore
    assert "SavedProjectDocuments(projectPath)" in restore
    assert '"PROJECT_DOCUMENTS_NOT_SAVED"' in restore
    assert restore.index("server.DoSafeFileSave") < restore.index("SavedProjectDocuments(projectPath)")
    saved = _between(SOURCE, "internal static string[] SavedProjectDocuments(", "internal static void DeleteConstraintsXml(")
    assert "File.ReadLines(projectPath)" in saved and "DocumentPath=" in saved
    assert "File.Write" not in saved


def test_schematic_probe_remove_takes_documents_off_the_project_before_closing_and_deleting_them():
    # CSTRSCH24 (ffeb8341): Constraints.xml was closed and deleted first, so the removal no longer reached the
    # project's saved document list; the save then wrote it back. Remove while the document is open, then delete, then save.
    apply = _between(SOURCE, "internal static object SchematicProbeApply(", "catch (Exception error)")
    write = apply[apply.index("SchematicManagerOpen(client"):]
    take = write.index("documentsRemoved = RestoreProjectDocuments(project, projectPath, baseline!.ProjectDocuments);")
    delete = write.index("DeleteConstraintsXml(client, constraintsXml);")
    save = write.index("SaveRestoredProjectDocuments(project, projectPath, documentsRemoved);")
    assert take < delete < save
    restore = _between(SOURCE, "internal static string[] RestoreProjectDocuments(", "/// <summary>Saves the project after RestoreProjectDocuments")
    assert "DoSafeFileSave" not in restore and "File.Delete" not in restore
    assert '"PROJECT_DOCUMENT_NOT_SOURCE"' in restore
    assert restore.index('"PROJECT_DOCUMENT_NOT_SOURCE"') < restore.index("project.DM_RemoveSourceDocument(full);")
    saving = _between(SOURCE, "internal static string[] SaveRestoredProjectDocuments(", "internal static string[] SavedProjectDocuments(")
    assert "project_sha256_before" in saving and "project_sha256_after" in saving


def test_schematic_probe_remove_restores_the_pre_add_project_from_adds_snapshot():
    # CSTRSCH25 (2c35c665, ruling main 05:49, route b): Altium's own project save writes Constraints.xml back into a
    # migrated PrjPCB, so a native save cannot reach the pre-add document list. add_width's baseline names its own
    # pre-add PrjPCB copy (the backup it already takes) and hash; remove restores that copy byte-exact with the
    # project closed, reopens it and verifies hash, documents and the absent Constraints.xml (Draftsman RemoveCreated).
    read = _between(SOURCE, "internal static WriteProbeBaseline? ReadBaseline(", "internal static bool MayDeleteConstraintsXml(")
    for part in ('"project_sha256"', '"project_snapshot"'):
        assert part in read, part
    apply = _between(SOURCE, "internal static object SchematicProbeApply(", "internal static object Migrate(")
    for field in ("project_sha256 = actual", "project_snapshot = Path.Combine(backup, Path.GetFileName(projectPath))", "project_restore = projectRestore"):
        assert field in apply, field
    assert apply.index('"SCHEMATIC_PROBE_SNAPSHOT_MISMATCH"') < apply.index("Directory.CreateDirectory(backup);")
    write = apply[apply.index("SchematicManagerOpen(client"):apply.index("catch (Exception error)")]
    assert write.index("SaveRestoredProjectDocuments(project, projectPath, documentsRemoved);") < write.index("RestorePreAddProject(client, project, projectPath, constraintsXml, baseline!, openAtJobStart)")
    saving = _between(SOURCE, "internal static string[] SaveRestoredProjectDocuments(", "internal static string[] SavedProjectDocuments(")
    assert "stale.Length > 0" not in saving
    restore = _between(SOURCE, "internal static (string Path, IProject Project, string[] Reopened) RestorePreAddProject(", "/// <summary>pcb.constraints.schematic_probe.apply (mutating")
    close = restore.index("WorkspaceActions.CloseProject(client, ")
    copy = restore.index("File.Copy(baseline.ProjectSnapshot, projectPath, true);")
    reopen = restore.index("WorkspaceActions.ResolveProject(")
    assert close < copy < reopen
    assert restore.index("File.Delete(constraintsXml);") < reopen
    for code in ('"PROJECT_RESTORE_HASH_MISMATCH"', '"PROJECT_RESTORE_DOCUMENTS_DIFFER"', '"PROJECT_RESTORE_CONSTRAINTS_XML_RECREATED"'):
        assert code in restore[reopen:], code
    assert "WriteAllText" not in restore and "WriteAllBytes" not in restore


def test_schematic_probe_restore_reopens_the_operator_documents_it_closed():
    # CSTRSCH28 (ruling main 06:10): route b closes the project, so the documents open before the close that were the
    # operator's (open at job start) are recorded in order and reopened after ResolveProject; job-opened ones stay
    # closed. A document that stays closed fails with its path (no silent pass, no wider lifecycle contract).
    apply = _between(SOURCE, "internal static object SchematicProbeApply(", "internal static object Migrate(")
    assert apply.index("var openAtJobStart = WorkActions.OpenDocumentPaths(client);") < apply.index("Directory.CreateDirectory(backup);")
    assert "RestorePreAddProject(client, project, projectPath, constraintsXml, baseline!, openAtJobStart)" in apply
    restore = _between(SOURCE, "internal static (string Path, IProject Project, string[] Reopened) RestorePreAddProject(", "/// <summary>pcb.constraints.schematic_probe.apply (mutating")
    record = restore.index("ProjectReopenSet.DocumentsToReopen(WorkActions.OpenDocumentPaths(client), openAtJobStart")
    close = restore.index("WorkspaceActions.CloseProject(client, ")
    resolve = restore.index("WorkspaceActions.ResolveProject(")
    reopen = restore.index("IClientHelper.OpenDocument(client, ")
    check = restore.index("ProjectReopenSet.NotReopened(")
    assert record < close < resolve < reopen < check
    assert '"PROJECT_RESTORE_REOPEN_FAILED"' in restore[check:]
    assert "reopened_documents" in restore
