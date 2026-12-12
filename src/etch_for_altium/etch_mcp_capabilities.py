"""Capability declarations for every name an MCP route can reach: native actions, client verbs and the
hand-written ``etch_*`` MCP tools. This table is the only input of the MCP guard (``etch_mcp_catalog.authorize``):
a name or a param that is not declared here is refused in every access mode (fail closed).

Each entry declares:

- ``effect``: ``read`` (inspects, checks, lists; may write a report/artifact only through an ``output-path``
  param), ``write-artifact`` (writes only etch's own outputs: renders, screenshots, downloaded job artifacts),
  ``write-design`` (changes design, project or library documents, or writes into the user's folders),
  ``write-host`` (host, editor or config state), ``approve`` (approve, reject or another sealed decision) or
  ``destructive`` (removes or cleans).
- ``params``: one role per param (see :data:`ROLES`).
- ``restricted``: the user step (a key of ``etch_mcp_catalog.STEPS``) when the name is person-only in restricted
  mode. When the entry also has a ``restricted-flag`` param, the step applies only when that flag is set.
- ``artifact``: for ``write-artifact`` entries, the output param that read-only mode points at etch's own
  artifact folder.
- ``risk_rows``: daily library convergence; restricted mode forces ``require_risk_approval`` and refuses the
  options that would approve electrical-risk rows.

Native action entries are merged into ``generated/actions.json`` by ``scripts/generate_api_surface.py`` (the
plugin, docs and the runtime read them there). ``tests/test_mcp_capabilities.py`` fails when an action, verb or
tool, or any of its params, has no declaration, and a lint fails when a role is implausible for the param name
(``*_path`` is a path role, ``fault_*``/``test_*`` is ``test-only``).

- ``opens_host_project``: params whose host-side ``.PrjPcb`` value makes etch open that project in Altium (refused
  in read-only mode).
- ``forwards``: (tools) the native action the tool passes its params to (options merged); the action is authorized
  too, so a tool never reaches more than the action allows (read-only: no host output).
- ``reaches``: (verbs, tools) rows ``[action, *conditions]`` naming the native actions the wrapper runs on the host;
  conditions ``if:<param>``, ``unless:<param>``, ``if:<param>=<value>``, and the marker ``writes`` (the wrapper
  hands the action a host output). When a row holds, the wrapper inherits the action's person-only step
  (restricted) and its host writes (read-only, etch_exec_read). ``tests/test_security_review_fixes_3.py`` maps every wrapper
  function that calls a person-only or host-writing action to the names that must declare it.

A param spec is a role string, or ``{"role": ..., "pointers": [...]}`` when the file it names carries more paths
(any path role may carry pointers; ``embedded-paths`` always does), or ``{"role": "restricted-flag", "step": ...}``
for a flag that is its own user step. Pointer flags: ``no-design`` (refuse a design file), ``if:<param>`` (only
when that param is set), ``skip-host`` (a Windows drive path is a host path, guarded by the plugin).

Read-only rule for authors: a ``read`` entry writes nothing unless the caller sets an ``output-path`` or a
``write-flag``. An action that writes on the host by default (a default report, bundle or capture folder) or
always (closes or opens a project, recycles the worker) is ``write-host``, never ``read``.

This module is pure data: no imports from the package.
"""

from __future__ import annotations

#: Effects, mildest first.
EFFECTS = ("read", "write-artifact", "write-design", "write-host", "approve", "destructive")
#: Param roles.
ROLES = {
    "input-path": "a file or folder the call reads (client-local for verbs and tools: confined to the roots)",
    "output-path": "a file or folder the call writes (confined; never an Altium design file; read-only mode: only "
                   "inside etch's artifact folder)",
    "design-doc": "the design document the call reads or works on (an Altium design file is fine here unless the "
                  "effect is destructive)",
    "host-path": "a path on the Altium host (the plugin's allowedRoots guard it)",
    "host-output-path": "a path on the Altium host the call writes (never an Altium design file)",
    "handle": "an opaque id, hash or handle (not a path)",
    "value": "plain data (not a path)",
    "path-or-value": "a name, or a file when the value looks like a path (confined then)",
    "nested-actions": "rows of {action, params}: each row is authorized like a call of its own (two levels at most)",
    "nested-action": "the action this raw tool submits (authorized with the sibling action-params)",
    "action-params": "the params of the nested-action",
    "embedded-paths": "a JSON file whose contents name more paths (JSON pointers in the declaration), confined too",
    "options": "a JSON object, JSON string or JSON file of further params, walked with the declared roles",
    "restricted-flag": "a flag that makes the call a user step in restricted mode (its own ``step`` or the entry's "
                       "``restricted``); refused in read-only mode",
    "replace-flag": "a flag that replaces an existing file wholesale: true is refused in every mode",
    "write-flag": "a flag that makes a read call write, delete or change local or host state (recycle the worker, "
                  "close the project): refused in read-only mode and on etch_exec_read",
    "test-only": "fault injection: refused in every mode",
}


def _d(effect: str, params: dict | None = None, **extra: object) -> dict:
    return {"effect": effect, "params": dict(params or {}), **extra}


#: Native actions (generated/actions.json), keyed by action name.
ACTIONS: dict[str, dict] = {
    'altium.selection.get': _d('read', {"page": "value", "page_size": "value", "snapshot_id": "handle"}),
    'altium.selection.validate': _d('read', {"objects": "value", "snapshot_id": "handle"}),
    'altium.settings.apply': _d('write-host', {"changes": "value", "allow_other_altium": "value"},
                                restricted='owner-approved'),
    'altium.settings.backup_probe': _d('write-host', {"load_verify": "value"}),
    'altium.settings.census': _d('read', {}),
    'altium.settings.get': _d('read', {"engine_only": "value"}),
    'bom.activebom.apply': _d('write-design', {
        "bom_path": "design-doc", "desired": "value", "expected_bom_sha256": "handle", "expected_plan_hash": "handle",
        "project_path": "design-doc",
    }),
    'bom.activebom.inspect': _d('read', {"bom_path": "design-doc", "export_csv_path": "output-path", "project_path": "design-doc"}),
    'bom.activebom.plan': _d('read', {
        "bom_path": "design-doc", "desired": "value", "expected_bom_sha256": "handle", "project_path": "design-doc",
    }),
    'bom.apply': _d('write-design', {
        "expected_plan_hash": "handle", "expected_project_sha256": "handle", "project_path": "design-doc",
        "bulk": "value", "full": "value", "updates": "value", "variant_name": "value", "variant_updates": "value",
    }),
    'bom.diff': _d('read', {"after_path": "input-path", "artifact_path": "output-path", "before_path": "input-path"}),
    'bom.export': _d('read', {
        "format": "value", "grouped": "value", "include_parameters": "value", "jlc": "value",
        "outjob_path": "design-doc", "output_directory": "output-path", "output_kind": "value",
        "output_medium": "value", "output_path": "output-path", "project_path": "design-doc",
        "variant_name": "value",
    }),
    'bom.inspect': _d('read', {
        "artifact_path": "output-path", "grouped": "value", "include_parameters": "value",
        "project_path": "design-doc", "variant_name": "value",
    }),
    'bom.plan': _d('read', {
        "expected_project_sha256": "handle", "project_path": "design-doc", "bulk": "value", "full": "value", "updates": "value",
        "variant_name": "value", "variant_updates": "value",
    }),
    'bom.validate': _d('read', {
        "artifact_path": "output-path", "bom_path": "input-path", "column_map": "value", "project_path": "design-doc",
        "require_footprint": "value", "require_library_identity": "value", "variant_name": "value",
    }),
    'bulk.execute': _d('write-design', {"continue_on_error": "value", "operations": "nested-actions"}),
    'cam.verify.capture': _d('read', {
        "artifact_path": "output-path", "expected_sha256": "handle", "path": "design-doc",
    }),
    'cam.verify.dialog_probe': _d('read', {"command": "value", "expected_sha256": "handle", "path": "design-doc", "timeout_ms": "value"}),
    'cam.verify.inspect': _d('read', {
        "artifact_path": "output-path", "expected_sha256": "handle", "path": "design-doc",
    }),
    'change_set.apply': _d('write-design', {"change_set": "nested-actions", "expected_plan_hash": "handle"}),
    'change_set.plan': _d('read', {"change_set": "nested-actions"}),
    'design.annotation_swap.apply': _d('write-design', {
        "approval_path": "output-path", "artifact_path": "output-path", "attribution_ledger_path": "output-path",
        "drc_report_path": "output-path", "expected_plan_hash": "handle", "fault_after": "test-only",
        "journal_path": "output-path", "pcb_path": "design-doc", "plan_path": "output-path",
        "project_path": "design-doc", "receipt_path": "output-path", "save_route": "value",
        "sync_artifact_path": "output-path", "sync_report_path": "output-path", "test_operator": "test-only",
    }),
    'design.annotation_swap.inspect': _d('read', {
        "artifact_path": "output-path", "pcb_path": "design-doc", "project_path": "design-doc",
    }),
    'design.annotation_swap.plan': _d('read', {
        "artifact_path": "output-path", "expected_netlist_delta": "value", "expected_pcb_sha256": "handle",
        "expected_project_sha256": "handle", "operations": "value", "pcb_path": "design-doc",
        "plan_path": "output-path", "project_path": "design-doc", "schematic_update_method": "value",
        "sync_preflight": "value",
    }),
    'design.annotation_swap.trial': _d('write-design', {
        "artifact_path": "output-path", "expected_plan_hash": "handle", "fault_after": "test-only",
        "pcb_path": "design-doc", "plan_path": "output-path", "project_path": "design-doc",
    }),
    'design.check': _d('read', {
        "drc_report_path": "output-path", "eco_report_path": "output-path", "mba_bundle_path": "output-path",
        "mba_path": "input-path", "pcb_bundle_paths": "output-path", "pcb_path": "design-doc",
        "project_path": "design-doc", "report_path": "output-path", "run_drc": "value", "run_eco": "value",
        "run_mba_validation": "value",
    }),
    'design.cross_probe.inspect': _d('read', {
        "artifact_path": "output-path", "capture_directory": "output-path", "difference_id": "handle",
        "height": "value", "pcb_path": "design-doc", "project_path": "design-doc",
        "sync_artifact_path": "output-path", "width": "value",
    }),
    'design.draftsman.apply': _d('write-design', {
        "plan_id": "handle", "strict": "value",
        "approval_path": "output-path", "artifact_path": "output-path", "attribution_ledger_path": "output-path",
        "desired_bundle_path": "output-path", "expected_plan_hash": "handle", "fault_after": "test-only",
        "journal_path": "output-path", "observed_bundle_path": "output-path", "path": "design-doc",
        "pdf_path": "output-path", "plan_path": "output-path", "receipt_path": "output-path",
    }),
    'design.draftsman.drawing.apply': _d('write-design', {
        "approval_path": "output-path", "attribution_ledger_path": "output-path", "desired": "value",
        "expected_plan_hash": "handle", "fault_after": "test-only", "journal_path": "output-path", "path": "design-doc",
        "pcb_path": "design-doc", "project_path": "design-doc", "receipt_path": "output-path",
    }),
    'design.draftsman.drawing.export': _d('read', {"path": "design-doc", "pdf_path": "output-path"}),
    'design.draftsman.drawing.plan': _d('read', {
        "desired": "value", "path": "design-doc", "pcb_path": "design-doc", "plan_path": "output-path",
        "project_path": "design-doc",
    }),
    'design.draftsman.capture': _d('read', {
        "force": "value", "height": "value", "manifest_path": "input-path", "objects_path": "input-path",
        "output_directory": "output-path", "page_address": "value", "path": "design-doc", "width": "value",
    }),
    'design.draftsman.initialize': _d('write-design', {
        "items": "value", "observed_bundle_path": "output-path", "path": "design-doc", "pcb_path": "design-doc",
        "pdf_path": "output-path", "project_path": "design-doc", "receipt_path": "output-path",
        "template_path": "design-doc",
    }),
    'design.draftsman.plan': _d('read', {
        "strict": "value",
        "artifact_path": "output-path", "desired_bundle_path": "output-path", "observed_bundle_path": "output-path",
        "path": "design-doc", "plan_path": "output-path",
    }),
    'design.draftsman.pull': _d('read', {
        "force_refresh": "value", "output_directory": "output-path", "path": "design-doc", "policy_hash": "handle",
        "snapshot_path": "output-path",
    }),
    'design.draftsman.query': _d('read', {
        "artifact_path": "output-path", "dirty_addresses": "value", "manifest_path": "input-path",
        "objects_path": "input-path",
    }),
    'design.mba.pull': _d('read', {
        "bindings_path": "input-path", "force_refresh": "value", "output_directory": "output-path",
        "path": "design-doc", "snapshot_path": "output-path",
    }),
    'design.outjob.apply': _d('write-design', {
        "plan_id": "handle", "strict": "value",
        "approval_path": "output-path", "artifact_path": "output-path", "attribution_ledger_path": "output-path",
        "desired_bundle_path": "output-path", "expected_plan_hash": "handle", "fault_after": "test-only",
        "journal_path": "output-path", "observed_bundle_path": "output-path", "path": "design-doc",
        "plan_path": "output-path", "project_path": "design-doc", "receipt_path": "output-path",
    }),
    'design.outjob.plan': _d('read', {
        "strict": "value",
        "artifact_path": "output-path", "desired_bundle_path": "output-path", "observed_bundle_path": "output-path",
        "path": "design-doc", "plan_path": "output-path",
    }),
    'design.outjob.pull': _d('read', {
        "force_refresh": "value", "output_directory": "output-path", "path": "design-doc", "policy_hash": "handle",
        "project_path": "design-doc", "snapshot_path": "output-path",
    }),
    'design.pad_ownership.probe': _d('read', {
        "artifact_path": "output-path", "component_designator": "value", "pcb_path": "design-doc",
    }),
    'design.pcb.apply': _d('write-design', {
        "plan_id": "handle", "strict": "value",
        "approval_ledger_path": "output-path", "approval_path": "output-path", "approval_request_path": "output-path",
        "artifact_path": "output-path", "attribution_ledger_path": "output-path",
        "desired_bundle_path": "output-path", "expected_plan_hash": "handle", "fault_after": "test-only",
        "journal_path": "output-path", "migration_registry_fingerprint": "handle",
        "observed_bundle_path": "output-path", "path": "design-doc", "plan_path": "output-path",
        "receipt_path": "output-path", "import_state": "value", "state_path": "output-path",
    }),
    'design.pcb.census': _d('read', {
        "artifact_path": "output-path", "path": "design-doc", "property_sample_limit": "value",
        "sample_limit": "value",
    }),
    'design.pcb.plan': _d('read', {
        "strict": "value",
        "approval_ledger_path": "output-path", "approval_request_path": "output-path", "artifact_path": "output-path",
        "desired_bundle_path": "output-path", "migration_registry_fingerprint": "handle",
        "observed_bundle_path": "output-path", "path": "design-doc", "plan_path": "output-path",
        "import_state": "value", "state_path": "output-path",
    }),
    'design.pcb.copper.apply': _d('write-design', {
        "drc": "value", "drc_accepted": "value", "drc_allowed_new": "value", "drc_mode": "value", "expected_sha256": "handle",
        "fault_after": "test-only", "grid_nm": "value", "nets": "value", "nets_hash": "handle", "path": "design-doc", "plan_hash": "handle", "preflight": "value", "restore_sha256": "handle",
        "rollback_backup": "handle",
    }),
    'design.pcb.pull': _d('read', {
        "force_refresh": "value", "identity_seed_bundle_path": "output-path", "output_directory": "output-path",
        "path": "design-doc", "policy_hash": "handle", "select": "value", "snapshot_path": "output-path",
    }),
    'design.pin_swap_option.set': _d('write-design', {
        "artifact_path": "output-path", "checked": "value", "component_designators": "value",
        "pad_swap_ids": "value", "pcb_path": "design-doc", "plan_only": "value", "preference_dialog_phase": "value",
        "preference_dialog_probe": "value", "preference_result_path": "output-path", "project_path": "design-doc",
        "source_unique_ids": "handle",
    }),
    'design.show': _d('write-host', {
        "document_path": "design-doc", "retain_document_path": "design-doc", "selection": "value", "target": "value",
    }),
    'design.snippet.inspect': _d('read', {"snippet_dir": "host-path"}),
    'design.snippet.create.plan': _d('read', {
        "designators": "value", "snippet_dir": "host-path", "include_copper": "value", "name": "value", "path": "design-doc",
    }),
    'design.snippet.create.apply': _d('write-design', {
        "designators": "value", "expected_sha256": "handle", "snippet_dir": "host-path", "include_copper": "value", "name": "value",
        "path": "design-doc",
    }),
    'design.snippet.place.plan': _d('read', {"at_mm": "value", "designators": "value", "path": "design-doc", "snippet": "design-doc"}),
    'design.snippet.place.apply': _d('write-design', {
        "at_mm": "value", "designators": "value", "expected_sha256": "handle", "path": "design-doc", "snippet": "design-doc",
        "show_designators": "value", "fault_after": "test-only",
    }),
    'design.state.apply': _d('write-design', {
        "plan_id": "handle", "strict": "value",
        "change_set": "nested-actions", "desired_state_path": "output-path", "expected_plan_hash": "handle",
        "project_path": "design-doc",
    }),
    'design.state.diff': _d('read', {
        "after_path": "input-path", "artifact_path": "output-path", "before_path": "input-path",
    }),
    'design.state.inspect': _d('read', {
        "artifact_path": "output-path", "compile": "value", "include_library_primitives": "value",
        "library_paths": "design-doc", "multiboard_paths": "input-path", "project_path": "design-doc",
        "scopes": "value",
    }),
    'design.state.plan': _d('read', {
        "strict": "value",
        "change_set": "nested-actions", "desired_state_path": "input-path", "project_path": "design-doc",
    }),
    'design.swap_optimizer.probe': _d('read', {
        "artifact_path": "output-path", "pcb_path": "design-doc", "project_path": "design-doc",
    }),
    'design.swap_optimizer.run': _d('write-design', {
        "artifact_path": "output-path", "discovery_only": "value", "fault_after": "test-only",
        "iterative": "value", "journal_path": "output-path", "pcb_path": "design-doc", "project_path": "design-doc",
        "receipt_path": "output-path", "scope": "value",
    }),
    'design.sync.check': _d('read', {
        "artifact_path": "output-path", "cache_directory": "output-path", "expected_pcb_sha256": "handle",
        "expected_project_sha256": "handle", "force_cold_compare": "value", "pcb_path": "design-doc",
        "project_path": "design-doc", "report_path": "output-path",
    }),
    'design.variant.apply': _d('write-design', {
        "plan_id": "handle", "strict": "value",
        "approval_ledger_path": "output-path", "approval_path": "output-path", "approval_request_path": "output-path",
        "artifact_path": "output-path", "attribution_ledger_path": "output-path",
        "desired_bundle_path": "output-path", "expected_plan_hash": "handle", "fault_after": "test-only",
        "journal_path": "output-path", "observed_bundle_path": "output-path", "plan_path": "output-path",
        "project_path": "design-doc", "receipt_path": "output-path",
    }),
    'system.script.apply': _d('destructive', {
        "approval_path": "output-path", "attribution_ledger_path": "output-path", "expected_plan_hash": "handle",
        "plan_path": "output-path", "receipt_path": "output-path",
    }, restricted='script apply'),
    'system.script.plan': _d('read', {
        "entry": "value", "plan_path": "output-path", "script_path": "design-doc", "script_project_path": "design-doc", "target_project_path": "design-doc",
    }),
    'design.variant.delete': _d('destructive', {
        "approval_ledger_path": "output-path", "approval_path": "output-path", "approval_request_path": "output-path",
        "artifact_path": "output-path", "attribution_ledger_path": "output-path", "expected_plan_hash": "handle",
        "expected_project_sha256": "handle", "fault_after": "test-only", "navigation_right_keys": "value",
        "plan_path": "output-path", "project_path": "design-doc", "variant_uid": "handle",
    }),
    'design.variant.delete_plan': _d('read', {
        "approval_ledger_path": "output-path", "approval_request_path": "output-path",
        "approval_subject_path": "output-path", "artifact_path": "output-path", "expected_project_sha256": "handle",
        "plan_path": "output-path", "project_path": "design-doc", "variant_uid": "handle",
    }),
    'design.variant.plan': _d('read', {
        "strict": "value",
        "approval_ledger_path": "output-path", "approval_request_path": "output-path",
        "approval_subject_path": "output-path", "artifact_path": "output-path", "desired_bundle_path": "output-path",
        "observed_bundle_path": "output-path", "plan_path": "output-path", "project_path": "design-doc",
    }),
    'design.variant.pull': _d('read', {
        "force_refresh": "value", "output_directory": "output-path", "policy_hash": "handle",
        "project_path": "design-doc", "snapshot_path": "output-path",
    }),
    'design.variant.query': _d('read', {
        "artifact_path": "output-path", "manifest_path": "input-path", "object_root": "value",
        "variant_names": "value",
    }),
    'design.workspace.apply': _d('write-design', {
        "plan_id": "handle", "strict": "value",
        "approval_path": "output-path", "artifact_path": "output-path", "attribution_ledger_path": "output-path",
        "desired_bundle_path": "output-path", "expected_plan_hash": "handle", "fault_after": "test-only",
        "journal_path": "output-path", "observed_bundle_path": "output-path", "path": "design-doc",
        "plan_path": "output-path", "receipt_path": "output-path",
    }),
    'design.workspace.plan': _d('read', {
        "strict": "value",
        "artifact_path": "output-path", "desired_bundle_path": "output-path", "observed_bundle_path": "output-path",
        "path": "design-doc", "plan_path": "output-path",
    }),
    'design.workspace.pull': _d('read', {
        "force_refresh": "value", "output_directory": "output-path", "path": "design-doc", "policy_hash": "handle",
        "snapshot_path": "output-path",
    }),
    'design.workspace.query': _d('read', {
        "artifact_path": "output-path", "manifest_path": "input-path", "objects_path": "input-path",
    }),
    'diagnostic.resolve': _d('read', {"artifact_path": "output-path", "message_index": "value", "severity": "value"}),
    'draftsman.apply': _d('write-design', {}),
    'draftsman.export_pdf': _d('read', {}),
    'draftsman.initialize': _d('write-design', {}),
    'draftsman.inspect': _d('read', {}),
    'harness.document.create': _d('write-design', {
        "expected_project_sha256": "handle", "kind": "value", "path": "design-doc", "project_path": "design-doc",
    }),
    'harness.document.inspect': _d('read', {"path": "design-doc"}),
    'harness.wiring.apply': _d('write-design', {
        "connectors": "value", "expected_sha256": "handle", "path": "design-doc", "wires": "value",
    }),
    'harness.apply': _d('write-design', {
        "allow_delete": "value", "compare": "value", "expected_sha256": "handle", "if_hash": "handle", "operations": "value",
        "path": "design-doc",
    }),
    'harness.inspect': _d('read', {"project_path": "design-doc"}),
    'ipc_footprint.batch': _d('write-design', {
        "generate_report": "value", "input_files": "design-doc", "no_3d_model": "value",
        "output_directory": "output-path", "output_mode": "value", "probe_only": "value",
        "produce_step_model": "value", "strategy": "value", "timeout_seconds": "value",
    }),
    'ipc_footprint.control_profile': _d('read', {}),
    'ipc_footprint.discover': _d('read', {}),
    'ipc_footprint.finalize_focused': _d('write-design', {"output_path": "output-path"}),
    'ipc_footprint.launcher_probe': _d('read', {}),
    'ipc_footprint.options': _d('read', {}),
    'ipc_footprint.single_probe': _d('write-host', {
        "advance_to_finish": "value", "expand_density": "value", "package_type": "value", "press_finish": "value",
        "target_page": "value", "timeout_seconds": "value",
    }),
    'ipc_footprint.status': _d('read', {"session_id": "handle"}),
    'library.apply': _d('write-design', {
        "allow_delete": "value", "expected_sha256": "handle", "fault_after": "test-only", "operations": "value", "path": "design-doc",
    }),
    'library.component_rule_check': _d('read', {"mode": "value", "path": "design-doc"}),
    'library.make_from_board': _d('write-design', {"mode": "value", "overwrite": "value", "path": "design-doc"}),
    'library.component_report': _d('read', {"if_hash": "value", "lib_type": "value", "mode": "value", "path": "design-doc"}),
    'library.report': _d('write-artifact', {"mode": "value", "output_path": "output-path", "overwrite": "value", "path": "design-doc", "style": "value"}),
    'library.converge': _d('write-design', {
        "allow_delete": "value", "approval_output_path": "output-path", "approval_path": "output-path",
        "approvals": "value", "approvals_path": "output-path", "approve_electrical_risks": "value",
        "artifact_path": "output-path", "asset_directory": "output-path", "attribution_ledger_path": "output-path",
        "desired_bundle_path": "output-path", "layer_profile": "value", "path": "design-doc",
        "plan_path": "output-path", "prior_state_path": "output-path", "receipt_path": "output-path",
        "require_layer_profile": "value", "state_path": "output-path", "summary_path": "output-path",
    }, restricted='apply'),
    'library.generator.capture': _d('read', {
        "artifact_path": "output-path", "asset_directory": "output-path", "bundle_path": "output-path",
        "capability_fingerprint": "handle", "generator": "value", "inputs": "value", "layer_profile": "value",
        "path": "design-doc", "require_layer_profile": "value",
    }),
    'library.import': _d('read', {
        "adoption_report_path": "output-path", "artifact_path": "output-path", "asset_directory": "output-path",
        "desired_bundle_path": "output-path", "layer_profile": "value", "ownership": "value",
        "ownership_overrides": "value", "path": "design-doc", "require_layer_profile": "value",
        "state_path": "output-path",
    }),
    'library.initialize': _d('write-design', {
        "overwrite": "replace-flag", "path": "design-doc", "template_path": "design-doc",
    }),
    'library.inspect': _d('read', {
        "artifact_path": "output-path", "component": "value", "footprint": "value", "include_primitives": "value",
        "page_limit": "value", "page_offset": "value", "path": "design-doc",
    }),
    'library.model.normalize': _d('read', {"output_directory": "output-path", "path": "input-path"}),
    'library.model_transform.apply': _d('write-design', {
        "expected_sha256": "handle", "items": "value", "path": "design-doc", "preview_id": "handle",
        "preview_receipt_path": "output-path",
    }, restricted='model apply'),
    'library.model_transform.board_export_probe': _d('read', {
        "artifact_path": "output-path", "board_expected_sha256": "handle", "board_path": "input-path",
        "body_unique_id": "handle", "clear_existing_board": "value", "component": "value",
        "component_placement": "value", "desired_transform": "value", "expected_current_transform": "value",
        "expected_sha256": "handle", "ipc2581_output_directory": "output-path", "outjob_expected_sha256": "handle",
        "outjob_path": "design-doc", "output_path": "output-path", "path": "design-doc", "project_path": "design-doc",
    }),
    'library.model_transform.export_probe': _d('read', {
        "artifact_path": "output-path", "body_unique_id": "handle", "component": "value",
        "expected_current_transform": "value", "expected_sha256": "handle", "mode": "value",
        "output_path": "output-path", "path": "design-doc",
    }),
    'library.cmplib.inspect': _d('read', {"max_components": "value", "path": "design-doc", "if_hash": "value"}),
    'library.cmplib.create.apply': _d('write-design', {"components": "value", "if_absent": "value", "name": "value", "out_dir": "host-path"}),
    'library.model_transform.inspect': _d('read', {
        "artifact_path": "output-path", "components": "value", "disable_raw_step_cache": "value",
        "export_models": "value", "include_pads": "value", "output_directory": "output-path", "path": "design-doc",
    }),
    'library.model_transform.preview': _d('read', {
        "body_unique_id": "handle", "component": "value", "expected_sha256": "handle", "freeze_screen": "value",
        "height": "value", "output_directory": "output-path", "path": "design-doc", "seat": "value",
        "transforms": "value", "views": "value", "width": "value", "zooms": "value",
    }),
    'dblib.create.apply': _d('write-design', {
        "db_path": "output-path", "if_hash": "handle", "mode": "value", "name": "value", "out_dir": "design-doc",
        "records": "value", "table": "value",
    }),
    'dblib.inspect': _d('read', {"count_components": "value", "path": "design-doc"}),
    'library.package.compile': _d('write-design', {"output_path": "output-path", "project_path": "design-doc"}),
    'library.pad_mask.probe': _d('read', {"source_path": "design-doc"}),
    'library.plan': _d('read', {
        "allow_delete": "value", "expected_sha256": "handle", "operations": "value", "path": "design-doc",
    }),
    'library.recover': _d('write-design', {"mode": "value", "path": "design-doc"}),
    'library.refresh': _d('read', {
        "allow_cache": "value", "artifact_path": "output-path", "asset_directory": "output-path",
        "bundle_path": "output-path", "disable_incremental_pull": "value", "disable_raw_step_cache": "value",
        "layer_profile": "value", "path": "design-doc", "publication_library_key": "handle",
        "publication_registry_path": "output-path", "recycle_after": "write-flag", "require_complete": "value",
        "require_layer_profile": "value",
    }),
    'library.release.prepare': _d('write-design', {
        "artifact_path": "output-path", "entries": "value", "journal_path": "output-path", "release_id": "handle",
    }),
    'library.release.publish': _d('write-design', {
        "artifact_path": "output-path", "entries": "value", "journal_path": "output-path", "release_id": "handle",
    }, restricted='release apply'),
    'library.schdoc_symbols.inspect': _d('read', {
        "desired_bundle_path": "output-path", "exclude_candidate_names": "value", "library_name": "value",
        "normalize_instances": "value", "output_path": "output-path", "ownership": "value", "paths": "design-doc",
    }),
    'library.schema.apply': _d('write-design', {
        "destination_path": "output-path", "expected_destination_sha256": "handle",
        "expected_plan_hash": "handle", "expected_receipt_sha256": "handle", "expected_source_sha256": "handle",
        "receipt_path": "output-path", "source_path": "design-doc", "target_version": "value",
    }),
    'library.schema.plan': _d('read', {
        "expected_plan_output_sha256": "handle", "plan_path": "output-path", "source_path": "design-doc",
        "target_version": "value",
    }),
    'library.state.apply': _d('write-design', {
        "plan_id": "handle", "strict": "value",
        "allow_delete": "value", "approval_output_path": "output-path", "approval_path": "output-path",
        "approvals": "value", "approvals_path": "output-path", "approve_electrical_risks": "value",
        "artifact_path": "output-path", "asset_directory": "output-path", "attribution_ledger_path": "output-path",
        "desired_bundle_path": "output-path", "layer_profile": "value", "path": "design-doc",
        "plan_path": "output-path", "prior_state_path": "output-path", "receipt_path": "output-path",
        "require_layer_profile": "value", "state_path": "output-path", "summary_path": "output-path",
    }),
    'library.state.canonicalize': _d('read', {
        "artifact_path": "output-path", "input_path": "input-path", "output_path": "output-path",
    }),
    'library.state.lock.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'library.state.plan': _d('write-host', {
        "strict": "value",
        "allow_delete": "value", "approval_output_path": "output-path", "approvals": "value",
        "approvals_path": "input-path", "artifact_path": "output-path", "asset_directory": "output-path",
        "desired_bundle_path": "output-path", "layer_profile": "value", "path": "design-doc",
        "plan_path": "output-path", "prior_state_path": "input-path", "require_layer_profile": "value",
        "response_mode": "value", "summary_path": "output-path",
    }),
    'library.state.review': _d('write-host', {
        "allow_delete": "value", "approvals": "value", "artifact_path": "output-path",
        "asset_directory": "output-path", "desired_bundle_path": "output-path", "force": "value", "formats": "value",
        "height": "value", "layer_profile": "value", "layers": "value", "output_directory": "output-path",
        "path": "design-doc", "plan_path": "input-path", "prior_state_path": "input-path",
        "require_layer_profile": "value", "review_path": "output-path", "views": "value", "width": "value",
    }),
    'library.template.apply': _d('write-design', {
        "expected_output_sha256": "handle", "expected_plan_hash": "handle", "instance_path": "design-doc",
        "output_path": "output-path",
    }),
    'library.template.plan': _d('read', {"instance_path": "design-doc", "observed_path": "input-path"}),
    'library.template.validate': _d('read', {"path": "design-doc"}),
    'library.transfer.apply': _d('write-design', {
        "collision_policy": "value", "components": "value", "destination_path": "output-path",
        "expected_destination_sha256": "handle", "expected_source_sha256": "handle", "source_path": "design-doc",
    }),
    'library.transfer.plan': _d('read', {
        "collision_policy": "value", "components": "value", "destination_path": "output-path",
        "expected_destination_sha256": "handle", "expected_source_sha256": "handle", "source_path": "design-doc",
    }),
    'logical.connectivity.apply': _d('write-design', {
        "approvals": "value", "desired": "value", "desired_path": "output-path", "expected_desired_hash": "handle",
        "expected_project_options_hash": "handle", "placement": "value", "placement_path": "output-path",
        "project_path": "design-doc",
    }),
    'logical.connectivity.plan': _d('read', {
        "approvals": "value", "desired": "value", "desired_path": "input-path", "observed": "value",
        "project_path": "design-doc",
    }),
    'multiboard.apply': _d('write-design', {
        "expected_connection_count": "value", "expected_module_count": "value", "expected_sha256": "handle",
        "path": "design-doc", "replace": "value", "template_path": "design-doc",
    }),
    'multiboard.assembly.apply': _d('write-design', {
        "expected_plan_hash": "handle", "expected_sha256": "handle", "fault_after": "test-only", "mate_creates": "value",
        "mate_removals": "value", "mate_updates": "value", "part_transforms": "value", "path": "design-doc",
        "step_parts": "value",
    }),
    'multiboard.assembly.initialize': _d('write-design', {
        "empty_template_path": "design-doc", "mba_paths": "design-doc", "path": "design-doc", "pcb_paths": "design-doc",
    }),
    'multiboard.assembly.export': _d('read', {
        "format": "value", "output_path": "output-path", "overwrite": "value", "path": "design-doc",
    }),
    'multiboard.assembly.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'multiboard.assembly.mating_candidates': _d('read', {
        "part_ids": "handle", "path": "design-doc", "ray_radius": "value",
    }),
    'multiboard.assembly.plan': _d('read', {
        "expected_sha256": "handle", "mate_creates": "value", "mate_removals": "value", "mate_updates": "value",
        "part_transforms": "value", "path": "design-doc", "step_parts": "value",
    }),
    'multiboard.assembly.validate': _d('read', {
        "artifact_path": "output-path", "clearance_mm": "value", "cross_board_check": "value",
        "expected_engine": "value", "frame_tolerance_mm": "value", "max_components": "value",
        "native_cross_check": "value", "path": "design-doc", "scratch_directory": "output-path",
        "waiver_path": "input-path",
    }),
    'multiboard.assembly.waivers.apply': _d('write-design', {
        "expected_sha256": "handle", "path": "design-doc", "waiver_path": "output-path", "waivers": "value",
    }),
    'multiboard.author': _d('write-design', {}),
    'multiboard.import_children': _d('write-design', {
        "apply": "value", "expected_sha256": "handle", "only": "value", "project_path": "design-doc",
    }),
    'multiboard.inspect': _d('read', {
        "artifact_path": "output-path", "include_native_contract": "value", "path": "design-doc",
    }),
    'multiboard.native_types': _d('read', {}),
    'multiboard.reconcile': _d('write-design', {}),
    'multiboard.project.create': _d('write-design', {
        "assembly_path": "design-doc", "assembly_pcb_paths": "design-doc", "child_projects": "design-doc",
        "expected_module_count": "value", "import_children": "value", "project_path": "design-doc",
        "system_path": "design-doc",
    }),
    'multiboard.erc.check': _d('read', {"max_messages": "value", "project_path": "design-doc"}),
    'multiboard.system.apply': _d('write-design', {
        "connections": "value", "expected_plan_hash": "handle", "expected_sha256": "handle", "modules": "value",
        "project_path": "design-doc",
    }),
    'multiboard.system.plan': _d('read', {
        "connections": "value", "modules": "value", "project_path": "design-doc",
    }),
    'outjob.activebom.create': _d('write-design', {
        "bom_path": "output-path", "expected_project_sha256": "handle", "project_path": "design-doc",
    }),
    'outjob.apply': _d('write-design', {
        "expected_sha256": "handle", "fault_after": "test-only", "output_path": "output-path", "outputs": "value", "path": "design-doc",
        "project_path": "design-doc", "target_medium": "value",
    }),
    'outjob.attach': _d('write-design', {
        "expected_project_sha256": "handle", "path": "design-doc", "project_path": "design-doc",
    }),
    'outjob.outputs.apply': _d('write-design', {
        "expected_plan_sha256": "handle", "expected_project_sha256": "handle", "expected_sha256": "handle",
        "outputs": "value", "path": "design-doc", "project_path": "design-doc",
    }),
    'outjob.outputs.plan': _d('read', {"outputs": "value", "path": "design-doc", "project_path": "design-doc"}),
    'outjob.compatibility_probe': _d('read', {
        "artifact_path": "output-path", "path": "design-doc", "project_path": "design-doc",
    }),
    'outjob.discover': _d('read', {"generator_names": "value", "project_path": "design-doc"}),
    'outjob.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc", "project_path": "design-doc"}),
    'outjob.run': _d('write-artifact', {
        "open_output": "value", "output_directory": "output-path", "output_kind": "value",
        "output_medium": "value", "overwrite_existing": "value", "path": "design-doc", "pdf_page": "value",
        "project_path": "design-doc", "strict_outputs": "value", "variant_name": "value",
    }),
    'outjob.validate': _d('read', {"artifact_path": "output-path", "path": "design-doc", "project_path": "design-doc"}),
    'pcb.advanced.inspect': _d('read', {
        "artifact_path": "output-path", "differential_constraints": "value", "net_constraints": "value",
        "path": "design-doc", "project_path": "design-doc", "sample_limit": "value",
    }),
    'pcb.assembly_designators.apply': _d('write-design', {
        "designators": "value", "dry_run": "value", "expected_sha256": "handle", "layer_bottom": "value",
        "layer_top": "value", "path": "design-doc", "refit": "value",
    }),
    'pcb.board_setup.inspect': _d('read', {"path": "design-doc"}),
    'pcb.board_shape.apply': _d('write-design', {
        "allow_content_outside_board": "value", "allow_large_board": "value", "expected_native_hash": "handle",
        "path": "design-doc", "segments_nm": "value", "vertices_nm": "value",
    }),
    'pcb.collision.check': _d('read', {
        "artifact_path": "output-path", "include_free_bodies": "value", "max_pairs": "value", "pairs": "value",
        "path": "design-doc", "scope": "value",
    }),
    'pcb.component_links.apply': _d('write-design', {
        "expected_plan_hash": "handle", "expected_sha256": "handle", "fault_after": "test-only", "operations": "value", "path": "design-doc",
    }),
    'pcb.component_links.inspect': _d('read', {
        "artifact_path": "output-path", "include_internal_units": "value", "path": "design-doc",
    }),
    'pcb.component_links.plan': _d('read', {"expected_sha256": "handle", "operations": "value", "path": "design-doc"}),
    'pcb.diff_pairs.apply': _d('write-design', {
        "class_name": "value", "expected_sha256": "handle", "pairs": "value", "path": "design-doc", "patterns": "value",
    }),
    'pcb.diff_pairs.plan': _d('read', {"class_name": "value", "pairs": "value", "path": "design-doc", "patterns": "value"}),
    'pcb.footprints_update.apply': _d('write-design', {
        "designators": "value", "expected_plan_hash": "handle", "expected_sha256": "handle", "library_path": "design-doc",
        "path": "design-doc",
    }),
    'pcb.footprints_update.plan': _d('read', {
        "artifact_path": "output-path", "designators": "value", "expected_sha256": "handle", "library_path": "design-doc",
        "path": "design-doc",
    }),
    'pcb.component_primitives.inspect': _d('read', {
        "artifact_path": "output-path", "designators": "value", "model_output_directory": "output-path",
        "path": "design-doc",
    }),
    'pcb.components.inspect': _d('read', {
        "artifact_path": "output-path", "designators": "value", "path": "design-doc",
    }),
    'pcb.jumpers.apply': _d('write-design', {
        "assignments": "value", "designator": "value", "fault_after": "test-only", "if_hash": "handle",
        "out_dir": "output-path", "path": "design-doc", "set_kind": "value",
    }),
    'pcb.jumpers.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'pcb.components.validate_placement': _d('write-design', {
        "artifact_path": "output-path", "capture_output_directory": "output-path", "designators": "value",
        "drc_report_path": "output-path", "height": "value", "path": "design-doc", "views": "value", "width": "value",
    }),
    'pcb.connectivity.apply': _d('write-design', {
        "expected_plan_hash": "handle", "expected_sha256": "handle", "fault_after": "test-only", "operations": "value", "path": "design-doc",
    }),
    'pcb.connectivity.inspect': _d('read', {
        "artifact_path": "output-path", "include_internal_units": "value", "path": "design-doc",
    }),
    'pcb.connectivity.plan': _d('read', {"expected_sha256": "handle", "operations": "value", "path": "design-doc"}),
    'pcb.convert.apply': _d('write-design', {
        "expected_plan_hash": "handle", "expected_sha256": "handle", "explode_route": "value", "operations": "value", "path": "design-doc"}),
    'pcb.convert.plan': _d('read', {"expected_sha256": "handle", "operations": "value", "path": "design-doc"}),
    'pcb.construction.apply': _d('write-design', {
        "bending_lines": "value", "expected_sha256": "handle", "pad_stacks": "value", "path": "design-doc",
        "polygons": "value", "replace_bending_lines": "value", "repour": "value", "rigid_flex_advanced": "value",
        "via_stacks": "value",
    }),
    'pcb.copper.inspect': _d('read', {
        "artifact_path": "output-path", "designators": "value", "frame": "value", "include": "value",
        "layers": "value", "limit": "value", "max_contour_points": "value", "nets": "value", "path": "design-doc",
        "region_mm": "value", "simplify_mm": "value",
    }),
    'pcb.board_regions.apply': _d('write-design', {"expected_sha256": "handle", "layer_stacks": "value", "path": "design-doc", "regions": "value", "split_lines": "value"}),
    'pcb.board_regions.inspect': _d('read', {"path": "design-doc"}),
    'pcb.embedded_components.inspect': _d('read', {"path": "design-doc"}),
    'pcb.embedded_components.apply': _d('write-design', {"path": "design-doc", "if_hash": "handle", "operations": "value", "fault_after": "test-only"}),
    'pcb.board_regions.plan': _d('read', {"layer_stacks": "value", "path": "design-doc", "regions": "value", "split_lines": "value"}),
    'pcb.counterholes.apply': _d('write-design', {"expected_sha256": "handle", "path": "design-doc", "targets": "value"}),
    'pcb.counterholes.plan': _d('read', {"path": "design-doc", "targets": "value"}),
    'pcb.cutouts.apply': _d('write-design', {
        "allow_locked_components": "value", "allow_replace_owned": "value", "expected_sha256": "handle",
        "path": "design-doc", "plan": "value", "show_designators": "value",
    }),
    'pcb.dfm_fix.apply': _d('write-design', {
        "allow_copper_changes": "value", "expected_plan_sha256": "handle", "expected_sha256": "handle",
        "fixes": "value", "path": "design-doc",
    }),
    'pcb.dfm_fix.plan': _d('read', {"path": "design-doc"}),
    'pcb.drc': _d('write-host', {
        "collision_check": "value", "collision_max_violations": "value", "collision_rule_policy": "value",
        "enable_kinds": "value", "path": "design-doc", "report_path": "output-path",
    }),
    'pcb.drill_pairs.apply': _d('write-design', {
        "allow_replace": "value", "expected_sha256": "handle", "mode": "value", "pairs": "value",
        "path": "design-doc",
    }),
    'pcb.drill_pairs.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    # Without report_path the native compare writes its report to etch's work root (WorkRoot\_eco-reports).
    'pcb.eco.describe': _d('read', {
        "expected_pcb_sha256": "handle", "expected_project_sha256": "handle", "pcb_path": "design-doc",
        "project_path": "design-doc", "report_path": "output-path",
    }),
    'pcb.eco.plan': _d('read', {
        "artifact_path": "output-path", "denied_difference_kinds": "value", "expected_pcb_sha256": "handle",
        "expected_project_sha256": "handle", "pcb_path": "design-doc", "plan_path": "output-path", "policy": "value",
        "project_path": "design-doc", "report_path": "output-path", "selected_difference_ids": "handle",
    }),
    'pcb.eco.preview': _d('read', {
        "expected_pcb_sha256": "handle", "expected_project_sha256": "handle", "pcb_path": "design-doc",
        "project_path": "design-doc", "report_path": "output-path",
    }),
    'pcb.eco_from_schematic': _d('write-design', {
        "approval_path": "output-path", "artifact_path": "output-path", "attribution_ledger_path": "output-path",
        "denied_difference_kinds": "value", "expected_pcb_sha256": "handle", "expected_plan_hash": "handle",
        "expected_project_sha256": "handle", "fault_after": "test-only", "journal_path": "output-path",
        "pcb_path": "design-doc", "plan_now": "value", "plan_path": "output-path", "policy": "value",
        "project_path": "design-doc", "receipt_path": "output-path", "report_path": "output-path",
        "second_report_path": "output-path", "selected_difference_ids": "handle", "show_designators": "value",
    }),
    'pcb.exchange.discover': _d('read', {"probe_paths": "input-path"}),
    'pcb.export': _d('read', {
        "format": "value", "origin": "value", "outjob_path": "design-doc", "output_directory": "output-path",
        "output_kind": "value", "output_medium": "value", "project_path": "design-doc", "units": "value",
        "variant_name": "value",
    }),
    'schematic.export': _d('read', {
        "format": "value", "out_dir": "output-path", "outjob_path": "design-doc", "output_medium": "value",
        "path": "design-doc", "project_path": "design-doc", "variant_name": "value",
    }),
    'pcb.geometry.distance': _d('read', {"full": "value", "method": "value", 
        "first": "value", "path": "design-doc", "rule_check": "value", "second": "value",
    }),
    'pcb.grids.apply': _d('write-design', {
        "component_grid_nm": "value", "custom_grids": "value", "expected_sha256": "handle", "path": "design-doc",
        "remove_custom_grids": "value", "snap_grid_nm": "value", "track_grid_nm": "value", "units": "value",
        "via_grid_nm": "value", "visible_grid_nm": "value",
    }),
    'pcb.grids.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'pcb.holes.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'pcb.via_types.apply': _d('write-design', {
        "assign": "value", "create": "value", "expected_sha256": "handle", "fault_after": "test-only",
        "from_used": "value", "from_used_kind": "value", "path": "design-doc",
    }),
    'pcb.via_types.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'pcb.padvia_links.inspect': _d('read', {"artifact_path": "output-path", "limit": "value", "path": "design-doc"}),
    'library.pvlib.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'library.pvlib.export': _d('write-design', {"source": "input-path", "out_dir": "output-path", "if_hash": "handle", "if_absent": "value", "name": "value"}),
    'pcb.via_types.plan': _d('read', {
        "assign": "value", "create": "value", "from_used": "value", "from_used_kind": "value", "path": "design-doc",
    }),
    'pcb.impedance.apply': _d('write-design', {
        "expected_native_hash": "handle", "fault_after": "test-only", "path": "design-doc", "profiles": "value",
    }),
    'pcb.import': _d('write-design', {
        "command_parameters": "value", "curve_tolerance_nm": "value", "default_line_width_nm": "value",
        "expected_sha256": "handle", "format": "value", "layer_map": "value", "offset_nm": "value", "origin": "value",
        "path": "design-doc", "point_diameter_nm": "value", "source_path": "design-doc", "units": "value",
        "unmapped_layer_policy": "value", "unsupported_entity_policy": "value",
    }),
    'pcb.initialize': _d('write-design', {
        "allow_content_outside_board": "value", "output_path": "output-path", "overwrite": "replace-flag",
        "template_path": "design-doc", "vertices_nm": "value",
    }),
    'pcb.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'pcb.maintenance.run': _d('write-design', {
        "expected_sha256": "handle", "id": "value", "managed_prefix": "value", "nets": "value", "operation": "value",
        "path": "design-doc", "selected_unique_ids": "handle",
    }),
    'pcb.enclosure.apply': _d('write-design', {
        "bodies": "value", "expected_sha256": "handle", "path": "design-doc", "plan_sha256": "handle",
    }),
    'pcb.enclosure.plan': _d('read', {"bodies": "value", "path": "design-doc"}),
    'pcb.mcad.apply': _d('write-design', {
        "cutouts": "value", "expected_sha256": "handle", "height_zones": "value", "holes": "value",
        "keepouts": "value", "outline": "value", "path": "design-doc",
    }),
    'pcb.mcad.export_step': _d('read', {
        "outjob_path": "design-doc", "output_directory": "output-path", "overrides": "value",
        "project_path": "design-doc",
    }),
    'pcb.mcad.inspect': _d('read', {"include_vias": "value", "path": "design-doc"}),
    'pcb.mechanical.validate': _d('read', {
        "artifact_path": "output-path", "path": "design-doc", "report_path": "output-path",
        "require_clearance_rules": "value", "require_height_rules": "value", "require_models": "value",
    }),
    'pcb.movie3d.probe': _d('write-design', {"path": "design-doc", "movie_index": "value", "save": "value"}),
    'pcb.panel.apply': _d('write-design', {
        "expected_project_sha256": "handle", "expected_sha256": "handle", "panel": "value", "path": "output-path",
        "project_path": "design-doc",
    }),
    'pcb.panel.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'pcb.panel.plan': _d('read', {"panel": "value", "path": "output-path", "project_path": "design-doc"}),
    'pcb.planes.apply': _d('write-design', {
        "expected_sha256": "handle", "internal_planes": "value", "managed_prefix": "value", "path": "design-doc",
        "split_planes": "value", "split_region_nets": "value", "teardrops": "value",
    }),
    'pcb.planes.inspect': _d('read', {"artifact_path": "output-path", "managed_prefix": "value", "path": "design-doc"}),
    'pcb.mechanical_layers.apply': _d('write-design', {
        "dry_run": "value", "expected_sha256": "handle", "layers": "value", "pairs": "value", "path": "design-doc",
        "remove_pairs": "value",
    }),
    'pcb.mechanical_layers.inspect': _d('read', {"all": "value", "path": "design-doc"}),
    'pcb.primitives.apply': _d('write-design', {
        "dry_run": "value", "expected_sha256": "handle", "path": "design-doc", "place": "value", "remove": "value",
    }),
    'pcb.primitives.inspect': _d('read', {
        "full": "value", "kinds": "value", "layer": "value", "owned_only": "value", "path": "design-doc",
        "probe_indices": "value", "probe_tolerance_nm": "value", "reference_probe": "value",
    }),
    'pcb.query': _d('read', {"expression": "value", "limit": "value", "path": "design-doc"}),
    'pcb.layout.replicate.plan': _d('read', {"path": "design-doc", "source_room": "value", "target_rooms": "value", "placement": "value", "room_shape": "value", "copper": "value"}),
    'pcb.room.apply': _d('write-design', {
        "allow_locked_components": "value", "allow_replace_owned": "value", "expected_sha256": "handle",
        "path": "design-doc", "plan": "value", "show_designators": "value",
    }),
    'pcb.room.inspect': _d('read', {
        "artifact_path": "output-path", "include_components": "value", "include_geometry": "value",
        "managed_addresses": "value", "managed_prefix": "value", "path": "design-doc",
    }),
    'pcb.room.verify': _d('read', {"artifact_path": "output-path", "path": "design-doc", "plan": "value",
                                   "show_designators": "value"}),
    'pcb.room.plan': _d('read', {
        "artifact_path": "output-path", "component_class": "value", "designators": "value", "empty_class": "value", "layer": "value",
        "layout": "value", "line_nm": "value",
        "margin_mm": "value", "name": "value", "new_component_class": "value", "new_room": "value", "op": "value",
        "region_nm": "value", "rooms": "value", "spacing_mm": "value",
        "path": "design-doc", "room": "value", "shape": "value",
    }),
    'pcb.rooms.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'pcb.routing.constraints.apply': _d('write-design', {
        "batch_check": "value",
        "allow_replace": "value", "expected_sha256": "handle", "path": "design-doc", "remove": "value",
        "rules": "value",
    }),
    'pcb.routing.inspect': _d('read', {
        "artifact_path": "output-path", "differential_constraints": "value", "net_constraints": "value",
        "path": "design-doc", "project_path": "design-doc", "sample_limit": "value",
    }),
    'pcb.routing.interactive.inspect': _d('read', {"all_keys": "value"}),
    'pcb.routing.process.apply': _d('write-design', {
        "allow_drc_delta": "value", "allow_other_copper_changes": "value", "component": "value", "expected_sha256": "handle",
        "id": "value", "managed_prefix": "value", "nets": "value", "operation": "value", "path": "design-doc", "route_id": "value",
    }),
    'pcb.routing.fanout.plan': _d('read', {"components": "value", "nets": "value", "path": "design-doc", "style": "value", "direction": "value", "bga_direction": "value", "via_placement": "value", "pads_without_nets": "value", "outer_two_rows": "value", "escape_routes": "value", "diff_pairs_first": "value", "no_blind_vias": "value"}),
    'pcb.routing.fanout.apply': _d('write-design', {"allow_drc_delta": "value", "allow_other_copper_changes": "value", "components": "value", "expected_sha256": "handle", "id": "value", "managed_prefix": "value", "nets": "value", "path": "design-doc", "style": "value", "direction": "value", "bga_direction": "value", "via_placement": "value", "pads_without_nets": "value", "outer_two_rows": "value", "escape_routes": "value", "diff_pairs_first": "value", "no_blind_vias": "value"}),
    'pcb.routing.topology.apply': _d('write-design', {
        "allow_stale_pour_rows": "value", "drc": "value", "drc_allowed_new": "value", "expected_sha256": "handle", "managed_prefix": "value",
        "path": "design-doc", "reconnect": "value", "remove_unique_ids": "value", "repour": "value", "routes": "value",
    }),
    'pcb.routing.context': _d('read', {"area_mm": "value", "component": "value", "components": "value", "include": "value", "include_pours": "value", "max_rows": "value", "net_class": "value", "nets": "value", "path": "design-doc"}),
    'pcb.routing.paths.check': _d('read', {"ignore_prefix": "value", "include_pours": "value", "max_violations": "value", "path": "design-doc", "primitives": "value"}),
    'pcb.routing.corridors': _d('read', {"from_mm": "value", "include_pours": "value", "layers": "value", "max_bands": "value", "net": "value", "path": "design-doc", "search_mm": "value", "to_mm": "value", "verify": "value", "width_mm": "value"}),
    'pcb.routing.vias.suggest': _d('read', {"count": "value", "directions": "value", "include_pours": "value", "layer": "value", "max_escape_mm": "value", "pads": "value", "path": "design-doc", "step_mm": "value", "tented": "value", "verify": "value", "via": "value", "width_mm": "value"}),
    'pcb.readouts.inspect': _d('read', {"artifact_path": "output-path", "limit": "value", "nets": "value", "path": "design-doc"}),
    'pcb.routing.quality': _d('read', {"area_mm": "value", "include_rules": "value", "max_rows": "value", "net_class": "value", "nets": "value", "pairs": "value", "path": "design-doc"}),
    'pcb.routing.topology.inspect': _d('read', {
        "artifact_path": "output-path", "copper_only": "value", "managed_prefix": "value", "path": "design-doc",
    }),
    'pcb.constraints.inspect': _d('read', {"include_data": "value", "open_schematic_manager": "value", "path": "design-doc", "project_path": "design-doc"}),
    'pcb.constraints.schematic_probe.apply': _d('write-design', {"baseline": "value", "expected_sha256": "handle", "mode": "value", "net": "value", "path": "design-doc", "project": "design-doc"}),
    'pcb.constraints.schematic.plan': _d('read', {"constraints": "value", "path": "design-doc", "project_path": "design-doc"}),
    'pcb.constraints.schematic.apply': _d('write-design', {"baseline": "value", "constraints": "value", "if_hash": "handle", "path": "design-doc", "project_path": "design-doc"}),
    'pcb.constraints.clearance.plan': _d('read', {"minimum_mm": "value", "path": "design-doc", "project_path": "design-doc", "rule_name": "value"}),
    'pcb.constraints.clearance.apply': _d('write-design', {
        "expected_sha256": "handle", "minimum_mm": "value", "path": "design-doc", "project_path": "design-doc", "rule_name": "value",
    }),
    'pcb.constraints.rule.plan': _d('read', {"kind": "value", "op": "value", "path": "design-doc", "project_path": "design-doc", "rule_name": "value", "values": "value"}),
    'pcb.constraints.rule.apply': _d('write-design', {
        "expected_sha256": "handle", "kind": "value", "op": "value", "path": "design-doc", "project_path": "design-doc", "rule_name": "value",
        "values": "value",
    }),
    'pcb.routing.tuning.apply': _d('write-design', {
        "clearance_nm": "value", "drc": "value", "expected_sha256": "handle", "path": "design-doc", "repour": "value",
        "targets": "value",
    }),
    'pcb.routing.tuning.plan': _d('read', {"clearance_nm": "value", "path": "design-doc", "targets": "value"}),
    'pcb.rules.apply': _d('write-design', {
        "batch_check": "value",
        "allow_replace": "value", "expected_sha256": "handle", "path": "design-doc", "remove": "value",
        "rules": "value",
    }),
    'pcb.rules.export': _d('read', {
        "expected_sha256": "handle", "overwrite": "value", "path": "design-doc", "rules_file": "output-path",
    }),
    'pcb.rules.import': _d('write-design', {
        "artifact_path": "output-path", "expected_rule_names": "value", "expected_rules_file_sha256": "handle",
        "expected_sha256": "handle", "mode": "value", "path": "design-doc", "rules_file": "output-path",
    }),
    'pcb.stackup.apply': _d('write-design', {"expected_sha256": "handle", "layers": "value", "path": "design-doc"}),
    'pcb.xsignals.plan': _d('read', {"between_components": "value", "classes": "value", "limit": "value", "path": "design-doc", "xsignals": "value"}),
    'pcb.xsignals.apply': _d('write-design', {"between_components": "value", "classes": "value", "expected_sha256": "handle", "limit": "value", "path": "design-doc", "xsignals": "value"}),
    'pcb.groups.apply': _d('write-design', {"designators": "value", "drc": "value", "expected_sha256": "handle", "path": "design-doc", "plan": "value"}),
    'pcb.groups.derive': _d('read', {
        "artifact_path": "output-path", "connectors": "value", "courtyard_layers": "value", "courtyard_margin_mm": "value",
        "ground_nets": "value", "path": "design-doc", "power_nets": "value",
    }),
    'pcb.components.rotation.apply': _d('write-design', {"drc": "value", "expected_sha256": "handle", "fault_after": "test-only", "path": "design-doc", "plan": "value"}),
    'pcb.components.rotation.plan': _d('read', {"designators": "value", "objective": "value", "path": "design-doc", "selection": "value", "steps": "value"}),
    'pcb.groups.move': _d('write-design', {
        "allow_locked": "value", "delta_nm": "value", "designators": "value", "drc": "value", "expected_sha256": "handle", "path": "design-doc",
    }),
    'pcb.groups.plan': _d('read', {
        "allow_locked": "value", "artifact_path": "output-path", "component_class": "value", "courtyard_layers": "value", "courtyard_margin_mm": "value",
        "gap_mm": "value", "grid_mm": "value", "group_gap_mm": "value", "groups": "value", "path": "design-doc",
        "rectangle_nm": "value", "room": "value",
    }),
    'pcb.placement.plan': _d('read', {
        "artifact_path": "output-path", "connector_edge_offset_mm": "value", "connector_placement": "value",
        "connectors": "value", "courtyard_layers": "value", "courtyard_margin_mm": "value", "designators": "value",
        "gap_mm": "value", "grid_mm": "value", "mode": "value", "path": "design-doc", "rectangle_nm": "value", "room": "value",
        "rotations": "value",
    }),
    'pcb.silkscreen.apply': _d('write-design', {
        "auto": "value", "autoposition_route": "value", "clip": "value", "comment": "value", "components": "value", "designator": "value",
        "designator_visibility": "value", "expected_sha256": "handle", "path": "design-doc", "placements": "value",
    }),
    'pcb.silkscreen.plan': _d('read', {
        "auto": "value", "clip": "value", "comment": "value", "components": "value", "designator": "value",
        "designator_visibility": "value", "path": "design-doc", "placements": "value",
    }),
    'pcb.stitching.apply': _d('write-design', {
        "expected_sha256": "handle", "fill_route": "value", "path": "design-doc", "stitching": "value",
    }),
    'pcb.stitching.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'pcb.stitching.plan': _d('read', {"path": "design-doc", "stitching": "value"}),
    'pcb.unroute.plan': _d('read', {"full": "value", "path": "design-doc", "scope": "value"}),
    'pcb.unroute.apply': _d('write-design', {
        "drc": "value", "expected_selection_sha256": "value", "expected_sha256": "handle", "full": "value", "path": "design-doc", "scope": "value",
    }),
    'pcb.via_fence.plan': _d('read', {"full": "value", "generators": "value", "managed_prefix": "value", "path": "design-doc"}),
    'pcb.via_fence.apply': _d('write-design', {
        "drc": "value", "drc_allowed_new": "value", "expected_sha256": "handle", "generators": "value", "managed_prefix": "value",
        "path": "design-doc", "repour": "value", "strict": "value",
    }),
    'pcb.pads.unused.plan': _d('read', {
        "full": "value", "include_outer": "value", "mode": "value", "nets": "value", "objects": "value", "path": "design-doc",
    }),
    'pcb.pads.unused.apply': _d('write-design', {
        "drc": "value", "expected_selection_sha256": "value", "expected_sha256": "handle", "full": "value", "include_outer": "value",
        "mode": "value", "nets": "value", "objects": "value", "path": "design-doc",
    }),
    'pcb.teardrops.apply': _d('write-design', {
        "allow_stale_pour_rows": "value", "drc": "value", "expected_sha256": "handle", "managed_prefix": "value", "path": "design-doc",
        "repour": "value", "teardrops": "value",
    }),
    'pcb.teardrops.inspect': _d('read', {
        "artifact_path": "output-path", "managed_prefix": "value", "path": "design-doc",
    }),
    'pcb.testpoints.allocate': _d('write-design', {
        "allow_component_pads": "value", "assembly": "value", "expected_sha256": "handle",
        "minimum_diameter_nm": "value", "net_names": "value", "path": "design-doc", "side": "value",
    }),
    'pcb.testpoints.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'pcb.testpoints.release': _d('write-design', {
        "expected_sha256": "handle", "path": "design-doc", "testpoints": "value",
    }),
    'pcb.testpoints.validate': _d('read', {
        "artifact_path": "output-path", "assembly": "value", "drc_report_path": "output-path",
        "minimum_diameter_nm": "value", "net_names": "value", "path": "design-doc", "require_style_rule": "value",
        "require_usage_rule": "value",
    }),
    'pcb.unions.create': _d('write-design', {
        "expected_sha256": "handle", "path": "design-doc", "stable_ids": "value", "union_index": "value",
    }),
    'pcb.unions.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'plan.approve': _d('approve', {
        "plan_id": "handle",
        "approval_path": "output-path", "artifact_path": "output-path", "assertion_path": "output-path",
        "directive_ref": "value", "plan_path": "output-path", "review_path": "output-path", "test_operator": "test-only",
        "tier": "value",
    }, restricted='approve'),
    'plan.attribution.query': _d('read', {"artifact_path": "output-path", "receipt_path": "output-path"}),
    'plan.reject': _d('approve', {
        "plan_id": "handle",
        "artifact_path": "output-path", "channel": "value", "directive_ref": "value", "plan_path": "output-path",
        "principal": "value", "reason": "value", "rejection_path": "output-path", "review_path": "output-path",
    }, restricted='reject'),
    'plan.review': _d('read', {
        "plan_id": "handle",
        "artifact_path": "output-path", "plan_path": "input-path", "review_path": "output-path",
    }),
    'project.compile': _d('read', {
        "artifact_path": "output-path", "include_connectivity": "value", "include_harness_definitions": "value",
        "load_mode": "value", "max_diagnostics": "value", "page_limit": "value", "page_offset": "value",
        "project_path": "design-doc", "require_nonvacuous": "value",
    }),
    'project.compile.explain': _d('read', {
        "artifact_path": "output-path", "previous_snapshot_path": "input-path", "project_path": "design-doc",
        "verify_full": "value",
    }),
    'project.compile_diagnostics': _d('read', {
        "artifact_path": "output-path", "include_connectivity": "value", "include_harness_definitions": "value",
        "load_mode": "value", "max_diagnostics": "value", "page_limit": "value", "page_offset": "value",
        "project_path": "design-doc", "require_nonvacuous": "value",
    }),
    'project.compile_incremental': _d('read', {
        "artifact_path": "output-path", "previous_snapshot_path": "input-path", "project_path": "design-doc",
        "verify_full": "value",
    }),
    'project.convergence.apply': _d('write-design', {
        "approval_path": "output-path", "artifact_path": "output-path", "attribution_ledger_path": "output-path",
        "expected_plan_hash": "handle", "fault_before_member": "test-only", "plan_path": "output-path",
        "receipt_path": "output-path", "request_path": "output-path", "rollback_on_failure": "value",
    }, restricted='convergence apply'),
    'project.convergence.plan': _d('read', {
        "artifact_path": "output-path", "plan_path": "output-path", "receipt_path": "output-path",
        "request_path": "input-path",
    }),
    'project.documents.add': _d('write-design', {
        "expected_project_sha256": "handle", "paths": "design-doc", "project_path": "design-doc",
    }),
    'project.import': _d('write-design', {
        "format": "value", "output_directory": "output-path", "project_name": "value", "source_paths": "design-doc",
    }),
    'project.inspect': _d('read', {}),
    'project.constraint_manager.migrate': _d('write-design', {
        "confirm_migration": "restricted-flag", "expected_sha256": "handle", "path": "design-doc",
        "project_path": "design-doc", "scope": "value",
    }),
    'project.options.apply': _d('write-design', {
        "approval_path": "output-path", "artifact_path": "output-path", "attribution_ledger_path": "output-path",
        "desired_path": "output-path", "expected_plan_hash": "handle", "fault_after": "test-only",
        "journal_path": "output-path", "plan_path": "output-path", "project_path": "design-doc",
        "receipt_path": "output-path",
    }),
    'project.options.plan': _d('read', {
        "artifact_path": "output-path", "desired_path": "input-path", "plan_path": "output-path",
        "project_path": "design-doc",
    }),
    'project.options.pull': _d('read', {"artifact_path": "output-path", "project_path": "design-doc"}),
    'project.parameters.apply': _d('write-design', {
        "expected_sha256": "handle", "project_path": "design-doc", "remove": "value", "variables": "value",
    }),
    'project.parameters.inspect': _d('read', {"artifact_path": "output-path", "project_path": "design-doc"}),
    'project.review': _d('read', {
        "artifact_store_directory": "output-path", "baseline_ms": "value", "baseline_receipt_hash": "handle",
        "design_report_path": "output-path", "drc_report_path": "output-path", "expected_document_count": "value",
        "force": "value", "height": "value", "pcb_path": "design-doc", "performance_classification": "value",
        "project_path": "design-doc", "report_path": "output-path", "retain_document_path": "design-doc",
        "review_html_path": "output-path", "review_queue_path": "output-path",
        "semantic_artifact_path": "output-path", "sync_artifact_path": "output-path",
        "sync_report_path": "output-path", "views": "value", "visual_directory": "output-path",
        "visual_manifest_path": "output-path", "width": "value",
    }),
    'project.save_probe': _d('write-design', {"project_path": "design-doc", "routes": "value"}),
    'project.scaffold.apply': _d('write-design', {
        "desired": "value", "desired_path": "output-path", "destination": "output-path",
        "expected_desired_hash": "handle", "policy": "value",
    }),
    'project.scaffold.plan': _d('read', {
        "desired": "value", "desired_path": "input-path", "destination": "output-path", "observed": "value",
        "policy": "value",
    }),
    'project.documents.compare': _d('read', {
        "detail": "value", "first_path": "design-doc", "first_project_path": "design-doc", "max_rows": "value",
        "mode": "value", "report_path": "output-path", "second_path": "design-doc", "second_project_path": "design-doc",
    }),
    'project.semantic_diff': _d('read', {
        "after_path": "input-path", "artifact_path": "output-path", "before_path": "input-path",
    }),
    'project.snapshot': _d('read', {"artifact_path": "output-path", "compile": "value", "project_path": "design-doc"}),
    'project.package.apply': _d('write-artifact', {
        "archive_path": "output-path", "engine": "value", "library_paths": "design-doc",
        "outputs_directory": "design-doc", "project_path": "design-doc",
    }),
    'project.package.unpack': _d('write-artifact', {
        "archive_path": "design-doc", "destination": "output-path",
    }),
    'release.run': _d('write-artifact', {
        "artifact_path": "output-path", "document_paths": "design-doc", "expected_paths": "design-doc",
        "expected_products": "value", "library_paths": "design-doc", "output_directory": "output-path",
        "output_kind": "value", "output_medium": "value", "path": "design-doc", "plan_hash": "handle",
        "project_path": "design-doc", "run_id": "handle", "variant_name": "value",
    }),
    'render.document': _d('read', {
        "camera": "value", "drc": "value", "force": "value", "height": "value", "highlight": "value", "layers": "value",
        "output_directory": "output-path", "path": "design-doc", "pcb_region_frame": "value",
        "pcb_region_nm": "value", "projection": "value", "resource_id": "handle", "resource_sha256": "handle", "resource_type": "value",
        "sch_region_mils": "value", "selected_unique_ids": "handle", "views": "value", "width": "value",
    }),
    'render.library': _d('read', {
        "camera_distance": "value", "camera_fov_deg": "value", "components": "value", "force": "value", "formats": "value", "height": "value", "layers": "value",
        "output_directory": "output-path", "path": "design-doc", "projection": "value", "views": "value", "width": "value",
    }),
    'render.schdoc.vector.probe': _d('read', {}),
    'sch.query': _d('read', {"expression": "value", "limit": "value", "path": "design-doc"}),
    'schema.inspect': _d('read', {"path": "design-doc"}),
    'schema.migration.apply': _d('write-design', {
        "compatibility_path": "output-path", "destination_path": "output-path",
        "expected_compatibility_hash": "handle", "expected_destination_sha256": "handle",
        "expected_plan_hash": "handle", "expected_receipt_sha256": "handle", "expected_source_sha256": "handle",
        "fault_after_write": "test-only", "plan_path": "output-path", "receipt_path": "output-path",
        "source_path": "design-doc",
    }),
    'schema.migration.compatibility': _d('read', {
        "expected_output_sha256": "handle", "output_path": "output-path", "plan_path": "input-path",
        "source_path": "design-doc",
    }),
    'schema.migration.preview': _d('read', {
        "expected_plan_output_sha256": "handle", "plan_path": "output-path", "source_path": "design-doc",
        "target_version": "value",
    }),
    'schema.migration.rollback': _d('write-design', {
        "expected_destination_sha256": "handle", "expected_receipt_hash": "handle",
        "expected_rollback_receipt_sha256": "handle", "receipt_path": "output-path",
        "rollback_receipt_path": "output-path",
    }),
    'schematic.apply': _d('write-design', {
        "allow_delete": "value", "compare": "value", "expected_sha256": "handle", "if_hash": "handle", "operations": "value",
        "path": "design-doc",
    }),
    'schematic.block.apply': _d('write-design', {
        "allow_delete": "value", "allow_update": "value", "delete_stable_ids": "handle", "expected_sha256": "handle", "fault_after": "test-only",
        "instances": "value", "path": "design-doc",
    }),
    'schematic.block.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'schematic.unions.apply': _d('write-design', {
        "break_indexes": "value", "create": "value", "expected_sha256": "handle", "fault_after": "test-only",
        "if_hash": "handle", "path": "design-doc",
    }),
    'schematic.unions.inspect': _d('read', {"all_objects": "value", "artifact_path": "output-path", "path": "design-doc"}),
    'schematic.unions.plan': _d('read', {"break_indexes": "value", "create": "value", "path": "design-doc"}),
    'schematic.block.plan': _d('read', {"allow_update": "value", "delete_stable_ids": "value", "instances": "value",
                                        "path": "design-doc"}),
    'schematic.block.from_sheet': _d('read', {"at_nm": "value", "child_path": "design-doc", "mode": "value", "name": "value",
                                              "stable_id": "value"}),
    'schematic.block.sheet_from_symbol.plan': _d('read', {"expected_sha256": "handle", "path": "design-doc",
                                                          "project_path": "design-doc", "stable_id": "value"}),
    'schematic.block.sheet_from_symbol.apply': _d('write-design', {"expected_sha256": "handle", "path": "design-doc",
                                                                   "project_path": "design-doc", "stable_id": "value"}),
    'schematic.block.sync.plan': _d('read', {"direction": "value", "expected_child_sha256": "handle", "expected_sha256": "handle",
                                             "io_from": "value", "path": "design-doc", "renames": "value", "stable_id": "value"}),
    'schematic.block.sync.apply': _d('write-design', {"direction": "value", "expected_child_sha256": "handle", "expected_sha256": "handle",
                                                      "io_from": "value", "path": "design-doc", "renames": "value", "stable_id": "value"}),
    'schematic.channels.apply': _d('write-design', {
        "desired": "value", "expected_plan_hash": "handle", "project_path": "design-doc",
    }),
    'schematic.channels.inspect': _d('read', {"artifact_path": "output-path", "project_path": "design-doc"}),
    'schematic.channels.plan': _d('read', {"artifact_path": "output-path", "desired": "value", "project_path": "design-doc"}),
    'schematic.check': _d('write-host', {
        "artifact_path": "output-path", "capture_directory": "output-path", "close_project_after": "write-flag",
        "contract_path": "input-path", "index_path": "input-path", "path": "design-doc", "report_path": "output-path",
        "retain_documents_after": "value",
    }),
    'schematic.component_links.apply': _d('write-design', {
        "expected_plan_hash": "handle", "expected_sha256": "handle", "operations": "value", "path": "design-doc",
    }),
    'schematic.component_links.inspect': _d('read', {"artifact_path": "output-path", "path": "design-doc"}),
    'schematic.component_links.plan': _d('read', {
        "expected_sha256": "handle", "operations": "value", "path": "design-doc",
    }),
    'schematic.pin_swap_groups.apply': _d('write-design', {
        "expected_sha256": "handle", "fault_after": "test-only", "operations": "value", "path": "design-doc",
    }),
    'schematic.pin_swap_groups.inspect': _d('read', {"path": "design-doc", "stable_ids": "value"}),
    'schematic.coords.round.plan': _d('read', {"grid": "value", "path": "design-doc"}),
    'schematic.coords.round.apply': _d('write-design', {
        "fault_after": "test-only", "grid": "value", "if_hash": "handle", "out_dir": "output-path", "path": "design-doc",
    }),
    'schematic.junctions.cross.plan': _d('read', {"path": "design-doc"}),
    'schematic.junctions.cross.apply': _d('write-design', {
        "fault_after": "test-only", "grid": "value", "if_hash": "handle", "mode": "value", "out_dir": "output-path", "path": "design-doc",
    }),
    'schematic.library.make': _d('write-design', {"output_path": "output-path", "path": "design-doc"}),
    'pcb.reannotate.apply': _d('write-design', {
        "expected_plan_hash": "handle", "fault_after": "test-only", "order": "value", "path": "design-doc", "project_path": "design-doc",
        "start_index": "value",
    }),
    'pcb.reannotate.plan': _d('read', {
        "artifact_path": "output-path", "order": "value", "path": "design-doc", "project_path": "design-doc",
        "start_index": "value",
    }),
    'schematic.annotate.apply': _d('write-design', {
        "expected_plan_hash": "handle", "fault_after": "test-only", "mode": "value", "order": "value", "paths": "design-doc", "project_path": "design-doc",
        "renumber": "value", "start_index": "value",
    }),
    'schematic.annotate.plan': _d('read', {
        "artifact_path": "output-path", "mode": "value", "order": "value", "paths": "design-doc", "project_path": "design-doc",
        "renumber": "value", "start_index": "value",
    }),
    'schematic.parts_update.apply': _d('write-design', {
        "designators": "value", "expected_plan_hash": "handle", "expected_sha256": "handle", "keep_parameters": "value",
        "library_path": "design-doc", "path": "design-doc",
    }),
    'schematic.parts_update.plan': _d('read', {
        "artifact_path": "output-path", "designators": "value", "expected_sha256": "handle", "keep_parameters": "value",
        "library_path": "design-doc", "path": "design-doc",
    }),
    'schematic.connectivity.inspect': _d('read', {
        "artifact_path": "output-path", "compile": "value", "project_path": "design-doc",
    }),
    'fpga.pins.compare': _d('read', {
        "artifact_path": "output-path", "compile": "value", "constraint_path": "input-path", "designator": "value",
        "format": "value", "net_map": "value", "project_path": "design-doc",
    }),
    'schematic.document.set-sheet': _d('write-design', {
        "custom_height_nm": "value", "custom_width_nm": "value", "expected_sha256": "handle", "fault_after": "test-only", "orientation": "value",
        "path": "design-doc", "style": "value", "use_custom": "value",
    }),
    'schematic.port_refs.apply': _d('write-design', {"expected_sheets_sha256": "handle", "mode": "value", "project_path": "design-doc"}),
    'schematic.port_refs.inspect': _d('read', {"project_path": "design-doc"}),
    'schematic.sheets.apply': _d('write-design', {"document_number": "value", "expected_sheets_sha256": "handle", "fault_after": "test-only", "order": "value", "parameters": "value", "project_path": "design-doc", "sheet_order": "value", "template_mode": "value", "template_path": "design-doc"}),
    'schematic.sheets.inspect': _d('read', {"document_number": "value", "order": "value", "parameters": "value", "project_path": "design-doc", "sheet_order": "value", "template_mode": "value", "template_path": "design-doc"}),
    'schematic.inspect': _d('read', {
        "artifact_path": "output-path", "include_native_parameters": "value", "include_primitives": "value",
        "max_primitives": "value", "page_limit": "value", "page_offset": "value", "path": "design-doc",
    }),
    'schematic.pin.terminal.dm.hunt': _d('read', {"project_path": "design-doc"}),
    'schematic.pin.terminal.hunt': _d('read', {"path": "design-doc", "project_path": "design-doc"}),
    'schematic.pin.terminal.svg.hunt': _d('read', {"artifact_directory": "output-path", "project_path": "design-doc"}),
    'schematic.plan': _d('read', {
        "allow_delete": "value", "compare": "value", "expected_sha256": "handle", "if_hash": "handle", "operations": "value",
        "path": "design-doc",
    }),
    'schematic.project.refresh': _d('write-host', {
        "artifact_path": "output-path", "bundle_directory": "output-path", "capture_directory": "output-path",
        "force_refresh": "value", "index_path": "input-path", "path": "design-doc", "require_complete": "value",
        "retain_documents_through_capture": "value",
    }),
    'schematic.refresh': _d('write-host', {
        "artifact_path": "output-path", "bundle_path": "output-path", "capture": "value",
        "capture_directory": "output-path", "force_refresh": "value", "path": "design-doc",
        "require_complete": "value",
    }),
    'schematic.sheet_book.accept': _d('approve', {
        "expected_state_sha256": "handle", "pages": "value", "project": "value", "project_path": "design-doc",
        "state_path": "output-path", "target_path": "design-doc",
    }, restricted='sheet-book-accept'),
    'schematic.sheet_book.apply': _d('write-design', {
        "allowed_compile_warnings": "options", "expected_plan_hash": "handle", "fault_after_page": "test-only", "library_hashes_path": "output-path",
        "library_key": "handle", "library_path": "design-doc", "plan_artifact_path": "output-path",
        "plan_path": "output-path", "project_path": "design-doc", "receipt_path": "output-path",
        "schlib_bundle_path": "output-path", "state_path": "output-path", "target_path": "design-doc",
        "template_path": "design-doc",
    }),
    'schematic.sheet_book.plan': _d('read', {
        "emit_change_set": "value",
        "library_hashes_path": "input-path", "library_key": "handle", "library_path": "design-doc",
        "plan_artifact_path": "output-path", "plan_path": "input-path", "project_path": "design-doc",
        "schlib_bundle_path": "output-path", "state_path": "input-path", "target_path": "design-doc",
        "template_path": "design-doc",
    }),
    'schematic.sheet_plan.apply': _d('write-design', {
        "approval_path": "output-path", "artifact_path": "output-path", "attribution_ledger_path": "output-path",
        "capture_directory": "output-path", "expected_plan_hash": "handle", "library_hashes_path": "output-path",
        "library_key": "handle", "library_path": "design-doc", "netlist_path": "output-path",
        "operator_approval": "value", "plan_artifact_path": "output-path", "plan_path": "output-path",
        "project_path": "design-doc", "receipt_path": "output-path", "schlib_bundle_path": "output-path",
        "state_path": "output-path", "target_path": "design-doc", "template_path": "design-doc",
    }),
    'schematic.sheet_plan.plan': _d('read', {
        "emit_change_set": "value",
        "artifact_path": "output-path", "library_hashes_path": "input-path", "library_key": "handle",
        "library_path": "design-doc", "plan_artifact_path": "output-path", "plan_path": "input-path",
        "project_path": "design-doc", "schlib_bundle_path": "output-path", "state_path": "input-path",
        "target_path": "design-doc", "template_path": "design-doc",
    }),
    'schematic.sheet_plan.pull': _d('read', {
        "artifact_path": "output-path", "output_path": "output-path", "state_path": "input-path",
        "target_path": "design-doc",
    }),
    'schematic.sheet_plan.validate': _d('read', {
        "artifact_path": "output-path", "library_hashes_path": "input-path", "library_key": "handle",
        "plan_path": "input-path", "schlib_bundle_path": "output-path",
    }),
    'schematic.state.plan': _d('read', {
        "artifact_path": "output-path", "desired_bundle_path": "output-path", "observed_bundle_path": "output-path",
        "path": "design-doc", "plan_path": "output-path",
    }),
    'schematic.topology.inspect': _d('read', {
        "artifact_path": "output-path", "compile": "value", "project_path": "design-doc",
    }),
    'settings.apply': _d('write-host', {"plan": "value", "approval_path": "output-path", "attribution_ledger_path": "output-path", "allow_other_altium": "value", "accept_restart": "value"}),
    'settings.export': _d('read', {"sections": "value"}),
    'settings.import': _d('read', {"profile": "value", "profile_id": "handle"}),
    'settings.inspect': _d('read', {"sections": "value", "keys": "value"}),
    'settings.plan': _d('read', {"changes": "value"}),
    'settings.restore': _d('write-host', {"receipt_id": "handle", "allow_other_altium": "value", "accept_restart": "value"}),
    'si_pi.carriers.capture': _d('write-artifact', {
        "artifact_path": "output-path", "carriers": "value", "expected_outjob_sha256": "handle",
        "expected_pcb_manifest_hash": "handle", "expected_pcb_sha256": "handle", "expected_project_sha256": "handle",
        "outjob_path": "design-doc", "output_directory": "output-path", "pcb_bundle_directory": "output-path",
        "pcb_path": "design-doc", "policy_hash": "handle", "project_path": "design-doc",
        "receipt_path": "output-path", "variant_name": "value",
    }),
    'state.moves.capabilities': _d('read', {}),
    'state.moves.commit': _d('write-design', {
        "output_path": "output-path", "plan_path": "output-path", "state_path": "output-path",
        "verification_path": "output-path",
    }),
    'state.moves.plan': _d('read', {
        "desired_catalog_path": "input-path", "moves_path": "input-path", "observed_catalog_path": "input-path",
        "output_path": "output-path",
    }),
    'state.moves.verify': _d('read', {
        "observed_after_path": "input-path", "output_path": "output-path", "plan_path": "input-path",
    }),
    'symbol.placement.apply': _d('write-design', {
        "desired": "value", "desired_path": "output-path", "expected_desired_hash": "handle",
        "expected_library_hash": "handle", "library_path": "design-doc", "placement": "value",
        "placement_path": "output-path", "project_path": "design-doc",
    }),
    'symbol.placement.plan': _d('read', {
        "catalog": "value", "desired": "value", "desired_path": "input-path", "library_path": "design-doc",
        "observed": "value",
    }),
    'sync.document.contract': _d('read', {"path": "design-doc"}),
    'sync.mutation_guard.probe': _d('write-design', {"path": "design-doc"}),
    'sync.self_write_guard.probe': _d('read', {"path": "design-doc"}),
    'system.fault_canary': _d('write-host', {}, restricted='owner-approved'),
    'system.messages_canary': _d('write-host', {"count": "value"}),
    'system.native_bindings.status': _d('read', {"artifact_path": "output-path", "discover": "value", "operations": "value"}),
    'system.occ_probe': _d('read', {
        "artifact_path": "output-path", "probe": "value", "scratch_directory": "output-path",
        "step_path": "input-path",
    }),
    'system.ping': _d('read', {}),
    'system.process_policy.inspect': _d('read', {
        "artifact_path": "output-path", "probe_action": "value", "probe_compile_stage": "value",
        "probe_pin_frame": "value", "probe_process": "value", "probe_storage_key": "handle",
    }),
    'system.server_commands': _d('read', {"server_name": "value"}),
    'system.servers': _d('read', {"names": "value"}),
    'system.upgrade_gate.accept_canary': _d('approve', {"receipt": "output-path"}, restricted='accept-canary'),
    'system.upgrade_gate.fingerprint': _d('read', {"artifact_path": "output-path"}),
    'system.upgrade_gate.run': _d('write-host', {
        "artifact_path": "output-path", "baseline_path": "design-doc", "behavioral_receipt_path": "output-path",
        "fixture_path": "design-doc", "pcb_path": "design-doc", "pcblib_path": "design-doc",
        "project_path": "design-doc", "schlib_path": "design-doc",
    }, restricted='owner-approved'),
    'system.upgrade_gate.status': _d('read', {}),
    'system.worker.reload': _d('write-host', {}),
    'system.worker.status': _d('read', {}),
    'variant.apply': _d('write-design', {
        "allow_replace": "value", "expected_sha256": "handle", "project_path": "design-doc", "variants": "value",
    }),
    'variant.inspect': _d('read', {"project_path": "design-doc"}),
    'vcs.commit': _d('write-design', {
        "files": "design-doc", "message": "value", "project_path": "design-doc", "stage": "value",
    }),
    'vcs.initialize': _d('write-design', {
        "files": "design-doc", "initial_commit_message": "value", "project_path": "design-doc",
        "repository_path": "design-doc",
    }),
    'vcs.inspect': _d('read', {"artifact_path": "output-path", "files": "design-doc", "project_path": "design-doc"}),
    'vcs.push': _d('write-host', {"project_path": "design-doc"}),
    'vcs.refs.apply': _d('write-host', {
        "expected_plan_hash": "handle", "message": "value", "name": "value", "operation": "value",
        "project_path": "design-doc", "remote": "value", "start_point": "value", "target": "value",
    }),
    'vcs.refs.plan': _d('read', {
        "message": "value", "name": "value", "operation": "value", "project_path": "design-doc", "remote": "value",
        "start_point": "value", "target": "value",
    }),
    'vcs.revert': _d('write-design', {"files": "design-doc", "project_path": "design-doc"}),
    'vcs.stage': _d('write-design', {"comment": "value", "files": "design-doc", "project_path": "design-doc"}),
    'vcs.update': _d('write-design', {"files": "design-doc", "project_path": "design-doc", "recurse": "value"}),
    'visual.inspect': _d('read', {
        "components": "value", "force": "value", "height": "value", "layers": "value", "manifest_path": "output-path",
        "output_directory": "output-path", "path": "design-doc", "resource_id": "handle", "resource_sha256": "handle",
        "resource_type": "value", "selected_unique_ids": "handle", "semantic_artifact_path": "output-path",
        "symbols": "value", "target_label": "value", "views": "value", "width": "value",
    }),
    'work.backups.run': _d('destructive', {"path": "design-doc", "keep": "value", "delete": "value", "protect": "value"},
                            restricted='clean'),
    'work.inventory': _d('read', {}),
    'work.remove': _d('destructive', {"paths": "design-doc"}, restricted='clean'),
    'workspace.close_document': _d('write-host', {"path": "design-doc"}),
    'workspace.close_documents': _d('write-host', {
        "force_modified": "value", "include_focused_document": "value", "include_loaded_project_documents": "value",
        "paths": "design-doc",
    }),
    'workspace.close_project': _d('write-host', {"project_path": "design-doc", "project_handle": "handle"}),
    'workspace.inspect': _d('read', {}),
    'workspace.messages': _d('read', {
        "artifact_path": "output-path", "document": "value", "errors_only": "value", "message_class": "value",
        "page_limit": "value", "page_offset": "value", "severity": "value", "text_contains": "value",
    }),
    'workspace.messages.clear': _d('write-host', {}),
    'workspace.open_project': _d('write-host', {"compile": "value", "project_path": "design-doc"}),
    'workspace.project_group.import': _d('write-host', {"path": "design-doc"}),
    'workspace.project_group.export': _d('write-design', {"if_hash": "handle", "out_path": "design-doc"}),
    'workspace.save_manually_edited_sheet': _d('write-design', {
        "expected_disk_sha256": "handle", "path": "design-doc",
    }),
    'workspace.show_document': _d('write-host', {"kind": "value", "path": "design-doc"}),
}


#: Client verbs reachable through etch_exec, keyed by verb (argparse dests).
_UPGRADE_FLAGS = {"all": "value", "family": "value", "manual": "value", "reason": "value", "record": "value",
                  "revoke": "value", "yes": "value"}

VERBS: dict[str, dict] = {
    'status': _d('read', {"cached_only": "value", "input": {"role": "embedded-paths", "pointers": [["/resources/*/native_path", "cwd"], ["/resources/*/mirror_path", "cwd"], ["/resources/*/freshness_path", "cwd"], ["/resources/*/plan_path", "cwd"], ["/resources/*/last_apply_path", "cwd"], ["/resources/*/last_approval_path", "cwd"], ["/sync/*/artifact_path", "cwd"], ["/caches/*/status_path", "cwd"], ["/calibrations/*/status_path", "cwd"]]}, "output": "output-path"}),
    'log': _d('read', {"limit": "value", "since": "value"}),
    'drift': _d('read', {"cached_only": "value", "input": {"role": "embedded-paths", "pointers": [["/resources/*/native_path", "cwd"], ["/resources/*/mirror_path", "cwd"], ["/resources/*/freshness_path", "cwd"], ["/resources/*/plan_path", "cwd"], ["/resources/*/last_apply_path", "cwd"], ["/resources/*/last_approval_path", "cwd"], ["/sync/*/artifact_path", "cwd"], ["/caches/*/status_path", "cwd"], ["/calibrations/*/status_path", "cwd"]]}, "output": "output-path"}),
    'doctor': _d('read', {}),
    'pull': _d('write-design', {
        "background": "value", "bundle": "output-path", "no_recycle": "value", "options": "options",
        "options_file": "options", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"}, "path": "input-path",
        "scope": "value", "select": "value", "only": "output-path", "members": "value", "grid_nm": "value", "full": "value",
        "reply_inline": "value",
    }),
    'fetch': _d('write-design', {"overwrite_local": "value", "path": "input-path"}),
    'new': _d('write-design', {"overwrite": "replace-flag", "path": "output-path", "template": "design-doc"},
              reaches=[["library.initialize"]]),
    'apply': _d('write-design', {"plan_id": "handle", "strict": "value", 
        "assets": "input-path",
        "desired": {"role": "input-path", "pointers": [["/assets/*/path", "param:assets", "no-design"]]}, "desired_positional": {"role": "input-path", "pointers": [["/assets/*/path", "param:assets", "no-design"]]},
        "dry_run": "value", "full": "value",
        "no_restamp": "value", "options": "options", "options_file": "options", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"},
        "path": "input-path", "release": "value", "require_risk_approval": "value",
    }, risk_rows=True),
    'sync': _d('write-design', {
        "allow_project_changes": "value", "apply_eco": "value", "drc": "value", "out": "output-path",
        "outputs": "value", "project": "input-path",
    }),
    'check': _d('read', {
        "drc": "write-flag", "full": "value", "limit": "value", "path": "input-path", "pcb": "value",
    }, reaches=[["pcb.drc", "if:drc"]]),
    'evidence check': _d('read', {
        "contract": "input-path", "design": "value", "drc": "value", "index": "input-path",
        "options": "options", "options_file": "options", "path": "input-path",
        "previous": "input-path", "report": {"role": "output-path", "pointers": [["/project_path", "cwd", "if:verify_native"], ["/pcb_path", "cwd", "if:verify_native"], ["/child_pcb_bundles/*/path", "cwd", "if:verify_bundles"]]}, "verify": "value", "verify_bundles": "value",
        "verify_native": "value",
    }, reaches=[["design.check", "writes", "if:design", "unless:verify"],
                ["schematic.check", "unless:design", "unless:verify"]]),
    'render': _d('write-artifact', {
        "all_sheets": "value", "force": "value", "layers": "value", "margin_nm": "value", "net": "value",
        "only": "value", "options": "options", "options_file": "options", "output_directory": "output-path",
        "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"}, "part": "value", "path": "input-path", "pdf": "value", "region": "value",
        "region_absolute": "value", "release": "value", "size": "value", "strict": "value",
        "drc": "value", "violation": "value", "projection": "value", "camera_distance": "value", "camera_fov": "value",
        "highlight_part": "value", "net_class": "value", "component_class": "value", "query": "value", "highlight_mode": "value",
        "views": "value",
    }, artifact='output_directory', opens_host_project=('path',)),
    'eco': _d('write-design', {
        "apply": "value", "deny_kind": "value", "expected_plan_hash": "handle", "limit": "value", "only": "value", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"},
        "pcb": "value", "project": "input-path", "to": "value",
    }),
    'diff': _d('read', {
        "after": "value", "against": "input-path", "allow_partial": "value", "before": "value", "limit": "value",
        "project": "input-path", "review": "output-path", "review_size": "value",
    }),
    'export': _d('read', {
        "no_cache": "value", "out": "output-path", "project": "input-path", "sections": "value",
        "snapshot_handle": "value",
    }),
    'view': _d('read', {
        "fitted_only": "value", "kind": "value", "net_glob": "value", "no_cache": "value",
        "operands": "input-path", "part_glob": "value", "sheet": "value", "snapshot_handle": "value",
        "view_format": "value", "within_nm": "value",
    }),
    'board pull': _d('write-design', {
        "file": "output-path", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"}, "pcb": "value", "project": "input-path",
    }),
    'board apply': _d('write-design', {
        "dry_run": "value", "expected_plan_hash": "handle", "file": "input-path", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"}, "pcb": "value", "project": "input-path",
    }),
    'board place': _d('write-design', {
        "dry_run": "value", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"}, "pcb": "value",
        "placement": "input-path", "pours": "input-path", "project": "input-path", "rooms": "input-path",
    }),
    'mcad export': _d('write-design', {
        "no_step": "value", "out": "output-path", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"}, "pcb": "value", "project": "input-path",
        "vias": "value",
    }),
    'mcad import': _d('write-design', {
        "dry_run": "value", "exchange": "input-path", "only": "value", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"}, "pcb": "value",
        "project": "input-path",
    }),
    'state restore': _d('write-design', {
        "discard": "value", "pcb": "value", "project": "input-path", "snapshot": "input-path",
        "status": "value", "yes": "value",
    }),
    'sheets plan': _d('write-design', {
        "allow_warning": "value", "items": "input-path", "library": "input-path", "library_hashes": "input-path",
        "footprint_library": "input-path", "links": "input-path", "expected_plan_hash": "handle", "expected_links_digest": "handle",
        "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"},
        "project": "input-path", "target": "value", "template": "input-path",
    }),
    'sheets apply': _d('write-design', {
        "allow_warning": "value", "items": "input-path", "library": "input-path", "library_hashes": "input-path",
        "footprint_library": "input-path", "links": "input-path", "expected_plan_hash": "handle", "expected_links_digest": "handle",
        "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"},
        "project": "input-path", "target": "value", "template": "input-path",
    }, reaches=[["schematic.sheet_book.accept", "if:links"]]),
    'sheets keep': _d('write-design', {
        "allow_warning": "value", "items": "input-path", "library": "input-path", "library_hashes": "input-path",
        "footprint_library": "input-path", "links": "input-path", "expected_plan_hash": "handle", "expected_links_digest": "handle",
        "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"},
        "project": "input-path", "target": "value", "template": "input-path",
    }, reaches=[["schematic.sheet_book.accept"]]),
    'sheets restore': _d('write-design', {
        "allow_warning": "value", "items": "input-path", "library": "input-path", "library_hashes": "input-path",
        "footprint_library": "input-path", "links": "input-path", "expected_plan_hash": "handle", "expected_links_digest": "handle",
        "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"},
        "project": "input-path", "target": "value", "template": "input-path",
    }),
    'project pull': _d('write-design', {
        "footprint_library": "input-path",
        "outjob_template": "input-path", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"}, "overwrite_local": "value",
        "pcb_template": "input-path", "prjpcb": "input-path", "project": "input-path",
    }),
    'project complete': _d('write-design', {
        "footprint_library": "input-path",
        "outjob_template": "input-path", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"}, "overwrite_local": "value",
        "pcb_template": "input-path", "prjpcb": "input-path", "project": {"role": "embedded-paths", "pointers": [["/project", "file"], ["/pcb/template", "cwd"], ["/outjob/template", "cwd"]]},
    }, reaches=[["schematic.sheet_book.accept"]]),
    'outputs': _d('write-design', {
        "allow_project_changes": "value", "kind": "value", "medium": "value", "out": "output-path",
        "outjob": "input-path", "package": "value", "project": "input-path", "strict_outputs": "value",
        "templates": "input-path",
    }),
    'ipc': _d('write-design', {
        "inputs": "input-path", "no_3d": "value", "out": "output-path", "pad_shape": "value", "per_footprint": "value", "probe": "value",
    }),
    'clean': _d('destructive', {
        "backups": {"role": "restricted-flag", "step": "clean"}, "force": "restricted-flag", "keep": "value",
        "older_than": "value", "protect": "input-path", "yes": "value",
    }, restricted='clean-force'),
    'snapshot': _d('read', {
        "keep": "value", "list": "value", "project": "input-path", "prune": "write-flag", "refresh": "value",
        "scope": "value", "show_handle": "value",
    }),
    # Selftest runs a no-op library.converge on its own fixture library in the work slot
    'selftest': _d('write-host', {}, reaches=[["library.converge"]]),
    # One parser for the three upgrade verbs: the qualify flags are inert on check and status. The self test
    # writes only throwaway copies under the canary root (self_test flag); a full run with the site inputs also
    # accepts the behavioral canary on the host.
    'upgrade check': _d('write-host', dict(_UPGRADE_FLAGS), reaches=[["system.upgrade_gate.accept_canary"]]),
    # status also applies the signed maintainer list (etch's own verified data) to the running Altium build
    'upgrade status': _d('read', dict(_UPGRADE_FLAGS)),
    # a manual qualification approves writes on a new Altium build on someone's word: the user's step
    'upgrade qualify': _d('write-host', dict(_UPGRADE_FLAGS), restricted='qualify-manual'),
    'job': _d('write-host', {"cancel": "value", "id": "handle", "job_timeout": "value", "reply_inline": "value",
                             "wait": "value"}),
    'settings get': _d('read', {"engine": "value", "keys": "value"}),
    'settings set': _d('write-host', {"assignments": "value", "dry_run": "value"},
                       reaches=[["altium.settings.apply", "unless:dry_run"]]),
    'dialog status': _d('read', {}),
    'dialog dismiss': _d('write-host', {}),
    'dialog clear': _d('write-host', {}),
    'islands': _d('read', {
        "main": "value", "no_cache": "value", "project": "input-path", "r_bridge": "value",
        "rules": "input-path", "sections": "value", "snapshot_handle": "value",
    }),
    'ask': _d('read', {
        "group_by": "value", "limit": "value", "no_cache": "value", "project": "input-path",
        "select": "value", "snapshot_handle": "value", "sort": "value", "source": "value", "variant": "value",
        "where": "value",
    }),
    'summary': _d('read', {
        "erc": "input-path", "no_cache": "value", "no_erc": "value", "project": "input-path",
        "snapshot_handle": "value",
    }),
    'erc-config': _d('read', {"all": "value", "project": "input-path"}),
    # path: confined to <state_dir>/results alone (etch_mcp_catalog.OWN_ROOTS), never to the MCP roots.
    'result': _d('read', {"cursor": "value", "key": "value", "limit": "value", "path": "input-path"}),
    'trace': _d('read', {
        "depth": "value", "max_fanout": "value", "net": "value", "no_cache": "value", "part": "value",
        "project": "input-path", "snapshot_handle": "value", "stop": "value", "stop_kinds": "value",
        "through": "value",
    }),
    'spice': _d('read', {
        "allow_incomplete": "value", "close": "value", "depth": "value", "dialect": "value", "ground": "value",
        "leak": "value", "max_fanout": "value", "name": "value", "nets": "value", "no_cache": "value",
        "out": "output-path", "parts": "value", "port": "value", "project": "input-path", "sheet": "value",
        "snapshot_handle": "value", "stop": "value", "stop_kinds": "value", "through": "value",
    }),
    'pcb copper-at': _d('read', {
        "input": "input-path", "layer": "value", "net": "value", "pad": "value", "project": "input-path",
    }),
    'pcb geometry': _d('read', {"no_cache": "value", "source": "input-path"}),
    'copper digest': _d('read', {
        "context": "input-path", "copper": "input-path", "layer": "value", "limit": "value",
        "max_bytes": "value", "nets": "value", "out": "output-path", "page": "value", "parts": "value", "region_nm": "value",
    }),
    'copper check': _d('read', {
        "board": "design-doc", "clearance": "value", "context": "input-path", "copper": "input-path", "hole_gap": "value",
        "mask_expansion": "value", "mask_sliver": "value", "net": "value", "out": "output-path", "pad_pairs": "value",
        "pair": "value", "pair_end": "value", "pair_gap": "value", "pair_max_uncoupled": "value", "pair_total": "value",
        "plane_net": "value", "tented": "value", "top": "value", "via_in_pad_ok": "value", "via_mask_expansion": "value",
        "rules": "input-path", "drc_options": "input-path", "net_classes": "input-path",
    }),
    'copper feasibility': _d('read', {
        "budget": "value", "context": "input-path", "copper": "input-path", "edge": "value", "escape": "value",
        "gap_max": "value", "grid": "value", "margin": "value", "nets": "value", "out": "output-path",
        "skip_nets": "value",
    }),
    'copper whatif': _d('read', {
        "cell": "value", "context": "input-path", "copper": "input-path", "crossing": "value", "hint": "value",
        "move": "value", "nets": "value", "out": "output-path", "skip_nets": "value", "top": "value",
    }),
    'copper fanout': _d('read', {
        "arc_radius": "value", "clearance": "value", "context": "input-path", "copper": "input-path", "ep_pitch": "value",
        "ep_tent": "value", "hole_gap": "value", "mask_expansion": "value", "mask_sliver": "value", "nets": "value",
        "out": "output-path", "part": "value", "pattern": "value", "sides": "value", "tent": "value",
        "via_diameter": "value", "via_hole": "value", "via_mask_expansion": "value", "width": "value",
        "rules": "input-path",
    }),
    'copper preview': _d('write-artifact', {
        "check": "input-path", "context": "input-path", "copper": "input-path", "focus_net": "value",
        "focus_violations": "value", "layer": "value", "margin": "value", "out": "output-path", "png": "value",
        "region": "value", "diff": "input-path", "html": "value", "max_move": "value",
    }),
    'copper freemap': _d('read', {
        "clearance_nm": "value", "context": "input-path", "copper": "input-path", "layer": "value",
        "net": "value", "out": "output-path", "region_nm": "value", "step_nm": "value", "width_nm": "value",
    }),
    'pcb under': _d('read', {
        "layer": "value", "margin_nm": "value", "no_cache": "value", "part": "value", "source": "input-path",
    }),
    'pcb gaps': _d('read', {
        "kinds": "value", "layer": "value", "net": "value", "no_cache": "value", "plan_view": "value",
        "source": "input-path", "within_nm": "value",
    }),
    'pcb net': _d('read', {"net": "value", "no_cache": "value", "source": "input-path"}),
    'pcb clearance': _d('read', {
        "design": "input-path", "layer": "value", "no_cache": "value", "r_bridge": "value",
        "rules": "input-path", "source": "input-path", "source_nets": "value", "target_nets": "value",
    }),
    'pcb distance': _d('read', {"from_pad": "value", "no_cache": "value", "source": "input-path", "to_pad": "value"}),
    'pcb pair': _d('read', {
        "coupled_within_nm": "value", "layer": "value", "nets": "value", "no_cache": "value",
        "source": "input-path",
    }),
    'pcb place-audit': _d('read', {
        "annotations": "input-path", "drawing_profile": "input-path", "no_cache": "value", "plan_out": "output-path",
        "source": "input-path",
    }),
    'pcb reference': _d('read', {
        "net": "value", "no_cache": "value", "reference_nets": "value", "source": "input-path",
    }),
    # plan only reads, but apply/remove write the board: the verb is declared by its strongest mode.
    'pcb route': _d('write-design', {
        "allow_stale_pour_rows": "value", "allow_violations": "value", "area_nm": "value", "component": "value", "include": "value",
        "max_rows": "value", "net_class": "value", "nets": "value", "out": "output-path", "paths": "input-path",
        "no_drc": "value", "no_quality": "value", "pairs": "value", "pcb": "design-doc", "plan": "input-path",
        "no_repour": "value", "repour_all": "value", "replace": "value", "route_mode": "value",
        "angles": "value", "count": "value", "end_nm": "value", "include_pours": "value", "layer": "value", "layers": "value",
        "max_bands": "value", "max_escape_nm": "value", "net": "value", "pads": "value", "search_nm": "value", "start_nm": "value",
        "step_nm": "value", "tented": "value", "via_nm": "value", "width_nm": "value",
    }),
    'pcb stitch': _d('write-design', {
        "allow_stale_pour_rows": "value", "dry_run": "value", "net": "value", "no_drc": "value", "no_repour": "value", "out": "output-path", "pcb": "design-doc",
        "plan": "input-path", "prefix": "value", "repour_all": "value", "spec": "input-path", "stitch_mode": "value",
    }),
    'digest': _d('read', {
        "budget": "value", "capture_dir": "input-path", "contract": "input-path", "design": "value",
        "index": {"role": "embedded-paths", "pointers": [["/sheets/*/bundle_path", "cwd"], ["/capture_directory", "cwd"]]}, "output": "output-path", "policy_file": "input-path", "report": "input-path",
    }),
    'restore-copper': _d('write-design', {"receipt": "input-path"}),
    'rollback-copper': _d('write-design', {"checkpoint": "value", "force": "value", "list": "value", "state": "output-path"}),
    'apply-copper': _d('write-design', {
        "checkpoint_keep": "value", "desired": "input-path", "drc_allowed_new": "value", "drc_mode": "value", "no_drc": "value", "partial": "value", "path": "design-doc",
        "plan": "input-path", "plan_hash": "value", "state": "output-path", "work_dir": "output-path",
    }),
    'plan-copper': _d('read', {
        "actual": "input-path", "desired": "input-path", "full": "value", "moved_pads": "input-path",
        "output": "output-path", "prior_state": "input-path", "resolve": "value",
    }),
    'query': _d('read', {
        "contract": "input-path", "design": "value", "index": {"role": "embedded-paths", "pointers": [["/sheets/*/bundle_path", "cwd"]]}, "kind": "value",
        "mirror_join": "value", "name": "value", "previous": "input-path", "report": "input-path",
    }),
    'review-queue': _d('read', {
        "html": "output-path", "output": "output-path", "render_result": {"role": "embedded-paths", "pointers": [["/captures/*/path", "cwd"]]}, "report": "input-path",
    }),
    'find': _d('read', {"document": "input-path", "expression": "value", "limit": "value", "snapshot_handle": "value"}),
    'selection': _d('read', {
        "page": "value", "page_size": "value", "selection_id": "handle", "snapshot_handle": "value",
        "validate": "path-or-value",
    }),
    'show': _d('write-host', {
        "designator": "value", "document": "input-path", "drc_result": "input-path", "index": "input-path",
        "keep_open": "value", "kind": "value", "net": "value", "pad": "value", "pin": "value", "record": "input-path",
        "uid": "handle", "violation": "input-path",
    }),
    'open': _d('write-host', {"close": "value", "no_compile": "value", "project": "input-path"}),
    'model inspect': _d('read', {
        "body": "value", "coarse": "value", "footprint": "value", "grid_nm": "value", "library": "input-path",
        "plan": "input-path", "preview_id": "handle", "receipt": "input-path", "seat": "value", "set": "value",
        "views": "value", "zoom": "value",
    }),
    'model preview': _d('write-host', {
        "body": "value", "coarse": "value", "footprint": "value", "grid_nm": "value", "library": "input-path",
        "plan": "input-path", "preview_id": "handle", "receipt": "input-path", "seat": "value", "set": "value",
        "views": "value", "zoom": "value",
    }),
    'model apply': _d('write-design', {
        "body": "value", "coarse": "value", "footprint": "value", "grid_nm": "value", "library": "input-path",
        "plan": {"role": "embedded-paths", "pointers": [["/*/receipt", "cwd", "skip-host"]]}, "preview_id": "handle", "receipt": "output-path", "seat": "value", "set": "value",
        "views": "value", "zoom": "value",
    }, restricted='model apply'),
    'actions': _d('read', {"family": "value", "filter": "value", "live": "value", "read_only": "value"}),
    'search': _d('read', {"include_hidden": "value", "include_legacy": "value", "kind": "value", "limit": "value", "query": "value", "read_only": "value"}),
    'describe': _d('read', {"name": "value", "schema": "value", "sections": "value", "stub": "value", "verbose": "value"}),
    'describe-warning': _d('read', {"code": "value"}),
    'release plan': _d('write-design', {"strict": "value", 
        "assets": "input-path", "desired": {"role": "input-path", "pointers": [["/assets/*/path", "param:assets", "no-design"]]}, "desired_positional": {"role": "input-path", "pointers": [["/assets/*/path", "param:assets", "no-design"]]},
        "no_restamp": "value",
        "options": "options", "options_file": "options", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"}, "path": "input-path",
        "release": "value",
        "scope": "value", "observed": "input-path", "last_applied": "input-path", "on_drift": "value", "out": "output-path",
    }),
    'release review': _d('write-design', {
        "desired": "input-path", "options": "options", "options_file": "options", "output": "output-path",
        "path": "input-path", "plan": "input-path", "review": "output-path",
    }),
    'release review-plan': _d('write-design', {"plan_id": "handle", "plan": "input-path", "review": "output-path"}),
    'release approve': _d('approve', {
        "approval": "output-path", "assertion": "input-path", "directive_ref": "value", "plan": "input-path",
        "review": "output-path", "tier": "value",
    }, restricted='approve'),
    'release reject': _d('approve', {
        "channel": "value", "directive_ref": "value", "plan": "input-path", "principal": "value", "reason": "value",
        "rejection": "output-path", "review": "output-path",
    }, restricted='reject'),
    'release attribution': _d('read', {"receipt": "input-path"}),
    'import': _d('write-design', {
        "adoption_report": "output-path", "desired": "input-path", "options": "options", "options_file": "options",
        "path": "input-path", "state": "input-path",
    }),
    'release verify': _d('read', {"bundle": "input-path"}),
    'evidence sync-verify': _d('read', {"artifact": "input-path"}),
    'lint': _d('write-design', {"drawing_profile": "input-path", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"},
                                "path": "input-path", "svg": "input-path", "symbols": "input-path"}),
    'ibis-check': _d('read', {"component": "value", "file": "input-path", "pins": "value"}),
    'cam compare': _d('read', {"fab": "input-path", "ipc356": "input-path", "no_cache": "value", "resolution_nm": "value",
                               "source": "input-path"}),
    'reuse capture': _d('read', {"anchor": "value", "block_id": "value", "book": "input-path", "margin_mm": "value",
                                 "out": "output-path", "page": "value", "pcb": "input-path"}),
    'reuse plan': _d('read', {"block": "input-path", "book": "input-path", "out": "output-path", "pcb": "input-path",
                              "placements": "input-path"}),
    'design compile': _d('write-artifact', {"check": "value", "out": "output-path", "source": "input-path"},
                         artifact='out'),
    'device-sheet list': _d('read', {"host_map": "value", "project": "input-path"}),
    'device-sheet plan': _d('read', {"at_nm": "value", "host_map": "value", "name": "value", "out": "output-path", "project": "input-path",
                                     "sheet": "value", "size_nm": "value", "stable_id": "value", "target": "value",
                                     "target_sha256": "value"}),
    'device-sheet apply': _d('write-design', {"dry_run": "value", "if_hash": "value", "plan": "input-path",
                                              "receipt": "value"}, restricted='device-sheet apply'),
    'reuse apply': _d('write-design', {
        "allow_locked": "value", "book": "input-path", "library": "input-path", "library_hashes": "input-path",
        "pcb": "value", "plan": "input-path", "project": "value", "target": "value", "template": "input-path",
    }, restricted='reuse apply'),
    'reuse pcb-plan': _d('read', {"block": "input-path", "out": "output-path", "pcb": "input-path",
                                  "placements": "input-path"}),
    'reuse pcb-apply': _d('write-design', {
        "allow_locked": "value", "dry_run": "value", "if_hash": "value", "pcb": "value", "plan": "input-path",
        "receipt": "value",
    }, restricted='reuse pcb-apply'),
    'evidence plan': _d('read', {"baseline": "input-path", "control_count": "value", "output": "output-path",
                                 "pcblib_state": "input-path", "schlib_state": "input-path"}),
    'evidence build': _d('read', {"output": "output-path", "request": "input-path"}),
    'evidence lock': _d('read', {"output": "output-path", "repo_root": "input-path", "request": "input-path"}),
    'evidence budget': _d('read', {"candidate_directory": "input-path", "maximum_bytes": "value", "maximum_files": "value",
                                   "output": "output-path"}),
    'evidence sync-replay': _d('read', {"artifact": "input-path", "output": "output-path"}),
    'cross-probe': _d('write-design', {
        "artifact": "output-path", "capture_directory": "output-path", "difference_id": "handle", "height": "value",
        "pcb": "value", "project": "input-path", "sync_artifact": "output-path", "width": "value",
    }),
    'convergence plan': _d('write-design', {"plan": "input-path", "receipt": "output-path", "request": "input-path"}),
    'convergence apply': _d('write-design', {
        "approval": "output-path", "attribution_ledger": "output-path", "expected_plan_hash": "handle",
        "plan": "input-path", "receipt": "output-path", "request": "input-path", "rollback_on_failure": "value",
    }, restricted='convergence apply'),
    'release apply': _d('write-design', {"plan_id": "handle", "strict": "value", 
        "approval": "output-path", "attribution_ledger": "output-path",
        "desired": {"role": "input-path", "pointers": [["/assets/*/path", "param:assets", "no-design"]]}, "desired_positional": {"role": "input-path", "pointers": [["/assets/*/path", "param:assets", "no-design"]]},
        "options": "options", "options_file": "options", "path": "input-path", "plan": "input-path",
    }),
    'release batch compile': _d('write-design', {

        "draft": {"role": "embedded-paths", "pointers": [["/libraries/*/desired_bundle_host_path", "cwd"], ["/libraries/*/desired_bundle_path", "cwd"]]},
        "output": "output-path",
    }),
    'release batch apply': _d('write-design', {
        "journal": "output-path", "manifest": "input-path",
    }, restricted='release apply'),
}


#: Hand-written MCP tools (both profiles), keyed by tool name.
TOOLS: dict[str, dict] = {
    'etch_apply': _d('write-design', {"plan_id": "handle", "strict": "value", 
        "approval_path": "input-path", "assets": "input-path", "attribution_ledger_path": "output-path",
        "desired": {"role": "input-path", "pointers": [["/assets/*/path", "param:assets", "no-design"]]}, "desired_bundle_path": {"role": "input-path", "pointers": [["/assets/*/path", "param:assets", "no-design"]]},
        "dry_run": "value", "library": "input-path",
        "options": "options", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"}, "path": "input-path", "plan_path": "input-path",
        "release": "value", "no_restamp": "value", "full": "value", "require_risk_approval": "value",
    }, risk_rows=True),
    'etch_pull': _d('write-design', {
        "background": "value", "bundle": "output-path", "bundle_path": "output-path", "library": "input-path",
        "no_recycle": "value", "options": "options", "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"}, "path": "input-path",
        "scope": "value", "select": "value", "only": "output-path", "members": "value", "grid_nm": "value", "full": "value",
    }),
    'etch_fetch': _d('write-design', {"library": "input-path", "overwrite_local": "value"}),
    'etch_sheets': _d('write-design', {
        "apply": "value", "book": "input-path", "library": "input-path", "library_hashes": "input-path",
        "mode": "value", "pages": "value", "project": "input-path", "target": "value", "template": "input-path",
        "footprint_library": "input-path", "links": "input-path", "expected_plan_hash": "handle", "expected_links_digest": "handle",
    }, reaches=[["schematic.sheet_book.accept", "if:mode=keep"], ["schematic.sheet_book.accept", "if:links"]]),
    'etch_project_pull': _d('write-design', {"overwrite_local": "value", "project": "input-path"}),
    'etch_project_complete': _d('write-design', {

        "board": {"role": "embedded-paths", "pointers": [["/project", "file"], ["/pcb/template", "cwd"], ["/outjob/template", "cwd"]]},
        "outjob_template": "input-path", "pcb_template": "input-path",
        "footprint_library": "input-path", "prjpcb": "input-path",
    }, reaches=[["schematic.sheet_book.accept"]]),
    'etch_sync': _d('write-design', {
        "allow_project_changes": "value", "apply_eco": "value", "drc": "value", "out": "output-path",
        "outputs": "value", "project": "input-path",
    }),
    'etch_doctor': _d('read', {}),
    'etch_clean': _d('destructive', {
        "backups": {"role": "restricted-flag", "step": "clean"}, "force": "restricted-flag", "keep": "value",
        "older_than_days": "value",
        "protect": "input-path", "yes": "value",
    }, restricted='clean-force'),
    'etch_board': _d('write-design', {
        "dry_run": "value", "expected_plan_hash": "handle", "file": "output-path", "mode": "value", "pcb": "value", "placement": "input-path",
        "pours": "input-path", "project": "input-path", "rooms": "input-path",
    }),
    'etch_mcad': _d('write-design', {
        "dry_run": "value", "exchange": "input-path", "mode": "value", "only": "value", "out": "output-path",
        "pcb": "value", "project": "input-path", "step": "value",
    }),
    'etch_state': _d('write-design', {
        "mode": "value", "pcb": "value", "project": "input-path", "snapshot": "input-path", "yes": "value",
    }),
    'etch_export': _d('read', {
        "out": "output-path", "project": "input-path", "sections": "value", "snapshot": "value",
    }),
    'etch_view': _d('read', {
        "fitted_only": "value", "format": "value", "kind": "value", "net": "value", "part": "value",
        "project": "input-path", "sheet": "value", "snapshot": "value", "target": "value", "within": "value",
    }),
    'etch_islands': _d('read', {
        "main": "value", "no_cache": "value", "project": "input-path", "r_bridge": "value",
        "rules": "input-path", "rules_path": "input-path", "sections": "value", "snapshot": "value",
    }),
    'etch_ask': _d('read', {
        "group_by": "value", "limit": "value", "no_cache": "value", "project": "input-path", "select": "value",
        "snapshot": "value", "sort": "value", "source": "value", "variant": "value", "where": "value",
    }),
    'etch_summary': _d('read', {"erc": "value", "no_cache": "value", "project": "input-path", "snapshot": "value"}),
    'etch_erc_config': _d('read', {"all": "value", "project": "input-path"}),
    'etch_trace': _d('read', {
        "depth": "value", "max_fanout": "value", "nets": "value", "no_cache": "value", "parts": "value",
        "project": "input-path", "snapshot": "value", "stop": "value", "stop_kinds": "value", "through": "value",
    }),
    'etch_spatial': _d('read', {
        "coupled_within": "value", "design": "input-path", "from_pad": "value", "kinds": "value", "layers": "value",
        "margin": "value", "net": "value", "nets": "value", "no_cache": "value", "part": "value",
        "plan_view": "value", "query": "value", "r_bridge": "value", "reference_nets": "value",
        "rules": "input-path", "rules_path": "input-path", "snapshot": "value", "source": "input-path",
        "source_nets": "value", "target_nets": "value", "to_pad": "value", "verbose": "value", "within": "value",
    }),
    'etch_spice': _d('read', {
        "allow_incomplete": "value", "close": "value", "depth": "value", "dialect": "value", "ground": "value",
        "leak": "value", "max_fanout": "value", "name": "value", "nets": "value", "no_cache": "value",
        "parts": "value", "ports": "value", "project": "input-path", "sheets": "value", "snapshot": "value",
        "stop": "value", "stop_kinds": "value", "through": "value",
    }),
    'etch_diff': _d('read', {"allow_partial": "value", "from": "value", "project": "input-path", "to": "value"}),
    'etch_eco': _d('write-design', {
        "apply": "value", "deny_kinds": "value", "expected_plan_hash": "handle", "limit": "value", "only": "value", "pcb": "value",
        "project": "input-path", "to": "value",
    }),
    'etch_check': _d('read', {
        "contract_path": "input-path", "design": "value", "drc": "write-flag", "full": "value", "index_path": "input-path",
        "limit": "value", "options": "options", "path": "input-path", "pcb": "value",
        "previous_report_path": "input-path", "project": "input-path", "report_path": {"role": "output-path", "pointers": [["/project_path", "cwd", "if:verify_native"], ["/pcb_path", "cwd", "if:verify_native"], ["/child_pcb_bundles/*/path", "cwd", "if:verify_bundles"]]},
        "verify": "value", "verify_bundles": "value", "verify_native": "value",
    # project=...: the daily compile check (compile is a read; staging writes only etch's own slot); drc runs pcb.drc.
    }, reaches=[["design.check", "writes", "if:design", "unless:verify"], ["pcb.drc", "if:drc"],
                ["schematic.check", "unless:design", "unless:verify", "unless:project"]]),
    'etch_render': _d('write-artifact', {
        "all_sheets": "value", "document": "input-path", "force": "value", "layers": "value", "library": "input-path",
        "margin": "value", "net": "value", "only": "value", "options": "options", "output_directory": "output-path",
        "overwrite_host": {"role": "restricted-flag", "step": "host-overwrite"}, "part": "value", "path": "input-path", "pdf": "value", "region": "value",
        "region_absolute": "value", "size": "value", "strict": "value", "drc": "value", "violation": "value", "projection": "value",
        "highlight_part": "value", "net_class": "value", "component_class": "value", "query": "value", "highlight_mode": "value",
        "views": "value",
    }, artifact='output_directory', opens_host_project=('document', 'path')),
    'etch_ipc': _d('write-design', {
        "inputs": "input-path", "no_3d": "value", "out": "output-path", "per_footprint": "value", "probe": "value",
    }),
    'etch_outputs': _d('write-design', {
        "allow_project_changes": "value", "kind": "value", "medium": "value", "out": "output-path",
        "outjob": "input-path", "package": "value", "project": "input-path", "templates": "input-path",
    }),
    'etch_selftest': _d('write-host', {}, reaches=[["library.converge"]]),
    'etch_dialog': _d('write-host', {"action": "value"}),
    'etch_status': _d('read', {"cached_only": "value", "input_path": {"role": "embedded-paths", "pointers": [["/resources/*/native_path", "cwd"], ["/resources/*/mirror_path", "cwd"], ["/resources/*/freshness_path", "cwd"], ["/resources/*/plan_path", "cwd"], ["/resources/*/last_apply_path", "cwd"], ["/resources/*/last_approval_path", "cwd"], ["/sync/*/artifact_path", "cwd"], ["/caches/*/status_path", "cwd"], ["/calibrations/*/status_path", "cwd"]]}, "output_path": "output-path"}),
    'etch_find': _d('read', {"document": "input-path", "expression": "value", "limit": "value"}),
    'etch_show': _d('write-host', {
        "designator": "value", "document": "input-path", "keep_open": "value", "kind": "value", "net": "value",
        "pad": "value", "pin": "value", "record": "value", "uid": "handle", "violation": "value",
    }),
    'etch_selection': _d('read', {
        "objects": "value", "page": "value", "page_size": "value", "snapshot_id": "handle", "validate": "value",
    }),
    'etch_open': _d('write-host', {"close": "value", "compile": "value", "project": "input-path"}),
    'etch_call': _d('write-host', {"action": "nested-action", "idempotency_key": "handle", "params": "action-params"}),
    'etch_describe_warning': _d('read', {"code": "value"}),
    'etch_health': _d('read', {}),
    'etch_profile': _d('read', {"job": "handle", "top": "value"}),
    'etch_profile_control': _d('write-host', {"include_details": "value", "max_events": "value", "op": "value", "scope": "value"},
                               restricted='profile control'),
    'etch_convergence_plan': _d('read', {
        "plan_path": "output-path", "receipt_path": "output-path", "request_path": "input-path",
    }, forwards='project.convergence.plan'),
    'etch_convergence_apply': _d('write-design', {
        "approval_path": "input-path", "attribution_ledger_path": "output-path", "expected_plan_hash": "handle",
        "plan_path": "input-path", "receipt_path": "output-path", "request_path": "input-path",
        "rollback_on_failure": "value",
    }, restricted='convergence apply', forwards='project.convergence.apply'),
    'etch_actions': _d('read', {"family": "value", "filter": "value", "read_only": "value"}),
    'etch_describe': _d('read', {"name": "value", "names": "value", "sections": "value", "verbose": "value"}),
    'etch_capabilities': _d('read', {}),
    'etch_activity': _d('read', {}),
    'etch_wait_idle': _d('read', {"stable_ms": "value", "timeout_ms": "value"}),
    'etch_recovery': _d('read', {}),
    'etch_submit': _d('write-host', {
        "action": "nested-action", "idempotency_key": "handle", "params": "action-params",
    }),
    'etch_job': _d('read', {"job_id": "handle", "wait_seconds": "value"}),
    'etch_cancel': _d('write-host', {"job_id": "handle"}),
    'etch_replay': _d('write-host', {"idempotency_key": "handle", "job_id": "handle"}),
    'etch_artifacts': _d('read', {"job_id": "handle"}),
    'etch_download_artifact': _d('write-artifact', {
        "artifact_id": "handle", "destination": "output-path", "job_id": "handle",
    }, artifact='destination'),
    'etch_upload_artifact': _d('write-host', {
        "expected_current_sha256": "handle", "native_path": "host-output-path", "overwrite": "restricted-flag",
        "source": "input-path",
    }, restricted='upload-overwrite'),
    'etch_stage_library_bundle': _d('write-host', {
        "asset_directory": "output-path",
        "bundle": {"role": "embedded-paths", "pointers": [["/assets/*/path", "param:asset_directory", "no-design"]]},
        "native_asset_directory": "host-output-path", "native_bundle_path": "host-output-path",
        "overwrite": "restricted-flag",
    }, restricted='upload-overwrite'),
    'etch_capture_ui': _d('write-artifact', {
        "destination": "output-path", "height": "value", "target": "value", "width": "value",
    }, artifact='destination'),
    'etch_digest': _d('read', {
        "budget_bytes": "value", "capture_directory": "input-path", "contract_path": "input-path",
        "design": "value", "index_path": {"role": "embedded-paths", "pointers": [["/sheets/*/bundle_path", "cwd"], ["/capture_directory", "cwd"]]}, "output_path": "output-path", "policy_path": "input-path",
        "report_path": "input-path",
    }),
    'etch_query': _d('read', {
        "contract_path": "input-path", "design": "value", "index_path": {"role": "embedded-paths", "pointers": [["/sheets/*/bundle_path", "cwd"]]}, "kind": "value",
        "name": "value", "previous_report_path": "input-path", "report_path": "input-path",
    }),
    'etch_restore_copper': _d('write-design', {"receipt": "input-path"}),
    'etch_rollback_copper': _d('write-design', {"checkpoint": "value", "force": "value", "list": "value", "state": "output-path"}),
    'etch_apply_copper': _d('write-design', {
        "checkpoint_keep": "value", "desired": "input-path", "drc": "value", "drc_allowed_new": "value", "drc_mode": "value", "partial": "value", "path": "design-doc",
        "plan": "input-path", "plan_hash": "value", "state": "output-path", "work_dir": "output-path",
    }),
    'etch_copper_check': _d('read', {
        "clearance": "value", "context": "input-path", "copper": "input-path", "hole_gap": "value",
        "mask_expansion": "value", "mask_sliver": "value", "net": "value", "out": "output-path", "pad_pairs": "value",
        "pair": "value", "pair_end": "value", "pair_gap": "value", "pair_max_uncoupled": "value", "pair_total": "value",
        "plane_net": "value", "tented": "value", "top": "value", "via_in_pad_ok": "value", "via_mask_expansion": "value",
        "rules": "input-path", "drc_options": "input-path", "net_classes": "input-path",
    }),
    'etch_copper_fanout': _d('read', {
        "arc_radius": "value", "clearance": "value", "context": "input-path", "copper": "input-path", "ep_pitch": "value",
        "ep_tent": "value", "hole_gap": "value", "mask_expansion": "value", "mask_sliver": "value", "nets": "value",
        "out": "output-path", "part": "value", "pattern": "value", "sides": "value", "tent": "value",
        "via_diameter": "value", "via_hole": "value", "via_mask_expansion": "value", "width": "value",
        "rules": "input-path",
    }),
    'etch_copper_preview': _d('write-artifact', {
        "check": "input-path", "context": "input-path", "copper": "input-path", "focus_net": "value",
        "focus_violations": "value", "layer": "value", "margin": "value", "out": "output-path", "png": "value",
        "region": "value", "diff": "input-path", "html": "value", "max_move": "value",
    }),
    'etch_plan_copper': _d('read', {
        "actual": "input-path", "desired": "input-path", "full": "value", "moved_pads": "input-path",
        "output": "output-path", "prior_state": "input-path", "resolve": "value",
    }),
    'etch_design_review_queue': _d('read', {
        "html_path": "output-path", "output_path": "output-path", "render_result_paths": {"role": "embedded-paths", "pointers": [["/captures/*/path", "cwd"]]},
        "report_path": "input-path",
    }),
    'etch_cross_probe': _d('read', {
        "artifact_path": "output-path", "capture_directory": "output-path", "difference_id": "handle",
        "height": "value", "pcb_path": "input-path", "project_path": "input-path",
        "sync_artifact_path": "output-path", "width": "value",
    }, forwards='design.cross_probe.inspect'),
    'etch_process_policy_inspect': _d('read', {
        "artifact_path": "output-path", "probe_action": "value", "probe_process": "value",
    }, forwards='system.process_policy.inspect'),
    'etch_import': _d('read', {
        "adoption_report_path": "output-path", "desired_bundle_path": "output-path", "options": "options",
        "path": "input-path", "state_path": "output-path",
    }, forwards='library.import'),
    # A library plan refreshes the observed state: the plugin writes <lib>.assets\.provider-cache (and STEP exports)
    # beside the library on the host, so read-only access refuses it (PcbDoc/OutJob plans are refused with it).
    'etch_plan': _d('read', {"strict": "value", "desired_bundle_path": "input-path", "options": "options", "path": "input-path",
                             "scope": "value", "observed": "input-path", "last_applied": "input-path", "on_drift": "value",
                             "out": "output-path"},
                    reaches=[["library.state.plan", "writes"]]),
    'etch_review': _d('read', {
        "desired_bundle_path": "input-path", "options": "options", "output_directory": "output-path",
        "path": "input-path", "plan_path": "input-path", "review_path": "output-path",
    }, forwards='library.state.review'),
    'etch_review_plan': _d('read', {"plan_id": "handle", "plan_path": "input-path", "review_path": "output-path"}, forwards='plan.review'),
    'etch_approve': _d('approve', {
        "approval_path": "output-path", "assertion_path": "input-path", "directive_ref": "value",
        "plan_path": "input-path", "review_path": "input-path", "tier": "value",
    }, restricted='approve', forwards='plan.approve'),
    'etch_reject': _d('approve', {
        "channel": "value", "directive_ref": "value", "plan_path": "input-path", "principal": "value",
        "reason": "value", "rejection_path": "output-path", "review_path": "input-path",
    }, restricted='reject', forwards='plan.reject'),
    'etch_attribution': _d('read', {"receipt_path": "input-path"}, forwards='plan.attribution.query'),
    'etch_converge': _d('write-design', {
        "desired_bundle_path": "input-path", "options": "options", "path": "input-path",
    }, restricted='apply'),
    'etch_recover': _d('write-design', {"mode": "value", "path": "input-path"}),
    'etch_capture_generator': _d('write-design', {
        "bundle_path": "output-path", "inputs": "value", "options": "options", "path": "input-path",
    }),
    'etch_release': _d('read', {

        "draft": {"role": "embedded-paths", "pointers": [["/libraries/*/desired_bundle_host_path", "cwd"], ["/libraries/*/desired_bundle_path", "cwd"]]},
        "output": "output-path",
    }),
    'etch_apply_release': _d('write-design', {
        "journal": "output-path", "manifest": "input-path",
    }, restricted='release apply'),
    'etch_search': _d('read', {"include_hidden": "value", "include_legacy": "value", "kind": "value", "limit": "value", "query": "value", "read_only": "value"}),
    'etch_code': _d('read', {"fingerprint": "value", "max_calls": "value", "script": "value", "session": "value"}),
    'etch_exec_read': _d('read', {"fields": "value", "name": "value", "params": "value", "verbose": "value",
                                 "wait_seconds": "value"}),
    'etch_exec': _d('write-design', {"fields": "value", "idempotency_key": "handle", "name": "value", "params": "value",
                                     "verbose": "value", "wait_seconds": "value"}),
}
