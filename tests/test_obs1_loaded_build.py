"""OBS1: loaded Plugin build stamp + worker generation in status/selftest, http_status on every error envelope."""
import argparse
import json

from etch_for_altium import etch_cli, etch_ops
from etch_for_altium.managed_bridge import ManagedBridgeError

BUILD = {"worker_version": "1.8.9.0", "host_version": "1.8.9.0", "source": "instance-dev", "older_than_host": False,
         "commit": "8c80da6a1234", "dirty": False, "kind": "dev", "built_at": None}


def health(**worker):
    base = {"ready": True, "generation": 3, "sha256": "ab" * 32, "loaded_utc": "2026-12-12T13:00:00Z", "build": BUILD}
    return {"status": "ok", "worker": {**base, **worker}}


def test_stamp_from_loaded_worker():
    value = etch_ops.loaded_build(health())
    assert value["reason"] is None and value["worker_generation"] == 3
    assert value["stamp"]["commit"] == "8c80da6a1234" and value["stamp"]["source"] == "instance-dev"
    assert value["stamp"]["sha256"] == "ab" * 32
    assert "Altium restart" in value["generation_rule"]
    assert etch_ops.loaded_build_line(value) == "loaded build: 8c80da6a1234 (dev, instance-dev), worker generation 3"


def test_stamp_null_with_reason_never_guessed():
    cases = {
        "health unreachable": etch_ops.loaded_build(None, "ConnectionRefusedError"),
        "no worker block": etch_ops.loaded_build({"status": "ok"}),
        "worker.ready false": etch_ops.loaded_build(health(ready=False)),
        "no worker.build": etch_ops.loaded_build(health(build=None)),
        "no build commit": etch_ops.loaded_build(health(build=dict(BUILD, commit="unknown"))),
    }
    for needle, value in cases.items():
        assert value["stamp"] is None, needle
        assert needle in value["reason"], (needle, value["reason"])
    assert etch_ops.loaded_build(health(generation=True))["worker_generation"] is None
    assert "unknown (" in etch_ops.loaded_build_line(cases["no worker.build"])


def test_loaded_build_of_never_raises():
    class Down:
        def health(self):
            raise ManagedBridgeError(0, {"error": {"code": "CONNECTION_ERROR", "message": "refused"}})
    value = etch_ops.loaded_build_of(Down())
    assert value["stamp"] is None and value["reason"].startswith("health unreachable: ManagedBridgeError")


def test_status_lines_show_loaded_build():
    lines = etch_cli._status_lines({"documents": [], "loaded_build": etch_ops.loaded_build(health())})
    assert lines[1].startswith("loaded build: 8c80da6a1234")


def _envelope(exc, capsys):
    etch_cli._report_error(exc, argparse.Namespace(url="http://127.0.0.1:1", json=True, command="call"))
    captured = capsys.readouterr()
    text = captured.err + captured.out
    start = text.index("{")
    return json.loads(text[start:text.rindex("}") + 1])


def test_error_envelope_carries_bridge_http_status(capsys):
    exc = ManagedBridgeError(422, {"error": {"code": "X_FAILED", "message": "no"}}, http_status=422)
    assert _envelope(exc, capsys)["error"]["http_status"] == 422


def test_error_envelope_http_status_null_without_bridge_reply(capsys):
    assert _envelope(ManagedBridgeError(0, {"error": {"code": "CONNECTION_ERROR", "message": "x"}}),
                     capsys)["error"]["http_status"] is None
    assert _envelope(ValueError("bad"), capsys)["error"]["http_status"] is None
