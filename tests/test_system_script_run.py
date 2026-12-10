"""system.script.plan / system.script.apply (architecture invariant 10 as amended): host hash allowlist, sealed
approval, receipt shape, MCP search hiding and access-mode refusals."""
from __future__ import annotations

import json
from pathlib import Path

from etch_for_altium import etch_mcp_catalog as catalog
from etch_for_altium.etch_mcp_catalog import Allowed, Call, Refusal, authorize
from etch_for_altium.mcp_server import PROFILES


def test_script_actions_are_hidden_from_a_default_search_and_shown_with_include_hidden():
    value = catalog.search(PROFILES["all"], "script", limit=1000)
    assert not {row["name"] for row in value["results"]} & {"system.script", *catalog.SCRIPT_ACTIONS}
    assert value["hidden"]["script"] >= 1
    shown = catalog.search(PROFILES["all"], "script", limit=1000, include_hidden=True)["results"]
    assert "system.script" in {row["name"] for row in shown}


def test_script_apply_is_refused_in_read_only_and_a_user_step_in_restricted_mode():
    read_only = authorize(Call("action", "system.script.apply", {}), "read-only")
    assert isinstance(read_only, Refusal) and read_only.code == "READ_ONLY"
    restricted = authorize(Call("action", "system.script.apply", {}), "restricted")
    assert isinstance(restricted, Refusal) and restricted.code == "USER_STEP"
    assert restricted.command == "etch call system.script.apply"
    assert isinstance(authorize(Call("action", "system.script.plan", {}), "restricted"), Allowed)


ROOT = Path(__file__).resolve().parents[1]
SOURCE = (ROOT / "native/managed-plugin/src/Etch.Plugin/SystemScriptActions.cs").read_text(encoding="utf-8")
PLAN = SOURCE[SOURCE.index("internal static object Plan("):SOURCE.index("internal static object Apply(")]
APPLY = SOURCE[SOURCE.index("internal static object Apply("):SOURCE.index("internal static IReadOnlySet<string> LoadAllowlist()")]
ALLOWLIST = SOURCE[SOURCE.index("internal static IReadOnlySet<string> LoadAllowlist()"):SOURCE.index("private static string RequireEntry(")]


def test_allowlist_absent_or_invalid_refuses_and_only_listed_hashes_pass():
    absent = ALLOWLIST.index('"SCRIPT_ALLOWLIST_ABSENT"')
    assert ALLOWLIST.index("if (!File.Exists(path))") < absent < ALLOWLIST.index("File.ReadAllText(path)")
    assert ALLOWLIST.count('"SCRIPT_ALLOWLIST_INVALID"') >= 3          # not an object, no sha256 array, bad entry
    assert "catch (Exception e) when (e is JsonException or InvalidOperationException" in ALLOWLIST
    assert "h.Length != 64 || !h.All(Uri.IsHexDigit)" in ALLOWLIST
    assert 'if (!LoadAllowlist().Contains(hash))' in ALLOWLIST and '"SCRIPT_NOT_ALLOWLISTED"' in ALLOWLIST
    assert 'private const string AllowlistFile = "script-allowlist.json"' in SOURCE or '"script-allowlist.json"' in SOURCE
    # The plan refuses before it writes anything.
    assert PLAN.index("RequireAllowlisted(hash);") < PLAN.index("File.WriteAllText(planPath")


def test_apply_rechecks_hashes_and_allowlist_then_requires_the_sealed_approval_before_running():
    stale = APPLY.index('"SCRIPT_PLAN_STALE"')
    mismatch = APPLY.index('"SCRIPT_HASH_MISMATCH"')
    allow = APPLY.index("RequireAllowlisted(actual);")
    seal = APPLY.index("ApprovalAttributionActions.Require(parameters, plan);")
    run = APPLY.index('NativeProcessPolicy.Dispatch(client, "ScriptingSystem:RunScript"')
    assert stale < mismatch < allow < seal < APPLY.index("var (before, othersBefore) = Pull(client, config, plannedProject, target);") < run
    assert APPLY.index('"SCRIPT_PROJECT_HASH_MISMATCH"') < seal
    assert "Canary" not in APPLY and "canary" not in APPLY.replace("no canary shortcut", "")
    assert APPLY.index("ApprovalAttributionActions.Attach(receipt, attribution);") \
        < APPLY.index("File.WriteAllText(receiptPath") < APPLY.index("ApprovalAttributionActions.Commit(attribution")


def test_receipt_shape():
    receipt = APPLY[APPLY.index("var receipt = new JsonObject"):APPLY.index("ApprovalAttributionActions.Attach(")]
    for key in ("kind", "plan_hash", "script_path", "script_sha256", "entry", "language", "native_route",
                "process_error", "documents"):
        assert f'["{key}"]' in receipt, key
    assert '"etch.system.script.apply.receipt/v1"' in receipt and "Diff(before, after)" in receipt
    assert "ScriptReceiptCore.Diff(before, after)" in SOURCE and "ScriptReceiptCore.Row(" in PULL
    core = (ROOT / "native/managed-plugin/src/Etch.ProviderData/ScriptReceiptCore.cs").read_text(encoding="utf-8")
    diff = core[core.index("public static JsonObject Diff("):]
    for key in ("changed", "opened", "closed", "unchanged"):
        assert f'"{key}"' in diff, key


def test_catalogue_and_params_list_both_actions_with_the_sealed_codes():
    actions = json.loads((ROOT / "generated/actions.json").read_text(encoding="utf-8"))["actions"]
    rows = {row["action"]: row for row in actions} if isinstance(actions, list) else actions
    assert rows["system.script.apply"]["mutating"] is True and rows["system.script.plan"]["mutating"] is False
    hints = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))["actions"]
    errors = hints["system.script.apply"]["errors"]
    assert errors["APPROVAL_DECISION_UNSEALED"] == 403 and errors["APPROVAL_REPLAYED"] == 409
    assert {"approval_path", "attribution_ledger_path"} <= set(hints["system.script.apply"]["params"])


PULL = SOURCE[SOURCE.index("private static (JsonArray Rows, int OtherOpenProjects) Pull("):SOURCE.index("internal static JsonObject Diff(")]


def test_pull_covers_only_targeted_projects_and_never_records_another_open_project():
    """SCRIPT4 defect: Pull hashed every document of EVERY open workspace project into the plan and receipt, so a
    second (non-etch) project open on a shared instance was named and hashed. Now a non-targeted project is only
    counted: its documents are never enumerated, hashed or named, and a covered document outside every allowed
    root refuses before any native step."""
    loop = PULL[PULL.index("for (var i = 0;"):]
    skip = loop.index("if (target is null) { others++; continue; }")
    assert loop.index("SamePath(project.DM_ProjectFullPath(), c)") < skip < loop.index("DM_LogicalDocumentCount()")
    assert skip < loop.index("Sha256(path)") and skip < loop.index("rows.Add(")
    guard = loop.index("config.RequireAllowedPath(path)")
    assert guard < loop.index('"SCRIPT_SCOPE_OUTSIDE_ALLOWED_ROOTS"') < loop.index("rows.Add(")
    refusal = loop[loop.index('"SCRIPT_SCOPE_OUTSIDE_ALLOWED_ROOTS"'):loop.index("rows.Add(")]
    assert "new { project = target, document_index = j }" in refusal and "path" not in refusal.split("new {")[1]
    # Plan and apply pass only the plan's own targets; the plan pull happens after the allowlist check.
    assert PLAN.index("RequireAllowlisted(hash);") < PLAN.index("Pull(client, config, project, target)")
    assert '["documents_before"] = before, ["other_open_projects"] = others' in PLAN
    # apply pulls the PLANNED project (never the run wrapper; P13-SCRIPT-ERR3 named it plannedProject)
    assert APPLY.count("Pull(client, config, plannedProject, target)") == 2
    assert "Pull(client)" not in SOURCE and "DM_ProjectFullPath()" not in SOURCE.replace(PULL, "")
    receipt = APPLY[APPLY.index("var receipt = new JsonObject"):APPLY.index("ApprovalAttributionActions.Attach(")]
    assert '["other_open_projects"] = new JsonObject { ["before"] = othersBefore, ["after"] = othersAfter }' in receipt
    # The optional target project is an allowed path in both steps.
    assert 'config.RequireAllowedPath(t.GetString()!)' in PLAN and "config.RequireAllowedPath(plannedTarget)" in APPLY
    assert '"target_project_path"' in PLAN.split("JsonFields.Only(")[1].split(");")[0]
    assert "private static bool SamePath(" in SOURCE and "Path.IsPathFullyQualified(candidate)" in SOURCE


def test_script_plan_is_a_reviewable_approvable_plan():
    """SCRIPT5 live: plan.review refused the script plan with PLAN_SHAPE_INVALID (no operations/blockers arrays) and
    plan.approve could not mint (no policy_hash/provider_fingerprint). The plan now carries the shared plan shape:
    one script.run operation at tier top, an empty blockers array, and the policy and provider hashes the sealed
    decision binds; apply refuses a plan written under another policy or provider."""
    plan = PLAN[PLAN.index("var plan = new JsonObject"):PLAN.index('plan["content_hash"] =')]
    for field in ('["operations"] = new JsonArray(', '["blockers"] = new JsonArray()', '["required_tier"] = "top"',
                  '["policy_hash"] = PolicyHash', '["provider_fingerprint"] = ProviderFingerprint', '["summary"] ='):
        assert field in plan, field
    operation = plan[plan.index('["operations"]'):plan.index('["blockers"]')]
    assert '["op"] = "script.run"' in operation and '["required_tier"] = "top"' in operation
    assert '["script_sha256"] = hash' in operation and '["entry"] = entry' in operation
    for name in ("PolicyHash", "ProviderFingerprint"):
        decl = SOURCE[SOURCE.index(f"internal static readonly string {name} ="):]
        assert decl.index("ProviderDocuments.QualifiedHash(") < decl.index(";")
    # Saved and recomputed plan hashes go through the one case-insensitive normalization (FileSha256.Matches).
    stale = APPLY[APPLY.index("if (!FileSha256.Matches(expected, saved)"):APPLY.index('"SCRIPT_PLAN_STALE"')]
    assert "!FileSha256.Matches(expected, ProviderDocuments.QualifiedHash(plan))" in stale
    assert '!= PolicyHash' in stale and '!= ProviderFingerprint' in stale
    # The shared review/approve contract (Python mirror of ApprovalDecisionCore) accepts that shape at tier top.
    from etch_for_altium.approval_contract import _require_plan, _required_tier
    from etch_for_altium.library_state import content_hash
    shaped = {"kind": "etch.system.script.plan/v1", "operations": [{"op": "script.run", "required_tier": "top"}],
              "blockers": [], "required_tier": "top", "policy_hash": "sha256:" + "1" * 64,
              "provider_fingerprint": "sha256:" + "2" * 64}
    shaped["content_hash"] = content_hash(shaped)
    _require_plan(shaped)
    assert _required_tier(shaped) == "top"


def test_apply_leases_the_script_project_and_its_members_before_runscript_opens_them():
    # Live on par8 (SCRIPT7, jobs a2f3f009 / bd20369b): RunScript opened the PrjScr and its .pas members; not leased,
    # the lifecycle closed them as unexpected and failed the job (UNEXPECTED_DOCUMENT_OPENED) after the script had run.
    # project = the planned script project, else the temporary wrapper (P13-SCRIPT-ERR1/ERR2/ERR3)
    lease = APPLY.index("AutomationModule.LeaseDocumentPaths(ScriptDocuments(script, project));")
    assert APPLY.index("ApprovalAttributionActions.Require(parameters, plan);") < lease \
        < APPLY.index('NativeProcessPolicy.Dispatch(client, "ScriptingSystem:RunScript"')
    helper = SOURCE[SOURCE.index("internal static string[] ScriptDocuments("):]
    helper = helper[:helper.index(";") + 1]
    assert "project is null ? [script]" in helper
    assert "ValidationFindingsCore.ProjectDocuments(File.ReadAllText(project), project)" in helper
