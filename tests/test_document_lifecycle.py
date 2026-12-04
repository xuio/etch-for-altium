from __future__ import annotations

import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from monorepo_files import require  # noqa: E402


ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"


def run_cli(*args: str) -> dict:
    if not CLI.exists():
        raise unittest.SkipTest("etch.dll is not built")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), *args], text=True))


def hash_document(value: dict, root: Path) -> str:
    path = root / "hash.json"
    path.write_text(json.dumps(value), encoding="utf-8")
    return run_cli("hash-document", "--input", str(path))["content_hash"]


def report(root: Path) -> dict:
    provider = hash_document({
        "provider": "org.etch.document-lifecycle-core",
        "version": "1.0.0",
        "contract": "preflight-budget,native-document-ownership,deterministic-close,retained-operator-document,postflight-actuals,portable-primary-hash",
    }, root)
    value = {
        "schema": "org.etch.document-lifecycle-report",
        "version": "1.0.0",
        "provider_fingerprint": provider,
        "status": "passed",
        "action": "project.review",
        "worker": {"sha256": "a" * 64, "version": "0.6.1"},
        "budget": {
            "expected_document_count": 2,
            "memory_ceiling_bytes": 4_294_967_296,
            "render_count": 6,
            "estimated_native_passes": 6,
            "large_job": True,
            "policy_source": "project.review-v1 + server.json",
        },
        "actual": {
            "initial_open_document_count": 1,
            "job_opened_document_count": 2,
            "peak_open_document_count_observed": 3,
            "final_open_document_count": 2,
            "peak_private_memory_bytes": 1_500_000_000,
            "render_count": 6,
            "native_passes": 6,
            "closed_document_count": 1,
            "retained_document_count": 1,
            "unexpected_document_count": 0,
            "modified_job_owned_count": 0,
            "modal_incident_count": 0,
        },
        "leases": [
            {"kind": "SchDoc", "resource_hash": "sha256:" + "1" * 64, "ownership": "operator-inherited", "modified": False},
            {"kind": "PcbDoc", "resource_hash": "sha256:" + "2" * 64, "ownership": "job-owned-closed", "modified": False},
            {"kind": "SchDoc", "resource_hash": "sha256:" + "3" * 64, "ownership": "operator-retained", "modified": False},
        ],
        "findings": [],
        "restart_policy": {
            "restart_required": False,
            "retained_worker_generations": 1,
            "reload_budget": 8,
            "memory_budget_exceeded": False,
            "permitted_causes": ["configured-memory-budget", "configured-reload-budget", "receipted-native-instability"],
            "watchdog_maximum_restarts": 3,
            "watchdog_window_minutes": 10,
        },
        "advisory": {
            "job_id": "machine-local",
            "process_id": 123,
            "receipt_path": "C:\\candidate\\lifecycle.json",
            "completed_utc": "fixture",
            "retained_document_path": "C:\\candidate\\visible.SchDoc",
        },
    }
    canonical = {key: value[key] for key in (
        "schema", "version", "provider_fingerprint", "status", "action", "worker",
        "budget", "actual", "leases", "findings", "restart_policy",
    )}
    value["content_hash"] = hash_document(canonical, root)
    return value


def test_document_lifecycle_report_is_portable_and_fail_closed():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        value = report(root)
        path = root / "lifecycle.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        assert run_cli("verify-document-lifecycle", "--input", str(path)) == {
            "status": "verified", "content_hash": value["content_hash"], "report_status": "passed", "altium_required": False,
        }
        value["advisory"]["process_id"] = 999
        value["advisory"]["receipt_path"] = "/different/checkout/lifecycle.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        assert run_cli("verify-document-lifecycle", "--input", str(path))["content_hash"] == value["content_hash"]
        value["actual"]["unexpected_document_count"] = 1
        path.write_text(json.dumps(value), encoding="utf-8")
        failed = subprocess.run(["dotnet", str(CLI), "verify-document-lifecycle", "--input", str(path)], text=True, capture_output=True)
        assert failed.returncode != 0
        assert "fail-closed health findings" in failed.stderr


def test_native_mb3_lifecycle_report_fixture_verifies_off_altium():
    path = require(ROOT / "tests/fixtures/receipts/etch-mb3-document-lifecycle-report.json")
    assert run_cli("verify-document-lifecycle", "--input", str(path)) == {
        "status": "verified",
        "content_hash": json.loads(path.read_text(encoding="utf-8"))["content_hash"],
        "report_status": "passed",
        "altium_required": False,
    }
