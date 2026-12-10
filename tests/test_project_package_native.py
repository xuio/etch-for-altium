"""project.package.apply engine "native": Altium's Project Packager through the typed
IWSM_Workspace.DM_CreateProjectPackage with a managed IProjectPackagerConfig. The zip check and the target
checks live in ProjectPackageCore (run here via ProviderDataCli); the Altium call is checked on its source."""
import zipfile
from pathlib import Path

from tests.providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin"
ACTIONS = (PLUGIN / "ProjectPackageActions.cs").read_text()


def _project(root: Path) -> dict:
    proj = root / "proj"
    proj.mkdir(parents=True)
    (proj / "Demo.PrjPcb").write_text("[Design]\n")
    (proj / "Power.SchDoc").write_bytes(b"sheet-a")
    (proj / "Board.PcbDoc").write_bytes(b"board")
    return {"project": str(proj / "Demo.PrjPcb"), "members": [str(proj / "Power.SchDoc"), str(proj / "Board.PcbDoc")]}


def _zip(path: Path, names: list[str]) -> str:
    with zipfile.ZipFile(path, "w") as archive:
        for name in names:
            archive.writestr(name, b"x")
    return str(path)


def test_native_archive_is_read_back_against_the_project_members(tmp_path):
    spec = _project(tmp_path)
    good = _zip(tmp_path / "good.zip", ["Demo/Demo.PrjPcb", "Demo/Power.SchDoc", "Demo/Board.PcbDoc", "Demo/Demo.PrjPcbStructure"])
    (result,) = run_json("project-package", [{"op": "native-inspect", **spec, "archive": good}])
    assert result["entries"] == sorted(["Demo/Demo.PrjPcb", "Demo/Power.SchDoc", "Demo/Board.PcbDoc", "Demo/Demo.PrjPcbStructure"])
    assert result["entry_count"] == 4 and result["missing_members"] == []
    assert result["project_entry"] == "Demo/Demo.PrjPcb"
    assert result["archive_size"] == (tmp_path / "good.zip").stat().st_size
    assert result["archive_sha256"].startswith("sha256:") and result["archive_sha256"] == result["archive_sha256"].lower()
    assert str(tmp_path) not in str(result)


def test_native_archive_refusals(tmp_path):
    spec = _project(tmp_path)
    no_doc = _zip(tmp_path / "nodoc.zip", ["Demo.PrjPcb", "Power.SchDoc"])
    no_prj = _zip(tmp_path / "noprj.zip", ["Power.SchDoc", "Board.PcbDoc"])
    unsafe = _zip(tmp_path / "unsafe.zip", ["Demo.PrjPcb", "Power.SchDoc", "Board.PcbDoc", "../evil.txt"])
    results = run_json("project-package", [
        {"op": "native-inspect", **spec, "archive": str(tmp_path / "absent.zip")},
        {"op": "native-inspect", **spec, "archive": no_doc},
        {"op": "native-inspect", **spec, "archive": no_prj},
        {"op": "native-inspect", **spec, "archive": unsafe},
    ])
    assert [row.get("error") for row in results] == [
        "PACKAGE_NATIVE_NO_ARCHIVE", "PACKAGE_NATIVE_INCOMPLETE", "PACKAGE_NATIVE_INCOMPLETE", "PACKAGE_NATIVE_ENTRY_UNSAFE"]


def test_native_target_checks(tmp_path):
    spec = _project(tmp_path)
    (tmp_path / "taken.zip").write_bytes(b"x")
    results = run_json("project-package", [
        {"op": "native-target", "project": spec["project"], "archive": str(tmp_path / "out.zip")},
        {"op": "native-target", "project": spec["project"], "archive": str(tmp_path / "out.tar")},
        {"op": "native-target", "project": spec["project"], "archive": str(tmp_path / "taken.zip")},
        {"op": "native-target", "project": spec["project"], "archive": str(tmp_path / "proj" / "in.zip")},
    ])
    assert results[0] == {"ok": True}
    assert [row.get("error") for row in results[1:]] == ["PACKAGE_PATH_INVALID", "PACKAGE_EXISTS", "PACKAGE_INSIDE_PROJECT"]


def test_native_engine_is_the_typed_packager_with_no_history_and_no_server_unlink():
    assert '"engine"' in ACTIONS and '"native"' in ACTIONS and '"etch"' in ACTIONS
    assert "DM_CreateProjectPackage(" in ACTIONS and "IProjectPackagerConfig" in ACTIONS
    native = ACTIONS[ACTIONS.index("class NativePackagerConfig"):]
    assert "Log(nameof(GetArchiveHistory), false)" in native and "Log(nameof(GetUnlinkFromServer), false)" in native
    assert "Log(nameof(GetArchiveGenerated), false)" in native and "Log(nameof(GetArchiveEntireProjectTree), false)" in native
    assert "PACKAGE_NATIVE_PARAM_UNSUPPORTED" in ACTIONS  # outputs_directory/library_paths are etch-engine only


def test_native_engine_refuses_any_window_and_keeps_sources():
    body = ACTIONS[ACTIONS.index("static object ApplyNative("):ACTIONS.index("class NativePackagerConfig")]
    assert "ActionDialogPolicy.Start" not in body  # no allow-list: the global monitor fails every modal closed
    assert "DialogPolicyMonitor" not in body and "OwnedTopLevelWindows()" in body  # monitor is host-only, not in the Worker
    assert "PACKAGE_NATIVE_WINDOW" in body and "File.Delete(archivePath)" in body
    assert "PACKAGE_MUTATED_FILE" in body and "FileSha256" in body


def test_native_call_has_a_hard_time_limit_that_fails_closed():
    body = ACTIONS.split("static object ApplyNative", 1)[1].split("static void DeleteArchive", 1)[0]
    assert "NativeTimeLimit" in body and "System.Threading.Timer" in body  # watchdog armed around the call
    assert '"PACKAGE_NATIVE_TIMEOUT"' in body and "504" in body
    assert "config.Abort()" in body and "DeleteArchive(archivePath)" in body.split('"PACKAGE_NATIVE_TIMEOUT"', 1)[0]
    native = ACTIONS.split("class NativePackagerConfig", 1)[1]
    assert "0x80004004" in native  # every getter after the deadline throws E_ABORT


def test_native_probe_is_name_only_and_logs_the_getters():
    body = ACTIONS.split("static object ApplyNative", 1)[1].split("static void DeleteArchive", 1)[0]
    assert "new NativePackagerConfig(Path.GetFileName(archivePath))" in body
    assert "getters = config.Calls()" in body
    native = ACTIONS.split("class NativePackagerConfig", 1)[1]
    assert native.count("Log(nameof(") == 9  # all nine getters are logged
