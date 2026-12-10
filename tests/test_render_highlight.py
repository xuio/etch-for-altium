"""Source assertions for render.document highlight / pcb_region_nm / camera (RenderHighlight.cs, C6 §3.3/§3.6)."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (POC / "RenderHighlight.cs").read_text(encoding="utf-8")
RENDER = (POC / "RenderActions.cs").read_text(encoding="utf-8")
QUERY = (POC / "QueryActions.cs").read_text(encoding="utf-8")


def _section(start: str, end: str, source: str = SOURCE) -> str:
    return source[source.index(start):source.index(end)]


def test_render_document_branches_out_after_validation_and_focus():
    assert "internal static partial class RenderActions" in RENDER and "internal static partial class RenderActions" in SOURCE
    document = _section("private static object RenderDocumentCore(", "internal static IReadOnlyList<SchDocCapture> CaptureSchDocSheets(", RENDER)
    style = (POC / "RenderStyle.cs").read_text(encoding="utf-8")
    assert '"highlight", "pcb_region_nm", "pcb_region_frame", "camera", "sch_region_mils", "projection", "drc");' in style
    assert "JsonFields.Only(" not in document[:200]
    framing = document.index("var framing = ReadFraming(")
    assert framing < document.index("ReadResourceBinding(") < document.index("WorkspaceActions.OpenShownDocument(")
    assert document.index("var modifiedBefore = ") < document.index("WorkspaceActions.OpenShownDocument(")
    assert document.index("var guard = guarded ? earlyGuard ?? BeginGuard(document) : null;") < document.index("RequireFocusedDocument(client, path);") \
        < document.index("return guard.Seal(RenderFramed(") < document.index("if (pcb && selected.Length > 0)")


def test_public_modes_never_expose_research_names():
    assert 'HighlightModes = ["filter", "dim", "dim-thicken", "graph-thicken", "net-color"]' in SOURCE
    for research in ('"mask"', '"dim-highlight"'):
        assert research not in SOURCE
    assert "mask" not in SOURCE.lower()
    read = _section("private static HighlightRequest ReadHighlight(", "private static CameraPose ReadCameraToken(")
    assert 'sch && mode != "filter"' in read and '"HIGHLIGHT_NET_REQUIRED"' in read and '"HIGHLIGHT_MODE_INVALID"' in read
    assert "QueryActions.RequireSchematicDialect(expression);" in read


def test_incompatible_requests_are_rejected_before_native_work():
    framing = _section("private static RenderFraming? ReadFraming(", "private static HighlightRequest ReadHighlight(")
    for code in ("HIGHLIGHT_SELECTION_CONFLICT", "RENDER_FRAMING_CONFLICT", "HIGHLIGHT_VIEW_UNSUPPORTED",
                 "RENDER_FRAMING_VIEW_UNSUPPORTED", "RENDER_FRAMING_DOCUMENT_UNSUPPORTED", "RENDER_REGION_INVALID"):
        assert f'"{code}"' in framing, code
    assert 'views[0] != "2d" || layers.Length > 0' in framing
    # Resource cache replay can never answer a highlight/camera request.
    assert '"resource_type"' in framing and '"resource_sha256"' in framing
    assert "NativeUnits.NanometersToCoord(" in framing


def test_camera_token_is_exact_no_fit_and_viewport_bound():
    token = _section("private static CameraPose ReadCameraToken(", "// ---------------------------------------------------------------- dispatch")
    assert '"RENDER_CAMERA_VIEWPORT_MISMATCH"' in token and "TryGetSingle(" in token
    apply = _section("private static void ApplyExactCamera(", "private static object CameraToken(")
    assert apply.index("SetState_Camera(") < apply.index("SetState_CameraUpVector(") < apply.index("ReadCameraPose(")
    assert '"RENDER_CAMERA_READBACK_MISMATCH"' in apply
    assert "Fit" not in apply.replace("framing", "")
    frame = _section("private static CameraPose FramePcb(", "private static void ApplyExactCamera(")
    camera_branch = frame[frame.index("framing.Camera is { } camera"):frame.index("else\n        {")]
    assert "ApplyExactCamera(graphical, camera);" in camera_branch and "Fit" not in camera_branch
    assert "ApplyBoundsFit2D(board, region[0], region[1], region[2], region[3], width, height);" in frame
    for field in ("look_at", "quaternion", "zoom", "up_vector", "width", "height", "region_nm"):
        assert f"{field} =" in SOURCE or f"        {field},\n" in SOURCE, field


def test_pcb_highlight_reapplies_exact_camera_and_proves_cleanup():
    pcb = _section("private static object RenderHighlightedPcb(", "private static void ClearPcbHighlights(")
    assert "IsExpressionValid(" in pcb and '"PCB_QUERY_INVALID"' in pcb
    assert "finally { QueryActions.RestorePcbSelection(objects, snapshot); }" in pcb
    assert pcb.index('"HIGHLIGHT_QUERY_EMPTY"') < pcb.index("new FullPcbDisplayScope(board)")
    # Normalise before the baseline: the cleanup clears every native highlight.
    assert pcb.index("ClearPcbHighlights(") < pcb.index('stem + "-baseline"')
    apply = pcb[pcb.index('stem + "-baseline"'):pcb.index('stem + "-highlight"')]
    assert "ApplyExactCamera(graphical, baselineFrame);" in apply
    for forbidden in ("ApplyBoundsFit2D", "ApplyDirectFit2D", "SetPcbView", "FramePcb"):
        assert forbidden not in apply, forbidden  # never refit after a highlight
    for method in ("eHighlight_Filter", "eHighlight_Dim", "eHighlight_Thicken", "eHighlight_Graph", "eLiveHighlightMode_High"):
        assert method in apply
    restore = pcb[pcb.index('stem + "-highlight"'):pcb.index('stem + "-restored"')]
    assert "SetState_Navigate_HighlightObjectListEx(new RT_Workspace.THighlightMethodSet(Array.Empty<RT_Workspace.THighlightMethod>()), true, false, true, true)" in restore
    for step in ('"net_state"', '"system_options"', '"selection"', '"update_view"', "SetState_UseNetColorForHighlight(useNetColor)"):
        assert step in restore, step
    assert '"HIGHLIGHT_CLEANUP_UNPROVEN"' in restore
    assert restore.rindex("ApplyExactCamera(graphical, baselineFrame);") > restore.index('"HIGHLIGHT_CLEANUP_UNPROVEN"')
    assert "RequireCleanupProven(baseline, restored);" in pcb[pcb.index('stem + "-restored"'):]


def test_cleanup_proof_compares_restored_with_baseline():
    proof = _section("private static void RequireCleanupProven(", "private static object HighlightBlock(")
    assert "baseline.sha256, restored.sha256" in proof and '"HIGHLIGHT_CLEANUP_UNPROVEN"' in proof
    block = _section("private static object HighlightBlock(", "private static object PixelDiff(")
    for field in ("match_count", "matched_ids", "truncated", "applied_methods", "baseline_sha256", "restored_sha256",
                  "cleanup_proven = true", "pixel_diff = PixelDiff(baseline.path, highlighted.path)"):
        assert field in block, field
    assert "HighlightIdLimit = 64" in SOURCE
    assert "PixelFormat.Format32bppArgb" in SOURCE  # 24-bit editor captures convert in LockBits


def test_schematic_filter_is_governed_and_restored_with_zoom_all():
    sch = _section("private static object RenderHighlightedSch(", "private static void ApplySchematicFilter(")
    assert "QueryActions.EvaluateSchematicQuery(results, request.Expression);" in sch
    assert sch.index("QueryActions.EvaluateSchematicQuery(") < sch.index('"HIGHLIGHT_QUERY_EMPTY"') < sch.index('stem + "-baseline"')
    # every schematic capture bypasses the render cache, after a settled layout and a whole-sheet fit
    assert sch.count(', true, "schdoc",\n') == 3 and sch.count("canvas_settle = SettleSchCanvas(client, sheet, panels)") == 3
    restore = sch[sch.index('stem + "-highlight"'):sch.index('stem + "-restored"')]
    assert "ZoomSchematic(sheet, false);" in restore and "RequireCleanupProven(" not in restore
    assert "RequireCleanupProven(baseline, restored);" in sch
    apply = _section("private static void ApplySchematicFilter(", "private static object[] SchematicRecords(")
    assert apply.index("ActionDialogPolicy.Start(") < apply.index("results.Expression = expression;") < apply.index("results.Refresh(true);")
    assert re.findall(r"new ActionDialogPolicy\.Allow\(([^)]*)\)", SOURCE) == ['QueryActions.ParserPromptAlias, "#32770", "X2", "Button", "Cancel"']
    assert re.findall(r"new SchFilterResultSet\((\w*)\)", SOURCE) == ["1", "1"]
    assert "{ Expression =" not in SOURCE


def test_read_only_guards_and_no_reverse_engineering():
    framed = _section("private static object RenderFramed(", "private static object FramedResult(")
    # sessionQ: shared ReadOnlyDocumentGuard (RenderActions.RenderDocument) replaces the flag-resetting RequireRenderReadOnly.
    assert "RequireRenderReadOnly" not in SOURCE and "SetModified" not in SOURCE and "SetModified" not in RENDER
    assert "guard" not in framed
    assert 'new ApiException(500, "RENDER_MUTATED_FILE", message, details)' in RENDER
    for forbidden in ("DoFileSave", "SaveDocument", "CloseDocument", "GetType().GetProperty(", "GetMethod(", "BindingFlags", "[OptionalRe(", "research."):
        assert forbidden not in SOURCE, forbidden
    # Refresh(true) lives only here; sch.query stays Refresh(false)-only.
    assert "Refresh(true)" not in QUERY
    assert "internal static void EvaluateSchematicQuery(SchFilterResultSet results, string expression) => Evaluate(results, expression);" in QUERY
    assert "internal static void RestorePcbSelection(" in QUERY


def test_region_fit_can_zoom_in_after_the_shared_fit():
    # Host 2026-10-04: ApplyBoundsFit2D only zooms out and ZoomOnRect is inert under the temporary viewport.
    source = (POC / "RenderHighlight.cs").read_text()
    region = source[source.index("if (framing.RegionInternal is { } region)"):source.index('framingMode = "pcb-region-fit";')]
    assert "ApplyBoundsFit2D(" in region and "ZoomRegionToFit(graphical, region, width, height);" in region
    helper = source[source.index("private static void ZoomRegionToFit("):]
    assert "current.Zoom * scale" in helper and "Math.Min(1" not in helper.split("}")[0]


def test_every_schdoc_render_runs_the_read_only_guard_and_reports_modified_documents():
    # SCH-RENDER-DIRTY (BENCH1-SHOTS2 jobs eacc3497/194cbea6/678a7155): the plain SchDoc sheet render (focus=document)
    # ran without the guard and left Top/MCU modified in memory. Every SchDoc render is now guarded (flag-only marks are
    # restored by ReadOnlyJobFlags when disk bytes and the in-memory fingerprint are unchanged) and the reply lists
    # documents_modified_after.
    body = RENDER[RENDER.index("var guarded = "):RENDER.index("internal static IReadOnlyList<SchDocCapture> CaptureSchDocSheets(")]
    assert "var guarded = sch || framing is not null || schRegion is not null;" in body
    assert "var modifiedBefore = guarded && " in body
    assert "var guard = guarded" in body
    assert body.index("var guard = guarded") < body.index("RequireFocusedDocument(client, path);")
    assert ".ReportingModifiedAfter();" in body and body.index("BeginGuard(loadedBefore)") < body.index("WorkspaceActions.OpenShownDocument(")
    guard = (POC / "ReadOnlyDocumentGuard.cs").read_text(encoding="utf-8")
    assert 'node["documents_modified_after"] = document.GetModified()' in guard
    assert "SetModified" not in body
