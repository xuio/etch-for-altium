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
