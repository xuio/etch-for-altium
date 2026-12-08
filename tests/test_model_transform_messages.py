"""Model-transform refusals name the field and the expected shape (MODEL_ORIGIN_INVALID used to have an empty message)."""
from __future__ import annotations

import re
from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
CODES = ("MODEL_ORIGIN_INVALID", "MODEL_ROTATION_INVALID")


def _raises(code: str) -> list[tuple[str, str]]:
    found = []
    for path in sorted(PLUGIN.glob("*.cs")):
        for message in re.findall(r'ApiException\(\d+, "' + code + r'", "([^"]*)"', path.read_text(encoding="utf-8")):
            found.append((path.name, message))
    return found


def test_every_model_transform_refusal_explains_the_expected_value():
    for code in CODES:
        raises = _raises(code)
        assert raises, code
        for name, message in raises:
            assert message.strip(), f"{name}: {code} has an empty message"
            assert ("origin" in message or "rotation" in message) and ("integers" in message or "degrees" in message), message
