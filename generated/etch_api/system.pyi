"""etch API stubs, family system (29 actions). Generated from the action catalogue; do not edit.
Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""
from __future__ import annotations

from typing import Any, Literal


# altium.settings.apply  effect=write-host, restricted
def altium_settings_apply(*, allow_other_altium: bool = False, changes: list[Any] = ...) -> dict[str, Any]:
    """Change reviewed Altium preferences through their public setters; each change names its expected current value, is..."""


# altium.settings.backup_probe  effect=write-host
def altium_settings_backup_probe(*, load_verify: bool = False) -> dict[str, Any]:
    """Diagnostic probe, not a backup: call Altium's own preference save..."""


# altium.settings.census  effect=read
def altium_settings_census() -> dict[str, Any]:
    """Read-only machine census of the Altium preference surface: every Advanced Settings name..."""


# altium.settings.get  effect=read
def altium_settings_get(*, engine_only: bool = False) -> dict[str, Any]:
    """Read the reviewed Altium preferences: Advanced Settings (type, value, default, visible, beta), PCB editor options..."""


# bulk.execute  effect=write-design
def bulk_execute(*, continue_on_error: bool = False, operations: list[Any] = ...) -> dict[str, Any]:
    """Execute a bounded ordered batch of promoted typed actions with per-item results and timings."""


# change_set.apply  effect=write-design
def change_set_apply(*, expected_plan_hash: str, change_set: dict[str, Any] = ...) -> dict[str, Any]:
    """Execute promoted SDK actions with all-resource backup, rollback and close/reopen verification."""


# change_set.plan  effect=read
def change_set_plan(*, change_set: dict[str, Any] = ...) -> dict[str, Any]:
    """Plan an atomic dependency-ordered multi-document transaction against exact native hashes."""


# settings.apply  effect=write-host
def settings_apply(
    *,
    accept_restart: bool = False,
    allow_other_altium: bool = False,
    approval_path: str = ...,
    attribution_ledger_path: str = ...,
    plan: dict[str, Any] = "org.etch.schematic-channels-plan",
) -> dict[str, Any]:
    """Apply a settings plan: typed backup of every reviewed key, expected-value write, readback, full rollback on any..."""


# settings.export  effect=read
def settings_export(*, sections: list[str] = ...) -> dict[str, Any]:
    """Portable profile of every reviewed, writable preference value (strings and denied names never read), stored under..."""


# settings.import  effect=read
def settings_import(*, profile: dict[str, Any] = "org.etch.settings-profile", profile_id: str = ...) -> dict[str, Any]:
    """Turn a settings profile into a hash-bound plan against the current values; never writes"""


# settings.inspect  effect=read
def settings_inspect(*, keys: list[str] = ..., sections: list[str] = ...) -> dict[str, Any]:
    """Reviewed Altium preferences: risk class, approval tier (low/approval) and effect (live/restart), fingerprints, the..."""


# settings.plan  effect=read
def settings_plan(*, changes: list[Any] = ...) -> dict[str, Any]:
    """Hash-bound plan of {section, key, to} preference changes against the current values (from, to, risk, tier, effect..."""


# settings.restore  effect=write-host
def settings_restore(
    *,
    accept_restart: bool = False,
    allow_other_altium: bool = False,
    receipt_id: str = ...,
) -> dict[str, Any]:
    """Write the prior values of a settings receipt back (expected current = the applied values) from its typed backup..."""


# system.fault_canary  effect=write-host, restricted
def system_fault_canary() -> dict[str, Any]:
    """Deliberate contained main-thread job failure for resilience testing."""


# system.messages_canary  effect=write-host
def system_messages_canary(*, count: int = 100) -> dict[str, Any]:
    """Emit bounded synthetic native Messages rows to validate job-envelope sampling and artifact spill, then allow..."""


# system.native_bindings.status  effect=read
def system_native_bindings_status(
    *,
    artifact_path: str = ...,
    discover: bool = ...,
    operations: list[str] = ...,
) -> dict[str, Any]:
    """Presence-only check of the dynamically resolved native bindings declared for the running Altium version: exact..."""


# system.occ_probe  effect=read
def system_occ_probe(
    *,
    step_path: str,
    artifact_path: str = ...,
    probe: str = ...,
    scratch_directory: str = ...,
) -> dict[str, Any]:
    """Run one build-fingerprinted OCC-family kernel probe in a fresh Altium process; external campaign deadlines kill a..."""


# system.ping  effect=read
def system_ping() -> dict[str, Any]:
    """In-process Altium identity and dispatcher liveness."""


# system.process_policy.inspect  effect=read
def system_process_policy_inspect(
    *,
    artifact_path: str = ...,
    probe_action: str = ...,
    probe_compile_stage: Any = ...,
    probe_pin_frame: Any = ...,
    probe_process: str = ...,
    probe_storage_key: str = ...,
) -> dict[str, Any]:
    """Inspect the centralized interactive-process exclusion policy or run a declared fail-closed policy probe without..."""


# system.script.apply  effect=destructive, restricted
def system_script_apply(
    *,
    expected_plan_hash: str,
    plan_path: str,
    receipt_path: str,
    approval_path: str = ...,
    attribution_ledger_path: str = ...,
) -> dict[str, Any]:
    """Destructive: run one host-allowlisted script entry procedure under a sealed approval of the exact..."""


# system.script.plan  effect=read
def system_script_plan(
    *,
    entry: str,
    plan_path: str,
    script_path: str,
    script_project_path: str = ...,
    target_project_path: str = ...,
) -> dict[str, Any]:
    """Read-only: hash a DelphiScript/VBScript/JScript file, refuse unless the SHA-256 is on the host script allowlist, and..."""


# system.server_commands  effect=read
def system_server_commands(*, server_name: str = ...) -> dict[str, Any]:
    """Read an installed Altium server's registered process commands and parameters through typed SDK metadata."""


# system.servers  effect=read
def system_servers(*, names: list[Any] = ...) -> dict[str, Any]:
    """Verify required installed Altium server modules without invoking the cold-start-unsafe native registry."""


# system.upgrade_gate.accept_canary  effect=approve, restricted
def system_upgrade_gate_accept_canary(*, receipt: dict[str, Any] = ...) -> dict[str, Any]:
    """Record a behavioral canary receipt produced on the installed Altium modules; with a fresh build stamp it authorizes..."""


# system.upgrade_gate.fingerprint  effect=read
def system_upgrade_gate_fingerprint(*, artifact_path: str = ...) -> dict[str, Any]:
    """Hash the exact native API module bytes, complete promoted action catalog and loaded worker into one provider-surface..."""


# system.upgrade_gate.run  effect=write-host, restricted
def system_upgrade_gate_run(
    *,
    baseline_path: str,
    behavioral_receipt_path: str,
    fixture_path: str,
    pcb_path: str,
    pcblib_path: str,
    project_path: str,
    schlib_path: str,
    artifact_path: str = ...,
) -> dict[str, Any]:
    """Run the reviewed compact compatibility candidate; verify complete action/family coverage and atomically authorize..."""


# system.upgrade_gate.status  effect=read
def system_upgrade_gate_status() -> dict[str, Any]:
    """Report whether the current provider fingerprint is bound to a passing compatibility-fixture receipt."""


# system.worker.reload  effect=write-host
def system_worker_reload(**params: Any) -> dict[str, Any]:
    """Atomically shadow-load and activate a new action worker under the same X2 PID; retired Altium SDK contexts are..."""


# system.worker.status  effect=read
def system_worker_status(**params: Any) -> dict[str, Any]:
    """Inspect the active collectible action worker generation, source hash and last unload proof."""
