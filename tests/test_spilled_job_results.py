"""A job result over the plugin's 16 MiB in-memory limit (a converge of a 334-symbol SchLib returned 24.9 MB) is no
longer a failed job after a committed write: the plugin writes it to <work root>\\_results\\job-<id>\\result.json and
replies with the file reference (result_spilled), and the client downloads it with its sha256 and carries on, so the
apply writes back and the next apply finds its slot in sync."""
from __future__ import annotations

import hashlib
import json
from pathlib import Path

import pytest

from etch_for_altium.managed_bridge import ManagedBridge, ManagedBridgeError
from test_etch_daily_cli import TOKEN, WORK, _repo, env, host, risky_plan, run  # noqa: F401  (fixtures)

ROOT = Path(__file__).resolve().parents[1]
DISPATCHER = ROOT / "native/managed-plugin/src/Etch.Plugin/MainThreadDispatcher.cs"


def _spill(host, job_key: str, result: dict) -> dict:
    payload = json.dumps(result).encode()
    path = WORK + "\\_results\\job-" + job_key + "\\result.json"
    host.files[path.lower()] = payload
    return {"artifact": {"path": path, "bytes": len(payload), "sha256": hashlib.sha256(payload).hexdigest(),
                         "media_type": "application/json"},
            "response_embedded": False, "result_spilled": True}


def test_the_bridge_returns_the_full_result_of_a_spilled_job(host):
    full = {"status": "ok", "rows": [{"n": n} for n in range(200)]}
    host.handlers["test.big"] = lambda params: _spill(host, "a1", full)
    job = ManagedBridge(host.url, TOKEN).call_job("test.big", {})
    assert job["result"] == full and job["result_file"]["path"].endswith("\\job-a1\\result.json")


def test_a_spilled_result_with_a_wrong_hash_is_refused(host):
    def handler(params):
        reply = _spill(host, "a2", {"status": "ok"})
        reply["artifact"]["sha256"] = "0" * 64
        return reply

    host.handlers["test.big"] = handler
    with pytest.raises(ManagedBridgeError) as refused:                 # the host checks the hash it is asked for
        ManagedBridge(host.url, TOKEN).call("test.big", {})
    assert refused.value.payload["error"]["code"] == "ARTIFACT_HASH_MISMATCH"


def test_apply_with_a_spilled_converge_result_writes_back_and_stays_in_sync(host, env, capsys):
    _, library, desired = _repo(env)
    host.plan_result = risky_plan()
    converge = host.handlers["library.converge"]
    host.handlers["library.converge"] = lambda params: _spill(host, "c1", converge(params))
    assert run(host, env, "apply", str(library), str(desired)) == 0, capsys.readouterr().err   # old: no write-back
    value = json.loads(capsys.readouterr().out)
    assert value["written_back"]["path"] == str(library)
    assert library.read_bytes() == b"native-pcblib-v1|converged"
    assert run(host, env, "apply", str(library), str(desired)) == 0, capsys.readouterr().err   # old: SLOTCONFLICT


def test_the_plugin_spills_instead_of_failing_a_committed_job():
    text = DISPATCHER.read_text(encoding="utf-8")
    assert '"RESULT_TOO_LARGE"' not in text and "InspectionArtifacts.SpillJobResult(job.Id, serialized)" in text
    assert "lifecycle?.Finish(nativeResult, outcome)" in text          # lifecycle still reads the action's own result
