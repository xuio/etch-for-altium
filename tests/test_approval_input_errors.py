"""Bad approval inputs refuse as one typed code on every approval channel, before any native step.

One shared helper (ProviderData ``ApprovalInputs``, mapped once in the Poc by ``ApprovalInputGuard``)
reads every caller-supplied approval input:

* the generic ``approval_path`` channel (``ApprovalAttributionActions``) used by every attributed apply,
* the design.pcb plan/apply approval ledger (``DesignPlanCore.RequireApprovalLedgerFile``),
* the plan.review/approve/reject plan and review files (``PlanLifecycleActions``),
* the variant chain (``VariantApprovalInputs``), which keeps its own ``VARIANT_APPROVAL_INVALID``.

A missing, unreadable, corrupt or non-object file gives 409 ``APPROVAL_INPUT_INVALID`` with details
``{path}``; a failed design-ledger contract gives the same code with the core's message. Existing
typed codes (schema, stamp, binding, tier, replay, ``APPROVAL_LEDGER_NOT_FOUND``, a non-object design
ledger's ``JSON_DOCUMENT_INVALID``) are unchanged. Nothing may surface as an untyped error."""
from __future__ import annotations

import json
import subprocess
from copy import deepcopy
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import build_bundle, qualified_hash
from etch_for_altium.library_state import content_hash
from etch_for_altium.pcb_mirror import project
from monorepo_files import require  # noqa: E402

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
SRC = ROOT / "native/managed-plugin/src"
POC = SRC / "Etch.Plugin"
SHARED = (SRC / "Etch.ProviderData/ApprovalInputs.cs").read_text()
DESIGN_CORE = (SRC / "Etch.ProviderData/DesignPlanCore.cs").read_text()
DECISION_CORE = (SRC / "Etch.ProviderData/ApprovalDecisionCore.cs").read_text()
ATTRIBUTION = (POC / "ApprovalAttributionActions.cs").read_text()
LIFECYCLE = (POC / "PlanLifecycleActions.cs").read_text()
DESIGN_PCB = (POC / "DesignPcbStateActions.cs").read_text()
MANAGED_API = (ROOT / "docs/MANAGED-API.md").read_text()
SNAPSHOT = ROOT / "tests/fixtures/receipts/etch-d3-m4-pcb-native-snapshot.json"
MIGRATION = qualified_hash({"registry": "m7-crosscheck"})
CODE = "APPROVAL_INPUT_INVALID"


def _between(source: str, start: str, end: str) -> str:
    return source[source.index(start):source.index(end, source.index(start))]


def _method(source: str, signature: str) -> str:
    start = source.index(signature)
    ends = [i for i in (source.find("\n    " + kind + " static ", start + 1) for kind in ("public", "internal", "private")) if i > 0]
    ends.append(source.find("\n}", start))
    return source[start:min(ends)]


# --- source contracts --------------------------------------------------------------------------

def test_shared_helper_maps_file_and_core_failures_to_one_code():
    assert f'public const string Code = "{CODE}";' in SHARED
    parse = _method(SHARED, "public static JsonNode? Parse(")
    for kind in ("IOException", "UnauthorizedAccessException", "JsonException"):
        assert kind in parse  # missing / locked / corrupt file
    assert "throw new ApprovalInputException(code, error.Message, path)" in parse
    read = _method(SHARED, "public static JsonObject Read(")
    assert "Parse(path, code) as JsonObject ?? throw new ApprovalInputException(code," in read and ", path)" in read
    core = _method(SHARED, "public static T Core<T>(")
    assert "catch (InvalidDataException error) { throw new ApprovalInputException(code, error.Message); }" in core
    # Every caller-supplied field is read type-safely in the shared helper.
    assert "GetValue<string>()" not in SHARED and ".AsArray()" not in SHARED


def test_poc_maps_the_shared_refusal_in_exactly_one_place():
    guard = ATTRIBUTION[ATTRIBUTION.index("internal static class ApprovalInputGuard"):]
    assert ("catch (ApprovalInputException error) { throw new ApiException(error.Status, error.Code, error.Message, "
            "(object?)error.Details ?? (error.Path is null ? null : new { path = error.Path })); }") in guard
    catches = {path.name for path in POC.glob("*.cs") if "catch (ApprovalInputException" in path.read_text()}
    assert catches == {"ApprovalAttributionActions.cs"}
    # The code literal lives only in the shared helper; no Poc copy of it or of the read/map logic.
    for path in POC.glob("*.cs"):
        text = path.read_text()
        assert f'"{CODE}"' not in text, path.name
    variant = (POC / "VariantStateActions.cs").read_text()
    helper = _between(variant, "internal static class VariantApprovalInputs", "\n}\n")
    assert "ApprovalInputGuard.Read(path, Code)" in helper and "ApprovalInputGuard.Core(action, Code)" in helper


def test_generic_channel_reads_only_through_the_shared_helper():
    require = _method(ATTRIBUTION, "internal static Attribution Require(")
    inputs = _method(ATTRIBUTION, "private static Inputs ReadInputs(")
    assert "ReadInputs(parameters)" in require
    assert "ApprovalInputGuard.Run(() => ApprovalInputs.Bind(inputs.Approval, inputs.Decision, plan))" in require
    assert "ApprovalInputGuard.Run(() => ApprovalInputs.RequireNotReplayed(inputs.Ledger, decisionHash))" in require
    assert "ApprovalInputGuard.Run(() => ApprovalInputs.ReadApproval(approvalPath))" in inputs
    assert "ApprovalInputGuard.Run(() => ApprovalInputs.ReadAttributionLedger(ledgerPath))" in inputs
    commit = _method(ATTRIBUTION, "internal static void Commit(")
    assert "ApprovalInputs.ReadAttributionLedger(attribution.LedgerPath)" in commit
    assert "ApprovalInputGuard.Read(assertionPath)" in _method(LIFECYCLE, "internal static object Approve(")
    # No private copies of the stamp/ledger readers and no raw reads of approval inputs remain.
    for copy in ("private static void RequireStamped(", "private static JsonObject ReadLedger("):
        assert copy not in ATTRIBUTION and copy not in LIFECYCLE
    assert "GetValue<string>()" not in require + inputs
    assert ATTRIBUTION.count("ProviderDocuments.Read(") == 1  # plan.attribution.query's receipt only


def test_plan_lifecycle_reads_plan_and_review_through_the_shared_helper():
    assert "ProviderDocuments.Read(" not in LIFECYCLE
    assert "ApprovalInputGuard.Run(() => ApprovalInputs.ReadPlan(path))" in LIFECYCLE
    for action in ("internal static object Approve(", "internal static object Reject("):
        body = _method(LIFECYCLE, action)
        assert "ApprovalInputGuard.Run(() => ApprovalInputs.ReadReview(reviewPath, plan))" in body
        assert body.index("ApprovalInputs.ReadReview(") < body.index("Stamp(")


def test_design_pcb_ledger_uses_the_shared_helper_and_keeps_existing_codes():
    build = _method(DESIGN_PCB, "private static (JsonObject Plan, JsonObject Request) Build(")
    assert "ApprovalInputGuard.Run(() => DesignPlanCore.RequireApprovalLedgerFile(input.ApprovalLedgerPath, request))" in build
    assert "ApprovalInputGuard.Core(() => DesignPlanCore.BuildPcbPlan(" in build
    assert "RequireApprovalLedger(ReadJson(" not in DESIGN_PCB
    assert '"APPROVAL_LEDGER_NOT_FOUND"' in _method(DESIGN_PCB, "private static InputsValue Inputs(")
    ledger_file = _method(DESIGN_CORE, "public static JsonArray RequireApprovalLedgerFile(")
    assert 'ApprovalInputs.Parse(path) as JsonObject ?? throw new ApprovalInputException(422, "JSON_DOCUMENT_INVALID", path)' in ledger_file
    assert "ApprovalInputs.Core(() => RequireApprovalLedger(ledger, request))" in ledger_file
    for section in (_method(DESIGN_CORE, "public static JsonArray RequireApprovalLedger("),
                    _method(DESIGN_CORE, "private static HashSet<string> ApprovalKeys(")):
        assert "GetValue<string>()" not in section and "?.AsArray()" not in section


def test_decision_verification_reads_caller_fields_type_safely():
    for name in ("public static JsonObject Verify(", "public static JsonObject VerifyAssertion(", "public static string RequiredTier("):
        assert "GetValue<string>()" not in _method(DECISION_CORE, name), name
    assert "GetValue<long>()" not in _method(DECISION_CORE, "public static JsonObject Verify(")


# Each attributed apply refuses bad approval inputs before its first lock, backup, document open,
# native comparison, UI or write. (action file, method signature, markers that must come later)
PREFLIGHT_ORDER = [
    ("AnnotationSwapActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     ["SavedPlanInputs.AnnotationSwap(planPath, expected)", "Context(client,", "SyncCheckCompiled(", "ApprovalAttributionActions.Require("]),
    ("ProjectOptionsActions.cs", "internal static object Apply(JsonElement parameters)",
     ["ProviderStateLock.Acquire(", "Observe(projectPath)", "ApprovalAttributionActions.Require("]),
    ("OutJobStateActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     ["WorkspaceActions.ResolveProject(", "ProviderStateLock.Acquire(", "ApprovalAttributionActions.Require("]),
    ("DraftsmanStateActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     ["ProviderStateLock.Acquire(", "ApprovalAttributionActions.Require("]),
    ("DraftsmanDrawingActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     ["ProviderStateLock.Acquire(", "ApprovalAttributionActions.Require("]),
    ("WorkspaceStateActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     ["ProviderStateLock.Acquire(", "ApprovalAttributionActions.Require("]),
    ("PcbEcoStateActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     ["Compare(client,", "Write(planPath, saved)", "ApprovalAttributionActions.Require("]),
    ("ProjectConvergenceActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     ["BuildFresh(client,", "ApprovalAttributionActions.Require("]),
    ("LibraryStateActions.cs", "private static object ConvergeCoreFrozen(",
     ["ProviderStateLock.Acquire(", "ApprovalAttributionActions.Require("]),
    ("DesignPcbStateActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     ["ProviderStateLock.Acquire(", "Build(input, candidateTarget:", "ApprovalAttributionActions.Require("]),
    ("SettingsUmbrella.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     ["ReadDocument(parameters, \"plan\"", "ApprovalAttributionActions.Require("]),
    ("SystemScriptActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     ["File.ReadAllText(planPath)", "RequireAllowlisted(actual)", "ApprovalAttributionActions.Require("]),
]


@pytest.mark.parametrize("name,signature,later", PREFLIGHT_ORDER, ids=[row[0] for row in PREFLIGHT_ORDER])
def test_every_attributed_apply_preflights_before_any_native_step(name, signature, later):
    source = (POC / name).read_text()
    body = source[source.index(signature):]
    # The main path's Require (a zero-change NoOp may consume a supplied approval earlier, after the preflight).
    start = body.index("var attribution =") if "var attribution =" in body else 0
    body = body[:body.index("ApprovalAttributionActions.Require(", start) + 40]
    preflight = body.index("ApprovalAttributionActions.Preflight(parameters);")
    for marker in later:
        assert preflight < body.index(marker), (name, marker)
    assert "File.Copy(" not in body[:preflight] and "IClientHelper." not in body[:preflight], name


def test_every_generic_channel_caller_is_covered():
    callers = {path.name for path in POC.glob("*.cs") if "ApprovalAttributionActions.Require(" in path.read_text()}
    assert callers == {row[0] for row in PREFLIGHT_ORDER}
    preflight = _method(ATTRIBUTION, "internal static void Preflight(")
    assert 'parameters.TryGetProperty("approval_path", out _)' in preflight and "_composite is null" in preflight


def test_managed_api_documents_the_code_on_every_affected_action():
    assert f"`{CODE}`" in MANAGED_API
    section = MANAGED_API[MANAGED_API.index(f"### Approval-input refusals (`{CODE}`)"):]
    section = section[:section.index("\n### ", 4)]
    for action in ("design.annotation_swap.apply", "project.options.apply", "design.outjob.apply", "design.workspace.apply",
                   "design.draftsman.apply", "pcb.eco_from_schematic", "project.convergence.apply", "library.state.apply",
                   "design.pcb.plan", "design.pcb.apply", "system.script.apply", "plan.review", "plan.approve", "plan.reject"):
        assert f"`{action}`" in section, action


# --- behaviour through the Altium-free CLI (the same ProviderData code the plugin runs) ---------

needs_cli = pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")


def run(*args):
    return subprocess.run(["dotnet", str(CLI), *map(str, args)], capture_output=True, text=True)


def error(result) -> dict:
    assert result.returncode == 3, result.stderr + result.stdout
    assert "InvalidOperationException" not in result.stderr
    return json.loads(result.stderr.strip().splitlines()[-1])["error"]


def write(path: Path, value) -> Path:
    path.write_text(value if isinstance(value, str) else json.dumps(value), encoding="utf-8")
    return path


def stamp(tmp_path: Path, value: dict) -> dict:
    """content_hash exactly as ProviderDocuments.QualifiedHash computes it."""
    value = {key: item for key, item in value.items() if key != "content_hash"}
    probe = write(tmp_path / "hash-probe.json", value)
    value["content_hash"] = json.loads(run("hash-document", "--input", probe).stdout)["content_hash"]
    return value


def plan_document(risk: str = "top") -> dict:
    value = {
        "schema": "org.etch.test-plan", "version": "1.0.0", "target_path": "C:/candidate/Test.PcbDoc",
        "native_sha256": "sha256:" + "1" * 64, "policy_hash": "sha256:" + "2" * 64,
        "provider_fingerprint": "sha256:" + "3" * 64,
        "operations": [{"address": "pcb/test", "action": "update", "risk": risk}], "blockers": [],
        "summary": {"operation_count": 1, "blocker_count": 0},
    }
    value["content_hash"] = content_hash(value)
    return value


@pytest.fixture
def approval(tmp_path):
    plan = plan_document()
    plan_path = write(tmp_path / "plan.json", plan)
    decision_path = tmp_path / "decision.json"
    result = run("approval-decision", "--plan", plan_path, "--output", decision_path, "--principal", "operator:test",
                 "--principal-kind", "operator", "--channel", "cli", "--mode", "operator-directed", "--tier", "top",
                 "--directive-ref", "goal:approval-input-errors", "--decision-unix-ms", "1787410000000",
                 "--assertion-hash", "sha256:" + "4" * 64)
    assert result.returncode == 0, result.stderr
    decision = json.loads(decision_path.read_text())
    envelope = stamp(tmp_path, {
        "schema": "org.etch.plan-approval", "version": "1.1.0", "status": "approved",
        "plan_path": str(plan_path), "plan_hash": plan["content_hash"], "review_path": str(tmp_path / "review.json"),
        "review_hash": "sha256:" + "7" * 64, "decision": decision, "decision_hash": decision["content_hash"],
        "approvals": [], "principal_assertion_hash": decision["assertion_hash"], "authority": "test",
    })
    return plan_path, envelope


def channel(tmp_path, envelope, ledger=None, plan_path=None, raw=None):
    approval_path = tmp_path / "approval.json"
    if raw is not None:
        write(approval_path, raw)
    elif envelope is not None:
        write(approval_path, envelope)
    args = ["verify-approval-inputs", "--approval", approval_path, "--ledger", ledger or tmp_path / "absent-ledger.json"]
    if plan_path is not None:
        args += ["--plan", plan_path]
    return run(*args), approval_path


@needs_cli
def test_generic_channel_accepts_a_bound_approval(tmp_path, approval):
    plan_path, envelope = approval
    result, _ = channel(tmp_path, envelope, plan_path=plan_path)
    assert result.returncode == 0 and json.loads(result.stdout)["status"] == "bound", result.stderr


@needs_cli
@pytest.mark.parametrize("case", ["missing", "corrupt", "non-object"])
def test_generic_channel_bad_approval_file_is_typed_with_path(tmp_path, approval, case):
    _, envelope = approval
    raw = {"missing": None, "corrupt": "{\"schema\": ", "non-object": "[1, 2]"}[case]
    result, path = channel(tmp_path, None if case == "missing" else envelope, raw=raw)
    body = error(result)
    assert body["code"] == CODE and body["status"] == 409 and body["details"] == {"path": str(path)}


@needs_cli
@pytest.mark.parametrize("case,code", [
    ("wrong-schema", "DOCUMENT_SCHEMA_INVALID"),
    ("schema-not-a-string", "DOCUMENT_SCHEMA_INVALID"),
    ("hash-not-a-string", "DOCUMENT_HASH_STALE"),
    ("decision-missing", "APPROVAL_DECISION_MISSING"),
    ("decision-schema-not-a-string", "APPROVAL_DECISION_SCHEMA_INVALID"),
])
def test_generic_channel_existing_codes_are_kept_and_type_safe(tmp_path, approval, case, code):
    _, envelope = approval
    bad = deepcopy(envelope)
    if case == "wrong-schema":
        bad = stamp(tmp_path, {**bad, "schema": "org.etch.plan-review"})
    elif case == "schema-not-a-string":
        bad = stamp(tmp_path, {**bad, "schema": 5})
    elif case == "hash-not-a-string":
        bad["content_hash"] = 7
    elif case == "decision-missing":
        bad = stamp(tmp_path, {key: value for key, value in bad.items() if key != "decision"})
    else:
        bad = stamp(tmp_path, {**bad, "decision": {**bad["decision"], "schema": 3}})
    assert error(channel(tmp_path, bad)[0])["code"] == code


@needs_cli
@pytest.mark.parametrize("case,code", [
    ("unbound-plan", "APPROVAL_SIDECAR_BINDING_STALE"),
    ("status-not-a-string", "APPROVAL_SIDECAR_BINDING_STALE"),
    ("replayed", "APPROVAL_REPLAYED"),
])
def test_generic_channel_unbound_or_replayed_keeps_its_code(tmp_path, approval, case, code):
    plan_path, envelope = approval
    ledger = None
    if case == "unbound-plan":
        envelope = stamp(tmp_path, {**envelope, "plan_hash": "sha256:" + "9" * 64})
    elif case == "status-not-a-string":
        envelope = stamp(tmp_path, {**envelope, "status": 1})
    else:
        ledger = write(tmp_path / "ledger.json", stamp(tmp_path, {
            "schema": "org.etch.approval-consumption-ledger", "version": "1.0.0",
            "entries": [{"decision_hash": 5}, {"decision_hash": envelope["decision_hash"]}]}))
    assert error(channel(tmp_path, envelope, ledger=ledger, plan_path=plan_path)[0])["code"] == code


@needs_cli
@pytest.mark.parametrize("case,code", [
    ("corrupt", CODE),
    ("non-object", CODE),
    ("wrong-schema", "DOCUMENT_SCHEMA_INVALID"),
    ("entries-not-an-array", "APPROVAL_LEDGER_INVALID"),
])
def test_generic_channel_bad_attribution_ledger(tmp_path, approval, case, code):
    _, envelope = approval
    ledger = tmp_path / "ledger.json"
    good = {"schema": "org.etch.approval-consumption-ledger", "version": "1.0.0", "entries": []}
    write(ledger, {"corrupt": "{", "non-object": "\"text\"",
                   "wrong-schema": json.dumps(stamp(tmp_path, {**good, "schema": "org.etch.plan-approval"})),
                   "entries-not-an-array": json.dumps(stamp(tmp_path, {**good, "entries": {}}))}[case])
    body = error(channel(tmp_path, envelope, ledger=ledger)[0])
    assert body["code"] == code
    if code == CODE:
        assert body["details"] == {"path": str(ledger)}


# design.pcb ledger -------------------------------------------------------------------------------

@pytest.fixture
def design(tmp_path):
    snapshot = json.loads(require(SNAPSHOT).read_text())
    snapshot["routes"] = []
    source = project(snapshot)["bundle_input"]
    build_bundle(source, tmp_path / "observed")
    desired = deepcopy(source)
    stack = desired["collections"]["layer-stacks"][0]
    stack["ownership"] = "managed"
    stack["spec"]["layers"][0]["copper_thickness_nm"] += 2_540
    build_bundle(desired, tmp_path / "desired")
    request = tmp_path / "request.json"
    assert design_plan(tmp_path, request=request).returncode == 0
    ledger = tmp_path / "ledger.json"
    result = run("approve-design-plan", "--request", request, "--approved-by", "contract-test", "--output", ledger)
    assert result.returncode == 0, result.stderr
    return json.loads(ledger.read_text())


def design_plan(tmp_path: Path, ledger: Path | None = None, request: Path | None = None):
    args = ["plan-design-pcb", "--desired-manifest", tmp_path / "desired/manifest.json", "--desired-objects", tmp_path / "desired",
            "--observed-manifest", tmp_path / "observed/manifest.json", "--observed-objects", tmp_path / "observed",
            "--migration-fingerprint", MIGRATION, "--output", tmp_path / "plan-out.json"]
    if request is not None:
        args += ["--approval-request", request]
    if ledger is not None:
        args += ["--approval-ledger", ledger]
    return run(*args)


def restamp(value: dict) -> dict:
    value = {key: item for key, item in value.items() if key != "content_hash"}
    value["content_hash"] = qualified_hash(value)
    return value


@needs_cli
def test_design_ledger_accepts_the_approved_ledger(tmp_path, design):
    assert restamp(design)["content_hash"] == design["content_hash"]
    result = design_plan(tmp_path, write(tmp_path / "good.json", design))
    assert result.returncode == 0 and json.loads(result.stdout)["status"] == "planned", result.stderr


@needs_cli
@pytest.mark.parametrize("case", ["missing", "corrupt"])
def test_design_ledger_bad_file_is_typed_with_path(tmp_path, design, case):
    path = tmp_path / "bad-ledger.json"
    if case == "corrupt":
        write(path, "{\"schema\"")
    body = error(design_plan(tmp_path, path))
    assert body["code"] == CODE and body["status"] == 409 and body["details"] == {"path": str(path)}


@needs_cli
def test_design_ledger_non_object_keeps_json_document_invalid(tmp_path, design):
    body = error(design_plan(tmp_path, write(tmp_path / "bad-ledger.json", "[]")))
    assert body["code"] == "JSON_DOCUMENT_INVALID" and body["status"] == 422


@needs_cli
@pytest.mark.parametrize("case,message", [
    ("wrong-schema", "Unsupported design approval ledger."),
    ("schema-not-a-string", "Unsupported design approval ledger."),
    ("hash-mismatch", "content_hash mismatch."),
    ("hash-not-a-string", "content_hash mismatch."),
    ("unbound", "not bound to this exact approval request"),
    ("request-hash-not-a-string", "not bound to this exact approval request"),
    ("approvals-not-an-array", "has no approvals"),
    ("tampered-tuple", "Approval tuple hash mismatch."),
    ("tuple-hash-not-a-string", "Approval tuple hash mismatch."),
])
def test_design_ledger_contract_failures_are_typed(tmp_path, design, case, message):
    ledger = design
    tuple_ = ledger["approvals"][0]
    bad = {
        "wrong-schema": lambda: restamp({**ledger, "schema": "org.etch.variant-approval-ledger"}),
        "schema-not-a-string": lambda: restamp({**ledger, "schema": 5}),
        "hash-mismatch": lambda: {**ledger, "content_hash": "sha256:" + "0" * 64},
        "hash-not-a-string": lambda: {**ledger, "content_hash": 7},
        "unbound": lambda: restamp({**ledger, "request_hash": "sha256:" + "1" * 64}),
        "request-hash-not-a-string": lambda: restamp({**ledger, "request_hash": 1}),
        "approvals-not-an-array": lambda: restamp({**ledger, "approvals": {"not": "an array"}}),
        "tampered-tuple": lambda: restamp({**ledger, "approvals": [{**tuple_, "risk": "low"}]}),
        "tuple-hash-not-a-string": lambda: restamp({**ledger, "approvals": [{**tuple_, "tuple_hash": 3}]}),
    }[case]()
    body = error(design_plan(tmp_path, write(tmp_path / "bad-ledger.json", bad)))
    assert body["code"] == CODE and body["status"] == 409 and message in body["message"] and "details" not in body


# plan.review / plan.approve / plan.reject -------------------------------------------------------

@pytest.fixture
def reviewed(tmp_path):
    plan = plan_document()
    plan_path = write(tmp_path / "plan.json", plan)
    review = stamp(tmp_path, {"schema": "org.etch.plan-review", "version": "1.0.0", "status": "reviewable",
                              "plan_path": str(plan_path), "plan_hash": plan["content_hash"]})
    return plan_path, review


@needs_cli
def test_plan_review_accepts_a_bound_review(tmp_path, reviewed):
    plan_path, review = reviewed
    result = run("verify-plan-review", "--plan", plan_path, "--review", write(tmp_path / "review.json", review))
    assert result.returncode == 0, result.stderr


@needs_cli
@pytest.mark.parametrize("target", ["plan", "review"])
@pytest.mark.parametrize("case", ["missing", "corrupt", "non-object"])
def test_plan_and_review_bad_files_are_typed_with_path(tmp_path, reviewed, target, case):
    plan_path, review = reviewed
    review_path = write(tmp_path / "review.json", review)
    bad = tmp_path / f"bad-{target}.json"
    if case != "missing":
        write(bad, {"corrupt": "{\"x\":", "non-object": "42"}[case])
    args = ["--plan", bad if target == "plan" else plan_path, "--review", bad if target == "review" else review_path]
    body = error(run("verify-plan-review", *args))
    assert body["code"] == CODE and body["status"] == 409 and body["details"] == {"path": str(bad)}


@needs_cli
@pytest.mark.parametrize("case,code", [
    ("wrong-schema", "DOCUMENT_SCHEMA_INVALID"),
    ("hash-not-a-string", "DOCUMENT_HASH_STALE"),
    ("unbound", "PLAN_REVIEW_STALE"),
    ("plan-hash-not-a-string", "PLAN_REVIEW_STALE"),
])
def test_review_existing_codes_are_kept_and_type_safe(tmp_path, reviewed, case, code):
    plan_path, review = reviewed
    bad = {
        "wrong-schema": lambda: stamp(tmp_path, {**review, "schema": "org.etch.plan-approval"}),
        "hash-not-a-string": lambda: {**review, "content_hash": 1},
        "unbound": lambda: stamp(tmp_path, {**review, "plan_hash": "sha256:" + "8" * 64}),
        "plan-hash-not-a-string": lambda: stamp(tmp_path, {**review, "plan_hash": 8}),
    }[case]()
    body = error(run("verify-plan-review", "--plan", plan_path, "--review", write(tmp_path / "review.json", bad)))
    assert body["code"] == code



def test_a_non_string_approval_path_is_approval_input_invalid_not_field_required():
    """SCRIPT4 live: approval_path = 5 refused FIELD_REQUIRED; the documented channel code is APPROVAL_INPUT_INVALID."""
    read = _method(ATTRIBUTION, "private static Inputs ReadInputs(")
    check = read.index('parameters.TryGetProperty("approval_path", out var supplied) && supplied.ValueKind != JsonValueKind.String')
    refusal = 'ApprovalInputGuard.Run(() => throw new ApprovalInputException(409, ApprovalInputs.Code, "approval_path must be a path string."));'
    assert check < read.index(refusal) < read.index('Required(parameters, "approval_path")')
    assert SHARED.count('public const string Code = "APPROVAL_INPUT_INVALID";') == 1
