from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
from unittest.mock import Mock


ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"


def call(*args: str, check: bool = True) -> subprocess.CompletedProcess[str]:
    return subprocess.run(["dotnet", str(CLI), *args], text=True, capture_output=True, check=check)


def write(path: Path, value: dict) -> None:
    path.write_text(json.dumps(value, indent=2), encoding="utf-8")


def fixture(tmp_path: Path, *, drift: bool = False, sync: bool = False) -> Path:
    native = tmp_path / "board.PcbDoc"
    native.write_bytes(b"candidate-pcb")
    native_hash = "sha256:" + hashlib.sha256(native.read_bytes()).hexdigest()
    mirror = tmp_path / "mirror.json"
    write(mirror, {"schema": "org.etch.test-mirror", "native_sha256": native_hash, "content_hash": "sha256:" + "1" * 64})
    freshness = tmp_path / "freshness.json"
    write(freshness, {"schema": "org.etch.test-freshness", "sync_state": "fresh", "native_sha256": native_hash})
    plan = tmp_path / "plan.json"
    write(plan, {"schema": "org.etch.test-plan", "content_hash": "sha256:" + "2" * 64,
                 "summary": {"change_count": 1 if drift else 0, "blocker_count": 0}, "operations": []})
    apply = tmp_path / "apply.json"
    write(apply, {"schema": "org.etch.test-apply-receipt", "status": "applied", "plan_hash": "sha256:" + "3" * 64, "applied_utc": "2026-08-25T10:00:00Z"})
    approval = tmp_path / "approval.json"
    write(approval, {"schema": "org.etch.plan-approval", "status": "approved", "content_hash": "sha256:" + "4" * 64, "tier": "elevated", "principal_identity": "operator:test"})
    cache = tmp_path / "cache.json"
    write(cache, {"schema": "org.etch.test-cache", "status": "hit", "content_hash": "sha256:" + "5" * 64})
    calibration = tmp_path / "calibration.json"
    write(calibration, {"schema": "org.etch.test-calibration", "status": "calibrated", "content_hash": "sha256:" + "6" * 64})
    sync_rows = []
    if sync:
        sync_rows.append({"id": "sch-pcb", "artifact_path": str(ROOT / "fixtures/sync/design-sync-out-of-sync.json"), "resource_ids": ["board"]})
    value = {
        "schema": "org.etch.project-status-input", "version": "0.1.0",
        "project": {"id": "candidate", "path": str(tmp_path / "candidate.PrjPcb")},
        "resources": [{
            "id": "board", "kind": "pcb", "native_path": str(native), "mirror_path": str(mirror),
            "plan_path": str(plan), "freshness_path": str(freshness), "last_apply_path": str(apply),
            "last_approval_path": str(approval),
        }],
        "sync": sync_rows,
        "caches": [{"id": "sync-cache", "kind": "design-sync", "status_path": str(cache), "resource_ids": ["board"]}],
        "calibrations": [{"id": "pose", "kind": "model-placement", "status_path": str(calibration), "resource_ids": ["board"]}],
    }
    path = tmp_path / "input.json"
    write(path, value)
    return path


def test_status_is_clean_hash_bound_stable_and_altium_free(tmp_path: Path):
    input_path = fixture(tmp_path)
    report_path = tmp_path / "status.json"
    first = json.loads(call("status", "--input", str(input_path), "--output", str(report_path)).stdout)
    assert first["status"] == "clean"
    assert first["canonical"]["summary"] == {
        "resource_count": 1, "clean_resource_count": 1, "drift_resource_count": 0,
        "blocked_resource_count": 0, "unknown_resource_count": 0, "out_of_sync_count": 0,
        "invalid_cache_count": 0, "unknown_cache_count": 0,
        "invalid_calibration_count": 0, "unknown_calibration_count": 0,
    }
    row = first["canonical"]["resources"][0]
    assert first["advisory"]["resources"][0]["native_hash_source"] == "native-file"
    assert row["last_apply"]["status"] == "applied"
    assert row["last_approval"]["tier"] == "elevated"
    assert first["advisory"]["native_contact"]["altium_object_model_access"] is False
    assert json.loads(call("status-verify", "--input", str(report_path)).stdout)["status"] == "verified"

    cached = json.loads(call("status", "--input", str(input_path), "--cached-only", "true").stdout)
    assert cached["status"] == "clean"
    assert cached["advisory"]["resources"][0]["native_hash_source"] == "cached-freshness"
    assert cached["advisory"]["native_contact"]["native_file_reads"] == 0
    assert cached["canonical"]["resources"][0]["row_id"] == row["row_id"]
    assert cached["content_hash"] == first["content_hash"]


def test_status_reports_plan_drift_and_native_sync_delta(tmp_path: Path):
    input_path = fixture(tmp_path, drift=True, sync=True)
    result = call("status", "--input", str(input_path), check=False)
    assert result.returncode == 4
    report = json.loads(result.stdout)
    assert report["status"] == "drift"
    assert report["canonical"]["summary"]["drift_resource_count"] == 1
    assert report["canonical"]["summary"]["out_of_sync_count"] == 1
    assert report["canonical"]["sync"][0]["difference_count"] == 3


def test_status_fails_closed_on_missing_evidence_and_tampered_report(tmp_path: Path):
    input_path = fixture(tmp_path)
    value = json.loads(input_path.read_text())
    value["resources"][0]["plan_path"] = str(tmp_path / "missing.json")
    write(input_path, value)
    missing = call("status", "--input", str(input_path), check=False)
    assert missing.returncode != 0
    assert "Status evidence not found" in missing.stderr

    healthy_dir = tmp_path / "healthy"
    healthy_dir.mkdir()
    healthy_input = fixture(healthy_dir)
    report_path = tmp_path / "tampered-status.json"
    report = json.loads(call("status", "--input", str(healthy_input)).stdout)
    report["canonical"]["summary"]["resource_count"] = 99
    write(report_path, report)
    tampered = call("status-verify", "--input", str(report_path), check=False)
    assert tampered.returncode != 0 and "content hash mismatch" in tampered.stderr

def test_status_canonical_payload_contains_no_filesystem_paths(tmp_path: Path):
    report = json.loads(call("status", "--input", str(fixture(tmp_path))).stdout)
    canonical = json.dumps(report["canonical"], sort_keys=True)
    assert str(tmp_path) not in canonical
    assert "native_path" not in canonical and "mirror_path" not in canonical


def test_python_cli_and_mcp_are_thin_shared_core_adapters(tmp_path: Path, monkeypatch):
    input_path = fixture(tmp_path)
    output_path = tmp_path / "status.json"
    monkeypatch.setenv("ETCH_PROVIDER_CLI", str(CLI))
    # The subprocesses run from the repo root; a relative PYTHONPATH (src:tests) would not resolve there.
    monkeypatch.setenv("PYTHONPATH", os.pathsep.join(filter(None, [str(ROOT / "src"), os.environ.get("PYTHONPATH")])))
    process = subprocess.run([
        sys.executable, "-m", "etch_for_altium.etch_cli", "drift",
        "--input", str(input_path), "--output", str(output_path), "--cached-only",
    ], cwd=ROOT.parents[1], text=True, capture_output=True, check=True)
    assert json.loads(process.stdout)["status"] == "clean"

    from etch_for_altium.mcp_server import McpServer
    result = McpServer(Mock(), profile="all")._call_tool({"name": "etch_status", "arguments": {
        "input_path": str(input_path), "cached_only": True,
    }})
    assert json.loads(result["content"][0]["text"])["status"] == "clean"
    assert json.loads(result["content"][0]["text"])["advisory"]["native_contact"]["altium_object_model_access"] is False

    env = dict(os.environ)
    env.pop("ETCH_TOKEN", None)
    env.pop("ETCH_TOKEN_FILE", None)
    env["ETCH_PROVIDER_CLI"] = str(CLI)
    request = {"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {
        "name": "etch_status", "arguments": {"input_path": str(input_path), "cached_only": True},
    }}
    offline = subprocess.run(
        [sys.executable, "-m", "etch_for_altium.mcp_server"], input=json.dumps(request) + "\n",
        cwd=ROOT.parents[1], env=env, text=True, capture_output=True, check=True,
    )
    response = json.loads(offline.stdout)
    assert json.loads(response["result"]["content"][0]["text"])["status"] == "clean"


def test_operations_dashboard_surfaces_verified_status_reports(tmp_path: Path, monkeypatch):
    input_path = fixture(tmp_path)
    evidence = tmp_path / "evidence"
    evidence.mkdir()
    report_path = evidence / "candidate.status.json"
    call("status", "--input", str(input_path), "--output", str(report_path))
    token = tmp_path / "token.txt"
    token.write_text("x" * 32, encoding="utf-8")
    monkeypatch.setenv("ETCH_PROVIDER_CLI", str(CLI))

    from etch_for_altium.operations_server import EvidenceRoot, OperationsApplication, OperationsConfig
    config = OperationsConfig(
        bind="127.0.0.1", port=8765, roots=(EvidenceRoot("evidence", evidence),),
        altium_url="http://127.0.0.1:8766", altium_token_file=token,
    )
    status, payload, media_type, _ = OperationsApplication(config).dispatch("GET", "/api/v1/status", "127.0.0.1")
    assert status == 200 and media_type.startswith("application/json")
    value = json.loads(payload)
    assert value["report_count"] == 1
    assert value["reports"][0]["project_id"] == "candidate"
    assert value["reports"][0]["status"] == "clean"
    assert value["integrity_findings"] == []


def test_duplicate_or_unknown_stable_id_fails_closed(tmp_path: Path):
    input_path = fixture(tmp_path)
    value = json.loads(input_path.read_text())
    value["resources"].append(dict(value["resources"][0]))
    write(input_path, value)
    duplicate = call("status", "--input", str(input_path), check=False)
    assert duplicate.returncode != 0 and "Duplicate resource id" in duplicate.stderr


def test_status_reports_cache_and_calibration_invalidation(tmp_path: Path):
    input_path = fixture(tmp_path)
    value = json.loads(input_path.read_text())
    write(Path(value["caches"][0]["status_path"]), {"schema": "org.etch.test-cache", "status": "invalidated"})
    write(Path(value["calibrations"][0]["status_path"]), {"schema": "org.etch.test-calibration", "status": "calibration-pending", "auto_accept_enabled": False})
    result = call("status", "--input", str(input_path), check=False)
    assert result.returncode == 4
    report = json.loads(result.stdout)
    assert report["status"] == "drift"
    assert report["canonical"]["summary"]["invalid_cache_count"] == 1
    assert report["canonical"]["summary"]["invalid_calibration_count"] == 1
    assert report["canonical"]["caches"][0]["state"] == "invalidated"
    assert report["canonical"]["calibrations"][0]["state"] == "invalidated"
