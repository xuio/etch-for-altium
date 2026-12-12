"""Source assertions for the C3 PCB collision port (PcbCollisionActions.cs; pcb.drc kind-24 pass,
pcb.collision.check, pcb.mechanical.validate collision findings, pcb.rules.apply collision mode)."""
from pathlib import Path
import re
from monorepo_files import require  # noqa: E402

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (POC / "PcbCollisionActions.cs").read_text()
PCB = (POC / "PcbActions.cs").read_text()
ADVANCED = (POC / "PcbAdvancedActions.cs").read_text()
RULES = (POC / "PcbRuleActions.cs").read_text()


def between(text: str, start: str, end: str) -> str:
    return text[text.index(start):text.index(end, text.index(start))]


PASS = between(SOURCE, "internal static (object Result, bool? Passed) CollisionPass(", "private static object CollisionViolation(")
CHECK = between(SOURCE, "internal static object Check(", "private static string[][]? DeclaredPairs(")
RUN_DRC = between(PCB, "internal static object RunDrc(", "private static object ViolationDetails(")


def test_pcb_drc_params_defaults_and_errors():
    assert 'JsonFields.Only(parameters, "pcb.drc params", "path", "report_path", "collision_check", "collision_max_violations", "collision_rule_policy", "enable_kinds")' in RUN_DRC
    assert 'JsonFields.Bool(parameters, "collision_check", true)' in RUN_DRC
    assert "PcbCollisionActions.DefaultCollisionMaxViolations" in RUN_DRC and "DefaultCollisionMaxViolations = 10000" in SOURCE
    assert '?? "as-authored"' in RUN_DRC and 'RulePolicies = ["as-authored", "enforce-body"]' in SOURCE
    for code in ["DRC_COLLISION_MAX_VIOLATIONS_INVALID", "DRC_COLLISION_RULE_POLICY_UNSUPPORTED"]:
        assert f'"{code}"' in RUN_DRC
    for code in ["DRC_OPTIONS_UNAVAILABLE", "DRC_OPTIONS_RESTORE_FAILED", "DRC_COLLISION_CONFIGURATION_NOT_ADOPTED", "DRC_COLLISION_EXECUTION_FAILED",
                 "DRC_COLLISION_REPORT_MISMATCH", "DRC_COLLISION_RULE_UID_AMBIGUOUS", "MISSING_NATIVE_COMPONENT_CLEARANCE_RULE", "NATIVE_COMPONENT_CLEARANCE_RULES_DISABLED"]:
        assert f'"{code}"' in SOURCE, code
    # The collision report is always text so its count can be compared with the typed objects.
    assert '+ "-collision.txt"' in RUN_DRC and 'AltiumEnum.Value<PCB.TDRCReportFileFormat>("eDRC_Text")' in PASS


def test_pcb_drc_result_shape_and_ordering():
    for field in ["drc_passed = passed && collisionPassed != false", "native_pass_result = passed", "main_pass = new", "checked_kinds = mainKinds", "board_batch_rule_kinds = census.batch_rule_kinds", "enabled_kinds = enableAdded",
                  "batch_rule_kinds_after = batchKindsAfter",
                  "component_clearance_in_batch =", "truncated = violations.Length >= effectiveMax", "options_census = census", "collision,"]:
        assert field in RUN_DRC, field
    # prior markers cleared (remove-only, REMOVE-RESET2D) → census → collision pass → main pass (its markers stay for design.show); the passes are
    # local functions, called in that order (a main pass that covered kind 24 replaces the separate pass, see
    # test_etch_pipe.py; its fallback clears again and runs both in the same order).
    order = [RUN_DRC.index("clearedPriorViolationCount = ClearTransientViolations(path);"), RUN_DRC.index("PcbCollisionActions.Census(PcbCollisionActions.Options(board))"),
             RUN_DRC.index("PcbCollisionActions.CollisionPass("), RUN_DRC.index("PCB.IPCB_BoardHelper.RunBatchDesignRuleCheck(board, report, format")]
    assert order == sorted(order)
    calls = [RUN_DRC.index("PcbCollisionActions.Census(PcbCollisionActions.Options(board))"), RUN_DRC.index("if (collisionCheck && !mainPassMayCover)\n            RunCollisionPass();"),
             RUN_DRC.index("var (passed, violationObjects) = RunMainPass();")]
    assert calls == sorted(calls)
    assert "DRC_POLYGON_STATE_REQUIRES_OPERATOR_DECISION" in RUN_DRC[:order[0]]
    # A failing collision pass still restores the document's clean flag.
    assert "catch\n            {\n                if (!initiallyModified)\n                    document.SetModified(false);\n                throw;" in RUN_DRC


ENABLE = between(PCB, "private static string[] ParseEnableKinds(", "private static object ViolationDetails(")
MAIN = between(RUN_DRC, "(bool Passed, PCB.IPCB_Primitive[] Violations) RunMainPass()", "/// <summary>Sets the board's DRC violation limit")


def test_pcb_drc_enable_kinds_is_transient_typed_and_restored():
    # Names come from the pcb.rules.apply kind map (canonical spelling); unknown kinds and kind 24 are refused.
    assert "PcbRuleActions.Kinds.Keys.FirstOrDefault(key => key.Equals(name, StringComparison.OrdinalIgnoreCase))" in ENABLE
    for code in ["DRC_ENABLE_KINDS_INVALID", "RULE_KIND_UNSUPPORTED", "DRC_ENABLE_KIND_COLLISION_PASS"]:
        assert f'"{code}"' in ENABLE, code
    assert "valid_values = PcbRuleActions.Kinds.Keys.Order(StringComparer.Ordinal).ToArray()" in ENABLE
    assert 'canonical == "component-clearance"' in ENABLE
    # Only kinds missing from the board's set are added; the main pass checks the union.
    assert ".Distinct().Except(census.batch_rule_kinds).Order().ToArray()" in RUN_DRC
    assert "var mainKinds = census.batch_rule_kinds.Concat(enableAdded).Order().ToArray();" in RUN_DRC
    # Typed write inside PreProcess/PostProcess with readback; set before the main pass, restored after it (and best effort on failure).
    setter = between(PCB, "private static void SetBatchRuleKinds(", "private static object ViolationDetails(")
    assert "server.PreProcess();" in setter and "finally { server.PostProcess(); }" in setter
    assert "options.SetState_RuleSetToCheck(ref set);" in setter and "PcbCollisionActions.Census(options).batch_rule_kinds" in setter
    adopt = MAIN.index('SetBatchRuleKinds(options!, mainKinds, "DRC_ENABLE_KINDS_NOT_ADOPTED");')
    run = MAIN.index("RunBatchDesignRuleCheck(board, report, format")
    best_effort = MAIN.index("try { SetBatchRuleKinds(options!, census.batch_rule_kinds, null); } catch (ApiException) { }")
    restore = MAIN.index('SetBatchRuleKinds(options!, census.batch_rule_kinds, "DRC_ENABLE_KINDS_NOT_RESTORED");')
    assert adopt < run < best_effort < restore
    assert restore < MAIN.index("if (!File.Exists(report))")
    # No save: the PcbDoc hash guard still applies, and the set is read again for the result.
    assert "document.DoSafeFileSave" not in RUN_DRC and '"DRC_MUTATED_NATIVE_FILE"' in RUN_DRC
    assert "var batchKindsAfter = PcbCollisionActions.Census(PcbCollisionActions.Options(board)).batch_rule_kinds;" in RUN_DRC


def test_collision_pass_is_kind24_in_memory_with_adoption_and_count_guards():
    assert 'new RT_PCB.TRuleSet([AltiumEnum.Value<RT_PCB.TRuleKind>("eRule_ComponentClearance")])' in PASS and "SetState_RuleSetToCheck(ref kinds)" in PASS
    for setter in ["SetState_MaxViolationCount(maxViolations)", "SetState_DoMakeDRCFile(true)", "SetState_DoMakeDRCErrorList(true)",
                   "SetState_CheckExternalNetList(false)", "SetState_IncludePCBHealth(false)"]:
        assert setter in PASS, setter
    run = PASS.index("RunBatchDesignRuleCheck(")
    assert PASS.index("server.PostProcess()") < PASS.index("var adopted = Census(options);") < PASS.index("DRC_COLLISION_CONFIGURATION_NOT_ADOPTED") < run
    assert "File.Delete(report)" in PASS[:run]
    # Identities are consumed before any clear, then the report count must equal the typed objects.
    consume = PASS.index("CollisionViolation(board, value, path, documentSha256)")
    assert run < consume < PASS.index("DRC_COLLISION_REPORT_MISMATCH")
    assert "report_warning_count = summary.Warnings" in PASS
    # Restore (rules by UID, then options) and re-read before this pass clears its own markers.
    final = PASS[PASS.rindex("finally\n        {"):]
    assert final.index("Restore(options, census)") < final.index("DRC_OPTIONS_RESTORE_FAILED") < final.index("PcbActions.ClearTransientViolations(path)")
    assert "Same(restored, census)" in final and "CanonicalJson.Hash(restoredRules) != CanonicalJson.Hash(ruleStates)" in final


def test_rules_change_only_under_enforce_body_and_are_never_created_or_saved():
    configure = between(PASS, "server.PreProcess();\n            try\n            {", "finally { server.PostProcess(); }")
    rule_setters = ["SetState_DRCEnabled(true)", 'SetState_CollisionCheckMode(AltiumEnum.Value<RT_PCB.TComponentCollisionCheckMode>("eComponentBodyCheck"))',
                    "SetState_CheckComponentBoundary(false)", "SetState_DoNotCheckWithout3DBody(false)"]
    guarded = between(configure, "if (enforce)", "var kinds = new RT_PCB.TRuleSet(")
    for setter in rule_setters:
        assert setter in guarded and configure.count(setter) == 1, setter
    # Never gaps/scopes, never a rule factory, save, close, dialog policy or research action.
    for forbidden in ["SetState_Gap(", "SetState_HorizontalGap(", "SetState_VerticalGap(", "SetState_Scope", "PCBRuleFactory", "AddPCBObject", "DoSafeFileSave",
                      "CloseDocument", "ActionDialogPolicy", "research.", "SetState_MaxViolationCount(10000)"]:
        assert forbidden not in SOURCE, forbidden
    assert "Restore(options, census)" in PASS and "ruleStates.Single(state => state.unique_id ==" in PASS


def test_collision_check_contract_and_shared_gate():
    assert 'JsonFields.Only(parameters, "pcb.collision.check params", "path", "pairs", "scope", "max_pairs", "artifact_path", "include_free_bodies")' in CHECK
    for code in ["COLLISION_DOCUMENT_KIND_UNSUPPORTED", "COLLISION_SCOPE_UNSUPPORTED", "COLLISION_MAX_PAIRS_INVALID", "COLLISION_DOMINANT_RULE_MISSING",
                 "COLLISION_SAME_COMPONENT", "COLLISION_SCOPE_TOO_LARGE", "COLLISION_MUTATED_FILE"]:
        assert f'"{code}"' in SOURCE, code
    for code in ["COLLISION_COMPONENT_NOT_FOUND", "COLLISION_COMPONENT_AMBIGUOUS", "COLLISION_PAIRS_INVALID"]:
        assert f'"{code}"' in SOURCE, code
    # One dominant-rule policy, shared with pcb.geometry.distance; no second ActualCheck site.
    assert 'GeometryDistanceActions.GatedActualCheck(board, a.Component, b.Component, AltiumEnum.Value<PCB.TRuleKind>("eRule_ComponentClearance"), "COLLISION_CHECK_MUTATED")' in CHECK
    assert ".ActualCheck(" not in SOURCE and ".CheckBinaryScope(" not in SOURCE and ".Internal_FindDominantRuleForObjectPair(" not in SOURCE
    # Pruning happens before any native check and over-large scopes fail instead of returning partial verdicts.
    assert CHECK.index("COLLISION_SCOPE_TOO_LARGE") < CHECK.index("GatedActualCheck(")
    for field in ['verdict = colliding > 0 ? "collision" : missingRule > 0 ? "incomplete" : "clear"', "candidate_count = candidates.Count",
                  "aabb_pruned_count =", "points_nm =", "penetration_mm = (double?)null", "InspectionArtifacts.Complete(parameters, guard.Seal(result))"]:
        assert field in SOURCE, field


def test_collision_check_records_and_read_only_invariants():
    assert "first = ObjectRecords.Pcb(board, a.Component, path, sha)" in CHECK and "second = ObjectRecords.Pcb(board, b.Component, path, sha)" in CHECK
    assert "ObjectRecords.Pcb(board, first, path, sha)" in SOURCE
    assert not re.search(r"new\s*\{\s*kind\s*=", SOURCE)
    # review-P #3: the guard's pre-read hash is the source hash (one full-file hash per call)
    assert CHECK.index("AutomationModule.LeaseDocumentPaths([path]);") < CHECK.index("OpenDocument(") < CHECK.index("var sha = guard.HashBefore;")
    assert "Sha256(path)" not in CHECK
    assert "SetModified" not in CHECK and "RequireUnchanged" not in SOURCE
    assert 'ReadOnlyDocumentGuard.Begin(document, path, "pcb.collision.check"' in CHECK
    assert "InspectionArtifacts.Complete(parameters, guard.Seal(result))" in CHECK
    assert "PreProcess" not in CHECK and "SetState_" not in CHECK
    # Points are proven only on the ActualCheck return path; a failed cast is reported, not guessed.
    assert "(RT_PCB.IPCB_ComponentClearanceViolation)found" in SOURCE and 'unavailable = ["points"]' in SOURCE


def test_mechanical_validate_takes_collision_authority_from_the_drc_pass():
    body = between(ADVANCED, "internal static object ValidateMechanical(", "private static string Required(")
    for code in ["NATIVE_COLLISION_KIND_NOT_CHECKED", "NATIVE_COMPONENT_COLLISION", "NATIVE_COLLISION_TRUNCATED", "MISSING_NATIVE_COMPONENT_CLEARANCE_RULE"]:
        assert f'"{code}"' in body, code
    assert 'TryGetProperty("collision", out var collisionValue)' in body and 'TryGetProperty("kind_checked", out var kindValue)' in body
    assert "collision_authority = kindChecked" in body


def test_rules_apply_collision_mode_is_named_and_flags_round_trip():
    case = between(RULES, 'case "component-clearance":', "break;")
    assert "RequireCollisionMode(p, RequiredString(spec, \"name\"))" in case
    assert 'SetState_CollisionCheckMode(AltiumEnum.Value<RT_PCB.TComponentCollisionCheckMode>("eComponentBodyCheck"))' in case
    assert 'Int(p, "collision_mode"' not in RULES
    for setter in ['SetState_HorizontalGap(Coord(p, "horizontal_gap_nm"))', 'SetState_CheckComponentBoundary(Bool(p, "check_component_boundary", false))',
                   'SetState_DoNotCheckWithout3DBody(Bool(p, "do_not_check_without_3d_body", false))']:
        assert setter in case, setter
    assert '"component-clearance" => ["gap_nm", "vertical_gap_nm", "horizontal_gap_nm", "collision_mode", "check_component_boundary", "do_not_check_without_3d_body", "show_distances"]' in RULES
    assert '"eRule_ComponentClearance" => ComponentClearanceProperties(value),' in RULES
    assert '"RULE_COLLISION_MODE_UNSUPPORTED"' in RULES and "mode.ValueKind != JsonValueKind.String" in RULES
    # Rejected before the document is opened (pre-native).
    apply = between(RULES, "internal static object Apply(", "internal static void Configure(")
    assert apply.index("RequireCollisionMode(") < apply.index("IClientHelper.GetDocumentByPath(client, path)")
    mirror = (ROOT / "src/etch_for_altium/pcb_mirror.py").read_text()
    assert '"eRule_ComponentClearance": {"gap_nm", "vertical_gap_nm", "horizontal_gap_nm", "collision_mode", "check_component_boundary", "do_not_check_without_3d_body", "show_distances"}' in mirror
    for script in ["test-managed-mechanical-validation.ps1", "test-managed-rule-matrix.ps1"]:
        text = require(ROOT / "windows" / script).read_text()
        assert "collision_mode='component-body'" in text and "collision_mode=3" not in text
