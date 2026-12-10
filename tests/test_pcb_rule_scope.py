"""Rule scopes never reach Altium unchecked (B17FIX, H169/H170). AD26 rejects a unit suffix inside InRegion
("Comma expected", B17) yet stores the text; the modal box only comes on close/reopen. etch therefore rewrites
every unit-suffixed literal to a bare number in the board's current unit (exact decimal or refused), refuses a bare
number in a region length position, and validates the stored text (lexical precheck + AD26 IsExpressionValid)
before any backup or mutation, at all three Configure sites."""
from __future__ import annotations

from pathlib import Path

from providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
B17 = "InNet('GND') And InRegion(25.4mm, 10.4mm, 33.6mm, 18.6mm)"


def _normalize(rows: list[tuple[str, str]]) -> list[dict]:
    return run_json("pcb-rule-scope-normalize", [{"scope": scope, "board_unit": unit} for scope, unit in rows])


def _code(row: dict) -> str | None:
    return (row.get("failure") or {}).get("code")


def test_b17_scope_reaches_altium_as_bare_numbers_in_the_board_unit() -> None:
    mm, mil = _normalize([(B17, "mm"), ("InNet('GND') And InRegion(25.4mm, 12.7mm, 50.8mm, 2.54mm)", "mil")])
    assert mm == {"stored": "InNet('GND') And InRegion(25.4, 10.4, 33.6, 18.6)", "rounding_nm": 0, "failure": None}
    assert mil == {"stored": "InNet('GND') And InRegion(1000, 500, 2000, 100)", "rounding_nm": 0, "failure": None}


def test_mm_on_a_mil_board_rounds_to_altium_resolution() -> None:
    # Rounding rule (main 15:34): nm -> coord (2.54 nm = 0.0001 mil) nearest, never refused; error reported.
    b17, neg, fine = _normalize([(B17, "mil"), ("InRegion(-0.5mm, 0mm, 1mm, 1mm)", "mil"), ("InRegion(0.0000001mm, 0mm, 1mm, 1mm)", "mm")])
    assert b17["failure"] is None
    assert b17["stored"] == "InNet('GND') And InRegion(1000, 409.4488, 1322.8346, 732.2835)"
    assert b17["rounding_nm"] == 1.16                    # 33.6 mm: coord 13228346 * 2.54 nm = 33599999.84 nm
    assert neg["stored"] == "InRegion(-19.685, 0, 39.3701, 39.3701)" and neg["rounding_nm"] == 1
    assert _code(fine) == "RULE_SCOPE_LENGTH_SYNTAX"    # user text -> nm stays exact-or-refused


def test_every_unit_converts() -> None:
    rows = _normalize([
        ("InRegionAbsolute(1000mil, 1in, 254um, -0.5mm)", "mm"),
        ("InRegionAbsolute(1000mil, 1in, 254um, -0.5mm)", "mil"),
        ("IsTrack And Width > 10MIL", "mm"),
        ("InRegion(0mm,0mm,1mm,1mm)", "mm"),
    ])
    assert rows[0]["stored"] == "InRegionAbsolute(25.4, 25.4, 0.254, -0.5)"
    assert rows[1]["stored"] == "InRegionAbsolute(1000, 1000, 10, -19.685)" and rows[1]["rounding_nm"] == 1
    assert rows[2] == {"stored": "IsTrack And Width > 0.254", "rounding_nm": 0, "failure": None}
    assert rows[3] == {"stored": "InRegion(0,0,1,1)", "rounding_nm": 0, "failure": None}


def test_string_literals_and_identifiers_are_untouched() -> None:
    rows = _normalize([
        ("InNet('10mm') And InComponent(\"U1\") And InNet('it''s 5mil')", "mm"),
        ("InNetClass('PWR_3V3') And OnLayer('Mid-Layer 1')", "mil"),
    ])
    assert rows[0] == {"stored": "InNet('10mm') And InComponent(\"U1\") And InNet('it''s 5mil')", "rounding_nm": 0, "failure": None}
    assert rows[1] == {"stored": "InNetClass('PWR_3V3') And OnLayer('Mid-Layer 1')", "rounding_nm": 0, "failure": None}


def test_bare_length_in_a_region_function_is_refused() -> None:
    rows = _normalize([
        ("InNet('GND') And InRegionAbsolute(1000, 409.449, 1322.835, 732.283)", "mm"),
        ("inregion(1mm, 2mm, 3mm, 4)", "mm"),
        ("IsVia And HoleSize > 0", "mm"),          # a bare number outside a region function is not a length position
    ])
    assert _code(rows[0]) == "RULE_SCOPE_UNIT_REQUIRED"
    assert rows[0]["failure"]["token"] == "1000" and rows[0]["failure"]["position"] == 34
    assert _code(rows[1]) == "RULE_SCOPE_UNIT_REQUIRED" and rows[1]["failure"]["token"] == "4"
    assert rows[2] == {"stored": "IsVia And HoleSize > 0", "rounding_nm": 0, "failure": None}


def test_unknown_suffix_and_bad_unit_are_refused() -> None:
    rows = _normalize([("InRegion(1cm, 2mm, 3mm, 4mm)", "mm"), ("InRegion(1mm, 2mm, 3mm, 4mm)", "inch")])
    assert _code(rows[0]) == "RULE_SCOPE_UNIT_UNKNOWN" and rows[0]["failure"]["token"] == "1cm"
    assert _code(rows[1]) == "RULE_SCOPE_BOARD_UNIT_UNKNOWN"


def test_plan_compares_rule_scopes_in_normalized_form() -> None:
    # B17FIX2 drift: desired (suffixed) vs stored (bare, board unit) is no change; a real move still is.
    stored_mm = "InNet('GND') And InRegion(25.4, 10.4, 33.6, 18.6)"
    stored_mil = "InNet('GND') And InRegion(1000, 409.4488, 1322.8346, 732.2835)"
    rows = [
        {"path": "/spec/scope1", "before": stored_mm, "after": B17, "board_unit": "mm"},
        {"path": "/spec/scope2", "before": stored_mil, "after": B17, "board_unit": "mil"},
        {"path": "/spec/scope1", "before": stored_mm, "after": B17.replace("10.4mm", "10.5mm"), "board_unit": "mm"},
        {"path": "/spec/scope1", "before": stored_mm, "after": B17, "board_unit": None},
        {"path": "/spec/name", "before": "25.4", "after": "25.4mm", "board_unit": "mm"},
        {"path": "/spec/scope1", "before": "InNet('A')", "after": "InNet('B')", "board_unit": "mm"},
    ]
    assert run_json("pcb-rule-scope-same", rows) == [True, True, False, False, False, False]
    core = (PLUGIN.parent / "Etch.ProviderData" / "DesignPlanCore.cs").read_text(encoding="utf-8")
    assert 'observed.TryGetValue("pcb/document/main", out var document)' in core
    assert "Changes(before, after, boardUnit)" in core



def _same_rows() -> list[dict]:
    stored_mm = "InNet('GND') And InRegion(25.4, 10.4, 33.6, 18.6)"
    stored_mil = "InNet('GND') And InRegion(1000, 409.4488, 1322.8346, 732.2835)"
    return [
        {"path": "/spec/scope1", "before": stored_mm, "after": B17, "board_unit": "mm"},
        {"path": "/spec/scope2", "before": stored_mil, "after": B17, "board_unit": "mil"},
        {"path": "/spec/scope1", "before": stored_mm, "after": B17.replace("10.4mm", "10.5mm"), "board_unit": "mm"},
        {"path": "/spec/scope1", "before": stored_mm, "after": B17, "board_unit": None},
        {"path": "/spec/name", "before": "25.4", "after": "25.4mm", "board_unit": "mm"},
        {"path": "/spec/scope1", "before": "InNet('A')", "after": "InNet('B')", "board_unit": "mm"},
        {"path": "/spec/scope1", "before": "InRegion(1000, 0, 1, .5)", "after": "InRegion(1in, 0MIL, 1mil, 12.7um)",
         "board_unit": "mil"},
        {"path": "/spec/scope1", "before": "InRegion(0.0254, 0)", "after": "InRegion(1mil, 0mm)", "board_unit": "mm"},
        {"path": "/spec/scope1", "before": "InRegion(0.0001, 0)", "after": "InRegion(0.0000001mm, 0mm)",
         "board_unit": "mm"},
        {"path": "/spec/scope1", "before": "InRegion(1, 2)", "after": "InRegion(1, 2furlong)", "board_unit": "mm"},
        {"path": "/spec/scope1", "before": "InNet('10mm') Or InNet(\"x\"\"1mm\")", "after": "InNet('10mm') Or InNet(\"x\"\"1mm\")",
         "board_unit": "mm"},
        {"path": "/spec/scope1", "before": "InNet('10') Or Net2", "after": "InNet('10mm') Or Net2", "board_unit": "mm"},
        {"path": "/spec/scope2", "before": "InRegion(-0.01, 1)", "after": "InRegion(-0.254um, 1mil)", "board_unit": "mil"},
        {"path": "/spec/scope2", "before": "InRegion(1, 2)", "after": "InRegion(1mil, 2mil)", "board_unit": "inch"},
    ]


def test_python_twin_agrees_with_the_csharp_rule_scope_compare() -> None:
    # INT-B26: design_plan compares rule scopes like DesignPlanCore.SameRuleScope (B17FIX2 Flag 3, twin parity).
    from etch_for_altium import design_plan

    rows = _same_rows()
    python = [design_plan._same_rule_scope(row["path"], row["before"], row["after"], row["board_unit"]) for row in rows]
    assert python == run_json("pcb-rule-scope-same", rows)
    assert python[:6] == [True, True, False, False, False, False]


def test_python_plan_sees_no_drift_for_a_suffixed_scope_and_a_real_move() -> None:
    from etch_for_altium import design_plan

    stored = {"resource_type": "rule", "spec": {"name": "Clr", "scope1": "InNet('GND') And InRegion(25.4, 10.4, 33.6, 18.6)"}}
    desired = {"resource_type": "rule", "spec": {"name": "Clr", "scope1": B17}}
    assert design_plan._changes(stored, desired, "mm") == []
    moved = {"resource_type": "rule", "spec": {"name": "Clr", "scope1": B17.replace("10.4mm", "10.5mm")}}
    assert [change["path"] for change in design_plan._changes(stored, moved, "mm")] == ["/spec/scope1"]
    assert [change["path"] for change in design_plan._changes(stored, desired)] == ["/spec/scope1"]
    other = {"resource_type": "keepout", "spec": stored["spec"]}
    assert [change["path"] for change in design_plan._changes(other, dict(desired, resource_type="keepout"), "mm")] == [
        "/spec/scope1"]


def _source(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def test_rules_apply_validates_every_scope_before_backup() -> None:
    body = _source("PcbRuleActions.cs")
    check = body.index("var prepared = specs.Select(spec => PrepareScopes(board, spec)).ToArray();")
    assert check < body.index("var backup = Backup(path);")
    helper = body[body.index("internal static PreparedScopes PrepareScopes("):]
    helper = helper[:helper.index("\n    }\n")]
    assert "PcbRuleScopeCore.Normalize(" in helper
    assert "PcbQueryPrecheckCore.Check(" in helper
    assert "GetExpressionManager()" in helper and ".IsExpressionValid(" in helper
    assert '"RULE_SCOPE_INVALID"' in helper
    # Configure and the readback compare the STORED text, never the raw input.
    assert "Configure(rule, prepared[index].Spec, kindName, board);" in body
    assert "Matches(prepared[index].Spec, actual, readbackBoard)" in body


def test_the_other_configure_sites_use_the_same_helper() -> None:
    state = _source("DesignPcbStateActions.cs")
    assert "PcbRuleActions.PrepareScopes(board, " in state
    assert state.index("PcbRuleActions.PrepareScopes(board, ") < state.index("server.PreProcess();")
    mcad = _source("McadActions.cs")
    site = mcad.index("PcbRuleActions.Configure(limit, ")
    assert "PcbRuleActions.PrepareScopes(board, " in mcad[site - 1500:site + 200]


def test_codes_are_registered() -> None:
    from etch_for_altium import etch_errors
    catalog = _source("CapabilityCatalog.cs")
    line = next(row for row in catalog.splitlines() if 'new("pcb.rules.apply"' in row)
    for code in ("RULE_SCOPE_INVALID", "RULE_SCOPE_UNIT_REQUIRED", "RULE_SCOPE_LENGTH_SYNTAX", "RULE_SCOPE_UNIT_UNKNOWN",
                 "RULE_SCOPE_BOARD_UNIT_UNKNOWN"):
        assert code in line, code
        assert etch_errors.CODES[code][1] == "describe", code
        assert code in (ROOT / "docs/ERROR-CODES.md").read_text(encoding="utf-8"), code
