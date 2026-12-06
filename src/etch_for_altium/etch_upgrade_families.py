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
    "draftsman": "overlay-only writers (Draftsman documents need the private overlay build)",
    "harness-multiboard": ("needs Altium multi-board (SystemDesigner/MbsDoc) native templates and a "
                           "multi-board design to run against"),
    "project-state": "approval-bound writer: the self test never mints plan approvals",
    "variant-bom": ("approval-bound writer (design.variant.apply); the direct variant/BOM writers are "
                    "canary-only seeds"),
    "state": "needs an approved schema-migration plan on a stored design IR; no bundled candidate",
}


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
    return {"sheet_style_apply": {"status": "passed", "evidence_sha256": evidence}}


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
    FamilyCase("design-state", "inspect, plan, apply, empty re-plan",
               ("design.state.inspect", "design.state.plan", "design.state.apply"), _design_state),
)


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
