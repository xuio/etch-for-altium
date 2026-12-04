from __future__ import annotations

import json
from pathlib import Path
import subprocess

import pytest

from etch_for_altium.approval_contract import (
    ApprovalContractError,
    create_decision,
    verify_assertion,
    verify_decision,
)
from etch_for_altium.library_state import content_hash
from providerdata_cli import LAZY_CLI  # noqa: E402


ROOT = Path(__file__).parents[1]
CLI = LAZY_CLI  # builds the Release ProviderDataCli on first use; skips without dotnet
NOW = 1_787_410_000_000
ASSERTION = "sha256:" + "4" * 64


def plan(risk: str = "top") -> dict:
    value = {
        "schema": "org.etch.test-plan",
        "version": "1.0.0",
        "target_path": "C:/candidate/Test.PcbDoc",
        "native_sha256": "sha256:" + "1" * 64,
        "policy_hash": "sha256:" + "2" * 64,
        "provider_fingerprint": "sha256:" + "3" * 64,
        "operations": [{"address": "pcb/test", "action": "update", "risk": risk}],
        "blockers": [],
        "summary": {"operation_count": 1, "blocker_count": 0},
    }
    value["content_hash"] = content_hash(value)
    return value


def native(tmp_path: Path, **overrides):
    source = overrides.pop("source-plan", None)
    plan_risk = overrides.pop("plan-risk", overrides.get("tier", "top"))
    source = source or plan(plan_risk)
    path = tmp_path / "plan.json"
    path.write_text(json.dumps(source), encoding="utf-8")
    output = tmp_path / "decision.json"
    values = {
        "principal": "operator:test",
        "principal-kind": "operator",
        "channel": "cli",
        "mode": "operator-directed",
        "tier": "top",
        "directive-ref": "goal:operations-m6",
        "decision-unix-ms": str(NOW),
        "assertion-hash": ASSERTION,
    }
    values.update(overrides)
    command = ["dotnet", str(CLI), "approval-decision", "--plan", str(path), "--output", str(output)]
    for key, value in values.items():
        if value is not None:
            command += ["--" + key, str(value)]
    result = subprocess.run(command, capture_output=True, text=True)
    return result, json.loads(output.read_text(encoding="utf-8")) if output.exists() else None


def test_shared_dotnet_and_independent_python_decision_hashes_are_identical(tmp_path: Path):
    expected = create_decision(
        plan(), principal_identity="operator:test", principal_kind="operator",
        channel="cli", mode="operator-directed", tier="top",
        directive_ref="goal:operations-m6", decision_unix_ms=NOW, assertion_hash=ASSERTION,
    )
    result, observed = native(tmp_path)
    assert result.returncode == 0, result.stderr
    assert observed == expected
    assert verify_decision(observed)["content_hash"] == expected["content_hash"]
    check = subprocess.run(["dotnet", str(CLI), "verify-approval-decision", "--decision", str(tmp_path / "decision.json")], check=True, capture_output=True, text=True)
    assert json.loads(check.stdout)["decision_hash"] == expected["content_hash"]


@pytest.mark.parametrize("tier", ["low", "elevated", "top"])
def test_operator_directed_decisions_are_valid_at_every_tier(tmp_path: Path, tier: str):
    directive = "goal:operations-m6" if tier == "top" else None
    expected = create_decision(
        plan(tier), principal_identity="operator:test", principal_kind="operator", channel="agent",
        mode="operator-directed", tier=tier, directive_ref=directive, decision_unix_ms=NOW, assertion_hash=ASSERTION,
    )
    result, observed = native(tmp_path, tier=tier, channel="agent", **{"directive-ref": directive})
    assert result.returncode == 0 and observed == expected


def test_autonomous_llm_low_decision_is_valid_and_exact(tmp_path: Path):
    expected = create_decision(
        plan("low"), principal_identity="llm:codex", principal_kind="llm", channel="agent",
        mode="autonomous", tier="low", directive_ref=None, decision_unix_ms=NOW, assertion_hash=ASSERTION,
    )
    result, observed = native(tmp_path, principal="llm:codex", **{
        "principal-kind": "llm", "channel": "agent", "mode": "autonomous",
        "tier": "low", "directive-ref": None,
    })
    assert result.returncode == 0 and observed == expected


@pytest.mark.parametrize(("changes", "code"), [
    ({"principal_kind": "operator", "mode": "autonomous", "tier": "low"}, "OPERATOR_MODE_INVALID"),
    ({"principal_kind": "llm", "mode": "operator-directed", "tier": "low"}, "LLM_MODE_INVALID"),
    ({"principal_kind": "llm", "mode": "autonomous", "tier": "elevated"}, "AUTONOMOUS_LLM_TIER_FORBIDDEN"),
    ({"principal_kind": "llm", "mode": "autonomous", "tier": "top", "directive_ref": "goal:x"}, "AUTONOMOUS_LLM_TIER_FORBIDDEN"),
    ({"principal_kind": "llm", "mode": "autonomous", "tier": "low", "directive_ref": "goal:x"}, "AUTONOMOUS_DIRECTIVE_FORBIDDEN"),
    ({"principal_kind": "operator", "mode": "operator-directed", "tier": "top", "directive_ref": None}, "TOP_TIER_DIRECTIVE_REQUIRED"),
    ({"principal_kind": "service", "mode": "operator-directed", "tier": "low"}, "PRINCIPAL_KIND_INVALID"),
    ({"principal_kind": "operator", "mode": "operator-directed", "tier": "low", "channel": "web"}, "APPROVAL_CHANNEL_INVALID"),
])
def test_python_policy_denials_are_fail_closed(changes: dict, code: str):
    values = {"principal_identity": "operator:test", "principal_kind": "operator", "channel": "cli",
              "mode": "operator-directed", "tier": "low", "directive_ref": None, "decision_unix_ms": NOW, "assertion_hash": ASSERTION}
    values.update(changes)
    with pytest.raises(ApprovalContractError) as raised:
        create_decision(plan(values["tier"]), **values)
    assert raised.value.code == code


@pytest.mark.parametrize(("overrides", "code"), [
    ({"principal-kind": "operator", "mode": "autonomous", "tier": "low", "directive-ref": None}, "OPERATOR_MODE_INVALID"),
    ({"principal-kind": "llm", "mode": "autonomous", "tier": "elevated", "directive-ref": None}, "AUTONOMOUS_LLM_TIER_FORBIDDEN"),
    ({"principal-kind": "llm", "mode": "autonomous", "tier": "low", "directive-ref": "goal:x"}, "AUTONOMOUS_DIRECTIVE_FORBIDDEN"),
    ({"principal-kind": "operator", "mode": "operator-directed", "tier": "top", "directive-ref": None}, "TOP_TIER_DIRECTIVE_REQUIRED"),
])
def test_dotnet_policy_denials_match_python(tmp_path: Path, overrides: dict, code: str):
    result, decision = native(tmp_path, **overrides)
    assert decision is None and result.returncode == 3
    assert json.loads(result.stderr)["error"]["code"] == code


def test_tamper_and_missing_plan_bindings_fail_closed():
    source = plan()
    source["policy_hash"] = None
    source["content_hash"] = content_hash(source)
    with pytest.raises(ApprovalContractError) as missing:
        create_decision(source, principal_identity="operator:test", principal_kind="operator", channel="agent",
                        mode="operator-directed", tier="low", directive_ref=None, decision_unix_ms=NOW, assertion_hash=ASSERTION)
    assert missing.value.code == "PLAN_BINDING_HASH_REQUIRED"
    source = plan()
    source["operations"][0]["action"] = "delete"
    with pytest.raises(ApprovalContractError) as stale:
        create_decision(source, principal_identity="operator:test", principal_kind="operator", channel="agent",
                        mode="operator-directed", tier="low", directive_ref=None, decision_unix_ms=NOW, assertion_hash=ASSERTION)
    assert stale.value.code == "PLAN_HASH_STALE"


@pytest.mark.parametrize("channel", ["cli", "mcp", "dashboard", "panel", "agent"])
def test_each_channel_uses_an_exact_allowlisted_principal_assertion(channel: str):
    assertion = {"schema": "org.etch.approval-principal-assertion", "version": "1.0.0",
                 "principal": {"identity": "operator:test", "kind": "operator"},
                 "channel": channel, "mode": "operator-directed",
                 "allowed_tiers": ["low", "elevated", "top"]}
    assertion["content_hash"] = content_hash(assertion)
    assert verify_assertion(assertion, {assertion["content_hash"]})["channel"] == channel
    spoofed = json.loads(json.dumps(assertion)); spoofed["channel"] = "cli" if channel == "agent" else "agent"
    with pytest.raises(ApprovalContractError) as raised:
        verify_assertion(spoofed, {assertion["content_hash"]})
    assert raised.value.code == "PRINCIPAL_ASSERTION_HASH_STALE"


def test_tier_downgrade_and_unpinned_assertion_fail_closed():
    with pytest.raises(ApprovalContractError) as raised:
        create_decision(plan("top"), principal_identity="operator:test", principal_kind="operator",
                        channel="cli", mode="operator-directed", tier="low", directive_ref=None,
                        decision_unix_ms=NOW, assertion_hash=ASSERTION)
    assert raised.value.code == "APPROVAL_TIER_MISMATCH"
    assertion = {"schema": "org.etch.approval-principal-assertion", "version": "1.0.0",
                 "principal": {"identity": "operator:test", "kind": "operator"},
                 "channel": "cli", "mode": "operator-directed", "allowed_tiers": ["low"]}
    assertion["content_hash"] = content_hash(assertion)
    with pytest.raises(ApprovalContractError) as unpinned:
        verify_assertion(assertion, set())
    assert unpinned.value.code == "PRINCIPAL_ASSERTION_NOT_ALLOWLISTED"


def test_plural_library_risks_require_top_tier_in_both_implementations(tmp_path: Path):
    source = plan("low")
    source["operations"][0].pop("risk")
    source["operations"][0]["risks"] = ["pad-designator", "drill", "plating"]
    source["content_hash"] = content_hash(source)

    with pytest.raises(ApprovalContractError) as raised:
        create_decision(
            source,
            principal_identity="operator:test",
            principal_kind="operator",
            channel="cli",
            mode="operator-directed",
            tier="low",
            directive_ref=None,
            decision_unix_ms=NOW,
            assertion_hash=ASSERTION,
        )
    assert raised.value.code == "APPROVAL_TIER_MISMATCH"

    result, decision = native(
        tmp_path,
        **{
            "source-plan": source,
            "tier": "low",
            "directive-ref": None,
        },
    )
    assert decision is None and result.returncode == 3
    assert json.loads(result.stderr)["error"]["code"] == "APPROVAL_TIER_MISMATCH"


def test_release_approval_artifact_binds_one_real_before_after_pair(tmp_path: Path):
    source = plan()
    source.update({
        "library_kind": "pcblib",
        "observed_hash": "sha256:" + "5" * 64,
        "desired_hash": "sha256:" + "6" * 64,
    })
    source["content_hash"] = content_hash(source)
    result, decision = native(tmp_path, **{"source-plan": source})
    assert result.returncode == 0 and decision is not None

    artifact_path = tmp_path / "release-approval.json"
    created = subprocess.run([
        "dotnet", str(CLI), "release-approval-artifact",
        "--plan", str(tmp_path / "plan.json"),
        "--decision", str(tmp_path / "decision.json"),
        "--output", str(artifact_path),
    ], check=True, capture_output=True, text=True)
    artifact = json.loads(created.stdout)
    assert artifact["plan_hash"] == source["content_hash"]
    assert artifact["approval_count"] == len(artifact["approvals"]) == 1
    row = artifact["approvals"][0]
    assert row["before_hash"] == source["observed_hash"]
    assert row["after_hash"] == source["desired_hash"]
    assert row["approver"] == "operator:test"
    assert row["register_item"] == "goal:operations-m6"
    assert row["approval_decision_hash"] == decision["content_hash"]
    assert row["assertion_hash"] == ASSERTION

    verified = subprocess.run([
        "dotnet", str(CLI), "verify-release-approval-artifact",
        "--input", str(artifact_path),
    ], check=True, capture_output=True, text=True)
    assert json.loads(verified.stdout)["status"] == "verified"


def test_release_approval_artifact_accepts_exact_plugin_approval_envelope(tmp_path: Path):
    source = plan()
    source.update({
        "library_kind": "pcblib",
        "observed_hash": "sha256:" + "5" * 64,
        "desired_hash": "sha256:" + "6" * 64,
    })
    source["content_hash"] = content_hash(source)
    result, decision = native(tmp_path, **{"source-plan": source})
    assert result.returncode == 0 and decision is not None
    envelope = {
        "schema": "org.etch.plan-approval",
        "version": "1.1.0",
        "status": "approved",
        "plan_path": str(tmp_path / "plan.json"),
        "plan_hash": source["content_hash"],
        "review_path": str(tmp_path / "review.json"),
        "review_hash": "sha256:" + "7" * 64,
        "decision": decision,
        "decision_hash": decision["content_hash"],
        "approvals": [],
        "principal_assertion_hash": decision["assertion_hash"],
        "authority": "shared .NET exact-plan/policy/provider approval contract",
    }
    envelope_path = tmp_path / "approval-envelope.json"
    envelope_path.write_text(json.dumps(envelope), encoding="utf-8")
    envelope["content_hash"] = json.loads(subprocess.check_output([
        "dotnet", str(CLI), "hash-document", "--input", str(envelope_path)
    ], text=True))["content_hash"]
    envelope_path.write_text(json.dumps(envelope), encoding="utf-8")

    artifact_path = tmp_path / "release-approval-envelope.json"
    created = subprocess.run([
        "dotnet", str(CLI), "release-approval-artifact",
        "--plan", str(tmp_path / "plan.json"),
        "--decision", str(envelope_path),
        "--output", str(artifact_path),
    ], check=True, capture_output=True, text=True)
    artifact = json.loads(created.stdout)
    assert artifact["plan_hash"] == source["content_hash"]
    assert artifact["approvals"][0]["approval_decision_hash"] == decision["content_hash"]

    envelope["decision_hash"] = "sha256:" + "8" * 64
    envelope.pop("content_hash")
    envelope_path.write_text(json.dumps(envelope), encoding="utf-8")
    envelope["content_hash"] = json.loads(subprocess.check_output([
        "dotnet", str(CLI), "hash-document", "--input", str(envelope_path)
    ], text=True))["content_hash"]
    envelope_path.write_text(json.dumps(envelope), encoding="utf-8")
    rejected = subprocess.run([
        "dotnet", str(CLI), "release-approval-artifact",
        "--plan", str(tmp_path / "plan.json"),
        "--decision", str(envelope_path),
    ], capture_output=True, text=True)
    assert rejected.returncode == 3
    assert json.loads(rejected.stderr)["error"]["code"] == "APPROVAL_ENVELOPE_INVALID"


def test_release_approval_artifact_rejects_null_hash_precedent(tmp_path: Path):
    source = plan()
    source.update({"library_kind": "schlib", "observed_hash": None,
                   "desired_hash": "sha256:" + "6" * 64})
    source["content_hash"] = content_hash(source)
    result, _ = native(tmp_path, **{"source-plan": source})
    assert result.returncode == 0
    rejected = subprocess.run([
        "dotnet", str(CLI), "release-approval-artifact",
        "--plan", str(tmp_path / "plan.json"),
        "--decision", str(tmp_path / "decision.json"),
    ], capture_output=True, text=True)
    assert rejected.returncode == 3
    assert json.loads(rejected.stderr)["error"]["code"] == "PLAN_BINDING_HASH_REQUIRED"
