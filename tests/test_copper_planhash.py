"""COPPER-PLANHASH1: design.pcb.copper.apply checks the nets it received against nets_hash before any write, and its
rollback block echoes expected_sha256 with byte_exact. One shared fixture pins the host and native canonical form."""
from __future__ import annotations

import json
import re
import subprocess
import sys
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from etch_for_altium import copper_apply  # noqa: E402
from providerdata_cli import LAZY_CLI  # noqa: E402

FIXTURE = ROOT / "tests/fixtures/copper_nets_hash.json"
CASES = json.loads(FIXTURE.read_text(encoding="utf-8"))["cases"]
APPLY = ROOT / "native/managed-plugin/src/Etch.Plugin/PcbCopperApplyActions.cs"


def _apply_body() -> str:
    text = APPLY.read_text(encoding="utf-8")
    start = text.index("internal static object Apply(IClient client, JsonElement parameters)")
    return text[start:text.index("\n    }\n", start)]


@pytest.mark.parametrize("case", CASES, ids=[c["name"] for c in CASES])
def test_host_nets_hash_matches_the_shared_fixture(case):
    assert copper_apply.nets_hash(case["nets"]) == case["nets_hash"]


def test_native_nets_hash_matches_the_shared_fixture(tmp_path):
    spec = tmp_path / "spec.json"
    spec.write_text(json.dumps([{"nets": c["nets"], "nets_hash": c["nets_hash"]} for c in CASES]), encoding="utf-8")
    out = subprocess.run(["dotnet", str(LAZY_CLI), "copper-nets-hash", "--spec", str(spec)], capture_output=True, text=True, check=True)
    rows = json.loads(out.stdout)
    assert [r["nets_hash"] for r in rows] == [c["nets_hash"] for c in CASES]
    assert all(r["code"] is None for r in rows)


def test_native_refuses_a_tampered_nets_hash(tmp_path):
    case = CASES[0]
    tampered = "sha256:" + ("0" * 64)
    spec = tmp_path / "spec.json"
    spec.write_text(json.dumps([{"nets": case["nets"], "nets_hash": tampered},
                                {"nets": case["nets"], "nets_hash": case["nets_hash"].upper().replace("SHA256:", "sha256:")}]),
                    encoding="utf-8")
    out = subprocess.run(["dotnet", str(LAZY_CLI), "copper-nets-hash", "--spec", str(spec)], capture_output=True, text=True, check=True)
    rows = json.loads(out.stdout)
    assert rows[0]["code"] == "COPPER_PLAN_HASH_MISMATCH" and rows[0]["nets_hash"] == case["nets_hash"]
    assert rows[1]["code"] == "COPPER_PLAN_HASH_MISMATCH"  # expected hashes are lower case (no case folding)


def test_native_apply_checks_nets_hash_before_opening_the_board():
    body = _apply_body()
    assert '"nets_hash"' in body.split("\n", 4)[3]  # JsonFields.Only list
    check = body.index("CopperNetsHash.Check(")
    assert check < body.index("PcbTopologyActions.Open(client, parameters, true)")
    assert "COPPER_PLAN_HASH_MISMATCH" in body[check - 400:check + 400]
    assert re.search(r'throw new ApiException\(409, "COPPER_PLAN_HASH_MISMATCH"', body)


def test_copper_apply_rollback_echoes_expected_sha256():
    text = APPLY.read_text(encoding="utf-8")
    assert re.search(r'PcbTopologyActions\.Rollback\(client, context\.Path, backup, error, "COPPER_APPLY_ROLLED_BACK", expectedSha256\)', text)
    assert "PcbTopologyActions.GuardHash(context.Path, expectedSha256)" in text


def test_host_sends_nets_hash_of_the_wire_nets():
    sent = []

    class Bridge:
        def call(self, action, params):
            sent.append(params)
            return {}

    nets = [dict(CASES[1]["nets"][0], reason="dropped on the wire")]
    copper_apply._native_write(Bridge(), "C:/b.PcbDoc", "ab" * 32, "sha256:" + "1" * 64, 10, False, [], nets)
    wire = sent[0]["nets"]
    assert "reason" not in wire[0]
    assert sent[0]["nets_hash"] == copper_apply.nets_hash(wire) == copper_apply.nets_hash(CASES[1]["nets"][:1])
