"""COMPILE-UNLEASED (COMPILEX2): read actions that resolve a possibly hidden project compile through the one shared,
leased, guarded compile (WorkspaceActions.CompileLeased), never a bare project.DM_Compile() on unloaded, unleased sheets
(the COMPILE-EXPLAIN-DIVERGE pattern: vacuous graph and UNEXPECTED_DOCUMENT_OPENED)."""
from pathlib import Path
import re

PLUGIN = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
LEASED = "WorkspaceActions.CompileLeased(project)"


def method(file_name, signature):
    source = (PLUGIN / file_name).read_text(encoding="utf-8")
    match = re.search(r"static [^\n(]*\b" + re.escape(signature) + r"\(", source)
    assert match, (file_name, signature)
    body = source[match.start():]
    return body[:body.index("\n    }\n")]


def assert_leased(sites):
    for file_name, signature in sites:
        body = method(file_name, signature)
        assert "project.DM_Compile()" not in body, (file_name, signature)
        assert LEASED in body, (file_name, signature)


def test_shared_helper_leases_and_uses_the_guarded_route():
    helper = method("WorkspaceActions.cs", "CompileLeased")
    assert "AutomationModule.LeaseDocumentPaths(" in helper and ".Append(projectPath)" in helper
    assert "Compile(client," in helper and 'load_mode = "loaded"' in helper and "DM_Compile()" not in helper
    snapshot = (PLUGIN / "ProjectSnapshotActions.cs").read_text(encoding="utf-8")
    guarded = snapshot[snapshot.index("private static bool GuardedFullCompile("):][:300]
    assert "WorkspaceActions.CompileLeased(project, client)" in guarded


def test_bom_reads_compile_leased():
    assert_leased([("BomActions.cs", "Inspect"), ("BomValidationActions.cs", "Validate")])


def test_project_and_pcb_reads_compile_leased():
    assert_leased([("ProjectReviewActions.cs", "Run"), ("CrossProbeActions.cs", "Inspect"),
                   ("SwapOptimizerActions.cs", "Probe"), ("UpgradeGateActions.cs", "Run"),
                   ("PcbAdvancedActions.cs", "XSignalClasses"), ("MultiBoardSystemActions.cs", "ChildConnectors")])


def test_compiled_source_helpers_compile_leased():
    assert_leased([("PinTerminalSources.cs", "HuntCompiled"), ("PinTerminalSources.cs", "ReadCompiled"),
                   ("DocumentCompareActions.cs", "Compile")])


# COMPILEX3: write/apply actions that resolve a possibly hidden project compile inside their one action lease (the
# lifecycle session's declared set) through the same helper, in place, so backup/journal order stays unchanged.
WRITE_LEASED = "WorkspaceActions.CompileLeased(project, client)"


def assert_write_leased(sites):
    for file_name, signature, count in sites:
        body = method(file_name, signature)
        assert "project.DM_Compile()" not in body, (file_name, signature)
        assert body.count(WRITE_LEASED) == count, (file_name, signature)


def test_bom_and_outjob_writes_compile_leased():
    assert_write_leased([("BomActions.cs", "Apply", 1), ("OutJobActions.cs", "CreateActiveBom", 1)])


def test_variant_writes_compile_leased():
    assert_write_leased([("VariantMirrorActions.cs", "Pull", 1), ("VariantStateActions.cs", "Apply", 1)])


def test_design_writes_compile_leased():
    assert_write_leased([("SwapOptimizerActions.cs", "Run", 1), ("SheetDrawingPlanActions.cs", "Apply", 1),
                         ("LibraryModelActions.cs", "BoardExportProbe", 2)])


def test_write_compile_keeps_journal_order():
    # The variant journal is stamped "mutating" before the post-mutation compile; the compile stays after it.
    body = method("VariantStateActions.cs", "Apply")
    assert body.index('journal["status"] = "mutating"') < body.index(WRITE_LEASED)
    bom = method("BomActions.cs", "Apply")
    assert bom.index("Backup(p)") < bom.index(WRITE_LEASED) < bom.index('phase = "readback"')


def test_already_leased_write_sites_are_left_alone():
    # Plan/Apply hold SchematicSourcesLoaded (leased, loaded); SystemApply leases project, MbsDoc and children.
    assert "new SchematicSourcesLoaded(client, project, openAtJobStart)" in method("PcbEcoActions.cs", "Plan")
    assert "new SchematicSourcesLoaded(client, WorkspaceActions.ResolveProject(parameters))" in method("PcbEcoActions.cs", "Apply")
    assert "AutomationModule.LeaseDocumentPaths(children)" in method("MultiBoardSystemActions.cs", "SystemState")
