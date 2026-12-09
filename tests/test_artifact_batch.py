"""Batched artifact transfer (/v1/artifacts/batch/*): one signed request per batch, per-file sha256 kept, old routes
as fallback. REPLAY2: a sparse PcbDoc pull/plan sent one signed request per object and filled the host replay cache."""
from __future__ import annotations

import base64
import hashlib
import json
from pathlib import Path
from types import SimpleNamespace

import pytest

from etch_for_altium import design_sparse, etch_daily
from etch_for_altium.managed_bridge import ManagedBridge, ManagedBridgeError


def _sha(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


class FakeHost:
    """In-memory host: counts every request the way the replay cache would (one nonce per signed request)."""

    def __init__(self, files: dict[str, bytes] | None = None, *, batch: bool = True, max_items: int = 512):
        self.files = dict(files or {})
        self.batch, self.max_items = batch, max_items
        self.requests: list[str] = []

    # batch route
    def artifact_batch(self, op, items):
        self.requests.append("batch/" + op)
        if not self.batch:
            return None
        if len(items) > self.max_items:
            raise ManagedBridgeError(413, {"error": {"code": "ARTIFACT_BATCH_TOO_LARGE"}})
        if op == "hashes":
            return [{"path": i["path"], "sha256": _sha(self.files[i["path"]]) if i["path"] in self.files else None} for i in items]
        if op == "read":
            out = []
            for i in items:
                data = self.files[i["path"]]
                if _sha(data) != i["sha256"]:
                    raise ManagedBridgeError(409, {"error": {"code": "ARTIFACT_HASH_MISMATCH"}})
                out.append({"path": i["path"], "sha256": _sha(data), "content_base64": base64.b64encode(data).decode()})
            return out
        if op == "write":
            for i in items:
                data = base64.b64decode(i["content_base64"])
                assert _sha(data) == i["sha256"]
                if i["path"] in self.files:
                    assert i.get("overwrite") and i.get("expected_current_sha256") == _sha(self.files[i["path"]])
            for i in items:
                self.files[i["path"]] = base64.b64decode(i["content_base64"])
            return [{"path": i["path"], "sha256": i["sha256"]} for i in items]
        raise AssertionError(op)

    # single-file routes
    def download_artifact(self, native, digest, target):
        self.requests.append("GET content")
        data = self.files[native]
        assert _sha(data) == digest
        Path(target).parent.mkdir(parents=True, exist_ok=True)
        Path(target).write_bytes(data)

    def upload_artifact(self, source, native, *, overwrite=False, expected_current_sha256=None):
        self.requests.append("POST content")
        self.files[native] = Path(source).read_bytes()

    def _request_bytes(self, route):
        self.requests.append("GET content")
        native = route.split("path=")[1].split("&")[0]
        from urllib.parse import unquote_plus
        native = unquote_plus(native)
        if native not in self.files:
            raise ManagedBridgeError(404, {"error": {"code": "ARTIFACT_NOT_FOUND"}})
        raise ManagedBridgeError(409, {"error": {"code": "ARTIFACT_HASH_MISMATCH", "details": {"actual": _sha(self.files[native])}}})


class NoBatchHost(FakeHost):
    artifact_batch = None   # an older worker's bridge has no batch method at all


def _objects(n: int) -> dict[str, bytes]:
    return {f"C:\\w\\root\\objects\\sha256\\{i:02x}\\{i:062x}": json.dumps({"i": i}).encode() for i in range(n)}


def _items(files, tmp_path):
    return [(native, _sha(data), tmp_path / f"o{i}") for i, (native, data) in enumerate(files.items())]


def test_download_all_batches_one_request_per_256_files(tmp_path):
    files = _objects(600)
    host = FakeHost(files)
    etch_daily.download_all(host, _items(files, tmp_path))
    assert host.requests == ["batch/read"] * 3
    assert all((tmp_path / f"o{i}").read_bytes() == data for i, data in enumerate(files.values()))


def test_download_all_checks_each_sha256_client_side(tmp_path):
    files = _objects(3)
    host = FakeHost(files)
    items = _items(files, tmp_path)
    real = host.artifact_batch

    def tampered(op, batch):
        replies = real(op, batch)
        replies[1]["content_base64"] = base64.b64encode(b"tampered").decode()
        return replies
    host.artifact_batch = tampered
    with pytest.raises(ValueError, match="hash mismatch"):
        etch_daily.download_all(host, items)
    assert not (tmp_path / "o1").exists()


def test_download_all_halves_a_batch_the_host_refuses_as_too_large(tmp_path):
    files = _objects(300)
    host = FakeHost(files, max_items=100)
    etch_daily.download_all(host, _items(files, tmp_path))
    assert "GET content" not in host.requests
    assert all((tmp_path / f"o{i}").read_bytes() == data for i, data in enumerate(files.values()))


@pytest.mark.parametrize("host_class", [NoBatchHost, lambda files: FakeHost(files, batch=False)])
def test_download_all_falls_back_to_single_routes_on_older_hosts(tmp_path, host_class):
    files = _objects(5)
    host = host_class(files)
    etch_daily.download_all(host, _items(files, tmp_path))
    assert host.requests.count("GET content") == 5


def _stager(host, tmp_path):
    return etch_daily.Stager(host, SimpleNamespace(state_dir=tmp_path / "state"))


def _root(tmp_path, n):
    root = tmp_path / "root"
    for i in range(n):
        data = json.dumps({"object": i, "pad": "x" * 2000}).encode()
        digest = _sha(data)
        path = root / "objects" / "sha256" / digest[:2] / digest[2:]
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
    (root / "manifest.json").write_text("{}")
    return root


def test_upload_root_batches_probes_and_writes(tmp_path):
    root = _root(tmp_path, 1249)          # SL1 sparse root size (REPLAY1 access log: 1249 object POSTs)
    host = FakeHost()
    result = design_sparse.upload_root(_stager(host, tmp_path), root, "C:\\w\\root")
    assert result == {"objects": 1249, "uploaded": 1250}   # + manifest
    assert host.requests.count("POST content") == 1          # the manifest only, last
    assert host.requests[-1] == "POST content"
    assert host.requests.count("batch/hashes") == 5
    assert len(host.requests) < 20, host.requests            # was 2 x 1249 + 2
    assert len(host.files) == 1250


def test_upload_root_skips_unchanged_objects_and_binds_overwrites(tmp_path):
    root = _root(tmp_path, 10)
    host = FakeHost()
    design_sparse.upload_root(_stager(host, tmp_path), root, "C:\\w\\root")
    one = next((root / "objects" / "sha256").glob("*/*"))
    native = "C:\\w\\root\\objects\\sha256\\" + one.parent.name + "\\" + one.name
    host.files[native] = b"stale"                            # host copy differs: overwrite bound to its hash
    host.requests.clear()
    result = design_sparse.upload_root(_stager(host, tmp_path / "fresh"), root, "C:\\w\\root")
    assert result["uploaded"] == 1 and host.files[native] == one.read_bytes()
    assert host.requests.count("batch/write") == 1


def test_upload_root_falls_back_on_older_hosts(tmp_path):
    root = _root(tmp_path, 4)
    host = NoBatchHost()
    result = design_sparse.upload_root(_stager(host, tmp_path), root, "C:\\w\\root")
    assert result["uploaded"] == 5 and host.requests.count("POST content") == 5


def test_bridge_remembers_a_host_without_batch_routes(monkeypatch):
    bridge = ManagedBridge.__new__(ManagedBridge)
    calls = []

    def request(self, method, path, payload=None, **_):
        calls.append(path)
        raise ManagedBridgeError(404, {"error": {"code": "ROUTE_NOT_FOUND"}})
    monkeypatch.setattr(ManagedBridge, "_request", request)
    assert bridge.artifact_batch("read", [{"path": "a", "sha256": "0" * 64}]) is None
    assert bridge.artifact_batch("read", [{"path": "a", "sha256": "0" * 64}]) is None
    assert calls == ["/v1/artifacts/batch/read"]


def test_bridge_raises_other_batch_errors(monkeypatch):
    bridge = ManagedBridge.__new__(ManagedBridge)

    def request(self, method, path, payload=None, **_):
        raise ManagedBridgeError(409, {"error": {"code": "ARTIFACT_HASH_MISMATCH"}})
    monkeypatch.setattr(ManagedBridge, "_request", request)
    with pytest.raises(ManagedBridgeError):
        bridge.artifact_batch("read", [{"path": "a", "sha256": "0" * 64}])
