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
