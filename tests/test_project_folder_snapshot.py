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
