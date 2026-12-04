"""Bad variant approval inputs refuse as one typed code on every variant action.

design.variant.plan, design.variant.apply and design.variant.delete share one mapping
(VariantApprovalInputs): a missing or unreadable plan/request/ledger file gives 409
VARIANT_APPROVAL_INVALID with details {path}; a wrong schema, a failed content hash, a ledger not
bound to the request or a tampered approval tuple gives 409 VARIANT_APPROVAL_INVALID from the shared
core. A saved request that is not the freshly reproduced one stays VARIANT_APPROVAL_REQUEST_STALE.
Nothing here may surface as an untyped error (INTERNAL_ERROR / ALTIUM_OPERATION_FAILED)."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import qualified_hash

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
STATE = (POC / "VariantStateActions.cs").read_text()
DELETE = (POC / "VariantDeleteActions.cs").read_text()
CORE = (ROOT / "native/managed-plugin/src/Etch.ProviderData/VariantPlanCore.cs").read_text()
MANAGED_API = (ROOT / "docs/MANAGED-API.md").read_text()

TARGET = "ac07adb8-729b-441f-8c71-65182777458a"


def _between(source: str, start: str, end: str) -> str:
    return source[source.index(start):source.index(end, source.index(start))]


HELPER = _between(STATE, "internal static class VariantApprovalInputs", "\n}\n")
APPLY = _between(STATE, "internal static object Apply(", "File.Copy(input.ProjectPath, backup, true);")
PLAN = _between(STATE, "internal static object Plan(", "internal static object Apply(")


def test_shared_mapping_is_typed_409_with_path_details():
    # The variant chain keeps its own code but runs the shared approval-input helper (ApprovalInputs via
    # ApprovalInputGuard); the read/map logic itself is asserted in test_approval_input_errors.py.
    assert 'internal const string Code = "VARIANT_APPROVAL_INVALID";' in HELPER
    assert "internal static JsonObject Read(string path) => ApprovalInputGuard.Read(path, Code);" in HELPER
    assert "internal static T Core<T>(Func<T> action) => ApprovalInputGuard.Core(action, Code);" in HELPER
    assert "catch" not in HELPER and "File." not in HELPER


def test_delete_reuses_the_shared_mapping_instead_of_its_own():
    assert "private static JsonObject ReadDocument(" not in DELETE and "private static T Core<T>(" not in DELETE
    assert '"VARIANT_APPROVAL_INVALID"' not in DELETE
    verify = _between(DELETE, "private static ApprovedPlan RequireApprovedPlan(", "private static void RequireQualified(")
    for call in ("VariantApprovalInputs.Read(planPath)", "VariantApprovalInputs.Read(requestPath)", "VariantApprovalInputs.Read(ledgerPath)",
                 "VariantApprovalInputs.Core(() => VariantPlanCore.RequireApprovalLedger(ledger, request))"):
        assert call in verify
    assert "VariantPlanCore.IsDeletePlan(saved)" in verify and 'saved["document_kind"]?.GetValue<string>()' not in verify


def test_apply_maps_every_approval_input_before_any_native_step():
    for call in ("VariantApprovalInputs.Read(input.PlanPath)", "VariantApprovalInputs.Core(() => { VariantPlanCore.RequirePlan(saved); return saved; })",
                 "VariantApprovalInputs.Read(requestPath)", "VariantApprovalInputs.Read(ledgerPath)",
                 "VariantApprovalInputs.Core(() => VariantPlanCore.RequireApprovalLedger(ledger, request))",
                 "VariantApprovalInputs.Core(() => Build(input, approvals))"):
        assert call in APPLY
    # No raw reads of approval files remain anywhere in apply (receipt/journal reuse the verified ledger).
    for raw in ("Read(input.PlanPath)", "Read(requestPath)", "Read(ledgerPath)"):
        assert STATE.count(raw) == STATE.count("VariantApprovalInputs." + raw)
    # Refusal order: approval chain is verified before the project is resolved or backed up.
    assert APPLY.index("VariantApprovalInputs.Read(ledgerPath)") < APPLY.index("WorkspaceActions.ResolveProject(")
    assert APPLY.index('"VARIANT_APPROVAL_REQUEST_STALE"') < APPLY.index("VariantApprovalInputs.Read(ledgerPath)")


def test_plan_maps_the_optional_ledger():
    assert "VariantApprovalInputs.Read(ServerConfig.Load().RequireAllowedPath(ledgerPath))" in PLAN
    assert "VariantApprovalInputs.Core(() => VariantPlanCore.RequireApprovalLedger(ledger, request))" in PLAN
    assert "VariantApprovalInputs.Core(() => Build(input, approvals))" in PLAN
    assert "RequireApprovalLedger(Read(" not in PLAN


def test_core_reads_caller_fields_without_json_type_errors():
    # Wrong-typed fields must refuse as InvalidDataException (typed), never InvalidOperationException.
    stamped = _between(CORE, "private static void RequireStamped(", "\n    }\n")
    ledger = _between(CORE, "public static JsonArray RequireApprovalLedger(", "\n    }\n")
    keys = _between(CORE, "private static HashSet<string> ApprovalKeys(", "private static void RequireStamped(")
    for section in (stamped, ledger, keys):
        assert "GetValue<string>()" not in section and ".AsArray()" not in section.replace("approvals.DeepClone().AsArray()", "")


def test_managed_api_lists_the_code_for_plan_apply_and_delete():
    assert "apply surfaces the same core errors untyped" not in MANAGED_API
    section = _between(MANAGED_API, "`design.variant.plan` is Altium-free", "The remaining legacy raw actions")
    assert "`VARIANT_APPROVAL_INVALID`" in section and "`VARIANT_APPROVAL_REQUEST_STALE`" in section


# --- shared-core behaviour through the Altium-free CLI (same VariantPlanCore the plugin runs) ---

def observation():
    return {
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


def run(*args):
    return subprocess.run(["dotnet", str(CLI), *map(str, args)], capture_output=True, text=True)


@pytest.fixture
def approved(tmp_path):
    source = tmp_path / "observation.json"
    source.write_text(json.dumps(observation()))
    request = tmp_path / "request.json"
    result = run("plan-variant-delete", "--observation", source, "--output", tmp_path / "plan.json", "--approval-request", request)
    assert result.returncode == 0, result.stderr
    ledger = tmp_path / "ledger.json"
    result = run("approve-variant-plan", "--request", request, "--approved-by", "contract-test", "--output", ledger)
    assert result.returncode == 0, result.stderr
    return source, json.loads(ledger.read_text())


def restamp(value: dict) -> dict:
    value = dict(value)
    value.pop("content_hash", None)
    value["content_hash"] = qualified_hash(value)
    return value


def replan(tmp_path: Path, source: Path, ledger: dict):
    path = tmp_path / "bad-ledger.json"
    path.write_text(json.dumps(ledger))
    return run("plan-variant-delete", "--observation", source, "--output", tmp_path / "out.json", "--approval-ledger", path)


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
def test_restamp_reproduces_the_native_ledger_hash(approved):
    _, ledger = approved
    assert restamp(ledger)["content_hash"] == ledger["content_hash"]


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
@pytest.mark.parametrize("case,message", [
    ("wrong-schema", "Unsupported approval ledger."),
    ("schema-not-a-string", "Unsupported approval ledger."),
    ("hash-mismatch", "approval ledger content_hash mismatch."),
    ("hash-not-a-string", "approval ledger content_hash mismatch."),
    ("not-bound-to-request", "not bound to this exact request"),
    ("request-hash-not-a-string", "not bound to this exact request"),
    ("approvals-not-an-array", "has no approvals"),
    ("tampered-tuple", "approval tuple hash mismatch"),
    ("tuple-hash-not-a-string", "approval tuple hash mismatch"),
])
def test_bad_ledgers_refuse_through_the_typed_core_error(tmp_path, approved, case, message):
    source, ledger = approved
    if case == "wrong-schema":
        bad = restamp({**ledger, "schema": "org.etch.variant-approval-request"})
    elif case == "schema-not-a-string":
        bad = restamp({**ledger, "schema": 5})
    elif case == "hash-mismatch":
        bad = {**ledger, "content_hash": "sha256:" + "0" * 64}
    elif case == "hash-not-a-string":
        bad = {**ledger, "content_hash": 7}
    elif case == "not-bound-to-request":
        bad = restamp({**ledger, "request_hash": "sha256:" + "1" * 64})
    elif case == "request-hash-not-a-string":
        bad = restamp({**ledger, "request_hash": 1})
    elif case == "approvals-not-an-array":
        bad = restamp({**ledger, "approvals": {"not": "an array"}})
    elif case == "tampered-tuple":
        bad = restamp({**ledger, "approvals": [{**ledger["approvals"][0], "risk": "cosmetic"}]})
    else:
        bad = restamp({**ledger, "approvals": [{**ledger["approvals"][0], "tuple_hash": 3}]})
    result = replan(tmp_path, source, bad)
    output = result.stderr + result.stdout
    # The CLI prints the bare message on its generic path; a JSON type error would read differently.
    assert result.returncode == 1 and message in output, output
    assert "InvalidOperationException" not in output
