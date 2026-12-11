"""ROUTE-DSL1C-A: native differential-pair reads.

(a) DifferentialPairsRouting width/gap per signal layer (IPCB_DifferentialPairsRoutingRule.GetState_*(layer)) with a
layer field, in pcb.diff_pairs.plan, pcb.routing.quality/context and pcb.inspect; (b) diff_pair rule rows carry
max width/gap; (c) H207: pair skew from Altium's native routed length (IPCB_Net.GetState_RoutedLength), the track sum
kept as track_length."""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _src(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def test_differential_properties_read_every_signal_layer_with_a_layer_field():
    rules = _src("PcbRuleActions.cs")
    assert "DifferentialProperties(PCB.IPCB_DifferentialPairsRoutingRule value, SignalLayerRow[] layers)" in rules
    assert "DifferentialProperties((PCB.IPCB_DifferentialPairsRoutingRule)value, SignalLayerRows(board))" in rules
    body = rules[rules.index("internal static object DifferentialProperties("):]
    body = body[: body.index("\n    }\n")]
    for getter in ("GetState_MinWidth(row.Layer)", "GetState_PreferedWidth(row.Layer)", "GetState_MaxWidth(row.Layer)",
                   "GetState_MinGap(row.Layer)", "GetState_PreferedGap(row.Layer)", "GetState_MaxGap(row.Layer)"):
        assert getter in body
    assert "layer_id = row.LayerId" in body and "layer = row.Name" in body and "layers =" in body


def test_diff_pairs_plan_passes_all_signal_layers():
    plan = _src("PcbDiffPairActions.cs")
    assert "PcbRuleActions.SignalLayerRows(board)" in plan
    assert "PcbRuleActions.SignalLayers(board)[0]" not in plan


def test_pcb_inspect_returns_differential_width_gap_and_uncoupled_length():
    inspect = _src("PcbActions.cs")
    assert "object? differential_pair" in inspect
    assert "TryInspectDifferentialPair(rule, board)" in inspect


def test_routing_rule_table_has_per_layer_rows_with_max_width_and_gap():
    paths = _src("PcbRoutingPathActions.cs")
    assert '["diff_pair"] = Table(["net", "layer", "min_width", "preferred_width", "max_width", "min_gap", "preferred_gap", "max_gap", "rule"]' in paths
    assert "pair.GetState_MaxWidth(layer.Id)" in paths and "pair.GetState_MaxGap(layer.Id)" in paths


def test_quality_pair_skew_uses_native_routed_length_and_keeps_track_length():
    quality = _src("PcbRoutingQualityActions.cs")
    assert '"routed_length_p", "routed_length_n", "skew", "track_length_p", "track_length_n", "track_skew"' in quality
    assert "GetState_RoutedLength()" in quality
    assert '["skew_basis"] = "routed_length"' in quality
    assert '"length", "routed_length", "manhattan"' in quality


def test_routing_context_reader_accepts_per_layer_diff_pair_rows():
    from etch_for_altium.etch_routing_paths import Rules  # noqa: PLC0415

    ctx = Rules({"rules": {"diff_pair": {"rows": [
        ["DP", "TOP", 0.1, 0.12, 0.2, 0.1, 0.15, 0.3, "USB"], ["DP", "BOTTOM", 0.1, 0.14, 0.2, 0.1, 0.17, 0.3, "USB"],
        ["DN", "*", 0.1, 0.12, 0.2, 0.1, 0.15, 0.3, "USB"]]}}})
    assert ctx.pair["DP"] == (0.12, 0.15)
    assert ctx.pair["DN"] == (0.12, 0.15)
