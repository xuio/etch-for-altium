"""Native-length tolerance in design plans, mask/silk rule kinds, net re-analysis and the read-only connectivity
refresh (demo board findings)."""
from __future__ import annotations

from pathlib import Path

from etch_for_altium.design_plan import _changes, _same_native_length

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
CORE = ROOT / "native/managed-plugin/src/Etch.ProviderData/DesignPlanCore.cs"


def test_half_unit_lengths_are_the_same_native_length():
    # 37.5 mm reads back as 37500001 nm (1e-7 inch units).
    assert _same_native_length("/spec/at_nm/0", 37_500_000, 37_500_001)
    assert _same_native_length("/spec/at_nm/1", 37_500_001, 37_500_000)
    assert _same_native_length("/spec/properties/gap_nm", 499_999, 500_000)


def test_tolerance_is_only_half_a_unit_and_only_for_nm_fields():
    assert not _same_native_length("/spec/at_nm/0", 37_500_000, 37_500_002)
    assert not _same_native_length("/spec/rotation_udeg", 90_000_000, 90_000_001)
    assert not _same_native_length("/spec/at_nm/0", True, 1)
    assert not _same_native_length("/spec/at_nm/0", 1.0, 1.5)
    assert not _same_native_length("/spec/at_nm", [1, 2], [1, 2])


def test_plan_diff_ignores_off_grid_inputs_but_reports_real_moves():
    before = {"spec": {"at_nm": [37_500_001, 19_000_000], "rotation_udeg": 90_000_000}}
    assert _changes(before, {"spec": {"at_nm": [37_500_000, 19_000_000], "rotation_udeg": 90_000_000}}) == []
    moved = _changes(before, {"spec": {"at_nm": [35_000_000, 19_000_000], "rotation_udeg": 90_000_000}})
    assert moved == [{"path": "/spec/at_nm/0", "before": 37_500_001, "after": 35_000_000}]


def test_dotnet_planner_uses_the_same_rule():
    core = CORE.read_text(encoding="utf-8")
    assert "internal const long HalfNativeUnitNm = 1;" in core
    assert "JsonNode.DeepEquals(before, after) || SameNativeLength(path, before, after)" in core
    assert 'segment.EndsWith("_nm", StringComparison.Ordinal)' in core


def test_mask_and_silk_rule_kinds_are_written_and_read_back():
    rules = (PLUGIN / "PcbRuleActions.cs").read_text(encoding="utf-8")
    for kind, native, fields in (
        ("minimum-solder-mask-sliver", "eRule_MinimumSolderMaskSliver", '["min_sliver_nm"]'),
        ("silk-to-solder-mask-clearance", "eRule_SilkToSolderMaskClearance", '["gap_nm", "clearance_to_exposed_copper"]'),
        ("silk-to-silk-clearance", "eRule_SilkToSilkClearance", '["gap_nm"]'),
    ):
        assert f'["{kind}"] = AltiumEnum.Value<PCB.TRuleKind>("{native}")' in rules
        assert f'case "{kind}":' in rules
        assert f'"{native}" => (object)new' in rules
        assert f'"{kind}" => {fields}' in rules


def test_dfm_rule_kinds_are_written_and_read_back():
    rules = (PLUGIN / "PcbRuleActions.cs").read_text(encoding="utf-8")
    for kind, native, fields, setter in (
        ("minimum-annular-ring", "eRule_MinimumAnnularRing", '["min_nm"]', "((PCB.IPCB_MinimumAnnularRing)rule).SetState_Minimum("),
        ("hole-to-hole-clearance", "eRule_HoleToHoleClearance", '["gap_nm", "allow_stacked_micro_vias"]', "holes.SetState_AllowStackedMicroVias("),
        ("net-antennae", "eRule_NetAntennae", '["tolerance_nm"]', "SetState_NetAntennaeTolerance(Coord(p, \"tolerance_nm\"))"),
        ("acute-angle", "eRule_AcuteAngle", '["min_angle_degrees", "check_tracks_only"]', "acute.SetState_Minimum(AcuteDegrees(p));"),
    ):
        assert f'["{kind}"] = AltiumEnum.Value<PCB.TRuleKind>("{native}")' in rules
        assert f'case "{kind}":' in rules and setter in rules
        assert f'"{native}" => (object)new' in rules
        assert f'"{kind}" => {fields}' in rules
    # B14: Board Outline Clearance is written through the typed RT_PCB constraint (Altium.Edp.Interfaces SetState_Gap;
    # the PCB.* wrapper has a getter only) and read back through the public PCB getter.
    assert '["board-outline-clearance"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_BoardOutlineClearance")' in rules
    assert 'case "board-outline-clearance":' in rules
    assert '((RT_PCB.IPCB_BoardOutlineClearanceConstraint)(object)rule).SetState_Gap(Coord(p, "gap_nm"))' in rules
    assert '"eRule_BoardOutlineClearance" => (object)new { gap_nm = Nm(((PCB.IPCB_BoardOutlineClearanceConstraint)value).GetState_Gap()) }' in rules
    assert '"board-outline-clearance" => ["gap_nm"]' in rules
    assert 'throw new ApiException(400, "RULE_VALUE_OUT_OF_RANGE", "acute-angle min_angle_degrees' in rules
    assert "if (!Etch.ProviderData.FileSha256.Matches(expected, input))" in rules


def test_board_setup_file_names_the_dfm_rule_kinds():
    from etch_for_altium import etch_board

    for writer, altium in (("minimum-annular-ring", "MinimumAnnularRing"), ("hole-to-hole-clearance", "HoleToHoleClearance"),
                           ("net-antennae", "NetAntennae"), ("acute-angle", "AcuteAngle")):
        assert etch_board.RULE_KINDS[writer] == altium
        assert etch_board.rule_kind(altium) == writer and etch_board.rule_kind("eRule_" + altium) == writer
    current = {"rules": [{"name": "Ring", "kind": "minimum-annular-ring", "scope1": "All", "scope2": "All", "enabled": True,
                          "comment": "", "properties": {"min_nm": 100000}},
                         {"name": "Acid", "kind": "acute-angle", "scope1": "All", "scope2": "All", "enabled": True,
                          "comment": "", "properties": {"min_angle_degrees": 90.0, "check_tracks_only": False}}]}
    short = etch_board.compact(current)
    assert [rule["kind"] for rule in short["rules"]] == ["MinimumAnnularRing", "AcuteAngle"]
    assert short["rules"][0]["properties"] == {"min": "0.1mm"}
    changes = etch_board.plan(current, short)
    changes.pop("warnings")
    assert changes == {}                                             # the pulled short form re-plans empty
    edited = etch_board.compact(current)
    edited["rules"][1]["properties"]["min_angle_degrees"] = 60.0
    edited["rules"].append({"name": "Holes", "kind": "HoleToHoleClearance", "properties": {"gap": "0.25mm"}})
    changes = etch_board.plan(current, edited)
    assert [rule["name"] for rule in changes["rules"]["write"]] == ["Acid", "Holes"]
    assert changes["rules"]["write"][1]["properties"] == {"gap_nm": 250000} and changes["rules"]["write"][1]["kind"] == "hole-to-hole-clearance"
    from etch_for_altium.project_state import board_rule_fingerprint
    owned = {"Acid": {"name": "Acid", "kind": "acute-angle",           # AUTH2: etch created Acid (AUTH2F M1: the
                      "fingerprint": board_rule_fingerprint(current["rules"][1])}}   # row's fingerprint must match)
    dropped = etch_board.plan(current, {"rules": current["rules"][:1]}, owned)
    assert dropped["rules"] == {"write": [], "remove": ["Acid"]}


def test_reanalyze_nets_needs_no_selection_and_runs_before_the_save():
    advanced = (PLUGIN / "PcbAdvancedActions.cs").read_text(encoding="utf-8")
    body = advanced[advanced.index("internal static object Maintain("):advanced.index("internal static object Inspect(")]
    assert 'operation is not ("repour-all" or "reanalyze-nets" or "reset-error-markers" or "gloss-selected")' in body
    assert body.index("PcbConnectionLines.ReanalyzeAllNets(board, reanalyzeGeometry);") < body.index("DoSafeFileSave")   # REANALYZE1B guard
    selection = (ROOT / "native/managed-plugin/src/Etch.ProviderData/MaintenanceSelection.cs").read_text(encoding="utf-8")
    assert 'operation is not ("repour-all" or "reanalyze-nets" or "reset-error-markers")' in selection


def test_connectivity_refresh_is_skipped_when_every_net_is_valid():
    source = (PLUGIN / "ConnectivityActions.cs").read_text(encoding="utf-8")
    refresh = source[source.index("internal static object RefreshConnectivity("):source.index("internal static System.Text.Json.Nodes.JsonObject RefreshEvidence(")]
    assert "var refreshed = invalidBefore > 0;" in refresh
    assert refresh.index("if (refreshed)") < refresh.index("try { board.ConnectivelyValidateNets(); }")
    assert '"skipped: no connectively invalid net"' in refresh
