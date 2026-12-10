"""design.variant.delete is approval-bound exactly like design.variant.apply: a read-only
design.variant.delete_plan writes a stamped variant plan plus approval request, the shared
variant approval ledger (`etch approve-variant-plan`) approves it, and delete re-plans from
live native state and refuses a missing, stale or unapproved plan before any UI step."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (POC / "VariantDeleteActions.cs").read_text()
CORE = (ROOT / "native/managed-plugin/src/Etch.ProviderData/VariantPlanCore.cs").read_text()

TARGET = "ac07adb8-729b-441f-8c71-65182777458a"


def observation(**overrides):
    value = {
        "native_sha256": "sha256:" + "6" * 64,
        "provider_fingerprint": "sha256:" + "f" * 64,
        "target": {"unique_id": TARGET, "description": "H4 Native Base", "index": 1},
        "census": [
            {"unique_id": "a91263f9-1e5a-4e59-9150-4986b2f20c59", "description": "B19 DNF C1", "variations": [{"designator": "C1", "kind": "not-fitted"}]},
            {"unique_id": TARGET, "description": "H4 Native Base", "variations": []},
        ],
        "guards": {"target_unique_uid": True, "description_unique_non_empty": True, "not_current_variant": True,
                   "current_variant_unique_id": None, "no_outjob_reference": True, "outjobs_checked": ["B19-Assembly.OutJob"]},
    }
    value.update(overrides)
    return value


def run(*args):
    result = subprocess.run(["dotnet", str(CLI), *map(str, args)], capture_output=True, text=True)
    return result


def plan(tmp_path: Path, obs: dict, name: str, ledger: Path | None = None):
    source = tmp_path / f"{name}.observation.json"
    source.write_text(json.dumps(obs))
    out, request = tmp_path / f"{name}.plan.json", tmp_path / f"{name}.request.json"
    args = ["plan-variant-delete", "--observation", source, "--output", out, "--approval-request", request]
    if ledger is not None:
        args += ["--approval-ledger", ledger]
    result = run(*args)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout), json.loads(out.read_text()), request


def approve(tmp_path: Path, request: Path, name: str = "ledger") -> Path:
    ledger = tmp_path / f"{name}.json"
    result = run("approve-variant-plan", "--request", request, "--approved-by", "contract-test", "--output", ledger)
    assert result.returncode == 0, result.stderr
    return ledger


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
def test_unapproved_plan_is_blocked_and_approved_plan_is_clean(tmp_path):
    status, unapproved, request = plan(tmp_path, observation(), "a")
    assert status["status"] == "blocked" and unapproved["blockers"][0]["reason"] == "exact approval tuple is absent"
    assert unapproved["schema"] == "org.etch.variant-plan" and unapproved["document_kind"] == "project-variant-delete"
    operation = unapproved["operations"][0]
    assert operation["action"] == "delete" and operation["risk"] == "electrical-risk" and operation["after_hash"] is None
    assert unapproved["target"] == {"unique_id": TARGET, "description": "H4 Native Base", "index": 1}
    assert unapproved["guards"]["no_outjob_reference"] is True and unapproved["census_hash"].startswith("sha256:")
    ledger = approve(tmp_path, request)
    status, approved, _ = plan(tmp_path, observation(), "b", ledger)
    assert status["status"] == "planned" and approved["blockers"] == [] and len(approved["approvals"]) == 1
    assert approved["content_hash"] != unapproved["content_hash"]


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
@pytest.mark.parametrize("change", ["native_sha256", "census", "description", "guards"])
def test_any_bound_input_change_makes_the_approval_stale(tmp_path, change):
    _, _, request = plan(tmp_path, observation(), "a")
    ledger = approve(tmp_path, request)
    obs = observation()
    if change == "native_sha256":
        obs["native_sha256"] = "sha256:" + "7" * 64
    elif change == "census":
        obs["census"][0]["variations"] = []
    elif change == "description":
        obs["target"]["description"] = obs["census"][1]["description"] = "Renamed"
    else:
        obs["guards"]["outjobs_checked"] = []
    source = tmp_path / "changed.json"
    source.write_text(json.dumps(obs))
    # The approved ledger binds the original request: re-planning the changed state refuses it.
    result = run("plan-variant-delete", "--observation", source, "--output", tmp_path / "c.json", "--approval-ledger", ledger)
    assert result.returncode != 0 and "not bound to this exact request" in (result.stderr + result.stdout)


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
@pytest.mark.parametrize("guard", ["target_unique_uid", "description_unique_non_empty", "not_current_variant", "no_outjob_reference"])
def test_failed_guard_never_plans(tmp_path, guard):
    obs = observation()
    obs["guards"][guard] = False
    source = tmp_path / "o.json"
    source.write_text(json.dumps(obs))
    result = run("plan-variant-delete", "--observation", source, "--output", tmp_path / "p.json")
    assert result.returncode != 0 and guard in (result.stderr + result.stdout)


def test_delete_verifies_the_variant_apply_contract_before_any_ui_step():
    for field in ('"plan_path"', '"expected_plan_hash"', '"approval_request_path"', '"approval_ledger_path"'):
        assert field in SOURCE[SOURCE.index("internal static object Delete("):SOURCE.index("var config = ServerConfig.Load();")]
    verify = SOURCE[SOURCE.index("private static ApprovedPlan RequireApprovedPlan("):SOURCE.index("private static string Qualify(")]
    for code in ('"VARIANT_APPROVAL_REQUEST_STALE"', '"VARIANT_PLAN_STALE"', '"VARIANT_PLAN_BLOCKED"'):
        assert code in verify
    assert verify.index("ApprovalRequest(unapproved)") < verify.index("RequireApprovalLedger(ledger, request)") < verify.index("BuildDelete(observation, approvals)")
    delete = SOURCE[SOURCE.index("internal static object Delete("):SOURCE.index("internal static object Plan(")]
    # Same-state re-plan and approval check run in phase "open", before the Variant Management UI.
    assert delete.index("RequireApprovedPlan(") < delete.index('phase = "ui-delete";')
    assert "BuildDelete" in CORE and 'operation["risk"]' not in SOURCE


def test_delete_plan_is_read_only():
    plan_action = SOURCE[SOURCE.index("internal static object Plan("):SOURCE.index("private sealed record Observed(")]
    assert '"VARIANT_DELETE_PLAN_MUTATED_FILE"' in plan_action and "SetModified(false)" in plan_action
    for forbidden in ("DM_SaveSingleDocument", "DeleteThroughVariantManager", "File.WriteAllBytes(path"):
        assert forbidden not in plan_action


def test_expected_hashes_accept_bare_lower_case_hex():
    """VARIANT-DELETE-HASH-PREFIX: like other hash-bound actions, delete_plan and delete take an expected hash as
    bare lower-case hex or "sha256:<hex>" and normalise it to "sha256:<hex>"; only a non-SHA-256 is HASH_INVALID."""
    qualify = SOURCE[SOURCE.index("private static string Qualify(string value, string name)"):SOURCE.index("/// <summary>Open Variant Management")]
    assert "FileSha256.Bare(value)" in qualify and '"HASH_INVALID"' in qualify and '"sha256:" + bare' in qualify
    assert "RequireQualified(" not in SOURCE
    delete = SOURCE[SOURCE.index("internal static object Delete("):SOURCE.index("internal static object Plan(")]
    plan = SOURCE[SOURCE.index("internal static object Plan("):SOURCE.index("private sealed record Observed(")]
    for action in (delete, plan):
        assert 'Qualify(Required(parameters, "expected_project_sha256"), "expected_project_sha256")' in action
    assert 'Qualify(Required(parameters, "expected_plan_hash"), "expected_plan_hash")' in delete


@pytest.mark.parametrize("action", ["design.variant.delete", "design.variant.delete_plan", "design.variant.pull"])
def test_project_is_the_current_param_name(action):
    """PARAM_DEPRECATED check: `project` is canonical for variant delete/pull (no warning, sent as the wire name
    project_path); only the old name project_path warns, and the warning names `project`."""
    from etch_for_altium import etch_naming
    wire, params, warnings = etch_naming.resolve(action, {"project": "C:/w/A.PrjPcb"})
    assert params == {"project_path": "C:/w/A.PrjPcb"} and warnings == []
    _, params, warnings = etch_naming.resolve(action, {"project_path": "C:/w/A.PrjPcb"})
    assert [(w["code"], w["param"], w["replacement"]) for w in warnings] == [("PARAM_DEPRECATED", "project_path", "project")]
