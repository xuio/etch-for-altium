"""A job result file of several hundred MB (a post-ECO design.annotation_swap.inspect on a 1000-part board is about
324 MB) downloads: the host allows up to 2 GiB for files under <work root>\\_results\\, the client streams the body to
disk while hashing it, and `etch call` / MCP return the file reference instead of the parsed result above 16 MiB."""
from __future__ import annotations

import hashlib
import io
import json
from pathlib import Path
from unittest.mock import patch

import pytest

from etch_for_altium import etch_cli, etch_ops, managed_bridge
from etch_for_altium.managed_bridge import ManagedBridge
from providerdata_cli import run_json
from test_file_results import ACTION, MIRROR, PARAMS, _BigResultHost, settings_env  # noqa: F401  (fixture)
from test_mcp_server import call, daily_server

ROOT = Path(__file__).resolve().parents[1]
HOST = ROOT / "native/managed-plugin/src/Etch.Plugin/ManagedHttpHost.cs"
MIB = 1024 * 1024


def test_host_allows_2_gib_only_for_job_result_files_under_the_work_root():
    root = "C:\\Etch\\work"
    cases = [
        {"path": root + "\\_results\\0123abcd4567\\" + ACTION + ".json", "work_root": root},
        {"path": "c:\\etch\\WORK\\_Results\\k\\r.json", "work_root": "C:/Etch/work/"},   # case and separators
        {"path": root + "\\_export\\k\\design-state.json", "work_root": root},
        {"path": root + "\\_results", "work_root": root},
        {"path": root + "\\_results\\", "work_root": root},
        {"path": root + "\\_results\\..\\big.bin", "work_root": root},
        {"path": root + "\\_resultsx\\k\\r.json", "work_root": root},
        {"path": "D:\\other\\_results\\k\\r.json", "work_root": root},
        {"path": root + "\\_results\\k\\r.json", "work_root": None},
    ]
    assert run_json("artifact-download-limit", cases) == [2048 * MIB] * 2 + [256 * MIB] * 7


def test_host_download_route_uses_the_per_path_limit():
    text = HOST.read_text(encoding="utf-8")
    body = text[text.index("private static async Task WriteArtifact("):text.index("private static async Task ReceiveArtifact(")]
    assert "ArtifactDownloadLimitCore.MaximumFor(" in body and "const long maximum" not in body
    assert "CopyToAsync(context.Response.OutputStream)" in body        # streamed from disk, not buffered


class _ChunkOnly(io.BytesIO):
    """A response that refuses a whole-body read(): the client must stream in chunks."""
    headers = {"Content-Type": "application/json"}

    def __init__(self, payload):
        super().__init__(payload)
        self.sizes = []

    def read(self, size=-1):
        if size is None or size < 0:
            raise AssertionError("whole-body read")
        self.sizes.append(size)
        return super().read(size)

    def __enter__(self): return self
    def __exit__(self, *_): return False


def test_bridge_streams_an_artifact_to_disk_and_checks_its_hash(tmp_path, monkeypatch):
    monkeypatch.setattr(managed_bridge, "DOWNLOAD_CHUNK_BYTES", 1024)
    payload = b"x" * 5000
    response = _ChunkOnly(payload)
    target = tmp_path / "out" / "result.json"
    with patch("etch_for_altium.managed_bridge.urlopen", return_value=response):
        result = ManagedBridge("http://127.0.0.1:8766", "x" * 32).download_artifact(
            "C:\\Etch\\work\\_results\\k\\r.json", hashlib.sha256(payload).hexdigest(), target)
    assert target.read_bytes() == payload and result["size"] == 5000 and len(response.sizes) >= 5


def test_a_hash_mismatch_leaves_no_file_behind(tmp_path, monkeypatch):
    monkeypatch.setattr(managed_bridge, "DOWNLOAD_CHUNK_BYTES", 1024)
    target = tmp_path / "result.json"
    with patch("etch_for_altium.managed_bridge.urlopen", return_value=_ChunkOnly(b"y" * 3000)), \
            pytest.raises(ValueError, match="hash mismatch"):
        ManagedBridge("http://127.0.0.1:8766", "x" * 32).download_artifact("C:\\Etch\\work\\r.json", "0" * 64, target)
    assert list(tmp_path.iterdir()) == []


def test_bridge_streams_a_job_artifact_and_checks_the_announced_hash(tmp_path, monkeypatch):
    monkeypatch.setattr(managed_bridge, "DOWNLOAD_CHUNK_BYTES", 1024)
    payload = b"z" * 4000
    response = _ChunkOnly(payload)
    response.headers = {"X-Etch-SHA256": "0" * 64}
    with patch("etch_for_altium.managed_bridge.urlopen", return_value=response), \
            pytest.raises(ValueError, match="response header"):
        ManagedBridge("http://127.0.0.1:8766", "x" * 32).download_job_artifact("a" * 32, "b" * 32, tmp_path / "e.json")
    assert list(tmp_path.iterdir()) == []


def test_etch_call_prints_only_the_reference_for_a_result_over_the_inline_bound(settings_env, monkeypatch, capsys):
    monkeypatch.setattr(etch_ops, "INLINE_RESULT_MAX_BYTES", 100)
    host = _BigResultHost()
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: host)
    assert etch_cli.main(["call", ACTION, "--params", json.dumps(PARAMS)]) == 0
    out = capsys.readouterr()
    job = json.loads(out.out)
    assert "result" not in job and job["result_inline"] is False and "--inline" in out.err
    local = Path(job["result_file"]["local_path"])
    assert local.read_bytes() == host.payload and job["result_file"]["sha256"] == hashlib.sha256(host.payload).hexdigest()

    assert etch_cli.main(["call", ACTION, "--params", json.dumps(PARAMS), "--inline"]) == 0
    assert json.loads(capsys.readouterr().out)["result"] == MIRROR


def test_mcp_etch_call_returns_the_reference_for_a_result_over_the_inline_bound(settings_env, monkeypatch):
    monkeypatch.setattr(etch_ops, "INLINE_RESULT_MAX_BYTES", 100)
    host = _BigResultHost()
    server, _ = daily_server(host)
    result = call(server, "etch_call", {"action": ACTION, "params": PARAMS})
    assert not result.get("isError"), result["value"]
    assert "result" not in result["value"] and Path(result["value"]["result_file"]["local_path"]).is_file()
