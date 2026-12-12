"""project.import: a foreign design becomes a new Altium project through the typed ImporterManager controller
(CreateImporterFile, Analyze, Import) with etch's own status handler and log, never through a wizard or options
dialog, and only into a new or empty candidate folder."""
from __future__ import annotations

import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "ProjectImportActions.cs").read_text(encoding="utf-8")


def _body() -> str:
    start = SOURCE.index("internal static object Import(IClient client, JsonElement parameters)")
    return SOURCE[start:SOURCE.index("private static void Destroy(", start)]


def test_action_is_dispatched_catalogued_and_declared():
    assert '"project.import" => ProjectImportActions.Import(client, parameters)' in (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    assert 'new("project.import", "project", "available", true,' in (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    assert "ProjectImportActions.cs" in (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    from etch_for_altium.etch_mcp_capabilities import ACTIONS
    entry = ACTIONS["project.import"]
    assert entry["effect"] == "write-design"
    assert set(entry["params"]) == {"format", "source_paths", "output_directory", "project_name"}
    actions = json.loads((ROOT / "generated/actions.json").read_text(encoding="utf-8"))
    assert "project.import" in json.dumps(actions)


def test_never_opens_the_wizard_or_its_options():
    for call in (".EditOptions(", ".DisplayDialog(", ".ImportFile("):
        assert call not in SOURCE
    body = _body()
    assert body.index("CreateImporterFile(source)") < body.index(".Analyze(status)") < body.index(".Import(status, log.AddSection(")


def test_refuses_before_writing():
    body = _body()
    first_write = body.index("Directory.CreateDirectory(outputDirectory)")
    for guard in ('"CANDIDATE_REQUIRED"', '"OUTPUT_DIRECTORY_NOT_EMPTY"', '"IMPORTER_CANNOT_IMPORT_FILE"', '"IMPORTER_FILE_CREATE_FAILED"',
                  "ServerConfig.IsCandidateOrDaily(outputDirectory)"):
        assert body.index(guard) < first_write, guard
    assert body.index('"IMPORTER_FILE_CREATE_FAILED"') < body.index("CreateProjectFile(")


def test_only_live_proven_formats_are_accepted():
    controllers = SOURCE[SOURCE.index("Controllers = new("):SOURCE.index("Unproven = new(")]
    assert '["eagle"] = "EAGLE"' in controllers
    for fmt in ("kicad", "pads", "orcad"):
        assert f'["{fmt}"]' not in controllers
    unproven = SOURCE[SOURCE.index("Unproven = new("):SOURCE.index("private static readonly string[] DesignExtensions")]
    assert '["kicad"]' in unproven and "CreateImporterFile returns no importer file" in unproven


def test_handler_and_log_are_public_com_objects_without_native_addresses():
    for name in ("ImportStatusHandler : RT_Importer.IHandler_Status", "ImportLogReport : RT_Importer.ILogReport",
                 "ImportLogSection : RT_Importer.ILogSection", "ImportLogReportOption : RT_Importer.ILogReportOption"):
        head = SOURCE[:SOURCE.index("public sealed class " + name)]
        assert head.rstrip().endswith("[ClassInterface(ClassInterfaceType.None)]") and "[ComVisible(true)]" in head[-120:]
    assert "public nint I_ObjectAddress() => 0;" in SOURCE
    assert "MaxEntries = 500" in SOURCE                                # the log in the result stays bounded


WIZARD = (PLUGIN / "ImportWizardDriver.cs").read_text(encoding="utf-8")
COMPARE_CONFIRM_ALIAS = "sha256:9c89d78d164305fe592fc79ef41139a5c96196bb4de79b4bf6d12b09eb485ea5"


def test_import_wizard_never_answers_a_confirm():
    # No Yes press is reachable: no Yes caption, no declared message-box structure, no session press call.
    assert "&Yes" not in WIZARD and "HandleDeclared" not in WIZARD and "TMessageForm" not in WIZARD
    assert "CancelConfirm" not in WIZARD
    profiles = json.loads((ROOT / "config/dialog-structural-identities.json").read_text(encoding="utf-8"))["profiles"]
    # The only audited "Confirm" Yes/No structure is project.documents.compare's (RECOVER1F, answered No),
    # reachable solely through its content alias, which the wizard never names.
    confirms = [p for p in profiles if p["class_name"] == "TMessageForm" and p["normalized_title"] == "Confirm"
                and any("&Yes" in row or "\\u0026Yes" in row for row in p["skeleton"])]
    assert [p["aliases"] for p in confirms] == [[COMPARE_CONFIRM_ALIAS]]
    assert COMPARE_CONFIRM_ALIAS not in WIZARD and confirms[0]["sha256"] not in WIZARD
    # Cancel closes every other window with WM_CLOSE and presses only the wizard's own Cancel.
    cancel = WIZARD[WIZARD.index("internal static async Task<string> Cancel("):WIZARD.index("internal static string CloseForeign(")]
    assert 'FindButton(page, "Cancel")' in cancel and "CloseForeign(armed, window)" in cancel
    close = WIZARD[WIZARD.index("internal static string CloseForeign("):WIZARD.index("private static string PressExactControl(")]
    assert "PostMessage(other, WmClose, 0, 0)" in close and "BmClick" not in close and "LButton" not in close
    assert 'ForeignWindowPolicy = "close-unpressed-cancel-fail"' in WIZARD


def test_import_wizard_row_selection_uses_the_tree_lists_input_and_reads_it_back():
    select = WIZARD[WIZARD.index("internal static string SelectRow("):WIZARD.index("private static void PostKey(")]
    assert "SelectionItemPattern" not in select                  # UIA Select() does not move the focused row
    assert 'value.Class == "TdxTreeList"' in select and "ScreenToClient(tree" in select
    assert "PostMessage(tree, WmLButtonDown" in select
    assert 'internal static bool RowIs(nint window, string text) => SelectedRow(window) == text;' in WIZARD
    assert 'KiCadRow = "KiCad Design Files"' in WIZARD
    rows = WIZARD[WIZARD.index("internal static Row[] ImporterRows("):WIZARD.index("internal static string? SelectedRow(")]
    assert '"Grid_Importer"' in rows and '"TreeNode " + element.Name' in rows and "IsSelected" in rows


def test_kicad_stays_refused_with_the_mapped_reason():
    unproven = SOURCE[SOURCE.index("Unproven = new("):SOURCE.index("private static readonly string[] DesignExtensions")]
    assert "separate WinForms window, the KiCad Import Wizard" in unproven and "file dialog" in unproven and "host plugin built with that rule" in unproven
