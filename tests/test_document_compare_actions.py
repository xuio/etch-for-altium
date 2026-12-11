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
    assert "new[] { firstPath, secondPath, firstProjectPath, secondProjectPath }.Distinct(" in SOURCE
    guard_before = SOURCE.index("var before = guarded.ToDictionary(")
    compare = SOURCE.index("new ProjectHelper().DoCompare(")
    guard_after = SOURCE.index("var changed = guarded.Where(")
    assert guard_before < compare < guard_after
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


def test_non_corresponding_documents_refused_before_native_compare():
    # Live (par7, F25B/F25C): DoCompare opens a modal Confirm when the documents share no unique id
    # (TOP vs MCU; TOP.SchDoc holding MCU content); two copies of one sheet compare without it.
    core = (PLUGIN / "DocumentCompareCore.cs").read_text()
    assert '"COMPARE_DOCUMENTS_NOT_CORRESPONDING"' in core and "new ApiException(409, NotCorrespondingCode" in core
    assert "Altium" not in core.split("namespace Etch.Plugin;")[0].replace("using", "")  # Altium-free core
    assert "RequireCorresponding(kind, first, second, firstPath, secondPath)" in core  # Check() refuses through it
    check = SOURCE.index("DocumentCompareCore.Check(")
    assert SOURCE.index('var documentB = Document(projectB, secondPath, "second_path");') < check < SOURCE.index("new ProjectHelper().DoCompare(")
    assert "if (physical)" in SOURCE[check - 400:check]
    for project in ("src/Etch.Worker/Etch.Worker.csproj", "tools/PluginCoreTests/PluginCoreTests.csproj"):
        assert "DocumentCompareCore.cs" in (ROOT / "native/managed-plugin" / project).read_text(), project
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text()
    line = next(row for row in catalog.splitlines() if 'new("project.documents.compare"' in row)
    assert "COMPARE_DOCUMENTS_NOT_CORRESPONDING" in line


def test_compare_precheck_reports_counts_and_skip_reason():
    # Live (par7, F25C -> F25D): TOP vs MCU still opened the Confirm with the precheck in place; the job must
    # say whether the check ran (id counts) or was skipped (null id list = native document not loaded).
    core = (PLUGIN / "DocumentCompareCore.cs").read_text()
    assert "internal static CompareIdCheck Check(" in core and "internal static string ProgressText(" in core
    check = SOURCE.index("DocumentCompareCore.Check(")
    assert SOURCE.index('var documentB = Document(projectB, secondPath, "second_path");') < check < SOURCE.index("new ProjectHelper().DoCompare(")
    assert "JobProgress.Phase(DocumentCompareCore.ProgressText(" in SOURCE[check:check + 600]
    assert "precheck = " in SOURCE
    assert "UniqueIds(kind, firstPath, \"first\", out var firstSkip," in SOURCE


def test_compare_precheck_reports_document_unique_ids():
    # F25E: object unique ids overlap between TOP and MCU live (217/462, shared 31), so the job also reports
    # each schematic document's own unique id (ISch_Document.GetState_UniqueId) in the progress line + result.
    core = (PLUGIN / "DocumentCompareCore.cs").read_text()
    assert "string? FirstDocumentId = null, string? SecondDocumentId = null" in core
    assert "UniqueIds(kind, firstPath, \"first\", out var firstSkip, out var firstDocumentId)" in SOURCE
    assert "documentId = document.GetState_UniqueId()" in SOURCE
    assert "first_document_unique_id = precheck.FirstDocumentId" in SOURCE
