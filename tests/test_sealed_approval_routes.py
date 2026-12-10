"""design.variant.apply/delete and schematic.sheet_plan.apply no longer accept an
unsealed approval. The variant ledger only reproduces the approved plan and an echoed plan hash is no approval; each
route needs a plugin-minted, sealed, single-use approval of the exact plan. The CLI runs the ProviderData code the
plugin runs (approval-mint = plan.approve, verify-approval-authority = the attributed-apply checks)."""
from __future__ import annotations

import json
from pathlib import Path


from test_approval_authority import Host, error, needs_cli, run, stamp, write
from test_variant_delete_approval import approve, observation, plan as variant_delete_plan

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
ATTRIBUTION = (POC / "ApprovalAttributionActions.cs").read_text(encoding="utf-8")
STATE = (POC / "VariantStateActions.cs").read_text(encoding="utf-8")
DELETE = (POC / "VariantDeleteActions.cs").read_text(encoding="utf-8")
SHEET = (POC / "SheetDrawingPlanActions.cs").read_text(encoding="utf-8")
AUTHORITY = (ROOT / "native/managed-plugin/src/Etch.ProviderData/ApprovalAuthority.cs").read_text(encoding="utf-8")


def _section(text: str, start: str, end: str) -> str:
    return text[text.index(start):text.index(end, text.index(start))]


APPLY = _section(STATE, "internal static object Apply(", "private static ")
DELETE_BODY = _section(DELETE, "internal static object Delete(", "/// <summary>\n    /// <c>design.variant.delete_plan</c>")
SHEET_APPLY = _section(SHEET, "internal static object Apply(", "private static ")


def _subject(tmp_path: Path, plan: Path, name: str = "subject") -> Path:
    """The document etch approve seals for a variant plan (design.variant.plan writes the same with approval_subject_path)."""
    output = tmp_path / f"{name}.json"
    result = run("variant-approval-subject", "--plan", plan, "--output", output)
    assert result.returncode == 0, result.stderr
    return output


def _review(host: Host, plan: Path) -> None:
    value = json.loads(plan.read_text())
    write(plan.with_name(plan.stem + "-review.json"),
          stamp(host.tmp, {"schema": "org.etch.plan-review", "version": "1.0.0", "plan_hash": value["content_hash"]}))


@needs_cli
def test_variant_plan_takes_a_sealed_approval_that_works_once(tmp_path):
    """The exact approved variant plan is approvable by plan.approve; the sealed approval binds it and is single use."""
    host = Host(tmp_path)
    _, _, request = variant_delete_plan(tmp_path, observation(), "unapproved")
    ledger = approve(tmp_path, request)
    _, approved, _ = variant_delete_plan(tmp_path, observation(), "approved", ledger)
    assert approved["blockers"] == []
    plan = _subject(tmp_path, tmp_path / "approved.plan.json")
    subject = json.loads(plan.read_text())
    assert subject["variant_plan_hash"] == approved["content_hash"] and subject["schema"] == "org.etch.variant-approval-subject"
    _review(host, plan)
    approval = host.mint(plan, tier="top")
    assert approval["plan_hash"] == subject["content_hash"] and approval["decision_mac"].startswith("hmac-sha256:")
    first = host.apply(approval, plan, ledger="attribution-a.json", consume=True)
    assert first.returncode == 0, first.stderr
    assert error(host.apply(approval, plan, ledger="attribution-b.json"))["code"] == "APPROVAL_REPLAYED"
    # The subject binds the exact plan: another approved plan (other target state) yields another subject.
    _, _, request_b = variant_delete_plan(tmp_path, observation(native_sha256="sha256:" + "7" * 64), "other-unapproved")
    _, other, _ = variant_delete_plan(tmp_path, observation(native_sha256="sha256:" + "7" * 64), "other", approve(tmp_path, request_b, "ledger-b"))
    other_subject = json.loads(_subject(tmp_path, tmp_path / "other.plan.json", "other-subject").read_text())
    assert other_subject["content_hash"] != subject["content_hash"]
    assert error(host.apply(approval, tmp_path / "other-subject.json", ledger="attribution-c.json"))["code"] in {"APPROVAL_SIDECAR_BINDING_STALE", "APPROVAL_BINDING_STALE", "PLAN_HASH_STALE"}


@needs_cli
def test_forged_variant_ledger_is_no_approval(tmp_path):
    """N3 attack: an agent-written ledger (any approved_by, correct hashes) is refused as an approval."""
    host = Host(tmp_path)
    _, _, request = variant_delete_plan(tmp_path, observation(), "unapproved")
    ledger = approve(tmp_path, request, name="forged-ledger")
    _, _, _ = variant_delete_plan(tmp_path, observation(), "approved", ledger)
    plan = _subject(tmp_path, tmp_path / "approved.plan.json")
    forged = json.loads(ledger.read_text())
    result = host.apply(forged, plan)
    assert result.returncode == 3, result.stdout
    # A forged envelope in the generic shape without the plugin's seal refuses as unsealed.
    _review(host, plan)
    sealed = host.mint(plan, tier="top")
    unsealed = {key: value for key, value in sealed.items() if key not in ("decision_mac", "principal_assertion", "content_hash")}
    assert error(host.apply(stamp(tmp_path, unsealed), plan))["code"] == "APPROVAL_DECISION_UNSEALED"


@needs_cli
def test_sheet_native_plan_takes_a_sealed_approval_and_an_echoed_hash_is_refused(tmp_path):
    host = Host(tmp_path)
    native = {
        "schema": "org.etch.sheet-drawing-native-plan", "version": "1.0.0", "target_path": "C:/Etch/production/Main.SchDoc",
        "operations": [{"address": "sch/wire/1", "action": "create", "kind": "wire"}], "blockers": [],
        "summary": {"change_count": 1, "empty": False}, "candidate_auto_apply": False,
        "production_requires_operator_approval": True,
        "policy_hash": "sha256:" + "4" * 64, "provider_fingerprint": "sha256:" + "5" * 64,
    }
    plan = write(tmp_path / "sheet.json", stamp(tmp_path, native))
    _review(host, plan)
    approval = host.mint(plan, tier="low")
    first = host.apply(approval, plan, consume=True)
    assert first.returncode == 0, first.stderr
    assert error(host.apply(approval, plan, ledger="other.json"))["code"] == "APPROVAL_REPLAYED"
    echoed = {"operator_approval": json.loads(plan.read_text())["content_hash"]}
    assert host.apply(echoed, plan).returncode == 3


def test_sealed_route_refuses_the_old_inputs_with_re_approve():
    route = _section(ATTRIBUTION, "internal static Attribution RequireSealedRoute(", "private static Inputs ReadInputs(")
    assert 'parameters.TryGetProperty("approval_path", out _)' in route
    assert "throw new ApiException(403, ApprovalAuthority.UnsealedCode, ApprovalAuthority.LegacyRouteMessage(route, legacyInput))" in route
    assert route.index("throw new ApiException(403") < route.index("return Require(parameters, plan);")
    assert "Re-approve with this version" in AUTHORITY and "approval_path and attribution_ledger_path" in AUTHORITY


def test_variant_apply_checks_the_seal_before_any_folder_lock_or_document_and_commits_once():
    assert "var subject = VariantApprovalInputs.Core(() => VariantPlanCore.ApprovalSubject(saved));" in APPLY
    seal = APPLY.index('ApprovalAttributionActions.RequireSealedRoute(parameters, subject, "design.variant.apply", "approval_ledger_path")')
    assert seal < APPLY.index("OutputFolders.Prepare(") < APPLY.index("ProviderStateLock.Acquire(")
    assert seal < APPLY.index("WorkspaceActions.ResolveProject(") < APPLY.index("File.Copy(input.ProjectPath, backup, true)")
    assert '"approval_path", "attribution_ledger_path"' in APPLY
    stamp_at = APPLY.index("Stamp(receiptPath, receipt);")
    assert APPLY.index("ApprovalAttributionActions.Attach(receipt, attribution);") < stamp_at
    assert stamp_at < APPLY.index("ApprovalAttributionActions.Commit(attribution, receiptPath")


def test_variant_delete_checks_the_seal_before_any_lease_backup_or_ui_and_commits_once():
    assert "var subject = VariantApprovalInputs.Core(() => VariantPlanCore.ApprovalSubject(sealedPlan));" in DELETE_BODY
    seal = DELETE_BODY.index('ApprovalAttributionActions.RequireSealedRoute(parameters, subject, "design.variant.delete", "approval_ledger_path")')
    assert seal < DELETE_BODY.index("AutomationModule.LeaseDocumentPaths(") < DELETE_BODY.index("File.WriteAllBytes(backup, original)")
    assert seal < DELETE_BODY.index("DeleteThroughVariantManager(")
    # The plan-hash check (FileSha256.Matches: case-insensitive, prefix-aware) still runs before the seal.
    assert DELETE_BODY.index('if (!FileSha256.Matches(expectedPlan, sealedPlan["content_hash"]?.GetValue<string>()))') < seal
    assert DELETE_BODY.index("RequireSiblingsUnchanged(") < DELETE_BODY.index("ApprovalAttributionActions.Commit(attribution")
    assert '"approval_path", "attribution_ledger_path"' in DELETE_BODY


def test_sheet_plan_apply_no_longer_trusts_an_echoed_plan_hash():
    assert 'string.Equals(JsonFields.String(parameters, "operator_approval"), actualPlanHash' not in SHEET_APPLY
    assert "OPERATOR_APPROVAL_REQUIRED" not in SHEET
    refuse = SHEET_APPLY.index('if (parameters.TryGetProperty("operator_approval", out _))')
    seal = SHEET_APPLY.index('ApprovalAttributionActions.RequireSealedRoute(parameters, nativePlan, "schematic.sheet_plan.apply"')
    assert refuse < seal < SHEET_APPLY.index("OutputFolders.Prepare(") < SHEET_APPLY.index("BackupInputs(")
    write_at = SHEET_APPLY.index("ProviderDocuments.Write(request.ReceiptPath, receipt);")
    assert SHEET_APPLY.index("ApprovalAttributionActions.Attach(receipt, attribution);") < write_at
    assert write_at < SHEET_APPLY.index("ApprovalAttributionActions.Commit(attribution, request.ReceiptPath!")
    # The native plan carries the binding fields plan.approve needs.
    assert '["policy_hash"] = ApplyPolicyHash' in SHEET and '["provider_fingerprint"] = ApplyProviderFingerprint' in SHEET


def test_action_params_list_the_sealed_codes_for_the_n3_routes():
    hints = json.loads((ROOT / "generated/action-params.json").read_text())["actions"]
    for action in ("design.variant.apply", "design.variant.delete", "schematic.sheet_plan.apply"):
        errors = hints[action]["errors"]
        assert errors["APPROVAL_DECISION_UNSEALED"] == 403 and errors["APPROVAL_REPLAYED"] == 409, action
        assert {"approval_path", "attribution_ledger_path"} <= set(hints[action]["params"]), action


def test_evidence_replay_says_it_runs_the_candidates_code_and_stays_scriptable():
    """SEC-002 partial: the wording is honest; the behaviour (templates only, no prompt) is unchanged."""
    core = (ROOT / "native/managed-plugin/src/Etch.ProviderData/EvidenceCore.cs").read_text(encoding="utf-8")
    plan = _section(core, "public static JsonObject PlanReplay(", "private sealed record ReplayCommand(")
    assert '["repository"] = context.Repository' in plan and '["warning"] = ReplayWarning(context.Repository)' in plan
    assert "runs scripts from the candidate's own repository ({repository}); run it only on candidates you trust." in core
    program = (ROOT / "native/managed-plugin/tools/ProviderDataCli/Program.cs").read_text(encoding="utf-8")
    replay = _section(program, 'case "evidence-replay":', "EvidenceCore.Replay(")
    assert 'Console.Error.WriteLine("WARNING: " + plan["warning"]' in replay
    cli = (ROOT / "src/etch_for_altium/etch_cli.py").read_text(encoding="utf-8")
    dispatch = _section(cli, 'elif args.evidence_command == "replay":', "else:\n                command = [\"evidence-budget-verify\"")
    assert dispatch.index('print("WARNING: "') < dispatch.index('"--execute", "1"]') and "input(" not in dispatch
    assert "allowed templates only" not in cli and "only safe on candidates you trust" in cli
    security = (ROOT / "SECURITY.md").read_text(encoding="utf-8")
    assert "**Evidence replay runs the candidate's own code.**" in security and "not a sandbox" in security
    lean_doc = ROOT / "docs/EVIDENCE-LEAN-RELEASE.md"          # monorepo-only process doc (export-excluded)
    lean = lean_doc.read_text(encoding="utf-8") if lean_doc.is_file() else ""
    assert not lean_doc.is_file() or "`python-module` runs etch's modules from that same clone" in lean and "Use it only on candidates you trust" in lean
