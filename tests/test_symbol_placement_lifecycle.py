"""symbol.placement.apply declares every document it opens to the lifecycle (SymbolPlacementActions.cs).

Regression: the target sheet is derived from the placement recipe (sheet name + project folder), not from a
*_path parameter, so the lifecycle did not know it; a successful apply then failed with
DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED / UNEXPECTED_DOCUMENT_OPENED.
"""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SOURCE = (ROOT / "native/managed-plugin/src/Etch.Plugin/SymbolPlacementActions.cs").read_text()
APPLY = SOURCE[SOURCE.index("internal static object Apply("):SOURCE.index("private static object ApplySheet(")]


def test_sheets_are_leased_before_the_first_open():
    lease = APPLY.index("AutomationModule.LeaseDocumentPaths(groups.Select(group => group.Path).ToArray());")
    assert lease < APPLY.index("ApplySheet(client, path, libraryPath, objects)")
    # Every sheet is checked before any is leased or opened (no partial apply on a missing sheet).
    assert APPLY.index('"SHEET_NOT_FOUND"') < lease


def test_project_documents_are_leased_before_the_compile():
    lease = APPLY.index("AutomationModule.LeaseDocumentPaths(Enumerable.Range(0, project.DM_LogicalDocumentCount())")
    assert APPLY.index("WorkspaceActions.ResolveProject(") < lease < APPLY.index("project.DM_Compile()")


def test_pin_frame_check_only_counts_pins_altium_draws():
    """Live 2026-12-06: a resistor with two display modes failed SCHEMATIC_COMPONENT_PIN_FRAME_INVALID, because the
    alternate mode's pins lie outside the current mode's frame. Only current-mode, current-part pins are checked."""
    from pathlib import Path
    source = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/SchematicActions.cs").read_text()
    block = source[source.index("static void AssertPinsInsideOwnerBounds"):][:1500]
    assert "GetState_OwnerPartDisplayMode() == component.GetState_DisplayMode()" in block
    assert "part == 0 || part == component.GetState_CurrentPartID()" in block
