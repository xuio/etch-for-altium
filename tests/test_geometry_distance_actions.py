"""Source assertions for pcb.geometry.distance (GeometryDistanceActions.cs, C6 §3.4 / F3)."""
from pathlib import Path
import re

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (POC / "GeometryDistanceActions.cs").read_text()


def section(start: str, end: str) -> str:
    return SOURCE[SOURCE.index(start):SOURCE.index(end)]


def test_contract_params_and_error_codes():
    assert 'JsonFields.Only(parameters, "pcb.geometry.distance params", "path", "first", "second", "rule_check", "method", "full")' in SOURCE
    assert '"unique_id", "component", "pad", "locator"' in SOURCE
    assert 'JsonFields.Bool(parameters, "rule_check", false)' in SOURCE
    for code in ["DISTANCE_TARGET_AMBIGUOUS", "DISTANCE_TARGET_NOT_FOUND", "DISTANCE_TARGET_CHANGED",
                 "DISTANCE_SHAPE_UNSUPPORTED", "DISTANCE_LAYER_CONTEXT_UNPROVEN", "DISTANCE_LAYERS_DISJOINT", "DISTANCE_ASYMMETRIC",
                 "DISTANCE_NONPHYSICAL", "DISTANCE_MUTATED_FILE", "DISTANCE_LOCATOR_DOCUMENT_MISMATCH", "DISTANCE_SAME_OBJECT",
                 "DISTANCE_METHOD_INVALID"]:
        assert f'"{code}"' in SOURCE, code
    for field in ["first = a.Record", "second = b.Record", "layer = a.Record.layer", "authority = Authority", "distance_internal = forward",
                  "distance_nm =", "distance_mm =", "touching_or_overlapping = forward == 0", "center_distance_mm =", "bbox_gap_lower_bound_mm =",
                  "source_sha256 = sha", "rule,"]:
        assert field in SOURCE, field
    assert 'Authority = "IPCB_Board.PrimPrimDistance"' in SOURCE


def test_records_come_only_from_the_shared_object_record():
    assert "ObjectRecords.Pcb(" in SOURCE
    assert not re.search(r"new\s*\{\s*kind\s*=", SOURCE)
    # Locators are re-validated by the shared resolver (fingerprint compare), never re-implemented.
    assert "SelectionActions.ParseTargets(" in SOURCE and "SelectionActions.Resolve(" in SOURCE
    locator = section("private static Target ResolveLocator(", "// ---------------------------------------------------------------- gates")
    assert 'case "unchanged" when' in locator and 'case "changed":' in locator
    assert locator.index("DISTANCE_LOCATOR_DOCUMENT_MISMATCH") < locator.index("SelectionActions.Resolve(")


def test_locator_survives_reopen_through_the_geometry_key():
    # Track GUIDs regenerate on every open of an unchanged file: an identity miss (or a fingerprint_only locator)
    # falls back to a unique fingerprint match; GUID stays the fast path, a changed fingerprint never resolves.
    locator = section("private static Target ResolveLocator(", "private static Target ByGeometryKey(")
    assert 'case "missing" or "unverifiable":' in locator and "ByGeometryKey(" in locator
    assert locator.index("SelectionActions.Resolve(") < locator.index("ByGeometryKey(")
    assert "DISTANCE_TARGET_UNVERIFIABLE" not in SOURCE
    key = section("private static Target ByGeometryKey(", "// ---------------------------------------------------------------- gates")
    assert "BoardSweepCore.KeyMatches(candidates.Select(item => (item.record.kind, item.record.locator.fingerprint_sha256)).ToArray(), target.kind, key)" in key
    assert key.index('outcome == "not_found"') < key.index('outcome == "ambiguous"') < key.index('"locator_geometry_key"')
    assert '"DISTANCE_TARGET_AMBIGUOUS"' in key and '"DISTANCE_TARGET_NOT_FOUND"' in key and "eViolationObject" in key
    assert "resolved_by = new { first = a.Form, second = b.Form }" in SOURCE
    # The fingerprint the key relies on carries no GUID or unique id.
    records = (POC / "ObjectRecords.cs").read_text()
    fingerprint = next(line for line in records.splitlines() if "var fingerprint = CanonicalJson.Hash(new { kind, id, designator, pad," in line)
    assert "guid" not in fingerprint.lower() and "unique" not in fingerprint.lower()


def test_both_orders_and_cross_layer_value_never_returned():
    body = section("internal static object Distance(", "private static readonly string[] Proven")
    assert "board.PrimPrimDistance(a.Primitive, b.Primitive)" in body and "board.PrimPrimDistance(b.Primitive, a.Primitive)" in body
    # Layer gate runs before any distance call; the disproven cross-layer answer only ever fails.
    assert body.index("DISTANCE_LAYERS_DISJOINT") < body.index("PrimPrimDistance(a.Primitive")
    assert body.index("DISTANCE_ASYMMETRIC") < body.index("DISTANCE_NONPHYSICAL") < body.index("var rule = ruleCheck ? RuleCheck(")
    assert "forward == CrossLayerObservedValue" in body
    assert SOURCE.count("CrossLayerObservedValue") == 2


def test_shape_gate_is_the_f3_domain_only():
    shape = section("private static string Shape(Target target)", "private static void RequireSignalLayer(")
    assert '(int)AltiumEnum.Value<PCB.TShape>("eRounded")' in shape and "x != y" in shape and "GetState_HoleSize() != 0" in shape
    assert "eCircleShape" not in shape
    assert '"multilayer_pad"' in shape and "eV6_MultiLayer" in shape
    for reason in ['"dimension_child"', '"keepout"', '"polygon_child"', '"pad_not_round"', '"pad_has_hole"', '"pad_offset"']:
        assert reason in shape
    body = section("internal static object Distance(", "private static readonly string[] Proven")
    assert 'shapeA == "round-pad" && shapeB == "round-pad"' in body


def test_actual_check_is_gated_by_enabled_and_scope():
    # One shared gate (also used by pcb.collision.check); RuleCheck only projects its outcome.
    gate = section("internal static PairRuleGate GatedActualCheck(", "/// <summary>Dominant clearance rule for the pair through")
    assert "board.Internal_FindDominantRuleForObjectPair(a, b, (int)kind)" in gate
    assert "var applicable = enabled && inScope;" in gate
    assert SOURCE.count(".ActualCheck(") == 1 and SOURCE.count("raw.ActualCheck(") == 1
    assert gate.index("raw.CheckBinaryScope(") < gate.index("if (applicable)") < gate.index("raw.ActualCheck(")
    assert "ViolationCount(board) != before" in gate and "throw new ApiException(500, mutatedCode" in gate
    rule = section("private static object RuleCheck(", "private static int ViolationCount(")
    assert "GatedActualCheck(board, a.Primitive, b.Primitive, AltiumEnum.Value<PCB.TRuleKind>(\"eRule_Clearance\"), \"DISTANCE_RULE_CHECK_MUTATED\")" in rule
    assert "raw." not in rule and "same_net" in rule


def test_read_only_invariants():
    body = section("internal static object Distance(", "private static readonly string[] Proven")
    assert body.index("OpenDocument(") < body.index("var sha = guard.HashBefore;") and "Sha256(path)" not in body  # review-P #3
    assert "ActionDialogPolicy.Start(" not in body  # no expected dialog; the global monitor fails modals closed
    assert "SetModified" not in body and "RequireUnchanged" not in SOURCE
    assert body.index('ReadOnlyDocumentGuard.Begin(document, path, "pcb.geometry.distance"') < body.index("return guard.Seal(")
    # Every result (native, geometry, auto fallback) is sealed by the dispatcher; the helpers never see the guard.
    assert body.count("return guard.Seal(Native(") == 2 and body.count("return guard.Seal(Geometric(") == 2
    assert "ReadOnlyDocumentGuard guard" not in SOURCE
    assert "DoSafeFileSave" not in SOURCE and "CloseDocument" not in SOURCE
    assert set(re.findall(r"SetState_\w+", SOURCE)) == {"SetState_FilterAll"}
    assert "BeginModify" not in SOURCE and "PreProcess" not in SOURCE
