"""pcb.export through an OutJob forwards variant_name only when the caller gave one.

The forwarded request used to carry "variant_name": null, which outjob.run refuses with INVALID_FIELD_TYPE, so every
OutJob-route export without a variant failed before generating anything."""
from __future__ import annotations

from pathlib import Path

SOURCE = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbExchangeActions.cs"


def test_outjob_route_does_not_forward_a_null_variant():
    text = SOURCE.read_text(encoding="utf-8")
    body = text[text.index('"pcb.export OutJob params"'):text.index("return OutJobActions.Run(client")]
    request = body[body.index("var request = new Dictionary"):body.index("};") + 2]
    assert '"variant_name"' not in request
    assert 'if (JsonFields.String(parameters, "variant_name") is { } variant)' in body
    assert 'request["variant_name"] = variant;' in body
