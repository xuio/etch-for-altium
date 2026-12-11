"""BATCH-FIX11: read-only actions leave every document as found (READONLY-SWEEP2 F1, READONLY-SWEEP3 F2-F4).

F1 design.pcb.census given a PrjPcb path opened it with kind PCB; Altium loaded the project and raised the
physical-annotation 'Warning' outside any dialog context (job a78cc181, DIALOG_POLICY_CONTEXT_MISMATCH, 235 s hang).
F2 schematic.pin.terminal.hunt and F3 schematic.port_refs.inspect opened sheets with a bare OpenDocument, so a flag
Altium set during/after the open was never recorded and the lifecycle could not close them (jobs 7847e0f6, 28e5f9c2,
MODIFIED_JOB_DOCUMENT_NOT_CLOSED). F4 design.state.inspect's connectivity scope set the PcbDoc flag and the guard's
restore refused it (action-not-allowed: the outermost action was not allowlisted; job 51cbd6bc).
"""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
CORE = ROOT / "native/managed-plugin/src/Etch.ProviderData/ReadOnlyFlagsCore.cs"


def _body(source: str, signature: str) -> str:
    start = source.index(signature)
    depth = 0
    for index in range(source.index("{", start), len(source)):
        depth += {"{": 1, "}": -1}.get(source[index], 0)
        if depth == 0:
            return source[start:index + 1]
    raise AssertionError(signature)


def _text(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def test_f1_census_refuses_a_non_pcbdoc_path_before_any_open():
    inspect = _body(_text("PcbCensusActions.cs"), "internal static object Inspect(")
    check = inspect.index('ApiException(400, "INVALID_PCBDOC_EXTENSION"')
    assert '.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase)' in inspect[:check]
    assert check < inspect.index("OpenDocument(")


def test_f2_pin_terminal_hunt_records_the_sheets_it_opens():
    hunt = _body(_text("PinTerminalActions.cs"), "private static HuntSheetResult HuntSheet(")
    assert 'OpenedModifiedDocuments.Open(client, "SCH", path)' in hunt
    assert "IClientHelper.OpenDocument(" not in hunt


def test_f3_port_refs_inspect_records_the_sheets_it_opens():
    inspect = _body(_text("SchematicDocumentActions.cs"), "object PortCrossRefsInspect(")
    assert 'OpenedModifiedDocuments.Open(client, "SCH", sheet)' in inspect
    assert "IClientHelper.OpenDocument(" not in inspect


def test_f4_design_state_inspect_may_restore_its_connectivity_refresh():
    core = CORE.read_text(encoding="utf-8")
    listed = set(re.findall(r'^\s+"([a-z0-9_.]+)",?$', core[core.index("RestoreActions"):core.index("RestoreAllowed")], re.M))
    assert "design.state.inspect" in listed
    state = _text("DesignStateActions.cs")
    assert "ConnectivityActions.InspectPcb(client" in state


def test_f5_pin_terminal_svg_hunt_records_the_sheets_it_opens():
    """F5 (job 99d466b5): the SVG hunt had the same bare open as F2."""
    hunt = _body(_text("PinTerminalSources.cs"), "internal static object HuntSvg(")
    assert 'OpenedModifiedDocuments.Open(client, "SCH", path)' in hunt
    assert "IClientHelper.OpenDocument(" not in hunt
