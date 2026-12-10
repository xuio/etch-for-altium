"""U04 device sheets: folder listing, sealed plan, refusals, and the hash-bound schematic.block.apply call."""

import hashlib
import json
from pathlib import Path

import pytest

from etch_for_altium import etch_cli, etch_device_sheet as ds

SHA = "a" * 64


def _project(tmp_path: Path, extra: str = "") -> Path:
    (tmp_path / "Sheets" / "deep").mkdir(parents=True)
    (tmp_path / "Sheets" / "PowerIn.SchDoc").write_bytes(b"power")
    (tmp_path / "Sheets" / "deep" / "Usb.SchDoc").write_bytes(b"usb")
    (tmp_path / "Sheets" / "notes.txt").write_bytes(b"x")
    project = tmp_path / "prj" / "Board.PrjPcb"
    project.parent.mkdir()
    project.write_text("\ufeff[Design]\nVersion=1.0\n[Document1]\nDocumentPath=Top.SchDoc\n" + extra +
                       "[DeviceSheetFolder1]\nPath=..\\Sheets\nIncludeSubFolders=0\n")
    return project


def _plan(project: Path, **over):
    args = dict(sheet="powerin.schdoc", target="C:\\p\\Top.SchDoc", target_sha256=SHA, at_nm=[0, 0],
                size_nm=[254000, 254000], stable_id="ds-power")
    args.update(over)
    return ds.plan(project, **args)


def test_list_reads_folders_and_only_top_level_schdocs(tmp_path):
    listing = ds.list_sheets(_project(tmp_path))
    assert listing["folders"] == [{"source": "DeviceSheetFolder1", "path": "..\\Sheets", "include_subfolders": False,
                                   "host_only": False, "exists": True}]
    assert [(s["name"], s["sha256"], s["in_project"]) for s in listing["sheets"]] == [
        ("PowerIn.SchDoc", hashlib.sha256(b"power").hexdigest(), False)]


def test_subfolders_and_missing_folder(tmp_path):
    project = _project(tmp_path)
    project.write_text(project.read_text().replace("IncludeSubFolders=0", "IncludeSubFolders=1") +
                       "[DeviceSheetFolder2]\nPath=..\\Gone\nIncludeSubFolders=0\n")
    listing = ds.list_sheets(project)
    assert [f["exists"] for f in listing["folders"]] == [True, False]
    assert sorted(s["name"] for s in listing["sheets"]) == ["PowerIn.SchDoc", "Usb.SchDoc"]


def test_plan_is_sealed_and_builds_device_sheet_instance(tmp_path):
    value = _plan(_project(tmp_path))
    assert value["instance"] == {"stable_id": "ds-power", "mode": "device-sheet", "name": "PowerIn",
                                 "file_name": "PowerIn.SchDoc", "at_nm": [0, 0], "size_nm": [254000, 254000]}
    params = ds.check(value, receipt=value["plan_sha256"], current_sha256=SHA, if_hash=SHA)
    assert params == {"path": "C:\\p\\Top.SchDoc", "expected_sha256": SHA, "instances": [value["instance"]]}


@pytest.mark.parametrize("over,code", [
    ({"sheet": "Nope.SchDoc"}, "DEVICE_SHEET_NOT_FOUND"),
    ({"target_sha256": "A" * 64}, "DEVICE_SHEET_HASH_INVALID"),
    ({"size_nm": [0, 1]}, "DEVICE_SHEET_GEOMETRY_INVALID"),
])
def test_plan_refusals(tmp_path, over, code):
    with pytest.raises(ds.DeviceSheetError) as error:
        _plan(_project(tmp_path), **over)
    assert error.value.code == code


def test_sheet_that_is_a_project_document_is_refused(tmp_path):
    project = _project(tmp_path, "[Document2]\nDocumentPath=..\\Sheets\\PowerIn.SchDoc\n")
    with pytest.raises(ds.DeviceSheetError) as error:
        _plan(project)
    assert error.value.code == "DEVICE_SHEET_IN_PROJECT"


def test_check_refusals(tmp_path):
    project = _project(tmp_path)
    value = _plan(project)
    receipt = value["plan_sha256"]
    cases = [
        (dict(value, schema="x"), receipt, SHA, None, "DEVICE_SHEET_PLAN_SCHEMA"),
        (dict(value, instance={**value["instance"], "name": "X"}), receipt, SHA, None, "DEVICE_SHEET_PLAN_HASH_MISMATCH"),
        (value, "0" * 64, SHA, None, "DEVICE_SHEET_RECEIPT_MISMATCH"),
        (value, receipt, SHA, "b" * 64, "DEVICE_SHEET_IF_HASH_MISMATCH"),
        (value, receipt, "c" * 64, None, "DEVICE_SHEET_PLAN_STALE"),
    ]
    for doc, rec, current, if_hash, code in cases:
        with pytest.raises(ds.DeviceSheetError) as error:
            ds.check(doc, receipt=rec, current_sha256=current, if_hash=if_hash)
        assert error.value.code == code
    (tmp_path / "Sheets" / "PowerIn.SchDoc").write_bytes(b"edited")
    with pytest.raises(ds.DeviceSheetError) as error:
        ds.check(value, receipt=receipt, current_sha256=SHA)
    assert error.value.code == "DEVICE_SHEET_CHANGED"


def test_apply_calls_block_apply_once_and_dry_run_calls_nothing(tmp_path):
    value = _plan(_project(tmp_path))
    calls = []

    class Bridge:
        def call(self, name, params):
            calls.append((name, params))
            return {"status": "applied"}

    dry = ds.apply(Bridge(), value, receipt=value["plan_sha256"], current_sha256=lambda: SHA, dry_run=True)
    assert dry["status"] == "dry-run" and calls == []
    done = ds.apply(Bridge(), value, receipt=value["plan_sha256"], current_sha256=lambda: SHA)
    assert done["status"] == "applied" and [c[0] for c in calls] == ["schematic.block.apply"]


def test_cli_lists_device_sheets(tmp_path, capsys):
    assert etch_cli.main(["device-sheet", "list", str(_project(tmp_path)), "--json"]) == 0
    assert "PowerIn.SchDoc" in capsys.readouterr().out


def test_block_apply_accepts_device_sheet_mode():
    source = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/ReusableBlockActions.cs").read_text()
    assert '"device-sheet"' in source and "eSheetSymbolType_DeviceSheet" in source


ROOT = Path(__file__).resolve().parents[1]
HOST_FOLDER = "C:\\AltiumAutomation\\codex-research\\b11\\run5\\device-sheets"


def _host_project(tmp_path: Path) -> Path:
    project = tmp_path / "prj" / "Board.PrjPcb"
    project.parent.mkdir(parents=True)
    project.write_text("[Design]\nVersion=1.0\n[DeviceSheetFolder1]\nPath=" + HOST_FOLDER + "\nIncludeSubFolders=0\n")
    (tmp_path / "mirror").mkdir()
    (tmp_path / "mirror" / "B11_Device.SchDoc").write_bytes(b"device")
    return project


def test_cli_device_sheet_apply_dry_run_routes_through_main(tmp_path, monkeypatch, capsys):
    value = _plan(_project(tmp_path))
    plan_file = tmp_path / "p.json"
    plan_file.write_text(json.dumps(value))

    class Stager:
        def __init__(self, bridge, settings, **_):
            pass

        def remote_sha256(self, path):
            return SHA

    monkeypatch.setattr(etch_cli, "_bridge", lambda args: object())
    monkeypatch.setattr(etch_cli.etch_daily, "Stager", Stager)
    assert etch_cli.main(["device-sheet", "apply", str(plan_file), "--receipt", value["plan_sha256"], "--dry-run", "--json"]) == 0
    assert json.loads(capsys.readouterr().out)["status"] == "dry-run"


def test_unmapped_host_folder_is_never_resolved_against_the_cwd(tmp_path, monkeypatch):
    project = _host_project(tmp_path)
    decoy = tmp_path / "cwd" / HOST_FOLDER          # the U04-LIVE1 workaround: a literal directory of that name
    decoy.mkdir(parents=True)
    (decoy / "B11_Device.SchDoc").write_bytes(b"decoy")
    monkeypatch.chdir(tmp_path / "cwd")
    listing = ds.list_sheets(project)
    assert listing["sheets"] == []
    assert listing["folders"][0]["exists"] is False and listing["folders"][0]["host_only"] is True
    with pytest.raises(ds.DeviceSheetError) as error:
        ds.plan(project, sheet="B11_Device.SchDoc", target="C:\\p\\Top.SchDoc", target_sha256=SHA, at_nm=[0, 0],
                size_nm=[254000, 254000], stable_id="ds")
    assert error.value.code == "DEVICE_SHEET_HOST_PATH_UNMAPPED"


def test_host_map_resolves_absolute_windows_folder_and_is_sealed(tmp_path):
    project = _host_project(tmp_path)
    host_map = {"c:\\altiumautomation\\codex-research\\b11\\run5": str(tmp_path)}
    (tmp_path / "device-sheets").mkdir()
    (tmp_path / "device-sheets" / "B11_Device.SchDoc").write_bytes(b"device")
    listing = ds.list_sheets(project, host_map=host_map)
    assert [s["name"] for s in listing["sheets"]] == ["B11_Device.SchDoc"]
    assert listing["folders"][0]["exists"] is True and listing["folders"][0]["host_only"] is False
    value = ds.plan(project, sheet="b11_device.schdoc", target="C:\\p\\Top.SchDoc", target_sha256=SHA, at_nm=[0, 0],
                    size_nm=[254000, 254000], stable_id="ds", host_map=host_map)
    assert value["host_map"] == host_map
    assert ds.check(value, receipt=value["plan_sha256"], current_sha256=SHA)["expected_sha256"] == SHA


def test_cli_host_map_option(tmp_path, capsys):
    project = _host_project(tmp_path)
    (tmp_path / "device-sheets").mkdir()
    (tmp_path / "device-sheets" / "B11_Device.SchDoc").write_bytes(b"device")
    assert etch_cli.main(["device-sheet", "list", str(project), "--host-map",
                          "C:\\AltiumAutomation\\codex-research\\b11\\run5=" + str(tmp_path), "--json"]) == 0
    assert "B11_Device.SchDoc" in capsys.readouterr().out
    assert etch_cli.main(["device-sheet", "list", str(project), "--host-map", "no-equals-sign"]) == 2


def test_block_readback_reads_the_native_symbol_type():
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/ReusableBlockActions.cs").read_text()
    plan = (ROOT / "native/managed-plugin/src/Etch.Plugin/SheetHierarchyPlan.cs").read_text()
    assert "Internal_GetState_SymbolType()" in source and "SheetHierarchyPlan.ReadbackMode(" in source
    assert '"device-sheet" => "device-sheet"' in plan


def test_block_apply_has_a_test_only_fault_hook():
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/ReusableBlockActions.cs").read_text()
    assert '"fault_after"' in source and "SCHEMATIC_BLOCK_FORCED_FAULT" in source and "SCHEMATIC_BLOCK_FAULT_INVALID" in source
    assert source.index('FaultAt(fault, "save")') < source.index("SCHEMATIC_BLOCK_APPLY_ROLLED_BACK")
