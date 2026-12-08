"""Constraint Manager clearance write (PcbConstraintRuleWrite.cs): guards, typed route, rollback, dialog scope."""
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
RESOLVE = _between(SOURCE, "private static (IProject Project", "private static PCB.IPCB_ClearanceConstraint FindRule(")


def test_classic_project_and_classic_board_are_refused_never_converted():
    assert RESOLVE.index('"PROJECT_NOT_CONSTRAINT_MANAGER"') < RESOLVE.index('"BOARD_NOT_CONSTRAINT_MANAGER"')
    assert "project.constraint_manager.migrate needs an explicit confirm" in RESOLVE
    for forbidden in ("SetState_ConstraintManagerData", "SetState_UseConstraintManager", "MigrateToConstraintManager"):
        assert forbidden not in SOURCE, forbidden


def test_apply_guards_run_before_the_backup_and_any_change():
    first_change = APPLY.index("Directory.CreateDirectory(backup);")
    for guard in ('"FIELD_REQUIRED", "expected_sha256"', "ServerConfig.IsCandidateOrDaily(request.Path)", '"CANDIDATE_TARGET_REQUIRED"',
                  '"NATIVE_STATE_STALE"', '"UNSAVED_DOCUMENT_CHANGES"', 'status = "unchanged"'):
        assert APPLY.index(guard) < first_change, guard


def test_plan_is_read_only_and_reports_unchanged_or_planned():
    assert '"PCB_CONSTRAINTS_PLAN_MUTATED_FILE"' in PLAN
    assert 'Same(current, request.MinimumNm) ? "unchanged" : "planned"' in PLAN
    for write in ("ConstraintsManager", "SetModified", "Dispatch("):
        assert write not in PLAN, write


def test_apply_writes_only_through_the_public_typed_model():
    assert "typed.GetEditorView()?.Document is not IConstraintDocument document" in APPLY
    assert "DocumentEditorView?" not in APPLY  # protected getter: not part of the public surface
    assert "clearance.IsAdvancedMode" in APPLY and '"CONSTRAINT_CLEARANCE_MATRIX_UNSUPPORTED"' in APPLY
    assert APPLY.index("clearance.IsAdvancedMode") < APPLY.index("clearance.Minimum =")
    # LengthValue is a struct: an unset minimum is default(LengthValue), never null.
    assert "before is null" not in APPLY and "!before.Equals(default(LengthValue))" in APPLY


def test_apply_reads_back_from_a_fresh_open_and_rolls_back_on_any_failure():
    assert APPLY.index('phase = "reopen-board"') > APPLY.index('phase = "close-board"')
    assert "PcbBoardConstraintMigration.OpenBoard(client, request.Path)" in APPLY
    assert '"CONSTRAINT_WRITE_READBACK_MISMATCH"' in APPLY
    catch = _between(APPLY, "catch (Exception error)", "finally")
    assert catch.index("PcbBoardConstraintMigration.Restore(") < catch.index('"CONSTRAINT_WRITE_ROLLED_BACK"')
    assert "PcbBoardConstraintMigration.DisarmAdvancedKeyError();" in catch


def test_advanced_key_box_is_admitted_only_after_the_constraint_manager_document_closes():
    session = APPLY.index("ActionDialogPolicy.Start(ApplyAction, PcbBoardConstraintMigration.AdvancedKeyErrorOnly")
    arm = APPLY.index("PcbBoardConstraintMigration.ArmAdvancedKeyError(phase);")
    assert session < APPLY.index('phase = "open-constraint-manager"') < APPLY.index('phase = "save-constraint-manager"') < arm
    assert APPLY.index('phase = "close-constraint-manager-view"') < arm < APPLY.index('phase = "close-board"')
    assert APPLY.index("PcbBoardConstraintMigration.DisarmAdvancedKeyError();") < session
    assert "_policy?.Failure is { } failure" in SOURCE


def test_registry_policy_is_bound_to_exactly_the_migration_and_the_clearance_apply():
    registry = json.loads((ROOT / "config/dialog-policy-registry.json").read_text())
    policies = [p for p in registry["policies"] if p["id"].startswith("altium-constraint-manager-advanced-key-error")]
    assert len(policies) == 2
    for policy in policies:
        assert policy["context"]["required_active_action"] == "project.constraint_manager.migrate|pcb.constraints.clearance.apply"
        assert "[H88]" in policy["operator_approval"]["ruling"]
        assert policy["safety"]["scope"] == "candidate-only" and policy["safety"]["data_affecting"] is False


def test_action_pattern_alternatives_are_exact_or_prefix_only():
    matcher = _between(MONITOR, "internal static class DialogPolicyActionPattern", "internal sealed record DialogPolicyContext(")
    assert "pattern.Split('|')" in matcher and "one.Length != 0" in matcher
    assert "string.Equals(action, one, StringComparison.Ordinal)" in matcher
    assert MONITOR.count("DialogPolicyActionPattern.Matches(context.RequiredActiveAction,") == 2


def test_registered_in_catalogue_dispatch_and_mcp():
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text()
    actions = (PLUGIN / "ManagedActions.cs").read_text()
    for name in ("pcb.constraints.clearance.plan", "pcb.constraints.clearance.apply"):
        assert f'new("{name}"' in catalog and f'"{name}" => PcbConstraintRuleWrite.' in actions
        assert name in ACTIONS


def test_managed_document_resolver_uses_public_runtime_routes_and_reports_why_it_failed():
    # Live 26.12 (CMWRITE3): the CM server document from the client's module lists is a System.__ComObject and
    # ComWrappers.TryGetObject misses; the refusal must carry the wrapper type, the unwrap route and has_view.
    resolver = _between(SOURCE, "internal static (ConstraintsServerDocumentBase? Document, string Route) ManagedConstraintDocument(", "\n    }\n}")
    assert "server is ConstraintsServerDocumentBase direct" in resolver
    assert "ComWrappers.TryGetObject(unknown, out var managed)" in resolver
    assert "Marshal.Release(unknown)" in resolver
    assert "ManagedConstraintDocument(server)" in APPLY
    assert "unwrap, has_view" in APPLY
    assert "SetState_ConstraintManagerData" not in SOURCE
