"""Per-family self-test cases of `etch upgrade check`.

Every catalogue family that has mutating actions (generated/actions.json) either has a case here or a
``NOT_SELF_TESTABLE`` reason. A case stages its own throwaway copies of the bundled fixtures under
``<run root>\\<family>\\``, runs real etch actions through the plugin (the path an agent uses) and verifies the
result itself: readback through an inspect action, a second apply that must find the first one persisted, or
byte preservation. A case raises ``RuntimeError`` on any failure; ``etch_upgrade.check`` turns that into
``failed(reason)`` for the family.

Writes carry the self-test flag (``Run.job(..., write=True)``): the job request field ``self_test`` names the
run's work dir, so the plugin may let them through while the family is still unqualified, and only for target
paths inside that work dir.
"""
from __future__ import annotations

import json
import re
from dataclasses import dataclass
from typing import TYPE_CHECKING, Any, Callable

if TYPE_CHECKING:
    from .etch_upgrade import Run

#: Bundled public DXF (package data) for the import case.
DXF = "fixtures/dxf/native-import-mm.dxf"
SELFTEST_VARIABLE = "ETCH_SELFTEST_RUN"
SELFTEST_RULE = "ETCH_SELFTEST_WIDTH"

#: Families with writes that one command on any machine cannot qualify: they need maintainer or manual
#: qualification (`etch upgrade qualify --manual ...` or the maintainer list).
NOT_SELF_TESTABLE = {
    "project-state": "approval-bound writer: the self test never mints plan approvals",
    "variant-bom": ("approval-bound writer (design.variant.apply); the direct variant/BOM writers are "
                    "canary-only seeds"),
    "state": "needs an approved schema-migration plan on a stored design IR; no bundled candidate",
}

#: Families whose writers need the private RE overlay build: self-tested (smoke case + routes) when the worker
#: reports the overlay present, otherwise skipped with this reason (never qualified by a public build's self test).
OVERLAY_ONLY = {
    "draftsman": "overlay-only writers (Draftsman documents need the private overlay build)",
}


#: Families the maintainers prove by hand on the release build and put on the maintainer list
#: (``scripts/make_altium_compat_list.py --proven``), with the routes that proof covers and the documented limits.
MAINTAINER_PROVEN = {
    "harness-multiboard": {
        "routes": ["harness.apply", "multiboard.apply", "multiboard.assembly.apply"],
        "limits": ["the self test covers the family only when multi-board writes are on; otherwise the hand proof "
                   "on scratch copies is the evidence"],
    },
    "draftsman": {
        "routes": ["design.draftsman.drawing.plan", "design.draftsman.drawing.apply", "design.draftsman.drawing.export"],
        "limits": ["a new fabrication view draws only the board outline",
                   "Altium prints the drill table's Plated column with fixed Russian yes/no words",
                   "an added sheet keeps Altium's Add Sheet size (A4 landscape) unless the page names a sheet_template"],
    },
    "connectivity": {
        "routes": ["pcb.eco.describe"],
        "limits": ["the family has no write action, so the self test has nothing to run; the hand proof is a live "
                   "pcb.eco.describe on a board copy of the release build"],
    },
    "pcb-state": {
        "routes": ["design.pcb.apply"],
        "limits": ["the self test has no runner for design.pcb.apply (it needs a desired-bundle edit); the hand proof "
                   "is a live pull, plan and apply on a scratch board copy"],
    },
    # The self test NEVER runs scripts. Its canary exception for self-test writes does not cover scripts, and
    # system.script.apply always needs a sealed approval (there is no canary shortcut) plus an allowlist in the
    # instance root, so no route case exists for it. The evidence is a live plan, approval and apply on the
    # release build; ``proof_job`` holds that job id, and make_altium_compat_list.py refuses ``--proven system``
    # while it is empty. Never put a made-up id here.
    "system": {
        "routes": ["system.script.plan", "system.script.apply"],
        "limits": ["the self test never runs scripts: system.script.apply always needs a sealed approval and an "
                   "allowlisted script, so the hand proof is a live plan, approval and apply on the release build"],
        "proof_job": None,
    },
}

class CaseSkipped(RuntimeError):
    """A case that cannot run on this host for a stated reason (``skipped(reason)``, never ``failed``)."""


def contains(value: Any, needle: Any) -> bool:
    """True when ``needle`` appears anywhere in a JSON value (dict keys and values, list items, substrings)."""
    if isinstance(value, dict):
        return any(contains(key, needle) or contains(item, needle) for key, item in value.items())
    if isinstance(value, list):
        return any(contains(item, needle) for item in value)
    if isinstance(needle, str) and isinstance(value, str):
        return needle in value
    return value == needle and type(value) is type(needle)


def _changed(run: "Run", path: str, before: str) -> str:
    after = run.remote_sha256(path)
    if not after or after == before:
        raise RuntimeError(f"{path.rsplit(chr(92), 1)[-1]}: no write on disk (sha256 unchanged)")
    return after


def _system(run: "Run") -> dict[str, dict]:
    from .etch_upgrade import _compile_stage_case, _policy_cases
    cases = _policy_cases(run)
    cases.update(_compile_stage_case(run, run.project("system-compile")))
    project = run.project("system")
    path = project["project"]
    params = {"project_path": path, "expected_sha256": run.hashes[path], "variables": {SELFTEST_VARIABLE: run.stamp}}
    _, evidence = run.job("system_bulk", "bulk.execute",
                          {"operations": [{"action": "project.parameters.apply", "params": params}]}, write=True)
    _changed(run, path, run.hashes[path])
    readback, _ = run.job("system_bulk_readback", "project.parameters.inspect", {"project_path": path})
    if not contains(readback.get("result"), run.stamp):
        raise RuntimeError("bulk.execute: project variable not read back")
    cases["bulk_execute_write"] = {"status": "passed", "evidence_sha256": evidence}
    return cases


def _workspace(run: "Run") -> dict[str, dict]:
    from .etch_upgrade import _sync_case
    cases = _sync_case(run, run.project("workspace-sync"))
    project = run.project("workspace")["project"]
    run.job("workspace_open", "workspace.open_project", {"project_path": project, "compile": False})
    _, evidence = run.job("workspace_close", "workspace.close_project", {"project_path": project}, write=True)
    after, _ = run.job("workspace_readback", "workspace.inspect", {})
    if contains(after.get("result"), project):
        raise RuntimeError("workspace.close_project: the project is still loaded")
    cases["close_project"] = {"status": "passed", "evidence_sha256": evidence}
    return cases


def _pcb(run: "Run") -> dict[str, dict]:
    from .etch_upgrade import _c6_cases
    cases = _c6_cases(run)
    pcb = run.project("pcb")["pcb"]
    _, evidence = run.job("pcb_grids", "pcb.grids.apply",
                          {"path": pcb, "expected_sha256": run.hashes[pcb], "snap_grid_nm": 127000}, write=True)
    _changed(run, pcb, run.hashes[pcb])
    readback, _ = run.job("pcb_grids_readback", "pcb.grids.inspect", {"path": pcb})
    if not contains(readback.get("result"), 127000):
        raise RuntimeError("pcb.grids.apply: snap grid 127000 nm not read back")
    cases["grids_apply"] = {"status": "passed", "evidence_sha256": evidence}
    return cases


def _drill_pair(row: dict) -> dict:
    """A drill pair from pcb.drill_pairs.inspect (camelCase rows) in the snake_case shape pcb.drill_pairs.apply takes."""
    def field(snake: str, camel: str, default=None):
        return row.get(snake, row.get(camel, default))
    return {"start_layer": field("start_layer", "startLayer"), "stop_layer": field("stop_layer", "stopLayer"), "kind": row["kind"],
            "inverted": bool(field("inverted", "inverted", False)), "substack_ids": sorted(field("substack_ids", "substackIds", []))}


def _pcb_construction(run: "Run") -> dict[str, dict]:
    pcb = run.project("pcb-construction")["pcb"]
    before, _ = run.job("drill_pairs_before", "pcb.drill_pairs.inspect", {"path": pcb})
    pairs = (before.get("result") or {}).get("pairs") or []
    if not pairs:
        raise RuntimeError("pcb.drill_pairs.inspect: the fixture board reports no drill pair")
    keep = [_drill_pair(row) for row in pairs]
    _, evidence = run.job("drill_pairs_apply", "pcb.drill_pairs.apply", {
        "path": pcb, "expected_sha256": run.hashes[pcb], "mode": "replace", "allow_replace": True, "pairs": keep},
        write=True)
    after, _ = run.job("drill_pairs_after", "pcb.drill_pairs.inspect", {"path": pcb})
    seen = [_drill_pair(row) for row in (after.get("result") or {}).get("pairs") or []]
    if seen != keep:
        raise RuntimeError(f"pcb.drill_pairs.apply: read back {seen}, wrote {keep}")
    return {"drill_pairs_round_trip": {"status": "passed", "pair_count": len(keep), "evidence_sha256": evidence}}


def _routing(run: "Run") -> dict[str, dict]:
    pcb = run.project("routing")["pcb"]
    rule = {"name": SELFTEST_RULE, "kind": "width", "scope1": "All", "enabled": True,
            "properties": {"min_nm": 127000, "preferred_nm": 254000, "max_nm": 508000}}
    _, evidence = run.job("routing_rule", "pcb.routing.constraints.apply",
                          {"path": pcb, "expected_sha256": run.hashes[pcb], "rules": [rule]}, write=True)
    current = _changed(run, pcb, run.hashes[pcb])
    # Persistence: the same rule again, without allow_replace, must find the first one on the reopened board.
    again, _ = run.job("routing_rule_again", "pcb.routing.constraints.apply",
                       {"path": pcb, "expected_sha256": current, "rules": [rule]}, write=True,
                       expect_error="PCB_RULES_APPLY_ROLLED_BACK")
    if ((again.get("error") or {}).get("details") or {}).get("code") != "RULE_EXISTS":
        raise RuntimeError(f"pcb.routing.constraints.apply: the second apply rolled back for another reason: {again.get('error')}")
    if run.remote_sha256(pcb) != current:
        raise RuntimeError("pcb.routing.constraints.apply: the rolled-back second apply changed the board")
    return {"routing_constraint_apply": {"status": "passed", "evidence_sha256": evidence}}


def _validation(run: "Run") -> dict[str, dict]:
    pcb = run.project("validation")["pcb"]
    _, evidence = run.job("testpoints", "pcb.testpoints.allocate", {
        "path": pcb, "expected_sha256": run.hashes[pcb], "net_names": ["GND"], "allow_component_pads": True}, write=True)
    readback, _ = run.job("testpoints_readback", "pcb.testpoints.inspect", {"path": pcb})
    if not contains(readback.get("result"), "GND"):
        raise RuntimeError("pcb.testpoints.allocate: no GND testpoint read back")
    return {"testpoints_allocate": {"status": "passed", "evidence_sha256": evidence}}


def _pcb_state(run: "Run") -> dict[str, dict]:
    pcb = run.project("pcb-state")["pcb"]
    folder = run.folder("pcb-state")
    job, evidence = run.job("validate_placement", "pcb.components.validate_placement", {
        "path": pcb, "designators": ["U1"], "drc_report_path": rf"{folder}\placement-drc.html", "artifact_path": rf"{folder}\placement.json",
        "capture_output_directory": rf"{folder}\captures", "views": ["2d"], "width": 800, "height": 600}, write=True)
    if run.remote_sha256(pcb) != run.hashes[pcb]:
        raise RuntimeError("pcb.components.validate_placement changed the board it only validates")
    return {"validate_placement": {"status": "passed", "evidence_sha256": evidence}}


def _import_export(run: "Run") -> dict[str, dict]:
    from .etch_upgrade import fixture
    pcb = run.project("import-export")["pcb"]
    dxf = run.stage(fixture(DXF), r"import-export\native-import-mm.dxf")
    _, evidence = run.job("pcb_import_dxf", "pcb.import", {
        "path": pcb, "expected_sha256": run.hashes[pcb], "format": "dxf", "source_path": dxf, "units": "Millimeter",
        "layer_map": {"OUTLINE": "Mechanical 1", "MARKING": "Top Overlay"}}, write=True)
    _changed(run, pcb, run.hashes[pcb])
    return {"dxf_import": {"status": "passed", "evidence_sha256": evidence}}


def _project(run: "Run") -> dict[str, dict]:
    path = run.project("project")["project"]
    _, evidence = run.job("project_parameters", "project.parameters.apply", {
        "project_path": path, "expected_sha256": run.hashes[path], "variables": {SELFTEST_VARIABLE: run.stamp}}, write=True)
    _changed(run, path, run.hashes[path])
    readback, _ = run.job("project_parameters_readback", "project.parameters.inspect", {"project_path": path})
    if not contains(readback.get("result"), run.stamp):
        raise RuntimeError("project.parameters.apply: variable not read back")
    return {"project_parameters_apply": {"status": "passed", "evidence_sha256": evidence}}


def _schematic(run: "Run") -> dict[str, dict]:
    sheet = run.project("schematic")["sch"]
    applied, evidence = run.job("set_sheet", "schematic.document.set-sheet",
                          {"path": sheet, "expected_sha256": run.hashes[sheet], "style": "A3"}, write=True)
    _changed(run, sheet, run.hashes[sheet])
    # set-sheet reads the sheet back from the saved document (no read action reports the style); the disk hash moved.
    style = ((applied.get("result") or {}).get("sheet") or {}).get("sheet_style")
    if style != "eSheetA3":
        raise RuntimeError(f"schematic.document.set-sheet: read back sheet style {style!r}, wrote A3")
    # Update From Libraries: a library made from the sheet's own project must plan no symbol or model update
    # (instance parameter values may differ: Altium keeps one symbol per library reference).
    library = rf"{run.folder('schematic')}\etch-selftest-made.SchLib"
    run.job("library_make", "schematic.library.make", {"path": sheet, "output_path": library}, write=True)
    if not run.remote_sha256(library):
        raise RuntimeError("schematic.library.make: no SchLib on disk")
    planned, plan_evidence = run.job("parts_update_plan", "schematic.parts_update.plan",
                                     {"path": sheet, "library_path": library, "expected_sha256": run.remote_sha256(sheet)})
    operations = (((planned.get("result") or {}).get("plan") or {}).get("operations"))
    if not isinstance(operations, list) or any(set(op.get("changes") or {}) - {"parameters"} for op in operations):
        raise RuntimeError(f"schematic.parts_update.plan: a library made from the design planned updates: {operations!r}")
    return {"sheet_style_apply": {"status": "passed", "evidence_sha256": evidence},
            "parts_update_plan": {"status": "passed", "evidence_sha256": plan_evidence}}


def _library(run: "Run") -> dict[str, dict]:
    path = rf"{run.folder('library')}\etch-selftest.SchLib"
    _, evidence = run.job("library_initialize", "library.initialize", {"path": path}, write=True)
    if not run.remote_sha256(path):
        raise RuntimeError("library.initialize: no SchLib on disk")
    run.job("library_readback", "library.inspect", {"path": path})
    return {"library_initialize": {"status": "passed", "evidence_sha256": evidence}}


def _library_state(run: "Run") -> dict[str, dict]:
    from .etch_upgrade import RENDER_PCBLIB, fixture
    library = run.stage(fixture(RENDER_PCBLIB), r"library-state\recover.PcbLib")
    job, evidence = run.job("library_recover", "library.recover", {"path": library}, write=True)
    if run.remote_sha256(library) != run.hashes[library]:
        raise RuntimeError("library.recover changed a library without an interrupted transaction")
    return {"library_recover_clean": {"status": "passed", "evidence_sha256": evidence}}


def _output(run: "Run") -> dict[str, dict]:
    path = run.project("output")["project"]
    bom = rf"{run.folder('output')}\NODEMCU_ESP12.BomDoc"
    _, evidence = run.job("activebom_create", "outjob.activebom.create",
                          {"project_path": path, "bom_path": bom, "expected_project_sha256": run.hashes[path]}, write=True)
    _changed(run, path, run.hashes[path])
    if not run.remote_sha256(bom):
        raise RuntimeError("outjob.activebom.create: no BomDoc on disk")
    return {"activebom_create": {"status": "passed", "evidence_sha256": evidence}}


def _sync(run: "Run") -> dict[str, dict]:
    pcb = run.project("sync")["pcb"]
    _, evidence = run.job("mutation_guard", "sync.mutation_guard.probe", {"path": pcb}, write=True)
    if run.remote_sha256(pcb) != run.hashes[pcb]:
        raise RuntimeError("sync.mutation_guard.probe changed the candidate")
    return {"mutation_guard_probe": {"status": "passed", "evidence_sha256": evidence}}


def _vcs(run: "Run") -> dict[str, dict]:
    staged = run.project("vcs")
    files = [staged["project"], staged["pcb"], staged["sch"]]
    _, evidence = run.job("vcs_initialize", "vcs.initialize", {
        "project_path": staged["project"], "files": files, "initial_commit_message": "etch self test"}, write=True)
    readback, _ = run.job("vcs_readback", "vcs.inspect", {"project_path": staged["project"]})
    if not contains(readback.get("result"), "NODEMCU_ESP12.PcbDoc"):
        raise RuntimeError("vcs.initialize: the committed board is not in the repository status")
    return {"vcs_initialize": {"status": "passed", "evidence_sha256": evidence}}


def _design_state(run: "Run") -> dict[str, dict]:
    path = run.project("design-state")["project"]
    folder = run.folder("design-state")
    observed, _ = run.job("state_inspect", "design.state.inspect",
                          {"project_path": path, "artifact_path": rf"{folder}\observed.json"})
    desired = run.local / "design-state-desired.json"
    desired.write_text(json.dumps(run.artifact(observed, "design_state_observed"), sort_keys=True), encoding="utf-8")
    desired_native = run.stage(desired, r"design-state\desired.json")
    planned, _ = run.job("state_plan", "design.state.plan", {"project_path": path, "desired_state_path": desired_native})
    plan = planned.get("result") or {}
    params = {"project_path": path, "desired_state_path": desired_native, "expected_plan_hash": plan.get("plan_hash")}
    if plan.get("change_set") is not None:
        params["change_set"] = plan["change_set"]
    _, evidence = run.job("state_apply", "design.state.apply", params, write=True)
    again, _ = run.job("state_replan", "design.state.plan", {"project_path": path, "desired_state_path": desired_native})
    if ((again.get("result") or {}).get("change_set") or {}).get("operations"):
        raise RuntimeError("design.state.apply: the second plan is not empty")
    return {"state_converge": {"status": "passed", "evidence_sha256": evidence}}


def _render(run: "Run") -> dict[str, dict]:
    from .etch_upgrade import _render_cases, _svg_scene_case
    cases = _render_cases(run)
    cases.update(_svg_scene_case(run))
    return cases


def _multiboard(run: "Run") -> dict[str, dict]:
    """A two-board multi-board project from scratch (no template): PrjMbd, MbsDoc and MbaDoc made by Altium, both
    child projects members after a reload, import run; read back through multiboard.inspect and
    multiboard.assembly.inspect."""
    from .etch_upgrade import _nodemcu
    folder = run.folder("harness-multiboard")
    children = []
    for board in ("BOARD_A", "BOARD_B"):
        for suffix in ("SchDoc", "PcbDoc"):
            run.stage(_nodemcu(f"NODEMCU_ESP12.{suffix}"), rf"harness-multiboard\{board}\NODEMCU_ESP12.{suffix}")
        children.append(run.stage(_nodemcu("NODEMCU_ESP12.PrjPCB"), rf"harness-multiboard\{board}\{board}.PrjPcb"))
    project = rf"{folder}\system\SELFTEST.PrjMbd"
    system, assembly = rf"{folder}\system\SELFTEST.MbsDoc", rf"{folder}\system\SELFTEST.MbaDoc"
    try:
        created, evidence = run.job("multiboard_create", "multiboard.project.create", {
            "project_path": project, "child_projects": children, "assembly_path": assembly}, write=True)
    except RuntimeError as error:
        if "MULTIBOARD_WRITES_DISABLED" in str(error):
            raise CaseSkipped("multi-board writes are off on this host (server.json multiboardWritesEnabled)") from error
        raise
    readback, _ = run.job("multiboard_readback", "multiboard.inspect", {"path": system})
    if not isinstance((readback.get("result") or {}).get("modules"), list):
        raise RuntimeError("multiboard.project.create: the new MbsDoc does not read back")
    members = (created.get("result") or {}).get("members") or []
    if len(members) != 4 or not all(row.get("member") for row in members):
        raise RuntimeError(f"multiboard.project.create: project membership not read back after reload: {members}")
    parts, _ = run.job("multiboard_assembly_readback", "multiboard.assembly.inspect", {"path": assembly})
    if (parts.get("result") or {}).get("part_count") != 2:
        raise RuntimeError("multiboard.project.create: the MbaDoc does not read back 2 board parts")
    return {"multiboard_project_create": {"status": "passed", "members": len(members), "evidence_sha256": evidence}}


DRAFTING = ("design.draftsman.drawing.plan", "design.draftsman.drawing.apply")


def _drawing_round_trip(run: "Run", name: str, items: list[dict]) -> tuple[str, dict[str, str], str]:
    """A new Draftsman drawing of the staged NodeMCU board with ``items`` on one sheet: plan, hash-bound apply
    (candidate target: no approval), then an empty re-plan after the apply's save/reopen. Returns (drawing, staged
    project paths, apply evidence)."""
    staged = run.project(name)
    folder = run.folder(name)
    drawing = rf"{folder}\NODEMCU_ESP12.PcbDwf"
    spec = {"path": drawing, "project_path": staged["project"], "pcb_path": staged["pcb"],
            "desired": {"schema": "org.etch.draftsman-drawing", "version": "1.0.0", "pages": [{"items": items}]}}
    plan, _ = run.job(f"{name}_plan", DRAFTING[0], spec)
    planned = plan.get("result") or {}
    if not planned.get("operations") or not planned.get("plan_hash"):
        raise RuntimeError(f"{DRAFTING[0]}: a new drawing planned no operations or no plan_hash")
    applied, evidence = run.job(f"{name}_apply", DRAFTING[1], {
        **spec, "expected_plan_hash": planned["plan_hash"], "journal_path": rf"{folder}\drawing\journal.json",
        "receipt_path": rf"{folder}\drawing\receipt.json"}, write=True)
    result = applied.get("result") or {}
    if result.get("status") != "converged" or result.get("second_plan_empty") is not True:
        raise RuntimeError(f"{DRAFTING[1]}: status {result.get('status')!r}, second_plan_empty {result.get('second_plan_empty')!r}")
    replan, _ = run.job(f"{name}_replan", DRAFTING[0], spec)
    if (replan.get("result") or {}).get("operations"):
        raise RuntimeError(f"{DRAFTING[1]}: the applied drawing does not re-plan empty")
    return drawing, staged, evidence


def _draftsman(run: "Run") -> dict[str, dict]:
    """Smoke case: a new drawing with one note (no board view), plan/apply/empty re-plan."""
    _, _, evidence = _drawing_round_trip(run, "draftsman", [{"kind": "note", "lines": ["ETCH SELF TEST"]}])
    return {"draftsman_drawing_note": {"status": "passed", "evidence_sha256": evidence}}


@dataclass(frozen=True)
class FamilyCase:
    family: str
    label: str
    actions: tuple[str, ...]          # every action the case submits (an `incompatible` one skips the case)
    run: Callable[["Run"], dict[str, dict]]


CASES: tuple[FamilyCase, ...] = (
    FamilyCase("system", "process policy, compile stage, bulk write",
               ("system.process_policy.inspect", "bulk.execute", "project.parameters.apply", "project.parameters.inspect"), _system),
    FamilyCase("workspace", "sync cold compare, close project",
               ("design.sync.check", "workspace.open_project", "workspace.close_project", "workspace.inspect"), _workspace),
    FamilyCase("render", "render cold hash, RenderToDC bounds, svg scene",
               ("render.library", "render.schdoc.vector.probe"), _render),
    FamilyCase("pcb", "query/distance/highlight answers, grids write",
               ("pcb.query", "sch.query", "pcb.geometry.distance", "render.document", "workspace.show_document",
                "workspace.close_document", "pcb.grids.apply", "pcb.grids.inspect"), _pcb),
    FamilyCase("pcb-construction", "drill pair round trip", ("pcb.drill_pairs.inspect", "pcb.drill_pairs.apply"), _pcb_construction),
    FamilyCase("routing", "width constraint write + persistence", ("pcb.routing.constraints.apply",), _routing),
    FamilyCase("validation", "testpoint allocation", ("pcb.testpoints.allocate", "pcb.testpoints.inspect"), _validation),
    FamilyCase("pcb-state", "placement validation", ("pcb.components.validate_placement",), _pcb_state),
    FamilyCase("import-export", "DXF import", ("pcb.import",), _import_export),
    FamilyCase("project", "project variable write", ("project.parameters.apply", "project.parameters.inspect"), _project),
    FamilyCase("schematic", "sheet style write", ("schematic.document.set-sheet", "schematic.inspect"), _schematic),
    FamilyCase("library", "new SchLib", ("library.initialize", "library.inspect"), _library),
    FamilyCase("library-state", "recover on a clean library", ("library.recover",), _library_state),
    FamilyCase("output", "ActiveBOM create", ("outjob.activebom.create",), _output),
    FamilyCase("sync", "mutation guard probe", ("sync.mutation_guard.probe",), _sync),
    FamilyCase("vcs", "local repository", ("vcs.initialize", "vcs.inspect"), _vcs),
    FamilyCase("harness-multiboard", "multi-board project from scratch (no template), import, readback",
               ("multiboard.project.create", "multiboard.inspect", "multiboard.assembly.inspect"), _multiboard),
    FamilyCase("draftsman", "new drawing with a note: plan, apply, empty re-plan", DRAFTING, _draftsman),
    FamilyCase("design-state", "inspect, plan, apply, empty re-plan",
               ("design.state.inspect", "design.state.plan", "design.state.apply"), _design_state),
)



# --------------------------------------------------------------------------- native write routes
# One family case above is a smoke test: it proves one small write. A family's actions often reach Altium through
# several distinct native write routes (an OutJob run, a STEP export, an ECO, a desired-state apply), and one route
# can break on a new Altium build while another still works. So a family is qualified only when its smoke case AND
# every route case below that names the family passed. A route without a runner (``run is None``) has no self test
# yet: its family stays unqualified by the self test (``skipped``, never ``passed``) and needs the maintainer list.
# To add a route: one RouteCase line in ROUTES (and its runner); the receipt key is the route id.

#: Managed prefix and id of the routing-topology route case.
ROUTE_PREFIX, ROUTE_TRACK = "ETCHST", "SELFTEST01"
_COPPER_GERBER = re.compile(r"\.(GTL|GBL|G\d+|GP\d+)$", re.IGNORECASE)
_NC_DRILL = re.compile(r"(\.DRL|\.DRR|RoundHoles\.TXT|SlotHoles\.TXT)$", re.IGNORECASE)
_PICK_PLACE = re.compile(r"pick ?place|\.pnp$", re.IGNORECASE)


@dataclass(frozen=True)
class RouteCase:
    route: str                        # stable id; the receipt key (``routes.<route>``)
    family: str
    label: str
    actions: tuple[str, ...]          # every action the route case submits (an `incompatible` one skips the route)
    run: Callable[["Run"], dict[str, dict]] | None
    pending: str = ""                 # why there is no runner yet (``run is None``)
    blocked: str = ""                 # a known host finding that stops the runner: skipped as expected-blocked


def _route_input(key: str):
    """A site-provided route input (etch_upgrade.ROUTE_INPUTS); CaseSkipped when it is not configured."""
    from .etch_upgrade import canary_input
    try:
        return canary_input(key)
    except FileNotFoundError as error:
        raise CaseSkipped(f"route input missing: {error}") from error


def _file_names(job: dict) -> list[str]:
    return [str(item.get("path") or "").rsplit("\\", 1)[-1] for item in (job.get("result") or {}).get("files") or []
            if isinstance(item, dict)]


def _outjob(run: "Run", name: str, project: str, outjob: str, outputs: list[dict]) -> dict:
    """Make the throwaway OutJob ``outjob`` with ``outputs`` in the staged project (outjob.outputs.apply creates it,
    attaches it and adds the outputs), then prove the apply is idempotent: a second apply writes nothing."""
    params = {"project_path": project, "path": outjob, "outputs": outputs}
    job, _ = run.job(f"{name}_outjob", "outjob.outputs.apply", params, write=True)
    applied = (job.get("result") or {}).get("applied") or {}
    if (job.get("result") or {}).get("status") != "applied" or not applied.get("outjob_sha256"):
        raise RuntimeError(f"outjob.outputs.apply: OutJob not created ({(job.get('result') or {}).get('status')})")
    again, _ = run.job(f"{name}_outjob_again", "outjob.outputs.apply",
                       {**params, "expected_sha256": applied["outjob_sha256"]}, write=True)
    if (again.get("result") or {}).get("status") != "unchanged" or run.remote_sha256(outjob) != applied["outjob_sha256"]:
        raise RuntimeError("outjob.outputs.apply: the second apply was not a no-op")
    return applied


def _route_outjob_run(run: "Run") -> dict[str, dict]:
    """outjob.run of an OutJob the self test makes (outjob.outputs.apply): a fabrication container (copper Gerber +
    NC drill) and an assembly container (pick and place)."""
    staged = run.project("route-outjob-run")
    folder = run.folder("route-outjob-run")
    outjob = rf"{folder}\Selftest.OutJob"
    _outjob(run, "outjob_run", staged["project"], outjob, [
        {"kind": "gerber", "container": "Fabrication"}, {"kind": "nc-drill", "container": "Fabrication"},
        {"kind": "pick-place", "container": "AssemblyData"}])
    cases = {}
    for role, medium, wanted in (
            ("Fabrication", "Fabrication", {"copper Gerber": _COPPER_GERBER, "NC drill": _NC_DRILL}),
            ("Assembly", "AssemblyData", {"pick and place": _PICK_PLACE})):
        job, evidence = run.job(f"outjob_run_{role.lower()}", "outjob.run", {
            "project_path": staged["project"], "path": outjob, "output_directory": rf"{folder}\out-{medium}",
            "output_kind": "folder", "output_medium": medium, "overwrite_existing": True, "open_output": False}, write=True)
        names = _file_names(job)
        missing = sorted(label for label, pattern in wanted.items() if not any(pattern.search(name) for name in names))
        if missing:
            raise RuntimeError(f"outjob.run {role} medium {medium}: no {', '.join(missing)} file among {names[:12]}")
        cases[f"outjob_run_{role.lower()}"] = {"status": "passed", "files": len(names), "evidence_sha256": evidence}
    return cases


def _route_board_step(run: "Run") -> dict[str, dict]:
    """Board STEP through the ExportSTEP output of an OutJob the self test makes (pcb.mcad.export_step); the file must
    be a STEP file with at least one product."""
    staged = run.project("route-board-step")
    folder = run.folder("route-board-step")
    outjob = rf"{folder}\Assembly.OutJob"
    _outjob(run, "board_step", staged["project"], outjob, [{"kind": "step", "container": "AssemblyData"}])
    job, evidence = run.job("board_step", "pcb.mcad.export_step", {
        "project_path": staged["project"], "outjob_path": outjob, "output_directory": rf"{folder}\step"}, write=True)
    files = [item for item in (job.get("result") or {}).get("files") or []
             if isinstance(item, dict) and str(item.get("path") or "").lower().endswith((".step", ".stp"))]
    if not files:
        raise RuntimeError("pcb.mcad.export_step: no STEP file in the result")
    target = run.local / "board.step"
    run.bridge.download_artifact(str(files[0]["path"]), files[0]["sha256"], target)
    text = target.read_text(encoding="latin-1", errors="replace")
    if not text.startswith("ISO-10303-21") or "PRODUCT(" not in text.replace(" ", ""):
        raise RuntimeError("pcb.mcad.export_step: the file is not a STEP file with a product")
    return {"board_step_export": {"status": "passed", "bytes": len(text), "evidence_sha256": evidence}}


def _route_topology(run: "Run") -> dict[str, dict]:
    """pcb.routing.topology.apply: create one managed track, read it back, delete it, read back its absence."""
    pcb = run.project("route-topology")["pcb"]
    track = {"id": ROUTE_TRACK, "family": "track", "properties": {
        "layer": "Top Layer", "start_nm": [5_000_000, 5_000_000], "end_nm": [25_000_000, 5_000_000],
        "width_nm": 250_000, "locked": False}}
    base = {"path": pcb, "managed_prefix": ROUTE_PREFIX, "reconnect": []}
    job, evidence = run.job("topology_create", "pcb.routing.topology.apply",
                            {**base, "expected_sha256": run.hashes[pcb], "routes": [track]}, write=True)
    created = _changed(run, pcb, run.hashes[pcb])
    # Altium keeps no etch id on a track: the plugin reports the ownership index (UnionIndex) it gave the new route,
    # and the readback lists routes by that index (stable_id is Altium-derived).
    owner = next((row.get("ownership_index") for row in (job.get("result") or {}).get("changes") or []
                  if isinstance(row, dict) and row.get("id") == ROUTE_TRACK), None)
    if owner is None:
        raise RuntimeError("pcb.routing.topology.apply: no ownership index reported for the new track")
    readback, _ = run.job("topology_readback", "pcb.routing.topology.inspect", {"path": pcb, "managed_prefix": ROUTE_PREFIX})
    if not any(row.get("ownership_index") == owner for row in (readback.get("result") or {}).get("routes") or []):
        raise RuntimeError("pcb.routing.topology.apply: the managed track is not read back")
    run.job("topology_delete", "pcb.routing.topology.apply", {**base, "expected_sha256": created, "routes": []}, write=True)
    _changed(run, pcb, created)
    gone, _ = run.job("topology_gone", "pcb.routing.topology.inspect", {"path": pcb, "managed_prefix": ROUTE_PREFIX})
    if any(row.get("ownership_index") == owner for row in (gone.get("result") or {}).get("routes") or []):
        raise RuntimeError("pcb.routing.topology.apply: the deleted managed track is still read back")
    return {"routing_topology_round_trip": {"status": "passed", "evidence_sha256": evidence}}


def _route_rules_import(run: "Run") -> dict[str, dict]:
    """pcb.rules.import (Altium's Rules Editor import, add-replace) of a .RUL file: the site file when one is set,
    else the staged board's own rules exported by Altium (pcb.rules.export). The board must read back the same rule
    names it had before."""
    pcb = run.project("route-rules-import")["pcb"]
    try:
        rules = run.stage(_route_input("rules"), r"route-rules-import\selftest.RUL")
        rules_sha256, expected_names = run.hashes[rules], None
    except CaseSkipped:
        rules = rf"{run.folder('route-rules-import')}\exported.RUL"
        try:
            exported, _ = run.job("rules_export", "pcb.rules.export",
                                  {"path": pcb, "expected_sha256": run.hashes[pcb], "rules_file": rules})
        except RuntimeError as error:
            raise CaseSkipped(f"no rules input: no site .RUL set and the export failed ({error})") from error
        result = exported.get("result") or {}
        rules_sha256, expected_names = result["rules_file_sha256"], result["rule_names"]
    params = {"path": pcb, "expected_sha256": run.hashes[pcb], "rules_file": rules,
              "expected_rules_file_sha256": rules_sha256, "mode": "add-replace"}
    job, evidence = run.job("rules_import", "pcb.rules.import", params, write=True)
    result = job.get("result") or {}
    if expected_names is not None and sorted((result.get("rules_after") or {}).get("names") or []) != sorted(expected_names):
        raise RuntimeError("pcb.rules.import: the board's rule names changed on re-importing its own rules")
    return {"rules_import": {"status": "passed", "evidence_sha256": evidence}}


def _route_silkscreen(run: "Run") -> dict[str, dict]:
    """pcb.silkscreen.apply: designator autoposition of one part, read back by an all-noop re-plan after save/reopen."""
    pcb = run.project("route-silkscreen")["pcb"]
    silk = {"designator": "top-center", "components": ["C1"]}
    _, evidence = run.job("silkscreen_apply", "pcb.silkscreen.apply",
                          {"path": pcb, "expected_sha256": run.hashes[pcb], **silk}, write=True)
    _changed(run, pcb, run.hashes[pcb])
    replan, _ = run.job("silkscreen_replan", "pcb.silkscreen.plan", {"path": pcb, **silk})
    if any(change.get("op") != "noop" for change in (replan.get("result") or {}).get("changes") or []):
        raise RuntimeError("pcb.silkscreen.apply: the autoposition was not read back after save/reopen")
    return {"silkscreen_apply": {"status": "passed", "evidence_sha256": evidence}}


def _route_unions(run: "Run") -> dict[str, dict]:
    """pcb.unions.create: one native simple union from two free tracks, read back after save/reopen."""
    pcb = run.project("route-unions")["pcb"]
    routes, _ = run.job("unions_routes", "pcb.routing.topology.inspect", {"path": pcb, "copper_only": True})
    free = [row["stable_id"] for row in (routes.get("result") or {}).get("routes") or []
            if row.get("family") == "track" and not row.get("ownership_index") and row.get("stable_id")][:2]
    if len(free) != 2:
        raise RuntimeError("pcb.routing.topology.inspect: the fixture board has no two free tracks")
    created, evidence = run.job("unions_create", "pcb.unions.create",
                                {"path": pcb, "expected_sha256": run.hashes[pcb], "stable_ids": free}, write=True)
    result = created.get("result") or {}
    if result.get("persisted_union_indexes") != [result.get("union_index")]:
        raise RuntimeError(f"pcb.unions.create: union {result.get('union_index')} read back as {result.get('persisted_union_indexes')}")
    return {"unions_create": {"status": "passed", "evidence_sha256": evidence}}


def _route_eco(run: "Run") -> dict[str, dict]:
    """pcb.eco_from_schematic (plan_now) on the staged NodeMCU project: the public fixture has 8 schematic -> PCB
    differences. Runs without an approval only through the plugin's self-test canary exemption (files
    etch staged into this run's work dir); then a fresh plan must select nothing."""
    staged = run.project("route-eco")
    folder = run.folder("route-eco")
    project, pcb = staged["project"], staged["pcb"]
    job, evidence = run.job("eco_apply", "pcb.eco_from_schematic", {
        "project_path": project, "pcb_path": pcb, "expected_project_sha256": run.hashes[project],
        "expected_pcb_sha256": run.hashes[pcb], "plan_now": True, "plan_path": rf"{folder}\eco\plan.json",
        "report_path": rf"{folder}\eco\compare.txt", "journal_path": rf"{folder}\eco\journal.json",
        "receipt_path": rf"{folder}\eco\receipt.json", "second_report_path": rf"{folder}\eco\second-compare.txt"}, write=True)
    result = job.get("result") or {}
    if result.get("status") != "converged":
        raise RuntimeError(f"pcb.eco_from_schematic: status {result.get('status')!r}, not converged")
    _changed(run, pcb, run.hashes[pcb])
    again, _ = run.job("eco_replan", "pcb.eco.plan", {
        "project_path": project, "pcb_path": pcb, "expected_project_sha256": run.remote_sha256(project),
        "expected_pcb_sha256": run.remote_sha256(pcb), "plan_path": rf"{folder}\eco\replan.json",
        "report_path": rf"{folder}\eco\recompare.txt"})
    left = (again.get("result") or {}).get("selected_operation_count")
    if left is None or left:
        raise RuntimeError(f"pcb.eco_from_schematic: the second plan selects {left!r} change(s), expected 0")
    return {"eco_apply": {"status": "passed", "evidence_sha256": evidence}}


#: xSignal / snippet names the 1.8.9 route cases create (all inside the run's throwaway work dir).
ROUTE_XSIGNAL, ROUTE_SNIPPET = "ETCH_SELFTEST_XSIG_{net}", "ETCH_SELFTEST_SNIPPET"


def _route_xsignals(run: "Run") -> dict[str, dict]:
    """pcb.xsignals.apply: xSignals C1 -> U1 (one per single-pin shared net) planned, applied, read back by an empty
    re-plan after save/reopen, then deleted again (present: false) with an empty re-plan of the delete."""
    pcb = run.project("route-xsignals")["pcb"]
    spec = {"between_components": [{"source": "C1", "destinations": ["U1"], "name_template": ROUTE_XSIGNAL}]}
    plan, _ = run.job("xsignals_plan", "pcb.xsignals.plan", {"path": pcb, **spec})
    result = plan.get("result") or {}
    names = [change.get("name") for change in (result.get("plan") or {}).get("xsignals") or [] if change.get("op") == "create"]
    if result.get("status") != "planned" or not names:
        raise RuntimeError(f"pcb.xsignals.plan: status {result.get('status')!r}, {len(names)} create(s); the fixture needs "
                           "a single-pin net shared by C1 and U1")
    applied, evidence = run.job("xsignals_apply", "pcb.xsignals.apply",
                                {"path": pcb, "expected_sha256": run.hashes[pcb], **spec}, write=True)
    result = applied.get("result") or {}
    if result.get("status") != "applied" or result.get("replan_change_count") != 0:
        raise RuntimeError(f"pcb.xsignals.apply: status {result.get('status')!r}, re-plan {result.get('replan_change_count')!r} change(s)")
    after = _changed(run, pcb, run.hashes[pcb])
    replan, _ = run.job("xsignals_replan", "pcb.xsignals.plan", {"path": pcb, **spec})
    if (replan.get("result") or {}).get("status") != "noop":
        raise RuntimeError("pcb.xsignals.apply: the xSignals were not read back after save/reopen (re-plan not noop)")
    gone = {"xsignals": [{"name": name, "present": False} for name in names]}
    run.job("xsignals_delete", "pcb.xsignals.apply", {"path": pcb, "expected_sha256": after, **gone}, write=True)
    left, _ = run.job("xsignals_delete_replan", "pcb.xsignals.plan", {"path": pcb, **gone})
    if (left.get("result") or {}).get("status") != "noop":
        raise RuntimeError("pcb.xsignals.apply: the created xSignals were not deleted again")
    return {"xsignals_apply": {"status": "passed", "evidence_sha256": evidence}}


def _route_fanout(run: "Run") -> dict[str, dict]:
    """pcb.routing.fanout.apply: the shipped apply refuses before any change (FANOUT_APPLY_NO_COPPER: Altium's
    PCB:Fanout made no copper live); the case proves the refusal and a byte-unchanged board. It fails as soon as
    the apply is enabled, so that change must come with a real copper case."""
    pcb = run.project("route-fanout")["pcb"]
    spec = {"path": pcb, "components": ["C1"]}
    run.job("fanout_plan", "pcb.routing.fanout.plan", spec)
    _, evidence = run.job("fanout_apply", "pcb.routing.fanout.apply",
                          {**spec, "expected_sha256": run.hashes[pcb], "managed_prefix": ROUTE_PREFIX, "id": "fanout-c1"},
                          expect_error="FANOUT_APPLY_NO_COPPER", write=True)
    if run.remote_sha256(pcb) != run.hashes[pcb]:
        raise RuntimeError("pcb.routing.fanout.apply: the refused apply changed the board")
    return {"fanout_apply_refused": {"status": "passed", "evidence_sha256": evidence}}


def _route_snippet(run: "Run") -> dict[str, dict]:
    """design.snippet.create.apply + design.snippet.place.apply: a snippet of C1 made from the staged sheet (source
    byte-unchanged; a second create refuses SNIPPET_EXISTS), then placed into the sheet with designators reset; the
    re-plan after save/reopen must be noop and the snippet file stays unchanged."""
    sheet = run.project("route-snippet")["sch"]
    folder = run.make_folder(r"route-snippet\snippets")     # the plugin requires an existing snippet folder
    create = {"path": sheet, "designators": ["C1"], "snippet_dir": folder, "name": ROUTE_SNIPPET}
    run.job("snippet_create_plan", "design.snippet.create.plan", create)
    made, created = run.job("snippet_create", "design.snippet.create.apply",
                            {**create, "expected_sha256": run.hashes[sheet]}, write=True)
    result = made.get("result") or {}
    snippet = result.get("snippet")
    if result.get("status") != "created" or not snippet or str(result.get("source_sha256_after")).lower() != run.hashes[sheet]:
        raise RuntimeError(f"design.snippet.create.apply: status {result.get('status')!r}, snippet {snippet!r}, source changed?")
    run.job("snippet_create_again", "design.snippet.create.apply", {**create, "expected_sha256": run.hashes[sheet]},
            expect_error="SNIPPET_EXISTS", write=True)
    place = {"path": sheet, "snippet": snippet, "at_mm": [20.0, 20.0], "designators": "reset"}
    plan, _ = run.job("snippet_place_plan", "design.snippet.place.plan", place)
    if (plan.get("result") or {}).get("status") != "planned":
        raise RuntimeError(f"design.snippet.place.plan: status {(plan.get('result') or {}).get('status')!r}, expected planned")
    placed, evidence = run.job("snippet_place", "design.snippet.place.apply",
                               {**place, "expected_sha256": run.hashes[sheet]}, write=True)
    result = placed.get("result") or {}
    if result.get("status") != "applied" or not result.get("snippet_unchanged"):
        raise RuntimeError(f"design.snippet.place.apply: status {result.get('status')!r}, snippet_unchanged {result.get('snippet_unchanged')!r}")
    _changed(run, sheet, run.hashes[sheet])
    replan, _ = run.job("snippet_place_replan", "design.snippet.place.plan", place)
    if (replan.get("result") or {}).get("status") != "noop":
        raise RuntimeError("design.snippet.place.apply: the placed snippet was not read back after save/reopen (re-plan not noop)")
    return {"snippet_create_apply": {"status": "passed", "evidence_sha256": created},
            "snippet_place_apply": {"status": "passed", "evidence_sha256": evidence}}


#: Stable ids / names the schematic, harness and library route cases create and delete again.
ROUTE_LABEL, ROUTE_HARNESS, ROUTE_FOOTPRINT = "ETCH-SELFTEST-LABEL", "ETCH-SELFTEST-HARNESS", "ETCH_SELFTEST_FP"


def _schematic_round_trip(run: "Run", name: str, action: str, operation: dict, needle: str) -> str:
    """Create one object with ``action`` on a staged SchDoc, read it back, delete it, read back its absence."""
    sheet = run.project(f"route-{name}")["sch"]
    _, evidence = run.job(f"{name}_create", action, {"path": sheet, "expected_sha256": run.hashes[sheet],
                                                      "operations": [operation]}, write=True)
    created = _changed(run, sheet, run.hashes[sheet])
    readback, _ = run.job(f"{name}_readback", "schematic.inspect", {"path": sheet, "include_primitives": True})
    if not contains(readback.get("result"), needle):
        raise RuntimeError(f"{action}: the new {operation['kind']} is not read back")
    run.job(f"{name}_delete", action, {"path": sheet, "expected_sha256": created, "allow_delete": True, "operations": [
        {"action": "delete", "stable_id": operation["stable_id"], "kind": operation["kind"]}]}, write=True)
    _changed(run, sheet, created)
    gone, _ = run.job(f"{name}_gone", "schematic.inspect", {"path": sheet, "include_primitives": True})
    if contains(gone.get("result"), needle):
        raise RuntimeError(f"{action}: the deleted {operation['kind']} is still read back")
    return evidence


def _route_schematic_apply(run: "Run") -> dict[str, dict]:
    evidence = _schematic_round_trip(run, "schematic-apply", "schematic.apply", {
        "action": "create", "stable_id": ROUTE_LABEL, "kind": "net-label",
        "properties": {"text": ROUTE_LABEL, "at_internal": [1_000_000, 1_000_000]}}, ROUTE_LABEL)
    return {"schematic_apply_round_trip": {"status": "passed", "evidence_sha256": evidence}}


def _route_harness(run: "Run") -> dict[str, dict]:
    evidence = _schematic_round_trip(run, "harness", "harness.apply", {
        "action": "create", "stable_id": ROUTE_HARNESS, "kind": "harness-connector",
        "properties": {"name": ROUTE_HARNESS, "at_internal": [2_000_000, 2_000_000],
                       "width_internal": 1_000_000, "height_internal": 1_000_000,
                       "entries": [{"stable_id": ROUTE_HARNESS + "-1", "name": "SIG", "side": 0,
                                    "distance_from_top_internal": 100_000}]}}, ROUTE_HARNESS)
    return {"harness_round_trip": {"status": "passed", "evidence_sha256": evidence}}


def _route_library_apply(run: "Run") -> dict[str, dict]:
    """library.apply on a staged copy of the bundled PcbLib: create a one-track footprint, read it back, delete it."""
    from .etch_upgrade import RENDER_PCBLIB, fixture
    library = run.stage(fixture(RENDER_PCBLIB), r"route-library-apply\selftest.PcbLib")
    track = {"kind": "track", "layer": "TopOverlay", "x1_internal": 0, "y1_internal": 0, "x2_internal": 100_000,
             "y2_internal": 0, "width_internal": 10_000}
    _, evidence = run.job("library_create", "library.apply", {"path": library, "expected_sha256": run.hashes[library],
        "operations": [{"action": "create", "name": ROUTE_FOOTPRINT, "primitives": [track]}]}, write=True)
    created = _changed(run, library, run.hashes[library])
    readback, _ = run.job("library_readback", "library.inspect", {"path": library})
    if not contains(readback.get("result"), ROUTE_FOOTPRINT):
        raise RuntimeError("library.apply: the new footprint is not read back")
    run.job("library_delete", "library.apply", {"path": library, "expected_sha256": created, "allow_delete": True,
        "operations": [{"action": "delete", "name": ROUTE_FOOTPRINT}]}, write=True)
    _changed(run, library, created)
    gone, _ = run.job("library_gone", "library.inspect", {"path": library})
    if contains(gone.get("result"), ROUTE_FOOTPRINT):
        raise RuntimeError("library.apply: the deleted footprint is still read back")
    return {"library_apply_round_trip": {"status": "passed", "evidence_sha256": evidence}}


def _route_multiboard_system(run: "Run") -> dict[str, dict]:
    """multiboard.system.apply on a new two-board project: two modules bound to their child projects (the overlay's
    editor route behind its canary), close/reopen readback, then an empty re-plan. The bundled child projects have no
    System=Connector parts, so the case draws no connection."""
    from .etch_upgrade import _nodemcu
    folder = run.folder("route-multiboard-system")
    children = []
    for board in ("BOARD_A", "BOARD_B"):
        for suffix in ("SchDoc", "PcbDoc"):
            run.stage(_nodemcu(f"NODEMCU_ESP12.{suffix}"), rf"route-multiboard-system\{board}\NODEMCU_ESP12.{suffix}")
        children.append(run.stage(_nodemcu("NODEMCU_ESP12.PrjPCB"), rf"route-multiboard-system\{board}\{board}.PrjPcb"))
    project = rf"{folder}\system\SYSTEM.PrjMbd"
    try:
        run.job("system_project", "multiboard.project.create", {
            "project_path": project, "child_projects": children}, write=True)
    except RuntimeError as error:
        if "MULTIBOARD_WRITES_DISABLED" in str(error):
            raise CaseSkipped("multi-board writes are off on this host (server.json multiboardWritesEnabled)") from error
        raise
    request = {"project_path": project, "modules": [
        {"designator": "M1", "title": "Board A", "child_project": children[0], "x": 100, "y": 200, "width": 200, "height": 200},
        {"designator": "M2", "title": "Board B", "child_project": children[1], "x": 500, "y": 200, "width": 200, "height": 200}]}
    plan, _ = run.job("system_plan", "multiboard.system.plan", request)
    planned = plan.get("result") or {}
    if planned.get("change_count") != 2 or planned.get("conflicts"):
        raise RuntimeError(f"multiboard.system.plan: expected 2 module changes and no conflict, got {planned.get('change_count')}")
    applied, evidence = run.job("system_apply", "multiboard.system.apply", {
        **request, "expected_sha256": planned["sha256"], "expected_plan_hash": planned["plan_hash"]}, write=True)
    result = applied.get("result") or {}
    if result.get("status") != "applied" or sorted(result.get("created_modules") or []) != ["M1", "M2"]:
        raise RuntimeError(f"multiboard.system.apply: modules not created: {result.get('status')}")
    again, _ = run.job("system_replan", "multiboard.system.plan", request)
    if (again.get("result") or {}).get("change_count") != 0:
        raise RuntimeError("multiboard.system.plan: an applied system does not re-plan empty")
    return {"multiboard_system": {"status": "passed", "modules": 2, "evidence_sha256": evidence}}


def _route_draftsman(run: "Run") -> dict[str, dict]:
    """design.draftsman.drawing.plan/apply/export: a board view (Altium's 'Updating Board Information' progress
    window runs) plus a note, empty re-plan, then a PDF export with the project open (drawing bytes unchanged)."""
    drawing, staged, applied = _drawing_round_trip(run, "route-draftsman", [
        {"kind": "assembly-view", "side": "top"}, {"kind": "note", "lines": ["ETCH SELF TEST"]}])
    before = run.remote_sha256(drawing)
    run.job("draftsman_open", "workspace.open_project", {"project_path": staged["project"], "compile": False})
    try:
        exported, evidence = run.job("draftsman_export", "design.draftsman.drawing.export",
                                     {"path": drawing, "pdf_path": rf"{run.folder('route-draftsman')}\drawing.pdf"})
    finally:
        run.job("draftsman_close", "workspace.close_project", {"project_path": staged["project"]}, write=True)
    result = exported.get("result") or {}
    if result.get("status") != "exported" or not result.get("pdf_bytes"):
        raise RuntimeError(f"design.draftsman.drawing.export: status {result.get('status')!r}, pdf_bytes {result.get('pdf_bytes')!r}")
    if run.remote_sha256(drawing) != before:
        raise RuntimeError("design.draftsman.drawing.export: the export changed the drawing")
    return {"draftsman_drawing_apply": {"status": "passed", "evidence_sha256": applied},
            "draftsman_drawing_export": {"status": "passed", "evidence_sha256": evidence}}


_APPROVAL = "approval-bound writer: the self test never mints plan approvals"
ROUTES: tuple[RouteCase, ...] = (
    RouteCase("outjob-run", "output", "OutJob made by etch, run: Gerber + NC drill, pick and place",
              ("outjob.outputs.apply", "outjob.run"), _route_outjob_run),
    RouteCase("board-step", "import-export", "board STEP export (OutJob made by etch)",
              ("outjob.outputs.apply", "pcb.mcad.export_step"), _route_board_step),
    RouteCase("eco", "pcb", "ECO schematic -> PCB (self-test canary exemption)", ("pcb.eco_from_schematic", "pcb.eco.plan"), _route_eco),
    RouteCase("rules-import", "pcb", "rules import (.RUL)", ("pcb.rules.export", "pcb.rules.import"), _route_rules_import),
    RouteCase("schematic-apply", "schematic", "net label create, readback, delete", ("schematic.apply", "schematic.inspect"),
              _route_schematic_apply),
    RouteCase("library-apply", "library", "footprint create, readback, delete", ("library.apply", "library.inspect"),
              _route_library_apply),
    RouteCase("design-pcb-apply", "pcb-state", "board-state plan apply", ("design.pcb.apply",), None,
              "needs an IR-v2 desired-bundle edit (pull, change one resource, re-hash the manifest); the self-test canary exemption is in place"),
    RouteCase("routing-topology", "routing", "managed track create, readback, delete",
              ("pcb.routing.topology.apply", "pcb.routing.topology.inspect"), _route_topology),
    RouteCase("silkscreen", "routing", "designator autoposition, save/reopen re-plan",
              ("pcb.silkscreen.apply", "pcb.silkscreen.plan"), _route_silkscreen),
    RouteCase("unions", "routing", "native simple union create + readback",
              ("pcb.routing.topology.inspect", "pcb.unions.create"), _route_unions),
    RouteCase("xsignals", "routing", "xSignals between two parts: apply, save/reopen re-plan, delete",
              ("pcb.xsignals.plan", "pcb.xsignals.apply"), _route_xsignals),
    RouteCase("fanout", "routing", "fanout apply refuses before any change (no-copper guard), board unchanged",
              ("pcb.routing.fanout.plan", "pcb.routing.fanout.apply"), _route_fanout),
    RouteCase("snippet", "project", "snippet create from a sheet, place it back (designators reset), re-plan noop",
              ("design.snippet.create.plan", "design.snippet.create.apply", "design.snippet.place.plan",
               "design.snippet.place.apply"), _route_snippet),
    RouteCase("stitching", "routing", "via stitching apply", ("pcb.stitching.apply", "pcb.stitching.plan"), None,
              "works live since 1.8.2 (the host dialog policy acknowledges the Information box Altium's stitching "
              "fill raises on 26.12); no self-test runner yet"),
    RouteCase("draftsman", "draftsman", "drawing with a board view: apply, empty re-plan, PDF export",
              DRAFTING + ("design.draftsman.drawing.export", "workspace.open_project", "workspace.close_project"),
              _route_draftsman),
    RouteCase("harness", "harness-multiboard", "harness connector create, readback, delete", ("harness.apply", "schematic.inspect"),
              _route_harness),
    RouteCase("multiboard-system", "harness-multiboard", "system diagram: two modules bound to child projects, readback, empty re-plan",
              ("multiboard.project.create", "multiboard.system.plan", "multiboard.system.apply"), _route_multiboard_system),
)


def routes_for(family: str) -> tuple[RouteCase, ...]:
    return tuple(route for route in ROUTES if route.family == family)

def catalogue() -> list[dict]:
    from . import etch_resources
    return list(etch_resources.read_json("generated/actions.json")["actions"])


def families(rows: list[dict] | None = None) -> dict[str, dict[str, list[str]]]:
    """family -> {"actions": [...], "writes": [...]} from the catalogue."""
    found: dict[str, dict[str, list[str]]] = {}
    for row in catalogue() if rows is None else rows:
        entry = found.setdefault(row["family"], {"actions": [], "writes": []})
        entry["actions"].append(row["action"])
        if row.get("mutating"):
            entry["writes"].append(row["action"])
    return dict(sorted(found.items()))


def incompatible_actions(capabilities: dict) -> dict[str, list]:
    """Actions the plugin hid because the running Altium lacks their API (contract: maturity
    ``unavailable-altium-incompatible`` or ``altium_compat.state == "incompatible"``), with their reasons."""
    hidden: dict[str, list] = {}
    for row in capabilities.get("actions") or []:
        if not isinstance(row, dict):
            continue
        compat = row.get("altium_compat") if isinstance(row.get("altium_compat"), dict) else {}
        if row.get("maturity") == "unavailable-altium-incompatible" or compat.get("state") == "incompatible":
            hidden[str(row.get("action"))] = list(compat.get("reasons") or row.get("reasons") or [])
    return hidden
