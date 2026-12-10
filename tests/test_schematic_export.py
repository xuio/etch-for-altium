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
    assert 'Formats = ["dwg", "dxf"]' in BODY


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
