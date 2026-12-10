"""harness.apply: connectors with entries on any one side (SchematicActions.cs)."""
from pathlib import Path

SOURCE = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/SchematicActions.cs").read_text()


def _block(start: str, end: str) -> str:
    return SOURCE[SOURCE.index(start):SOURCE.index(end, SOURCE.index(start))]


def test_side_range_and_single_side():
    block = _block("private static int ConnectorSide(", "private static int PrimaryConnectionPosition(")
    assert "MIXED_HARNESS_ENTRY_SIDES" in block and "INVALID_HARNESS_ENTRY_SIDE" in block
    assert "side is < 0 or > 3" in block


def test_primary_contact_runs_along_the_exit_edge():
    """BENCH1 B4 (live par4, B2c): a left-entry connector 6 mm x 4 mm at y 3300 mil took position 3800000 and put
    its tip at y 2920 mil (3300 - 380): AD measures the primary contact along the vertical exit edge, so the
    span is the height for left/right entries and the width for top/bottom entries."""
    block = _block("private static int PrimaryConnectionPosition(", "private static void ApplyPort(")
    assert 'side < 2 ? Int(properties, "height_internal", 0) : Int(properties, "width_internal", 0)' in block
    assert 'side < 2 ? Int(properties, "width_internal", 0)' not in block
    assert "INVALID_HARNESS_PRIMARY_CONNECTION_POSITION" in block


def test_primary_contact_defaults_to_the_middle_of_the_exit_edge():
    """The derived contact sits mid-edge (span / 2), where a book starts its signal harness: (x + w, y - h / 2)
    for a left-entry connector. The old default (the far end) was a corner AD clamped to span - 20 mil."""
    block = _block("private static int PrimaryConnectionPosition(", "private static void ApplyPort(")
    assert "var derived = span / 2;" in block
    assert "side is 0 or 2 ? span : 0" not in block
    assert 'Int(properties, "primary_connection_position_internal", derived)' in block


def test_connector_side_is_set_on_create_and_finalize_and_read_back():
    assert SOURCE.count("SetState_Side((Rt_Schematic.TLeftRightSide)HarnessExitSide(properties))") == 2
    assert "private static int HarnessExitSide(JsonElement properties) => ConnectorSide(properties) ^ 1;" in SOURCE
    assert 'connectorSide.GetInt32() != HarnessExitSide(properties)' in SOURCE


def test_property_validation_accepts_all_four_entry_sides():
    """Live 2026-12-06: the operation validator still allowed only sides 0/1 and refused side 2 before apply."""
    assert "if (side is not (0 or 1))" not in SOURCE
    assert SOURCE.count("if (side is < 0 or > 3)") >= 2
