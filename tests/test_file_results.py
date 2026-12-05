"""Very large inspection results come back as a file: `etch call` and the MCP etch_call / etch_exec_read ask the plugin
for design.annotation_swap.inspect as a file result (the inline reply was RESULT_TOO_LARGE, 242 MB on a large board)
and download it with a sha256 check."""
from __future__ import annotations

import hashlib
import json

import pytest

from etch_for_altium import etch_cli, etch_ops
from etch_for_altium.managed_bridge import ManagedBridgeError
from test_mcp_server import call, daily_server

ACTION = "design.annotation_swap.inspect"
PARAMS = {"project_path": "C:\\w\\Board.PrjPcb", "pcb_path": "C:\\w\\Board.PcbDoc"}
MIRROR = {"schema": "annotation-mirror", "components": [{"designator": f"R{n}"} for n in range(50)]}


class _BigResultHost:
    """Inline the result is over the 16 MiB job limit; with artifact_path the plugin writes the file
    and replies with its address (InspectionArtifacts.Complete)."""

    def __init__(self):
        self.payload = json.dumps(MIRROR).encode()
        self.calls, self.downloads, self.job_warnings = [], [], []

    def call_job(self, action, params=None, *, idempotency_key=None):
        self.calls.append((action, dict(params or {})))
        if action != ACTION:
            return {"id": "j0", "status": "succeeded", "result": {"ok": True}}
        if "artifact_path" not in (params or {}):
            raise ManagedBridgeError(413, {"error": {"code": "RESULT_TOO_LARGE", "message": "over the 16 MiB job limit"}})
        return {"id": "j1", "status": "succeeded", "action": action,
                "result": {"artifact": {"path": params["artifact_path"], "bytes": len(self.payload),
                                        "sha256": hashlib.sha256(self.payload).hexdigest(),
                                        "media_type": "application/json"},
                           "response_embedded": False}}

    def download_artifact(self, native_path, sha256, destination):
        assert sha256 == hashlib.sha256(self.payload).hexdigest()       # the client checks the reply's sha256
        self.downloads.append(native_path)
        destination.write_bytes(self.payload)
        return {"path": str(destination), "sha256": sha256}


@pytest.fixture
def settings_env(tmp_path, monkeypatch):
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "none.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    from etch_for_altium import etch_daily
    return str(etch_daily.load_settings().host_work_root).rstrip("\\/")


def _asked_for_a_file(host, root):
    action, params = host.calls[-1]
    artifact = params["artifact_path"]
    assert action == ACTION and artifact.startswith(root + "\\_results\\") and artifact.endswith("\\" + ACTION + ".json")
    assert "C:\\w\\" not in artifact                                     # never beside the design
    assert host.downloads == [artifact]


def test_etch_call_cli_fetches_the_swap_inspect_result_as_a_file(settings_env, monkeypatch, capsys):
    host = _BigResultHost()
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: host)
    code = etch_cli.main(["call", ACTION, "--params", json.dumps(PARAMS)])    # old: RESULT_TOO_LARGE
    assert code == 0
    job = json.loads(capsys.readouterr().out)
    assert job["result"] == MIRROR and job["result_file"]["sha256"] == hashlib.sha256(host.payload).hexdigest()
    _asked_for_a_file(host, settings_env)


@pytest.mark.parametrize("tool, arguments", [
    ("etch_call", {"action": ACTION, "params": PARAMS}),
    ("etch_exec_read", {"name": ACTION, "params": PARAMS}),
])
def test_mcp_routes_fetch_the_swap_inspect_result_as_a_file(settings_env, tool, arguments):
    host = _BigResultHost()
    server, _ = daily_server(host)
    result = call(server, tool, arguments)                                 # old: RESULT_TOO_LARGE
    assert not result.get("isError"), result["value"]
    assert result["value"]["result"] == MIRROR
    _asked_for_a_file(host, settings_env)


def test_a_caller_artifact_path_and_other_actions_are_left_alone(settings_env):
    from etch_for_altium import etch_daily
    host, settings = _BigResultHost(), etch_daily.load_settings()
    own = {**PARAMS, "artifact_path": "C:\\Etch\\work\\mine.json"}
    job = etch_ops.call_job_file_result(host, settings, ACTION, own)
    assert host.calls[-1][1] == own and job["result"]["response_embedded"] is False and not host.downloads
    etch_ops.call_job_file_result(host, settings, "pcb.query", {"path": "C:\\w\\Board.PcbDoc"})
    assert "artifact_path" not in host.calls[-1][1]


def test_an_inline_reply_from_an_older_host_is_returned_as_is(settings_env):
    from etch_for_altium import etch_daily

    class _Inline(_BigResultHost):
        def call_job(self, action, params=None, *, idempotency_key=None):
            self.calls.append((action, dict(params or {})))
            return {"id": "j2", "status": "succeeded", "result": MIRROR}

    host = _Inline()
    job = etch_ops.call_job_file_result(host, etch_daily.load_settings(), ACTION, PARAMS)
    assert job["result"] == MIRROR and "result_file" not in job and not host.downloads
