"""Every pin field the SchLib writer reads must be in the pin entry of its accepted-field list."""
import re
from pathlib import Path

SOURCE = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/SchLibMutationActions.cs"


def test_pin_fields_read_by_the_writer_are_accepted():
    text = SOURCE.read_text(encoding="utf-8")
    accepted = re.search(r'"pin" => \[([^\]]*)\]', text)
    assert accepted, "pin entry of PrimitiveFields not found"
    fields = set(re.findall(r'"([a-z_]+)"', accepted.group(1)))
    assert "designator_margin_internal" in fields
    assert re.search(r'Int\(spec, "designator_margin_internal"', text), "writer no longer reads the pin margin"


PIN_IEEE = ("symbol_inner", "symbol_inner_edge", "symbol_outer", "symbol_outer_edge")
PLUGIN = SOURCE.parent


def test_pin_ieee_symbols_are_read_projected_written_and_accepted():
    writer = SOURCE.read_text(encoding="utf-8")
    accepted = set(re.findall(r'"([a-z_]+)"', re.search(r'"pin" => \[([^\]]*)\]', writer).group(1)))
    reader = (PLUGIN / "LibraryActions.cs").read_text(encoding="utf-8")
    state = (PLUGIN / "LibraryStateActions.cs").read_text(encoding="utf-8")
    for field in PIN_IEEE:
        assert field in accepted, field
        assert re.search(rf'Int\(spec, "{field}", 0\)', writer), f"writer does not reset {field}"
        assert f'["{field}"] = (int)SCH.ISch_PinHelper.GetState_Symbol_' in reader, f"codec does not read {field}"
    # The library projection carries a pin IEEE symbol only when set, so pins without one hash as before.
    assert "PinIeeeFields = [" in state and "glyph.GetValue<int>() != 0" in state
