"""pcb.import for formats without a headless native importer (IDF, IPC-2581) refuses before the board is opened,
focused or backed up, and says which native route exists. The Altium 26.12 census found IDF only as the PCB:Import
'IDF Board' menu entry (a modal file dialog), no IPC-2581 importer at all, and KiCad/EAGLE/OrCAD/PADS only as
ImporterManager controllers that build a new project."""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SOURCE = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbExchangeActions.cs").read_text(encoding="utf-8")


def _import_body() -> str:
    start = SOURCE.index("internal static object Import(IClient client, JsonElement parameters)")
    return SOURCE[start:SOURCE.index("internal static object Export(", start)]


def test_non_dxf_command_is_resolved_before_the_board_is_touched():
    body = _import_body()
    resolve = body.index("ResolveImportCommand(client, format, aliases)")
    for step in ("OpenDocument(", "ForegroundLease.ShowDocument(", "Backup(boardPath)", "AutomationModule.ReportActivity("):
        assert resolve < body.index(step), step
    assert 'format == "dxf" ? default(' in body                      # DXF keeps its own headless parser route
    assert "ResolveCommand(client, aliases)" not in body              # no second lookup inside the rollback block


def test_refusal_names_the_native_route_and_never_runs_the_wizard():
    helper = SOURCE[SOURCE.index("ResolveImportCommand(IClient client"):SOURCE.index("private sealed record DynamicImportEntry(")]
    assert '"HEADLESS_NATIVE_IMPORT_UNAVAILABLE"' in helper and "native_route = NativeImportRoutes.GetValueOrDefault(format)" in helper
    routes = SOURCE[SOURCE.index("NativeImportRoutes = new("):SOURCE.index("ProjectImporterControllers = new(")]
    assert '["idf"]' in routes and "IDF Board" in routes and '["ipc-2581"]' in routes
    assert routes.count("headless = false") == 2
    # The modal Importer Manager stays excluded from dispatch.
    assert 'string.Equals(id, "RunImporterManagerDialog", StringComparison.OrdinalIgnoreCase)' in SOURCE


def test_project_formats_point_at_their_importer_controller():
    controllers = SOURCE[SOURCE.index("ProjectImporterControllers = new("):SOURCE.index("OutJobFormats =")]
    for fmt, name in (("kicad", "KiCad"), ("eagle", "EAGLE"), ("orcad", "Orcad"), ("pads", "PADS")):
        assert f'["{fmt}"] = "{name}"' in controllers
    body = _import_body()
    assert "project_importer = ProjectImporterControllers.TryGetValue(format, out var controller)" in body
    for fmt in ("kicad", "eagle", "orcad", "pads"):
        assert f'["{fmt}"] = ["' not in SOURCE                          # not accepted as pcb.import formats
