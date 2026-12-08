"""Host-changing actions (fault canary, upgrade-gate run, raw preference writes) run only where the owner listed them
in the instance's server.json ``ownerApprovedActions``: the host refuses them by default, and MCP restricted and
read-only access never run them."""
from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path

import pytest

from etch_for_altium import etch_mcp_catalog
from etch_for_altium.etch_mcp_catalog import Allowed, Call, Refusal
from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
GUARDED = ("altium.settings.apply", "system.fault_canary", "system.upgrade_gate.run")


def _host(action: str, *enabled: str) -> dict:
    args = ["dotnet", str(ensure_cli()), "owner-approved-action", "--action", action]
    for name in enabled:
        args += ["--enabled", name]
    run = subprocess.run(args, capture_output=True, text=True, check=True)
    return json.loads(run.stdout)


@pytest.mark.parametrize("action", GUARDED)
def test_host_refuses_each_guarded_action_by_default(action):
    verdict = _host(action)
    assert verdict["guarded"] and verdict["code"] == "OWNER_APPROVAL_REQUIRED"
    assert action in verdict["refusal"] and "ownerApprovedActions" in verdict["refusal"]
    # Another action's opt-in does not turn this one on.
    other = next(name for name in GUARDED if name != action)
    assert _host(action, other)["refusal"]


@pytest.mark.parametrize("action", GUARDED)
def test_host_runs_a_guarded_action_only_with_its_exact_opt_in(action):
    assert _host(action, action)["refusal"] is None
    assert _host(action, action.upper())["refusal"], "the opt-in is an exact, case-sensitive name"


def test_unguarded_actions_and_bad_opt_in_lists():
    assert _host("system.ping")["refusal"] is None and not _host("system.ping")["guarded"]
    assert "may list only" in _host("system.ping", "system.ping")["config_problem"]
    assert "repeat" in _host("system.fault_canary", "system.fault_canary", "system.fault_canary")["config_problem"]
    assert _host("system.fault_canary", *GUARDED)["config_problem"] is None


def test_dispatcher_refuses_before_queueing_and_config_validates():
    plugin = ROOT / "native/managed-plugin/src/Etch.Plugin"
    enqueue = (plugin / "MainThreadDispatcher.cs").read_text()
    enqueue = enqueue[enqueue.index("internal ManagedJob Enqueue("):]
    refusal = enqueue.index("OwnerApprovedActions.Refusal(request.Action, ServerConfig.Load().OwnerApprovedActions)")
    assert refusal < enqueue.index("lock (_enqueueGate)"), "the refusal runs before the job is queued"
    assert re.search(r"ApiException\(403, OwnerApprovedActions\.Code", enqueue)
    config = (plugin / "ServerConfig.cs").read_text()
    assert "string[]? OwnerApprovedActions = null" in config and "OwnerApprovedActions.ConfigProblem(" in config


@pytest.mark.parametrize("action", GUARDED)
def test_mcp_restricted_and_read_only_never_run_them(action):
    for mode, code in (("restricted", "USER_STEP"), ("read-only", "READ_ONLY")):
        decision = etch_mcp_catalog.authorize(Call("action", action, {}), mode)
        assert isinstance(decision, Refusal) and decision.code == code, (mode, action, decision)
    assert action in etch_mcp_catalog.HUMAN_ONLY
    assert isinstance(etch_mcp_catalog.authorize(Call("action", action, {}), "full"), Allowed)


def test_settings_set_verb_inherits_the_guard():
    for params in ({"assignments": ["a/b=1"]}, {"assignments": ["a/b=1"], "dry_run": True}):
        decision = etch_mcp_catalog.authorize(Call("verb", "settings set", params), "restricted")
        assert isinstance(decision, Refusal) and decision.code == "USER_STEP", params
    assert etch_mcp_catalog.HUMAN_ONLY["settings set"] == etch_mcp_catalog.STEPS["owner-approved"]
    assert isinstance(etch_mcp_catalog.authorize(Call("verb", "settings get", {}), "restricted"), Allowed)
