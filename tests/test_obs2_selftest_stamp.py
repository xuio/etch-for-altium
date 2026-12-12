"""OBS2: selftest catalog parity counts test-flag actions as test-only; loaded_build stamp fills built_at + loaded_utc."""
import os
import re
import subprocess
from pathlib import Path

import pytest

from etch_for_altium import etch_ops
from etch_for_altium.managed_bridge import ManagedBridgeError

ROOT = Path(__file__).resolve().parents[1]
GENERATED = [{"action": "system.ping"}, {"action": "pcb.query"}]
BUILD = {"worker_version": "1.8.9.0", "host_version": "1.8.9.0", "source": "instance-dev", "older_than_host": False,
         "commit": "8c80da6a1234", "dirty": False, "kind": "dev-reload", "built_at": "2026-12-12T13:00:00Z"}


def rows(*names, maturity="available"):
    return [{"action": name, "maturity": maturity} for name in names]


def test_catalog_parity_test_flag_actions_are_test_only():
    live = rows("system.ping", "pcb.query") + rows("test.host.modal", "test.host.deferred_save",
                                                   maturity="available-test-only")
    assert etch_ops.catalog_parity(live, GENERATED) == "2 actions match generated/actions.json (+2 test-only)"
    # a test.host.* row from a host that does not report the maturity is still test-only
    assert "(+1 test-only)" in etch_ops.catalog_parity(rows("system.ping", "pcb.query", "test.host.modal"), GENERATED)
    assert etch_ops.catalog_parity(rows("system.ping", "pcb.query"), GENERATED) == \
        "2 actions match generated/actions.json"


def test_catalog_parity_real_drift_still_fails():
    with pytest.raises(RuntimeError, match=r"live-only \['pcb.extra'\]"):
        etch_ops.catalog_parity(rows("system.ping", "pcb.query", "pcb.extra"), GENERATED)
    with pytest.raises(RuntimeError, match=r"generated-only \['pcb.query'\]"):
        etch_ops.catalog_parity(rows("system.ping") + rows("test.host.modal", maturity="available-test-only"),
                                GENERATED)


class Bridge:
    def __init__(self, worker_status=None, error=None, loaded_utc=None):
        self.worker_status, self.error, self.calls = worker_status, error, []
        self.loaded_utc = loaded_utc

    def health(self):  # the host brief status: no loaded_utc (unless a test passes one)
        worker = {"ready": True, "generation": 6, "sha256": "ab" * 32, "build": BUILD}
        if self.loaded_utc:
            worker["loaded_utc"] = self.loaded_utc
        return {"status": "ok", "worker": worker}

    def call(self, action, params=None):
        self.calls.append(action)
        if self.error:
            raise self.error
        return self.worker_status


def test_loaded_utc_from_worker_status_when_health_lacks_it():
    bridge = Bridge({"loaded_utc": "2026-12-12T13:14:08Z", "sha256": "ab" * 32, "generation": 6})
    stamp = etch_ops.loaded_build_of(bridge)["stamp"]
    assert stamp["loaded_utc"] == "2026-12-12T13:14:08Z" and stamp["built_at"] == "2026-12-12T13:00:00Z"
    assert "loaded_utc_reason" not in stamp and bridge.calls == ["system.worker.status"]


def test_loaded_utc_not_taken_from_another_worker_or_a_failed_read():
    other = etch_ops.loaded_build_of(Bridge({"loaded_utc": "2026-12-12T13:14:08Z", "sha256": "cd" * 32}))["stamp"]
    assert other["loaded_utc"] is None and "no loaded_utc" in other["loaded_utc_reason"]
    down = Bridge(error=ManagedBridgeError(503, {"error": {"code": "ACTION_WORKER_UNAVAILABLE", "message": "x"}}))
    stamp = etch_ops.loaded_build_of(down)["stamp"]
    assert stamp["loaded_utc"] is None and stamp["loaded_utc_reason"].startswith("system.worker.status: ")
    assert stamp["commit"] == "8c80da6a1234"


def test_loaded_utc_from_health_needs_no_extra_call():
    bridge = Bridge(loaded_utc="2026-12-12T12:00:00Z")
    assert etch_ops.loaded_build_of(bridge)["stamp"]["loaded_utc"] == "2026-12-12T12:00:00Z" and bridge.calls == []


def test_build_identity_built_at_is_commit_time(tmp_path, monkeypatch):
    env = dict(os.environ, GIT_AUTHOR_NAME="t", GIT_AUTHOR_EMAIL="t@e", GIT_COMMITTER_NAME="t",
               GIT_COMMITTER_EMAIL="t@e", GIT_COMMITTER_DATE="2026-12-12T10:20:30+01:00",
               GIT_AUTHOR_DATE="2026-01-01T00:00:00Z")
    subprocess.run(["git", "init", "-q", str(tmp_path)], check=True, env=env)
    tree = subprocess.run(["git", "-C", str(tmp_path), "mktree"], input="", capture_output=True, text=True,
                          check=True, env=env).stdout.strip()
    commit = subprocess.run(["git", "-C", str(tmp_path), "commit-tree", tree, "-m", "x"], capture_output=True,
                            text=True, check=True, env=env).stdout.strip()  # commit-tree: no hooks run
    subprocess.run(["git", "-C", str(tmp_path), "update-ref", "HEAD", commit], check=True, env=env)
    monkeypatch.setattr(etch_ops, "TOOL_ROOT", tmp_path)
    identity = etch_ops._build_identity()
    assert identity["built_at"] == "2026-12-12T09:20:30Z" and identity["dirty"] is False
    assert identity == etch_ops._build_identity()  # deterministic: same source, same stamp (DET-BUILD1)


def test_build_plugin_passes_built_at():
    text = (ROOT / "windows" / "build-plugin.ps1").read_text()
    assert "$identity.built_at" in text and "--format=%ct" in text
    assert re.search(r'\$identityArgs = @\([^)]*"-p:EtchBuildTimeUtc=\$buildTime"\)', text)
