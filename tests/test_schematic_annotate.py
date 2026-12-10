"""Schematic annotation planner (SchematicAnnotationCore through ProviderDataCli) and the action wiring."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def plan(tmp_path: Path, parts: list[dict], **options) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "input.json"
    path.write_text(json.dumps({"parts": parts, **options}), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), "schematic-annotate-plan", "--input", str(path)], text=True))


def part(stable_id: str, designator: str, x: int, y: int, **extra) -> dict:
    return {"stable_id": stable_id, "designator": designator, "x": x, "y": y, **extra}


def moves(result: dict) -> dict:
    return {change["stable_id"]: (change["before"], change["after"]) for change in result["changes"]}


def test_annotate_numbers_only_unannotated_parts_in_reading_order(tmp_path: Path) -> None:
    parts = [part("a", "R?", 100, 100), part("b", "R?", 0, 200), part("c", "R1", 50, 50), part("d", "C?", 0, 0), part("e", "R?", 0, 100)]
    result = plan(tmp_path, parts)
    # across-then-down: top row first (larger y), then left to right; R1 is taken, so R2, R3, R4.
    assert moves(result) == {"b": ("R?", "R2"), "e": ("R?", "R3"), "a": ("R?", "R4"), "d": ("C?", "C1")}
    assert result["duplicates_after"] == 0


def test_annotate_is_idempotent(tmp_path: Path) -> None:
    parts = [part("a", "R?", 0, 0), part("b", "R?", 10, 0)]
    first = plan(tmp_path, parts)
    after = [dict(p, designator=moves(first)[p["stable_id"]][1]) for p in parts]
    for mode in ("annotate", "reset_duplicates", "reset_all"):
        assert plan(tmp_path, after, mode=mode)["changes"] == []


@pytest.mark.parametrize(("order", "expected"), [
    ("across-then-down", ["tl", "tr", "bl", "br"]),
    ("down-then-across", ["tl", "bl", "tr", "br"]),
    ("up-then-across", ["bl", "tl", "br", "tr"]),
    ("across-then-up", ["bl", "br", "tl", "tr"]),
])
def test_processing_orders(tmp_path: Path, order: str, expected: list[str]) -> None:
    parts = [part("tl", "U?", 0, 10), part("tr", "U?", 10, 10), part("bl", "U?", 0, 0), part("br", "U?", 10, 0)]
    result = moves(plan(tmp_path, parts, order=order))
    assert [key for key, _ in sorted(result.items(), key=lambda item: int(item[1][1][1:]))] == expected


def test_locked_designators_are_kept_and_claim_duplicates(tmp_path: Path) -> None:
    parts = [part("a", "R1", 0, 10), part("b", "R1", 10, 10, locked=True), part("c", "R?", 0, 0, locked=True), part("d", "R2", 0, 5)]
    result = plan(tmp_path, parts, mode="reset_duplicates")
    # b is locked and keeps R1, so a (unlocked duplicate) is renumbered to the lowest free number; c stays R? (locked).
    assert moves(result) == {"a": ("R1", "R3")}
    assert {(s["stable_id"], s["reason"]) for s in result["skipped"]} == {("c", "designator-locked")}
    assert result["duplicates_before"] == 1 and result["duplicates_after"] == 0


def test_reset_all_renumbers_from_the_start_index_and_keeps_locked(tmp_path: Path) -> None:
    parts = [part("a", "R7", 0, 10), part("b", "R3", 10, 10), part("c", "R1", 0, 0, locked=True), part("x", "LOGO", 5, 5)]
    result = plan(tmp_path, parts, mode="reset_all")
    # b ends up as R3 again, so it is not a change.
    assert moves(result) == {"a": ("R7", "R2")}
    assert {(s["stable_id"], s["reason"]) for s in result["skipped"]} == {("x", "not-a-numbered-or-unannotated-designator")}
    assert moves(plan(tmp_path, parts, mode="reset_all", start_index=10)) == {"a": ("R7", "R10"), "b": ("R3", "R11")}


def test_reset_without_renumber_only_clears(tmp_path: Path) -> None:
    parts = [part("a", "R1", 0, 10), part("b", "R1", 10, 10), part("c", "C4", 0, 0, locked=True)]
    assert moves(plan(tmp_path, parts, mode="reset_duplicates", renumber=False)) == {"b": ("R1", "R?")}
    assert moves(plan(tmp_path, parts, mode="reset_all", renumber=False)) == {"a": ("R1", "R?"), "b": ("R1", "R?")}


def test_multi_part_packages_fill_by_part_id_across_sheets(tmp_path: Path) -> None:
    gate = {"part_count": 2, "lib_reference": "DUAL"}
    parts = [part("a", "U?", 0, 0, part_id=1, sheet=0, **gate), part("b", "U?", 10, 0, part_id=2, sheet=0, **gate),
             part("c", "U?", 0, 0, part_id=1, sheet=1, **gate), part("d", "U?", 20, 0, sheet=0)]
    assert moves(plan(tmp_path, parts)) == {"a": ("U?", "U1"), "b": ("U?", "U1"), "d": ("U?", "U2"), "c": ("U?", "U3")}


def test_duplicate_detection_respects_packages(tmp_path: Path) -> None:
    gate = {"part_count": 2, "lib_reference": "DUAL"}
    ok = [part("a", "U1", 0, 0, part_id=1, **gate), part("b", "U1", 10, 0, part_id=2, **gate)]
    assert plan(tmp_path, ok, mode="reset_duplicates")["duplicates_before"] == 0
    clash = ok + [part("c", "U1", 20, 0, part_id=2, **gate)]
    assert moves(plan(tmp_path, clash, mode="reset_duplicates")) == {"c": ("U1", "U2")}


def test_invalid_options_fail(tmp_path: Path) -> None:
    for options in ({"mode": "force"}, {"order": "random"}, {"start_index": -1}):
        with pytest.raises(subprocess.CalledProcessError):
            plan(tmp_path, [part("a", "R?", 0, 0)], **options)


def run(tmp_path: Path, command: str, payload: dict) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / f"{command}.json"
    path.write_text(json.dumps(payload), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), command, "--input", str(path)], text=True))


def test_out_of_range_numbers_are_skipped_not_renumbered(tmp_path: Path) -> None:
    result = plan(tmp_path, [part("a", "R99999999999", 0, 0), part("b", "R?", 10, 0)])
    assert moves(result) == {"b": ("R?", "R1")}
    assert {"stable_id": "a", "reason": "number-out-of-range"} in result["skipped"]
    assert moves(plan(tmp_path, [part("a", "R99999999999", 0, 0)], mode="reset_all")) == {}


def pcb(stable_id: str, designator: str, x: int, y: int = 0, uid: str = "", side: int = 0) -> dict:
    return {"stable_id": stable_id, "designator": designator, "x": x, "y": y, "side": side, "source_unique_id": uid}


def sch(stable_id: str, designator: str, **extra) -> dict:
    return {"stable_id": stable_id, "designator": designator, **extra}


def reannotate(tmp_path: Path, board: list[dict], schematic: list[dict] | None, **options) -> dict:
    return run(tmp_path, "pcb-reannotate-plan", {"pcb": board, "schematic": schematic, **options})


def test_reannotate_refuses_duplicate_pcb_designators_with_its_code(tmp_path: Path) -> None:
    # R1 twice is a typed refusal before any rename map is built; nothing is planned.
    result = reannotate(tmp_path, [pcb("a", "R1", 20), pcb("b", "R1", 0), pcb("c", "R2", 10)], None)
    assert result == {"refusal": "REANNOTATE_AMBIGUOUS_DESIGNATOR", "status": 409, "details": {"designators": ["R1"]}}


def test_reannotate_links_schematic_parts_by_source_unique_id(tmp_path: Path) -> None:
    gate = {"part_count": 2, "lib_reference": "DUAL"}
    board = [pcb("p1", "R5", 10, uid="\\SR5"), pcb("p2", "R7", 0, uid="SR7"), pcb("p3", "U3", 20, uid="SU3A"), pcb("logo", "LOGO1", 30)]
    schematic = [sch("SR5", "R5"), sch("SR7", "R7", sheet=1), sch("SU3A", "U3", part_id=1, **gate), sch("SU3B", "U3", part_id=2, **gate)]
    result = reannotate(tmp_path, board, schematic)
    # across-then-down on one row: left to right; LOGO1 keeps its number, so only three PCB renames.
    assert {(c["stable_id"], c["before"], c["after"]) for c in result["changes"]} == {("p2", "R7", "R1"), ("p1", "R5", "R2"), ("p3", "U3", "U1")}
    renames = {c["stable_id"]: c["after"] for c in result["changes"]}
    links = {c["stable_id"]: (c["before"], c["after"], c["link"]) for c in result["schematic_changes"]}
    # Every gate of the linked package follows its PCB component; the link is the source unique id.
    assert links == {"SR5": ("R5", renames["p1"], "source-unique-id"), "SR7": ("R7", renames["p2"], "source-unique-id"),
                     "SU3A": ("U3", renames["p3"], "source-unique-id"), "SU3B": ("U3", renames["p3"], "source-unique-id")}
    assert result["unmatched"] == []
    # A renamed PCB-only part (no schematic link, no schematic name) is reported as unmatched.
    assert reannotate(tmp_path, [pcb("logo", "LOGO5", 0)], [])["unmatched"] == ["LOGO5"]


def test_reannotate_follows_the_link_not_the_name_on_unsynced_projects(tmp_path: Path) -> None:
    # The schematic re-used R5 for a new part (not on the PCB yet); the old R5 part is gone.
    board = [pcb("p1", "R5", 0, uid="OLD5")]
    schematic = [sch("NEW5", "R5")]
    assert reannotate(tmp_path, board, schematic)["schematic_changes"] == []
    # The linked part carries another designator than its PCB component: refused, not guessed.
    result = reannotate(tmp_path, [pcb("p1", "R5", 0, uid="S1")], [sch("S1", "R6")])
    assert result["refusal"] == "REANNOTATE_LINK_MISMATCH"


def test_reannotate_refuses_schematic_duplicates_collisions_and_shared_links(tmp_path: Path) -> None:
    board = [pcb("p1", "R5", 0, uid="S1"), pcb("p2", "R6", 10, uid="S2")]
    # Schematic duplicates (two single-part R5): refused before any link is used.
    assert reannotate(tmp_path, board, [sch("S1", "R5"), sch("S2", "R6"), sch("S3", "R5")])["refusal"] == "REANNOTATE_SCHEMATIC_DUPLICATE"
    # A schematic-only R1 would collide with the new name of p1.
    result = reannotate(tmp_path, board, [sch("S1", "R5"), sch("S2", "R6"), sch("S9", "R1")])
    assert (result["refusal"], result["details"]["designators"]) == ("REANNOTATE_SCHEMATIC_COLLISION", ["R1"])
    # Two PCB components on one schematic part (multi-channel copy): the link is not 1:1.
    shared = [pcb("p1", "R5", 0, uid="\\CH1\\S1"), pcb("p2", "R6", 10, uid="\\CH2\\S1")]
    assert reannotate(tmp_path, shared, [sch("S1", "R5")])["refusal"] == "REANNOTATE_LINK_NOT_ONE_TO_ONE"
    # A PCB part without a link falls back to its name only while no linked component owns that name.
    fallback = reannotate(tmp_path, [pcb("p1", "R5", 0)], [sch("S1", "R5")])
    assert fallback["schematic_changes"] == [{"stable_id": "S1", "before": "R5", "after": "R1", "link": "designator"}]


def test_readback_reports_every_planned_designator_not_carried(tmp_path: Path) -> None:
    result = run(tmp_path, "annotate-readback", {"planned": {"a": "R1", "b": "R2", "c": "R3"}, "now": {"a": "R1", "b": "R9"}})
    assert result["mismatches"] == [{"stable_id": "b", "expected": "R2", "actual": "R9"}, {"stable_id": "c", "expected": "R3", "actual": None}]


def test_scope_errors(tmp_path: Path) -> None:
    sheet = tmp_path / "A.SchDoc"
    sheet.write_bytes(b"x")
    project = tmp_path / "P.PrjPcb"
    project.write_text("[Document2]\nDocumentPath=B.SchDoc\n[Document1]\nDocumentPath=A.SchDoc\n[Document3]\nDocumentPath=X.PcbDoc\n", encoding="utf-8")
    (tmp_path / "B.SchDoc").write_bytes(b"y")
    assert run(tmp_path, "annotate-scope", {"project_path": str(project)})["sheets"] == [str(sheet), str(tmp_path / "B.SchDoc")]
    cases = [({}, "ANNOTATE_SCOPE_REQUIRED"), ({"paths": [str(sheet)], "project_path": str(project)}, "ANNOTATE_SCOPE_REQUIRED"),
             ({"paths": [str(sheet), str(sheet)]}, "ANNOTATE_SCOPE_DUPLICATE"), ({"paths": [str(project)]}, "NOT_A_SCHDOC"),
             ({"paths": [str(tmp_path / "missing.SchDoc")]}, "SCHDOC_NOT_FOUND"), ({"project_path": str(tmp_path / "none.PrjPcb")}, "PROJECT_NOT_FOUND"),
             ({"paths": []}, "ANNOTATE_SCOPE_SIZE")]
    for payload, code in cases:
        assert run(tmp_path, "annotate-scope", payload).get("refusal") == code, payload


def test_reannotate_refuses_board_level_annotation(tmp_path: Path) -> None:
    # A project with an .Annotation document maps logical to physical designators there; PCB designators differ from
    # the schematic by design, so re-annotate with project_path must refuse instead of rewriting the schematic.
    project = tmp_path / "P.PrjPcb"
    project.write_text("[Document1]\nDocumentPath=A.SchDoc\n[Document2]\nDocumentPath=X.PcbDoc\n", encoding="utf-8")
    (tmp_path / "A.SchDoc").write_bytes(b"x")
    assert run(tmp_path, "reannotate-project", {"project_path": str(project)})["sheets"] == [str(tmp_path / "A.SchDoc")]
    project.write_text("[Document1]\nDocumentPath=A.SchDoc\n[Document2]\nDocumentPath=X.PcbDoc\n[Document3]\nDocumentPath=P.Annotation\n", encoding="utf-8")
    assert run(tmp_path, "reannotate-project", {"project_path": str(project)}) == {"refusal": "REANNOTATE_BOARD_LEVEL_ANNOTATION", "status": 409}


def test_rollback_restores_byte_exactly_or_reports_what_it_restored(tmp_path: Path) -> None:
    import hashlib
    files, backups, hashes = [], {}, {}
    for name in ("a.SchDoc", "b.SchDoc"):
        original, backup = tmp_path / name, tmp_path / (name + ".bak")
        backup.write_bytes(b"original " + name.encode())
        original.write_bytes(b"written")
        files.append(str(original)); backups[str(original)] = str(backup); hashes[str(original)] = hashlib.sha256(backup.read_bytes()).hexdigest()
    assert run(tmp_path, "annotate-restore", {"files": files, "backups": backups, "hashes": hashes})["restored"] == files
    assert (tmp_path / "b.SchDoc").read_bytes() == b"original b.SchDoc"
    hashes[files[1]] = "0" * 64
    failed = run(tmp_path, "annotate-restore", {"files": files, "backups": backups, "hashes": hashes})
    assert failed["restored"] == files[:1] and "hash mismatch" in failed["error"]
    assert [item["path"] for item in failed["failed"]] == files[1:]


def test_rollback_continues_past_a_failed_file_and_reports_every_failure(tmp_path: Path) -> None:
    import hashlib
    files, backups, hashes = [], {}, {}
    for name in ("pcb.PcbDoc", "a.SchDoc", "b.SchDoc"):
        original, backup = tmp_path / name, tmp_path / (name + ".bak")
        backup.write_bytes(b"original " + name.encode())
        original.write_bytes(b"written")
        files.append(str(original)); backups[str(original)] = str(backup); hashes[str(original)] = hashlib.sha256(backup.read_bytes()).hexdigest()
    (tmp_path / "pcb.PcbDoc.bak").unlink()
    hashes[files[2]] = "0" * 64
    failed = run(tmp_path, "annotate-restore", {"files": files, "backups": backups, "hashes": hashes})
    # The first file fails, the next ones are still restored; every failure is listed.
    assert failed["restored"] == [files[1]] and (tmp_path / "a.SchDoc").read_bytes() == b"original a.SchDoc"
    assert [item["path"] for item in failed["failed"]] == [files[0], files[2]]


def test_apply_reports_the_unmatched_parts_of_the_plan_it_wrote(tmp_path: Path) -> None:
    # PCB R5 links a schematic part that no longer exists; the schematic re-used R5 for a new part. The apply renames
    # R5 -> R1 with no schematic partner: its result must say so, although the re-plan after the write is empty.
    payload = {"pcb": [pcb("p1", "R5", 0, uid="\\OLD5")], "schematic": [sch("NEW5", "R5")]}
    assert run(tmp_path, "pcb-reannotate-plan", payload)["unmatched"] == ["R5"]
    report = run(tmp_path, "pcb-reannotate-apply-report", payload)
    assert report == {"applied_count": 1, "schematic_applied_count": 0, "schematic_unmatched": ["R5"], "second_plan_empty": True, "second_unmatched": []}


def test_reannotate_refuses_a_missing_project_schdoc_and_project(tmp_path: Path) -> None:
    project = tmp_path / "P.PrjPcb"
    project.write_text("[Document1]\nDocumentPath=A.SchDoc\n[Document2]\nDocumentPath=B.SchDoc\n[Document3]\nDocumentPath=X.PcbDoc\n", encoding="utf-8")
    (tmp_path / "A.SchDoc").write_bytes(b"x")
    # B.SchDoc is listed but missing: refused like schematic.annotate's scope, never skipped.
    assert run(tmp_path, "reannotate-project", {"project_path": str(project)}) == {"refusal": "SCHDOC_NOT_FOUND", "status": 404}
    assert run(tmp_path, "annotate-scope", {"project_path": str(project)}) == {"refusal": "SCHDOC_NOT_FOUND", "status": 404}
    assert run(tmp_path, "reannotate-project", {"project_path": str(tmp_path / "none.PrjPcb")}) == {"refusal": "PROJECT_NOT_FOUND", "status": 404}


def test_reannotate_refuses_unnumbered_duplicates_before_building_maps(tmp_path: Path) -> None:
    refused = {"refusal": "REANNOTATE_AMBIGUOUS_DESIGNATOR", "status": 409, "details": {"designators": ["LOGO"]}}
    # Two schematic LOGO parts linked to two PCB LOGO components.
    linked = [pcb("p1", "LOGO", 0, uid="S1"), pcb("p2", "LOGO", 10, uid="S2"), pcb("p3", "R1", 20, uid="S3")]
    assert reannotate(tmp_path, linked, [sch("S1", "LOGO"), sch("S2", "LOGO"), sch("S3", "R1")]) == refused
    # Two unlinked PCB LOGO components and one schematic LOGO: the name link is ambiguous.
    unlinked = [pcb("p1", "LOGO", 0), pcb("p2", "LOGO", 10), pcb("p3", "R2", 20)]
    assert reannotate(tmp_path, unlinked, [sch("S1", "LOGO")]) == refused
    # PCB-only duplicates the schematic does not carry are never renumbered and stay allowed.
    assert [c["after"] for c in reannotate(tmp_path, unlinked, [])["changes"]] == ["R1"]
    assert [c["after"] for c in reannotate(tmp_path, unlinked, None)["changes"]] == ["R1"]


def test_parts_sharing_one_unique_id_are_a_typed_refusal(tmp_path: Path) -> None:
    # Copied objects can carry one unique id; the plan refuses them (409) instead of failing with an internal error.
    refused = {"refusal": "ANNOTATE_DUPLICATE_STABLE_ID", "status": 409, "details": {"stable_ids": ["u1"]}}
    assert plan(tmp_path, [part("u1", "R?", 0, 0), part("U1", "R?", 10, 0), part("u2", "C?", 20, 0)]) == refused
    # The same rule through PCB re-annotate: two components with one unique id and different designators.
    assert reannotate(tmp_path, [pcb("u1", "R1", 0), pcb("u1", "R2", 10), pcb("u2", "C1", 20)], None) == refused


def test_reannotate_handles_package_parts_sharing_one_unique_id(tmp_path: Path) -> None:
    gate = {"part_count": 2, "lib_reference": "DUAL"}
    result = reannotate(tmp_path, [pcb("p1", "U3", 0, uid="SU3")], [sch("SU3", "U3", part_id=1, **gate), sch("SU3", "U3", part_id=2, sheet=1, **gate)])
    assert [(c["stable_id"], c["before"], c["after"]) for c in result["schematic_changes"]] == [("SU3", "U3", "U1"), ("SU3", "U3", "U1")]


def step(tmp_path: Path, payload: dict) -> dict:
    return run(tmp_path, "annotate-apply-step", payload)


def test_candidate_gate_refuses_outside_targets_and_composite_runs(tmp_path: Path) -> None:
    inside, outside = "C:/work/canaries/a.SchDoc", "C:/release/b.SchDoc"
    base = {"step": "candidate-gate", "candidates": [inside], "code": "ANNOTATE_APPROVAL_REQUIRED"}
    assert step(tmp_path, {**base, "files": [inside]}) == {"allowed": True}
    refused = step(tmp_path, {**base, "files": [inside, outside]})
    assert (refused["refusal"], refused["status"], refused["details"]) == ("ANNOTATE_APPROVAL_REQUIRED", 403, {"resources": [outside]})
    composite = step(tmp_path, {**base, "files": [inside], "in_composite": True, "code": "REANNOTATE_APPROVAL_REQUIRED"})
    assert (composite["refusal"], composite["status"], composite["details"]) == ("REANNOTATE_APPROVAL_REQUIRED", 403, {"resources": []})


def test_unsaved_open_documents_are_refused_and_open_ones_recorded(tmp_path: Path) -> None:
    documents = [{"path": "a.SchDoc", "open": True}, {"path": "b.SchDoc"}, {"path": "c.PcbDoc", "open": True, "modified": False}]
    assert step(tmp_path, {"step": "open-before", "documents": documents}) == {"open_before": ["a.SchDoc", "c.PcbDoc"]}
    refused = step(tmp_path, {"step": "open-before", "documents": documents + [{"path": "d.SchDoc", "open": True, "modified": True}]})
    assert (refused["refusal"], refused["status"], refused["details"]) == ("UNSAVED_DOCUMENT_CHANGES", 409, {"path": "d.SchDoc"})


def test_stale_plan_hash_is_refused_with_both_hashes(tmp_path: Path) -> None:
    # Plan hashes are content_hash values ("sha256:" + hex); any printed form of the same hash is the same plan.
    plan, other = "sha256:" + "ab" * 32, "sha256:" + "cd" * 32
    same = {"step": "plan-hash", "expected": "AB" * 32, "actual": plan, "code": "ANNOTATE_PLAN_STALE"}
    assert step(tmp_path, same) == {"allowed": True}
    refused = step(tmp_path, {**same, "actual": other, "code": "REANNOTATE_PLAN_STALE"})
    assert (refused["refusal"], refused["status"], refused["details"]) == ("REANNOTATE_PLAN_STALE", 409, {"expected": "AB" * 32, "actual": other})
    malformed = step(tmp_path, {**same, "expected": "ABC1"})
    assert (malformed["refusal"], malformed["status"]) == ("ANNOTATE_PLAN_STALE", 409)


def test_close_warnings_are_deduplicated_and_kept_on_errors(tmp_path: Path) -> None:
    fail = {"code": "DOCUMENT_CLOSE_FAILED", "path": "C:/w/a.SchDoc", "error": "still open"}
    twice = [fail, {**fail, "path": "c:/w/A.SchDoc", "error": "again"}, {**fail, "path": "C:/w/b.SchDoc"}]
    # An error's details keep their fields and gain the warnings, one per document.
    value = step(tmp_path, {"step": "warnings", "add": twice, "details": {"phase": "write", "restored": ["x"]}})["value"]
    assert value == {"phase": "write", "restored": ["x"], "warnings": [fail, {**fail, "path": "C:/w/b.SchDoc"}]}
    assert step(tmp_path, {"step": "warnings", "add": [fail], "details": None})["value"] == {"details": None, "warnings": [fail]}
    assert step(tmp_path, {"step": "warnings", "add": [], "details": {"phase": "write"}})["value"] == {"phase": "write"}


def test_apply_wiring_gate_fault_hook_and_rollback_shape() -> None:
    # Behaviour of each step is tested above; this pins only that both applies use the shared steps.
    for name, gate, rolled in (("SchematicAnnotateActions.cs", "ANNOTATE_APPROVAL_REQUIRED", "ANNOTATE_ROLLED_BACK"), ("PcbReannotateActions.cs", "REANNOTATE_APPROVAL_REQUIRED", "REANNOTATE_ROLLED_BACK")):
        source = (PLUGIN / name).read_text(encoding="utf-8")
        assert f'AnnotateTransaction.RequireCandidateTargets(' in source and f'"{gate}"' in source
        assert f'throw AnnotateTransaction.Rollback(client, written, backups, hashes, openBefore, phase, error, "{rolled}"' in source
        assert "AnnotateTransaction.OpenBefore(client, " in source and "return AnnotateTransaction.Run(client, " in source
        assert "AnnotateApply.RequirePlanHash(expectedPlan, planHash, " in source
        assert "RunProcess" not in source and "ReAnnotate" not in source
    helper = (PLUGIN / "AnnotateTransaction.cs").read_text(encoding="utf-8")
    assert "AnnotateApply.RequireCandidateTargets(files, ServerConfig.IsCandidateOrDaily, ApprovalAttributionActions.InComposite, code)" in helper
    assert "still.SetModified(true);" in helper and "warnings.AttachTo(error.Details)" in helper
    assert "ReannotateCore.ApplyReport(planned, replanned)" in (PLUGIN / "PcbReannotateActions.cs").read_text(encoding="utf-8")
    actions = (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    assert '"schematic.annotate.apply" => SchematicAnnotateActions.Apply(client, parameters),' in actions


def test_rollback_failed_still_reopens_the_operators_restored_documents(tmp_path: Path) -> None:
    import hashlib
    files, backups, hashes = [], {}, {}
    for name in ("pcb.PcbDoc", "a.SchDoc", "b.SchDoc", "c.SchDoc"):
        original, backup = tmp_path / name, tmp_path / (name + ".bak")
        backup.write_bytes(b"original " + name.encode())
        original.write_bytes(b"written")
        files.append(str(original)); backups[str(original)] = str(backup); hashes[str(original)] = hashlib.sha256(backup.read_bytes()).hexdigest()
    hashes[files[2]] = "0" * 64                      # b fails to restore
    open_before = [files[0], files[2], files[3]]     # the operator had pcb, b and c open; a was opened by the job
    failed = run(tmp_path, "annotate-restore", {"files": files, "backups": backups, "hashes": hashes,
                                                "open_before": open_before, "open_fail": [files[3]]})
    assert [item["path"] for item in failed["failed"]] == [files[2]]
    # Restored + open before -> reopened; the failed file is never reopened; a failing open is reported.
    assert failed["reopened"] == [files[0]] and failed["reopen_failed"] == [files[3]]
    done = run(tmp_path, "annotate-restore", {"files": files, "backups": backups, "hashes": {**hashes, files[2]: hashlib.sha256(b"original b.SchDoc").hexdigest()},
                                              "open_before": open_before})
    assert "failed" not in done and done["reopened"] == open_before
    helper = (PLUGIN / "AnnotateTransaction.cs").read_text(encoding="utf-8")
    assert "AnnotateApply.ReopenRestored(written, partial, openBefore" in helper           # ROLLBACK_FAILED path
    assert "AnnotateApply.ReopenRestored(written, restored, openBefore" in helper          # rolled-back path
