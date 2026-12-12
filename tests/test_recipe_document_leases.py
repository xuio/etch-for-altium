"""Actions that open documents named by a recipe or a project (not by a *_path parameter) lease them first.

Regression (live 26.12): design.cross_probe.inspect opened the project's schematic sheets, and
logical.connectivity.apply opened its placement sheets and compiled the project, without telling the lifecycle;
both then failed DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED / UNEXPECTED_DOCUMENT_OPENED after the native work ran.
"""
from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"


def _block(name: str, start: str, end: str) -> str:
    source = (PLUGIN / name).read_text()
    return source[source.index(start):source.index(end)]


def test_cross_probe_leases_project_sheets_before_opening_them():
    block = _block("CrossProbeActions.cs", "private static JsonArray SchematicObjects(", "private static void WalkSch(")
    lease = block.index("AutomationModule.LeaseDocumentPaths(sources.Select(source => source.Path).ToArray());")
    # LOADMOD1: the open goes through the recorded job-open path (was GetDocumentByPath ?? OpenDocument).
    assert lease < block.index('OpenedModifiedDocuments.Open(client, "SCH", source.Path)')


def test_logical_connectivity_leases_sheets_and_project_documents():
    block = _block("LogicalConnectivityActions.cs", "internal static object Apply(", "private static object ApplySheet(")
    sheets = block.index("AutomationModule.LeaseDocumentPaths(sheetNames.Select(")
    assert sheets < block.index("ApplySheet(client, path,")
    lease = block.index("LeaseProjectDocuments(project);")
    assert block.index("WorkspaceActions.ResolveProject(") < lease < block.index("var compiled = project.DM_Compile();")


def test_logical_connectivity_pin_bind_compile_is_leased_too():
    source = (PLUGIN / "LogicalConnectivityActions.cs").read_text()
    assert source.count("LeaseProjectDocuments(project);") == 2
    for compile_at in (i for i in range(len(source)) if source.startswith("project.DM_Compile()", i)):
        assert source.rfind("LeaseProjectDocuments(project);", 0, compile_at) > source.rfind("ResolveProject(", 0, compile_at)
