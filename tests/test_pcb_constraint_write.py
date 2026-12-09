"""Constraint Manager clearance write (PcbConstraintRuleWrite.cs): guards, object write + CM sync, rollback, dialog scope."""
import json
from pathlib import Path

from etch_for_altium.etch_mcp_capabilities import ACTIONS

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "PcbConstraintRuleWrite.cs").read_text()
MONITOR = (PLUGIN / "DialogPolicyMonitor.cs").read_text()


def _between(text: str, start: str, end: str) -> str:
    return text[text.index(start):text.index(end, text.index(start))]


APPLY = _between(SOURCE, "internal static object Apply(", "private static void Pump(")
PLAN = _between(SOURCE, "internal static object Plan(", "internal static object Apply(")
RESOLVE = _between(SOURCE, "private static (IProject Project", "private static (PCB.IPCB_Rule Rule, Kind Kind) FindRule(")


def test_classic_project_and_classic_board_are_refused_never_converted():
    assert RESOLVE.index('"PROJECT_NOT_CONSTRAINT_MANAGER"') < RESOLVE.index('"BOARD_NOT_CONSTRAINT_MANAGER"')
    assert "project.constraint_manager.migrate needs an explicit confirm" in RESOLVE
    for forbidden in ("SetState_ConstraintManagerData", "SetState_UseConstraintManager", "MigrateToConstraintManager"):
        assert forbidden not in SOURCE, forbidden


def test_apply_guards_run_before_the_backup_and_any_change():
    first_change = APPLY.index("Directory.CreateDirectory(backup);")
    for guard in ('"FIELD_REQUIRED", "expected_sha256"', "ServerConfig.IsCandidateOrDaily(request.Path)", '"CANDIDATE_TARGET_REQUIRED"',
                  '"NATIVE_STATE_STALE"', '"UNSAVED_DOCUMENT_CHANGES"', '"CONSTRAINT_CLEARANCE_MATRIX_UNSUPPORTED"',
                  "CheckOrder(kind, before, request.Values);", 'status = "unchanged"'):
        assert APPLY.index(guard) < first_change, guard


def test_plan_is_read_only_and_reports_unchanged_or_planned():
    assert '"PCB_CONSTRAINTS_PLAN_MUTATED_FILE"' in PLAN
    assert 'Holds(current, request.Values) ? "unchanged" : "planned"' in PLAN
    assert PLAN.index("CheckOrder(kind, current, request.Values);") < PLAN.rindex('"PCB_CONSTRAINTS_PLAN_MUTATED_FILE"')
    for write in ("ConstraintsManager", "SetModified", "Dispatch("):
        assert write not in PLAN, write


def test_apply_writes_the_public_rule_object_then_lets_the_constraint_manager_sync_it():
    # Live 26.12 (CMWRITE5): SetState_Gap survives save + reopen but leaves the CM data alone; the CM open (sync from the
    # board) + ConstraintsManager:Save writes it into the constraint data. No private CM model, no raw data write.
    write = APPLY.index("field.Set(rule, layer, coord);")
    assert APPLY.index("field.Set(rule, null, coord);") < write
    assert APPLY.index("pcbServer.PreProcess();") < APPLY.index("rule.BeginModify();") < write < APPLY.index("pcbServer.PostProcess();")
    assert write < APPLY.index('phase = "save-board"') < APPLY.index('phase = "reopen-board"') < APPLY.index('phase = "sync-cm-open"')
    assert APPLY.index('phase = "sync-cm-open"') < APPLY.index('phase = "sync-cm-save"') < APPLY.index('phase = "sync-cm-reopen"')
    for gone in ("probe_route", "objectRoute", "IConstraintDocument", "LengthValue", "ManagedConstraintDocument", "ComWrappers"):
        assert gone not in SOURCE, gone


def test_constraint_manager_sync_is_verified_on_a_second_fresh_open():
    sync = _between(APPLY, 'phase = "sync-cm-reopen"', 'phase = "save-project-after-reopen"')
    for check in ("cmViews == 0", "!PcbRuleSystem.UsesConstraintManager(again)", "!Holds(againValues, request.Values)",
                  "againData.Length == 0 || againData == beforeData", '"CONSTRAINT_MANAGER_SYNC_REVERTED"'):
        assert check in sync, check


def test_apply_reads_back_from_a_fresh_open_and_rolls_back_on_any_failure():
    assert APPLY.index('phase = "reopen-board"') > APPLY.index('phase = "close-board"')
    assert "PcbBoardConstraintMigration.OpenBoard(client, request.Path)" in APPLY
    assert '"CONSTRAINT_WRITE_READBACK_MISMATCH"' in APPLY
    catch = _between(APPLY, "catch (Exception error)", "finally")
    assert catch.index("PcbBoardConstraintMigration.Restore(") < catch.index('"CONSTRAINT_WRITE_ROLLED_BACK"')
    assert "PcbBoardConstraintMigration.DisarmAdvancedKeyError();" in catch


def test_advanced_key_box_is_admitted_only_after_the_constraint_manager_document_closes():
    session = APPLY.index("ActionDialogPolicy.Start(request.ApplyName, PcbBoardConstraintMigration.AdvancedKeyErrorOnly")
    arm = APPLY.index("PcbBoardConstraintMigration.ArmAdvancedKeyError(phase);")
    assert session < APPLY.index('phase = creating ? "create-object" : "edit-object"') < APPLY.index('phase = "close-constraint-manager-view"') < arm < APPLY.index('phase = "close-board"')
    sync = _between(APPLY, 'phase = "sync-cm-open"', 'phase = "sync-cm-reopen"')
    assert sync.index('phase = "sync-cm-save"') < sync.index("PcbBoardConstraintMigration.ArmAdvancedKeyError(phase);")
    assert APPLY.index("PcbBoardConstraintMigration.DisarmAdvancedKeyError();") < session
    assert "_policy?.Failure is { } failure" in SOURCE


def test_registry_policy_is_bound_to_exactly_the_migration_and_the_clearance_apply():
    registry = json.loads((ROOT / "config/dialog-policy-registry.json").read_text())
    policies = [p for p in registry["policies"] if p["id"].startswith("altium-constraint-manager-advanced-key-error")]
    assert len(policies) == 2
    for policy in policies:
        assert policy["context"]["required_active_action"] == "project.constraint_manager.migrate|pcb.constraints.clearance.apply|pcb.constraints.rule.apply"
        assert "[H88]" in policy["operator_approval"]["ruling"]
        assert policy["safety"]["scope"] == "candidate-only" and policy["safety"]["data_affecting"] is False


def test_h88_grant_extends_advanced_key_error_to_rule_apply_only():
    registry = json.loads((ROOT / "config/dialog-policy-registry.json").read_text())
    policies = [p for p in registry["policies"] if p["id"].startswith("altium-constraint-manager-advanced-key-error")]
    assert [p["id"] for p in policies] == ["altium-constraint-manager-advanced-key-error-close", "altium-constraint-manager-advanced-key-error-send-variant-close"]
    for policy in policies:
        actions = policy["context"]["required_active_action"].split("|")
        assert actions == ["project.constraint_manager.migrate", "pcb.constraints.clearance.apply", "pcb.constraints.rule.apply"]
        assert "pcb.constraints.rule.plan" not in actions and "pcb.constraints.clearance.plan" not in actions
        assert "[H88]" in policy["operator_approval"]["ruling"] and "pcb.constraints.rule.apply" in policy["operator_approval"]["ruling"]
        assert policy["action"]["kind"] == "delegate-active-action" and policy["action"]["fallback"] == "WM_CLOSE"
        assert policy["safety"]["data_affecting"] is False
    others = [p for p in registry["policies"] if p not in policies]
    assert not any("pcb.constraints.rule" in str(p.get("context", {}).get("required_active_action", "")) for p in others)
    assert 'ActionDialogPolicy.Start(request.ApplyName, PcbBoardConstraintMigration.AdvancedKeyErrorOnly' in SOURCE
    assert 'internal string ApplyName => Generic ? RuleApplyAction : ApplyAction;' in SOURCE


def test_action_pattern_alternatives_are_exact_or_prefix_only():
    matcher = _between(MONITOR, "internal static class DialogPolicyActionPattern", "internal sealed record DialogPolicyContext(")
    assert "pattern.Split('|')" in matcher and "one.Length != 0" in matcher
    assert "string.Equals(action, one, StringComparison.Ordinal)" in matcher
    assert MONITOR.count("DialogPolicyActionPattern.Matches(context.RequiredActiveAction,") == 2


def test_registered_in_catalogue_dispatch_and_mcp():
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text()
    actions = (PLUGIN / "ManagedActions.cs").read_text()
    for name in ("pcb.constraints.clearance.plan", "pcb.constraints.clearance.apply", "pcb.constraints.rule.plan", "pcb.constraints.rule.apply"):
        assert f'new("{name}"' in catalog and f'"{name}" => PcbConstraintRuleWrite.' in actions
        assert name in ACTIONS


KINDS = _between(SOURCE, "private static readonly Kind[] Kinds =", "internal static object KindFields()")


def test_rule_kinds_are_checked_with_the_rule_helper_and_write_only_public_setters():
    # CMWRITE7: clearance, width, routing via style and differential pairs routing; no .NET type tests on Altium objects.
    find = _between(SOURCE, "private static (PCB.IPCB_Rule Rule, Kind Kind) FindRule(", "private static Dictionary<string, long[]> ReadValues(")
    assert "PCB.IPCB_RuleHelper.GetState_RuleKind(rule)" in find and " is PCB." not in SOURCE
    for code in ('"CONSTRAINT_RULE_KIND_MISMATCH"', '"CONSTRAINT_RULE_KIND_UNSUPPORTED"', '"CONSTRAINT_VALUE_UNKNOWN"'):
        assert code in find, code
    for native in ("eRule_Clearance", "eRule_MaxMinWidth", "eRule_RoutingViaStyle", "eRule_DifferentialPairsRouting"):
        assert f'AltiumEnum.Value<PCB.TRuleKind>("{native}")' in KINDS, native
    for setter in ("SetState_Gap", "SetState_MinWidth(l!, v)", "SetState_FavoredWidth(l!, v)", "SetState_MaxWidth(l!, v)",
                   "SetState_PreferedWidth(v)", "SetState_MinHoleWidth(v)", "SetState_PreferedHoleWidth(v)", "SetState_MaxHoleWidth(v)",
                   "SetState_MinGap(l!, v)", "SetState_PreferedGap(l!, v)", "SetState_MaxGap(l!, v)", "SetState_MaxUncoupledLength(v)"):
        assert setter in KINDS, setter
    assert "SetState_ViaStyle" not in KINDS and "Impedance" not in KINDS and "ConnectStyle(" not in KINDS  # enums/ohms: not millimetre values


def test_every_min_field_has_a_max_partner_for_the_order_check():
    # CMWRITE9: min <= max also for kinds without a preferred value (hole size, length); a lone min_ field is never named.
    import re
    keys = set(re.findall(r'new\("([a-z_]+_mm)"', KINDS))
    for key in keys:
        if key.startswith("min_"):
            assert "max_" + key[4:] in keys, key
    order = _between(SOURCE, "private static void CheckOrder(", "private static string NmKey(")
    assert ".Where(state.ContainsKey)" in order and "keys.Length < 2" in order and "values.Zip(values.Skip(1))" in order
    assert '"CONSTRAINT_VALUES_ORDER"' in SOURCE and '"CONSTRAINT_VALUES_REQUIRED"' in SOURCE


def test_cmwrite9_kinds_write_public_setters_mask_expansions_are_signed_and_hole_percent_mode_is_refused():
    for native in ("eRule_MaxMinHoleSize", "eRule_PowerPlaneConnectStyle", "eRule_PowerPlaneClearance", "eRule_PolygonConnectStyle",
                   "eRule_SolderMaskExpansion", "eRule_PasteMaskExpansion", "eRule_MaxMinLength", "eRule_MatchedLengths",
                   "eRule_HoleToHoleClearance", "eRule_MinimumAnnularRing", "eRule_MinimumSolderMaskSliver",
                   "eRule_SilkToSolderMaskClearance", "eRule_SilkToSilkClearance"):
        assert f'AltiumEnum.Value<PCB.TRuleKind>("{native}")' in KINDS, native
    for setter in ("H(r).SetState_MinLimit(v)", "H(r).SetState_MaxLimit(v)", "PC(r).SetState_ReliefExpansion(v)", "PL(r).SetState_Clearance(v)",
                   "PG(r).SetState_ReliefAirGap(v)", "SM(r).SetState_Expansion(v)", "PM(r).SetState_Expansion(v)", "ML(r).SetState_Tolerance(v)",
                   "SV(r).SetState_MinSolderMaskSliver(v)", "SS(r).SetState_SilkToMaskGap(v)", "SK(r).SetState_SilkToSilkClearance(v)"):
        assert setter in KINDS, setter
    import re
    signed = re.findall(r'new\("([a-z_]+_mm)"[^\n]*Signed: true', KINDS)
    assert signed == ["expansion_mm", "expansion_mm"]  # only the two mask expansions take zero or negative values
    find = _between(SOURCE, "private static (PCB.IPCB_Rule Rule, Kind Kind) FindRule(", "private static Dictionary<string, long[]> ReadValues(")
    assert "!field.Signed" in find and '"CONSTRAINT_VALUE_INVALID"' in find
    assert "kind.Refuse?.Invoke(rule)" in find and '"CONSTRAINT_RULE_MODE_UNSUPPORTED"' in find
    assert "GetState_AbsoluteValues() ? null" in KINDS
    # Refusals run in FindRule, i.e. before plan output and before the apply's backup.
    assert "signed: true" in _between(SOURCE, "private static Request ReadRule(", "private static (string Path")


def test_clearance_pair_keeps_its_params_and_output_and_the_generic_pair_binds_its_own_dialog_session():
    read = _between(SOURCE, "private static Request ReadClearance(", "private static (string Path, string ProjectPath, string RuleName) ReadTarget(")
    assert '["path", "project_path", "rule_name", "minimum_mm", .. extra]' in read and '["gap_mm"] = Millimetres(value, "params.minimum_mm"' in read
    assert '["path", "project_path", "rule_name", "kind", "values", "op", .. extra]' in read
    for field in ("current_minimum_nm = ", "planned_minimum_nm = ", "before_minimum_nm = ", "after_minimum_nm = ", "minimum_nm = before"):
        assert field in SOURCE, field
    assert "ActionDialogPolicy.Start(request.ApplyName," in APPLY
    assert 'actual = "sha256:" + actual' in APPLY


CREATE_APPLY = _between(SOURCE, "private static object ApplyCore(", "private static void Pump(")


def test_op_create_adds_a_missing_rule_through_the_public_factory_inside_preprocess():
    read_rule = _between(SOURCE, "private static Request ReadRule(", "private static (string Path, string ProjectPath, string RuleName) ReadTarget(")
    assert '"op"' in read_rule and "CONSTRAINT_OP_INVALID" in read_rule and "CONSTRAINT_KIND_REQUIRED" in read_rule
    new_rule = _between(SOURCE, "private static PCB.IPCB_Rule NewRule(", "private static (PCB.IPCB_Rule Rule, Kind Kind) FindRule(")
    assert "IPCB_ServerInterfaceHelper.PCBRuleFactory(" in new_rule and "SetState_Name(name)" in new_rule
    assert "AddPCBObject" not in new_rule  # a free object until the apply's PreProcess
    pre = CREATE_APPLY.index("pcbServer.PreProcess();")
    add = CREATE_APPLY.index("board.AddPCBObject(rule);")
    post = CREATE_APPLY.index("pcbServer.PostProcess();")
    assert pre < add < post
    # The backup is taken before the board changes; the new rule rides the same save, sync and fresh-open readback.
    assert CREATE_APPLY.index("Directory.CreateDirectory(backup);") < add < CREATE_APPLY.index('phase = "sync-cm-open";')
    assert "AddPCBObject" not in PLAN and "PCBRuleFactory" not in PLAN


def test_op_create_never_replaces_an_existing_rule_and_is_idempotent():
    refuse = _between(SOURCE, "private static void RefuseExisting(", "private static Dictionary<string, long[]> ReadValues(")
    assert "CONSTRAINT_RULE_EXISTS" in refuse and "!Holds(state, request.Values)" in refuse
    assert SOURCE.count("RemovePCBObject") == 1  # only op delete removes a rule
    # Guards run before the backup; an existing rule with the requested values answers unchanged.
    assert CREATE_APPLY.index("RefuseExisting(request, creating, before);") < CREATE_APPLY.index("Directory.CreateDirectory(backup);")
    assert "!creating && !request.Delete && Holds(before, request.Values)" in CREATE_APPLY


def test_op_is_accepted_by_mcp_for_both_rule_actions():
    from etch_for_altium import etch_mcp_capabilities as caps

    text = Path(caps.__file__).read_text()
    for action in ("pcb.constraints.rule.plan", "pcb.constraints.rule.apply"):
        entry = text[text.index(f"'{action}'"):]
        assert '"op": "value"' in entry[: entry.index("}") + 1]


DELETE_APPLY = _between(SOURCE, "private static object ApplyCore(", "private static void Pump(")


def test_op_delete_is_parsed_takes_no_values_and_keeps_kind_optional():
    read_rule = _between(SOURCE, "private static Request ReadRule(", "private static (string Path, string ProjectPath, string RuleName) ReadTarget(")
    assert '"delete"' in read_rule and "CONSTRAINT_DELETE_VALUES_FORBIDDEN" in read_rule
    assert "Delete: op == \"delete\"" in read_rule or "op == \"delete\"" in read_rule
    assert "bool Delete = false" in SOURCE


def test_op_delete_removes_the_rule_inside_preprocess_after_the_backup_and_reads_back_absence():
    pre = DELETE_APPLY.index("pcbServer.PreProcess();")
    remove = DELETE_APPLY.index("board.RemovePCBObject(rule);")
    post = DELETE_APPLY.index("pcbServer.PostProcess();")
    assert pre < remove < post
    assert DELETE_APPLY.index("Directory.CreateDirectory(backup);") < remove < DELETE_APPLY.index('phase = "sync-cm-open";')
    # Fresh-open readback and the Constraint Manager sync both check that the rule is gone.
    assert DELETE_APPLY.count("Present(") >= 3
    assert "the rule is still on the board after a fresh open" in DELETE_APPLY
    assert "the rule came back after the Constraint Manager sync" in DELETE_APPLY


def test_op_delete_of_a_missing_rule_is_unchanged_and_plan_stays_read_only():
    assert "request.Delete && found is null" in DELETE_APPLY
    assert DELETE_APPLY.index("request.Delete && found is null") < DELETE_APPLY.index("Directory.CreateDirectory(backup);")
    # An empty value set must not make an existing rule look already done.
    assert "!creating && !request.Delete && Holds(before, request.Values)" in DELETE_APPLY
    plan = _between(SOURCE, "private static object PlanCore(", "internal static object Apply(")
    assert "request.Delete" in plan and "RemovePCBObject" not in plan
    assert "Operation(request)" in plan and "Operation(request)" in DELETE_APPLY


def test_op_delete_is_documented_in_the_catalogue():
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text()
    entry = catalog[catalog.index('new("pcb.constraints.rule.apply"'):]
    assert "op delete" in entry[: entry.index("\n")]


def test_op_delete_is_refused_on_constraint_manager_boards():
    # B14C live (par3, apply 03f32a72): RemovePCBObject + save leaves the rule in the board's constraint data, so it
    # comes back on a fresh open; no public API removes a rule from that data (census B14D). Refuse, never half-delete.
    resolve = _between(SOURCE, "private static (IProject Project, PCB.IPCB_Board Board, PCB.IPCB_Rule? Rule, Kind? Kind) Resolve(", "private static PCB.IPCB_Rule NewRule(")
    refuse = resolve.index('new ApiException(422, "CONSTRAINT_DELETE_CM_UNSUPPORTED"')
    assert resolve.index('"BOARD_NOT_CONSTRAINT_MANAGER"') < refuse
    assert refuse < resolve.index("request.Delete && !Present(board, request)") or "request.Delete && !Present(board, request)" not in resolve
    assert "if (request.Delete)" in resolve[: refuse]
