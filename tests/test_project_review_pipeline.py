from __future__ import annotations

import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from monorepo_files import require  # noqa: E402


ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
CONSUMERS = ["messages", "sync", "drc", "captures", "review-queue"]
GATES = ["design-check", "messages", "sync", "drc", "captures", "review-queue"]


def run_cli(*args: str) -> dict:
    if not CLI.exists():
        raise unittest.SkipTest("etch.dll is not built")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), *args], text=True))


def hash_document(value: dict, root: Path) -> str:
    path = root / "hash.json"
    path.write_text(json.dumps(value), encoding="utf-8")
    return run_cli("hash-document", "--input", str(path))["content_hash"]


def synthetic_report(root: Path) -> dict:
    provider = hash_document({
        "provider": "org.etch.project-review-core",
        "version": "1.0.0",
        "contract": "one-project-resolution,one-native-compile,shared-compiled-snapshot,portable-primary-hash,hash-bound-side-artifacts",
    }, root)
    report = {
        "schema": "org.etch.project-review-report",
        "version": "1.0.0",
        "provider_fingerprint": provider,
        "status": "ready",
        "bindings": {
            "project_sha256": "sha256:" + "1" * 64,
            "pcb_sha256": "sha256:" + "2" * 64,
            "schematic_sha256": ["sha256:" + "3" * 64],
            "sync_provider_fingerprint": "sha256:" + "4" * 64,
        },
        "compiled_snapshot": {
            "semantic_hash": "sha256:" + "5" * 64,
            "needs_compile_after": False,
            "native_violation_count": 0,
        },
        "pipeline": {
            "project_resolution_count": 1,
            "compile_count": 1,
            "pcb_document_open_count": 1,
            "pcb_document_already_open": False,
            "compiled_snapshot_reused": True,
            "compiled_snapshot_consumers": CONSUMERS,
            "source_unchanged": True,
            "modal_dialog_opened": False,
            "focus_required_for_state_gates": False,
        },
        "gates": [
            {"name": name, "execution_status": "succeeded", "result_status": "clean",
             "artifact_hash": "sha256:" + f"{index + 6:x}" * 64, "count": 0}
            for index, name in enumerate(GATES)
        ],
        "performance": {
            "classification": "provisional-host",
            "measured_total_ms": 1000,
            "baseline_total_ms": 2000,
            "delta_ms": -1000,
            "ratio_basis_points": 5000,
            "baseline_receipt_hash": "sha256:" + "e" * 64,
            "phase_timings_ms": {"compile_ms": 100, "total_ms": 1000},
        },
        "advisory": {"project_path": "C:\\candidate\\board.PrjPcb", "completed_utc": "fixture"},
    }
    canonical = {key: report[key] for key in (
        "schema", "version", "provider_fingerprint", "status", "bindings",
        "compiled_snapshot", "pipeline", "gates", "performance",
    )}
    report["content_hash"] = hash_document(canonical, root)
    return report


def test_portable_report_verifier_excludes_advisory_paths_and_fails_closed():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        report = synthetic_report(root)
        path = root / "report.json"
        path.write_text(json.dumps(report), encoding="utf-8")
        verified = run_cli("verify-project-review", "--input", str(path))
        assert verified == {"status": "verified", "content_hash": report["content_hash"], "altium_required": False}

        report["advisory"]["project_path"] = "/different/machine/candidate.PrjPcb"
        path.write_text(json.dumps(report), encoding="utf-8")
        assert run_cli("verify-project-review", "--input", str(path))["content_hash"] == report["content_hash"]

        report["pipeline"]["compile_count"] = 2
        path.write_text(json.dumps(report), encoding="utf-8")
        failed = subprocess.run(["dotnet", str(CLI), "verify-project-review", "--input", str(path)], text=True, capture_output=True, check=False)
        assert failed.returncode != 0
        assert "compile exactly once" in failed.stderr


def test_native_mb2_receipt_fixture_verifies_off_altium():
    path = require(ROOT / "tests/fixtures/receipts/etch-mb2-single-project-review.json")
    assert run_cli("verify-project-review", "--input", str(path)) == {
        "status": "verified",
        "content_hash": json.loads(path.read_text(encoding="utf-8"))["content_hash"],
        "altium_required": False,
    }


def test_review_params_the_handler_requires_are_catalogued_required():
    # Every path the handler reads with JsonPath/Required throws FIELD_REQUIRED when absent, so the published
    # parameter list must not call it optional, and the files it writes are outputs, not inputs.
    import json
    import re
    from pathlib import Path
    from etch_for_altium.etch_mcp_capabilities import ACTIONS

    root = Path(__file__).resolve().parents[1]
    handler = (root / "native/managed-plugin/src/Etch.Plugin/ProjectReviewActions.cs").read_text(encoding="utf-8")
    run = handler.split("internal static object Run(", 1)[1].split("var total = Stopwatch.StartNew();", 1)[0]
    read = set(re.findall(r'(?:JsonPath\(config, parameters|Required\(parameters), "([a-z_]+)"\)', run))
    json_outputs = set(re.findall(r'JsonPath\(config, parameters, "([a-z_]+)"\)', run))
    assert len(json_outputs) == 6 and len(read) == 12
    params = json.loads((root / "generated/action-params.json").read_text(encoding="utf-8"))["actions"]["project.review"]["params"]
    assert {name for name, spec in params.items() if spec.get("required")} == read
    kinds = ACTIONS["project.review"]["params"]
    assert all(kinds[name] == "output-path" for name in json_outputs)
