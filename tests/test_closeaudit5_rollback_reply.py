"""CLOSEAUDIT5: the five CLOSEAUDIT4D hooked rollbacks report rollback_verified + reloaded (same mechanism as the 16
ROLLBACKVERIFY sites), pcb.impedance.apply validates its input before any backup/write (CLOSELIVE10 3d1f48d5,
f46cf316 were IMPEDANCE_APPLY_ROLLED_BACK), the connectivity catch never runs PostProcess twice (CONNFLAKE1) and a
failed PostProcess carries exception type + HRESULT. Source level; the live proof is a VM unit."""
from __future__ import annotations

import re
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"

HOOKED = [
    # (file, anchor inside the method, rolled-back code)
    ("SchematicDocumentActions.cs", '"schematic.document.set-sheet params"', "SHEET_FORMAT_ROLLED_BACK"),
    ("SchematicPinSwapGroupActions.cs", '"schematic.pin_swap_groups.apply params"', "PIN_SWAP_GROUP_APPLY_ROLLED_BACK"),
    ("PcbActions.cs", '"pcb.impedance.apply params"', "IMPEDANCE_APPLY_ROLLED_BACK"),
    ("ConnectivityActions.cs", '"pcb.connectivity.apply params"', "CONNECTIVITY_APPLY_ROLLED_BACK"),
    ("OutJobActions.cs", '"outjob.apply params"', "OUTJOB_APPLY_ROLLED_BACK"),
    ("SchematicComponentLinkActions.cs", '"schematic.component_links.apply params"', "SCHEMATIC_COMPONENT_LINK_APPLY_ROLLED_BACK"),   # LINKSBAK2
    ("HarnessWiringActions.cs", '"harness.wiring.apply params"', "HARNESS_WIRING_APPLY_ROLLED_BACK"),   # ROLLBACKSITES1
]


def _method(text: str, anchor: str) -> str:
    at = text.index(anchor)
    start = text.rfind("\n    internal static", 0, at + 1)
    return text[start:text.index("\n    }\n", at)]


def _src(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


@pytest.mark.parametrize(("name", "anchor", "code"), HOOKED, ids=[h[2] for h in HOOKED])
def test_hooked_rollback_reply_carries_rollback_verified_and_reloaded(name: str, anchor: str, code: str) -> None:
    body = _method(_src(name), anchor)
    reply = body[body.index(f'"{code}"'):]
    reply = reply[:reply.index("});")]
    assert "rollback_verified = rollbackVerified" in reply, name
    assert re.search(r"\breloaded\b", reply), name
    # Same mechanism as ROLLBACKVERIFY: keep the reload result, verify after Settle.
    reload_at = body.index("reloaded &= priorDoc.ReloadRestored(client);")
    settle_at = body.index("priorDoc.Settle(client);", reload_at)
    verify_at = body.index("rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);", settle_at)
    assert reload_at < settle_at < verify_at < body.index(f'"{code}"'), name
    assert "_ = priorDoc.ReloadRestored(client)" not in body, name


def test_impedance_validates_every_profile_before_backup_and_preprocess() -> None:
    body = _method(_src("PcbActions.cs"), '"pcb.impedance.apply params"')
    preflight = body.index("ApplyStackProfile(board, profile, validateOnly: true)")
    assert preflight < body.index("File.Copy(path, backup, false)")
    assert preflight < body.index("server.PreProcess()")


def test_stack_profile_validate_only_returns_before_any_native_write() -> None:
    text = _src("PcbActions.cs")
    start = text.index("private static object? ApplyStackProfile(")
    body = text[start:text.index("\n    }\n", start)]
    stop = body.index("if (validateOnly)")
    for check in ('RequiredStringArray(profile, "signal_layers")', 'RequiredStringArray(profile, "reference_layers")',
                  '"IMPEDANCE_SIGNAL_LAYER_NOT_FOUND"', '"IMPEDANCE_REFERENCE_LAYER_NOT_FOUND"', '"INVALID_IMPEDANCE_KIND"',
                  '"INVALID_IMPEDANCE_TOLERANCE"', "JsonFields.Bool(profile, \"coplanar\""):
        assert body.index(check) < stop, check
    head = body[:stop]
    for write in ("CreateImpedanceProfile", "SetState_", "CreateTraceImpedance"):
        assert write not in head, write
    # The signal-without-own-reference case is a 400 in the read-only part too.
    assert head.count('"IMPEDANCE_REFERENCE_LAYER_NOT_FOUND"') == 2


def test_connectivity_postprocess_never_runs_twice() -> None:
    body = _method(_src("ConnectivityActions.cs"), '"pcb.connectivity.apply params"')
    phase = body.index('phase = "postprocess";')
    cleared = body.index("preprocessed = false;", phase)
    call = body.index("server.PostProcess();", phase)
    assert phase < cleared < call
    assert "catch { if (preprocessed) server.PostProcess(); throw; }" not in body


def test_postprocess_failure_carries_exception_type_and_hresult() -> None:
    text = _src("ConnectivityActions.cs")
    start = text.index("internal static ApiException PostProcessFailed(")
    helper = text[start:text.index("}, error);", start)]
    for field in ("exception_type = error.GetType().FullName", 'hresult = $"0x{error.HResult:X8}"', "inner_hresult"):
        assert field in helper, field
    conn = _method(text, '"pcb.connectivity.apply params"')
    assert conn.count("PostProcessFailed(postError") == 2
    imp = _method(_src("PcbActions.cs"), '"pcb.impedance.apply params"')
    assert "ConnectivityActions.PostProcessFailed(postError)" in imp
    assert "cleanup_hresult" in imp and "cleanup_exception_type" in imp
