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
    assert stale < mismatch < allow < seal < APPLY.index("var before = Pull(client);") < run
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
    diff = SOURCE[SOURCE.index("internal static JsonObject Diff("):SOURCE.index("private static string Sha256(")]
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
