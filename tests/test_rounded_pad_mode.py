"""A rounded-rectangle pad written in Simple mode stays Simple (pad_mode 0), as Altium's footprint wizard writes it.

The corner radius is written through the per-layer stack setters, which need the local-stack mode; the writer must
switch a Simple pad back afterwards, or the readback reports pad_mode 1 against the plan's 0 and the apply rolls back
(LIBRARY_PRIMITIVE_READBACK_MISMATCH). Live 2026-12-07 on Altium 26.12: CAPC1608X90N with a 0.1125 mm corner reads
back Simple with the same corner after save and pull.
"""

from pathlib import Path

SOURCE = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/LibraryMutationActions.cs"


def _body(text: str, signature: str) -> str:
    start = text.index(signature)
    depth = 0
    for index in range(text.index("{", start), len(text)):
        depth += {"{": 1, "}": -1}.get(text[index], 0)
        if depth == 0:
            return text[start:index + 1]
    raise AssertionError(f"unterminated body: {signature}")


def test_simple_rounded_pad_returns_to_simple_mode_after_the_stack_writes():
    body = _body(SOURCE.read_text(encoding="utf-8"), "private static void WriteRoundedCorner(")
    local = body.index('"ePadMode_LocalStack"')
    last_corner = body.rindex("SetState_StackCRSizeOnLayer(")
    simple = body.index('"ePadMode_Simple"')
    assert local < last_corner < simple < body.index("InvalidateSizeShape()")
    # Only a pad the plan declares Simple goes back; an explicit local stack (pad_mode 1) keeps its mode.
    guard = body[body.rindex("if", 0, simple):simple]
    assert "PadModeCore.SwitchBackToSimple(item)" in guard  # behaviour: test_read_flags_core.py


def test_readback_still_compares_pad_mode_exactly():
    text = SOURCE.read_text(encoding="utf-8")
    assert 'JsonFields.Int(expected, "pad_mode") != specific.GetProperty("mode").GetInt32()' in text
