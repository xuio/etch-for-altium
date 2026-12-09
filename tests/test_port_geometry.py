"""PORTFIX: schematic port create/plan/readback share one port geometry rule (SchematicDirectivePlan.PortGeometry).

Live findings PORT-WIDTH-AUTOSIZE (width with default auto_size rolled the apply back) and PORT-HEIGHT-100
(auto_size false wrote height 100). The rule table itself runs in SchematicDirectivePlanTests.
"""
from pathlib import Path

SOURCE = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/SchematicActions.cs").read_text()


def _block(start: str, end: str) -> str:
    return SOURCE[SOURCE.index(start):SOURCE.index(end, SOURCE.index(start))]


def test_apply_port_writes_resolved_geometry():
    block = _block("private static void ApplyPort(", "// Plan, apply and readback resolve port size")
    assert "PortGeometry(properties)" in block
    assert '"height_internal", 100' not in block and '"width_internal", 100' not in block
    assert 'Bool(properties, "auto_size", true)' not in block


def test_plan_validation_and_readback_use_the_same_rule():
    validate = _block("private static void ValidateProperties(", 'case "signal-harness":')
    assert "PortGeometry(properties)" in validate and '"height_internal", 100' not in validate
    readback = _block("private static bool SchematicPrimitiveMatches(", 'case "harness-connector":')
    port = readback[readback.index('case "port":'):]
    assert "PortGeometry(properties)" in port
    assert 'JsonFields.Bool(properties, "auto_size", true)' not in port
