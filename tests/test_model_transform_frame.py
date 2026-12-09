"""library.model_transform.preview records the current transform in the frame apply compares in, and a repeat apply writes nothing.

Inspect reads a footprint off the editor board; there a body whose stored model origin is not the footprint origin reads
[0, 0], while the same body on the editor board (the frame preview candidates and apply use) reads its real offset. A
preview receipt that copied inspect's row made every apply refuse with MODEL_TRANSFORM_STALE (TP footprint of the Spirit
Level example: [0, 0] vs [1417, 4471]). Live 2026-12-08 on Altium 26.12: preview, apply, reopen read back as applied,
and a second apply of the same candidate returns "unchanged" with the file bytes kept.
"""

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
PREVIEW = (ROOT / "LibraryModelPreview.cs").read_text(encoding="utf-8")
ACTIONS = (ROOT / "LibraryModelActions.cs").read_text(encoding="utf-8")


def _body(text: str, signature: str) -> str:
    start = text.index(signature)
    depth = 0
    for index in range(text.index("{", start), len(text)):
        depth += {"{": 1, "}": -1}.get(text[index], 0)
        if depth == 0:
            return text[start:index + 1]
    raise AssertionError(f"unterminated body: {signature}")


def test_preview_current_transform_is_the_live_board_frame_readback():
    body = _body(PREVIEW, "internal static object Preview(")
    live = body.index("var live = OpenLive(")
    current = body.index("JsonNode sourceTransform = ShiftOrigin(Transform(live.Model, live.Body), -live.Dx, -live.Dy);")
    assert live < current < body.index('["current_transform"] = sourceTransform')
    # The inspect row's transform is no longer the receipt's current transform.
    assert 'body["transform"]' not in body


def test_receipt_apply_uses_the_board_frame_and_reports_status():
    assert '{ "origin_frame", "board" }' in PREVIEW
    assert '["status"] = result["status"]!.DeepClone()' in PREVIEW
    assert '["backup"] = result["backup"]?.DeepClone()' in PREVIEW


def test_repeat_apply_skips_unchanged_bodies_and_keeps_the_file():
    body = _body(ACTIONS, "private static object ApplyRaw(")
    stale = body.index('"MODEL_TRANSFORM_STALE"')
    skip = body.index("if (TransformMatches(beforeJson, desired))")
    write = body.index("SetTransform(model, body,")
    assert stale < skip < write
    noop = body.index("if (written == 0)")
    assert write < noop < body.index("DoSafeFileSave")
    block = body[noop:body.index("DoSafeFileSave")]
    assert 'status = "unchanged"' in block and "File.Delete(backup)" in block
    assert '"MODEL_TRANSFORM_NOOP_CHANGED_FILE"' in block
    assert "change_count = written" in body


def test_non_step_bodies_are_refused_before_any_write():
    # Live: every Spirit Level body is extruded; a model rotation wrote and read back unrotated (WRITE_MISMATCH).
    helper = _body(ACTIONS, "private static void RequireStepModel(")
    assert '"e3DModelType_Generic"' in helper and '"MODEL_TRANSFORM_NOT_STEP_BODY"' in helper
    apply = _body(ACTIONS, "private static object ApplyRaw(")
    assert apply.index("RequireStepModel(model, componentName, bodyId);") < apply.index("SetTransform(model, body,")
    live = _body(PREVIEW, "private static LiveBodyState OpenLive(")
    assert "RequireStepModel(model, component, bodyId);" in live
