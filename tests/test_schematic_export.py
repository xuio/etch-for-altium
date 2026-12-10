"""schematic.export (S18): schematic DWG/DXF through a project OutJob's 'AutoCAD dwg/dxf Schematic' output, never the
interactive SchDwgUtility File > Export dialog. Source checks over the plugin code plus the OutJob family member."""
from pathlib import Path

from test_outjob_output_families import _check, _members

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native" / "managed-plugin" / "src"
BODY = (SRC / "Etch.Plugin" / "SchematicExchangeActions.cs").read_text(encoding="utf-8")


def test_action_is_registered_everywhere():
    assert '"schematic.export" => SchematicExchangeActions.Export(client, parameters)' in (SRC / "Etch.Plugin" / "ManagedActions.cs").read_text(encoding="utf-8")
    catalog = (SRC / "Etch.Plugin" / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    line = next(l for l in catalog.splitlines() if 'new("schematic.export",' in l)
    assert len(line.split('false, "', 1)[1].rstrip('"),')) <= 58
    assert 'SchematicExchangeActions.cs' in (SRC / "Etch.Worker" / "Etch.Worker.csproj").read_text(encoding="utf-8")
    assert "'schematic.export': _d('read'" in (ROOT / "src" / "etch_for_altium" / "etch_mcp_capabilities.py").read_text(encoding="utf-8")


def test_params_are_validated_before_any_altium_call():
    run = BODY.index("OutJobActions.Run(")
    for code in ("SCH_EXPORT_FORMAT_UNSUPPORTED", "SCH_EXPORT_PATH_NOT_SCHDOC", "SCH_EXPORT_NEEDS_OUTJOB"):
        assert 0 < BODY.index(code) < run, code
    assert '"format", "path", "project_path", "outjob_path", "out_dir", "output_medium", "variant_name"' in BODY
    # S18-DWG2: DXF dropped; the output's DWG/DXF choice has no typed or settings route (no record field known).
    assert 'Formats = ["dwg"]' in BODY


def test_route_is_the_outjob_never_a_process_or_dialog():
    assert "RunProcess" not in BODY and "ExportToDwg" not in BODY and "ActionDialogPolicy" not in BODY
    assert 'route = "outjob"' in BODY and "outjob.outputs.apply" in BODY


def test_source_is_hashed_around_the_run_and_files_are_read_back():
    run = BODY.index("OutJobActions.Run(")
    assert BODY.index("var sourceBefore = Hash(source)") < run < BODY.index("var sourceAfter = Hash(source)")
    assert "SCH_EXPORT_MUTATED_FILE" in BODY and "NativeDxfImport.ReadContent" in BODY
    for code in ("SCH_EXPORT_MISSING", "SCH_EXPORT_FORMAT_MISMATCH", "SCH_EXPORT_EMPTY"):
        assert code in BODY


def test_schematic_dxf_member_reads_every_sheet_and_matches_its_readback_name():
    member = _members()[("mcad", "schematic-dxf")]
    assert member["medium"] == "Folder Structure"
    rows = _check(cases=[{"family": "mcad", "type": "schematic-dxf", "natives": ["AutoCAD dwg/dxf Schematic", "AutoCAD SCH", "AutoCAD PCB"]}])["cases"]
    assert rows[0]["same_generator"] == [True, True, False]


def test_param_drift_has_no_schematic_export_row():
    """s18dwg1 gate red: the missing-outjob check read as a listed-rejected outjob_path."""
    import importlib.util
    spec = importlib.util.spec_from_file_location("param_drift_s18", ROOT / "scripts/param_drift.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    assert [row for row in module.rows() if row[1] == "schematic.export"] == []


def test_documents_the_outputer_opens_are_declared_for_the_lifecycle():
    """S18-DWG-LIVE1 a153c26a: the outputer opened a project document that was not declared
    (UNEXPECTED_DOCUMENT_OPENED); documents opened by the run under the project folder are leased, so
    reconciliation closes them as job-owned."""
    run = BODY.index("OutJobActions.Run(")
    assert BODY.index("var openBefore = OpenDocumentPaths(client)") < run
    lease = BODY.index("AutomationModule.LeaseDocumentPaths(")
    assert lease > run and "OpenDocumentPaths(client)" in BODY[run:lease]
    assert "finally" in BODY[run:lease + 200]
    assert "IsUnder(path, projectFolder)" in BODY


def test_dwg_header_is_checked_before_the_entity_readback():
    assert "SCH_EXPORT_NOT_DWG" in BODY and "AcadVersion(" in BODY
    assert BODY.index("SCH_EXPORT_NOT_DWG") < BODY.index("NativeDxfImport.ReadContent")
    assert "acad_version" in BODY


def _close_selection():
    start = BODY.index("internal static OpenDocument[] JobOpenedToClose(")
    return BODY[start:BODY.index("\n    }\n", start)]


def test_virtual_source_document_is_closed_by_exact_name_and_server():
    """S18-DWG-LIVE2 507fe972: the outputer's virtual SCH document "[Project Physical Documents]" (no file) was
    reconciled as UNEXPECTED_DOCUMENT_OPENED; the folder-based lease never matches it. schematic.export closes it
    itself, matched by exact server + exact name (ordinal), only when the run opened it and it is unmodified."""
    assert 'VirtualSourceServer = "SCH"' in BODY
    assert 'VirtualSourceName = "[Project Physical Documents]"' in BODY
    selection = _close_selection()
    assert "VirtualSourceName, StringComparison.Ordinal" in selection
    assert "VirtualSourceServer, StringComparison.OrdinalIgnoreCase" in selection
    assert "!document.Modified" in selection and "before.Any(" in selection
    assert "IsUnder" not in selection and "StartsWith" not in selection


def test_outjob_document_the_run_opened_is_closed_so_cleanup_leaves_none():
    """S18-DWG-LIVE2: S18.OutJob stayed open as a free document after the export; the OutJob the run opened
    (exact full path, not open before) is closed in the same finally, after the lease, before any readback."""
    assert "outjobPath, StringComparison.OrdinalIgnoreCase" in _close_selection()
    run = BODY.index("OutJobActions.Run(")
    assert BODY.index("var documentsBefore = OpenDocuments(client)") < run
    lease = BODY.index("AutomationModule.LeaseDocumentPaths(")
    close = BODY.index("CloseJobOpenedDocuments(client, documentsBefore, outjobFull)")
    assert run < lease < close < BODY.index("var sourceAfter = Hash(source)")
    assert "IClientHelper.CloseDocument(client," in BODY
