"""Source assertions for workspace.open_project (operator-visible project open, kept after the job)."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"


def test_open_project_is_registered_and_dispatched():
    catalog = (POC / "CapabilityCatalog.cs").read_text()
    assert 'new("workspace.open_project", "workspace", "available", false,' in catalog
    dispatch = (POC / "ManagedActions.cs").read_text()
    assert '"workspace.open_project" => WorkspaceActions.OpenProject(client, parameters),' in dispatch


def test_open_project_uses_native_shown_open_and_retains_the_project():
    source = (POC / "WorkspaceActions.cs").read_text()
    body = source[source.index("internal static object OpenProject("):source.index("OpenShownDocument(IClient client, string kind")]
    assert 'JsonFields.Only(parameters, "workspace.open_project params", "project_path", "compile");' in body
    assert "RequireAllowedPath(" in body
    assert "workspace.DM_OpenProject(path, true)" in body
    assert "DM_LoadDocument" in body and "DM_Compile()" in body
    assert "AutomationModule.RetainNativeDependencyPaths([.. retained]);" in body


def test_open_project_clears_only_the_compile_transient_dirty_flag():
    source = (POC / "WorkspaceActions.cs").read_text()
    body = source[source.index("internal static object OpenProject("):source.index("OpenShownDocument(IClient client, string kind")]
    assert "CaptureCompileSource(client, sheet, false)" in body and "VerifyCompileTransient(client, guard)" in body
    assert body.index("CaptureCompileSource(") < body.index("opened.DM_Compile()") < body.index("VerifyCompileTransient(")
    assert "modified_before_compile = modifiedBeforeCompile" in body
