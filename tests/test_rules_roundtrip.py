"""RULES-RT: rule scopes and rule kinds survive a board read-back.

B24: a scope read back from the board (bare mil, InRegion(1051.1811, ...)) is pulled with an explicit ``mil`` suffix;
a mil literal with at most 4 decimals is an exact Altium coordinate (1/10000 mil) and is accepted by pcb.rules.apply,
so pull -> apply stores the same text. Finer than 1/10000 mil (and not a whole nm) stays refused.
B22-GUARD: pcb.rules.apply warns (never refuses) on a multi-term scope and on InRegion* terms: DRC has ignored such
scopes (B22-DIAG); the warning asks for a DRC count on a copy (SCOPE-DRC).
B19: pcb.rules.export qualifies every rule kind the board pull knows (one table); a kind missing from it is a named
error that lists the kinds, not the generic RULES_EXPORT_UNREADABLE.
"""
from __future__ import annotations

import re
from pathlib import Path

from providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
PLUGIN = SRC / "Etch.Plugin"
B24 = "InNet('GND') And InRegion(1051.1811, 409.4488, 1322.8346, 732.2835)"
B24_PULLED = "InNet('GND') And InRegion(1051.1811mil, 409.4488mil, 1322.8346mil, 732.2835mil)"
# Stored scopes of a fixture board (Altium's canonical bare-mil text).
STORED = [
    "All",
    "InNet('GND')",
    "InNetClass('Power')",
    B24,
    "InRegion(1000, 409.4488, 1322.8346, 732.2835)",
    "InRegionAbsolute(-12.5, -0.0001, 0.05, 1000)",
    "IsPad And InComponent('U1') And InRegion(0, 0, 0.0394, 25.4)",
    "InNet('GND') Or InNet('AGND')",
]
WARN = "RULE_SCOPE_NOT_DRC_PROVEN"


def _rows(rows: list[dict]) -> list[dict]:
    return run_json("pcb-rule-scope-normalize", rows)


def _code(row: dict) -> str | None:
    return (row.get("failure") or {}).get("code")


def test_b24_readback_with_mil_suffix_is_accepted_exactly() -> None:
    mm, mil = _rows([{"scope": B24_PULLED, "board_unit": "mm"}, {"scope": B24_PULLED, "board_unit": "mil"}])
    for row in (mm, mil):
        assert row["failure"] is None, row
        assert row["stored"] == B24 and row["rounding_nm"] == 0


def test_b24_finer_than_a_coordinate_stays_refused() -> None:
    rows = _rows([{"scope": "InRegion(0.00001mil, 0mil, 0mil, 0mil)", "board_unit": "mil"},
                  {"scope": "InRegion(1051.18115mil, 0mil, 0mil, 0mil)", "board_unit": "mm"}])
    assert [_code(row) for row in rows] == ["RULE_SCOPE_LENGTH_SYNTAX"] * 2


def test_b24_pull_then_apply_is_identity_for_every_stored_rule() -> None:
    pulled = _rows([{"scope": text, "board_unit": "mm", "pull": True} for text in STORED])
    assert pulled[3]["display"] == B24_PULLED
    assert pulled[0]["display"] == "All" and pulled[1]["display"] == "InNet('GND')"
    for unit in ("mm", "mil"):
        applied = _rows([{"scope": row["display"], "board_unit": unit} for row in pulled])
        assert [row["stored"] for row in applied] == STORED, unit
        assert all(row["rounding_nm"] == 0 for row in applied)


def test_b24_python_twin_sees_no_drift_for_a_pulled_scope() -> None:
    from etch_for_altium import design_plan

    assert design_plan._normalize_rule_scope(B24_PULLED, "mm") == B24
    assert design_plan._normalize_rule_scope("InRegion(0.00001mil, 0, 0, 0)", "mm") is None


def test_b24_pull_writes_scopes_through_the_pull_form() -> None:
    rules = (PLUGIN / "PcbRuleActions.cs").read_text(encoding="utf-8")
    assert rules.count("PcbRuleScopeCore.PullText(rule.GetState_Scope1Expression())") >= 2
    assert rules.count("PcbRuleScopeCore.PullText(rule.GetState_Scope2Expression())") >= 2


def test_b22_guard_warns_on_multi_term_and_inregion_scopes() -> None:
    scopes = ["InNet('GND') And InNet('GND')", "InComponent('U1') Or InNet('GND')", "Not InNet('GND')",
              "InRegion(1mm, 1mm, 2mm, 2mm)", "InRegionAbsolute(0mil, 0mil, 1mil, 1mil)", "InNet('GND')", "All",
              "InNet('And Or')"]
    rows = _rows([{"scope": scope, "board_unit": "mm"} for scope in scopes])
    assert all(row["failure"] is None for row in rows)
    assert [(row.get("warning") or {}).get("code") for row in rows] == [WARN] * 5 + [None] * 3
    assert "SCOPE-DRC" in rows[0]["warning"]["message"]


def test_b22_guard_warning_reaches_the_apply_reply_and_is_registered() -> None:
    from etch_for_altium import etch_errors

    rules = (PLUGIN / "PcbRuleActions.cs").read_text(encoding="utf-8")
    assert "normalized.Warning" in rules and "warnings" in rules
    assert WARN in etch_errors.CODES
    assert WARN in (ROOT / "docs/ERROR-CODES.md").read_text(encoding="utf-8")


def _projection_kinds() -> dict[str, str]:
    text = (PLUGIN / "RulFileProjection.cs").read_text(encoding="utf-8")
    return dict(re.findall(r'\["(\w+)"\] = \("eRule_(\w+)"', text))


def test_b19_vias_under_smd_is_qualified() -> None:
    assert _projection_kinds().get("ViasUnderSMD") == "ViasUnderSMD"


def test_b19_every_pull_kind_is_in_the_export_table() -> None:
    covered = set(_projection_kinds().values())
    rules = (PLUGIN / "PcbRuleActions.cs").read_text(encoding="utf-8")
    plan = (SRC / "Etch.ProviderData/DesignPlanCore.cs").read_text(encoding="utf-8")
    pulled = set(re.findall(r'TRuleKind>\("eRule_(\w+)"\)', rules)) | set(re.findall(r'"eRule_(\w+)"', plan))
    assert pulled and not pulled - covered, sorted(pulled - covered)


def test_b19_unknown_kind_is_a_named_error_listing_the_kinds() -> None:
    from etch_for_altium import etch_errors

    projection = (PLUGIN / "RulFileProjection.cs").read_text(encoding="utf-8")
    export = (PLUGIN / "PcbRuleExportActions.cs").read_text(encoding="utf-8")
    assert '"RULES_FILE_KIND_UNQUALIFIED"' in projection and "kinds = unknown" in projection
    assert '"RULES_EXPORT_KIND_UNQUALIFIED"' in export
    catalog = next(row for row in (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8").splitlines()
                   if 'new("pcb.rules.export"' in row)
    assert "RULES_EXPORT_KIND_UNQUALIFIED" in catalog
    assert "RULES_EXPORT_KIND_UNQUALIFIED" in etch_errors.CODES
