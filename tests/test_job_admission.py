"""The admission rules every job passes on the submit AND the replay route (MainThreadDispatcher.AdmitAction calls
JobAdmission.Check for both): multi-board writes switch, owner-approved actions, maturity / canary allowlist."""
from __future__ import annotations

import json
import subprocess

import pytest

from providerdata_cli import ensure_cli


def _admit(action: str, maturity: str = "available", *, mutating: bool = False, multiboard: bool = False,
           canary: tuple[str, ...] = (), owner: tuple[str, ...] = ()) -> str | None:
    args = ["dotnet", str(ensure_cli()), "job-admission", "--action", action, "--maturity", maturity,
            "--mutating", str(mutating).lower(), "--multiboard-writes", str(multiboard).lower()]
    for name in canary:
        args += ["--canary", name]
    for name in owner:
        args += ["--owner", name]
    return json.loads(subprocess.run(args, capture_output=True, text=True, check=True).stdout)["code"]


@pytest.mark.parametrize("case, expected", [
    # A replay of a canary-required action without an allowlist entry is refused, with one it runs.
    (dict(action="pcb.x.apply", maturity="canary-required"), "CAPABILITY_NOT_PROMOTED"),
    (dict(action="pcb.x.apply", maturity="canary-required", canary=("pcb.x.apply",)), None),
    (dict(action="pcb.x.apply", maturity="experimental", canary=("pcb.x.apply",)), "CAPABILITY_NOT_PROMOTED"),
    (dict(action="pcb.x.apply", maturity="available-with-limits"), None),
    # Multi-board writes: refused unless the host switch is on; reads always pass.
    (dict(action="multiboard.assembly.waivers.apply", mutating=True), "MULTIBOARD_WRITES_DISABLED"),
    (dict(action="multiboard.assembly.waivers.apply", mutating=True, multiboard=True), None),
    (dict(action="multiboard.assembly.validate"), None),
    # Owner-approved actions: refused without the exact opt-in.
    (dict(action="system.fault_canary", mutating=True), "OWNER_APPROVAL_REQUIRED"),
    (dict(action="system.fault_canary", mutating=True, owner=("system.fault_canary",)), None),
    (dict(action="system.ping"), None),
])
def test_admission_decision_table(case, expected):
    assert _admit(**case) == expected


def test_admission_order_matches_the_submit_route():
    # The multi-board switch is checked before maturity, the owner opt-in before maturity.
    assert _admit("multiboard.x.apply", "canary-required", mutating=True) == "MULTIBOARD_WRITES_DISABLED"
    assert _admit("system.upgrade_gate.run", "canary-required", mutating=True) == "OWNER_APPROVAL_REQUIRED"
