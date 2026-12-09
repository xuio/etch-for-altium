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
    assert PLAN.index("CheckOrder(kind, current, request.Values);") < PLAN.index('"PCB_CONSTRAINTS_PLAN_MUTATED_FILE"')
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
    assert session < APPLY.index('phase = "edit-object"') < APPLY.index('phase = "close-constraint-manager-view"') < arm < APPLY.index('phase = "close-board"')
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
    assert "SetState_ViaStyle" not in KINDS and "Impedance" not in KINDS  # not millimetre values: out of this slice


def test_every_min_field_has_preferred_and_max_partners_for_the_order_check():
    import re
    keys = re.findall(r'new\("([a-z_]+_mm)"', KINDS)
    for key in keys:
        if key.startswith("min_"):
            assert "preferred_" + key[4:] in keys and "max_" + key[4:] in keys, key
    assert '"CONSTRAINT_VALUES_ORDER"' in SOURCE and '"CONSTRAINT_VALUES_REQUIRED"' in SOURCE


def test_clearance_pair_keeps_its_params_and_output_and_the_generic_pair_binds_its_own_dialog_session():
    read = _between(SOURCE, "private static Request ReadClearance(", "private static (string Path, string ProjectPath, string RuleName) ReadTarget(")
    assert '["path", "project_path", "rule_name", "minimum_mm", .. extra]' in read and '["gap_mm"] = Millimetres(value, "params.minimum_mm"' in read
    assert '["path", "project_path", "rule_name", "kind", "values", .. extra]' in read
    for field in ("current_minimum_nm = ", "planned_minimum_nm = ", "before_minimum_nm = ", "after_minimum_nm = ", "minimum_nm = before"):
        assert field in SOURCE, field
    assert "ActionDialogPolicy.Start(request.ApplyName," in APPLY
    assert 'actual = "sha256:" + actual' in APPLY
