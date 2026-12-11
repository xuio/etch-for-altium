"""Naming canon: canonical action names and param names, the old names kept as aliases.

This file is the one source of truth. ``scripts/generate_api_surface.py`` applies its rules to the native
catalogue (generated/actions.json, generated/action-params.json) and writes ``generated/action-aliases.json``
(``--check`` fails when it is stale). The plugin keeps its own action ids and param names (the wire names): the
client maps a canonical name to the wire name before policy and the call, so a rename never touches the plugin.

Canonical action names end with one of :data:`CANONICAL_VERBS` and use one word per domain (:data:`DOMAIN_WORDS`).
Canonical path params are ``path``, ``project``, ``out_dir`` and ``if_hash`` (:data:`PARAM_RENAMES`).
An old action name still runs and carries ACTION_DEPRECATED; an old param name still works and carries
PARAM_DEPRECATED (both are removed in the next minor release). Names off the canon that have no rename yet are
listed in :data:`PENDING_ACTIONS`; a new off-canon action name or param spelling fails the tests.
"""
from __future__ import annotations

import functools
import re
from typing import Any

CANONICAL_VERBS = ("inspect", "pull", "plan", "apply", "check", "run", "export", "import", "query")

#: One word per domain: an old spelling in any segment but the last becomes the canonical word.
DOMAIN_WORDS = {"sch": "schematic", "visual": "render", "mba": "multiboard", "rooms": "room"}

#: Last-segment synonyms of a canonical verb (the old ending -> the canonical ending, which may add a noun).
VERB_SYNONYMS = {
    "get": "inspect", "status": "inspect", "census": "inspect", "describe": "inspect", "discover": "inspect",
    "inventory": "inspect", "validate": "check", "verify": "check", "drc": "drc.check", "execute": "run",
    "export_pdf": "pdf.export", "export_step": "step.export",
}

#: Old param spelling -> canonical param (per action, only where the action has no param of that name yet).
#: ``plan_hash`` is not here: where an action declares it (design.pcb.copper.apply, release.run) it is the action's
#: own param (the host's echo of the plan), not an old spelling of ``if_hash``.
PARAM_RENAMES = {
    "project_path": "project", "output_directory": "out_dir", "expected_plan_hash": "if_hash",
    "document_path": "path", "pcb_path": "path", "board_path": "path",
}
#: Any other ``<role>_directory`` becomes ``<role>_dir``.
_DIRECTORY = re.compile(r"^(?P<role>[a-z0-9_]+)_directory$")
#: A param spelling off the canon: it must have an alias (or be listed in PENDING_PARAMS).
OFF_CANON_PARAM = re.compile(r"(^|_)(directory|folder|filepath|filename|outdir|doc_path)$|^(file_path|project_file)$")

#: Off-canon action names with no rename yet (no canonical synonym, or the canonical name is taken). Frozen: a new
#: action must use a canonical name; shrink this list as names move to the canon (reasons in action-aliases.json).
PENDING_ACTIONS = frozenset("""
altium.settings.backup_probe altium.settings.census altium.settings.get bom.diff cam.verify.capture
cam.verify.dialog_probe design.annotation_swap.trial design.draftsman.capture design.draftsman.initialize
design.pad_ownership.probe design.pin_swap_option.set design.show design.state.diff design.swap_optimizer.probe
design.variant.delete design.variant.delete_plan diagnostic.resolve draftsman.initialize fpga.pins.compare
harness.document.create ipc_footprint.batch ipc_footprint.control_profile ipc_footprint.discover
ipc_footprint.finalize_focused ipc_footprint.launcher_probe ipc_footprint.options ipc_footprint.single_probe
ipc_footprint.status library.component_report library.component_rule_check library.converge library.generator.capture library.initialize
library.make_from_board library.model.normalize library.model_transform.board_export_probe
library.model_transform.export_probe library.model_transform.preview library.package.compile library.pad_mask.probe
library.recover library.refresh library.release.prepare library.release.publish library.report
library.state.canonicalize library.state.review multiboard.assembly.initialize multiboard.assembly.mating_candidates
multiboard.author multiboard.import_children multiboard.native_types multiboard.project.create multiboard.reconcile
outjob.activebom.create outjob.attach outjob.compatibility_probe outjob.discover pcb.components.validate_placement
pcb.eco.preview pcb.eco_from_schematic pcb.geometry.distance pcb.groups.derive pcb.groups.move pcb.initialize
pcb.rooms.inspect pcb.routing.context pcb.routing.corridors pcb.routing.quality pcb.routing.vias.suggest
pcb.testpoints.allocate pcb.testpoints.release pcb.unions.create plan.approve plan.reject plan.review
project.compile project.compile.explain project.compile_diagnostics project.compile_incremental
project.constraint_manager.migrate project.documents.add project.package.unpack project.review project.save_probe
project.semantic_diff project.snapshot render.document render.library render.schdoc.vector.probe
schema.migration.compatibility schema.migration.preview schema.migration.rollback schematic.block.from_sheet
schematic.document.set-sheet schematic.library.make schematic.pin.terminal.dm.hunt schematic.pin.terminal.hunt
schematic.pin.terminal.svg.hunt schematic.project.refresh schematic.refresh schematic.sheet_book.accept
settings.restore si_pi.carriers.capture state.moves.capabilities state.moves.commit sync.document.contract
sync.mutation_guard.probe sync.self_write_guard.probe system.fault_canary system.messages_canary system.occ_probe
system.ping system.server_commands system.servers system.upgrade_gate.accept_canary system.upgrade_gate.fingerprint
pcb.movie3d.probe project.documents.compare
system.worker.reload vcs.commit vcs.initialize vcs.push vcs.revert vcs.stage vcs.update work.remove
workspace.close_document workspace.close_documents workspace.close_project workspace.messages
workspace.messages.clear workspace.open_project workspace.save_manually_edited_sheet workspace.show_document
""".split())

#: (action, param) pairs whose canonical spelling is taken on that action, so no alias exists yet.
PENDING_PARAMS: frozenset[tuple[str, str]] = frozenset({
    ("design.draftsman.drawing.apply", "pcb_path"),
    ("design.draftsman.drawing.plan", "pcb_path"),
    ("design.draftsman.initialize", "pcb_path"),
    ("library.model_transform.board_export_probe", "board_path"),
    ("schematic.sheet_book.accept", "project_path"),
})

REMOVAL = "next minor"
SCHEMA = "etch.action-aliases/1"


def is_canonical(name: str) -> bool:
    parts = name.split(".")
    return parts[-1] in CANONICAL_VERBS and not any(part in DOMAIN_WORDS for part in parts[:-1])


def _canonical_candidate(name: str) -> str | None:
    parts = name.split(".")
    parts = [DOMAIN_WORDS.get(part, part) for part in parts[:-1]] + [VERB_SYNONYMS.get(parts[-1], parts[-1])]
    candidate = ".".join(parts)
    return candidate if candidate != name and is_canonical(candidate) else None


def _param_target(param: str) -> str | None:
    if param in PARAM_RENAMES:
        return PARAM_RENAMES[param]
    match = _DIRECTORY.match(param)
    return f"{match['role']}_dir" if match else None


def _pending_reason(name: str, candidate: str | None, legacy: set[str]) -> str:
    last = name.rsplit(".", 1)[-1]
    if name in legacy:
        return "legacy alias (replacement named in describe)"
    if candidate is not None:
        return f"canonical name {candidate} is taken"
    if "probe" in last or last.endswith("canary"):
        return "diagnostic probe"
    return "no canonical synonym for the ending"


def build_table(actions: list[str], params: dict[str, dict[str, Any]], legacy: set[str]) -> dict[str, Any]:
    """The alias table for the native catalogue ``actions`` (wire ids) and their param hints ``params``."""
    taken = set(actions)
    candidates = {name: _canonical_candidate(name) for name in actions if not is_canonical(name)}
    counts: dict[str, int] = {}
    for candidate in candidates.values():
        if candidate:
            counts[candidate] = counts.get(candidate, 0) + 1
    renamed, pending = {}, {}
    for name, candidate in sorted(candidates.items()):
        if candidate and name not in legacy and candidate not in taken and counts[candidate] == 1:
            renamed[name] = candidate
        else:
            pending[name] = _pending_reason(name, candidate, legacy)
    param_aliases: dict[str, dict[str, str]] = {}
    param_pending: dict[str, list[str]] = {}
    for name in sorted(actions):
        fields = list((params.get(name) or {}).get("params") or {})
        targets: dict[str, list[str]] = {}
        for field in fields:
            target = _param_target(field)
            if target:
                targets.setdefault(target, []).append(field)
        for target, olds in sorted(targets.items()):
            if len(olds) == 1 and target not in fields:
                param_aliases.setdefault(name, {})[olds[0]] = target
            else:
                param_pending.setdefault(name, []).extend(olds)
        for field in fields:
            if OFF_CANON_PARAM.search(field) and field not in param_aliases.get(name, {}):
                if field not in param_pending.get(name, []):
                    param_pending.setdefault(name, []).append(field)
    return {"schema": SCHEMA, "canonical_verbs": list(CANONICAL_VERBS), "removal": REMOVAL,
            "actions": renamed, "params": param_aliases, "pending_actions": pending,
            "pending_params": {name: sorted(fields) for name, fields in sorted(param_pending.items())}}


def check_table(value: dict[str, Any]) -> list[str]:
    """Why ``value`` (a :func:`build_table` result) breaks the canon: a new off-canon action name or param spelling
    (not in PENDING_*), or a PENDING_* entry that no longer exists (shrink the list). Empty when it holds."""
    problems = []
    pending = set(value["pending_actions"])
    problems += [f"action {name} is off the canon (end with one of {', '.join(CANONICAL_VERBS)}, use the domain "
                 f"words {DOMAIN_WORDS}, or add a rename rule here)" for name in sorted(pending - PENDING_ACTIONS)]
    problems += [f"PENDING_ACTIONS lists {name}, which is canonical, renamed or gone: drop it"
                 for name in sorted(PENDING_ACTIONS - pending)]
    pairs = {(name, field) for name, fields in value["pending_params"].items() for field in fields}
    problems += [f"param {field} of {name} is off the canon (use path, project, out_dir, if_hash, <role>_path or "
                 f"<role>_dir)" for name, field in sorted(pairs - PENDING_PARAMS)]
    problems += [f"PENDING_PARAMS lists {name}.{field}, which is aliased or gone: drop it"
                 for name, field in sorted(PENDING_PARAMS - pairs)]
    return problems


# --- runtime: the generated table -------------------------------------------------------------------------------

@functools.lru_cache(maxsize=1)
def table() -> dict[str, Any]:
    from . import etch_resources
    return etch_resources.read_json("generated/action-aliases.json")


def renamed() -> dict[str, str]:
    """Old action name (the wire id) -> canonical name."""
    return dict(table()["actions"])


@functools.lru_cache(maxsize=1)
def _wire_of() -> dict[str, str]:
    return {canonical: old for old, canonical in table()["actions"].items()}


def wire_name(name: str) -> str:
    """The plugin's action id for ``name`` (a canonical name maps to its wire id; any other name is unchanged)."""
    return _wire_of().get(name, name)


def canonical_name(name: str) -> str:
    return table()["actions"].get(name, name)


def param_aliases(name: str) -> dict[str, str]:
    """Old param name -> canonical param name of one action (canonical or wire name)."""
    return dict(table()["params"].get(wire_name(name)) or {})


def present_params(name: str, fields: dict[str, Any]) -> dict[str, Any]:
    """``fields`` (keyed by wire param names) keyed by the canonical names, in the same order."""
    aliases = param_aliases(name)
    return {aliases.get(key, key): value for key, value in fields.items()}


def deprecation(name: str) -> dict[str, str] | None:
    """describe's `deprecated` block of an old (renamed) action name, or None."""
    canonical = table()["actions"].get(name)
    return None if canonical is None else {"replacement": canonical, "removal": REMOVAL}


def action_warning(name: str) -> dict[str, Any] | None:
    canonical = table()["actions"].get(name)
    if canonical is None:
        return None
    return {"code": "ACTION_DEPRECATED",
            "message": f"{name} is an old name, removed in the {REMOVAL} release: use {canonical}",
            "replacement": canonical, "removal": REMOVAL,
            "next": {"mcp": f"etch_exec name={canonical}", "cli": f"etch call {canonical}"}}


def resolve(name: str, params: Any) -> tuple[str, Any, list[dict[str, Any]]]:
    """(wire name, params keyed by wire param names, warnings) for a call of ``name`` (canonical or old) with
    ``params`` (canonical or old param names). Old names carry ACTION_DEPRECATED / PARAM_DEPRECATED; a param given
    under both names is refused. Non-action names and non-object params pass through unchanged."""
    from . import etch_daily
    wire = wire_name(name)
    warnings = [warning for warning in [action_warning(name)] if warning]
    aliases = param_aliases(wire)
    if not aliases or not isinstance(params, dict):
        return wire, params, warnings
    out = {}
    for key, value in params.items():
        canonical = aliases.get(key)
        if canonical is not None:
            if canonical in params:
                raise etch_daily.InputError("ARGUMENT_INVALID",
                                            f"{key} and {canonical} are the same param: pass {canonical} only")
            warnings.append({"code": "PARAM_DEPRECATED",
                             "message": f"param {key} is an old name, removed in the {REMOVAL} release: use "
                                        f"{canonical}", "param": key, "replacement": canonical, "removal": REMOVAL})
        out[key] = value
    wire_of = {canonical: old for old, canonical in aliases.items()}
    return wire, {wire_of.get(key, key): value for key, value in out.items()}, warnings
