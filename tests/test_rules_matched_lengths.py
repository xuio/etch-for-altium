"""MatchedLengths rule create/readback (ROUTE-DSL1C-B): pcb.rules.apply takes a matched-lengths rule with the tolerance
as a unit string (`tolerance`, H170) or `tolerance_nm`, and the lengthener style by NAME; the readback (Properties,
export) returns the style name, never the raw TLengthenerStyle int, and exports only fields apply accepts, so
export -> apply is a noop (B24 pattern). pcb.routing.quality rules.matched_length rows use Altium's native routed
length (H207). DifferentialProperties refuses a board without signal layers with a named code."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
RULES = PLUGIN / "PcbRuleActions.cs"
PATH = PLUGIN / "PcbRoutingPathActions.cs"
NEW_CODES = ("MATCHED_LENGTH_TOLERANCE_REQUIRED", "MATCHED_LENGTH_STYLE_UNKNOWN", "DIFF_PAIR_NO_SIGNAL_LAYERS")


def _text() -> str:
    return RULES.read_text(encoding="utf-8")


def _fields(kind: str) -> list[str]:
    match = re.search(rf'"{kind}" => \[([^\]]*)\]', _text())
    assert match, kind
    return re.findall(r'"([a-z_]+)"', match.group(1))


def _case() -> str:
    text = _text()
    start = text.index('case "matched-lengths":')
    return text[start:text.index("case ", start + 10)]


def test_apply_accepts_tolerance_with_units_and_style_by_name():
    assert set(_fields("matched-lengths")) == {"tolerance", "tolerance_nm", "style"}
    case = _case()
    assert 'JsonFields.LengthString(p, "tolerance")' in case
    assert "MATCHED_LENGTH_TOLERANCE_REQUIRED" in _text()
    assert "SetState_Style(" in case and "MatchedLengthStyle(" in case


def test_readback_returns_the_style_name_not_the_raw_int():
    text = _text()
    line = next(item for item in text.splitlines() if '"eRule_MatchedLengths" =>' in item)
    assert "(int)PCB.IPCB_MatchedNetLengthsConstraintHelper.GetState_Style" not in line
    assert "MatchedLengthStyleName(" in line
    for name in ('"90"', '"45"', '"mitered-90"', '"round"'):
        assert name in text, name
    for native in ("eLengthenerStyle_90", "eLengthenerStyle_45", "eLengthenerStyle_Mitered90", "eLengthenerStyle_Round"):
        assert native in text, native


def test_export_fields_are_reapplicable_as_is():
    # Specs exports the PropertyFields present in Properties: tolerance_nm + style (both accepted by apply);
    # `tolerance` (input form) is compared in nm by Matches so a unit-string apply reads back as a noop.
    text = _text()
    matches = text[text.index("private static bool Matches("):]
    assert 'property.Name == "tolerance"' in matches[:matches.index("return true;")]
    readback = next(item for item in text.splitlines() if '"eRule_MatchedLengths" =>' in item)
    for field in ("tolerance_nm", "style"):
        assert field + " =" in readback, field


def test_diff_pair_properties_guard_zero_signal_layers():
    text = _text()
    body = text[text.index("internal static object DifferentialProperties("):]
    body = body[:body.index("rows[0]")]
    assert "layers.Length == 0" in body and '"DIFF_PAIR_NO_SIGNAL_LAYERS"' in body


def test_quality_matched_length_rows_use_native_routed_length():
    text = PATH.read_text(encoding="utf-8")
    rules = text[text.index("static JsonObject Rules("):]
    rules = rules[:rules.index("\n    }\n")]
    assert '"eRule_MatchedLengths"' in rules and "GetState_RoutedLength()" in rules
    assert '["matched_length"] = Table(' in rules


def test_new_codes_registered_and_documented():
    errors = (ROOT / "src/etch_for_altium/etch_errors.py").read_text(encoding="utf-8")
    doc = (ROOT / "docs/MANAGED-API.md").read_text(encoding="utf-8")
    for code in NEW_CODES:
        assert f'"{code}"' in errors, code
        assert code in doc, code
    assert "matched_length" in doc


def test_recorded_replies_show_the_new_fields():
    replies = ROOT / "fixtures/action-replies"
    quality = "".join(p.read_text(encoding="utf-8") for p in (replies / "pcb.routing.quality").glob("*.json"))
    assert "skew_basis" in quality and "routed_length" in quality and "matched_length" in quality
    plan = "".join(p.read_text(encoding="utf-8") for p in (replies / "pcb.diff_pairs.plan").glob("*.json"))
    assert '"layers"' in plan and "layer_id" in plan
    inspect = "".join(p.read_text(encoding="utf-8") for p in (replies / "pcb.inspect").glob("*.json"))
    assert "layer_id" in inspect


def test_apply_skips_update_and_save_when_readback_already_matches():
    """ROUTE-DSL1C-B3 (ruling 02:38, Flag 3): a re-apply whose rules already read back as desired writes nothing."""
    text = _text()
    start = text.index("var prepared = specs.Select(")
    backup = text.index("var backup = Backup(path);", start)
    gate = text[start:backup]
    assert "Matches(prepared[" in gate and 'status = "noop"' in gate
    assert "DoSafeFileSave" not in gate and "BeginModify" not in gate
    assert "remove.Length == 0" in gate and "batchCheck.Length == 0" in gate
