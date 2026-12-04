"""Project library dependencies are staged with the project (etch check/sync/eco/outputs)."""
from __future__ import annotations

from pathlib import Path

import pytest

from etch_for_altium import etch_daily


def _repo(tmp_path: Path) -> Path:
    root = tmp_path / "repo"
    (root / ".git").mkdir(parents=True)
    return root


def _project(folder: Path, body: str, name: str = "Board.PrjPcb") -> Path:
    folder.mkdir(parents=True, exist_ok=True)
    project = folder / name
    project.write_text(body, encoding="utf-8")
    return project


class _Bridge:
    def __init__(self, uploads, remote):
        self.uploads, self.remote = uploads, remote

    def upload_artifact(self, local, native, *, overwrite, expected_current_sha256):
        self.uploads.append(native)
        self.remote[native] = etch_daily.sha256_file(local)


def _stager(tmp_path, monkeypatch, remote=None):
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    remote = {} if remote is None else remote
    uploads: list[str] = []
    bridge = _Bridge(uploads, remote)
    stager = etch_daily.Stager(bridge, settings, log=lambda line: None)
    monkeypatch.setattr(stager, "remote_sha256", lambda native: remote.get(native))
    return stager, uploads, remote


def test_parser_reads_library_documents_and_search_paths_only(tmp_path):
    project = _project(tmp_path, "\ufeff[Design]\nVersion=1.0\n"
                       "[Document1]\nDocumentPath=Top.SchDoc\n"
                       "[Document2]\nDocumentPath=..\\Libs\\Parts.SCHLIB\n"
                       "[Document3]\nDocumentPath=..\\Libs\\PCB1.PcbLib\n"
                       "[GeneratedDocument1]\nDocumentPath=Out\\Board.IntLib\n"
                       "[SearchPath1]\nPath=..\\Shared\nIncludeSubFolders=1\n"
                       "[DeviceSheetFolder1]\nPath=..\\Sheets\nIncludeSubFolders=0\n")
    found = etch_daily.project_dependencies(project)
    assert [(item.source, item.kind, item.reference, item.include_subfolders) for item in found] == [
        ("Document2", "library", "..\\Libs\\Parts.SCHLIB", False),
        ("Document3", "library", "..\\Libs\\PCB1.PcbLib", False),
        ("SearchPath1", "search-path", "..\\Shared", True)]


def test_plan_resolves_relative_libraries_search_paths_and_libpkg_members(tmp_path):
    root = _repo(tmp_path)
    libs = root / "hardware" / "altium"
    libs.mkdir(parents=True)
    for name in ("example.SchLib", "example.PcbLib", "notes.txt"):
        (libs / name).write_bytes(name.encode())
    _project(libs, "[Design]\n[Document1]\nDocumentPath=example.SchLib\n[Document2]\nDocumentPath=member\\extra.PcbLib\n",
             "example.LibPkg")
    (libs / "member").mkdir()
    (libs / "member" / "extra.PcbLib").write_bytes(b"x")
    shared = root / "shared"
    (shared / "deep").mkdir(parents=True)
    (shared / "top.IntLib").write_bytes(b"i")
    (shared / "deep" / "sub.PcbLib").write_bytes(b"s")
    project = _project(libs / "validation", "[Design]\n[Document1]\nDocumentPath=a.SchDoc\n"
                       "[Document2]\nDocumentPath=..\\EXAMPLE.pcblib\n"          # Windows-style, case differs
                       "[Document3]\nDocumentPath=..\\example.LibPkg\n"
                       "[SearchPath1]\nPath=..\\..\\..\\shared\nIncludeSubFolders=0\n")
    planned = [path.relative_to(root.resolve()).as_posix() for path in etch_daily.plan_project_dependencies(project)]
    assert planned == ["hardware/altium/example.LibPkg", "hardware/altium/example.PcbLib",
                       "hardware/altium/example.SchLib", "hardware/altium/member/extra.PcbLib", "shared/top.IntLib"]
    (project).write_text("[Design]\n[SearchPath1]\nPath=..\\..\\..\\shared\\*.PcbLib\nIncludeSubFolders=1\n")
    planned = [path.relative_to(root.resolve()).as_posix() for path in etch_daily.plan_project_dependencies(project)]
    assert planned == ["shared/deep/sub.PcbLib"]


@pytest.mark.parametrize("reference,reason", [("C:\\Libraries\\Vendor.IntLib", "outside-repo"),
                                              ("..\\..\\..\\..\\elsewhere\\Vendor.PcbLib", "outside-repo"),
                                              ("..\\Missing.PcbLib", "missing")])
def test_plan_refuses_libraries_outside_the_repo_or_missing(tmp_path, reference, reason):
    root = _repo(tmp_path)
    project = _project(root / "boards" / "main", f"[Design]\n[Document1]\nDocumentPath={reference}\n")
    with pytest.raises(etch_daily.ProjectDependencyError) as caught:
        etch_daily.plan_project_dependencies(project)
    assert caught.value.reason == reason and caught.value.source == "Board.PrjPcb [Document1]"
    assert "Vendor" in str(caught.value) or "Missing.PcbLib" in str(caught.value)


def test_plan_refuses_a_missing_search_path_and_an_lfs_pointer(tmp_path):
    root = _repo(tmp_path)
    project = _project(root / "board", "[Design]\n[SearchPath1]\nPath=..\\libs\n")
    with pytest.raises(etch_daily.ProjectDependencyError, match="missing"):
        etch_daily.plan_project_dependencies(project)
    (root / "libs").mkdir()
    (root / "libs" / "big.PcbLib").write_bytes(b"version https://git-lfs.github.com/spec/v1\noid sha256:00\n")
    with pytest.raises(ValueError, match="Git LFS pointer"):
        etch_daily.plan_project_dependencies(project)


def test_a_project_outside_any_repo_refuses_external_libraries(tmp_path):
    (tmp_path / "Libs").mkdir()
    (tmp_path / "Libs" / "P.PcbLib").write_bytes(b"p")
    project = _project(tmp_path / "board", "[Design]\n[Document1]\nDocumentPath=..\\Libs\\P.PcbLib\n")
    with pytest.raises(etch_daily.ProjectDependencyError, match=r"P\.PcbLib .*outside the folder of this project") as caught:
        etch_daily.plan_project_dependencies(project)
    assert caught.value.reason == "outside-project"


def _non_git_project(tmp_path: Path) -> Path:
    folder = tmp_path / "Sensor Board - Rev.2"
    for sub, name in (("Schematic", "Main.SchDoc"), ("Schematic", "Power.SchDoc"), ("Layout", "Board.PcbDoc"),
                      ("Libs", "Parts.PcbLib")):
        (folder / sub).mkdir(parents=True, exist_ok=True)
        (folder / sub / name).write_bytes(name.encode())
    return _project(folder, "[Design]\n[Document1]\nDocumentPath=Schematic\\Main.SchDoc\n"
                    "[Document2]\nDocumentPath=schematic\\Power.SchDoc\n[Document3]\nDocumentPath=Layout\\Board.PcbDoc\n"
                    "[Document4]\nDocumentPath=Libs\\Parts.PcbLib\n", "Sensor.PrjPcb")


def test_a_non_git_project_stages_all_subfolders_into_one_slot_with_relative_paths(tmp_path, monkeypatch):
    project = _non_git_project(tmp_path)
    assert etch_daily.repo_root(project) is None
    stager, uploads, _ = _stager(tmp_path, monkeypatch)
    result = etch_daily.stage_project(stager, project)
    slot = result["directory"]
    assert slot.startswith(stager.settings.host_work_root + "\\_local\\")
    assert sorted(uploads) == sorted(f"{slot}\\{name}" for name in (
        "Sensor.PrjPcb", "Schematic\\Main.SchDoc", "Schematic\\Power.SchDoc", "Layout\\Board.PcbDoc", "Libs\\Parts.PcbLib"))
    assert result["dependencies"] == [f"{slot}\\Libs\\Parts.PcbLib"]
    # every per-file caller (export, outputs, pull) maps documents to the same slot
    assert etch_daily.slot_path(stager.settings, project.parent / "Layout" / "Board.PcbDoc") == f"{slot}\\Layout\\Board.PcbDoc"


def test_staging_refuses_a_project_whose_listed_documents_would_not_be_staged(tmp_path, monkeypatch):
    project = _non_git_project(tmp_path)
    (project.parent / "Layout" / "Board.PcbDoc").unlink()
    (project.parent / "History").mkdir()
    (project.parent / "History" / "Old.SchDoc").write_bytes(b"h")
    project.write_text(project.read_text() + "[Document5]\nDocumentPath=History\\Old.SchDoc\n"
                       "[Document6]\nDocumentPath=C:\\Elsewhere\\Far.SchDoc\n"
                       "[Document7]\nDocumentPath=OUTPUT\\Gerber\\Board.GTL\n[Document8]\nDocumentPath=Bom\\Board.BomDoc\n")
    stager, uploads, _ = _stager(tmp_path, monkeypatch)
    with pytest.raises(etch_daily.StagingDocumentMissing) as caught:
        etch_daily.stage_project(stager, project)
    assert caught.value.code == "STAGING_DOCUMENT_MISSING" and uploads == []
    assert caught.value.missing == ["Layout\\Board.PcbDoc", "History\\Old.SchDoc", "C:\\Elsewhere\\Far.SchDoc"]


def test_cli_reports_the_staging_error_code():
    from etch_for_altium import etch_cli
    assert etch_cli._error_code(etch_daily.StagingDocumentMissing(Path("x.PrjPcb"), ["a"])) == "STAGING_DOCUMENT_MISSING"
    assert etch_cli._error_code(ValueError("x")) == "VALUEERROR"


def test_staging_sends_dependencies_to_repo_relative_slots_with_assets_and_skips_unchanged(tmp_path, monkeypatch):
    root = _repo(tmp_path)
    libs = root / "hardware" / "altium"
    (libs / "example.assets" / "models").mkdir(parents=True)
    (libs / "example.PcbLib").write_bytes(b"pcblib")
    (libs / "example.assets" / "models" / "r.step").write_bytes(b"step")
    project = _project(libs / "validation", "[Design]\n[Document1]\nDocumentPath=v.SchDoc\n[Document2]\nDocumentPath=..\\example.PcbLib\n")
    (libs / "validation" / "v.SchDoc").write_bytes(b"sch")
    stager, uploads, remote = _stager(tmp_path, monkeypatch)
    work = stager.settings.host_work_root
    result = etch_daily.stage_project(stager, project)
    assert sorted(uploads) == sorted([
        f"{work}\\hardware\\altium\\validation\\Board.PrjPcb", f"{work}\\hardware\\altium\\validation\\v.SchDoc",
        f"{work}\\hardware\\altium\\example.PcbLib", f"{work}\\hardware\\altium\\example.assets\\models\\r.step"])
    assert result["dependencies"] == [f"{work}\\hardware\\altium\\example.PcbLib"]
    assert result["dependencies_uploaded"] == 1 and result["dependency_assets_uploaded"] == 1 and result["uploaded"] == 3
    uploads.clear()
    again = etch_daily.stage_project(stager, project)                 # nothing changed: only the project is probed
    assert uploads == [] and again["dependencies_uploaded"] == 0 and again["dependency_assets_uploaded"] == 0
    (libs / "example.PcbLib").write_bytes(b"pcblib v2")
    etch_daily.stage_project(stager, project)
    assert uploads == [f"{work}\\hardware\\altium\\example.PcbLib"]


def test_staging_refuses_before_any_upload_and_keeps_host_edited_dependencies(tmp_path, monkeypatch):
    root = _repo(tmp_path)
    project = _project(root / "board", "[Design]\n[Document1]\nDocumentPath=..\\libs\\Gone.PcbLib\n")
    stager, uploads, _ = _stager(tmp_path, monkeypatch)
    with pytest.raises(etch_daily.ProjectDependencyError, match="Gone.PcbLib"):
        etch_daily.stage_project(stager, project)
    assert uploads == []
    (root / "libs").mkdir()
    library = root / "libs" / "Gone.PcbLib"
    library.write_bytes(b"mac")
    native = etch_daily.slot_path(stager.settings, library)
    stager.manifest.set(native, "a" * 64, library)                   # last synced version
    stager2, uploads2, _ = _stager(tmp_path, monkeypatch, {native: "b" * 64})   # host copy changed since
    with pytest.raises(etch_daily.SlotConflict, match="libs/Gone.PcbLib"):
        etch_daily.stage_project(stager2, project)
    assert native not in uploads2


def test_a_read_only_stage_warns_about_missing_libraries_instead_of_failing(tmp_path, monkeypatch):
    project = _non_git_project(tmp_path)
    (project.parent / "Libs" / "Parts.PcbLib").unlink()
    stager, uploads, _ = _stager(tmp_path, monkeypatch)
    with pytest.raises(etch_daily.ProjectDependencyError, match="Parts.PcbLib .*missing locally"):
        etch_daily.stage_project(stager, project)
    lines: list[str] = []
    stager.log = lines.append
    result = etch_daily.stage_project(stager, project, allow_missing_libraries=True)
    assert result["dependencies"] == [] and len(uploads) == 4
    assert len(lines) == 1 and lines[0].startswith("WARNING: project library ") and "Parts.PcbLib" in lines[0]


def test_probe_all_finds_a_host_edit_behind_an_unchanged_local_file_and_can_report_it(tmp_path, monkeypatch):
    root = _repo(tmp_path)
    project = _project(root / "board", "[Design]\n[Document1]\nDocumentPath=Board.SchDoc\n")
    (project.parent / "Board.SchDoc").write_bytes(b"sch")
    stager, _uploads, _ = _stager(tmp_path, monkeypatch)
    etch_daily.stage_project(stager, project)
    sheet = project.parent / "Board.SchDoc"
    native = etch_daily.slot_path(stager.settings, sheet)
    digest = etch_daily.sha256_file(sheet)
    # The manifest trusts the local hash; only a forced probe sees that the host copy was edited.
    host = {native: "e" * 64, etch_daily.slot_path(stager.settings, project): etch_daily.sha256_file(project)}
    stager2, uploads2, _ = _stager(tmp_path, monkeypatch, host)
    stager2.manifest.set(native, digest, sheet)
    assert etch_daily.stage_project(stager2, project)["host_changed"] == []
    with pytest.raises(etch_daily.SlotConflict, match="Board.SchDoc"):
        etch_daily.stage_project(stager2, project, probe_all=True)
    result = etch_daily.stage_project(stager2, project, probe_all=True, report_host_changes=True)
    assert result["host_changed"] == [{"path": "Board.SchDoc", "host_sha256": "e" * 64, "local_sha256": digest}]
    assert native not in uploads2 and result["pushed"][str(sheet.resolve())] == digest
    files, external, _assets = etch_daily.project_upload_plan(project)
    assert sheet.resolve() in files and files[0] == project.resolve() and external == []
