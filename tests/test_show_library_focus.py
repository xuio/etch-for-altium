"""design.show accepts PcbLib/SchLib targets (footprint/symbol), and ipc_footprint.finalize_focused saves only when the
PCB server's current library is the focused PcbLib."""
import json
import subprocess

import pytest

from providerdata_cli import ensure_cli


def _rules(*args: str) -> dict:
    run = subprocess.run(["dotnet", str(ensure_cli()), "review-rules", *args], capture_output=True, text=True, check=True)
    return json.loads(run.stdout)


@pytest.mark.parametrize("path, kind, allowed", [
    (r"C:\w\L.PcbLib", "pcblib", ["footprint"]),
    (r"C:\w\L.SCHLIB", "schlib", ["symbol"]),
    (r"C:\w\B.PcbDoc", "pcb", ["net", "pad", "component", "primitive", "drc-violation", "locator"]),
    (r"C:\w\S.SchDoc", "sch", ["schematic-pin", "schematic-component", "locator"]),
    (r"C:\w\A.WirDoc", "wir", ["document"]),
    (r"C:\w\L.LdrDoc", None, []),
    (r"C:\w\P.PrjPcb", None, []),
])
def test_show_document_kinds_and_target_kinds(path, kind, allowed):
    verdict = _rules("--path", path)
    assert verdict["show_kind"] == kind and verdict["show_allowed"] == allowed


def test_finalize_refuses_when_the_current_library_is_not_the_focused_one():
    assert _rules("--focused", "/w/A.PcbLib", "--library", "/w/a.pcblib")["library_problem"] is None
    assert "not the focused PcbLib" in _rules("--focused", "/w/A.PcbLib", "--library", "/w/B.PcbLib")["library_problem"]
    assert "no file path" in _rules("--focused", "/w/A.PcbLib", "--library", "")["library_problem"]


@pytest.mark.parametrize("path, native", [
    (r"C:\w\A.WirDoc", "HarnessWiringDiagram"),
    (r"C:\w\A.WIRDOC", "HarnessWiringDiagram"),
    (r"C:\w\L.LdrDoc", None),
    (r"C:\w\P.PrjPcb", None),
    (r"C:\w\x.txt", None),
])
def test_show_document_opens_a_wiring_diagram_and_still_refuses_unknown_kinds(path, native):
    """SHOWWIR1: workspace.show_document falls back to the wiring-diagram kind for .WirDoc only."""
    assert _rules("--path", path)["show_document_native_kind"] == native


def test_show_sources_route_wirdoc_through_the_native_open():
    from pathlib import Path
    src = Path(__file__).resolve().parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin"
    show = (src / "ShowActions.cs").read_text()
    workspace = (src / "WorkspaceActions.cs").read_text()
    assert "allowed = ShowTargetKinds.Extensions" in show
    assert "wiring ? ShowTargetKinds.WiringNativeKind" in show and "ShowWiringDocument(document, target)" in show
    assert "KnownDocumentKind(path) ?? ShowTargetKinds.ShowDocumentNativeKind(path) ?? throw" in workspace
