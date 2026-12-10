"""FINDFIX5: refusal messages name the form the caller must send (SCHDOT-TEMPLATE-EXT, FIX-SMALL F19)."""
from __future__ import annotations

from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"


def test_book_template_refusal_names_schdoc_and_separates_absent_from_wrong_extension():
    text = (PLUGIN / "SheetDrawingBookActions.cs").read_text(encoding="utf-8")
    body = text[text.index('var template = JsonFields.String(parameters, "template_path");'):]
    body = body[:body.index("templateHash = HashFile(templatePath);")]
    assert "has the wrong extension." not in body  # the old message did not say which extension
    assert body.count('Blocker("TEMPLATE_NOT_FOUND"') == 2
    assert "must be a blank .SchDoc" in body and ".SchDot" in body


def test_parameters_apply_hash_uses_shared_normalizer_and_names_the_form():
    text = (PLUGIN / "ProjectParameterActions.cs").read_text(encoding="utf-8")
    body = text[text.index('var expected = '):text.index('var before = Hash(path);')]
    assert "FileSha256.Bare(" in body
    assert '"HASH_INVALID"' in body
    assert "sha256:<hex>" in body and "64 hex" in body
