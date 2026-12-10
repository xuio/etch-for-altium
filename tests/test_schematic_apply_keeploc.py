"""schematic.apply component `update` keeps every field it does not name (APPLY-KEEPLOC).

Regressions: Bench1 R9 (SHEET-COSMETICS2) - an update without at_internal re-placed the part at (0,0) and dropped its
designator offset, which split SWCLK into 4 nets; SCHMIRROR-LIVE - an explicit designator offset kept
Autoposition true, so a later native rotate/mirror moved the text to Altium's automatic spot; and an update had to
repeat library_path (FIELD_REQUIRED) even when the part already existed. The merge rules themselves run in
SchematicDirectivePlanTests (keeploc_* cases); these checks pin how SchematicActions.cs uses them.
"""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "SchematicActions.cs").read_text(encoding="utf-8")


def _body(start: str, end: str) -> str:
    return SOURCE[SOURCE.index(start):SOURCE.index(end, SOURCE.index(start))]


APPLY_OPERATION = _body("private static object ApplyOperation(", "private static void FinalizeHarness(")


def test_component_update_merges_existing_state_before_unregister():
    merge = APPLY_OPERATION.index("SchematicComponentUpdate.Merge(")
    assert merge < APPLY_OPERATION.index("schematic.UnRegisterSchObjectFromContainer(existing)")
    # A part named without its library is re-copied from itself, so footprints/parameters survive too.
    assert "SchematicComponentUpdate.FromLibrary(" in APPLY_OPERATION
    assert "Replicate(existing)" in APPLY_OPERATION


def test_component_is_always_placed_after_registration():
    # Merged properties always carry at_internal; the transform/move/text step must not depend on the caller.
    assert 'operation.Kind == "component" && operation.Properties.TryGetProperty("at_internal", out var at)' not in APPLY_OPERATION
    assert "ApplyComponentTransform((SCH.ISch_Component)primitive, operation.Properties)" in APPLY_OPERATION


def test_readback_checks_the_merged_operation():
    apply = _body("internal static object Apply(IClient client", "private static void PreflightComponentLibraries(")
    assert "out var effective" in apply
    assert apply.index("request = request with { Operations = [.. effectiveOperations] }") < apply.index('phase = "validate-readback"')


def test_explicit_text_offset_sets_autoposition():
    text = _body("private static void ApplyAttachedText(", "private static object RectangleDetail(")
    assert "SetState_Autoposition(SchematicComponentUpdate.Autoposition(spec))" in text
    assert text.index("SetState_Autoposition") < text.index("graphical.SetState_Location(")


def test_update_does_not_require_library_path():
    validate = _body("private static void ValidateProperties(", "private static Request Parse(")
    assert "bool update" in validate
    preflight = _body("private static void PreflightComponentLibraries(", "private static object ApplyOperation(")
    assert 'TryGetProperty("library_path", out _)' in preflight
    matches = _body("private static bool SchematicPrimitiveMatches(", "private static SCH.ISch_Component LibraryComponent(")
    assert "SchematicComponentUpdate.FromLibrary(properties)" in matches


def test_transform_starts_from_the_canonical_frame():
    transform = _body("private static void ApplyComponentTransform(", "private static void AssertPinsInsideOwnerBounds(")
    # A re-copied placed part may already be rotated/mirrored: return to rot 0 unmirrored, then the proven order.
    # The steps come from the Altium-free plan (covered by the keeploc_transform_plan_* core cases); each Mirror
    # call is checked against the state it must leave, so an already mirrored part really un-mirrors or fails closed.
    assert "SchematicComponentUpdate.TransformPlan(currentRotation, component.GetState_IsMirrored()" in transform
    assert transform.index("SCH.ISch_GraphicalObjectHelper.Mirror(graphical, axis);") < transform.index(
        "if (component.GetState_IsMirrored() != step.MirroredAfter)")


def test_worker_and_core_tests_compile_the_core():
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    tests = (ROOT / "native/managed-plugin/tools/SchematicDirectivePlanTests/SchematicDirectivePlanTests.csproj").read_text(encoding="utf-8")
    assert "SchematicComponentUpdate.cs" in worker and "SchematicComponentUpdate.cs" in tests


def test_update_keeps_text_justification():
    # KEEPLOC-JUST (KEEPLOC-LIVE K3): the placed justification is read with the kept state, written back after
    # the transform (ApplyAttachedText runs in FinalizeComponent, after ApplyComponentTransform), validated as the
    # native TTextJustification index and checked by the post-save readback. Merge rules: keepjust_* core cases.
    placed = _body("private static SchematicComponentUpdate.Existing PlacedComponent(", "private static void FinalizeComponent(")
    assert "GetState_Justification(parameter)" in placed
    text = _body("private static void ApplyAttachedText(", "private static object RectangleDetail(")
    assert "SchematicComponentUpdate.Justification(spec, name) is int justification" in text
    assert text.index("SetState_Justification(") < text.index('!spec.TryGetProperty("offset_internal", out var offset)')
    validate = _body("private static void ValidateAttachedTextProperties(", "private static DXP.Point Point(")
    assert '"justification"' in validate and "SchematicComponentUpdate.Justification(value, name)" in validate
    matches = _body("private static bool SchematicPrimitiveMatches(", "private static SCH.ISch_Component LibraryComponent(")
    assert "SchematicComponentUpdate.JustificationMatches(properties, specific)" in matches
