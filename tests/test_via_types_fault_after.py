"""pcb.via_types.apply fault_after "save": a test-only forced fault after the native save that rolls back
byte-exact and reports the rollback receipt (source/registry level; the live proof is a VM unit)."""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
HOLES = (PLUGIN / "PcbHoleActions.cs").read_text()
TOPOLOGY = (PLUGIN / "PcbTopologyActions.cs").read_text()


def _method(source: str, signature: str) -> str:
    start = source.index(signature)
    end = source.find("\n    }\n", start)
    return source[start:end]


def test_via_types_apply_accepts_only_fault_after_save():
    body = _method(HOLES, "internal static object ViaTypesApply(")
    only = re.search(r'JsonFields\.Only\(parameters, "pcb\.via_types\.apply params"[^;]*;', body).group(0)
    assert '"fault_after"' in only
    assert 'fault is not (null or "save")' in body
    assert '"INVALID_FIELD_VALUE"' in body
    assert "faultAfter: fault" in body


def test_plan_does_not_take_fault_after():
    body = _method(HOLES, "internal static object ViaTypesPlan(")
    assert '"fault_after"' not in body


def test_apply_core_faults_after_the_save_and_before_readback():
    body = _method(HOLES, "static object ApplyCore(")
    save = body.index("PcbTopologyActions.SaveReopen(client, context);")
    fault = body.index('faultAfter == "save"')
    readback = body.index("var after = compute(reopened, parameters);")
    assert save < fault < readback
    assert 'code + "_FORCED_FAULT"' in body
    # the forced fault goes through the same byte-exact rollback as every other failure
    assert 'PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_" + code + "_ROLLED_BACK", expected)' in body


def test_rollback_verifies_bytes_and_reports_a_receipt():
    body = _method(TOPOLOGY, "internal static void Rollback(")
    assert "string? expectedSha256 = null" in body
    assert "restored_sha256" in body and "byte_exact" in body
    # a restore that does not hash to the input is a failed rollback, not a clean 422
    # a held document or a disk file that differs from the backup is a failed rollback too (SAVEREOPEN1)
    assert re.search(r'if \(byteExact == false \|\| !diskEqualsBackup \|\| documentHeld\)\s*throw new ApiException\(500, "ROLLBACK_FAILED"', body)


def test_fault_after_is_a_test_only_role():
    from etch_for_altium.etch_mcp_capabilities import ACTIONS  # noqa: PLC0415

    assert ACTIONS["pcb.via_types.apply"]["params"]["fault_after"] == "test-only"


def test_generated_params_list_fault_after():
    params = json.loads((ROOT / "generated/action-params.json").read_text())["actions"]["pcb.via_types.apply"]["params"]
    assert params["fault_after"]["type"] == "string"
