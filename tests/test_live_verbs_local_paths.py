"""`etch open`, `etch find` and `etch show` with a path on this machine (relative or absolute) stage it into the same
host slot `etch eco` uses, instead of sending the raw path (which Altium resolved against C:\\WINDOWS\\system32 and
refused with PATH_NOT_ALLOWED). Protocol verbs that stage nothing refuse a non-host path on the client."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import etch_daily
from test_etch_daily_cli import env, host, run  # noqa: F401  (fixtures)
from test_mcp_server import call, daily_server

PRJ = "[Design]\nVersion=1.0\n\n[Document1]\nDocumentPath=board.PcbDoc\n"


@pytest.fixture
def project(env, monkeypatch):
    folder = env["tmp"] / "proj"
    folder.mkdir()
    (folder / "board.PrjPcb").write_text(PRJ, encoding="utf-8")
    (folder / "board.PcbDoc").write_bytes(b"pcb-bytes")
    monkeypatch.chdir(env["tmp"])
    return folder


def _calls(host, action):
    return [params for name, params in host.calls if name == action]


def _work_root():
    return str(etch_daily.load_settings().host_work_root).rstrip("\\/")


def test_open_stages_a_relative_local_project_and_opens_its_host_copy(host, project, capsys):
    host.handlers["workspace.open_project"] = lambda params: {"status": "open", "project_path": params["project_path"]}
    assert run(host, {"token": project.parent / "token"}, "open", "proj/board.PrjPcb") == 0
    opened = _calls(host, "workspace.open_project")[0]["project_path"]
    assert opened.startswith(_work_root() + "\\") and opened.endswith("\\board.PrjPcb")    # old: "proj/board.PrjPcb"
    assert opened.lower() in host.files and (opened[:-len("PrjPcb")] + "PcbDoc").lower() in host.files


def test_close_maps_a_local_project_to_its_slot_without_uploading(host, project, capsys):
    host.handlers["workspace.close_project"] = lambda params: {"status": "closed"}
    assert run(host, {"token": project.parent / "token"}, "open", "proj/board.PrjPcb", "--close") == 0
    closed = _calls(host, "workspace.close_project")[0]["project_path"]
    assert closed.startswith(_work_root() + "\\") and closed.endswith("\\board.PrjPcb")
    assert not host.files                                                                  # nothing staged


def test_find_and_show_stage_a_local_document_into_the_same_slot(host, project, capsys):
    host.handlers["pcb.query"] = lambda params: {"expression": params["expression"], "match_count": 0, "matches": []}
    host.handlers["design.show"] = lambda params: {"status": "shown"}
    token = project.parent / "token"
    assert run(host, {"token": token}, "find", "proj/board.PcbDoc", "IsPad", "--json") == 0
    assert run(host, {"token": token}, "show", "proj/board.PcbDoc", "--designator", "U1") == 0
    queried = _calls(host, "pcb.query")[0]["path"]
    shown = _calls(host, "design.show")[0]["document_path"]
    assert queried == shown and queried.startswith(_work_root() + "\\") and queried.endswith("\\board.PcbDoc")
    assert host.files[queried.lower()] == b"pcb-bytes"


def test_protocol_verbs_refuse_a_local_path_on_the_client(host, project, capsys):
    code = run(host, {"token": project.parent / "token"}, "cross-probe", "proj/board.PrjPcb",
               "--pcb", "C:\\Etch\\work\\board.PcbDoc", "--sync-artifact", "C:\\Etch\\work\\sync.json",
               "--difference-id", "d1", "--artifact", "C:\\Etch\\work\\probe.json")
    assert code != 0 and "HOST_PATH_REQUIRED" in capsys.readouterr().err
    assert not _calls(host, "design.cross_probe.inspect")


def test_mcp_cross_probe_refuses_a_relative_project_path(project):
    class _NoHost:
        def call(self, *args, **kwargs):
            raise AssertionError("reached the host")

    server, _ = daily_server(_NoHost())
    result = call(server, "etch_cross_probe", {
        "project_path": "proj/board.PrjPcb", "pcb_path": "C:\\Etch\\work\\board.PcbDoc",
        "sync_artifact_path": "C:\\Etch\\work\\sync.json", "difference_id": "d1",
        "artifact_path": "C:\\Etch\\work\\probe.json"})
    assert result.get("isError") and "HOST_PATH_REQUIRED" in json.dumps(result["value"])


@pytest.mark.parametrize("argv", [
    ["swap-optimize-probe", "proj/board.PrjPcb", "--pcb", "C:\\Etch\\work\\board.PcbDoc",
     "--artifact", "C:\\Etch\\work\\probe.json"],
    ["pin-swap-option-set", "--pcb", "proj/board.PcbDoc", "--on", "--artifact", "C:\\Etch\\work\\swap.json"],
])
def test_swap_probes_refuse_a_local_path_on_the_client(host, project, capsys, argv):
    assert run(host, {"token": project.parent / "token"}, *argv) != 0
    assert "HOST_PATH_REQUIRED" in capsys.readouterr().err and not host.calls


def test_mcp_pin_swap_option_set_refuses_a_relative_pcb_path(project):
    server, legacy = daily_server(object())
    result = call(server, "etch_pin_swap_option_set", {"pcb_path": "proj/board.PcbDoc", "checked": True,
                                                       "artifact_path": "C:\\Etch\\work\\swap.json"})
    assert result.get("isError") and "HOST_PATH_REQUIRED" in json.dumps(result["value"]) and not legacy.call.called
