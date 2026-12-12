"""RULESKIND1: pcb.rules.apply maps rules[].kind and batch_check[] to the canonical kind before the case-sensitive
property tables run (before: "Clearance" passed the case-insensitive kind map, then failed with UNKNOWN_FIELD and an
empty valid_fields list); an unknown kind refuses RULE_KIND_UNSUPPORTED listing the valid kinds. The matching logic is
covered by the PluginCoreTests cases enum_canonical_* (test_plugin_core_cases.py)."""
from pathlib import Path

SRC = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"


def _apply_body() -> str:
    text = (SRC / "PcbRuleActions.cs").read_text(encoding="utf-8")
    start = text.index("internal static object Apply(IClient client, JsonElement parameters)")
    return text[start:text.index("internal static void Configure(", start)]


def test_kinds_normalized_before_any_kind_use():
    body = _apply_body()
    normalize = body.index("specs = specs.Select((spec, index) => NormalizeKind(")
    batch = body.index("batchCheck = batchCheck.Select((kindName, index) => CanonicalKindRecorded(")
    assert normalize < body.index('JsonFields.String(value, "kind") == "component-clearance"')
    assert batch < body.index("RULES_REQUIRED")
    assert "Kinds.ContainsKey(kindName)" not in body


def test_reply_names_canonical_kind_on_both_paths():
    body = _apply_body()
    assert body.count("kind_normalized = kindNormalized,") == 2


def test_canonical_kind_uses_listing_helper():
    text = (SRC / "PcbRuleActions.cs").read_text(encoding="utf-8")
    assert 'JsonFields.Canonical(kindName, Kinds.Keys, field, "RULE_KIND_UNSUPPORTED", "RULE_KIND_AMBIGUOUS")' in text
    helper = (SRC / "JsonFields.cs").read_text(encoding="utf-8")
    assert "valid_values = values" in helper
