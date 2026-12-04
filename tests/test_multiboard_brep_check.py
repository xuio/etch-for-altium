"""Source assertions for C3 multi-board validation 3.0.0, the etch-side BREP check and STEP parts.

Design rule: the etch-side native-BREP cross-board check is the primary verdict and
gates ``passed``; native MBA Check Collisions is an optional slow cross-check whose collisions also
fail ``passed``. The MBA engine is read and tagged, never switched. STEP parts are add-only.
"""
from pathlib import Path
import re

POC = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
ACTIONS = (POC / "MultiBoardAssemblyActions.cs").read_text()
BREP = (POC / "MultiBoardBrepCheck.cs").read_text()


def _member(source: str, start: str, end: str) -> str:
    return source[source.index(start):source.index(end, source.index(start))]


VALIDATE = _member(ACTIONS, "internal static object Validate(IClient client", "internal sealed record NativeCollision(")
APPLY = _member(ACTIONS, "internal static object Apply(IClient client", "private static (MBA.IMBA_ServerModule Module")
PLAN = _member(ACTIONS, "internal static object Plan(JsonElement parameters)", "internal static object Apply(IClient client")


def test_engine_is_read_tagged_and_guarded_before_any_native_work():
    engine = _member(ACTIONS, "internal static EngineInfo Engine(IClient client)", "private static object Part(")
    assert '"System.MBAEngine.UseOpenCascade"' in engine and "options.ReadBoolean(key)" in engine
    for source in (ACTIONS, BREP):
        assert "IInternalOptionsWriter" not in source and "WriteBoolean" not in source
    assert VALIDATE.index('"MBA_ENGINE_MISMATCH"') < VALIDATE.index("var context = Open(client, path);")
    assert '"opencascade" or "c3d"' in VALIDATE and '"unknown"' in engine
    assert 'schema = "org.etch.multiboard-mechanical-validation",\n            version = "3.0.0"' in VALIDATE
    assert '["engine"] = engine' in ACTIONS and "engine,\n" in VALIDATE
    assert '"etch-native-brep", engine.name' in VALIDATE and '"native-check-collisions", engine.name' in VALIDATE


def test_brep_check_is_primary_and_native_is_an_optional_cross_check():
    assert 'JsonFields.Bool(parameters, "native_cross_check", false)' in VALIDATE
    assert 'JsonFields.Bool(parameters, "cross_board_check", true)' in VALIDATE
    assert "var native = nativeCrossCheck ? ReOverlay.Require(o => o.MultiBoardAssembly, \"multiboard_assembly.native_collisions\").NativeCollisions(" in VALIDATE
    # passed needs a clean, frame-qualified etch run AND no unwaived native collision.
    assert 'var brepPassed = brep is null || (brepStatus == "ran" && brepUnwaived == 0 && errors.Count == 0);' in VALIDATE
    assert "var passed = brepPassed && nativeUnwaived == 0;" in VALIDATE
    # A native cross-part collision the etch check calls clear (or never examined) disqualifies the
    # etch frame; contact/unresolved verdicts are reported as not confirmed, never as agreement.
    assert 'brepStatus = "frame-unqualified";' in VALIDATE and '"MBA_OCC_FRAME_UNQUALIFIED"' in VALIDATE
    assert 'Verdict(n) is "clear" or "not-examined"' in VALIDATE
    assert "MultiBoardBrepCheck.PairKey(n.LeftKey, n.RightKey)" in VALIDATE and "native_agreement = agreement" in VALIDATE


def test_validate_is_read_only_and_starts_no_dialog_policy():
    for source in (VALIDATE, BREP):
        assert "ActionDialogPolicy" not in source
        assert "DoSafeFileSave" not in source and "SetModified(" not in source
        assert "PrjMbd" not in source
    assert '"MBA_INPUT_UNSAVED"' in VALIDATE and '"MBA_INPUT_UNSAVED"' in BREP
    assert VALIDATE.index("var mbaHash = Hash(path);") < VALIDATE.index("var context = Open(client, path);")
    assert 'if (Hash(path) != mbaHash)\n            throw new ApiException(500, "MBA_VALIDATE_MUTATED_FILE"' in VALIDATE
    assert '"MBA_VALIDATE_MUTATED_STATE"' in BREP and '"MBA_OCC_EXPORT_OPTIONS_CHANGED"' in BREP
    assert '"MBA_VALIDATE_DIRTIED_INPUT"' in BREP


def test_native_and_etch_findings_share_one_collision_id_shape():
    assert BREP.count("MultiBoardAssemblyActions.CollisionItemFor(") == 2
    assert "MultiBoardAssemblyActions.CollisionId(leftItem, rightItem)" in BREP
    item = _member(ACTIONS, "internal static object CollisionItemFor(", "internal static string CollisionId(")
    assert re.search(r"part_id = part,\s+component_id = component,\s+identity = ", item)


def test_g7b_recipe_transform_scope_and_fail_closed_classification():
    assert "transform.SetValues(m[0], m[4], m[8], m[12], m[1], m[5], m[9], m[13], m[2], m[6], m[10], m[14])" in BREP
    assert "m[3] != 0 || m[7] != 0 || m[11] != 0 || m[15] != 1" in BREP
    assert "ExportBoard3DModelToOCCDoc" in BREP and "sdk.Export3DStep(worldPath" in BREP
    # Component-local SaveModelToFileAsPart exports never match the world frame (first port, 2026-10-04).
    assert "SaveModelToFileAsPart(" not in BREP
    # World STEP bodies are the frame reference: a part's world assembly must coincide solid for
    # solid under the SDK matrix; a native label replaces a body only on a unique frame match.
    assert "placed.Select(solids => world.Match(solids, options.FrameToleranceMm))" in BREP
    # Assemblies are tried as stored (non-identity poses bake the placement) and under the SDK matrix;
    # only a fully coinciding one is resolved, and the one resolving every child wins.
    assert "foreach (var stored in identity ? [false] : new[] { true, false })" in BREP
    assert "Resolution? candidate = unmatched > 0 ? null : Resolve(" in BREP and "if (found is { Unresolved: 0 })" in BREP
    assert "r[12] = -(m[12] * r[0] + m[13] * r[4] + m[14] * r[8]);" in BREP
    # Identity by geometry (native label coincidence or PCB 3D-body XY bounds), never by STEP NAUO names;
    # a native label replaces the world body only on a unique coincidence.
    assert "var unique = nativeMatches.Length == 1 && name is not null" in BREP
    assert "sdk_components_without_body" in BREP and "claimed.Where(pair => pair.Value.Count > 1)" in BREP
    # The board label is chosen by the PCB outline and the world board Z range, exactly one, never by name.
    assert "boardSelected.Length != 1" in BREP and "GetState_BoardOutline(board)" in BREP and "worldBoards[0].MinZ" in BREP
    assert '"MBA_OCC_SCOPE_TOO_LARGE"' in BREP and BREP.index('"MBA_OCC_SCOPE_TOO_LARGE"') < BREP.index("Directory.CreateDirectory(scratch)")
    # Constituent-solid Booleans; overlap only from a Common with a solid, never from distance alone.
    assert 'var kind = common > 0 ? "overlap" : failures.Count > 0 || suspects.Count > 0 ? "unresolved"' in BREP
    # Numerically tiny Commons (box volume bound) are unresolved, never overlap or clear; operands are copies.
    assert "box.Volume <= SuspectCommonVolumeMm3 || box.Thickness <= SuspectCommonThicknessMm" in BREP and '"MBA_OCC_NUMERIC_SUSPECT"' in BREP
    assert BREP.count("IPCB3D_ShapeToolHelper.MakeCopy(kernel.Tool") == 2
    # MinDistance only when no Common decided the pair (overlap, failure and suspect outrank contact).
    assert "if (common == 0 && failures.Count == 0 && suspects.Count == 0)" in BREP
    assert '(d == 0 ? "contact" : "below-clearance")' in BREP
    assert '"MBA_OCC_GEOMETRY_UNSUPPORTED"' in BREP
    # Same-part pairs are never checked here (PCB DRC kind 24 owns intra-board).
    assert "for (var j = i + 1; j < parts.Length; j++)" in BREP
    assert "wrapper.CloseDocument" not in BREP and "NewDocument" not in BREP


def test_step_parts_are_add_only_hash_bound_preflighted_and_read_back():
    assert '"step_parts")' in PLAN and '"step_parts", "expected_plan_hash", "fault_after")' in APPLY
    assert 'step_parts = parameters.TryGetProperty("step_parts"' in APPLY
    assert APPLY.index("MultiBoardBrepCheck.StepPreflight(step.Path)") < APPLY.index("var backup = Backup(path);")
    assert "+ stepParts.Length;" in APPLY
    assert APPLY.index("sdk.AddSTEPPart(step.Path)") < APPLY.index("var expectedMates = MateContents(")
    assert "StepReadback(reopenedSdk" in APPLY and '"MBA_STEP_READBACK_MISMATCH"' in ACTIONS
    assert '"ENCLOSURE_STEP_HASH_MISMATCH"' in ACTIONS and '"ENCLOSURE_STEP_NOT_BREP"' in BREP
    assert "RemovePart" not in ACTIONS
    # STEP bodies are attributed like native Check Collisions (two `$BOARD$` components: the higher
    # one, 77551b0d…61df); any other component shape is a recorded error, never an exception.
    assert 'if (all.Length == 2 && all.All(c => c.GetName() == "$BOARD$"))' in BREP and "return all.Max(c => c.GetComponentId());" in BREP
    assert '"STEP part has no unique $BOARD$ SDK component"' in BREP
    # Plans without STEP parts keep their 2.0.0 shape and therefore their plan hash.
    assert 'if (stepParts.Length > 0)\n        {\n            // Additive' in PLAN


def test_waivers_accept_engine_and_source_provenance_only():
    waivers = _member(ACTIONS, "internal static object ApplyWaivers(JsonElement parameters)", "internal static object Plan(")
    assert '"threshold", "engine", "source");' in waivers
    assert "Waivers(path, parameters, mbaHash)" in VALIDATE


def test_apply_forced_fault_restores_bytes_and_cold_readback():
    assert '"expected_plan_hash", "fault_after");' in APPLY
    assert 'faultAfter is not (null or "save" or "readback")' in APPLY
    assert APPLY.index('if (faultAfter == "save")') > APPLY.index("context.ClientDocument.DoSafeFileSave(")
    assert APPLY.index('if (faultAfter == "readback")') > APPLY.index("StepReadback(reopenedSdk")
    # fault_after is never part of the plan hash.
    plan_params = APPLY[APPLY.index("var planParams"):APPLY.index("var planned")]
    assert "fault_after" not in plan_params
    rollback = APPLY[APPLY.index("catch (Exception error)"):]
    assert rollback.index("File.Copy(backup, path, true);") < rollback.index("coldAfter = ColdState(restoredSdk);")
    assert "if (coldAfter != coldBefore)" in rollback and "cold_readback_equal" in rollback


def test_contacts_are_reported_but_do_not_gate_passed():
    # Design rule: contact (distance 0) is a finding but not a failure; overlap,
    # unresolved (suspect Commons included), below-clearance and native collisions still fail.
    assert 'row["gating"] = !((string?)row["source"] == "etch-native-brep" && (string?)row["kind"] == "contact");' in VALIDATE
    assert '&& (bool)row["gating"]!);' in VALIDATE
    assert "unwaived_contact_count = contacts" in VALIDATE
    assert 'var brepPassed = brep is null || (brepStatus == "ran" && brepUnwaived == 0 && errors.Count == 0);' in VALIDATE
    assert '(d == 0 ? "contact" : "below-clearance")' in BREP
    assert 'failures.Count > 0 || suspects.Count > 0 ? "unresolved"' in BREP


def test_lower_bound_skip_is_a_rigid_frame_bound_with_correspondence_guard():
    assert "if (LowerBound(left, left.Solids[i], right, right.Solids[j]) > gap)" in BREP
    assert "Separation(l, Transform(right.Bounds, lm))" in BREP and "Separation(r, Transform(left.Bounds, rm))" in BREP
    # Local boxes are used only when every mapped local box encloses its world solid box.
    assert "var forward = Inverse(toLocal);" in BREP and "body.LocalBoundsQualified = true;" in BREP
