"""pcb.readouts.inspect, stack group (H243, RO-STACK): Layer Stack Manager solve per impedance profile / layer next to the
board's GetSignalDelayPerMeter. Row building is SDK-free (ReadoutsStackCore) and driven here with rows shaped like the
RO-STACK2 live probe (job 5edc2dcc, sodimm, profiles RS_SE50 / RS_DIFF85); the plugin side is checked statically for the
never-apply/never-save chain and the wiring."""
from __future__ import annotations

import re
from pathlib import Path

from providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
NATIVE = PLUGIN / "PcbReadoutStackNative.cs"
ACTION = PLUGIN / "PcbReadoutActions.cs"
WORKER = ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj"
SE, DIFF = "{91cc}", "{c605}"
LAYERS = ["TOP", "S3", "S5", "S6", "BOTTOM"]
REFS = [(None, "{518a}"), ("{518a}", "{9dc5}"), ("{9dc5}", "{d6b8}"), ("{9dc5}", "{d6b8}"), ("{d6b8}", None)]
BOARD_DELAY = [5.760e-9, 6.961e-9, 6.933e-9, 6.945e-9, 6.194e-9]
OK_STEPS = [{"name": n, "ok": True} for n in
            ("signal_layers", "start_server", "module", "open_from_pcb", "compute_impedance", "stackup", "profiles", "lines")]


def _line(profile, i, diff=False, mode="trace_width", **extra):
    top, bottom = REFS[i]
    row = {"profile_id": profile, "layer_id": f"{{L{i}}}", "stack_id": "{5925}", "enabled": True, "differential": diff,
           "calc_mode": mode, "calc_mode_native": 1, "tl_type": "Coated Microstrip", "width_mm": 0.11755,
           "gap_mm": 0.11999 if diff else None, "error_pct": 0.045, "top_ref": top, "bottom_ref": bottom,
           "z_ohm": None if diff else 50.023, "ze_ohm": 53.90 if diff else None, "zo_ohm": 42.49 if diff else None,
           "tp_ns_per_m": 5.767, "l_nh_per_m": 288.0, "c_pf_per_m": 115.0}
    row.update(extra)
    return row


def _spec(lines=None, steps=None, layers=None):
    if lines is None:
        lines = [_line(SE, i) for i in range(5)] + [_line(DIFF, i, diff=True) for i in range(5)]
        lines += [{"profile_id": SE, "layer_id": "{518a}", "enabled": False, "differential": False, "calc_mode": "manual"}]
    return {"steps": OK_STEPS if steps is None else steps,
            "signal_layers": [{"name": n, "track_net": "DQ0", "delay_per_m_native": d} for n, d in zip(LAYERS, BOARD_DELAY)]
            if layers is None else layers,
            "profiles": [{"id": SE, "custom_name": "RS_SE50", "auto_name": "S50", "impedance_ohm": 50, "tolerance_percent": 10},
                         {"id": DIFF, "custom_name": "RS_DIFF85", "auto_name": "D85", "impedance_ohm": 85, "tolerance_percent": 10}],
            "lines": lines}


def _build(spec):
    return run_json("readouts-stack", spec)


def test_width_mode_reports_solved_width_target_and_both_delays_without_routed_impedance():
    out = _build(_spec())
    assert out["status"] == "ok" and out["layer_naming"]["status"] == "mapped"
    assert out["layer_naming"]["method"] == "row_order_vs_board_signal_layers"
    se = out["profiles"][0]
    assert se["name"] == "RS_SE50" and se["kind"] == "single_ended" and se["target_ohm"] == 50 and se["enabled_line_count"] == 5
    top = se["layers"][0]
    assert top["layer"] == "TOP" and top["calc_mode"] == "trace_width"
    assert top["solved_width_nm"] == 117_550 and top["solved_width_mm"] == 0.11755 and top["lsm_width_nm"] == 117_550
    assert top["target_z_ohm"] == 50 and top["solver_z_ohm"] == 50.023
    assert top["lsm_delay_ps_per_m"] == 5767.0 and top["lsm_delay_authority"] == "lsm_solved"
    assert top["board_delay_ps_per_m"] == 5760.0 and "GetSignalDelayPerMeter" in top["board_delay_source"]
    assert top["impedance_at_routed_width_ohm"] is None
    assert top["impedance_at_routed_width_reason"] == "solver_solves_width"
    assert se["layers"][4]["layer"] == "BOTTOM" and se["layers"][4]["board_delay_ps_per_m"] == 6194.0
    assert "no setter" in out["calc_mode_finding"]


def test_differential_rows_carry_gap_zo_ze_and_derived_zdiff():
    row = _build(_spec())["profiles"][1]["layers"][1]
    assert row["layer"] == "S3" and row["gap_nm"] == 119_990 and row["gap_solved"] is False
    assert row["target_zdiff_ohm"] == 85 and row["target_zo_ohm"] == 42.5
    assert row["solver_zo_ohm"] == 42.49 and row["solver_ze_ohm"] == 53.9 and row["solver_zdiff_ohm"] == 84.98
    assert row["solver_zdiff_derivation"] == "2 x Zo" and "target_z_ohm" not in row


def test_disabled_rows_are_not_reported():
    out = _build(_spec())
    assert [len(p["layers"]) for p in out["profiles"]] == [5, 5]


def test_layer_count_mismatch_leaves_layer_null_with_reason():
    out = _build(_spec(layers=[{"name": n, "delay_per_m_native": 6e-9} for n in LAYERS[:4]]))
    assert out["layer_naming"]["status"] == "unresolved"
    row = out["profiles"][0]["layers"][0]
    assert row["layer"] is None and "5 enabled rows vs 4 board signal layers" in row["layer_reason"]
    assert row["board_delay_ps_per_m"] is None and row["board_delay_reason"] == "layer not named"


def test_outer_row_with_top_reference_is_not_named():
    lines = [_line(SE, i, top_ref="{x}") if i == 0 else _line(SE, i) for i in range(5)]
    row = _build(_spec(lines=lines))["profiles"][0]["layers"][0]
    assert row["layer"] is None and "top reference" in row["layer_reason"]


def test_impedance_mode_does_not_claim_a_solved_width():
    lines = [_line(SE, i, mode="impedance") for i in range(5)]
    row = _build(_spec(lines=lines))["profiles"][0]["layers"][2]
    assert row["solved_width_nm"] is None and "does not solve the width" in row["solved_width_reason"]
    assert row["lsm_width_nm"] == 117_550
    assert row["impedance_at_routed_width_ohm"] is None
    assert row["impedance_at_routed_width_reason"] == "solver_uses_lsm_profile_width_not_routed_width"


def test_failed_lsm_step_is_unavailable_with_the_step_and_error_never_zero():
    steps = OK_STEPS[:3] + [{"name": "open_from_pcb", "error": "InvalidOperationException: document null"}]
    out = _build(_spec(lines=[], steps=steps))
    assert out["status"] == "unavailable" and out["profiles"] == []
    assert out["reason"] == "lsm step open_from_pcb failed: InvalidOperationException: document null"
    assert out["board_delay"][0]["delay_ps_per_m"] == 5760.0


def test_missing_values_are_null_with_reasons():
    lines = [_line(SE, i, tp_ns_per_m=None) for i in range(5)]
    layers = [{"name": "TOP"}] + [{"name": n, "track_net": "X", "delay_error": "COMException: boom"} for n in LAYERS[1:]]
    out = _build(_spec(lines=lines, layers=layers))
    top, s3 = out["profiles"][0]["layers"][:2]
    assert top["lsm_delay_ps_per_m"] is None and top["lsm_delay_reason"] == "solver returned no TP"
    assert top["board_delay_ps_per_m"] is None and top["board_delay_reason"] == "no netted track on the layer"
    assert s3["board_delay_reason"] == "native read failed: COMException: boom"


def test_native_chain_never_applies_saves_or_shows_and_uses_no_reflection():
    source = NATIVE.read_text()
    code = "\n".join(line for line in source.splitlines() if not line.lstrip().startswith("///"))
    for call in ("OpenDocumentFromPcb", "ComputeImpedance()", "GetSignalDelayPerMeter", "Internal_GetState_CalcMode"):
        assert call in code
    for banned in ("ApplyToPcb", "SaveToFile", "SaveToVault", "ShowDialog", "LoadFromFile", "System.Reflection", "GetMethod(", "InvokeMember"):
        assert banned not in code, banned
    assert len(re.findall(r"\bcatch \(Exception e\)", code)) >= 2


def test_stack_group_is_wired_into_the_action_and_the_worker():
    assert 'result["stack"] = ReadoutsStackCore.Build(PcbReadoutStackNative.ReadRaw(client, board, objects));' in ACTION.read_text()
    assert 'Include="..\\Etch.Plugin\\PcbReadoutStackNative.cs"' in WORKER.read_text()
