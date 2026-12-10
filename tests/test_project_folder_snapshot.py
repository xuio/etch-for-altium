"""Native-save folder receipt for variant apply/delete (VARIANT-APPLY-STRUCTURE-FILE, VARIANT-RECEIPT-HISTORY-ZIP).

A native project save may create/change <stem>.PrjPCBStructure and create History/*.Zip; both are declared in the
receipt with hashes. Every other created, changed or removed top-level file stays an unrelated change.
"""

from __future__ import annotations

import hashlib
import json
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
APPLY = (PLUGIN / "VariantStateActions.cs").read_text()
DELETE = (PLUGIN / "VariantDeleteActions.cs").read_text()


def snapshot(tmp_path: Path, project: Path, before=None, ignore=()) -> dict:
    request = tmp_path / ("req-%d.json" % len(list(tmp_path.glob("req-*.json"))))
    body = {"project": str(project), "ignore": [str(value) for value in ignore]}
    if before is not None:
        body["before"] = before
    request.write_text(json.dumps(body))
    out = subprocess.check_output(["dotnet", str(ensure_cli()), "project-folder-snapshot", "--input", str(request)], text=True)
    return json.loads(out)


def folder(tmp_path: Path) -> Path:
    root = tmp_path / "proj"
    (root / "History").mkdir(parents=True)
    (root / "Board.PrjPcb").write_text("project v1")
    (root / "Sheet.SchDoc").write_text("sheet")
    (root / "History" / "Board.~(1).PrjPcb.Zip").write_bytes(b"old history")
    return root / "Board.PrjPcb"


def sha(path: Path) -> str:
    return "sha256:" + hashlib.sha256(path.read_bytes()).hexdigest()


def test_capture_lists_top_level_files_and_history_zips_but_not_the_project(tmp_path):
    project = folder(tmp_path)
    (project.parent / "History" / "note.txt").write_text("not a zip")
    capture = snapshot(tmp_path, project)
    assert sorted(capture) == ["History/Board.~(1).PrjPcb.Zip", "Sheet.SchDoc"]
    assert capture["Sheet.SchDoc"] == sha(project.parent / "Sheet.SchDoc")


def test_created_structure_file_and_new_history_zip_are_declared_with_hashes(tmp_path):
    project = folder(tmp_path)
    before = snapshot(tmp_path, project)
    project.write_text("project v2")
    structure = project.parent / "Board.PrjPCBStructure"
    structure.write_text("structure")
    history = project.parent / "History" / "Board.~(2).PrjPcb.Zip"
    history.write_bytes(b"new history")
    outcome = snapshot(tmp_path, project, before)
    assert outcome["clean"] is True
    assert outcome["declared"] == [
        {"path": "Board.PrjPCBStructure", "sha256": sha(structure), "rule": "native-save-project-structure", "change": "created"},
        {"path": "History/Board.~(2).PrjPcb.Zip", "sha256": sha(history), "rule": "native-save-history-zip", "change": "created"},
    ]


def test_changed_structure_file_is_declared(tmp_path):
    project = folder(tmp_path)
    structure = project.parent / "Board.PrjPCBStructure"
    structure.write_text("structure v1")
    before = snapshot(tmp_path, project)
    structure.write_text("structure v2")
    outcome = snapshot(tmp_path, project, before)
    assert outcome["clean"] is True and outcome["declared"][0]["change"] == "changed"


def test_any_other_change_is_unrelated(tmp_path):
    project = folder(tmp_path)
    (project.parent / "Other.PrjPCBStructure").write_text("x")
    before = snapshot(tmp_path, project)
    (project.parent / "Sheet.SchDoc").write_text("edited")
    (project.parent / "Other.PrjPCBStructure").write_text("y")
    (project.parent / "History" / "Board.~(1).PrjPcb.Zip").write_bytes(b"rewritten")
    (project.parent / "Stray.txt").write_text("new")
    outcome = snapshot(tmp_path, project, before)
    assert outcome["clean"] is False and outcome["declared"] == []
    assert outcome["changed"] == ["History/Board.~(1).PrjPcb.Zip", "Other.PrjPCBStructure", "Sheet.SchDoc"]
    assert outcome["created"] == ["Stray.txt"]
    (project.parent / "Sheet.SchDoc").unlink()
    assert snapshot(tmp_path, project, before)["removed"] == ["Sheet.SchDoc"]


def test_etch_outputs_in_the_folder_are_ignored(tmp_path):
    project = folder(tmp_path)
    journal = project.parent / "apply.journal.json"
    before = snapshot(tmp_path, project, ignore=[journal])
    journal.write_text("{}")
    assert snapshot(tmp_path, project, before, ignore=[journal])["clean"] is True


def test_variant_apply_receipt_declares_native_save_files():
    apply = APPLY[APPLY.index("var receipt = new JsonObject"):APPLY.index("ApprovalAttributionActions.Attach(receipt")]
    assert '["native_save_files"]' in apply
    body = APPLY[:APPLY.index("var receipt = new JsonObject")]
    assert "ProjectFolderSnapshot.Capture(" in body and "ProjectFolderSnapshot.Compare(" in body
    assert '"VARIANT_APPLY_UNRELATED_FILE_CHANGE"' in APPLY


def test_variant_delete_sibling_check_uses_the_snapshot_and_receipt_declares_files():
    check = DELETE[DELETE.index("private static ProjectFolderSnapshot.Outcome RequireSiblingsUnchanged("):]
    check = check[:check.index("private static IProject Open(")]
    assert "ProjectFolderSnapshot.Compare(" in check and '"VARIANT_DELETE_UNRELATED_FILE_CHANGE"' in check
    delete = DELETE[DELETE.index("var consumption = new JsonObject"):DELETE.index("ApprovalAttributionActions.Attach(consumption")]
    assert '["native_save_files"]' in delete


# Rollback (main ruling 02:28): the snapshot keeps the bytes of the allowed native-save files that exist before the op;
# rollback restores changed ones from those bytes and deletes the ones the op created, so the post-rollback snapshot
# equals the pre snapshot. Unrelated changes are never touched by rollback (etch has no bytes for them) and stay reported.


def rollback(tmp_path: Path, project: Path, steps: list[dict], ignore=()) -> dict:
    request = tmp_path / ("rb-%d.json" % len(list(tmp_path.glob("rb-*.json"))))
    request.write_text(json.dumps({"project": str(project), "ignore": [str(value) for value in ignore], "rollback": steps}))
    out = subprocess.check_output(["dotnet", str(ensure_cli()), "project-folder-snapshot", "--input", str(request)], text=True)
    return json.loads(out)


def test_rollback_deletes_native_save_files_the_op_created(tmp_path):
    project = folder(tmp_path)
    structure = project.parent / "Board.PrjPCBStructure"
    history = project.parent / "History" / "Board.~(2).PrjPcb.Zip"
    result = rollback(tmp_path, project, [{"op": "write", "path": str(structure), "text": "structure"},
                                          {"op": "write", "path": str(history), "text": "new history"}])
    assert not structure.exists() and not history.exists()
    assert sorted(result["deleted"]) == ["Board.PrjPCBStructure", "History/Board.~(2).PrjPcb.Zip"]
    assert result["post"] == result["pre"] and result["equal"] is True


def test_rollback_restores_a_changed_structure_file_from_the_kept_bytes(tmp_path):
    project = folder(tmp_path)
    structure = project.parent / "Board.PrjPCBStructure"
    structure.write_bytes(b"structure v1\r\n")
    result = rollback(tmp_path, project, [{"op": "write", "path": str(structure), "text": "structure v2"}])
    assert structure.read_bytes() == b"structure v1\r\n"
    assert result["restored"] == ["Board.PrjPCBStructure"] and result["equal"] is True


def test_rollback_never_touches_unrelated_changes_and_reports_them(tmp_path):
    project = folder(tmp_path)
    sheet = project.parent / "Sheet.SchDoc"
    result = rollback(tmp_path, project, [{"op": "write", "path": str(sheet), "text": "edited"}])
    assert sheet.read_text() == "edited"
    assert result["equal"] is False and result["outcome"]["changed"] == ["Sheet.SchDoc"]


def test_variant_apply_rollback_restores_the_native_save_folder():
    catch = APPLY[APPLY.index("File.Copy(backup, input.ProjectPath, true);"):]
    catch = catch[:catch.index('"VARIANT_ROLLBACK_FAILED"')]
    assert "ProjectFolderSnapshot.Restore(folderBefore, input.ProjectPath, etchOutputs)" in catch
    assert '"native_save_rollback"' in catch


def test_variant_delete_rollback_restores_the_native_save_folder_before_the_sibling_check():
    body = DELETE[DELETE.index("private static object Rollback("):DELETE.index("private static ProjectFolderSnapshot.Outcome RequireSiblingsUnchanged(")]
    assert body.index("ProjectFolderSnapshot.Restore(folderBefore, path)") < body.index("var changed = siblings")
    assert "native_save_rollback" in body


# VARIANT-DELETE-HISTORY-DIR (main ruling 04:15): a rollback leaves the folder tree as before too. A directory the
# native save created (History) is removed when it is empty at rollback; pre-existing or non-empty ones are kept.


def bare_folder(tmp_path: Path) -> Path:
    root = tmp_path / "bare"
    root.mkdir()
    (root / "Board.PrjPcb").write_text("project v1")
    (root / "Keep").mkdir()
    return root / "Board.PrjPcb"


def test_rollback_removes_an_empty_history_dir_the_save_created(tmp_path):
    project = bare_folder(tmp_path)
    history = project.parent / "History"
    result = rollback(tmp_path, project, [{"op": "write", "path": str(history / "Board.~(1).PrjPcb.Zip"), "text": "zip"}])
    assert not history.exists()
    assert result["deleted"] == ["History/Board.~(1).PrjPcb.Zip"] and result["removed_directories"] == ["History"]
    assert result["post_directories"] == result["pre_directories"] == ["Keep"] and result["equal"] is True


def test_rollback_keeps_pre_existing_and_non_empty_created_dirs(tmp_path):
    project = bare_folder(tmp_path)
    other = project.parent / "Other"
    result = rollback(tmp_path, project, [{"op": "write", "path": str(other / "note.txt"), "text": "unrelated"}])
    assert (project.parent / "Keep").is_dir() and (other / "note.txt").exists()
    assert result["removed_directories"] == [] and result["equal"] is False


def test_variant_apply_fault_after_save_follows_the_native_save():
    body = APPLY[APPLY.index("internal static object Apply("):APPLY.index('"VARIANT_ROLLBACK_FAILED"')]
    save = body.index("RestartRollbackCore.SealSaved(); }")
    fault = body.index('SaveFault(faultAfter)')
    assert save < fault < body.index("CloseProject(input.ProjectPath);", save)
    assert body.index('"FAULT_AFTER_INVALID"') < body.index("ProjectFolderSnapshot.Capture(")
