from __future__ import annotations

import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from monorepo_files import require  # noqa: E402


ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
TRACKS = (
    "cold_start", "warm_compile", "sync_check_cold", "sync_check_repeat",
    "pcb_drc", "changed_only_sheet_capture", "full_sequential_review",
)
VERDICTS = (
    "sync_result_cache", "changed_resource_capture_selection",
    "incremental_schematic_multiboard_mirrors", "native_pass_fusion",
    "batched_native_managed_crossings", "off_altium_thread_serialization",
    "content_addressed_artifact_streaming", "compiled_snapshot_reuse",
)


def run_cli(*args: str) -> dict:
    if not CLI.exists():
        raise unittest.SkipTest("etch.dll is not built")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), *args], text=True))


def synthetic_receipt() -> dict:
    measurements = [
        {"name": name, "value_ms": 7000 - index * 500,
         "classification": "provisional-host", "scope": "fixture"}
        for index, name in enumerate(TRACKS)
    ]
    return {
        "schema": "org.etch.project-review-benchmark",
        "version": "2.0.0",
        "status": "passed",
        "milestone": "M-B1",
        "classification": "provisional-host",
        "source_commit": "f" * 40,
        "candidate_only": True,
        "production_touched": False,
        "optimization_performed": False,
        "host": {"host_fingerprint": "sha256:" + "a" * 64},
        "fresh_process": {
            "restarts": [{"ready": True, "private_memory_bytes": 1_000_000_000}
                         for _ in range(7)],
            "max_start_private_bytes": 2_147_483_648,
        },
        "measurements": measurements,
        "ranked_tracks": list(measurements),
        "sync": {"content_hash": "sha256:" + "b" * 64, "semantic_equal": True},
        "changed_only_capture": {"refresh_profile": {
            "observe_hits": 16, "observe_misses": 1,
            "capture_hits": 16, "capture_misses": 1,
        }},
        "sequential_review": {
            "total_ms": 7000, "review_queue_ms": 50,
            "design_check_phase_timings_ms": {"project_compile_snapshot_ms": 100},
        },
        "conditional_verdicts": [
            {"item": item, "verdict": "justified" if index % 2 == 0 else "not-justified-yet",
             "cited_metric": "fixture", "cited_value": 1000 + index,
             "cited_unit": "bytes" if item == "content_addressed_artifact_streaming" else "ms",
             "classification": "provisional-host", "rationale": "fixture verdict"}
            for index, item in enumerate(VERDICTS)
        ],
    }


def test_standalone_benchmark_receipt_verifier_is_altium_free_and_fail_closed():
    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp) / "receipt.json"
        receipt = synthetic_receipt()
        path.write_text(json.dumps(receipt), encoding="utf-8")
        hashed = run_cli("hash-document", "--input", str(path))
        receipt["content_hash"] = hashed["content_hash"]
        path.write_text(json.dumps(receipt), encoding="utf-8")
        result = run_cli("verify-project-review-benchmark", "--input", str(path))
        assert result == {"status": "verified", "content_hash": receipt["content_hash"], "altium_required": False}
        receipt["fresh_process"]["restarts"][0]["private_memory_bytes"] = 3_000_000_000
        path.write_text(json.dumps(receipt), encoding="utf-8")
        failed = subprocess.run(["dotnet", str(CLI), "verify-project-review-benchmark", "--input", str(path)],
                                text=True, capture_output=True, check=False)
        assert failed.returncode != 0
        assert "fresh-process restart evidence" in failed.stderr


def test_native_benchmark_receipt_fixture_verifies_and_schema_covers_every_required_verdict():
    receipt_path = require(ROOT / "tests/fixtures/receipts/etch-mb1-project-review-benchmark.json")
    receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
    result = run_cli("verify-project-review-benchmark", "--input", str(receipt_path))
    assert result == {
        "status": "verified",
        "content_hash": receipt["content_hash"],
        "altium_required": False,
    }

    schema = json.loads((ROOT / "schemas/project-review-benchmark.schema.json").read_text(encoding="utf-8"))
    verdict_schema = schema["$defs"]["verdict"]
    assert set(verdict_schema["properties"]["item"]["enum"]) == set(VERDICTS)
    assert schema["properties"]["conditional_verdicts"]["minItems"] == len(VERDICTS)
    assert schema["properties"]["conditional_verdicts"]["maxItems"] == len(VERDICTS)
