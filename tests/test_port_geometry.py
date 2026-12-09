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


LOGICAL = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/LogicalConnectivityActions.cs").read_text()


def test_logical_connectivity_port_uses_the_shared_rule():
    """PORT-LOGICAL-AUTOSIZE: the logical-connectivity port path sent auto_size:true with any width,
    so a port wider than 1,000,000 was refused at plan. It now resolves (auto_size, width, height)
    through SchematicDirectivePlan.PortGeometry and passes auto_size explicitly: width-only means a
    fixed width (auto_size false, width kept); no width keeps auto_size true."""
    start = LOGICAL.index("private static object Properties(")
    block = LOGICAL[start:LOGICAL.index('if (kind == "net-label")', start)]
    assert "SchematicDirectivePlan.PortGeometry(" in block
    assert ': 1000000' not in block and '!item.TryGetProperty("auto_size"' not in block
    for field in ("auto_size =", "width_internal =", "height_internal ="):
        assert field in block
