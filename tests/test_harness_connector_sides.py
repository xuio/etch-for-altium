"""harness.apply: connectors with entries on any one side (SchematicActions.cs)."""
from pathlib import Path

SOURCE = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/SchematicActions.cs").read_text()


def _block(start: str, end: str) -> str:
    return SOURCE[SOURCE.index(start):SOURCE.index(end, SOURCE.index(start))]


def test_side_range_and_single_side():
    block = _block("private static int ConnectorSide(", "private static int PrimaryConnectionPosition(")
    assert "MIXED_HARNESS_ENTRY_SIDES" in block and "INVALID_HARNESS_ENTRY_SIDE" in block
    assert "side is < 0 or > 3" in block


def test_primary_contact_spans_width_or_height_by_side():
    block = _block("private static int PrimaryConnectionPosition(", "private static void ApplyPort(")
    assert 'side < 2 ? Int(properties, "width_internal", 0) : Int(properties, "height_internal", 0)' in block


def test_connector_side_is_set_on_create_and_finalize_and_read_back():
    assert SOURCE.count("SetState_Side((Rt_Schematic.TLeftRightSide)HarnessExitSide(properties))") == 2
    assert "private static int HarnessExitSide(JsonElement properties) => ConnectorSide(properties) ^ 1;" in SOURCE
    assert 'connectorSide.GetInt32() != HarnessExitSide(properties)' in SOURCE


def test_property_validation_accepts_all_four_entry_sides():
    """Live 2026-12-06: the operation validator still allowed only sides 0/1 and refused side 2 before apply."""
    assert "if (side is not (0 or 1))" not in SOURCE
    assert SOURCE.count("if (side is < 0 or > 3)") >= 2
