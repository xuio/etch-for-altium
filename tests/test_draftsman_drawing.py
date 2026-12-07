"""Draftsman drawings through the typed, metadata-public Draftsman model (DraftsmanDrawingActions.cs) and the
Altium-free drawing planner (DraftsmanDrawingCore.cs)."""
from __future__ import annotations

from pathlib import Path

from providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "native/managed-plugin"
ACTIONS = (NATIVE / "src/Etch.Plugin/DraftsmanDrawingActions.cs").read_text()

SPEC = {"schema": "org.etch.draftsman-drawing", "version": "1.0.0", "pages": [
    {"items": [{"kind": "assembly-view", "side": "Top", "at_mm": [40, 150.00049]},
               {"kind": "bom", "side": "all"},
               {"kind": "note", "lines": ["NOTES", "1. IPC-A-610 class 2."]}]},
    {"items": [{"kind": "fabrication-view", "side": "bottom"}, {"kind": "drill-table"}]}]}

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
                   ("add_item", 1, "note"), ("add_item", 2, "fabrication-view"), ("add_item", 2, "drill-table")]
    assert plan["operations"][4]["side"] == "top" and plan["operations"][4]["at_mm"] == [40.0, 150.0]
    assert plan["native_sha256"] is None and plan["content_hash"].startswith("sha256:")
    assert plan["summary"] == {"operation_count": 9, "creates": 8, "updates": 1}


def test_converged_items_plan_nothing_and_unnamed_items_stay():
    spec = {**SPEC, "pages": [SPEC["pages"][0], {"items": [{"kind": "fabrication-view", "side": "top"}]}]}
    plan = _plan(desired=spec, observed=OBSERVED, native_sha256="sha256:" + "0" * 64, pcb_path="C:\\work\\Board.PcbDoc")
    assert plan["operations"] == []


def test_changed_fields_become_updates_matched_by_kind_and_occurrence():
    plan = _plan(desired=SPEC, observed=OBSERVED, native_sha256="sha256:" + "0" * 64)
    assert plan["operations"] == [
        {"op": "update_item", "page": 2, "kind": "fabrication-view", "occurrence": 1, "id": 7, "set": {"side": "bottom"}},
        {"op": "add_item", "page": 2, "kind": "drill-table", "occurrence": 1}]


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
    catalog = (NATIVE / "src/Etch.Plugin/CapabilityCatalog.cs").read_text()
    assert 'new("design.draftsman.drawing.plan", "draftsman", "available", false,' in catalog
    assert 'new("design.draftsman.drawing.apply", "draftsman", "available", true,' in catalog
    worker = (NATIVE / "src/Etch.Worker/Etch.Worker.csproj").read_text()
    assert "DraftsmanDrawingActions.cs" in worker and "ETCH_DRAFTSMAN_TYPED" in worker
    mcp = (ROOT / "src/etch_for_altium/etch_mcp_capabilities.py").read_text()
    assert "'design.draftsman.drawing.plan'" in mcp and "'design.draftsman.drawing.apply'" in mcp
