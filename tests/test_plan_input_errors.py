"""Bad saved plans refuse as one typed code on every apply action, before any native step.

Every apply action reads its caller-supplied ``plan_path`` through ProviderData ``SavedPlanInputs``.
That reader uses the shared ``ApprovalInputs`` read/check layer with ``PLAN_INPUT_INVALID``, and the
Poc maps it once in ``ApprovalInputGuard``. A missing, unreadable, corrupt or non-object plan gives 409
``PLAN_INPUT_INVALID`` with details ``{path}``. A plan-core contract failure, or a wrong-typed field
that used to throw untyped, gives the same code with the core's message. Codes that were already
typed (schema, hash, shape, staleness) are unchanged. The read happens before any provider lock,
project open, native comparison, backup, write or UI."""
from __future__ import annotations

import json
import re
import subprocess
from copy import deepcopy
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import build_bundle, qualified_hash
from etch_for_altium.pcb_mirror import project
from monorepo_files import require  # noqa: E402

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
SRC = ROOT / "native/managed-plugin/src"
POC = SRC / "Etch.Plugin"
DATA = SRC / "Etch.ProviderData"
SHARED = (DATA / "ApprovalInputs.cs").read_text()
SAVED = (DATA / "SavedPlanInputs.cs").read_text()
ATTRIBUTION = (POC / "ApprovalAttributionActions.cs").read_text()
MANAGED_API = (ROOT / "docs/MANAGED-API.md").read_text()
SNAPSHOT = ROOT / "tests/fixtures/receipts/etch-d3-m4-pcb-native-snapshot.json"
CODE = "PLAN_INPUT_INVALID"
DESIGN_VERSION = "2.0.0"
HASH = "sha256:" + "0" * 64


def _body(source: str, signature: str) -> str:
    start = source.index(signature)
    ends = [i for i in (source.find("\n    " + kind + " static ", start + 1) for kind in ("public", "internal", "private")) if i > 0]
    ends.append(source.find("\n}", start))
    return source[start:min(ends)]


# --- source contracts --------------------------------------------------------------------------

def test_shared_layer_owns_the_code_and_the_read_logic():
    assert f'public const string PlanCode = "{CODE}";' in SHARED
    assert "public static JsonObject Plan(string path) => ApprovalInputs.Read(path, ApprovalInputs.PlanCode);" in SAVED
    assert "ApprovalInputs.Core(() => { check(); return true; }, ApprovalInputs.PlanCode)" in SAVED
    # No second copy of the file read, and every caller-supplied field is read type-safely.
    for forbidden in ("File.", "JsonNode.Parse(", "GetValue<string>()", "GetValue<int>()", ".AsArray()", f'"{CODE}"'):
        assert forbidden not in SAVED, forbidden
    for path in POC.glob("*.cs"):
        assert f'"{CODE}"' not in path.read_text(), path.name


def test_poc_maps_plan_refusals_through_the_one_guard():
    guard = ATTRIBUTION[ATTRIBUTION.index("internal static class ApprovalInputGuard"):]
    assert "internal static JsonObject Plan(Func<JsonObject> read) => Run(read);" in guard
    assert "(object?)error.Details ?? (error.Path is null ? null : new { path = error.Path })" in guard


def test_plan_cores_read_their_contract_fields_type_safely():
    for name in ("DesignPlanCore.cs", "OutJobPlanCore.cs", "DraftsmanPlanCore.cs", "WorkspacePlanCore.cs"):
        require = _body((DATA / name).read_text(), "public static void RequirePlan(")
        assert "GetValue<" not in require and "ApprovalInputs.Text(plan[\"schema\"])" in require, name
    convergence = (DATA / "ProjectConvergenceCore.cs").read_text()
    untyped = re.compile(r"(?<!Try)GetValue<")
    assert not untyped.search(_body(convergence, "public static JsonObject Verify("))
    for helper in ("private static int Int(", "private static string Required(", "private static IEnumerable<string> Strings("):
        line = convergence[convergence.index(helper):].split("\n", 1)[0]
        assert not untyped.search(line), helper


def test_plan_schema_constants_have_one_source():
    for name, constants in (("AnnotationSwapActions.cs", ("AnnotationSwapSchema", "AnnotationSwapVersion")),
                            ("PcbEcoStateActions.cs", ("PcbEcoSchema", "PcbEcoVersion")),
                            ("ProjectOptionsActions.cs", ("ProjectOptionsSchema", "ProjectOptionsVersion")),
                            ("LibraryStateActions.cs", ("LibrarySchema",))):
        source = (POC / name).read_text()
        for constant in constants:
            assert f"= SavedPlanInputs.{constant};" in source, (name, constant)
    library = (POC / "LibraryStateActions.cs").read_text()
    assert 'private const string Version = "1.0.0";' in library
    assert 'public const string LibraryVersion = "1.0.0";' in SAVED


# (action, file, method signature, reader call, markers that must come later, kept stale code, anchor)
# The anchor starts the "before the read" window; pcb.eco's plan_now branch plans fresh and reads no plan.
PLAN_READS = [
    ("design.pcb.apply", "DesignPcbStateActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     "SavedPlanInputs.DesignPcb(input.PlanPath)", ["ProviderStateLock.Acquire(", "Build(input, candidateTarget:", "IClientHelper."], "DESIGN_PLAN_STALE", None),
    ("design.outjob.apply", "OutJobStateActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     "SavedPlanInputs.OutJob(input.PlanPath)", ["WorkspaceActions.ResolveProject(", "ProviderStateLock.Acquire(", "Build(input)"], "OUTJOB_PLAN_STALE", None),
    ("design.draftsman.apply", "DraftsmanStateActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     "SavedPlanInputs.Draftsman(input.PlanPath)", ["ProviderStateLock.Acquire(", "Build(input)"], "DRAFTSMAN_PLAN_STALE", None),
    ("design.workspace.apply", "WorkspaceStateActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     "SavedPlanInputs.Workspace(input.PlanPath)", ["ProviderStateLock.Acquire(", "Build(input)"], "WORKSPACE_PLAN_STALE", None),
    ("project.options.apply", "ProjectOptionsActions.cs", "internal static object Apply(JsonElement parameters)",
     "SavedPlanInputs.ProjectOptions(planPath)", ["ProviderStateLock.Acquire(", "Observe(projectPath)"], "PROJECT_OPTIONS_PLAN_STALE", None),
    ("design.annotation_swap.apply", "AnnotationSwapActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     "SavedPlanInputs.AnnotationSwap(planPath, expected)", ["Context(client,", "BuildPlan(client,", "SyncCheckCompiled("], "ANNOTATION_SWAP_PLAN_STALE", None),
    ("design.annotation_swap.trial", "AnnotationSwapActions.cs", "internal static object Trial(IClient client, JsonElement parameters)",
     "SavedPlanInputs.AnnotationSwap(planPath, expected)", ["DM_OpenProject(", "Context(client,", "BuildPlan(client,"], "ANNOTATION_SWAP_PLAN_STALE", None),
    ("pcb.eco_from_schematic", "PcbEcoStateActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     "SavedPlanInputs.PcbEco(planPath, expected)", ["Selection.FromPlan(saved)", "freshComparison = Compare(client,", "PrepareBackups("], "ECO_PLAN_STALE",
     'expected = Required(parameters, "expected_plan_hash");'),
    ("project.convergence.apply", "ProjectConvergenceActions.cs", "internal static object Apply(IClient client, JsonElement parameters)",
     "SavedPlanInputs.ProjectConvergence(planPath)", ["BuildFresh(client,", "BackupResources("], "PROJECT_CONVERGENCE_PLAN_STALE", None),
    ("library.state.apply", "LibraryStateActions.cs", "private static object ConvergeCoreFrozen(",
     'SavedPlanInputs.Library(RequiredPath(parameters, "plan_path"))', ["ProviderStateLock.Acquire(", "ReadCanonical(desiredPath"], "LIBRARY_PLAN_STALE", None),
    ("library.state.review", "LibraryStateActions.cs", "internal static object Review(IClient client, JsonElement parameters)",
     'SavedPlanInputs.Library(RequiredPath(parameters, "plan_path"))', ["ProviderStateLock.Acquire(", "ReadCanonical(desiredPath"], "LIBRARY_PLAN_STALE", None),
]
NATIVE_STEPS = ("ProviderStateLock.Acquire(", "IClientHelper.", "File.Copy(", "DM_OpenProject(", "ResolveProject(", "Context(client",
                "Compare(client", "BuildFresh(client", "BackupResources(", "PrepareBackups(", "WriteBomFree(", "Write(", "Observe(",
                "SendMessage", "DialogPolicy")


@pytest.mark.parametrize("action,name,signature,reader,later,stale,anchor", PLAN_READS, ids=[row[0] for row in PLAN_READS])
def test_saved_plan_is_read_before_any_native_step(action, name, signature, reader, later, stale, anchor):
    body = _body((POC / name).read_text(), signature)
    call = f"ApprovalInputGuard.Plan(() => {reader})"
    assert body.count(call) == 1, action
    read = body.index(call)
    window = body[body.index(anchor) if anchor else 0:read]
    for step in NATIVE_STEPS:
        assert step not in window, (action, step)
    for marker in later:
        assert marker in body[read:] and marker not in window, (action, marker)
    # The approval preflight (where present) still runs first; the staleness code is kept after the read.
    if "ApprovalAttributionActions.Preflight(parameters);" in body:
        assert body.index("ApprovalAttributionActions.Preflight(parameters);") < read, action
    assert read < body.index(f'"{stale}"'), (action, stale)
    # No raw plan read is left.
    for raw in ("ProviderDocuments.Read(planPath)", "Read(input.PlanPath)", "ReadJson(input.PlanPath)", "ReadCanonical(RequiredPath(parameters, \"plan_path\")"):
        assert raw not in body.replace(call, ""), (action, raw)


def test_every_plan_path_apply_is_covered():
    """Every action that reads a saved plan_path goes through the saved-plan reader. Exceptions: the
    plan.* lifecycle (APPROVAL_INPUT_INVALID through ApprovalInputs.ReadPlan, including plan.approve's
    TEST-ONLY host branch) and schematic.sheet_book,
    whose plan_path is a caller-authored desired drawing with its own PLAN_NOT_FOUND."""
    raw = re.compile(r"(ProviderDocuments\.Read|ReadJson|ReadCanonical|ReadPlan)\((input\.)?[Pp]lanPath|\(RequiredPath\(parameters, \"plan_path\"\), PlanSchema\)")
    offenders = {path.name for path in POC.glob("*.cs") if raw.search(path.read_text())}
    assert offenders == {"PlanLifecycleActions.cs", "SheetDrawingBookActions.cs"}
    assert "ApprovalInputGuard.Run(() => ApprovalInputs.ReadPlan(path))" in (POC / "PlanLifecycleActions.cs").read_text()
    # plan.approve's TEST-ONLY branch (private overlay, monorepo builds only): same lifecycle reader and code.
    channel = ROOT.parent / "etch-re-overlay/plugin/TestHostApproval.cs"
    assert not channel.is_file() or "ApprovalInputGuard.Run(() => ApprovalInputs.ReadPlan(planPath))" in channel.read_text()
    users = {path.name for path in POC.glob("*.cs") if "SavedPlanInputs." in path.read_text()}
    assert {row[1] for row in PLAN_READS} <= users
    assert {"SchemaMigrationActions.cs", "DeclaredMoveActions.cs"} <= users


def test_file_level_plan_reads_keep_their_missing_file_code():
    migration = (POC / "SchemaMigrationActions.cs").read_text()
    assert migration.count("ApprovalInputGuard.Plan(() => SavedPlanInputs.Plan(planPath))") == 2
    moves = (POC / "DeclaredMoveActions.cs").read_text()
    assert 'Read(parameters, "plan_path", plan: true)' in moves and '"FILE_NOT_FOUND"' in moves


def test_managed_api_documents_every_plan_input_action():
    section = MANAGED_API[MANAGED_API.index(f"### Plan-input refusals (`{CODE}`)"):]
    section = section[:section.index("\n### ", 4)]
    for action in [row[0] for row in PLAN_READS] + ["schema.migration.apply", "state.moves.commit"]:
        assert f"`{action}`" in section, action
    for stale in {row[5] for row in PLAN_READS}:
        assert f"`{stale}`" in section, stale
    assert "verify-plan-input" in section


# --- behaviour through the Altium-free CLI (the same ProviderData readers the plugin runs) -----

needs_cli = pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
KINDS = ["design.pcb", "design.outjob", "design.draftsman", "design.workspace", "project.options",
         "design.annotation_swap", "pcb.eco", "project.convergence", "library.state", "generic"]


def run(*args):
    return subprocess.run(["dotnet", str(CLI), *map(str, args)], capture_output=True, text=True)


def verify(kind: str, plan: Path, expected: str | None = None):
    args = ["verify-plan-input", "--kind", kind, "--plan", plan]
    if expected is not None:
        args += ["--expected-hash", expected]
    return run(*args)


def error(result) -> dict:
    assert result.returncode == 3, result.stderr + result.stdout
    assert "InvalidOperationException" not in result.stderr and "NullReference" not in result.stderr
    return json.loads(result.stderr.strip().splitlines()[-1])["error"]


def write(path: Path, value) -> Path:
    path.write_text(value if isinstance(value, str) else json.dumps(value), encoding="utf-8")
    return path


def provider_stamp(tmp_path: Path, value: dict) -> dict:
    """content_hash exactly as ProviderDocuments.QualifiedHash computes it."""
    value = {key: item for key, item in value.items() if key != "content_hash"}
    probe = write(tmp_path / "hash-probe.json", value)
    value["content_hash"] = json.loads(run("hash-document", "--input", probe).stdout)["content_hash"]
    return value


def merkle_stamp(value: dict) -> dict:
    value = {key: item for key, item in value.items() if key != "content_hash"}
    value["content_hash"] = qualified_hash(value)
    return value


@needs_cli
@pytest.mark.parametrize("kind", KINDS)
@pytest.mark.parametrize("case", ["missing", "corrupt", "non-object"])
def test_bad_plan_file_is_typed_with_path(tmp_path, kind, case):
    plan = tmp_path / "plan.json"
    if case == "corrupt":
        write(plan, "{not json")
    elif case == "non-object":
        write(plan, "[1, 2]")
    body = error(verify(kind, plan, HASH))
    assert (body["status"], body["code"], body["details"]) == (409, CODE, {"path": str(plan)})


def _eco(tmp_path: Path, **override) -> dict:
    selection = {"default_action": "update-target", "selected_difference_ids": [], "allow_kinds": [], "deny_kinds": [],
                 "max_actions": 10, "require_all_actionable": False}
    selection.update(override.pop("selection", {}))
    value = {"schema": "org.etch.pcb-eco-plan", "version": "2.0.0", "operations": [{"decision": "update-target"}], "blockers": [],
             "project_resource": {"sha256": HASH}, "pcb_resource": {"sha256": HASH}, "selection": selection}
    value.update(override)
    return provider_stamp(tmp_path, value)


def _swap(tmp_path: Path, **override) -> dict:
    value = {"schema": "org.etch.annotation-swap-plan", "version": "1.6.0", "operations": [], "expected_netlist_delta": [],
             "blockers": [], "schematic_update_method": "net-label", "pcb_swap_metadata_changes": []}
    value.update(override)
    return provider_stamp(tmp_path, value)


def _convergence(**override) -> dict:
    value = {"schema": "org.etch.project-convergence-plan", "version": "0.1.0-experimental", "request_hash": HASH,
             "policy_hash": HASH, "provider_fingerprint": HASH, "dependency_graph": [{"id": "a", "sequence": 0, "depends_on": []}]}
    value.update(override)
    return merkle_stamp(value)


# kind -> (wrong-typed plan builder, expected (status, code))
def wrong_typed_cases(tmp_path: Path):
    design = lambda schema: merkle_stamp({"schema": schema, "version": DESIGN_VERSION, "operations": "x"})  # noqa: E731
    return {
        "design.pcb/schema": (design(42), None, (409, CODE)),
        "design.pcb/content_hash": ({"schema": "org.etch.design-plan", "version": DESIGN_VERSION, "content_hash": 42}, None, (409, CODE)),
        "design.outjob/schema": (design(42), None, (409, CODE)),
        "design.draftsman/version": ({**merkle_stamp({"schema": "org.etch.draftsman-plan", "version": 2})}, None, (409, CODE)),
        "design.workspace/schema": (design(["org.etch.workspace-plan"]), None, (409, CODE)),
        "project.convergence/sequence": (_convergence(dependency_graph=[{"id": "a", "sequence": "0", "depends_on": []}]), None, (409, CODE)),
        "project.convergence/depends_on": (_convergence(dependency_graph=[{"id": "a", "sequence": 0, "depends_on": [7]}]), None, (409, CODE)),
        "project.options/schema": (provider_stamp(tmp_path, {"schema": 42, "version": "1.0.0"}), None, (422, "PROJECT_OPTIONS_PLAN_SCHEMA_INVALID")),
        "project.options/content_hash": ({"schema": "org.etch.project-options-plan", "version": "1.0.0", "content_hash": 42}, None,
                                         (409, "PROJECT_OPTIONS_PLAN_HASH_STALE")),
        "design.annotation_swap/operations": (swap := _swap(tmp_path, operations="x"), swap["content_hash"], (409, CODE)),
        "design.annotation_swap/delta": (swap2 := _swap(tmp_path, expected_netlist_delta=[1]), swap2["content_hash"], (409, CODE)),
        "design.annotation_swap/method": (swap3 := _swap(tmp_path, schematic_update_method=5), swap3["content_hash"], (409, CODE)),
        "design.annotation_swap/schema": (_swap(tmp_path, schema=42), HASH, (422, "ANNOTATION_SWAP_PLAN_SCHEMA_INVALID")),
        "pcb.eco/max_actions": (eco := _eco(tmp_path, selection={"max_actions": "10"}), eco["content_hash"], (409, CODE)),
        "pcb.eco/decision": (eco2 := _eco(tmp_path, operations=[{"decision": 1}]), eco2["content_hash"], (409, CODE)),
        "pcb.eco/resource": (eco3 := _eco(tmp_path, pcb_resource=[HASH]), eco3["content_hash"], (409, CODE)),
        "pcb.eco/operations": (eco4 := _eco(tmp_path, operations={"a": 1}), eco4["content_hash"], (422, "ECO_PLAN_SHAPE_INVALID")),
        "library.state/schema": (provider_stamp(tmp_path, {"schema": 42, "version": "1.0.0"}), None, (400, "LIBRARY_BUNDLE_SCHEMA_UNSUPPORTED")),
    }


WRONG_TYPED = ["design.pcb/schema", "design.pcb/content_hash", "design.outjob/schema", "design.draftsman/version", "design.workspace/schema",
               "project.convergence/sequence", "project.convergence/depends_on", "project.options/schema", "project.options/content_hash",
               "design.annotation_swap/operations", "design.annotation_swap/delta", "design.annotation_swap/method",
               "design.annotation_swap/schema", "pcb.eco/max_actions", "pcb.eco/decision", "pcb.eco/resource", "pcb.eco/operations",
               "library.state/schema"]


@needs_cli
@pytest.mark.parametrize("case", WRONG_TYPED)
def test_wrong_typed_plan_field_is_typed(tmp_path, case):
    value, expected, (status, code) = wrong_typed_cases(tmp_path)[case]
    plan = write(tmp_path / "plan.json", value)
    body = error(verify(case.split("/")[0], plan, expected))
    assert (body["status"], body["code"]) == (status, code), body
    if code == CODE:
        assert "details" not in body and body["message"]


@needs_cli
@pytest.mark.parametrize("kind,schema", [("design.outjob", "org.etch.outjob-plan"), ("design.draftsman", "org.etch.draftsman-plan"),
                                         ("design.workspace", "org.etch.workspace-plan")])
def test_stamped_plan_is_accepted(tmp_path, kind, schema):
    value = merkle_stamp({"schema": schema, "version": DESIGN_VERSION, "operations": [], "blockers": []})
    result = verify(kind, write(tmp_path / "plan.json", value))
    assert result.returncode == 0, result.stderr
    assert json.loads(result.stdout)["plan_hash"] == value["content_hash"]


@needs_cli
def test_design_pcb_plan_from_the_planner_is_accepted_and_tamper_is_typed(tmp_path):
    snapshot = json.loads(require(SNAPSHOT).read_text())
    snapshot["routes"] = []
    source = project(snapshot)["bundle_input"]
    build_bundle(source, tmp_path / "observed")
    desired = deepcopy(source)
    desired["collections"]["layer-stacks"][0]["spec"]["layers"][0]["copper_thickness_nm"] += 2_540
    build_bundle(desired, tmp_path / "desired")
    plan = tmp_path / "plan.json"
    result = run("plan-design-pcb", "--desired-manifest", tmp_path / "desired/manifest.json", "--desired-objects", tmp_path / "desired",
                 "--observed-manifest", tmp_path / "observed/manifest.json", "--observed-objects", tmp_path / "observed",
                 "--migration-fingerprint", qualified_hash({"registry": "m7-crosscheck"}), "--output", plan)
    assert result.returncode == 0, result.stderr
    assert verify("design.pcb", plan).returncode == 0
    value = json.loads(plan.read_text())
    value["summary"] = {"tampered": True}
    body = error(verify("design.pcb", write(plan, value)))
    assert (body["code"], body["message"]) == (CODE, "Design plan content_hash mismatch.")


@needs_cli
def test_valid_saved_plans_pass_and_existing_stale_codes_are_kept(tmp_path):
    eco = _eco(tmp_path)
    plan = write(tmp_path / "eco.json", eco)
    assert verify("pcb.eco", plan, eco["content_hash"]).returncode == 0
    body = error(verify("pcb.eco", plan, HASH))
    assert (body["status"], body["code"]) == (409, "ECO_PLAN_HASH_STALE")

    swap = _swap(tmp_path)
    plan = write(tmp_path / "swap.json", swap)
    assert verify("design.annotation_swap", plan, swap["content_hash"]).returncode == 0
    body = error(verify("design.annotation_swap", plan, HASH))
    assert (body["status"], body["code"], body["details"]) == (409, "ANNOTATION_SWAP_PLAN_HASH_STALE", {"expected": HASH, "actual": swap["content_hash"]})

    options = provider_stamp(tmp_path, {"schema": "org.etch.project-options-plan", "version": "1.0.0", "operations": []})
    plan = write(tmp_path / "options.json", options)
    assert verify("project.options", plan).returncode == 0
    body = error(verify("project.options", write(plan, {**options, "operations": [1]})))
    assert (body["status"], body["code"], body["message"]) == (409, "PROJECT_OPTIONS_PLAN_HASH_STALE", str(plan))

    library = provider_stamp(tmp_path, {"schema": "org.etch.library-plan", "version": "1.0.0", "operations": []})
    plan = write(tmp_path / "library.json", library)
    assert verify("library.state", plan).returncode == 0
    body = error(verify("library.state", write(plan, {**library, "operations": [1]})))
    assert (body["status"], body["code"]) == (409, "LIBRARY_BUNDLE_HASH_STALE")
    assert body["details"]["supplied"] == library["content_hash"]

    body = error(verify("design.outjob", write(tmp_path / "outjob.json", merkle_stamp({"schema": "org.etch.outjob-plan", "version": "1.0.0"}))))
    assert (body["code"], body["message"]) == (CODE, "Unsupported OutJob plan.")
