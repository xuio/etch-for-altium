"""Source assertions for design.show (ShowActions.cs)."""
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (POC / "ShowActions.cs").read_text()


def _section(start: str, end: str) -> str:
    return SOURCE[SOURCE.index(start):SOURCE.index(end)]


def test_shows_without_hiding_through_the_foreground_lease_helper():
    calls = re.findall(r"OpenShownDocument\([^;]*;", SOURCE)
    assert calls == ['OpenShownDocument(client, library?.ToUpperInvariant() ?? (wiring ? ShowTargetKinds.WiringNativeKind : isPcb ? "PCB" : "SCH"), path, hideOthers: false);']
    assert "WorkspaceActions.RequireCurrentView(client, path);" in SOURCE
    assert "AutomationModule.LeaseDocumentPaths([path]);" in SOURCE
    # Never a direct show (that bypasses ForegroundLease), never synthesized input or focus stealing.
    for forbidden in ("IClientHelper.ShowDocument", "SetForegroundWindow", "SendKeys", "keybd_event", "mouse_event", "SendInput"):
        assert forbidden not in SOURCE, forbidden


def test_never_runs_drc_renders_profiles_or_research_routes():
    code = "\n".join(line for line in SOURCE.splitlines() if not line.strip().startswith("//"))
    for forbidden in ("RunDrc(", "RunBatchDesignRuleCheck", "ApplyPcbRenderProfile(", "ActionDialogPolicy.Start", "research.",
                      "SaveDocument", "DoSafeFileSave", "CloseDocument", "BindingFlags", "GetMethod("):
        assert forbidden not in code, forbidden


def test_unopened_document_must_be_retained_or_the_lifecycle_closes_it():
    assert '"SHOW_DOCUMENT_NOT_OPEN"' in SOURCE
    assert '"retain_document_path"' in SOURCE
    # The lifecycle honours retain_document_path for every action, so it may only name this document.
    show = _section("internal static object Show(", "// ---------------------------------------------------------------- PCB")
    assert show.index('"SHOW_RETAIN_PATH_MISMATCH"') < show.index("var openedByAction")
    assert "if (openedByAction && retain is null)" in show


def test_result_is_one_flat_envelope():
    show = _section("internal static object Show(", "// ---------------------------------------------------------------- PCB")
    assert "show = result" not in show
    assert "merged[name] = value;" in show and "return merged;" in show


def test_read_only_guards_hash_and_modified_flag():
    show = _section("internal static object Show(", "// ---------------------------------------------------------------- PCB")
    assert show.index("var sha = Hash(path);") < show.index("OpenShownDocument(")
    # ReadOnlyDocumentGuard (RO-GUARD-2): begins after show + RequireCurrentView, verifies before the envelope is built,
    # never resets the flag; bytes -> SHOW_MUTATED_FILE, flag -> SHOW_MODIFIED_DOCUMENT.
    assert "SetModified" not in show
    assert show.index("RequireCurrentView(client, path);") < show.index("ReadOnlyDocumentGuard.Begin(document, path, ") < show.index("guard.Verify()") < show.index("var merged =")
    assert 'new ApiException(500, "SHOW_MUTATED_FILE", message, details)' in show
    assert 'new ApiException(500, "SHOW_MODIFIED_DOCUMENT", message, details)' in show
    assert "read_only_unchanged = unchanged" in show


def test_pcb_2d_normalisation_is_a_copy_without_render_profile():
    ensure = _section("private static void EnsurePcb2D(", "private sealed record Framed(")
    assert "if (!graphical.Is3D())\n            return;" in ensure
    assert ensure.count("native.PrepareTo2D(") == 2 and ensure.count("graphical.SetIs3D(false);") == 2
    assert 'NativeProcessPolicy.Dispatch(client, "PCB:SwitchTo2D"' in ensure
    assert "api.SetPrefAnimationSpeed(0);" in ensure and "finally { api.SetPrefAnimationSpeed(previousSpeed); }" in ensure
    assert '"PCB_SHOW_REQUIRES_2D"' in ensure


def test_framing_min_span_margin_zoomonrect_and_one_retry():
    frame = _section("private static Framed? Frame(", "private static object Camera(")
    assert "NativeUnits.NanometersToCoord(2_000_000)" in frame
    assert "native.ZoomOnRect(" in frame and ", false, false);" in frame
    assert frame.index("ZoomOnRect(") < frame.index("Application.DoEvents()") < frame.index("PCBLocationToClient(cx, cy")
    assert "GraphicalViewForm_ClientWidth()" in frame and "GraphicalViewForm_ClientHeight()" in frame
    assert "Frame(native, bounds, 65) ?? Frame(native, bounds, 130)" in SOURCE
    assert '"SHOW_TARGET_NOT_VISIBLE"' in SOURCE
    # Live targets frame their selection rectangle (B10).
    union = _section("private static int[] Union(IEnumerable<PCB.IPCB_Primitive> values)", "private static int[] Union(IEnumerable<int[]> values)")
    assert "BoundingRectangleForSelection" in union


def test_selection_is_cleared_then_targets_selected():
    pcb = _section("private static object ShowPcb(", "private static Plan NetPlan(")
    assert pcb.index("value.SetState_Selected(selected.Contains(value));") < pcb.index("Frame(native, bounds, 65)")
    sch = _section("private static object ShowSch(", "private static double[] SchUnion(")
    assert sch.index("value.SetState_Selection(false);") < sch.index("value.SetState_Selection(true);") < sch.index("Zoom_Selected()")
    assert "document.GraphicallyInvalidate();" in sch


def test_drc_stale_fallback_compares_the_rectangle_pcb_drc_stored():
    same = _section("private static bool SameBounds(", "private static List<ObjectRecords.Record> Records(")
    # pcb.drc writes bounds_mm from BoundingRectangle; comparing ForSelection would flag every row stale.
    assert "PCB.IPCB_PrimitiveHelper.BoundingRectangle(value)" in same and "ForSelection" not in same
    plan = _section("private static Plan ViolationPlan(", "private static (PCB.IPCB_Primitive? Match, string Status) ResolveViolationPrimitive(")
    assert '(match, status) = (null, "moved")' in plan
    assert 'new Plan("bounds-only", false, null, [], [], frame, stale, detail)' in plan
    assert '"fallback_bounds_mm"' in plan and '"SHOW_TARGET_NOT_FOUND"' in plan
    resolve = _section("private static (PCB.IPCB_Primitive? Match, string Status) ResolveViolationPrimitive(", "private static Plan PcbLocatorPlan(")
    for status in ('"resolved"', '"missing"', '"ambiguous"', '"no_identity"'):
        assert status in resolve


def test_locator_targets_follow_object_record_identities():
    pcb = _section("private static Plan PcbLocatorPlan(", "private static void EnsurePcb2D(")
    for identity in ('case "unique_id":', 'case "fingerprint":', 'case "guid":', 'case "dimension_parent":', 'case "fingerprint_only":'):
        assert identity in pcb
    assert "eDimensionObject" in pcb and 'strategy = "owner";' in pcb
    assert '"SHOW_LOCATOR_FINGERPRINT_ONLY"' in pcb and 'new Plan("bounds-only"' in pcb
    assert "ObjectRecords.Pcb(board, target1[0], path, sha)" in pcb and "fingerprint_matches" in pcb
    assert '"SHOW_LOCATOR_DOCUMENT_MISMATCH"' in SOURCE


def test_objects_are_returned_as_shared_object_records_in_mm():
    assert "ObjectRecords.PcbObjects(board)" in SOURCE and "ObjectRecords.SchObjects(document, owners)" in SOURCE
    assert "ObjectRecords.Pcb(board, value, path, sha)" in SOURCE and "ObjectRecords.Sch(value," in SOURCE
    assert "bounds_nm" not in SOURCE and "location_nm" not in SOURCE
    assert 'location_mm = new[] { NativeUnits.CoordToMillimeters(location.X), NativeUnits.CoordToMillimeters(location.Y) }' in SOURCE
    assert "pin_selected_directly = false" in SOURCE


def test_documented_in_managed_api():
    doc = (ROOT / "docs/MANAGED-API.md").read_text()
    section = doc[doc.index("### Show an object (`design.show`)"):doc.index("### Uniform declared moves")]
    for token in ("hideOthers:false", "SHOW_TARGET_NOT_VISIBLE", "bounds-only", "SHOW_DOCUMENT_NOT_OPEN", "DRC is never run"):
        assert token in section, token
