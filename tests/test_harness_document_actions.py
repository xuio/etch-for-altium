"""Harness Design documents through public routes only (HarnessDocumentActions.cs)."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / "native/managed-plugin"
SOURCE = (ROOT / "src/Etch.Plugin/HarnessDocumentActions.cs").read_text()


def test_kinds_are_altiums_own_editor_window_kinds():
    assert '["wiring-diagram"] = ("HarnessWiringDiagram", ".WirDoc")' in SOURCE
    assert '["layout-drawing"] = ("HarnessLayoutDrawing", ".LdrDoc")' in SOURCE


def test_create_is_native_new_document_and_typed_membership_only():
    create = SOURCE[SOURCE.index("internal static object Create("):SOURCE.index("internal static object Inspect(")]
    assert "ProjectScaffoldActions.CreateNativeDocument(client, kind.Kind," in create
    assert "OutJobActions.AddDocuments(client," in create
    assert "AutomationModule.LeaseDocumentPaths([path]);" in create
    for forbidden in ("ReOverlay", "File.WriteAllBytes", "File.Copy", "SendInput", "PostMessage"):
        assert forbidden not in SOURCE, forbidden


def test_create_refuses_a_wiring_diagram_in_a_non_harness_project_before_any_write():
    create = SOURCE[SOURCE.index("internal static object Create("):SOURCE.index("internal static object Inspect(")]
    guard = create.index('HarnessWiringActions.RequireSupportedWiringProject(kindName == "wiring-diagram" ? JsonFields.String(parameters, "project_path") : null, path);')
    assert guard < create.index("AutomationModule.LeaseDocumentPaths([path]);") < create.index("ProjectScaffoldActions.CreateNativeDocument(")


def test_registered_in_dispatch_worker_and_mcp():
    assert '"harness.document.create" => HarnessDocumentActions.Create(client, parameters),' in (ROOT / "src/Etch.Plugin/ManagedActions.cs").read_text()
    assert "HarnessDocumentActions.cs" in (ROOT / "src/Etch.Worker/Etch.Worker.csproj").read_text()
    mcp = (ROOT.parents[1] / "src/etch_for_altium/etch_mcp_capabilities.py").read_text()
    assert "'harness.document.create'" in mcp and "'harness.document.inspect'" in mcp
