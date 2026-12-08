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
    (r"C:\w\P.PrjPcb", None, []),
])
def test_show_document_kinds_and_target_kinds(path, kind, allowed):
    verdict = _rules("--path", path)
    assert verdict["show_kind"] == kind and verdict["show_allowed"] == allowed


def test_finalize_refuses_when_the_current_library_is_not_the_focused_one():
    assert _rules("--focused", "/w/A.PcbLib", "--library", "/w/a.pcblib")["library_problem"] is None
    assert "not the focused PcbLib" in _rules("--focused", "/w/A.PcbLib", "--library", "/w/B.PcbLib")["library_problem"]
    assert "no file path" in _rules("--focused", "/w/A.PcbLib", "--library", "")["library_problem"]
