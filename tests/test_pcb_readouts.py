"""pcb.readouts.inspect, net section (H242/H243, RO-NET1): Altium's own per-net / xSignal / diff-pair readouts. The row
building is SDK-free (ReadoutsCore) and driven here with fake nets through ProviderDataCli; the plugin side is checked
for one try/catch per native read and the read-only registration."""
from __future__ import annotations

import json
import re
from pathlib import Path

import pytest

from providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
ACTION = (PLUGIN / "PcbReadoutActions.cs")


def _net(name, routed=1000, signal=1000, vias=2, delay=1.5e-10, total=1.6e-10, tracks=3, **extra):
    row = {"name": name, "routed_length_coord": routed, "signal_length_coord": signal, "via_count": vias,
           "signal_delay_native": delay, "delay_total_native": total, "track_count": tracks, "arc_count": 0,
           "in_differential_pair": False}
    row.update(extra)
    return row


def _build(nets=(), xsignals=(), pairs=()):
    return run_json("readouts-nets", {"nets": list(nets), "xsignals": list(xsignals), "pairs": list(pairs)})


def test_net_lengths_in_nm_and_mm_and_delays_in_ps_in_confirmed_seconds():
    out = _build([_net("CLK", routed=393_701, signal=400_000)])
    assert out["schema"] == "org.etch.pcb-readouts-inspect"
    # READOUT-PROBE confirmed the SDK delays are seconds (x1e12 -> ps)
    assert out["delay_units"]["status"] == "confirmed" and out["delay_units"]["native_unit"] == "s"
    assert out["delay_units"]["scale_to_ps"] == 1e12 and "native_unit_assumed" not in out["delay_units"]
    row = out["nets"][0]
    # 393701 coord x 2.54 nm = 1000000.54 -> 1000001 nm
    assert row["routed_length_nm"] == 1_000_001 and row["routed_length_mm"] == 1.000001
    assert row["signal_length_nm"] == 1_016_000 and row["via_count"] == 2
    assert row["signal_delay_ps"] == 150.0 and row["delay_total_ps"] == 160.0
    assert row["signal_delay_native"] == 1.5e-10
    assert not any(k.endswith("_reason") for k in row) and out["unavailable_fields"] == {}


def test_failed_reads_are_null_with_a_reason_never_zero():
    raw = _net("A")
    for field in ("signal_length_coord", "signal_delay_native", "delay_total_native"):
        del raw[field]
    raw.update(signal_length_error="InvalidCastException: no IPCB_Net2", signal_delay_error="E_NOTIMPL")
    row = _build([raw])["nets"][0]
    assert row["signal_length_nm"] is None and row["signal_length_mm"] is None
    assert row["signal_length_reason"].startswith("native read failed: InvalidCastException")
    assert row["signal_delay_ps"] is None and "E_NOTIMPL" in row["signal_delay_reason"]
    assert row["delay_total_ps"] is None and row["delay_total_reason"] == "not read"
    assert row["routed_length_nm"] == 2540


def test_native_zero_with_copper_is_flagged_and_zero_without_copper_is_kept():
    out = _build([_net("ROUTED", routed=0, delay=0.0, tracks=4), _net("BARE", routed=0, signal=0, delay=0.0, total=0.0, tracks=0)])
    routed, bare = out["nets"]
    assert routed["routed_length_nm"] is None and routed["routed_length_reason"].startswith("altium-zero-with-tracks")
    assert routed["signal_delay_ps"] is None and routed["signal_delay_native"] == 0.0
    assert bare["routed_length_nm"] == 0 and bare["signal_delay_ps"] == 0.0 and "routed_length_reason" not in bare
    assert out["unavailable_fields"] == {"routed_length": 1, "signal_delay": 1}


@pytest.mark.parametrize("value, reason", [("NaN", "not finite"), ("Infinity", "not finite"), (-1e-12, "negative")])
def test_bad_native_delay_is_refused(value, reason):
    # JSON has no NaN literal: the raw row carries a non-finite double in its string form
    row = _build([_net("A", delay=value)])["nets"][0]
    assert row["signal_delay_ps"] is None and reason in row["signal_delay_reason"]


def test_minus_one_from_signal_length_and_delay_is_no_value_not_negative():
    # READOUT-PROBE: AD26 returns -1 for nets without a single pad-to-pad path (branching nets with vias)
    out = _build([_net("BR", signal=-1, delay=-1.0)])
    row = out["nets"][0]
    assert row["signal_length_nm"] is None and row["signal_length_reason"].startswith("altium-no-value")
    assert row["signal_delay_ps"] is None and row["signal_delay_reason"].startswith("altium-no-value")
    assert row["signal_delay_native"] == -1.0 and row["routed_length_nm"] == 2540 and row["delay_total_ps"] == 160.0
    assert out["unavailable_fields"] == {"signal_delay": 1, "signal_length": 1}
    # any other negative stays a plain "negative" refusal
    assert "negative (-2)" in _build([_net("X", signal=-2)])["nets"][0]["signal_length_reason"]


def test_xsignal_lengths_and_delay():
    xs = {"name": "U1-3_U2-5", "nets": ["CLK"], "length_coord": 500_000, "routed_length_coord": 0,
          "unrouted_length_coord": 500_000, "delay_total_native": 0.0}
    row = _build(xsignals=[xs])["xsignals"][0]
    assert row["length_nm"] == 1_270_000 and row["routed_length_nm"] == 0 and row["unrouted_length_mm"] == 1.27
    assert row["delay_total_ps"] == 0.0 and row["nets"] == ["CLK"]


def test_pair_skew_is_the_native_routed_length_difference():
    out = _build([_net("USB_P", routed=100_000, total=2e-10), _net("USB_N", routed=98_000, total=1.9e-10)],
                 pairs=[{"name": "USB", "positive_net": "USB_P", "negative_net": "USB_N"}])
    pair = out["differential_pairs"][0]
    assert pair["positive_routed_length_nm"] == 254_000 and pair["negative_routed_length_nm"] == 248_920
    assert pair["skew_nm"] == 5_080 and pair["skew_mm"] == 0.00508 and pair["longer"] == "positive"
    assert pair["skew_ps"] == 10.0 and "H207" in pair["skew_source"]


def test_pair_skew_null_with_member_reason():
    out = _build([_net("P", routed=0, tracks=2), _net("N")], pairs=[{"name": "D", "positive_net": "P", "negative_net": "N"}])
    pair = out["differential_pairs"][0]
    assert pair["skew_nm"] is None and pair["skew_reason"].startswith("positive net P: altium-zero-with-tracks")
    out = _build([_net("P")], pairs=[{"name": "D", "positive_net": "P", "negative_net": "N"}])
    assert out["differential_pairs"][0]["skew_reason"] == "pair member net not in the selection"


def test_plugin_reads_each_native_value_in_its_own_try_catch():
    source = ACTION.read_text(encoding="utf-8")
    for getter in ("GetState_RoutedLength()", "GetState_ViaCount()", "GetState_SignalLength()", "GetState_SignalDelay()",
                   "GetState_DelayTotal()", "GetState_UnroutedLength()"):
        assert getter in source, getter
    assert "(PCB.IPCB_Net2)" in source and "ReadoutsCore.Build" in source
    assert "GetState_RoutedLength64()" in source  # net routed length from IPCB_Net2 (READOUT-PROBE: = IPCB_Net.RoutedLength)
    # every native read goes through the one Read helper that records <field>_error
    assert len(re.findall(r'Read\(raw, "[a-z_]+", ', source)) >= 9
    assert 'raw[field + "_error"]' in source
    assert "RefreshConnectivity" in source and "OpenReadOnly" in source


def test_registered_read_only_with_confirmed_units():
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    line = next(l for l in catalog.splitlines() if '"pcb.readouts.inspect"' in l)
    assert '"available", false,' in line and "units confirmed live" in line and "pending" not in line
    assert '"pcb.readouts.inspect" => PcbReadoutActions.Inspect(client, parameters)' in (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    actions = json.loads((ROOT / "generated/actions.json").read_text(encoding="utf-8"))
    names = {a["action"] for a in (actions["actions"] if isinstance(actions, dict) else actions)}
    assert "pcb.readouts.inspect" in names
