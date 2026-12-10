"""Draftsman drawings through the typed, metadata-public Draftsman model (DraftsmanDrawingActions.cs) and the
Altium-free drawing planner (DraftsmanDrawingCore.cs)."""
from __future__ import annotations

import pytest

from pathlib import Path

from providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "native/managed-plugin"
ACTIONS = (NATIVE / "src/Etch.Plugin/DraftsmanDrawingActions.cs").read_text()

SPEC = {"schema": "org.etch.draftsman-drawing", "version": "1.0.0", "pages": [
    {"items": [{"kind": "assembly-view", "side": "Top", "at_mm": [40, 150.00049]},
               {"kind": "bom", "side": "all"},
               {"kind": "note", "lines": ["NOTES", "1. IPC-A-610 class 2."]}, {"kind": "drill-table"}]},
    {"items": [{"kind": "fabrication-view", "side": "bottom"}]}]}

OBSERVED = {"source_pcb": "C:\\work\\Board.PcbDoc", "pages": [
    {"index": 1, "items": [
        {"id": 3, "kind": "assembly-view", "side": "top", "at_mm": [40.0, 150.0], "size_mm": [50.0, 40.0]},
        {"id": 4, "kind": "bom", "side": "all", "at_mm": [10.0, 10.0], "size_mm": [80.0, 30.0]},
        {"id": 5, "kind": "note", "at_mm": [200.0, 20.0], "size_mm": [60.0, 20.0], "lines": ["NOTES", "1. IPC-A-610 class 2."]},
        {"id": 6, "kind": "other:Text", "at_mm": [0.0, 0.0], "size_mm": [1.0, 1.0]}]},
    {"index": 2, "items": [
        {"id": 7, "kind": "fabrication-view", "side": "top", "at_mm": [60.0, 150.0], "size_mm": [50.0, 40.0]}]}]}


def _plan(**case):
    return run_json("draftsman-drawing-plan", [case])[0]


def test_new_document_plans_creation_binding_pages_and_items():
    plan = _plan(desired=SPEC, project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
    ops = [(op["op"], op.get("page"), op.get("kind")) for op in plan["operations"]]
    assert ops == [("create_document", None, None), ("bind_source", None, None), ("add_page", 1, None),
                   ("add_page", 2, None), ("add_item", 1, "assembly-view"), ("add_item", 1, "bom"),
                   ("add_item", 1, "note"), ("add_item", 1, "drill-table"), ("add_item", 2, "fabrication-view")]
    assert plan["operations"][4]["side"] == "top" and plan["operations"][4]["at_mm"] == [40.0, 150.0]
    assert plan["native_sha256"] is None and plan["content_hash"].startswith("sha256:")
    assert plan["summary"] == {"operation_count": 9, "creates": 8, "updates": 1}


def test_converged_items_plan_nothing_and_unnamed_items_stay():
    first = {"items": [item for item in SPEC["pages"][0]["items"] if item["kind"] != "drill-table"]}
    spec = {**SPEC, "pages": [first, {"items": [{"kind": "fabrication-view", "side": "top"}]}]}
    plan = _plan(desired=spec, observed=OBSERVED, native_sha256="sha256:" + "0" * 64, pcb_path="C:\\work\\Board.PcbDoc")
    assert plan["operations"] == []


def test_changed_fields_become_updates_matched_by_kind_and_occurrence():
    plan = _plan(desired=SPEC, observed=OBSERVED, native_sha256="sha256:" + "0" * 64)
    assert plan["operations"] == [
        {"op": "add_item", "page": 1, "kind": "drill-table", "occurrence": 1},
        {"op": "update_item", "page": 2, "kind": "fabrication-view", "occurrence": 1, "id": 7, "set": {"side": "bottom"}}]


def test_generated_tables_go_on_any_sheet_and_sheets_come_from_add_sheet():
    # Live 26.12 (DRAFT8): tables on a sheet made by Altium's Add Sheet place and export; the first-sheet refusal is gone.
    for kind in ("bom", "drill-table", "layer-stack-legend"):
        spec = {**SPEC, "pages": [{"items": []}, {"items": [{"kind": kind}]}]}
        result = _plan(desired=spec)
        assert result.get("code") != "DRAFTSMAN_TABLE_FIRST_SHEET_ONLY", result
    ok = {**SPEC, "pages": [{"items": [{"kind": "bom"}]}, {"items": [{"kind": "fabrication-view"}, {"kind": "note", "lines": ["x"]}]}]}
    assert "error" not in _plan(desired=ok, project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
    # Later sheets come from Altium's own Add Sheet (it sizes the sheet), never a bare page object.
    assert "model.Actions.AddPage();" in ACTIONS and "Pages.Add(new DrawingDocumentPage" not in ACTIONS


TEMPLATE = "C:\\Users\\Public\\Documents\\Altium\\AD26\\Templates\\ISO A3 Landscape.DwsDot"


def test_sheet_template_is_planned_per_sheet_before_its_items_and_converges():
    spec = {**SPEC, "pages": [{"sheet_template": TEMPLATE, "items": [{"kind": "note", "lines": ["x"]}]}]}
    plan = _plan(desired=spec, project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
    ops = [op["op"] for op in plan["operations"]]
    assert ops == ["create_document", "bind_source", "add_page", "set_sheet_template", "add_item"], ops
    assert plan["operations"][3] == {"op": "set_sheet_template", "page": 1, "template": TEMPLATE}
    observed = {"source_pcb": "C:\\work\\Board.PcbDoc", "pages": [{"index": 1, "sheet_template": TEMPLATE.lower(), "template_items": 12, "items": [
        {"id": 3, "kind": "note", "at_mm": [0.0, 0.0], "size_mm": [0.0, 0.0], "lines": ["x"]}]}]}
    again = _plan(desired=spec, observed=observed, native_sha256="sha256:" + "0" * 64, pcb_path="C:\\work\\Board.PcbDoc")
    assert again["operations"] == [], again["operations"]
    for bad in ("ISO A3.SchDot", "templates\\ISO A3.DwsDot", 7):
        result = _plan(desired={**SPEC, "pages": [{"sheet_template": bad, "items": []}]})
        assert result.get("code") == "INVALID_DESIRED" or "error" in result, result
    # The template route is Altium's own Properties-panel sequence through its public Draftsman services.
    for call in ("GetSheetPropertiesFromTemplate(template)", "ApplySheetPropertiesToPage(properties, page)", "ApplySheetTemplateToPage(page, template, true)"):
        assert call in ACTIONS


def test_note_width_is_managed_and_converges():
    spec = {**SPEC, "pages": [{"items": [{"kind": "note", "width_mm": 100, "lines": ["NOTES", "1. IPC-A-610 class 2."]}]}]}
    observed = {"source_pcb": OBSERVED["source_pcb"], "pages": [{"index": 1, "items": [
        {"id": 5, "kind": "note", "at_mm": [200.0, 20.0], "size_mm": [0.0, 0.0], "width_mm": 120.0,
         "lines": ["NOTES", "1. IPC-A-610 class 2."]}]}]}
    plan = _plan(desired=spec, observed=observed, native_sha256="sha256:" + "0" * 64)
    assert plan["operations"] == [{"op": "update_item", "page": 1, "kind": "note", "occurrence": 1, "id": 5, "set": {"width_mm": 100.0}}]
    observed["pages"][0]["items"][0]["width_mm"] = 100.0
    assert _plan(desired=spec, observed=observed, native_sha256="sha256:" + "0" * 64)["operations"] == []


def test_constructed_items_get_altium_placement_defaults_and_export_is_read_only():
    defaults = ACTIONS[ACTIONS.index("private static void Defaults("):ACTIONS.index("private static System.Windows.Size? Frame(")]
    for required in ("BoardShapeLineStyle ??= DefaultLine(document)", "ComponentLineStyle ??= DefaultLine(document)",
                     "SimplifiedDrawingLineStyle ??= DefaultLine(document)", "DefaultComponentDispalySettings ??=", "note.Width = "):
        assert required in defaults, required
    export = ACTIONS[ACTIONS.index("internal static object Export("):ACTIONS.index("// ---- desired spec")]
    assert "QualifiedHash(path) != before" in export and "DoSafeFileSave" not in export and "SetModified" not in export
    assert "ExportDocumentToPdfSilent(pdfPath)" in ACTIONS


def test_plan_hash_binds_native_state():
    first = _plan(desired=SPEC, observed=OBSERVED, native_sha256="sha256:" + "0" * 64)
    second = _plan(desired=SPEC, observed=OBSERVED, native_sha256="sha256:" + "1" * 64)
    assert first["content_hash"] != second["content_hash"]


def test_invalid_specs_are_refused():
    bad = [
        {**SPEC, "schema": "x"},
        {**SPEC, "pages": []},
        {**SPEC, "pages": [{"items": [{"kind": "hologram"}]}]},
        {**SPEC, "pages": [{"items": [{"kind": "fabrication-view", "side": "left"}]}]},
        {**SPEC, "pages": [{"items": [{"kind": "bom", "lines": ["x"]}]}]},
        {**SPEC, "pages": [{"items": [{"kind": "note", "size_mm": [0, 5]}]}]},
        {**SPEC, "pages": [{"items": [{"kind": "note", "colour": "red"}]}]},
        {**SPEC, "pages": [{"items": [{"kind": "note", "size_mm": [60, 20]}]}]},
        {**SPEC, "pages": [{"items": [{"kind": "bom", "width_mm": 60}]}]},
        {**SPEC, "pages": [{"items": [{"kind": "note", "width_mm": 0}]}]},
    ]
    results = run_json("draftsman-drawing-plan", [{"desired": spec} for spec in bad])
    assert all("error" in result for result in results), results


def test_typed_public_model_only():
    for required in ("MainServerDocumentEditorView", "client.ShowDocumentDontFocus(document)", "new BoardAssemblyView(document, board!)",
                     "new BillOfMaterialsView(document, board!)", "model.Actions.UpdateBoard()", "DoSafeFileSave(\"\")",
                     "ProjectScaffoldActions.CreateNativeDocument(client, \"PcbDrawing\", \"PcbDrawing\", input.Path)"):
        assert required in ACTIONS, required
    for forbidden in ("ReOverlay", "GetCurrentView", "BindingFlags", "Type.GetType(", "Activator", ".Focus()", "ForegroundLease",
                      "SendInput", "PostMessage", ".Clone(", "File.WriteAllBytes"):
        assert forbidden not in ACTIONS, forbidden
    assert "#if ETCH_DRAFTSMAN_TYPED" in ACTIONS and "DRAFTSMAN_TYPED_ROUTE_NOT_IN_BUILD" in ACTIONS


def test_reads_never_save_or_clear_the_modified_flag():
    read = ACTIONS[ACTIONS.index("private static JsonObject Read("):ACTIONS.index("private static string? Side(")]
    assert "SetModified" not in read and "IsModified" not in read and "Save" not in read
    assert "if (model.OpenedHere)" in read


def test_registered_in_dispatch_catalogue_worker_and_mcp():
    managed = (NATIVE / "src/Etch.Plugin/ManagedActions.cs").read_text()
    assert '"design.draftsman.drawing.plan" => DraftsmanDrawingActions.Plan(client, parameters),' in managed
    assert '"design.draftsman.drawing.apply" => DraftsmanDrawingActions.Apply(client, parameters),' in managed
    assert '"design.draftsman.drawing.export" => DraftsmanDrawingActions.Export(client, parameters),' in managed
    catalog = (NATIVE / "src/Etch.Plugin/CapabilityCatalog.cs").read_text()
    assert 'new("design.draftsman.drawing.plan", "draftsman", "available", false,' in catalog
    assert 'new("design.draftsman.drawing.apply", "draftsman", "available", true,' in catalog
    assert 'new("design.draftsman.drawing.export", "draftsman", "available", false,' in catalog
    worker = (NATIVE / "src/Etch.Worker/Etch.Worker.csproj").read_text()
    assert "DraftsmanDrawingActions.cs" in worker and "ETCH_DRAFTSMAN_TYPED" in worker
    mcp = (ROOT / "src/etch_for_altium/etch_mcp_capabilities.py").read_text()
    assert "'design.draftsman.drawing.plan'" in mcp and "'design.draftsman.drawing.apply'" in mcp


VIEWS_AND_ANNOTATIONS = {**SPEC, "pages": [{"items": [
    {"kind": "assembly-view", "side": "Bottom", "at_mm": [40, 60]},
    {"kind": "component-view", "designator": "U1", "at_mm": [200, 60]},
    {"kind": "center-mark", "at_mm": [45, 130]},
    {"kind": "datum-feature", "label": "A", "at_mm": [80, 130]},
    {"kind": "surface-finish", "label": "Ra 1.6", "at_mm": [110, 130]}]}]}


def test_more_views_and_annotations_plan_and_converge():
    plan = _plan(desired=VIEWS_AND_ANNOTATIONS, project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
    adds = [op for op in plan["operations"] if op["op"] == "add_item"]
    assert [op["kind"] for op in adds] == [item["kind"] for item in VIEWS_AND_ANNOTATIONS["pages"][0]["items"]]
    assert adds[0]["side"] == "bottom" and adds[1]["designator"] == "U1" and adds[3]["label"] == "A"
    # The readback reports an annotation's anchor as at_mm, so an applied spec plans nothing.
    observed = {"source_pcb": "C:\\work\\Board.PcbDoc", "pages": [{"index": 1, "items": [
        {"id": 10 + n, **{k: (v.lower() if k == "side" else [float(x) for x in v] if isinstance(v, list) else v) for k, v in item.items()},
         "size_mm": [10.0, 10.0]} for n, item in enumerate(VIEWS_AND_ANNOTATIONS["pages"][0]["items"])]}]}
    assert _plan(desired=VIEWS_AND_ANNOTATIONS, observed=observed, native_sha256="sha256:" + "0" * 64,
                 pcb_path="C:\\work\\Board.PcbDoc")["operations"] == []
    observed["pages"][0]["items"][3]["label"] = "B"
    observed["pages"][0]["items"][1]["designator"] = "U2"
    updates = _plan(desired=VIEWS_AND_ANNOTATIONS, observed=observed, native_sha256="sha256:" + "0" * 64,
                    pcb_path="C:\\work\\Board.PcbDoc")["operations"]
    assert [(op["kind"], op["set"]) for op in updates] == [("component-view", {"designator": "U1"}),
                                                          ("datum-feature", {"label": "A"})]


def test_kinds_that_do_not_export_cleanly_are_refused_by_the_planner():
    for item, code in ((({"kind": "realistic-view", "side": "top"}), "DRAFTSMAN_VIEW_KIND_UNSUPPORTED"),
                       ({"kind": "projection-view", "side": "isotop"}, "DRAFTSMAN_VIEW_KIND_UNSUPPORTED")):
        result = _plan(desired={**SPEC, "pages": [{"items": [item]}]}, project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
        assert result.get("code") == code, result


def test_linear_dimension_snaps_to_a_view_point_and_converges_within_the_snap_distance():
    spec = {**SPEC, "pages": [{"items": [{"kind": "linear-dimension", "start_mm": [40, 80], "end_mm": [90, 80], "at_mm": [65, 70]}]}]}
    observed = {"source_pcb": OBSERVED["source_pcb"], "pages": [{"index": 1, "items": []}]}
    plan = _plan(desired=spec, observed=observed, native_sha256="sha256:" + "0" * 64)
    assert [(op["op"], op["kind"], op["start_mm"], op["end_mm"]) for op in plan["operations"]] == [("add_item", "linear-dimension", [40.0, 80.0], [90.0, 80.0])]
    # Altium snapped both ends to view points 0.3 mm away: the readback reports the snapped points, the re-plan is a no-op.
    observed["pages"][0]["items"] = [{"id": 7, "kind": "linear-dimension", "at_mm": [65.0, 70.0], "size_mm": [0.0, 0.0],
                                      "start_mm": [40.3, 79.7], "end_mm": [90.0, 80.3]}]
    assert _plan(desired=spec, observed=observed, native_sha256="sha256:" + "0" * 64)["operations"] == []
    observed["pages"][0]["items"][0]["end_mm"] = [91.0, 80.0]
    # Altium keeps the text point as an offset from the end anchor: a moved end re-sends the text point too.
    assert [op["set"] for op in _plan(desired=spec, observed=observed, native_sha256="sha256:" + "0" * 64)["operations"]] == [{"end_mm": [90.0, 80.0], "at_mm": [65.0, 70.0]}]
    assert "GetClosestSnap(" in ACTIONS and '"DRAFTSMAN_ANCHOR_NOT_FOUND"' in ACTIONS and "SnapDimension(model, page, dimension, at)" in ACTIONS


def test_linear_dimension_text_point_is_stored_relative_to_the_end_anchor():
    # Altium's renderer places the dimension line at EndAnchor(on page) + DimensionReferencePoint, so etch writes the
    # offset after snapping and reads the page point back through the same sum (the IR keeps page coordinates).
    assert "dimension.DimensionReferencePoint = new System.Windows.Point(text.X - origin.X, text.Y - origin.Y)" in ACTIONS
    assert "row[\"at_mm\"] = Mm(origin.X + reference.X, origin.Y + reference.Y)" in ACTIONS
    assert "case LinearDimensionDocumentItem: return;" in ACTIONS


def test_export_refuses_unanchored_dimensions_and_keeps_no_partial_pdf():
    assert '"DRAFTSMAN_EXPORT_UNANCHORED_DIMENSION"' in ACTIONS and "StartAnchor?.Snap is null" in ACTIONS
    assert '"DRAFTSMAN_EXPORT_FAILED"' in ACTIONS and "File.Delete(pdfPath)" in ACTIONS


def test_new_kind_fields_are_validated():
    bad = [
        {"kind": "component-view"},
        {"kind": "assembly-view", "designator": "U1"},
        {"kind": "linear-dimension", "start_mm": [0, 0]},
        {"kind": "note", "start_mm": [0, 0], "end_mm": [1, 1]},
        {"kind": "linear-dimension", "start_mm": [0, 0], "end_mm": [1, 1], "size_mm": [5, 5]},
        {"kind": "center-mark", "size_mm": [5, 5]},
        {"kind": "note", "label": "A"},
        {"kind": "realistic-view", "side": "left"},
        {"kind": "ordinate-dimension", "origin_mm": [0, 0]},
        {"kind": "ordinate-dimension", "origin_mm": [0, 0], "points_mm": []},
        {"kind": "ordinate-dimension", "origin_mm": [0, 0], "points_mm": [[1, 1], [1, 1]]},
        {"kind": "ordinate-dimension", "origin_mm": [0, 0], "points_mm": [[0, 0]]},
        {"kind": "ordinate-dimension", "origin_mm": [0, 0], "points_mm": [[5, 0]], "at_mm": [3, 7]},
        {"kind": "linear-dimension", "start_mm": [0, 0], "end_mm": [1, 1], "points_mm": [[1, 0]]},
    ]
    results = run_json("draftsman-drawing-plan", [{"desired": {**SPEC, "pages": [{"items": [item]}]}} for item in bad])
    assert all("error" in result for result in results), results


def test_new_kinds_are_typed_public_constructors():
    for constructor in ("new BoardRealisticView(document, board!)", "new BoardProjectionView(document, board!)",
                        "new ComponentView(document, board!)", "new LinearDimensionDocumentItem(document)", "new OrdinateDimensionsItem(document)",
                        "new CenterMarkDocumentItem(document)", "new DatumFeatureDocumentItem(document)",
                        "new SurfaceFinishDocumentItem(document)"):
        assert constructor in ACTIONS
    assert '[AltiumSurface("SnapAnchorType", "PointOnPage")]' in ACTIONS


def test_ordinate_dimension_snaps_lays_its_zero_line_and_converges():
    item = {"kind": "ordinate-dimension", "origin_mm": [40, 80], "points_mm": [[55, 80], [70.684, 80]], "at_mm": [40, 72]}
    spec = {**SPEC, "pages": [{"items": [item]}]}
    observed = {"source_pcb": OBSERVED["source_pcb"], "pages": [{"index": 1, "items": []}]}
    sha = "sha256:" + "0" * 64
    plan = _plan(desired=spec, observed=observed, native_sha256=sha)
    assert [(op["op"], op["origin_mm"], op["points_mm"], op["at_mm"]) for op in plan["operations"]] == [
        ("add_item", [40.0, 80.0], [[55.0, 80.0], [70.684, 80.0]], [40.0, 72.0])]
    # Snapped 0.3 mm away: origin, points and the text line it carries converge within the snap distance.
    observed["pages"][0]["items"] = [{"id": 9, "kind": "ordinate-dimension", "at_mm": [40.3, 72.0], "size_mm": [0.0, 0.0],
                                      "origin_mm": [40.3, 80.0], "points_mm": [[55.0, 79.7], [70.684, 80.0]]}]
    assert _plan(desired=spec, observed=observed, native_sha256=sha)["operations"] == []
    observed["pages"][0]["items"][0]["origin_mm"] = [42.0, 80.0]
    assert [op["set"] for op in _plan(desired=spec, observed=observed, native_sha256=sha)["operations"]] == [{"origin_mm": [40.0, 80.0], "at_mm": [40.0, 72.0]}]
    observed["pages"][0]["items"][0]["origin_mm"] = [40.0, 80.0]
    observed["pages"][0]["items"][0]["points_mm"] = [[55.0, 80.0]]
    assert [op["set"] for op in _plan(desired=spec, observed=observed, native_sha256=sha)["operations"]] == [{"points_mm": [[55.0, 80.0], [70.684, 80.0]]}]
    # Live: origin + zero-line direction * length is the text line; anchors are cleared through RemoveDuplicatedAnchors
    # because Altium's RemoveAnchor never removes the first one.
    assert "SnapOrdinate(model, page, ordinate, at, origin)" in ACTIONS and "ordinate.RemoveDuplicatedAnchors()" in ACTIONS
    assert "zero.X + ordinate.ZeroLineDirection.X * ordinate.ZeroLineLength" in ACTIONS


def test_component_view_frame_is_the_part_extent_not_the_board():
    # Altium's ComponentViewRenderer sizes a component view from ProjectionData.Bound, else the component's own bounds
    # (top/bottom: the assembly's designated component), at the view's scale; the board side is only the fallback for
    # the other board views. DRAFT14 read back the board frame (30.684 x 46.997 mm) for a 16 x 24 mm module.
    frame = ACTIONS[ACTIONS.index("private static System.Windows.Size? Frame(BoardViewBase view)"):]
    frame = frame[:frame.index("catch (Exception)")]
    assert "view is ComponentView component ? ComponentExtent(component) : view.GetViewSideBounds()" in frame
    extent = ACTIONS[ACTIONS.index("private static System.Windows.Rect ComponentExtent(ComponentView view)"):]
    extent = extent[:extent.index("\n    }\n")]
    assert "view.ProjectionData?.Bound" in extent and "Assembly?.DesignatedComponents" in extent and "TryGetValue(designator" in extent
    assert "GetViewSideBounds" not in extent


def test_new_component_views_get_altium_display_settings_after_finish():
    # Altium's ComponentViewCreator initialises a new component view from the Draftsman preferences once it knows its
    # component; a view constructed without that draws nothing (DR2).
    body = ACTIONS[ACTIONS.index("foreach (var (item, entry) in added)"):]
    body = body[:body.index("if (dimensions.Count > 0")]
    assert "Finish(model.Document, item, entry);" in body
    assert "component.InitializeComponentSettings(DraftsmanServices(client).Resolve<IPreferencesService>())" in body
    assert body.index("Finish(model.Document") < body.index("InitializeComponentSettings")


def test_radial_dimension_plans_target_text_point_and_value_and_snaps_to_an_arc():
    item = {"kind": "radial-dimension", "target_mm": [60, 40], "at_mm": [70, 30]}
    spec = {**SPEC, "pages": [{"items": [item]}]}
    observed = {"source_pcb": OBSERVED["source_pcb"], "pages": [{"index": 1, "items": []}]}
    sha = "sha256:" + "0" * 64
    plan = _plan(desired=spec, observed=observed, native_sha256=sha)
    assert [(op["op"], op["target_mm"], op["at_mm"], op["value"]) for op in plan["operations"]] == [
        ("add_item", [60.0, 40.0], [70.0, 30.0], "radius")]
    # Snapped within the snap distance: converged.
    observed["pages"][0]["items"] = [{"id": 4, "kind": "radial-dimension", "at_mm": [70.0, 30.0], "size_mm": [0.0, 0.0],
                                      "target_mm": [60.3, 40.0], "value": "radius"}]
    assert _plan(desired=spec, observed=observed, native_sha256=sha)["operations"] == []
    item["value"] = "diameter"
    assert [op["set"] for op in _plan(desired=spec, observed=observed, native_sha256=sha)["operations"]] == [{"value": "diameter"}]
    # Live wiring: Altium's radial creator snaps to DrawingSnapType.Arc; the leader runs from the arc centre.
    assert 'Snapped(renderer, radial.Id, radial.TargetAnchor, "target_mm", "Arc")' in ACTIONS
    assert "radial.Leader = leader" in ACTIONS and "SnapRadial(model, page, radial, at)" in ACTIONS
    assert '("radial-dimension", "RadialDimension")' in ACTIONS


@pytest.mark.parametrize("item", [
    {"kind": "radial-dimension", "target_mm": [60, 40]},
    {"kind": "radial-dimension", "at_mm": [70, 30]},
    {"kind": "radial-dimension", "target_mm": [60, 40], "at_mm": [70, 30], "value": "area"},
    {"kind": "center-mark", "at_mm": [60, 40], "target_mm": [60, 40]},
])
def test_radial_dimension_spec_errors(item):
    spec = {**SPEC, "pages": [{"items": [item]}]}
    observed = {"source_pcb": OBSERVED["source_pcb"], "pages": [{"index": 1, "items": []}]}
    result = _plan(desired=spec, observed=observed, native_sha256="sha256:" + "0" * 64)
    assert (result.get("code") == "INVALID_DESIRED" or "error" in result) and "radial-dimension" in str(result), result


def test_angular_dimension_plans_two_lines_and_text_point_and_snaps_to_lines():
    item = {"kind": "angular-dimension", "line1_mm": [50, 80], "line2_mm": [70.68, 90], "at_mm": [64, 86]}
    spec = {**SPEC, "pages": [{"items": [item]}]}
    observed = {"source_pcb": OBSERVED["source_pcb"], "pages": [{"index": 1, "items": []}]}
    sha = "sha256:" + "0" * 64
    plan = _plan(desired=spec, observed=observed, native_sha256=sha)
    assert [(op["op"], op["line1_mm"], op["line2_mm"], op["at_mm"]) for op in plan["operations"]] == [
        ("add_item", [50.0, 80.0], [70.68, 90.0], [64.0, 86.0])]
    # The line points are kept as requested (within the snap distance): converged.
    observed["pages"][0]["items"] = [{"id": 9, "kind": "angular-dimension", "at_mm": [64.0, 86.0], "size_mm": [0.0, 0.0],
                                      "line1_mm": [50.0, 80.2], "line2_mm": [70.5, 90.0]}]
    assert _plan(desired=spec, observed=observed, native_sha256=sha)["operations"] == []
    # Its text point is an offset from the lines' intersection: a moved line carries at_mm again.
    item["line2_mm"] = [80, 90]
    assert [op["set"] for op in _plan(desired=spec, observed=observed, native_sha256=sha)["operations"]] == [
        {"at_mm": [64.0, 86.0], "line2_mm": [80.0, 90.0]}]
    # Live wiring: Altium's angular creator snaps both anchors to DrawingSnapType.Line; the text point is an offset from
    # the lines' intersection and the target sector is the one holding the text point.
    assert 'Snapped(renderer, angular.Id, angular.LineAnchor1, "line1_mm", "Line")' in ACTIONS
    assert 'Snapped(renderer, angular.Id, angular.LineAnchor2, "line2_mm", "Line")' in ACTIONS
    assert "angular.TextLocation = " in ACTIONS and "angular.TargetSector = " in ACTIONS and "angular.SelectionSector = " in ACTIONS
    assert "SnapAngular(model, page, angular, at)" in ACTIONS
    assert '("angular-dimension", "AngularDimension")' in ACTIONS


@pytest.mark.parametrize("item", [
    {"kind": "angular-dimension", "line1_mm": [50, 80], "line2_mm": [70, 90]},
    {"kind": "angular-dimension", "line1_mm": [50, 80], "at_mm": [64, 86]},
    {"kind": "angular-dimension", "line1_mm": [50, 80], "line2_mm": [50, 80], "at_mm": [64, 86]},
    {"kind": "center-mark", "at_mm": [60, 40], "line1_mm": [60, 40]},
])
def test_angular_dimension_spec_errors(item):
    spec = {**SPEC, "pages": [{"items": [item]}]}
    observed = {"source_pcb": OBSERVED["source_pcb"], "pages": [{"index": 1, "items": []}]}
    result = _plan(desired=spec, observed=observed, native_sha256="sha256:" + "0" * 64)
    assert (result.get("code") == "INVALID_DESIRED" or "error" in result) and "angular-dimension" in str(result), result


def test_region_view_is_refused_by_name_with_the_true_reason():
    # Altium 26.12 has a public (document, board) constructor for region views too; what is missing is a proof on a
    # board with regions (rigid-flex), so the reason no longer claims a missing constructor.
    result = _plan(desired={**SPEC, "pages": [{"items": [{"kind": "region-view"}]}]}, project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
    assert result.get("code") == "DRAFTSMAN_VIEW_KIND_UNSUPPORTED", result
    assert "no constructor" not in result["error"] and "rigid-flex" in result["error"], result


DETAIL = {"kind": "detail-view", "source": 3, "center_mm": [40, 150.0004], "radius_mm": 5, "at_mm": [120, 150]}
SECTION = {"kind": "section-view", "source": 3, "orientation": "Horizontal", "offset_mm": -2.5, "at_mm": [120, 80]}


def test_detail_and_section_views_plan_against_a_placed_source_view():
    spec = {**SPEC, "pages": [{"items": [SPEC["pages"][0]["items"][0], DETAIL, SECTION]}]}
    plan = _plan(desired=spec, observed=OBSERVED, native_sha256=SHA)
    assert plan["operations"] == [
        {"op": "add_item", "page": 1, "kind": "detail-view", "occurrence": 1, "at_mm": [120.0, 150.0], "source": 3, "center_mm": [40.0, 150.0], "radius_mm": 5.0},
        {"op": "add_item", "page": 1, "kind": "section-view", "occurrence": 1, "at_mm": [120.0, 80.0], "source": 3, "orientation": "horizontal", "offset_mm": -2.5}], plan


def test_read_back_detail_and_section_views_converge():
    page = {"index": 1, "items": OBSERVED["pages"][0]["items"] + [
        {"id": 8, "kind": "detail-view", "at_mm": [120.0, 150.0], "size_mm": [20.0, 20.0], "source": 3, "center_mm": [40.0004, 149.9996], "radius_mm": 5.0004},
        {"id": 9, "kind": "section-view", "at_mm": [120.0, 80.0], "size_mm": [50.0, 2.0], "source": 3, "orientation": "horizontal", "offset_mm": -2.5}]}
    observed = {**OBSERVED, "pages": [page]}
    assert _plan(desired={**SPEC, "pages": [{"items": [DETAIL, SECTION]}]}, observed=observed, native_sha256=SHA)["operations"] == []
    moved = _plan(desired={**SPEC, "pages": [{"items": [{**SECTION, "orientation": "vertical"}]}]}, observed=observed, native_sha256=SHA)
    assert moved["operations"] == [{"op": "update_item", "page": 1, "kind": "section-view", "occurrence": 1, "id": 9, "set": {"orientation": "vertical"}}]


@pytest.mark.parametrize("case", [
    {"source": 99},  # no such item
    {"source": 4},  # a bom is not a board view
    {"source": 7},  # a board view on another page
    {"observed": None},  # a new document has no placed views yet
    {"remove": 3},  # the source is removed by the same plan
])
@pytest.mark.parametrize("item", [DETAIL, SECTION])
def test_source_view_must_be_a_placed_board_view_on_the_page(case, item):
    spec = {**SPEC, "pages": [{"items": [{**item, "source": case.get("source", 3)}]}]}
    if "remove" in case:
        spec = {**spec, "if_hash": SHA, "pages": [{**spec["pages"][0], "remove": [{"id": 3, "kind": "assembly-view"}]}]}
    result = _plan(desired=spec, observed=case.get("observed", OBSERVED), native_sha256=SHA if case.get("observed", 1) else None,
                   project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
    assert result.get("code") == "DRAFTSMAN_SOURCE_VIEW_MISSING" and "operations" not in result, result


@pytest.mark.parametrize("item", [
    {k: v for k, v in DETAIL.items() if k != "source"},
    {k: v for k, v in DETAIL.items() if k != "center_mm"},
    {k: v for k, v in DETAIL.items() if k != "radius_mm"},
    {**DETAIL, "radius_mm": 0},
    {**DETAIL, "source": "3"},
    {**DETAIL, "source": -1},
    {**DETAIL, "orientation": "horizontal"},
    {k: v for k, v in SECTION.items() if k != "orientation"},
    {**SECTION, "orientation": "diagonal"},
    {**SECTION, "radius_mm": 5},
    {**SECTION, "offset_mm": "1"},
    {"kind": "assembly-view", "source": 3},
    {"kind": "assembly-view", "center_mm": [1, 2]},
    {"kind": "note", "offset_mm": 1},
])
def test_detail_and_section_field_errors(item):
    result = _plan(desired={**SPEC, "pages": [{"items": [item]}]}, observed=OBSERVED, native_sha256=SHA)
    assert "error" in result and "operations" not in result, result


def test_detail_and_section_views_are_built_like_altiums_own_placement():
    construct = ACTIONS[ACTIONS.index("private static DrawingDocumentItem Construct("):ACTIONS.index("private static void Defaults(")]
    assert '"detail-view" => new BoardDetailView(document, board!)' in construct
    assert '"section-view" => new BoardSectionView(document, board!)' in construct
    # Altium's BoardDetailViewCreator: source id, a clone of the source scale at twice the numerator, the source area
    # in the source view's content frame (page point through the source renderer), then SourceAreaInitialized.
    sourced = ACTIONS[ACTIONS.index("private static void Sourced("):]
    for text in ("SourceViewId = source.Id", "source.Scale", "Numenator", "PointOnPageToItemContent", "DistanceOnPageToItemContent",
                 "SourceAreaInitialized = true", "CuttingLineOffset", "PositioningMode"):
        assert text in sourced, text
    readback = ACTIONS[ACTIONS.index("private static void Annotation("):]
    assert 'row["source"]' in readback and "ItemContentToPointOnPage" in readback and "ItemContentDistanceToPage" in readback
    assert '("detail-view", "BoardDetailView")' in ACTIONS
    assert '("section-view", "BoardSectionView")' in ACTIONS


def test_fabrication_view_starts_on_the_top_layer():
    defaults = ACTIONS[ACTIONS.index("private static void Defaults("):ACTIONS.index("private static System.Windows.Size? Frame(")]
    assert "if (fabrication.LayerV7Id == 0)" in defaults
    assert 'AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer")' in defaults and "fabrication.LayerV7Id = new PCB.V7_Layer(top).ID;" in defaults


def test_transmission_line_wiring_connection_and_generic_tables_are_planned_and_constructed():
    # DR3 census (26.12.2.9 PcbDrawing.dll): TransmissionLineTable, WiringList and ConnectionTable have a public
    # (DrawingDocument, IPcbBoardReference) constructor; the generic TableItem a public (DrawingDocument) one.
    for kind, extra in (("transmission-line-table", {}), ("table", {"rows": [["x"]]})):
        result = _plan(desired={**SPEC, "pages": [{"items": [{"kind": kind, **extra}]}]}, project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
        assert "error" not in result, result
        assert {"op": "add_item", "page": 1, "kind": kind, "occurrence": 1, **extra} in result["operations"], result
        refused = _plan(desired={**SPEC, "pages": [{"items": [{"kind": kind, "side": "top", **extra}]}]}, project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
        assert "error" in refused, refused
    for ctor in ('"transmission-line-table" => new TransmissionLineTable(document, board!)', '"wiring-list" => new WiringList(document, board!)',
                 '"connection-table" => new ConnectionTable(document, board!)', '"table" => new TableItem(document)'):
        assert ctor in ACTIONS, ctor
    for pair in ('("transmission-line-table", "TransmissionLineTable")', '("wiring-list", "WiringList")', '("connection-table", "ConnectionTable")', '("table", "Table")'):
        assert pair in ACTIONS, pair


def test_wiring_list_and_connection_table_are_refused_by_name():
    # DR3C live (par8, Altium 26.12): applying either item raises a blocking WPF 'Error' dialog at UpdateBoard
    # (jobs aeccf500, 7fe9ff14), so the planner refuses them like realistic-view instead of placing them.
    for kind in ("wiring-list", "connection-table"):
        result = _plan(desired={**SPEC, "pages": [{"items": [{"kind": kind}]}]}, project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
        assert result.get("code") == "DRAFTSMAN_VIEW_KIND_UNSUPPORTED", result
        assert kind in result.get("error", "") and "Error dialog" in result.get("error", ""), result


ROWS = [["REV", "DATE", "CHANGE"], ["A", "2026-12-09", "First release"]]


def test_generic_table_places_its_rows_and_converges():
    # DRAFT-TABLE-EMPTY (DR3D live): a table without content placed an empty one-cell box. A table now carries its
    # rows (TableItem.Rows of TableItemCell.Text) and the readback reports them, so a re-plan is a no-op.
    spec = {**SPEC, "pages": [{"items": [{"kind": "table", "at_mm": [20, 180], "rows": ROWS}]}]}
    added = _plan(desired=spec, project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
    assert {"op": "add_item", "page": 1, "kind": "table", "occurrence": 1, "at_mm": [20.0, 180.0], "rows": ROWS} in added["operations"], added
    observed = {"pages": [{"index": 1, "items": [{"id": 9, "kind": "table", "at_mm": [20.0, 180.0], "size_mm": [79.375, 12.1], "rows": ROWS}]}]}
    same = _plan(desired=spec, observed=observed, native_sha256="sha256:" + "0" * 64)
    assert same["operations"] == [], same
    changed = [ROWS[0], ["B", "2026-12-10", "Fix"]]
    update = _plan(desired={**SPEC, "pages": [{"items": [{"kind": "table", "rows": changed}]}]}, observed=observed, native_sha256="sha256:" + "0" * 64)
    assert update["operations"] == [{"op": "update_item", "page": 1, "kind": "table", "occurrence": 1, "id": 9, "set": {"rows": changed}}], update


@pytest.mark.parametrize("item", [
    {"kind": "table"},
    {"kind": "table", "rows": []},
    {"kind": "table", "rows": [[]]},
    {"kind": "table", "rows": [["a", "b"], ["c"]]},
    {"kind": "table", "rows": [["a", 1]]},
    {"kind": "table", "rows": "a"},
    {"kind": "table", "rows": [["x"]] * 65},
    {"kind": "table", "rows": [["x"] * 33]},
    {"kind": "table", "rows": [["x" * 257]]},
    {"kind": "table", "rows": [["x"]], "size_mm": [40, 10]},
    {"kind": "note", "rows": [["x"]]},
    {"kind": "transmission-line-table", "rows": [["x"]]},
])
def test_table_rows_spec_errors(item):
    result = _plan(desired={**SPEC, "pages": [{"items": [item]}]}, project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
    assert result.get("code") == "DRAFTSMAN_DRAWING_SPEC_INVALID" or "error" in result, result


def test_table_rows_are_set_through_typed_cells_and_read_back():
    setter = ACTIONS[ACTIONS.index("private static void Set(DrawingDocumentItem item, JsonObject values)"):]
    assert 'values["rows"] is JsonArray rows' in setter and "new TableItemCell(table)" in setter and "table.Rows = " in setter
    read = ACTIONS[ACTIONS.index("private static JsonObject Read(IClient client, string path)"):]
    assert 'row["rows"] = ' in read and "item is TableItem table" in read


def test_transmission_line_table_without_impedance_profiles_is_refused_by_name():
    # DRAFT-TABLE-EMPTY (DR3D live): on a board without impedance profiles the transmission-line table placed a
    # 0 x 0 item. Its rows are the layer stack's transmission lines; apply refuses (and rolls back) when there are none.
    assert '"DRAFTSMAN_TRANSMISSION_LINES_NONE"' in ACTIONS
    # Not-loaded board data (null LayerStack) must never be reported as "no profiles": separate code, checked first.
    unavailable = ACTIONS.index('"DRAFTSMAN_BOARD_DATA_UNAVAILABLE"')
    none = ACTIONS.index('"DRAFTSMAN_TRANSMISSION_LINES_NONE"')
    assert "BoardData?.LayerStack is not { } stack" in ACTIONS and unavailable < none
    assert "stack.TransmissionLines?.Lines?.Length" in ACTIONS
    # The check runs after UpdateBoard (which loads the layer stack synchronously).
    assert ACTIONS.index("try { model.Actions.UpdateBoard(); }", ACTIONS.index('Step("update_board"')) < unavailable


def test_create_rollback_restores_project_file_and_verifies_every_touched_hash():
    # DRAFT-ROLLBACK-PRJ: project.documents.add loads the project hidden, so the .PrjPcb has no client document;
    # a GetDocumentByPath gate skipped the native removal and rollback_verified covered only the drawing.
    remove = ACTIONS[ACTIONS.index("private static string RemoveCreated("):ACTIONS.index("private static System.Windows.Point? OriginPoint(")]
    assert "GetDocumentByPath(client, input.ProjectPath)" not in remove
    assert "DM_RemoveSourceDocument(input.Path)" in remove
    assert "File.Copy(projectBackup!, input.ProjectPath, true)" in remove
    assert "Restored project hash mismatch." in remove
    rollback = ACTIONS[ACTIONS.index("catch (Exception error)\n        {\n            var rollbackPath"):ACTIONS.index('journal["rollback_verified"] = true;')]
    assert "RemoveCreated(client, input, projectBefore, projectBackup);" in rollback
    assert "Board hash changed during the apply." in rollback
    assert '{ "project_sha256_before", projectBefore }' in ACTIONS


def test_rollback_records_its_path_and_removes_only_files_it_created():
    # DRAFT-ROLLBACK-LEFTOVERS: a rolled-back create left NODEMCU.PrjPCB.<ts>.bak (project.documents.add), the journal
    # .project.bak and a new .PrjPCBStructure next to the project, and the journal did not say which rollback ran.
    snapshot = ACTIONS.index("var listingBefore = FolderListing(watched);")
    assert snapshot < ACTIONS.index("File.Copy(input.ProjectPath!, projectBackup, true);")
    assert snapshot < ACTIONS.index("Stamp(journalPath, journal);")
    remove = ACTIONS[ACTIONS.index("private static string RemoveCreated("):ACTIONS.index("private static System.Windows.Point? OriginPoint(")]
    assert 'var path = "native_remove";' in remove
    assert 'path = "backup_restore";' in remove
    assert "return path;" in remove
    sweep = ACTIONS[ACTIONS.index("private static JsonArray RemoveNewEntries("):ACTIONS.index("private static HashSet<string> FolderListing(")]
    # Only names absent from the pre-apply listing are deleted; the journal stays; leftovers fail the rollback.
    assert "!before.Contains(entry) && !kept.Contains(entry)" in sweep
    assert "Rollback left new files next to the project" in sweep
    rollback = ACTIONS[ACTIONS.index("catch (Exception error)\n        {\n            var rollbackPath"):ACTIONS.index('journal["rollback_verified"] = true;')]
    assert 'var rollbackPath = "backup_restore";' in rollback
    assert "removed = new JsonArray();" in rollback
    assert "rollbackPath = RemoveCreated(client, input, projectBefore, projectBackup);" in rollback
    assert rollback.index("Board hash changed during the apply.") < rollback.index("RemoveNewEntries(watched, listingBefore")
    assert "foreach (var spent in new[] { backup, projectBackup })" in rollback
    assert "new[] { input.ProjectPath, input.Path }" in ACTIONS
    assert 'journal["rollback_path"] = rollbackPath;' in rollback
    assert 'journal["rollback_removed"] = removed.DeepClone();' in rollback
    assert "rollback_path = rollbackPath, rollback_removed = removed" in ACTIONS


def test_rollback_closes_the_project_it_loaded_before_the_side_file_sweep():
    # DRAFT-ROLLBACK-CLOSE: the create loads the project hidden; closing it after the sweep let Altium write a new
    # .PrjPcbStructure next to the project. Record whether it was loaded before; close it (0 modified documents only)
    # BEFORE the sweep, then sweep and re-list after a short settle.
    loaded = ACTIONS.index("var projectLoadedBefore = ")
    assert loaded < ACTIONS.index("journal[\"status\"] = \"mutating\";")
    rollback = ACTIONS[ACTIONS.index("catch (Exception error)\n        {\n            var rollbackPath"):ACTIONS.index('journal["rollback_verified"] = true;')]
    close = rollback.index("projectClose = CloseProjectLoadedHere(client, input.ProjectPath")
    assert rollback.index("Board hash changed during the apply.") < close < rollback.index("RemoveNewEntries(watched, listingBefore")
    assert "!projectLoadedBefore" in rollback
    assert 'journal["rollback_project_close"] = projectClose;' in rollback
    helper = ACTIONS[ACTIONS.index("private static string CloseProjectLoadedHere("):]
    # The client overload refuses (409 UNSAVED_DOCUMENT_CHANGES) on a modified member: then the project stays open.
    assert "WorkspaceActions.CloseProject(client, " in helper[:1500]
    assert '"left-open: "' in helper[:1500]
    sweep = ACTIONS[ACTIONS.index("private static JsonArray RemoveNewEntries("):ACTIONS.index("private static HashSet<string> FolderListing(")]
    settle = sweep.index("SettleMs")
    assert settle < sweep.index("var left = FolderListing(folders)")
    assert "rollback_project_close = projectClose" in ACTIONS


def test_project_backup_and_rollback_save_stay_in_restart_rollback():
    # DR3-MERGE: main's restart rollback (Track/SealSaved, JRNROLL3) and draftsman-9's project backup/restore
    # (DRAFT-ROLLBACK-PRJ) must both survive in the create path.
    prepare = ACTIONS[ACTIONS.index("var backup = creating ? null"):ACTIONS.index("Stamp(journalPath, journal);")]
    assert "{ File.Copy(input.Path, backup, true); Etch.ProviderData.RestartRollbackCore.Track(input.Path, backup); }" in prepare
    assert ("{ File.Copy(input.ProjectPath!, projectBackup, true); "
            "Etch.ProviderData.RestartRollbackCore.Track(input.ProjectPath!, projectBackup); }") in prepare
    remove = ACTIONS[ACTIONS.index("private static string RemoveCreated("):ACTIONS.index("private static System.Windows.Point? OriginPoint(")]
    removal = remove.index("project.DM_RemoveSourceDocument(input.Path);")
    unavailable = remove.index('throw new IOException("Project server document unavailable for the rollback.")')
    save = remove.index('{ server.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }')
    restore = remove.index("File.Copy(projectBackup!, input.ProjectPath, true);")
    assert removal < unavailable < save < restore
    assert "workspace.DM_RemoveSourceDocument" not in remove


FCF_ROWS = [{"symbol": "position", "tolerance": "0.1", "datum1": "A", "datum2": "B", "datum3": ""}]


def test_callout_plans_target_tag_point_and_text_and_converges():
    item = {"kind": "callout", "target_mm": [60, 40], "at_mm": [80, 30], "text": "GLUE HERE"}
    spec = {**SPEC, "pages": [{"items": [item]}]}
    observed = {"source_pcb": OBSERVED["source_pcb"], "pages": [{"index": 1, "items": []}]}
    sha = "sha256:" + "0" * 64
    plan = _plan(desired=spec, observed=observed, native_sha256=sha)
    assert [(op["op"], op["target_mm"], op["at_mm"], op["text"]) for op in plan["operations"]] == [
        ("add_item", [60.0, 40.0], [80.0, 30.0], "GLUE HERE")], plan
    observed["pages"][0]["items"] = [{"id": 4, "kind": "callout", "at_mm": [80.0, 30.0], "size_mm": [0.0, 0.0],
                                      "target_mm": [60.0, 40.0], "text": "GLUE HERE"}]
    assert _plan(desired=spec, observed=observed, native_sha256=sha)["operations"] == []
    item["text"] = "NO GLUE"
    assert [op["set"] for op in _plan(desired=spec, observed=observed, native_sha256=sha)["operations"]] == [{"text": "NO GLUE"}]
    # The leader is an offset from the target: a moved target carries the tag point again.
    item["text"], item["target_mm"] = "GLUE HERE", [62, 40]
    assert [op["set"] for op in _plan(desired=spec, observed=observed, native_sha256=sha)["operations"]] == [
        {"target_mm": [62.0, 40.0], "at_mm": [80.0, 30.0]}]
    # Live wiring: Altium's CalloutDrawingItemCreator (custom-text source, leader = tag - anchor, elbow side).
    assert '("callout", "Callout")' in ACTIONS and '"callout" => new CalloutDocumentItem(document)' in ACTIONS
    assert "targets.AddAnchor(anchor, source)" in ACTIONS and 'AltiumEnum.Value<CalloutSourceType>("CustomText")' in ACTIONS
    assert "calloutAt.Leader = new System.Windows.Vector(" in ACTIONS and 'row["text"] = calloutTargets.GetSource(0)' in ACTIONS


def test_fcf_plans_rows_and_frame_point_and_converges():
    item = {"kind": "fcf", "target_mm": [60, 40], "at_mm": [75, 45], "rows": [{"symbol": "position", "tolerance": "0.1", "datum1": "A", "datum2": "B"}]}
    spec = {**SPEC, "pages": [{"items": [item]}]}
    observed = {"source_pcb": OBSERVED["source_pcb"], "pages": [{"index": 1, "items": []}]}
    sha = "sha256:" + "0" * 64
    plan = _plan(desired=spec, observed=observed, native_sha256=sha)
    assert [(op["op"], op["kind"], op["target_mm"], op["at_mm"], op["rows"]) for op in plan["operations"]] == [
        ("add_item", "fcf", [60.0, 40.0], [75.0, 45.0], FCF_ROWS)], plan
    observed["pages"][0]["items"] = [{"id": 5, "kind": "fcf", "at_mm": [75.0, 45.0], "size_mm": [0.0, 0.0],
                                      "target_mm": [60.0, 40.0], "rows": FCF_ROWS}]
    assert _plan(desired=spec, observed=observed, native_sha256=sha)["operations"] == []
    item["rows"] = [{"symbol": "flatness", "tolerance": "0.05"}]
    assert [op["set"] for op in _plan(desired=spec, observed=observed, native_sha256=sha)["operations"]] == [
        {"rows": [{"symbol": "flatness", "tolerance": "0.05", "datum1": "", "datum2": "", "datum3": ""}]}]
    assert '("fcf", "FeatureControlFrame")' in ACTIONS and "frame.Rows.Add(new FeatureControlFrameRow(frame)" in ACTIONS
    assert "frameAtItem.FrameShift = new System.Windows.Vector(" in ACTIONS and 'row["rows"] = new JsonArray(frame.Rows' in ACTIONS
    assert '[AltiumSurface("ControlFrameSymbol", "TotalRunout")]' in ACTIONS


@pytest.mark.parametrize("item", [
    {"kind": "callout", "target_mm": [60, 40], "at_mm": [80, 30]},
    {"kind": "callout", "target_mm": [60, 40], "text": "x"},
    {"kind": "callout", "at_mm": [80, 30], "text": "x"},
    {"kind": "callout", "target_mm": [60, 40], "at_mm": [80, 30], "text": ""},
    {"kind": "callout", "target_mm": [60, 40], "at_mm": [80, 30], "text": "x" * 257},
    {"kind": "note", "lines": ["a"], "text": "x"},
    {"kind": "fcf", "target_mm": [60, 40], "at_mm": [75, 45]},
    {"kind": "fcf", "target_mm": [60, 40], "at_mm": [75, 45], "rows": []},
    {"kind": "fcf", "target_mm": [60, 40], "at_mm": [75, 45], "rows": [{"symbol": "roundness", "tolerance": "0.1"}]},
    {"kind": "fcf", "target_mm": [60, 40], "at_mm": [75, 45], "rows": [{"symbol": "position"}]},
    {"kind": "fcf", "target_mm": [60, 40], "at_mm": [75, 45], "rows": [{"symbol": "position", "tolerance": "0.1", "datum1": "ABCDEFGHI"}]},
    {"kind": "fcf", "target_mm": [60, 40], "at_mm": [75, 45], "rows": [{"symbol": "position", "tolerance": "0.1", "extra": 1}]},
    {"kind": "fcf", "target_mm": [60, 40], "at_mm": [75, 45], "rows": [{"symbol": "flatness", "tolerance": "0.1"}] * 9},
    {"kind": "fcf", "at_mm": [75, 45], "rows": [{"symbol": "flatness", "tolerance": "0.1"}]},
])
def test_callout_and_fcf_spec_errors(item):
    result = _plan(desired={**SPEC, "pages": [{"items": [item]}]}, project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
    assert result.get("code") == "DRAFTSMAN_DRAWING_SPEC_INVALID" or "error" in result, result


SHA = "sha256:" + "ab" * 32


def test_explicit_removal_plans_remove_ops_and_leaves_unnamed_items():
    # Removal is explicit: the spec names the item by its readback id and kind and pins the document by if_hash.
    spec = {**SPEC, "if_hash": SHA, "pages": [{"items": [], "remove": [{"id": 5, "kind": "note"}]}]}
    plan = _plan(desired=spec, observed=OBSERVED, native_sha256=SHA)
    assert plan["operations"] == [{"op": "remove_item", "page": 1, "kind": "note", "id": 5}], plan
    assert plan["summary"] == {"operation_count": 1, "creates": 0, "updates": 0, "removes": 1}
    # Unnamed items (ids 3, 4, 6 and page 2) stay: no spec without remove ever plans a removal.
    assert _plan(desired={**SPEC, "pages": [{"items": []}]}, observed=OBSERVED, native_sha256=SHA)["operations"] == []


def test_removed_items_leave_occurrence_matching():
    observed = {"source_pcb": OBSERVED["source_pcb"], "pages": [{"index": 1, "items": [
        {"id": 10, "kind": "callout", "at_mm": [80.0, 30.0], "size_mm": [0.0, 0.0], "target_mm": [60.0, 40.0], "text": "A"},
        {"id": 11, "kind": "callout", "at_mm": [90.0, 30.0], "size_mm": [0.0, 0.0], "target_mm": [70.0, 40.0], "text": "B"}]}]}
    keep = {"kind": "callout", "target_mm": [70, 40], "at_mm": [90, 30], "text": "B"}
    spec = {**SPEC, "if_hash": SHA, "pages": [{"items": [keep], "remove": [{"id": 10, "kind": "callout"}]}]}
    assert _plan(desired=spec, observed=observed, native_sha256=SHA)["operations"] == [
        {"op": "remove_item", "page": 1, "kind": "callout", "id": 10}]


@pytest.mark.parametrize(("case", "code"), [
    ({"native_sha256": "sha256:" + "cd" * 32}, "DRAFTSMAN_DRAWING_IF_HASH_STALE"),
    ({"remove": [{"id": 99, "kind": "note"}]}, "DRAFTSMAN_ITEM_NOT_FOUND"),
    ({"remove": [{"id": 7, "kind": "fabrication-view"}]}, "DRAFTSMAN_ITEM_NOT_FOUND"),
    ({"remove": [{"id": 5, "kind": "bom"}]}, "DRAFTSMAN_REMOVE_KIND_MISMATCH"),
    ({"observed": None, "native_sha256": None}, "DRAFTSMAN_DRAWING_IF_HASH_STALE"),
])
def test_removal_is_refused_whole_on_stale_hash_missing_id_or_wrong_kind(case, code):
    remove = case.get("remove", [{"id": 5, "kind": "note"}, {"id": 4, "kind": "bom"}])
    spec = {**SPEC, "if_hash": SHA, "pages": [{"items": [], "remove": remove}]}
    result = _plan(desired=spec, observed=case.get("observed", OBSERVED), native_sha256=case.get("native_sha256", SHA),
                   project_path="C:\\work\\Board.PrjPcb", pcb_path="C:\\work\\Board.PcbDoc")
    assert result.get("code") == code and "operations" not in result, result


@pytest.mark.parametrize("spec", [
    {**SPEC, "pages": [{"items": [], "remove": [{"id": 5, "kind": "note"}]}]},
    {**SPEC, "if_hash": SHA.upper().replace("SHA256", "sha256"), "pages": [{"remove": [{"id": 5, "kind": "note"}]}]},
    {**SPEC, "if_hash": "ab" * 32, "pages": [{"remove": [{"id": 5, "kind": "note"}]}]},
    {**SPEC, "if_hash": SHA, "pages": [{"remove": [{"id": 5, "kind": "note"}, {"id": 5, "kind": "note"}]}]},
    {**SPEC, "if_hash": SHA, "pages": [{"remove": [{"id": "5", "kind": "note"}]}]},
    {**SPEC, "if_hash": SHA, "pages": [{"remove": [{"id": 5}]}]},
    {**SPEC, "if_hash": SHA, "pages": [{"remove": [{"id": 5, "kind": "hologram"}]}]},
    {**SPEC, "if_hash": SHA, "pages": [{"remove": [{"id": 5, "kind": "note", "why": "x"}]}]},
    {**SPEC, "if_hash": SHA, "pages": [{"remove": []}]},
])
def test_removal_spec_errors(spec):
    result = run_json("draftsman-drawing-plan", [{"desired": spec, "observed": OBSERVED, "native_sha256": SHA}])[0]
    assert "error" in result and "operations" not in result, result


def test_remove_item_goes_through_the_native_page_items_collection():
    assert 'case "remove_item":' in ACTIONS and "page.Items.Remove(removed)" in ACTIONS
    assert "catch (DraftsmanDrawingRefusal refusal) { throw new ApiException(409, refusal.Code" in ACTIONS


def test_apply_second_plan_checks_the_spec_without_its_removals():
    # After a removal the document hash moved and the removed ids are gone: the apply's second plan (the idempotence
    # check) is the spec without its remove lists and if_hash; the same remove list sent again is refused as stale.
    after = {"source_pcb": OBSERVED["source_pcb"], "pages": [
        {**page, "items": [item for item in page["items"] if item["id"] != 5]} if page["index"] == 1 else page
        for page in OBSERVED["pages"]]}
    moved = "sha256:" + "cd" * 32
    spec = {**SPEC, "if_hash": SHA, "pages": [{"items": [], "remove": [{"id": 5, "kind": "note"}]}]}
    assert _plan(desired=spec, observed=after, native_sha256=moved, converged=True)["operations"] == []
    assert _plan(desired=spec, observed=after, native_sha256=moved)["code"] == "DRAFTSMAN_DRAWING_IF_HASH_STALE"
    assert "var second = BuildPlan(client, input with { Desired = converged, DesiredHash = ProviderDocuments.QualifiedHash(converged) });" in ACTIONS
    assert "DraftsmanDrawingCore.Converged(input.Desired)" in ACTIONS


def test_catalogue_lists_source_view_missing_for_plan_and_apply():
    import json
    params = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))["actions"]
    for action in ("design.draftsman.drawing.plan", "design.draftsman.drawing.apply"):
        assert params[action]["errors"].get("DRAFTSMAN_SOURCE_VIEW_MISSING") == 409, action
