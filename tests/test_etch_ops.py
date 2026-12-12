from __future__ import annotations

import json
import subprocess
import tarfile

import pytest
import re
from pathlib import Path

from etch_for_altium import etch_ops


class FakeBridge:
    def __init__(self):
        self.calls = []

    def _request(self, method, path, payload=None):
        self.calls.append((method, path, payload))
        return {"ok": True}


def test_dialog_routes_status_and_clear():
    bridge = FakeBridge()
    etch_ops.dialog(bridge, "status")
    etch_ops.dialog(bridge, "clear")
    assert bridge.calls == [("GET", "/v1/dialog-policy", None), ("POST", "/v1/dialog-policy/clear", {})]


def test_dev_deploy_ships_build_inputs_without_build_outputs(monkeypatch):
    shipped = {}

    def fake_run(command):
        if command[0] == "scp" and command[-1].endswith("etch-dev.tar.gz"):
            with tarfile.open(command[-2]) as tar:
                shipped["names"] = tar.getnames()
        if command[0] == "ssh":
            shipped.setdefault("ssh", []).append(command[-1])
            return 'noise\nETCH_STAGING=D:\\Home\\op\\.etch-dev-staging\\ab\n{"status": "reloaded", "seconds": 1.0}'
        if command[0] == "scp":
            shipped.setdefault("scp", []).append(command[-1])
        return ""

    monkeypatch.setattr(etch_ops, "_run", fake_run)
    result = etch_ops.dev_deploy("reload", target="host", health={})
    # elevated inputs are staged in the ssh user's private profile folder, never in the shared C:\Etch\incoming
    assert all(dest.startswith("host:D:/Home/op/.etch-dev-staging/ab/") for dest in shipped["scp"])
    run = next(cmd for cmd in shipped["ssh"] if "-File" in cmd)
    assert '-File "D:\\Home\\op\\.etch-dev-staging\\ab\\etch-dev-reload.ps1"' in run and "incoming" not in run
    assert "Remove-Item -LiteralPath 'D:\\Home\\op\\.etch-dev-staging\\ab'" in shipped["ssh"][-1]
    names = shipped["names"]
    assert result["status"] == "reloaded"
    assert "fixtures/ipc/ad26-template-schema.json" in names
    assert "native/managed-plugin/src/BannedSymbols.txt" in names
    assert any(name.startswith("vendor/nuget/") for name in names)
    assert not any("/bin/" in name or "/obj/" in name for name in names)


class RecordingBridge:
    """Canned action results plus download recording for the daily verbs."""

    def __init__(self, results):
        self.results, self.calls, self.downloads, self.requests = results, [], [], []

    def call(self, action, params=None):
        self.calls.append((action, params))
        return {"result": self.results[action](params) if callable(self.results[action]) else self.results[action]}

    def run_outjob(self, project, outjob, output_directory, *, output_kind, output_medium=None, strict_outputs=False):
        return self.call("outjob.run", {"project_path": project, "path": outjob, "output_directory": output_directory,
                                        "output_kind": output_kind, "output_medium": output_medium})

    def download_artifact(self, native, sha, destination):
        self.downloads.append((native, sha))
        destination.parent.mkdir(parents=True, exist_ok=True)
        destination.write_bytes(b"x")
        return {"path": str(destination), "sha256": sha}

    def _request(self, method, path, payload=None):
        self.requests.append((method, path))
        return self.results[path]


class NoStage:
    settings = None


def test_check_counts_errors_and_groups_drc_rules():
    bridge = RecordingBridge({
        "project.compile_diagnostics": {"success": True,
                                        "violations": [{"error_level": 2}, {"error_level": 1}],
                                        "messages": [{"message_class": "[Error]", "document": "a.SchDoc", "text": "boom"}]},
        "pcb.drc": {"drc_passed": False, "native_violation_count": 3, "report_path": "r.html",
                    "violations": [{"short_descriptor": "Clearance Constraint (1mil < 2mil) Between A And B"},
                                   {"short_descriptor": "Clearance Constraint (1mil < 3mil) Between C And D"},
                                   {"short_descriptor": "Width Constraint (5mil > 4mil)"}]},
    })
    summary = etch_ops.check(bridge, NoStage(), "C:\\w\\p\\x.PrjPcb", drc=True, pcbs=["C:\\w\\p\\x.PcbDoc"])
    assert summary["errors"] == 1 and summary["warnings"] == 1 and not summary["passed"]
    assert summary["drc"][0]["by_rule"] == {"Clearance Constraint": 2, "Width Constraint": 1}
    assert bridge.calls[1] == ("pcb.drc", {"path": "C:\\w\\p\\x.PcbDoc", "report_path": "C:\\w\\p\\x.drc.html"})
    assert etch_ops.format_check(summary)[-1] == "check FAILED"


def test_check_counts_only_what_altium_reports_and_lists_every_counted_violation():
    # A large project: Altium says "no errors found" while 21 violation rows exist, all suppressed by
    # No-ERC directives (7 at error level, 14 at warning level). Those must not count as errors.
    suppressed = [{"error_level": 2 if index < 7 else 1, "suppressed": True, "descriptor": "Floating input",
                   "detail": f"Net N{index}"} for index in range(21)]
    ok = {"success": True, "violation_count": 21, "violations": suppressed,
          "messages": [{"message_class": "[Info]", "document": "x.PrjPcb", "text": "Compile successful, no errors found."}]}
    summary = etch_ops.check(RecordingBridge({"project.compile_diagnostics": ok}), NoStage(), "C:\\w\\p\\x.PrjPcb", drc=False)
    assert (summary["errors"], summary["warnings"], summary["passed"]) == (0, 0, True)
    assert summary["suppressed"] == {"errors": 7, "warnings": 14}
    assert [message["text"] for message in summary["messages"]] == ["Compile successful, no errors found."]
    assert "suppressed: 7 error(s), 14 warning(s)" in etch_ops.format_check(summary)[0]
    # Active violations are counted and each one is listed, even when the panel holds only the summary line.
    active = [{"error_level": 2, "suppressed": False, "descriptor": "Duplicate designator", "detail": "R1 at 1,1"},
              {"error_level": 1, "suppressed": False, "descriptor": "Unconnected pin", "detail": "U1-3"}]
    mixed = {**ok, "violation_count": 23, "violations": active + suppressed}
    summary = etch_ops.check(RecordingBridge({"project.compile_diagnostics": mixed}), NoStage(), "C:\\w\\p\\x.PrjPcb", drc=False)
    assert (summary["errors"], summary["warnings"], summary["passed"]) == (1, 1, False)
    assert [(m["severity"], m["text"]) for m in summary["messages"][1:]] == [
        ("error", "Duplicate designator: R1 at 1,1"), ("warning", "Unconnected pin: U1-3")]


def test_check_pages_violations_past_one_native_page():
    rows = [{"error_level": 2, "suppressed": False, "descriptor": "E", "detail": str(index)} for index in range(7)]

    def page(params):
        offset, limit = params.get("page_offset", 0), 3
        chunk = rows[offset:offset + limit]
        nxt = offset + len(chunk) if offset + len(chunk) < len(rows) else None
        return {"success": True, "violation_count": len(rows), "violations": chunk, "messages": [],
                "diagnostics_page": {"violations_next_offset": nxt}}

    bridge = RecordingBridge({"project.compile_diagnostics": page})
    summary = etch_ops.check(bridge, NoStage(), "C:\\w\\p\\x.PrjPcb", drc=False)
    assert summary["errors"] == 7 and len(summary["messages"]) == 7
    assert [params.get("page_offset", 0) for _, params in bridge.calls] == [0, 3, 6]
    short = RecordingBridge({"project.compile_diagnostics": {"success": True, "violation_count": 9, "violations": rows}})
    with pytest.raises(RuntimeError, match="7 of 9"):
        etch_ops.check(short, NoStage(), "C:\\w\\p\\x.PrjPcb", drc=False)


def test_outputs_downloads_fresh_files_below_the_output_directory(tmp_path):
    out = "C:\\w\\p\\.etch-outputs\\fab"
    bridge = RecordingBridge({"outjob.run": {"files": [{"path": out + "\\Gerber\\x.GTL", "sha256": "sha256:" + "a" * 64}]}})
    result = etch_ops.outputs(bridge, NoStage(), "C:\\w\\p\\x.PrjPcb", "C:\\w\\p\\fab.OutJob", medium="Fabrication",
                              kind="folder", destination=tmp_path)
    assert (tmp_path / "Gerber" / "x.GTL").is_file() and bridge.downloads == [(out + "\\Gerber\\x.GTL", "a" * 64)]
    assert result["output_directory"] == out


@pytest.mark.parametrize("project", ["C:\\w\\p\\x.PrjPcb", "local"])
def test_outputs_bare_outjob_name_is_the_projects_own_never_the_cwd(tmp_path, monkeypatch, project):
    bridge = RecordingBridge({"outjob.run": {"files": []}})
    if project == "local":
        board = tmp_path / "board"
        board.mkdir()
        (board / "x.PrjPcb").write_text("")
        monkeypatch.setattr(etch_ops, "_native_project", lambda stager, path: ("C:\\w\\p\\x.PrjPcb", "C:\\w\\p", board))
        project = str(board / "x.PrjPcb")
    monkeypatch.chdir(tmp_path)
    (tmp_path / "Fab.OutJob").write_text("a cwd file must not win")       # not staged, not used
    result = etch_ops.outputs(bridge, NoStage(), project, "Fab.OutJob", medium="Fabrication", kind="folder",
                              destination=tmp_path / "out")
    assert result["outjob"] == "C:\\w\\p\\Fab.OutJob" and bridge.calls[0][1]["path"] == "C:\\w\\p\\Fab.OutJob"
    assert result["output_directory"] == "C:\\w\\p\\.etch-outputs\\Fab"


def test_outputs_bare_name_predicate():
    assert etch_ops._bare_name("Fab.OutJob")
    for path in ("./Fab.OutJob", "out/Fab.OutJob", "C:\\w\\Fab.OutJob", "C:Fab.OutJob", "", "..", "."):
        assert not etch_ops._bare_name(path)


def test_ipc_generates_by_default_and_downloads_libraries(tmp_path):
    bridge = RecordingBridge({"ipc_footprint.batch": {"session_id": "s1"},
                              "/v1/ipc-sessions/s1": {"status": "succeeded",
                                                      "generated_libraries": [{"path": "C:\\w\\.etch-ipc\\q\\q.PcbLib", "sha256": "b" * 64}]}})
    result = etch_ops.ipc(bridge, NoStage(), ["C:\\w\\q.csv"], destination=tmp_path, per_footprint=False, no_3d=True,
                          log=lambda line: None, poll_s=0, pad_shape="wizard")
    params = bridge.calls[0][1]
    assert params["probe_only"] is False and params["no_3d_model"] is True
    assert (tmp_path / "q.PcbLib").is_file() and result["libraries"][0]["library"].endswith("q.PcbLib")


def test_fetch_refuses_to_clobber_local_edits_unless_forced(tmp_path, monkeypatch):
    import pytest
    from etch_for_altium import etch_daily

    library = tmp_path / "lib.PcbLib"
    library.write_bytes(b"synced")
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    bridge = RecordingBridge({})
    stager = etch_daily.Stager(bridge, settings, log=lambda line: None)
    native = etch_daily.slot_path(settings, library)
    stager.manifest.set(native, etch_daily.sha256_file(library), library)
    monkeypatch.setattr(stager, "remote_sha256", lambda path: "f" * 64)
    assert etch_daily.fetch_library(stager, library)["changed"] is True      # local == last sync: safe to replace
    library.write_bytes(b"edited locally")
    stager.manifest.set(native, "0" * 64, library)
    with pytest.raises(etch_daily.SlotConflict):
        etch_daily.fetch_library(stager, library)
    assert etch_daily.fetch_library(stager, library, overwrite_local=True)["changed"] is True


def _project_stager(tmp_path, monkeypatch, remote):
    from etch_for_altium import etch_daily

    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    bridge = RecordingBridge({})
    stager = etch_daily.Stager(bridge, settings, log=lambda line: None)
    monkeypatch.setattr(stager, "remote_sha256", lambda native: remote.get(native.rsplit("\\", 1)[-1]))
    return etch_daily, stager, bridge


def test_project_pull_downloads_host_changes_and_new_sheets_but_keeps_local_edits(tmp_path, monkeypatch):
    project_dir = tmp_path / "board"
    project_dir.mkdir()
    project = project_dir / "Board.PrjPcb"
    project.write_text("[Document1]\nDocumentPath=A.SchDoc\n[Document2]\nDocumentPath=New.SchDoc\n[Document3]\nDocumentPath=C.SchDoc\n")
    (project_dir / "A.SchDoc").write_bytes(b"a-synced")
    (project_dir / "C.SchDoc").write_bytes(b"c-edited-locally")
    etch_daily, stager, bridge = _project_stager(tmp_path, monkeypatch, {
        "Board.PrjPcb": etch_daily_sha(project), "A.SchDoc": "1" * 64, "New.SchDoc": "2" * 64, "C.SchDoc": "3" * 64})
    stager.manifest.set(etch_daily.slot_path(stager.settings, project_dir / "A.SchDoc"), etch_daily.sha256_file(project_dir / "A.SchDoc"))
    stager.manifest.set(etch_daily.slot_path(stager.settings, project_dir / "C.SchDoc"), "0" * 64)
    result = etch_daily.pull_project(stager, project)
    assert sorted(result["downloaded"]) == ["A.SchDoc", "New.SchDoc"]
    assert result["conflicts"] == ["C.SchDoc"] and (project_dir / "C.SchDoc").read_bytes() == b"c-edited-locally"


def test_first_apply_after_pull_reuses_the_pulled_host_assets(tmp_path, monkeypatch):
    import hashlib

    library = tmp_path / "lib" / "x.PcbLib"
    library.parent.mkdir()
    library.write_bytes(b"lib")
    etch_daily, stager, bridge = _project_stager(tmp_path, monkeypatch, {"x.PcbLib": None, "x.observed.json": "b" * 64})
    native = etch_daily.slot_path(stager.settings, library)
    native_assets = etch_daily.native_asset_directory(native)
    step = hashlib.sha256(b"x").hexdigest()      # RecordingBridge downloads write b"x"
    bundle = {"assets": [{"path": "models/a.step", "native_path": native_assets + "\\models\\a.step", "raw_sha256": step}]}
    refreshed = []
    stager.bridge.refresh_library_state = lambda path, bundle_path, **options: refreshed.append(options) or {}
    monkeypatch.setattr(stager, "_upload", lambda local, native, remote: None)
    real_download = bridge.download_artifact

    def download(native_path, sha, destination):
        if native_path.endswith(".observed.json"):
            destination.write_text(json.dumps(bundle))
            return {}
        return real_download(native_path, sha, destination)

    bridge.download_artifact = download
    result = etch_daily.pull_library(stager, library, tmp_path / "lib" / "x.observed.json")
    assert refreshed == [{"asset_directory": native_assets, "allow_cache": True}] and result["assets_downloaded"] == 1
    probes = []
    monkeypatch.setattr(stager, "remote_sha256", lambda native: probes.append(native) or step)
    staged = etch_daily.stage_assets(stager, bundle, Path(result["asset_directory"]), native_assets)
    # MODEL-CACHE-STALE: a host without batch routes gets one existence probe per folder, no upload.
    assert staged["assets_uploaded"] == 0 and probes == [native_assets + "\\models\\a.step"]


def test_pull_of_a_local_schdoc_refreshes_the_sheet_not_a_library(tmp_path, monkeypatch):
    sheet = tmp_path / "board" / "A.SchDoc"
    sheet.parent.mkdir()
    sheet.write_bytes(b"sheet")
    etch_daily, stager, bridge = _project_stager(tmp_path, monkeypatch, {"A.observed.json": "c" * 64})
    bridge.results["schematic.refresh"] = {"resource_count": 7, "primitive_count": 9, "complete": True}
    monkeypatch.setattr(stager, "push_input", lambda local, native: type("S", (), {"uploaded": True})())
    result = etch_daily.pull_sheet(stager, sheet, tmp_path / "board" / "A.observed.json")
    native = etch_daily.slot_path(stager.settings, sheet)
    assert bridge.calls == [("schematic.refresh", {"path": native, "bundle_path": native[:-len(".SchDoc")] + ".observed.json"})]
    assert result["resources"] == 7 and result["complete"] is True and bridge.downloads[0][1] == "c" * 64


def etch_daily_sha(path):
    from etch_for_altium import etch_daily
    return etch_daily.sha256_file(path)


def test_sheets_never_applies_over_a_stale_hand_edit_and_keeps_receipts_outside_the_project():
    stale = RecordingBridge({"schematic.sheet_book.plan": {"plan_hash": "sha256:p", "empty": False, "plan": {
        "operations": [{"action": "update", "page_key": "DIGITAL"}],
        "blockers": [{"code": "PLAN_STALE", "message": "Native SchDoc changed after managed apply: DIGITAL."}]}}})
    summary = etch_ops.sheets(stale, NoStage(), "C:\\w\\in\\book.json", project="C:\\w\\p\\Book.PrjPcb", target="Top.SchDoc",
                              library="C:\\l\\x.SchLib", library_hashes="C:\\l\\h.json", template="C:\\l\\t.SchDoc",
                              apply=True, log=lambda line: None)
    assert [call[0] for call in stale.calls] == ["schematic.sheet_book.plan"] and not summary["applied"]
    assert any("BLOCKED PLAN_STALE" in line for line in etch_ops.format_sheets(summary))
    clean = RecordingBridge({"schematic.sheet_book.plan": {"plan_hash": "sha256:p", "empty": False,
                                                           "plan": {"operations": [{"action": "update", "page_key": "DIGITAL"}], "blockers": []}},
                             "schematic.sheet_book.apply": {"post_harness_netlist": {"match": True}, "post_harness_compile": {"violation_count": 0}}})
    summary = etch_ops.sheets(clean, NoStage(), "C:\\w\\in\\book.json", project="C:\\w\\p\\Book.PrjPcb", target="Top.SchDoc",
                              library="C:\\l\\x.SchLib", library_hashes="C:\\l\\h.json", template="C:\\l\\t.SchDoc",
                              apply=True, log=lambda line: None)
    applied = clean.calls[1][1]
    assert applied["expected_plan_hash"] == "sha256:p" and summary["applied"] and summary["netlist_match"] is True
    assert applied["receipt_path"].startswith("C:\\w\\.etch-sheets\\Book\\") and not applied["receipt_path"].startswith("C:\\w\\p\\")
    # one receipt per apply, so a later incremental apply of the same book is not blocked by BOOK_RECEIPT_EXISTS
    assert re.search(r"\.apply-receipt\.\d{8}T\d{12}Z\.json$", applied["receipt_path"]), applied["receipt_path"]


def test_staging_reverifies_a_slot_the_host_lost(tmp_path, monkeypatch):
    from etch_for_altium import etch_daily

    root = tmp_path / "board"
    root.mkdir()
    project = root / "Board.PrjPcb"
    project.write_text("[Design]")
    (root / "A.SchDoc").write_bytes(b"a")
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    uploads = []
    stager = etch_daily.Stager(RecordingBridge({}), settings, log=lambda line: None)
    for path in (project, root / "A.SchDoc"):
        stager.manifest.set(etch_daily.slot_path(settings, path), etch_daily.sha256_file(path), path)
    monkeypatch.setattr(stager, "remote_sha256", lambda native: None)        # host slot was cleaned
    monkeypatch.setattr(stager, "_upload", lambda local, native, remote: uploads.append(local.name))
    result = etch_daily.stage_project(stager, project)
    assert sorted(uploads) == ["A.SchDoc", "Board.PrjPcb"] and result["uploaded"] == 2


def test_project_complete_initializes_the_pcb_once_adds_documents_and_sets_parameters(tmp_path, monkeypatch):
    from etch_for_altium import etch_daily

    board_dir = tmp_path / "altium" / "main-board"
    board_dir.mkdir(parents=True)
    (board_dir / "Main.PrjPcb").write_text("[Design]")
    board = board_dir / "board.json"
    board.write_text(json.dumps({"project": "Main.PrjPcb", "status": "PROVISIONAL",
                                 "pcb": {"file": "Main.PcbDoc", "outline_mm": [[0, 0], [10, 0], [10, 5]], "template": "C:\\t\\blank.PcbDoc"},
                                 "outjob": {"file": "Main-Fabrication.OutJob"},
                                 "parameters": {"Revision": "A", "Unset": None}}))
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    bridge = RecordingBridge({"pcb.initialize": {}, "project.documents.add": {"status": "added", "added": ["C:\\x\\Main.PcbDoc"], "output_project_sha256": "p2"},
                              "project.parameters.apply": {}})
    stager = etch_daily.Stager(bridge, settings, log=lambda line: None)
    monkeypatch.setattr(etch_daily, "stage_project", lambda stager, project: {"project": "C:\\s\\Main.PrjPcb", "directory": "C:\\s"})
    monkeypatch.setattr(stager, "remote_sha256", lambda native: "p1" if native.endswith(".PrjPcb") else None)
    monkeypatch.setattr(etch_daily, "pull_project", lambda stager, project: {"downloaded": ["Main.PcbDoc"], "conflicts": []})
    monkeypatch.setattr(etch_ops, "OUTJOB_TEMPLATES", tmp_path / "no-templates")
    result = etch_ops.project_complete(bridge, stager, board, pcb_template=None, outjob_template=None, log=lambda line: None)
    actions = [call[0] for call in bridge.calls]
    assert actions == ["pcb.initialize", "project.documents.add", "project.parameters.apply"]
    assert bridge.calls[0][1]["vertices_nm"] == [[0, 0], [10_000_000, 0], [10_000_000, 5_000_000], [0, 0]]
    assert bridge.calls[1][1] == {"project_path": "C:\\s\\Main.PrjPcb", "paths": ["C:\\s\\Main.PcbDoc"], "expected_project_sha256": "p1"}
    assert bridge.calls[2][1]["expected_sha256"] == "p2" and bridge.calls[2][1]["variables"] == {"Revision": "A"}
    assert any("OutJob skipped" in step for step in result["steps"])


def test_staging_never_overwrites_a_sheet_edited_on_the_host(tmp_path, monkeypatch):
    import pytest
    from etch_for_altium import etch_daily

    root = tmp_path / "board"
    root.mkdir()
    project = root / "Board.PrjPcb"
    project.write_text("[Design]")
    sheet = root / "Digital.SchDoc"
    sheet.write_bytes(b"mac copy, edited locally")
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    stager = etch_daily.Stager(RecordingBridge({}), settings, log=lambda line: None)
    stager.manifest.set(etch_daily.slot_path(settings, project), etch_daily.sha256_file(project), project)
    stager.manifest.set(etch_daily.slot_path(settings, sheet), "a" * 64, sheet)             # last synced version
    remote = {"Board.PrjPcb": etch_daily.sha256_file(project), "Digital.SchDoc": "b" * 64}   # host copy hand-edited since
    monkeypatch.setattr(stager, "remote_sha256", lambda native: remote[native.rsplit("\\", 1)[-1]])
    uploads = []
    monkeypatch.setattr(stager, "_upload", lambda local, native, remote_sha: uploads.append(local.name))
    with pytest.raises(etch_daily.SlotConflict, match="etch project pull"):
        etch_daily.stage_project(stager, project)
    assert uploads == []


def test_keep_accepts_pages_and_restore_uploads_the_last_applied_version(tmp_path, monkeypatch):
    import base64
    import pytest
    from etch_for_altium import etch_daily

    keep = RecordingBridge({"schematic.sheet_book.accept": {"accepted": [{"page_key": "DIGITAL"}], "backup": "b.bak"}})
    value = etch_ops.sheets_keep(keep, NoStage(), ["DIGITAL"], project="C:\\w\\p\\Book.PrjPcb")
    assert keep.calls == [("schematic.sheet_book.accept", {"target_path": "C:\\w\\p\\Top.SchDoc", "project_path": "C:\\w\\p\\Book.PrjPcb", "pages": ["DIGITAL"]})]
    assert value["accepted"] == ["DIGITAL"]

    root = tmp_path / "book"
    root.mkdir()
    (root / "Book.PrjPcb").write_text("[Design]")
    managed = root / "Digital.SchDoc"
    managed.write_bytes(b"last applied")
    plan = {"project": {"page_key": "TOP", "doc_name": "Top.SchDoc"}, "children": [{"page_key": "DIGITAL", "doc_name": "Digital.SchDoc"}]}
    state = {"source_plan_base64": base64.b64encode(json.dumps(plan).encode()).decode(),
             "document_sha256": {"DIGITAL": etch_daily.sha256_file(managed)}}
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    bridge = RecordingBridge({})
    bridge.download_artifact = lambda native, sha, destination: destination.write_text(json.dumps(state))
    uploads = []
    bridge.upload_artifact = lambda local, native, overwrite, expected_current_sha256: uploads.append((local.name, expected_current_sha256))
    stager = etch_daily.Stager(bridge, settings, log=lambda line: None)
    monkeypatch.setattr(stager, "remote_sha256", lambda native: "e" * 64)       # the host copy was hand-edited
    result = etch_ops.sheets_restore(bridge, stager, ["DIGITAL"], project=str(root / "Book.PrjPcb"))
    assert result["restored"] == ["DIGITAL"] and uploads == [("Digital.SchDoc", "e" * 64)]
    managed.write_bytes(b"hand edit already pulled")
    with pytest.raises(ValueError, match="git checkout"):
        etch_ops.sheets_restore(bridge, stager, ["DIGITAL"], project=str(root / "Book.PrjPcb"))


def test_eco_resolves_id_prefixes_applies_that_plan_and_pulls_the_pcb_back(tmp_path, monkeypatch):
    from etch_for_altium import etch_daily

    project_dir = tmp_path / "board"
    project_dir.mkdir()
    (project_dir / "Board.PrjPcb").write_text("[Design]\n[Document1]\nDocumentPath=Board.PcbDoc\n")
    (project_dir / "Board.PcbDoc").write_bytes(b"pcb")
    ids = ["ab" * 32, "cd" * 32]
    plans = []

    def plan(params):
        selected = params.get("selected_difference_ids") or ids
        plans.append(params)
        return {"plan_path": params["plan_path"], "plan_hash": f"sha256:plan{len(plans)}", "selected_operation_count": len(selected),
                "_plan": {"operations": [{"difference_id": value, "kind": "eDifference_ComponentDescription",
                                          "decision": "update-target" if value in selected else "none",
                                          "semantic_fields": {"object1_designator": "U1"}} for value in ids], "blockers": []}}

    bridge = RecordingBridge({"pcb.eco.plan": plan, "pcb.eco_from_schematic": {"status": "converged", "second_plan_empty": True}})
    plan_cache = []       # the plan document the host wrote for the latest pcb.eco.plan
    bridge._request_bytes = lambda path: (json.dumps(plan_cache[-1]).encode(), {})
    real_call = bridge.call

    def call(action, params=None):
        value = real_call(action, params)
        if action == "pcb.eco.plan":
            plan_cache.append(value["result"].pop("_plan"))
        return value

    bridge.call = call
    monkeypatch.setattr(etch_ops, "_native_project", lambda stager, project: ("C:\\w\\_local\\s1\\Board.PrjPcb", "C:\\w\\_local\\s1", project_dir))
    pulled = []
    monkeypatch.setattr(etch_daily, "pull_project", lambda stager, project: pulled.append(project) or {"downloaded": ["Board.PcbDoc"], "conflicts": []})
    stager = type("S", (), {"remote_sha256": staticmethod(lambda path: "e" * 64)})()

    summary = etch_ops.eco(bridge, stager, str(project_dir / "Board.PrjPcb"), apply=True, only=["cdcd"], log=lambda line: None)

    assert plans[-1]["selected_difference_ids"] == [ids[1]] and summary["selected"] == 1
    apply_params = [params for action, params in bridge.calls if action == "pcb.eco_from_schematic"][0]
    assert apply_params["expected_plan_hash"] == "sha256:plan2" and "approval_path" not in apply_params
    assert apply_params["receipt_path"].startswith("C:\\w\\_local\\.etch-eco\\s1\\Board\\")
    assert summary["applied"] and pulled == [project_dir / "Board.PrjPcb"]
    assert [op["object"] for op in summary["operations"]] == ["U1", "U1"]
    assert "applied 1 change(s)" in etch_ops.format_eco(summary)[-1]
    assert (summary["project"], summary["pcb"]) == ("Board.PrjPcb", "Board.PcbDoc")
    assert "C:\\" not in json.dumps({key: value for key, value in summary.items() if key != "pulled"})


def test_output_package_adds_missing_template_and_binds_an_unbound_medium_once(tmp_path, monkeypatch):
    from etch_for_altium import etch_daily
    from etch_for_altium.managed_bridge import ManagedBridgeError

    project = tmp_path / "board" / "Board.PrjPcb"
    project.parent.mkdir()
    project.write_text("[Design]")
    templates = tmp_path / "templates"
    templates.mkdir()
    (templates / "Fabrication.OutJob").write_text("[OutputJobFile]")
    monkeypatch.setattr(etch_ops, "OUTJOB_TEMPLATES", templates)
    runs = []

    def outputs(bridge, stager, project_path, outjob, *, medium, kind, destination, strict=False, log=None):
        runs.append((outjob, medium))
        if len(runs) == 1:
            raise ManagedBridgeError(422, {"error": {"code": "OUTJOB_PROJECT_BINDING_MISMATCH"}})
        return {"medium": medium, "files": [{"file": str(destination / "board.GTL"), "bytes": 1}]}

    monkeypatch.setattr(etch_ops, "outputs", outputs)
    pulled = []
    monkeypatch.setattr(etch_daily, "pull_project", lambda stager, path: pulled.append(path))
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    stager = etch_daily.Stager(RecordingBridge({}), settings, log=lambda line: None)
    monkeypatch.setattr(stager, "remote_sha256", lambda native: "f" * 64)
    bridge = RecordingBridge({"outjob.attach": {"status": "attached"}, "outjob.apply": {"status": "applied"}})

    value = etch_ops.output_package(bridge, stager, str(project), "fab", destination=tmp_path / "out", log=lambda line: None,
                                    allow_project_changes=True)

    assert (project.parent / "Board-Fabrication.OutJob").read_text() == "[OutputJobFile]"
    assert [action for action, _ in bridge.calls] == ["outjob.attach", "outjob.apply"]
    assert bridge.calls[1][1]["target_medium"] == "Fabrication" and bridge.calls[1][1]["path"].endswith("\\Board-Fabrication.OutJob")
    assert runs[:2] == [("Board-Fabrication.OutJob", "Fabrication")] * 2 and pulled == [project]
    assert runs[2:] == [("Board-Fabrication.OutJob", "ODB"), ("Board-Fabrication.OutJob", "IPC2581")]


def _package_stager(tmp_path, monkeypatch):
    from etch_for_altium import etch_daily
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    stager = etch_daily.Stager(RecordingBridge({}), settings, log=lambda line: None)
    monkeypatch.setattr(stager, "remote_sha256", lambda native: "f" * 64)
    return stager


def test_output_package_makes_a_missing_outjob_through_altium_without_templates(tmp_path, monkeypatch):
    from etch_for_altium import etch_daily

    project = tmp_path / "board" / "Board.PrjPcb"
    project.parent.mkdir()
    project.write_text("[Design]")
    monkeypatch.setattr(etch_ops, "OUTJOB_TEMPLATES", None)
    monkeypatch.delenv("ETCH_OUTJOB_TEMPLATES", raising=False)
    monkeypatch.setattr(etch_ops, "_native_project", lambda stager, value: ("C:\\w\\Board.PrjPcb", "C:\\w", project.parent))
    pulled = []
    monkeypatch.setattr(etch_daily, "pull_project", lambda stager, path: pulled.append(path))
    runs = []

    def outputs(bridge, stager, project_path, outjob, *, medium, kind, destination, strict=False, log=None):
        runs.append((outjob, medium))
        return {"medium": medium, "files": []}

    monkeypatch.setattr(etch_ops, "outputs", outputs)
    bridge = RecordingBridge({"outjob.outputs.plan": {"plan_sha256": "p1", "outjob_exists": False},
                              "outjob.outputs.apply": {"status": "applied", "warnings": ["ipc-2581: skipped while broken"]}})
    lines = []

    etch_ops.output_package(bridge, _package_stager(tmp_path, monkeypatch), str(project), "manufacturing",
                            destination=tmp_path / "out", log=lines.append, allow_project_changes=True)

    applies = [params for action, params in bridge.calls if action == "outjob.outputs.apply"]
    assert [params["path"] for params in applies] == ["C:\\w\\Board-Fabrication.OutJob", "C:\\w\\Board-Assembly.OutJob"]
    assert [row["kind"] for row in applies[0]["outputs"]] == ["gerber", "nc-drill", "odb", "ipc-2581"]
    assert [row["kind"] for row in applies[1]["outputs"]] == ["pick-place", "step", "bom-report", "bom-report-xlsx", "bom"]
    assert applies[0]["expected_plan_sha256"] == "p1" and applies[0]["expected_project_sha256"] == "f" * 64
    assert "expected_sha256" not in applies[0] and pulled == [project, project]
    assert [medium for _, medium in runs] == ["Fabrication", "ODB", "IPC2581", "AssemblyData", "BOM"]
    assert any(line.startswith("WARNING ipc-2581") for line in lines)


def test_output_package_skips_optional_media_loudly_and_fails_on_required_ones(tmp_path, monkeypatch):
    import pytest
    from etch_for_altium.managed_bridge import ManagedBridgeError

    project = tmp_path / "board" / "Board.PrjPcb"
    project.parent.mkdir()
    project.write_text("[Design]")
    (project.parent / "Board-Fabrication.OutJob").write_text("[OutputJobFile]")
    codes = {"ODB": "OUTPUT_MEDIUM_NOT_DECLARED", "IPC2581": "IPC2581_NEGATIVE_PLANES_UNSUPPORTED"}

    def outputs(bridge, stager, project_path, outjob, *, medium, kind, destination, strict=False, log=None):
        if medium in codes:
            raise ManagedBridgeError(422, {"error": {"code": codes[medium], "message": "no"}})
        return {"medium": medium, "files": []}

    monkeypatch.setattr(etch_ops, "outputs", outputs)
    lines = []
    value = etch_ops.output_package(RecordingBridge({}), _package_stager(tmp_path, monkeypatch), str(project), "fab",
                                    destination=tmp_path / "out", log=lines.append)
    assert [run.get("skipped") for run in value["outputs"]] == [None, "OUTPUT_MEDIUM_NOT_DECLARED", "IPC2581_NEGATIVE_PLANES_UNSUPPORTED"]
    assert [row["code"] for row in value["warnings"]] == ["IPC2581_NEGATIVE_PLANES_UNSUPPORTED"]
    assert any("IPC2581_NEGATIVE_PLANES_UNSUPPORTED: medium 'IPC2581'" in line for line in lines)
    assert not any("ODB" in line for line in lines)
    codes["Fabrication"] = "OUTPUT_MEDIUM_NOT_DECLARED"
    with pytest.raises(ManagedBridgeError):
        etch_ops.output_package(RecordingBridge({}), _package_stager(tmp_path, monkeypatch), str(project), "fab",
                                destination=tmp_path / "out", log=lines.append)


def test_output_package_runs_a_host_project_through_its_attached_outjobs(tmp_path, monkeypatch):
    runs = []
    monkeypatch.setattr(etch_ops, "outputs", lambda bridge, stager, project_path, outjob, *, medium, kind, destination,
                        strict=False, log=None: runs.append((project_path, outjob, medium)) or {"medium": medium, "files": []})
    bridge = RecordingBridge({"outjob.discover": {"documents": [{"path": "C:\\w\\Board-Assembly.OutJob"}]},
                              "pcb.inspect": {"layers": []}})
    value = etch_ops.output_package(bridge, _package_stager(tmp_path, monkeypatch), "C:\\w\\Board.PrjPcb", "assembly",
                                    destination=tmp_path / "out", log=lambda line: None)
    assert runs == [("C:\\w\\Board.PrjPcb", "Board-Assembly.OutJob", "AssemblyData"),
                    ("C:\\w\\Board.PrjPcb", "Board-Assembly.OutJob", "BOM")]
    assert value["project"] == "C:\\w\\Board.PrjPcb" and value["passed"]
    # No BOM file at all: reported, not silently passed.
    assert value["bom_check"]["assembly_grade"] is False
    assert [row["code"] for row in value["warnings"]] == ["BOM_REPORT_MISSING"]


def test_bom_check_tells_the_assembly_report_from_the_simple_bom_fallback():
    lines = []
    report = etch_ops.bom_check([{"file": "out/BOM/Bill of Materials-Board.csv"}, {"file": "out/BOM/Bill of Materials (Excel)-Board.xlsx"},
                                 {"file": "out/BOM/Board.csv"}, {"file": "out/BOM/Status Report.Txt"}], lines.append)
    assert report["assembly_grade"] and report["warnings"] == [] and lines == []
    assert report["report_files"] == ["Bill of Materials (Excel)-Board.xlsx", "Bill of Materials-Board.csv"]
    assert report["simple_bom_files"] == ["Board.csv"]
    # Renamed report outputs come from the run: found by their names, and a Simple BOM is never counted as one.
    renamed = etch_ops.bom_check([{"file": "out/BOM/Assembly BOM-Board.csv"}, {"file": "out/BOM/Board.csv"},
                                  {"file": "out/BOM/Bill of Materials-Board.csv"}], lines.append, ["Assembly BOM"])
    assert renamed["report_files"] == ["Assembly BOM-Board.csv"]
    assert renamed["simple_bom_files"] == ["Bill of Materials-Board.csv", "Board.csv"]
    none_named = etch_ops.bom_check([{"file": "out/BOM/Bill of Materials-Board.csv"}], lines.append, [])
    assert not none_named["assembly_grade"]
    lines.clear()
    fallback = etch_ops.bom_check([{"file": "out/BOM/Board.csv"}, {"file": "out/BOM/Board.txt"}], lines.append)
    assert not fallback["assembly_grade"] and fallback["simple_bom_files"] == ["Board.csv", "Board.txt"]
    assert fallback["warnings"][0]["code"] == "BOM_REPORT_MISSING" and "Simple BOM" in lines[0]


def test_apply_with_swapped_arguments_says_so():
    import pytest
    with pytest.raises(ValueError, match="arguments are reversed: etch apply lib.PcbLib lib.observed.json"):
        etch_ops.apply_library(None, "lib.observed.json", "lib.PcbLib", log=lambda line: None)


def test_fab_package_fails_when_copper_layers_have_no_gerber(tmp_path, monkeypatch):
    from etch_for_altium import etch_daily

    project = tmp_path / "board" / "Main.PrjPcb"
    project.parent.mkdir()
    project.write_text("[Design]\n[Document1]\nDocumentPath=Main.PcbDoc\n")
    (project.parent / "Main.PcbDoc").write_bytes(b"pcb")
    (project.parent / "Main-Fabrication.OutJob").write_text("[OutputJobFile]")
    stock = [".GTL", ".G1", ".G2", ".GBL", ".GTO", ".DRR"]       # the stock template's four copper layers
    monkeypatch.setattr(etch_ops, "outputs", lambda *a, medium, kind, destination, **k: {
        "medium": medium, "files": [{"file": str(destination / f"Main{suffix}"), "bytes": 1} for suffix in stock]})
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    stager = etch_daily.Stager(RecordingBridge({}), settings, log=lambda line: None)
    bridge = RecordingBridge({"pcb.inspect": {"layers": [{"name": f"L{index}"} for index in range(1, 11)]}})
    lines = []

    value = etch_ops.output_package(bridge, stager, str(project), "fab", destination=tmp_path / "out", log=lines.append)

    assert not value["passed"] and value["copper_check"]["copper_gerbers"] == [".G1", ".G2", ".GBL", ".GTL"]
    assert any("10 copper layer(s) but only 4 copper Gerber(s)" in line for line in lines)


def test_clean_removes_only_old_synced_slots_and_says_why_it_keeps_the_rest(tmp_path):
    from etch_for_altium import etch_daily

    old, new = "2026-01-01T00:00:00Z", "2999-01-01T00:00:00Z"
    slots = [
        {"path": "C:\\w\\_local\\a", "kind": "local", "newest_utc": old, "size_bytes": 10, "open_documents": [],
         "design_documents": [{"name": "x.PcbLib", "sha256": "1" * 64}]},                      # synced, old -> remove
        {"path": "C:\\w\\_local\\b", "kind": "local", "newest_utc": old, "size_bytes": 10, "open_documents": [],
         "design_documents": [{"name": "x.PcbLib", "sha256": "2" * 64}]},                      # host edit not pulled
        {"path": "C:\\w\\_local\\c", "kind": "local", "newest_utc": old, "size_bytes": 10, "open_documents": [],
         "design_documents": [{"name": "y.SchLib", "sha256": "3" * 64}]},                      # never synced here
        {"path": "C:\\w\\_local\\d", "kind": "local", "newest_utc": old, "size_bytes": 10,
         "open_documents": ["C:\\w\\_local\\d\\x.PcbLib"], "design_documents": []},            # open in Altium
        {"path": "C:\\w\\_local\\e", "kind": "local", "newest_utc": new, "size_bytes": 10, "open_documents": [],
         "design_documents": []},                                                               # recent
    ]
    bridge = RecordingBridge({"work.inventory": {"slots": slots}, "work.remove": {"status": "removed"}})
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    stager = etch_daily.Stager(bridge, settings, log=lambda line: None)
    stager.manifest.set("C:\\w\\_local\\a\\x.PcbLib", "1" * 64)
    stager.manifest.set("C:\\w\\_local\\b\\x.PcbLib", "9" * 64)

    listed = etch_ops.clean(bridge, stager, older_than_days=14)
    assert [row["path"] for row in listed["would_remove"]] == ["C:\\w\\_local\\a"] and not listed["applied"]
    reasons = {row["path"][-1]: row["reason"] for row in listed["kept"]}
    assert "not pulled" in reasons["b"] and "never synced" in reasons["c"] and reasons["d"] == "open in Altium" and "used" in reasons["e"]

    removed = etch_ops.clean(bridge, stager, older_than_days=14, yes=True)
    assert bridge.calls[-1] == ("work.remove", {"paths": ["C:\\w\\_local\\a"]}) and removed["applied"]
    assert stager.manifest.get("C:\\w\\_local\\a\\x.PcbLib") is None and stager.manifest.get("C:\\w\\_local\\b\\x.PcbLib")

    forced = etch_ops.clean(bridge, stager, older_than_days=14, force=True)
    assert {row["path"][-1] for row in forced["would_remove"]} == {"a", "b", "c"}


def test_sync_runs_eco_before_the_check_and_reports_what_needs_attention(tmp_path, monkeypatch):
    from etch_for_altium import etch_daily

    project = tmp_path / "board" / "Main.PrjPcb"
    project.parent.mkdir()
    project.write_text("[Design]\n[Document1]\nDocumentPath=Main.PcbDoc\n")
    (project.parent / "Main.PcbDoc").write_bytes(b"pcb")
    order = []
    monkeypatch.setattr(etch_ops, "eco", lambda *a, apply, log, **k: order.append(("eco", apply)) or {
        "operations": [{"id": "x"}], "selected": 1, "blockers": [], "applied": apply})
    monkeypatch.setattr(etch_ops, "check", lambda *a, drc, **k: order.append(("check", drc)) or {
        "passed": True, "errors": 0, "warnings": 2, "drc": []})
    monkeypatch.setattr(etch_daily, "pull_project", lambda stager, path: order.append(("pull", None)) or {"downloaded": [], "conflicts": []})
    stager = type("S", (), {"settings": etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "n.json")}),
                            "remote_sha256": staticmethod(lambda path: "a" * 64)})()

    pending = etch_ops.sync(None, stager, str(project), drc=True, log=lambda line: None)
    assert order == [("pull", None), ("eco", False), ("check", True)] and not pending["passed"]
    assert "pending: etch eco --apply" in "\n".join(etch_ops.format_sync(pending))
    assert etch_ops.sync(None, stager, str(project), apply_eco=True, log=lambda line: None)["passed"]


def test_eco_apply_is_one_job_that_plans_from_its_own_comparison(tmp_path, monkeypatch):
    from etch_for_altium import etch_daily

    project_dir = tmp_path / "board"
    project_dir.mkdir()
    (project_dir / "Board.PrjPcb").write_text("[Design]\n[Document1]\nDocumentPath=Board.PcbDoc\n")
    (project_dir / "Board.PcbDoc").write_bytes(b"pcb")
    written = {"content_hash": "sha256:now", "blockers": [], "operations": [
        {"difference_id": "ab" * 32, "kind": "eDifference_ComponentComment", "decision": "update-target",
         "semantic_fields": {"object1_designator": "R12"}}]}
    bridge = RecordingBridge({"pcb.eco_from_schematic": {"status": "converged"}})
    bridge._request_bytes = lambda path: (json.dumps(written).encode(), {})
    monkeypatch.setattr(etch_ops, "_native_project", lambda stager, project: ("C:\\w\\_local\\s1\\Board.PrjPcb", "C:\\w\\_local\\s1", project_dir))
    monkeypatch.setattr(etch_daily, "pull_project", lambda stager, project: {"downloaded": ["Board.PcbDoc"], "conflicts": []})
    stager = type("S", (), {"remote_sha256": staticmethod(lambda path: "e" * 64)})()

    summary = etch_ops.eco(bridge, stager, str(project_dir / "Board.PrjPcb"), apply=True, log=lambda line: None)

    assert [action for action, _ in bridge.calls] == ["pcb.eco_from_schematic"]        # no separate plan job
    request = bridge.calls[0][1]
    assert request["plan_now"] is True and "expected_plan_hash" not in request and request["expected_pcb_sha256"] == "e" * 64
    assert summary["applied"] and summary["selected"] == 1 and summary["operations"][0]["object"] == "R12"


def test_project_complete_refuses_multiboard(tmp_path):
    board = tmp_path / "board.json"
    board.write_text(json.dumps({"kind": "multiboard", "project": "SYS.PrjMbd"}))
    with pytest.raises(ValueError, match="does not handle multi-board projects"):
        etch_ops.project_complete(None, None, board, pcb_template=None, outjob_template=None, log=lambda line: None)


def test_dev_deploy_refuses_without_a_private_staging_folder(monkeypatch):
    monkeypatch.setattr(etch_ops, "_dev_archive", lambda archive: archive.write_bytes(b""))
    monkeypatch.setattr(etch_ops, "_run", lambda command: "Access denied")
    with pytest.raises(RuntimeError, match="private staging folder"):
        etch_ops.dev_deploy("reload", target="host", health={})


def test_pull_writes_the_short_readable_form(tmp_path, monkeypatch):
    from etch_for_altium import library_form, library_state

    library = tmp_path / "lib" / "conn.PcbLib"
    library.parent.mkdir()
    library.write_bytes(b"lib")
    etch_daily, stager, bridge = _project_stager(tmp_path, monkeypatch, {"conn.PcbLib": None, "conn.observed.json": "b" * 64})
    full = json.loads((Path(__file__).resolve().parents[1] / "fixtures" / "library-form" / "relay.observed.json").read_text())
    stager.bridge.refresh_library_state = lambda path, bundle_path, **options: {}
    monkeypatch.setattr(stager, "_upload", lambda local, native, remote: None)
    real_download = bridge.download_artifact

    def download(native_path, sha, destination):
        if native_path.endswith(".observed.json"):
            destination.write_text(json.dumps(full, indent=4).replace("\n", "\r\n"))   # the host's layout
            return {}
        return real_download(native_path, sha, destination)

    bridge.download_artifact = download
    target = tmp_path / "lib" / "conn.observed.json"
    etch_daily.pull_library(stager, library, target)
    text = target.read_text(encoding="utf-8")
    assert text == library_state.dump_text(library_form.compact(full))
    assert '"shape": "rectangular"' in text and "top_shape" not in text and "_internal" not in text
    assert library_state.load(target)["content_hash"] == full["content_hash"]


def test_board_json_outline_takes_lengths_with_units_or_mm_numbers():
    expected = [[0, 0], [10_000_000, 0], [10_000_000, 5_080_000], [0, 0]]
    assert etch_ops._outline_nm({"outline": [["0mm", "0mm"], ["10mm", 0], ["393.7007874mil", "200mil"]]}) == expected
    assert etch_ops._outline_nm({"outline_mm": [[0, 0], [10, 0], [10, 5.08]]}) == expected
    with pytest.raises(ValueError, match="three"):
        etch_ops._outline_nm({"outline": [["0mm", "0mm"]]})


def test_check_json_has_no_host_paths_uses_severity_and_lists_drc_rows():
    bridge = RecordingBridge({
        "project.compile_diagnostics": {"success": True, "violations": [],
                                        "messages": [{"message_class": "[Warning]", "document": "C:\\Etch\\work\\s\\a.SchDoc", "text": "w"}]},
        "pcb.drc": {"drc_passed": False, "native_violation_count": 1, "report_path": "C:\\Etch\\work\\s\\x.drc.html",
                    "violations": [{"short_descriptor": "Clearance Constraint (0.1mm < 0.2mm) Between Pad R1-1 And Track",
                                    "rule": {"family": "eRuleObject", "name": "Clearance"},
                                    "primitive1": {"family": "ePadObject", "designator": "", "net": "GND",
                                                   "owner_component": {"designator": "R1"}, "bounds_mm": [1, 2, 3, 4]},
                                    "primitive2": {"family": "eTrackObject", "net": "VCC",
                                                   "bounds_mm": [72.37751843999999, 55.465764099999994, 5, 0.1]}}]},
    })
    summary = etch_ops.check(bridge, NoStage(), "C:\\Etch\\work\\s\\x.PrjPcb", drc=True, pcbs=["C:\\Etch\\work\\s\\x.PcbDoc"])
    assert "C:\\" not in json.dumps(summary) and summary["project"] == "x.PrjPcb"
    assert summary["messages"] == [{"severity": "warning", "document": "a.SchDoc", "text": "w"}]
    drc = summary["drc"][0]
    assert drc["pcb"] == "x.PcbDoc" and drc["report"] == "x.drc.html" and "report_path" not in drc
    assert drc["rows"] == [{"rule": "Clearance", "message": "Clearance Constraint (0.1mm < 0.2mm) Between Pad R1-1 And Track",
                            "objects": [{"kind": "Pad", "designator": "R1", "net": "GND", "bounds_mm": [1, 2, 3, 4]},
                                        {"kind": "Track", "net": "VCC", "bounds_mm": [72.377518, 55.465764, 5, 0.1]}]}]
    assert any("drc x.PcbDoc" in line for line in etch_ops.format_check(summary))


def test_eco_and_sync_output_carries_file_names_not_host_paths():
    blockers = [{"code": "X", "path": "C:\\Etch\\work\\s\\x.PcbDoc"}]
    assert etch_ops._without_host_paths(blockers) == [{"code": "X", "path": "x.PcbDoc"}]
    assert etch_ops._without_host_paths({"r": "\\\\host\\share\\r.json", "n": "R1-1", "k": 3}) == {"r": "r.json", "n": "R1-1", "k": 3}


def test_pull_refuses_to_overwrite_the_bundle_of_the_other_library_kind(tmp_path, monkeypatch):
    """X.PcbLib and X.SchLib share the default X.observed.json; the second pull must not replace the first."""
    library = tmp_path / "lib" / "x.SchLib"
    library.parent.mkdir()
    library.write_bytes(b"lib")
    bundle = tmp_path / "lib" / "x.observed.json"
    bundle.write_text(json.dumps({"library_kind": "PcbLib", "content_hash": "sha256:" + "a" * 64}))
    etch_daily, stager, _bridge = _project_stager(tmp_path, monkeypatch, {"x.SchLib": None})
    monkeypatch.setattr(stager, "push_library", lambda *args: pytest.fail("pull must stop before staging"))
    with pytest.raises(etch_daily.InputError) as error:
        etch_daily.pull_library(stager, library, bundle)
    assert error.value.code == "BUNDLE_KIND_MISMATCH" and "x.SchLib.observed.json" in str(error.value)
    assert json.loads(bundle.read_text())["library_kind"] == "PcbLib"


def test_stale_hash_line_says_the_local_file_is_unchanged(tmp_path):
    from etch_for_altium import etch_ops

    line = etch_ops._stale_hash_line(tmp_path / "conn.desired.json", "sha256:" + "a1" * 32, "sha256:" + "34" * 32)
    assert line == ("restamped conn.desired.json: content_hash a1a1a1a1a1a1… is stale after an edit; "
                    "sent a copy with 343434343434… (your file is unchanged)")


def test_dev_deploy_build_failure_carries_the_first_compiler_errors_and_the_log_path(monkeypatch):
    # VM-BUILD-SILENT: a host-side build failure used to reach the client as "Managed plugin build failed with exit
    # code 1" only. build-plugin.ps1 prints ETCH_BUILD_ERROR / ETCH_BUILD_LOG lines; the reply must carry them,
    # bounded, even when the host output is long.
    errors = [f"ETCH_BUILD_ERROR: etch-overlay\\src\\A{i}.cs(1,1): error CS0535: 'A{i}' does not implement 'I.M()'"
              for i in range(30)]
    output = "\n".join(["x" * 200] * 40 + errors + errors[:3] + [
        "ETCH_BUILD_LOG: C:\\ProgramData\\Etch\\receipts\\etch-dev\\instances\\par2\\last-build.log",
        "Managed plugin build failed with exit code 1", "At line:1 char:1"] + ["y" * 200] * 40)

    def fake_subprocess_run(command, **_):   # the real _run (its truncation) stays in the path
        if command[0] == "ssh" and "ETCH_STAGING" in command[-1]:
            return subprocess.CompletedProcess(command, 0, "ETCH_STAGING=D:\\Home\\op\\.etch-dev-staging\\ab", "")
        if command[0] == "ssh" and "-File" in command[-1]:
            return subprocess.CompletedProcess(command, 1, output, "")
        return subprocess.CompletedProcess(command, 0, "", "")

    monkeypatch.setattr(etch_ops.subprocess, "run", fake_subprocess_run)
    with pytest.raises(RuntimeError) as failure:
        etch_ops.dev_deploy("install", target="admin@10.0.0.5", instance_id="par2", health={})
    message = str(failure.value)
    assert "build failed on the host" in message
    assert "A0.cs(1,1): error CS0535" in message and "A19.cs(1,1)" in message and "A20.cs" not in message
    assert message.count("A1.cs(1,1)") == 1
    assert "C:\\ProgramData\\Etch\\receipts\\etch-dev\\instances\\par2\\last-build.log" in message
    assert len(message) < 4000


def test_build_plugin_keeps_the_log_and_names_the_errors():
    root = Path(etch_ops.__file__).resolve().parents[2] / "windows"
    build = (root / "build-plugin.ps1").read_text(encoding="utf-8")
    assert "ETCH_BUILD_ERROR: " in build and "ETCH_BUILD_LOG: " in build and "Tee-Object" in build
    for script in ("etch-dev-install-host.ps1", "etch-dev-reload.ps1"):
        text = (root / script).read_text(encoding="utf-8")
        assert "$env:ETCH_BUILD_LOG" in text and "last-build.log" in text, script


def test_sheets_allow_warning_goes_to_apply_only_never_to_plan():
    bridge = RecordingBridge({"schematic.sheet_book.plan": {"plan_hash": "sha256:p", "empty": False,
                                                            "plan": {"operations": [{"action": "update", "page_key": "MCU"}], "blockers": []}},
                              "schematic.sheet_book.apply": {"post_harness_netlist": {"match": True}, "post_harness_compile": {"violation_count": 0}}})
    etch_ops.sheets(bridge, NoStage(), "C:\\w\\in\\book.json", project="C:\\w\\p\\Book.PrjPcb", target="Top.SchDoc",
                    library="C:\\l\\x.SchLib", library_hashes="C:\\l\\h.json", template="C:\\l\\t.SchDoc", apply=True,
                    log=lambda line: None, allow_warnings=["eError_MultipleNamesForNet", "eError_MultipleNamesForNet"])
    (plan_action, plan_params), (apply_action, apply_params) = bridge.calls
    assert plan_action == "schematic.sheet_book.plan" and "allowed_compile_warnings" not in plan_params
    assert apply_action == "schematic.sheet_book.apply" and apply_params["allowed_compile_warnings"] == ["eError_MultipleNamesForNet"]


def _pull_schlib(tmp_path, monkeypatch, refreshed):
    library = tmp_path / "lib" / "x.SchLib"
    library.parent.mkdir(exist_ok=True)
    library.write_bytes(b"lib")
    etch_daily, stager, bridge = _project_stager(tmp_path, monkeypatch, {"x.SchLib": None, "x.observed.json": "b" * 64})
    stager.bridge.refresh_library_state = lambda path, bundle_path, **options: refreshed
    monkeypatch.setattr(stager, "_upload", lambda local, native, remote: None)
    bridge.download_artifact = lambda native_path, sha, destination: destination.write_text(json.dumps({"assets": []})) and {}
    result = etch_daily.pull_library(stager, library, tmp_path / "lib" / "x.observed.json")
    return etch_daily, stager, library, result


def test_schlib_pull_publishes_library_hashes_for_sheets_apply(tmp_path, monkeypatch):
    # SHEET-FLOW1: the spec says library pull writes published/library-hashes.json; `etch sheets --library-hashes` reads it.
    content = "sha256:" + "a" * 64
    published = tmp_path / "lib" / "published" / "library-hashes.json"
    published.parent.mkdir(parents=True)
    published.write_text(json.dumps({"C:/other/y.SchLib": {"bundle_content_hash": "sha256:" + "c" * 64,
                                                           "native_sha256": "d" * 64, "published_utc": "2026-01-01T00:00:00Z"}}))
    etch_daily, stager, library, result = _pull_schlib(tmp_path, monkeypatch, {
        "complete": True, "bundle_hash": content, "native_sha256": "E" * 64, "resource_count": 3})
    native = etch_daily.slot_path(stager.settings, library)
    record = json.loads(published.read_text(encoding="utf-8"))
    assert result["library_hashes"] == str(published)
    assert set(record) == {"C:/other/y.SchLib", native}           # other libraries' entries stay
    entry = record[native]
    assert entry["bundle_content_hash"] == content and entry["native_sha256"] == "e" * 64
    assert re.match(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d", entry["published_utc"])
    # `etch sheets --library <same local SchLib>` stages to the same host path, so the key matches the book's library_path.
    assert etch_ops._stage_input(type("S", (), {"settings": stager.settings, "push_input": lambda self, l, n: None})(),
                                 str(library)) == native


def test_incomplete_pull_publishes_nothing(tmp_path, monkeypatch):
    _etch_daily, _stager, _library, result = _pull_schlib(tmp_path, monkeypatch, {
        "complete": False, "bundle_hash": "sha256:" + "a" * 64, "native_sha256": "e" * 64})
    assert "library_hashes" not in result and not (tmp_path / "lib" / "published").exists()


def test_published_record_binds_the_bench1_book_offline(tmp_path, monkeypatch):
    root = Path(__file__).resolve().parents[1]
    cli = root / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
    book = root / "fixtures/sheet-book-bench1-final.json"
    content = json.loads(book.read_text(encoding="utf-8"))["bindings"]["schlib_content_hash"]
    etch_daily, stager, library, result = _pull_schlib(tmp_path, monkeypatch, {
        "complete": True, "bundle_hash": content, "native_sha256": "e" * 64})
    if not cli.exists():
        pytest.skip("ProviderDataCli not built")
    native = etch_daily.slot_path(stager.settings, library)
    codes = {}
    for name, hashes in (("bound", result["library_hashes"]), ("unpublished", None)):
        args = ["dotnet", str(cli), "validate-sheet-plan", "--plan", str(book), "--library-key", native]
        if hashes:
            args += ["--library-hashes", hashes]
        else:
            empty = tmp_path / "empty.json"
            empty.write_text("{}")
            args += ["--library-hashes", str(empty)]
        run = subprocess.run(args, check=False, text=True, capture_output=True)
        codes[name] = sorted({v["code"] for v in json.loads(run.stdout).get("violations", [])})
    assert "PLAN_STALE" not in codes["bound"] and "PLAN_STALE" in codes["unpublished"], codes


@pytest.mark.parametrize("value", ["../ir2/Bench1R.book.json", "ir2/missing.json"])
def test_sheets_refuses_a_relative_local_path_that_does_not_exist_here(tmp_path, monkeypatch, value):
    # SHEET-FLOW1 Flag 4: a relative path sent as-is resolved on the host against C:\WINDOWS (PATH_NOT_ALLOWED).
    from etch_for_altium import etch_daily

    monkeypatch.chdir(tmp_path)
    bridge = RecordingBridge({})
    with pytest.raises(etch_daily.InputPathError, match="absolute path"):
        etch_ops.sheets(bridge, NoStage(), value, project="C:\\w\\p\\Book.PrjPcb", target="Top.SchDoc",
                        library="C:\\l\\x.SchLib", library_hashes="C:\\l\\h.json", template="C:\\l\\t.SchDoc",
                        apply=False, log=lambda line: None)
    assert bridge.calls == []


def test_sheets_resolves_an_existing_relative_local_path_on_the_client(tmp_path, monkeypatch):
    from etch_for_altium import etch_daily

    (tmp_path / "ir2").mkdir()
    (tmp_path / "ir2" / "book.json").write_text("{}")
    monkeypatch.chdir(tmp_path / "ir2")
    pushed = []
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    stager = type("S", (), {"settings": settings, "push_input": lambda self, local, native: pushed.append(local)})()
    native = etch_ops._stage_input(stager, "../ir2/book.json")
    assert pushed == [(tmp_path / "ir2" / "book.json").resolve()] and etch_daily.is_native_path(native)


def test_sheets_still_sends_a_plain_template_name_to_the_host_template_root(tmp_path, monkeypatch):
    monkeypatch.chdir(tmp_path)
    bridge = RecordingBridge({"schematic.sheet_book.plan": {"plan_hash": "sha256:p", "empty": True, "plan": {"operations": [], "blockers": []}}})
    etch_ops.sheets(bridge, NoStage(), "C:\\w\\in\\book.json", project="C:\\w\\p\\Book.PrjPcb", target="Top.SchDoc",
                    library="C:\\l\\x.SchLib", library_hashes="C:\\l\\h.json", template="blank.SchDoc",
                    apply=False, log=lambda line: None)
    assert bridge.calls[0][1]["template_path"] == "blank.SchDoc"


# --------------------------------------------------------------------------- DESIGN-EMIT2: compile -> live flow

class HashStage:
    """Host hashes by path; no staging (host paths only)."""
    settings = None

    def __init__(self, hashes):
        self.hashes = hashes

    def remote_sha256(self, native):
        return self.hashes.get(native)


def _emitted_book(tmp_path):
    book = tmp_path / "Bench.book.json"
    book.write_text(json.dumps({
        "project": {"doc_name": "TOP.SchDoc", "page_key": "TOP", "project_ref": "Bench"},
        "objects": [{"kind": "symbol", "id": "c1", "designator": "C1", "lib_ref": "CAP"}, {"kind": "wire"}],
        "children": [{"page_key": "MCU", "doc_name": "MCU.SchDoc",
                      "objects": [{"kind": "symbol", "id": "u1", "designator": "U1", "lib_ref": "MCU"},
                                  {"kind": "symbol", "id": "r1", "designator": "R1", "lib_ref": "RES"}]}]}))
    links = tmp_path / "Bench.links.json"
    links.write_text(json.dumps({"schema": "org.etch.design-links", "version": "1.0.0", "board": "Bench", "components": {
        "c1": {"designator": "C1", "footprint": "CAPC1005X55N", "pcblib": "BenchFootprints", "schlib": "Bench", "symbol": "CAP"},
        "r1": {"designator": "R1", "footprint": "RESC1005X40N", "pcblib": "BenchFootprints", "schlib": "Bench", "symbol": "RES"},
        "u1": {"designator": "U1", "footprint": "QFN", "pcblib": "BenchFootprints", "schlib": "Bench", "symbol": "MCU"}}}))
    return book, links


def test_sheets_apply_with_links_writes_footprint_links_per_page_and_accepts_them(tmp_path, monkeypatch):
    book, links = _emitted_book(tmp_path)
    monkeypatch.setattr(etch_ops, "_stage_input", lambda stager, value, **kw: value if "\\" in value else "C:\\in\\" + Path(value).name)
    plans = {"C:\\w\\p\\TOP.SchDoc": 1, "C:\\w\\p\\MCU.SchDoc": 2}
    bridge = RecordingBridge({
        "schematic.sheet_book.plan": {"plan_hash": "sha256:p", "empty": True, "plan": {"operations": [], "blockers": []}},
        "schematic.component_links.plan": lambda p: {"plan_hash": "lp-" + p["path"][-10:], "operation_count": plans[p["path"]]},
        "schematic.component_links.apply": lambda p: {"status": "applied", "applied_count": plans[p["path"]]},
        "schematic.sheet_book.accept": {"accepted": [{"page_key": "TOP"}, {"page_key": "MCU"}]}})
    stage = HashStage({"C:\\w\\p\\TOP.SchDoc": "a" * 64, "C:\\w\\p\\MCU.SchDoc": "b" * 64})
    summary = etch_ops.sheets(bridge, stage, str(book), project="C:\\w\\p\\Bench.PrjPcb", target="TOP.SchDoc",
                              library="C:\\l\\Bench.SchLib", library_hashes="C:\\l\\h.json", template="C:\\l\\t.SchDoc",
                              apply=True, log=lambda line: None, links=str(links))
    actions = [call[0] for call in bridge.calls]
    # the book plan is empty (already applied): the links still apply, in the same job, without a glue step
    assert actions == ["schematic.sheet_book.plan", "schematic.component_links.plan", "schematic.component_links.apply",
                       "schematic.component_links.plan", "schematic.component_links.apply", "schematic.sheet_book.accept"]
    pcblib = "C:\\l\\BenchFootprints.PcbLib"                    # beside --library unless --footprint-library names it
    top_plan, mcu_plan = bridge.calls[1][1], bridge.calls[3][1]
    assert top_plan == {"path": "C:\\w\\p\\TOP.SchDoc", "expected_sha256": "a" * 64,
                        "operations": [{"designator": "C1", "footprint_library_path": pcblib}]}
    assert [op["designator"] for op in mcu_plan["operations"]] == ["R1", "U1"]
    assert bridge.calls[2][1] == {**top_plan, "expected_plan_hash": "lp-TOP.SchDoc"}
    # links-only edits become the managed baseline, so the next plan is not PLAN_STALE
    assert bridge.calls[5][1] == {"target_path": "C:\\w\\p\\TOP.SchDoc", "project_path": "C:\\w\\p\\Bench.PrjPcb", "pages": ["TOP", "MCU"]}
    assert summary["links"]["pages"] == {"TOP": {"linked": 1, "status": "applied"}, "MCU": {"linked": 2, "status": "applied"}}
    assert any(line.startswith("footprint links: ") for line in etch_ops.format_sheets(summary))


def test_sheets_links_skip_linked_pages_and_honour_an_explicit_footprint_library(tmp_path, monkeypatch):
    book, links = _emitted_book(tmp_path)
    monkeypatch.setattr(etch_ops, "_stage_input", lambda stager, value, **kw: value if "\\" in value else "C:\\in\\" + Path(value).name)
    bridge = RecordingBridge({
        "schematic.sheet_book.plan": {"plan_hash": "sha256:p", "empty": True, "plan": {"operations": [], "blockers": []}},
        "schematic.component_links.plan": {"plan_hash": "x", "operation_count": 0}})
    stage = HashStage({"C:\\w\\p\\TOP.SchDoc": "a" * 64, "C:\\w\\p\\MCU.SchDoc": "b" * 64})
    summary = etch_ops.sheets(bridge, stage, str(book), project="C:\\w\\p\\Bench.PrjPcb", target="TOP.SchDoc",
                              library="C:\\l\\Bench.SchLib", library_hashes="C:\\l\\h.json", template="C:\\l\\t.SchDoc",
                              apply=True, log=lambda line: None, links=str(links),
                              footprint_libraries=["C:\\f\\BenchFootprints.PcbLib"])
    assert [call[0] for call in bridge.calls] == ["schematic.sheet_book.plan"] + ["schematic.component_links.plan"] * 2
    assert bridge.calls[1][1]["operations"][0]["footprint_library_path"] == "C:\\f\\BenchFootprints.PcbLib"
    assert summary["links"]["pages"]["TOP"] == {"linked": 1, "status": "unchanged"}


def test_sheets_links_refuse_a_link_the_book_does_not_place_before_any_host_call(tmp_path, monkeypatch):
    book, links = _emitted_book(tmp_path)
    data = json.loads(links.read_text())
    data["components"]["x9"] = {"designator": "X9", "pcblib": "BenchFootprints"}
    links.write_text(json.dumps(data))
    monkeypatch.setattr(etch_ops, "_stage_input", lambda stager, value, **kw: value if "\\" in value else "C:\\in\\" + Path(value).name)
    bridge = RecordingBridge({})
    with pytest.raises(ValueError, match="X9"):
        etch_ops.sheets(bridge, HashStage({}), str(book), project="C:\\w\\p\\Bench.PrjPcb", target="TOP.SchDoc",
                        library="C:\\l\\Bench.SchLib", library_hashes="C:\\l\\h.json", template="C:\\l\\t.SchDoc",
                        apply=True, log=lambda line: None, links=str(links))
    assert bridge.calls == []


def _emitted_board(tmp_path):
    (tmp_path / "Bench.board.json").write_text(json.dumps({"schema": "org.etch.board-setup", "version": "1.0.0",
                                                           "pcb": "Bench.PcbDoc", "rules": [], "classes": []}))
    (tmp_path / "Bench.mcad.json").write_text(json.dumps({"schema": "org.etch.mcad-exchange", "units": "mm", "board": {"outline": [
        {"type": "line", "start": [0.0, 0.0]}, {"type": "line", "start": [40.0, 0.0]},
        {"type": "line", "start": [40.0, 30.0]}, {"type": "line", "start": [0.0, 30.0]}]}, "holes": []}))
    _emitted_book(tmp_path)
    return tmp_path / "Bench.board.json"


def test_project_complete_takes_the_emitted_board_json_and_adds_pcbdoc_and_pcblib(tmp_path):
    board = _emitted_board(tmp_path)
    bridge = RecordingBridge({"pcb.initialize": {}, "schematic.sheet_book.accept": {},
                              "project.documents.add": {"status": "added", "added": ["C:\\w\\p\\Bench.PcbDoc"], "output_project_sha256": "p2"}})
    stage = HashStage({"C:\\w\\p\\Bench.PrjPcb": "p1", "C:\\w\\p\\Top.SchDoc.etch-book-state.json": "s"})
    result = etch_ops.project_complete(bridge, stage, board, pcb_template=None, outjob_template=None, log=lambda line: None,
                                       prjpcb="C:\\w\\p\\Bench.PrjPcb", footprint_libraries=["C:\\l\\BenchFootprints.PcbLib"])
    assert [call[0] for call in bridge.calls] == ["pcb.initialize", "project.documents.add", "schematic.sheet_book.accept"]
    # the first vertex is repeated by etch (pcb.initialize needs a closed outline), mm -> nm
    assert bridge.calls[0][1] == {"output_path": "C:\\w\\p\\Bench.PcbDoc", "vertices_nm": [
        [0, 0], [40_000_000, 0], [40_000_000, 30_000_000], [0, 30_000_000], [0, 0]]}
    assert bridge.calls[1][1] == {"project_path": "C:\\w\\p\\Bench.PrjPcb", "expected_project_sha256": "p1",
                                  "paths": ["C:\\w\\p\\Bench.PcbDoc", "C:\\l\\BenchFootprints.PcbLib"]}
    assert result["project"] == "C:\\w\\p\\Bench.PrjPcb" and "pulled" not in result


def test_project_complete_emitted_board_needs_the_project_and_the_footprint_library(tmp_path):
    board = _emitted_board(tmp_path)
    bridge = RecordingBridge({})
    with pytest.raises(ValueError, match="--prjpcb"):
        etch_ops.project_complete(bridge, HashStage({}), board, pcb_template=None, outjob_template=None, log=lambda line: None)
    with pytest.raises(ValueError, match="BenchFootprints.*--footprint-library"):
        etch_ops.project_complete(bridge, HashStage({}), board, pcb_template=None, outjob_template=None, log=lambda line: None,
                                  prjpcb="C:\\w\\p\\Bench.PrjPcb")
    assert bridge.calls == []


def test_sheets_without_a_template_sends_no_template_path(tmp_path, monkeypatch):
    # SHEET-FLOW2: no --template means Altium creates each new page itself (new-document route), so no
    # template_path key is sent at all (a JSON null or "" is not a path).
    monkeypatch.chdir(tmp_path)
    bridge = RecordingBridge({"schematic.sheet_book.plan": {"plan_hash": "sha256:p", "empty": True, "plan": {"operations": [], "blockers": []}}})
    etch_ops.sheets(bridge, NoStage(), "C:\\w\\in\\book.json", project="C:\\w\\p\\Book.PrjPcb", target="Top.SchDoc",
                    library="C:\\l\\x.SchLib", library_hashes="C:\\l\\h.json", template=None,
                    apply=False, log=lambda line: None)
    assert "template_path" not in bridge.calls[0][1]


def test_sheet_book_without_a_template_takes_altiums_new_document_route():
    native = Path(__file__).resolve().parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin"
    book = (native / "SheetDrawingBookActions.cs").read_text(encoding="utf-8")
    scaffold = (native / "ProjectScaffoldActions.cs").read_text(encoding="utf-8")
    # The plan no longer refuses a new book or child sheet without a template.
    assert '"TEMPLATE_REQUIRED"' not in book
    # New child sheets without a template: Altium's own new SchDoc (OpenNewDocument + native save-as).
    blank = scaffold[scaffold.index("internal static void CreateBlankSchDoc("):]
    blank = blank[:blank.index("internal static object Plan(")]
    assert "string? templatePath" in blank and 'CreateNativeDocument(client, "SCH", "SCH", output)' in blank


def _book_plan(operations, *, change_count, documents=(), flags=None, plan_hash="sha256:p"):
    plan = {"operations": operations, "blockers": [], "documents": list(documents),
            "summary": {"change_count": change_count, "empty": change_count == 0},
            **{name: False for name in ("project_changed", "order_changed", "harness_definitions_changed",
                                        "expected_netlist_changed")}, **(flags or {})}
    return {"plan_hash": plan_hash, "empty": change_count == 0, "plan": plan}


def _plan_sheets(bridge, **options):
    return etch_ops.sheets(bridge, NoStage(), "C:\\w\\in\\book.json", project="C:\\w\\p\\Book.PrjPcb", target="Top.SchDoc",
                           library="C:\\l\\x.SchLib", library_hashes="C:\\l\\h.json", template=None,
                           log=lambda line: None, **options)


def test_sheets_plan_prints_the_server_change_count_with_book_level_items():
    # SHEETPLAN2: the CLI printed object operations only (99) while the server counted 105 (2 pages + 4 book flags).
    documents = [{"page_key": "SENSOR", "created": True, "identity_changed": True, "sheet_options_changed": True,
                  "provisional_changed": False},
                 {"page_key": "TOP", "created": False, "identity_changed": False, "sheet_options_changed": True,
                  "provisional_changed": False},
                 {"page_key": "MCU", "created": False, "identity_changed": False, "sheet_options_changed": False,
                  "provisional_changed": False}]
    flags = {"project_changed": True, "order_changed": True, "harness_definitions_changed": True,
             "expected_netlist_changed": True}
    bridge = RecordingBridge({"schematic.sheet_book.plan": _book_plan(
        [{"action": "create", "page_key": "SENSOR"}, {"action": "no-op", "page_key": "MCU"}],
        change_count=7, documents=documents, flags=flags)})
    summary = _plan_sheets(bridge, apply=False)
    assert summary["change_count"] == 7 and summary["operation_count"] == 1
    assert summary["book_changes"] == ["SENSOR created", "TOP sheet options", "project", "apply order",
                                       "harness definitions", "expected netlist"]
    lines = etch_ops.format_sheets(summary)
    assert lines[0] == "sheets: 7 change(s) (1 object op(s) + 6 book-level)"
    assert any(line.strip().startswith("book-level: SENSOR created, TOP sheet options, project") for line in lines)
    assert any(line.strip() == "plan hash sha256:p" for line in lines)


def test_sheets_plan_with_only_book_level_changes_never_prints_zero_changes():
    bridge = RecordingBridge({"schematic.sheet_book.plan": _book_plan(
        [{"action": "no-op", "page_key": "MCU"}], change_count=1, flags={"order_changed": True})})
    summary = _plan_sheets(bridge, apply=False)
    lines = etch_ops.format_sheets(summary)
    assert not summary["empty"] and lines[0] == "sheets: 1 change(s) (0 object op(s) + 1 book-level)"
    assert "0 change(s)" not in lines[0]
    # an older server without summary.change_count: still never "0 change(s)" while empty is false
    old = RecordingBridge({"schematic.sheet_book.plan": {"plan_hash": "sha256:p", "empty": False,
                                                         "plan": {"operations": [], "blockers": [], "order_changed": True}}})
    lines = etch_ops.format_sheets(_plan_sheets(old, apply=False))
    assert lines[0] == "sheets: 1 change(s) (0 object op(s) + 1 book-level)"


def test_sheets_apply_passes_the_reviewed_plan_hash_not_the_fresh_one():
    # SHEETPLAN2: `etch sheets apply` re-plans; with --expected-plan-hash the server compares the REVIEWED hash,
    # so a book or library changed since `etch sheets plan` refuses PLAN_STALE instead of applying the new set.
    bridge = RecordingBridge({"schematic.sheet_book.plan": _book_plan([{"action": "update", "page_key": "MCU"}],
                                                                      change_count=1, plan_hash="sha256:fresh"),
                              "schematic.sheet_book.apply": {"post_harness_netlist": {"match": True},
                                                             "post_harness_compile": {"violation_count": 0}}})
    summary = _plan_sheets(bridge, apply=True, expected_plan_hash="SHA256:REVIEWED")
    (_, _), (apply_action, apply_params) = bridge.calls
    assert apply_action == "schematic.sheet_book.apply" and apply_params["expected_plan_hash"] == "sha256:reviewed"
    assert summary["expected_plan_hash"] == "sha256:reviewed"
    lines = etch_ops.format_sheets(summary)
    assert any("reviewed plan hash sha256:reviewed checked" in line for line in lines)


def test_sheets_apply_without_a_reviewed_hash_keeps_behaviour_and_says_so():
    bridge = RecordingBridge({"schematic.sheet_book.plan": _book_plan([{"action": "update", "page_key": "MCU"}],
                                                                      change_count=1, plan_hash="sha256:fresh"),
                              "schematic.sheet_book.apply": {"post_harness_netlist": {"match": True},
                                                             "post_harness_compile": {"violation_count": 0}}})
    summary = _plan_sheets(bridge, apply=True)
    assert bridge.calls[1][1]["expected_plan_hash"] == "sha256:fresh" and summary["expected_plan_hash"] is None
    lines = etch_ops.format_sheets(summary)
    assert any(line.strip() == "applied plan hash sha256:fresh" for line in lines)
    assert any("no reviewed plan hash checked" in line and "--expected-plan-hash" in line for line in lines)


def test_sheets_cli_refuses_expected_plan_hash_outside_apply():
    from etch_for_altium import etch_cli
    with pytest.raises(SystemExit):
        etch_cli.main(["sheets", "plan", "book.json", "--project", "C:\\w\\p\\Book.PrjPcb", "--library", "x",
                       "--library-hashes", "h", "--expected-plan-hash", "sha256:p"])


def _links_run(tmp_path, monkeypatch, *, apply, book_empty=True, **kw):
    # SHEETPLAN3B: links plan per page only after the book step, so the CLI binds a links digest instead.
    book, links = _emitted_book(tmp_path)
    monkeypatch.setattr(etch_ops, "_stage_input", lambda stager, value, **k: value if "\\" in value else "C:\\in\\" + Path(value).name)
    book_plan = ({"plan_hash": "sha256:p", "empty": True, "plan": {"operations": [], "blockers": []}} if book_empty else
                 _book_plan([{"action": "update", "page_key": "MCU"}], change_count=1, plan_hash="sha256:p"))
    bridge = RecordingBridge({
        "schematic.sheet_book.plan": book_plan,
        "schematic.sheet_book.apply": {"post_harness_netlist": {"match": True}, "post_harness_compile": {"violation_count": 0}},
        "schematic.component_links.plan": {"plan_hash": "lp", "operation_count": 1},
        "schematic.component_links.apply": {"status": "applied", "applied_count": 1},
        "schematic.sheet_book.accept": {"accepted": []}})
    stage = kw.pop("stage", None) or HashStage({"C:\\w\\p\\TOP.SchDoc": "a" * 64, "C:\\w\\p\\MCU.SchDoc": "b" * 64,
                                              "C:\\l\\BenchFootprints.PcbLib": "c" * 64})
    summary = etch_ops.sheets(bridge, stage, str(book), project="C:\\w\\p\\Bench.PrjPcb", target="TOP.SchDoc",
                              library="C:\\l\\Bench.SchLib", library_hashes="C:\\l\\h.json", template="C:\\l\\t.SchDoc",
                              apply=apply, log=lambda line: None, links=str(links), **kw)
    return bridge, stage, summary


def test_sheets_plan_with_links_prints_a_links_digest_that_a_matching_apply_checks(tmp_path, monkeypatch):
    _, stage, planned = _links_run(tmp_path, monkeypatch, apply=False)
    digest = planned["links_digest"]
    assert digest.startswith("sha256:") and len(digest) == 71
    assert any(line.strip() == f"links digest {digest}" for line in etch_ops.format_sheets(planned))
    bridge, _, summary = _links_run(tmp_path, monkeypatch, apply=True, stage=stage, expected_links_digest=digest.upper())
    assert [call[0] for call in bridge.calls].count("schematic.component_links.apply") == 2
    assert summary["links_checked"] is True and "refused" not in summary["links"]
    assert any(f"reviewed links digest {digest} checked" in line for line in etch_ops.format_sheets(summary))


def test_sheets_apply_refuses_stale_links_before_any_link_write_but_keeps_the_book_step(tmp_path, monkeypatch):
    _, stage, planned = _links_run(tmp_path, monkeypatch, apply=False)
    stage.hashes["C:\\l\\BenchFootprints.PcbLib"] = "d" * 64          # PcbLib changed since the review
    bridge, _, summary = _links_run(tmp_path, monkeypatch, apply=True, book_empty=False, stage=stage,
                                    expected_links_digest=planned["links_digest"])
    actions = [call[0] for call in bridge.calls]
    assert actions == ["schematic.sheet_book.plan", "schematic.sheet_book.apply"]   # no component_links call at all
    refused = summary["links"]["refused"]
    assert refused["code"] == "LINKS_PLAN_STALE" and refused["expected"] == planned["links_digest"]
    assert refused["actual"] == summary["links_digest"] != planned["links_digest"] and summary["applied"] is True
    lines = etch_ops.format_sheets(summary)
    assert any("REFUSED LINKS_PLAN_STALE" in line for line in lines)
    assert any("the book step applied" in line and "etch sheets apply --links" in line for line in lines)


def test_sheets_apply_links_without_a_digest_keeps_behaviour_and_says_links_not_checked(tmp_path, monkeypatch):
    bridge, _, summary = _links_run(tmp_path, monkeypatch, apply=True)
    assert [call[0] for call in bridge.calls].count("schematic.component_links.apply") == 2
    assert summary["links_checked"] is False and summary["expected_links_digest"] is None
    assert any("links not checked" in line and "--expected-links-digest" in line for line in etch_ops.format_sheets(summary))


def test_sheets_refuses_a_links_digest_without_links(tmp_path):
    with pytest.raises(etch_ops.etch_daily.InputError, match="expected_links_digest"):
        etch_ops.sheets(RecordingBridge({}), HashStage({}), str(tmp_path / "b.json"), project="C:\\w\\p\\B.PrjPcb",
                        target="TOP.SchDoc", library="x", library_hashes="h", template=None, apply=True,
                        log=lambda line: None, expected_links_digest="sha256:x")


def _eco_fixture(tmp_path, monkeypatch):
    from etch_for_altium import etch_daily
    project_dir = tmp_path / "board"
    project_dir.mkdir()
    (project_dir / "Board.PrjPcb").write_text("[Design]\n[Document1]\nDocumentPath=Board.PcbDoc\n")
    (project_dir / "Board.PcbDoc").write_bytes(b"pcb")
    ids = ["ab" * 32, "cd" * 32]
    plan_cache = []

    def plan(params):
        selected = params.get("selected_difference_ids") or ids
        plan_cache.append({"operations": [{"difference_id": value, "kind": "eDifference_ComponentDescription",
                                           "decision": "update-target" if value in selected else "none"} for value in ids],
                           "blockers": []})
        return {"plan_path": params["plan_path"], "plan_hash": "sha256:" + "f" * 64}

    bridge = RecordingBridge({"pcb.eco.plan": plan, "pcb.eco_from_schematic": {"status": "converged"}})
    bridge._request_bytes = lambda path: (json.dumps(plan_cache[-1]).encode(), {})
    monkeypatch.setattr(etch_ops, "_native_project", lambda stager, project: ("C:\\w\\_local\\s1\\Board.PrjPcb", "C:\\w\\_local\\s1", project_dir))
    monkeypatch.setattr(etch_daily, "pull_project", lambda stager, project: {"downloaded": [], "conflicts": []})
    stager = type("S", (), {"remote_sha256": staticmethod(lambda path: "e" * 64)})()
    return bridge, stager, str(project_dir / "Board.PrjPcb"), ids


def test_eco_apply_sends_the_reviewed_plan_hash_not_a_fresh_one(tmp_path, monkeypatch):
    bridge, stager, project, ids = _eco_fixture(tmp_path, monkeypatch)
    reviewed = "SHA256:" + "1" * 64
    summary = etch_ops.eco(bridge, stager, project, apply=True, only=[ids[1]], log=lambda line: None,
                           expected_plan_hash=reviewed)
    actions = [action for action, _ in bridge.calls]
    assert "pcb.eco.plan" in actions          # no plan_now shortcut: the reviewed hash needs a plan to bind
    apply_params = [params for action, params in bridge.calls if action == "pcb.eco_from_schematic"][0]
    assert apply_params["expected_plan_hash"] == reviewed.lower() and "plan_now" not in apply_params
    assert any(line.strip() == f"reviewed plan hash {reviewed.lower()} checked" for line in etch_ops.format_eco(summary))


def test_eco_plan_prints_its_hash_and_apply_without_review_says_so(tmp_path, monkeypatch):
    bridge, stager, project, ids = _eco_fixture(tmp_path, monkeypatch)
    planned = etch_ops.eco(bridge, stager, project, log=lambda line: None)
    assert f"  plan hash sha256:{'f' * 64}" in etch_ops.format_eco(planned)
    applied = etch_ops.eco(bridge, stager, project, apply=True, log=lambda line: None)
    assert applied["applied"] and any("no reviewed plan hash checked" in line for line in etch_ops.format_eco(applied))


def test_eco_cli_refuses_expected_plan_hash_without_apply():
    from etch_for_altium import etch_cli
    with pytest.raises(SystemExit):
        etch_cli.main(["eco", "C:\\w\\p\\Book.PrjPcb", "--expected-plan-hash", "a" * 64])
