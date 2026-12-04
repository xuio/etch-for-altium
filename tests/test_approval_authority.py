"""Security decision A / review F1 and F8: approvals are sealed by the plugin's host key and single use
is enforced by a plugin-owned ledger. The CLI commands run the exact ProviderData code the plugin runs."""
from __future__ import annotations

from copy import deepcopy
import json
from pathlib import Path
import subprocess

import pytest

from etch_for_altium.library_state import content_hash


ROOT = Path(__file__).parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
AUTHORITY = (ROOT / "native/managed-plugin/src/Etch.ProviderData/ApprovalAuthority.cs").read_text(encoding="utf-8")
needs_cli = pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli Release build missing")
NOW = "1787410000000"


def run(*args):
    return subprocess.run(["dotnet", str(CLI), *map(str, args)], capture_output=True, text=True)


def error(result) -> dict:
    assert result.returncode == 3, result.stderr + result.stdout
    return json.loads(result.stderr.strip().splitlines()[-1])["error"]


def write(path: Path, value) -> Path:
    path.write_text(json.dumps(value), encoding="utf-8")
    return path


def stamp(tmp_path: Path, value: dict) -> dict:
    value = {key: item for key, item in value.items() if key != "content_hash"}
    probe = write(tmp_path / "hash-probe.json", value)
    value["content_hash"] = json.loads(run("hash-document", "--input", probe).stdout)["content_hash"]
    return value


def assertion(kind: str) -> dict:
    value = {
        "schema": "org.etch.approval-principal-assertion", "version": "1.0.0",
        "principal": {"identity": "operator:alice" if kind == "operator" else "llm:agent", "kind": kind},
        "channel": "cli" if kind == "operator" else "mcp",
        "mode": "operator-directed" if kind == "operator" else "autonomous",
        "allowed_tiers": ["low", "elevated", "top"] if kind == "operator" else ["low"],
    }
    value["content_hash"] = content_hash(value)
    return value


def plan_document(risk: str, target: str = "C:/candidate/Test.PcbDoc") -> dict:
    value = {
        "schema": "org.etch.test-plan", "version": "1.0.0", "target_path": target,
        "native_sha256": "sha256:" + "1" * 64, "policy_hash": "sha256:" + "2" * 64,
        "provider_fingerprint": "sha256:" + "3" * 64,
        "operations": [{"address": "pcb/test", "action": "update", "risk": risk}], "blockers": [],
        "summary": {"operation_count": 1, "blocker_count": 0},
    }
    value["content_hash"] = content_hash(value)
    return value


class Host:
    def __init__(self, tmp_path: Path):
        self.tmp = tmp_path
        self.authority = tmp_path / "plugin-instance"
        self.operator = assertion("operator")
        self.llm = assertion("llm")
        write(tmp_path / "operator.json", self.operator)
        write(tmp_path / "llm.json", self.llm)
        self.pins = [self.operator["content_hash"], self.llm["content_hash"]]

    def plan(self, risk: str = "top", name: str = "plan", target: str = "C:/candidate/Test.PcbDoc") -> Path:
        plan = plan_document(risk, target)
        path = write(self.tmp / f"{name}.json", plan)
        write(self.tmp / f"{name}-review.json", stamp(self.tmp, {"schema": "org.etch.plan-review", "version": "1.0.0", "plan_hash": plan["content_hash"]}))
        return path

    def mint(self, plan: Path, who: str = "operator", tier: str = "top", authority: Path | None = None) -> dict:
        output = self.tmp / f"approval-{who}-{tier}.json"
        args = ["approval-mint", "--plan", plan, "--review", plan.with_name(plan.stem + "-review.json"),
                "--assertion", self.tmp / f"{who}.json", "--tier", tier, "--decision-unix-ms", NOW,
                "--authority-dir", authority or self.authority, "--output", output]
        if tier == "top":
            args += ["--directive-ref", "goal:approval-authority"]
        for pin in self.pins:
            args += ["--allowlist", pin]
        result = run(*args)
        assert result.returncode == 0, result.stderr
        return json.loads(output.read_text())

    def apply(self, approval: dict, plan: Path, ledger: str = "caller-ledger.json", consume: bool = False, pins=None):
        path = write(self.tmp / "candidate-approval.json", approval)
        args = ["verify-approval-authority", "--approval", path, "--ledger", self.tmp / ledger, "--plan", plan,
                "--authority-dir", self.authority]
        for pin in self.pins if pins is None else pins:
            args += ["--allowlist", pin]
        if consume:
            args += ["--consume", "1"]
        return run(*args)


@pytest.fixture
def host(tmp_path):
    return Host(tmp_path)


@needs_cli
def test_plugin_minted_approval_is_accepted(host):
    plan = host.plan()
    approval = host.mint(plan)
    assert approval["decision_mac"].startswith("hmac-sha256:")
    assert approval["principal_assertion"]["content_hash"] == host.operator["content_hash"]
    result = host.apply(approval, plan)
    assert result.returncode == 0 and json.loads(result.stdout)["status"] == "bound", result.stderr
    key = (host.authority / "approval-decision.key").read_text()
    assert key not in json.dumps(approval)


@needs_cli
def test_f1_forged_operator_decision_is_refused(host, tmp_path):
    """The F1 attack: only an LLM (LOW-only) principal is pinned; the attacker writes an operator TOP decision."""
    plan = host.plan()
    forged = run("approval-decision", "--plan", plan, "--output", tmp_path / "forged-decision.json", "--principal", "operator:mallory",
                 "--principal-kind", "operator", "--channel", "cli", "--mode", "operator-directed", "--tier", "top",
                 "--directive-ref", "x", "--decision-unix-ms", NOW, "--assertion-hash", host.llm["content_hash"])
    assert forged.returncode == 0, forged.stderr
    decision = json.loads((tmp_path / "forged-decision.json").read_text())
    plan_hash = json.loads(plan.read_text())["content_hash"]
    envelope = stamp(tmp_path, {
        "schema": "org.etch.plan-approval", "version": "1.1.0", "status": "approved", "plan_hash": plan_hash,
        "decision": decision, "decision_hash": decision["content_hash"], "approvals": [],
        "principal_assertion_hash": host.llm["content_hash"], "authority": "forged"})
    # The pre-fix apply path accepts it (structure, binding and pin only) ...
    old = run("verify-approval-inputs", "--approval", write(tmp_path / "old.json", envelope), "--ledger", tmp_path / "none.json", "--plan", plan)
    assert old.returncode == 0, old.stderr
    # ... the sealed path refuses it unsealed, with a guessed MAC, and with the LLM assertion embedded.
    assert error(host.apply(envelope, plan, pins=[host.llm["content_hash"]]))["code"] == "APPROVAL_DECISION_UNSEALED"
    guessed = stamp(tmp_path, {**envelope, "decision_mac": "hmac-sha256:" + "0" * 64, "principal_assertion": host.llm})
    assert error(host.apply(guessed, plan, pins=[host.llm["content_hash"]]))["code"] == "APPROVAL_DECISION_MAC_INVALID"


@needs_cli
def test_pre_sealing_approval_must_be_re_approved(host, tmp_path):
    plan = host.plan()
    legacy = {key: value for key, value in host.mint(plan).items() if key not in ("decision_mac", "principal_assertion")}
    body = error(host.apply(stamp(tmp_path, legacy), plan))
    assert body["code"] == "APPROVAL_DECISION_UNSEALED" and body["status"] == 403
    assert "re-approve with this version" in body["message"]


@needs_cli
def test_tampered_mac_or_other_host_key_is_refused(host, tmp_path):
    plan = host.plan()
    approval = host.mint(plan)
    mac = approval["decision_mac"]
    tampered = stamp(tmp_path, {**approval, "decision_mac": mac[:-1] + ("0" if mac[-1] != "0" else "1")})
    assert error(host.apply(tampered, plan))["code"] == "APPROVAL_DECISION_MAC_INVALID"
    other = host.mint(plan, authority=tmp_path / "other-host")
    assert error(host.apply(other, plan))["code"] == "APPROVAL_DECISION_MAC_INVALID"


@needs_cli
def test_decision_for_another_plan_or_tier_is_refused(host, tmp_path):
    plan = host.plan()
    low_plan = host.plan("mechanical", "low-plan", "C:/candidate/Other.PcbDoc")
    low = host.mint(low_plan, "operator", "elevated")
    # Another plan: the binding check refuses before any mutation.
    assert error(host.apply(low, plan))["code"] == "APPROVAL_SIDECAR_BINDING_STALE"
    # Raising the tier (and restamping the decision) breaks the seal.
    decision = deepcopy(low["decision"])
    decision.update({"tier": "top", "directive_ref": "x"})
    decision["content_hash"] = content_hash({k: v for k, v in decision.items() if k != "content_hash"})
    raised = stamp(tmp_path, {**low, "decision": decision, "decision_hash": decision["content_hash"]})
    assert error(host.apply(raised, low_plan))["code"] == "APPROVAL_DECISION_MAC_INVALID"


@needs_cli
def test_swapped_assertion_or_revoked_pin_is_refused(host, tmp_path):
    plan = host.plan("low", "low-plan")
    approval = host.mint(plan, "llm", "low")
    swapped = stamp(tmp_path, {**approval, "principal_assertion": host.operator})
    assert error(host.apply(swapped, plan))["code"] == "APPROVAL_PRINCIPAL_MISMATCH"
    assert error(host.apply(approval, plan, pins=[host.operator["content_hash"]]))["code"] == "PRINCIPAL_ASSERTION_REVOKED"


@needs_cli
def test_mint_refuses_a_tier_the_assertion_does_not_allow(host, tmp_path):
    plan = host.plan()
    result = run("approval-mint", "--plan", plan, "--review", plan.with_name("plan-review.json"), "--assertion", tmp_path / "llm.json",
                 "--tier", "top", "--directive-ref", "x", "--decision-unix-ms", NOW, "--authority-dir", host.authority,
                 "--output", tmp_path / "out.json", "--allowlist", host.llm["content_hash"])
    assert error(result)["code"] == "PRINCIPAL_TIER_NOT_ALLOWLISTED"


@needs_cli
def test_f8_replay_with_a_fresh_caller_ledger_is_refused(host):
    plan = host.plan()
    approval = host.mint(plan)
    first = host.apply(approval, plan, ledger="ledger-a.json", consume=True)
    assert first.returncode == 0, first.stderr
    assert error(host.apply(approval, plan, ledger="fresh-ledger-b.json"))["code"] == "APPROVAL_REPLAYED"
    assert error(host.apply(approval, plan, ledger="fresh-ledger-c.json", consume=True))["code"] == "APPROVAL_REPLAYED"


def test_plugin_runs_the_shared_authority_on_every_path():
    attribution = (POC / "ApprovalAttributionActions.cs").read_text(encoding="utf-8")
    lifecycle = (POC / "PlanLifecycleActions.cs").read_text(encoding="utf-8")
    read_inputs = attribution[attribution.index("private static Inputs ReadInputs("):attribution.index("internal static void Attach(")]
    assert "ApprovalAuthority.RequireSealed(approval, decision, ApprovalHostKey.Load()" in read_inputs
    require = attribution[attribution.index("internal static Attribution Require("):attribution.index("private static Inputs ReadInputs(")]
    assert "ApprovalLedgerStore.RequireUnused(ServerConfig.Root" in require
    commit = attribution[attribution.index("internal static void Commit("):attribution.index("internal static object Query(")]
    assert commit.index("ApprovalLedgerStore.Consume(ServerConfig.Root") < commit.index("Stamp(attribution.LedgerPath")
    approve = lifecycle[lifecycle.index("internal static object Approve("):lifecycle.index("internal static object Reject(")]
    assert "ApprovalAuthority.Mint(" in approve and "ApprovalDecisionCore.Create(" not in approve
    assert "CryptographicOperations.FixedTimeEquals" in AUTHORITY and "FileMode.CreateNew" in AUTHORITY


def test_host_key_never_reaches_config_health_or_receipts():
    for path in POC.glob("*.cs"):
        text = path.read_text(encoding="utf-8")
        if path.name == "ApprovalAttributionActions.cs":
            continue
        assert "ApprovalHostKey" not in text or path.name == "PlanLifecycleActions.cs", path.name
        assert "approval-decision.key" not in text, path.name
