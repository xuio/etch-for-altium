"""Source assertions for project.documents.compare (DocumentCompareActions.cs)."""
from pathlib import Path
import json

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "DocumentCompareActions.cs").read_text()


def test_contract_params_and_codes():
    assert ('JsonFields.Only(parameters, "project.documents.compare params", "first_path", "second_path", '
            '"first_project_path", "second_project_path", "report_path", "detail", "max_rows", "mode")') in SOURCE
    assert 'JsonFields.Require(parameters, "first_path", "second_path", "first_project_path")' in SOURCE
    for code in ["COMPARE_MAX_ROWS_INVALID", "COMPARE_DOCUMENT_KIND_UNSUPPORTED", "COMPARE_SAME_DOCUMENT",
                 "COMPARE_DOCUMENT_NOT_IN_PROJECT", "COMPARE_MUTATED_FILE", "PROJECT_COMPILE_FAILED", "FILE_NOT_FOUND",
                 "COMPARE_MODE_INVALID", "COMPARE_REPORT_MISSING"]:
        assert f'"{code}"' in SOURCE, code


def test_native_comparator_compare_only_and_no_eco():
    # The two-document overload of Altium's comparator, compare-only; never the ECO executor or a UI chooser.
    assert "new ProjectHelper().DoCompare((RT_Workspace.IDocument)documentA, (RT_Workspace.IDocument)documentB," in SOURCE
    assert 'physical ? AltiumEnum.Value<TCompareMode>("eCompareOnlyPhysical") : AltiumEnum.Value<TCompareMode>("eCompareOnly")' in SOURCE
    for banned in ["ExecuteSelected", "Action_PerformECOs", "SetSynchronizeDecision", "RunProcess", "ShowDifferences"]:
        assert banned not in SOURCE, banned
    # Typed records come from the one shared describer (pcb.eco.preview / design.sync.check).
    assert "PcbEcoActions.Describe(differences, service)" in SOURCE


def test_read_only_hash_guard_covers_documents_and_projects():
    capture = SOURCE.index("ProjectFileGuard.Capture([firstPath, secondPath, firstProjectPath, secondProjectPath], [firstProjectPath, secondProjectPath])")
    logical = SOURCE.index("guard.Guard(LogicalPaths(projectA).Concat(LogicalPaths(projectB)))")
    compile_ = SOURCE.index('Compile(projectA, "first_project_path")')
    compare = SOURCE.index("new ProjectHelper().DoCompare(")
    # RECOVER1: compile rewrote c\B Bench1R.PrjPcbStructure; side files are restored in a finally, then checked.
    settle = SOURCE.index("settled = guard.Settle();")
    assert capture < logical < compile_ < compare < settle
    assert SOURCE.rindex("finally", 0, settle) > compare
    refusal = SOURCE.index('"COMPARE_MUTATED_FILE"')
    assert settle < refusal and "if (!settled.Clean)" in SOURCE
    assert 'reply["restored_project_files"]' in SOURCE
    core = (ROOT / "native/managed-plugin/src/Etch.Plugin/ProjectFileGuard.cs").read_text()
    assert '[".PrjPcbStructure", ".PrjPcbVariants", ".PrjPcbSettings"]' in core
    assert "OutputFolderCore.RefuseDesignFile(reportPath, \"report_path\")" in SOURCE


def test_compact_rows_default_and_detail_switch():
    assert 'columns = new[] { "id", "kind", "first", "second", "descriptor" }' in SOURCE
    assert "rows = detail ? null : rows" in SOURCE and "differences = detail ? items : null" in SOURCE
    assert "DefaultMaxRows = 200" in SOURCE and "truncated = !detail && records.Length > maxRows" in SOURCE
    # object1_* is the first document's side, object2_* the second's.
    assert 'Name(fields, "object1_"), Name(fields, "object2_")' in SOURCE


def test_registered_everywhere():
    assert '"project.documents.compare" => DocumentCompareActions.Compare(client, parameters)' in (PLUGIN / "ManagedActions.cs").read_text()
    assert 'new("project.documents.compare", "project", "available", false,' in (PLUGIN / "CapabilityCatalog.cs").read_text()
    assert 'Include="..\\Etch.Plugin\\DocumentCompareActions.cs"' in (PLUGIN.parent / "Etch.Worker/Etch.Worker.csproj").read_text()
    actions = json.loads((ROOT / "generated/actions.json").read_text())
    assert "project.documents.compare" in json.dumps(actions)
    from etch_for_altium.etch_mcp_capabilities import ACTIONS  # noqa: PLC0415
    assert "read" in json.dumps(ACTIONS["project.documents.compare"])


def test_same_project_pair_refused_before_native_compare():
    # Altium's comparator raises a modal Error on its main thread and never returns when both documents
    # belong to one project (live: identical copies and two different PcbDocs alike), so refuse first.
    assert '"COMPARE_SAME_PROJECT_UNSUPPORTED"' in SOURCE
    refuse = SOURCE.index("if (ReferenceEquals(projectA, projectB))")
    assert SOURCE.index("var projectB =") < refuse < SOURCE.index("new PcbEcoActions.SchematicSourcesLoaded(client, projectA)")
    assert refuse < SOURCE.index("new ProjectHelper().DoCompare(")
    assert "second_project_path" in SOURCE[refuse:refuse + 900] and "copy the project folder" in SOURCE[refuse:refuse + 900]
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text()
    line = next(row for row in catalog.splitlines() if 'new("project.documents.compare"' in row)
    assert "COMPARE_SAME_PROJECT_UNSUPPORTED" in line and "second_project_path" in line


def test_physical_mode_is_default_document_to_document():
    # Live (P09-COMPARE-PROBE1): with both projects passed, eCompareOnly runs Altium's logical
    # project-vs-project netlist synchronizer and ignores the two documents (a floating net label or an
    # overlay text = 0 differences). The document comparators run only in eCompareOnlyPhysical with null
    # projects (Prepare_DocumentToDocument), so physical is the default; logical stays an explicit option.
    assert 'var mode = JsonFields.String(parameters, "mode") ?? "physical";' in SOURCE
    assert 'if (mode is not ("physical" or "logical"))' in SOURCE
    assert 'var physical = mode == "physical";' in SOURCE
    call = SOURCE[SOURCE.index("new ProjectHelper().DoCompare("):]
    call = call[:call.index(";")]
    assert "physical ? null : (RT_Workspace.IProject)projectA, physical ? null : (RT_Workspace.IProject)projectB" in call
    assert "compareMode" in call
    assert "compare_mode = mode," in SOURCE


def test_identical_only_from_difference_count():
    # DoCompare returns true only after edit/ECO steps; false is the normal compare-only return.
    assert "var differenceCount = records.Length;" in SOURCE
    assert "identical = differenceCount == 0," in SOURCE
    assert "difference_count = differenceCount," in SOURCE
    assert "comparison_returned = returned," in SOURCE
    verdict = SOURCE[SOURCE.index("var differenceCount = records.Length;"):SOURCE.index("result = new")]
    assert "returned" not in verdict
    assert "identical = records.Length == 0" not in SOURCE


def test_missing_report_is_error_only_with_differences():
    guard = 'if (differenceCount > 0 && !File.Exists(reportPath))'
    assert guard in SOURCE
    assert '"COMPARE_REPORT_MISSING"' in SOURCE[SOURCE.index(guard):SOURCE.index(guard) + 400]
    assert "report_path = File.Exists(reportPath) ? reportPath : null," in SOURCE


def test_mode_documented_in_catalog():
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text()
    line = next(row for row in catalog.splitlines() if 'new("project.documents.compare"' in row)
    assert "eCompareOnlyPhysical" in line and "mode=logical" in line and "COMPARE_REPORT_MISSING" in line


def test_closes_only_projects_it_opened_before_settle():
    # RECOVER1C (par8): the job lifecycle closed the compiled, modified project through Altium's save prompt and
    # PrjPcbStructure was rewritten after Settle. The action closes the projects it loaded itself, unsaved, before Settle.
    opened = SOURCE.index("ProjectFileGuard.OpenedByAction([firstProjectPath, secondProjectPath], RegisteredProjects())")
    resolve = SOURCE.index("WorkspaceActions.ResolveProject(")
    close = SOURCE.index("CloseUnsaved(client, path)")
    settle = SOURCE.index("settled = guard.Settle();")
    assert opened < resolve < close < settle
    assert SOURCE.rindex("finally", 0, close) > resolve
    assert SOURCE.index('"COMPARE_PROJECT_CLOSE_FAILED"') > settle
    body = SOURCE[SOURCE.index("private static string[]? CloseUnsaved("):]
    assert body.index("open.SetModified(false)") < body.index("WorkspaceActions.CloseProject(client,")
    assert "DoFileSave" not in body and "SaveDocument" not in body
    assert 'reply["closed_projects"]' in SOURCE and 'reply["resource_actuals"]' in SOURCE
