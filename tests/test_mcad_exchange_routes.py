"""MCAD exchange routes: pcb.export sends Parasolid/VRML/IDF through a project OutJob, the DXF refusal names the
outjob.outputs.apply route, and multiboard.assembly.export validates format and extension before opening anything."""
from __future__ import annotations

from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"


def _text(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def test_pcb_export_runs_mcad_formats_through_an_outjob_but_not_pdf3d():
    text = _text("PcbExchangeActions.cs")
    line = next(l for l in text.splitlines() if "OutJobFormats =" in l)
    for fmt in ("parasolid", "vrml", "idf"):
        assert f'"{fmt}"' in line
    assert "pdf3d" not in line


def test_dxf_refusal_points_at_the_mcad_dxf_output():
    text = _text("PcbExchangeActions.cs")
    hint = text[text.index('"DXF_EXPORT_NEEDS_OUTJOB"'):]
    hint = hint[:hint.index("});")]
    assert 'kind: \\"mcad\\", type: \\"dxf\\"' in hint
    assert "cannot create this outputer" not in hint


def test_mba_export_checks_format_and_extension_before_opening_the_assembly():
    text = _text("MbaExportActions.cs")
    body = text[text.index("internal static object Export("):]
    opened = body.index("MbaMirrorActions.Open(")
    for code in ("MBA_EXPORT_FORMAT_UNSUPPORTED", "MBA_EXPORT_EXTENSION_MISMATCH", "MBA_EXPORT_OUTPUT_EXISTS"):
        assert body.index(code) < opened
    assert '["step"] = ([".step", ".stp"]' in text and '["parasolid"] = ([".x_t"]' in text


def test_mba_export_leases_the_assembly_before_opening_it():
    # Live 2026-12-09: without the lease the job failed with DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED.
    body = _text("MbaExportActions.cs")
    body = body[body.index("internal static object Export("):]
    assert body.index("AutomationModule.LeaseDocumentPaths([path])") < body.index("MbaMirrorActions.Open(")


def test_mba_export_refuses_pdf3d_before_any_file_or_process_work():
    # Live 2026-12-09: ExportToPDF3D ignored FileName and opened Altium's 'Export File' save dialog.
    text = _text("MbaExportActions.cs")
    body = text[text.index("internal static object Export("):]
    refused = body.index('"MBA_EXPORT_FORMAT_DIALOG_BOUND"')
    assert body.index('if (format == "pdf3d")') < refused
    for later in ("Formats.TryGetValue(", "File.Delete(", "Directory.CreateDirectory(", "LeaseDocumentPaths(",
                  "MbaMirrorActions.Open(", "document.Export3D(", "Export3DStep("):
        assert refused < body.index(later), later
    assert "(\"ExportToPDF3D\"" not in text and '["pdf3d"]' not in text


def test_mba_export_dialog_bound_code_has_a_registry_entry():
    from etch_for_altium import etch_errors
    retryable, kind, reason = etch_errors.CODES["MBA_EXPORT_FORMAT_DIALOG_BOUND"]
    assert not retryable and kind is None and "step" in reason and "parasolid" in reason


def test_mba_export_writes_parasolid_through_the_typed_export3d_without_a_window():
    # Live 2026-12-10 probe (par4): IMBA_ServerDocument.Export3D(path, ePARASOLID) wrote a **ABCDEF file, no window.
    text = _text("MbaExportActions.cs")
    body = text[text.index("internal static object Export("):]
    assert 'document.Export3D(output, AltiumEnum.Value<MBA.TMBAExport3DFormat>("ePARASOLID"))' in body
    assert "TMBAExport3DFormat.e" not in text  # no enum number baked (ETCH001)
    for gone in ("ExportToXT", "ExportToSTEP", "MultiBoardAssembly:ExportPart", "NativeProcessPolicy.Dispatch(",
                 "ActionDialogPolicy.Start("):
        assert gone not in text, gone  # no menu process, no allowed window: the global monitor refuses any modal
    assert "sdk.Export3DStep(output, \"\")" in body


def test_mba_export_reads_the_output_header_back():
    text = _text("MbaExportActions.cs")
    assert '[".x_t"], "**ABCDEF")' in text and '[".step", ".stp"], "ISO-10303-21")' in text
    body = text[text.index("internal static object Export("):]
    assert body.index('"MBA_EXPORT_MISSING"') < body.index('"MBA_EXPORT_HEADER_MISMATCH"') < body.index('status = "exported"')
