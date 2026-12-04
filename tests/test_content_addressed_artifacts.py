from __future__ import annotations

import hashlib
import json
from pathlib import Path
import subprocess
from monorepo_files import require  # noqa: E402
from providerdata_cli import LAZY_CLI  # noqa: E402


ROOT = Path(__file__).resolve().parents[1]
CLI = LAZY_CLI  # builds the Release ProviderDataCli on first use; skips without dotnet


def call(*args: str, check: bool = True) -> subprocess.CompletedProcess[str]:
    return subprocess.run(["dotnet", str(CLI), *args], text=True, capture_output=True, check=check)


def test_content_addressed_store_deduplicates_and_is_checkout_independent(tmp_path: Path):
    first = tmp_path / "first.svg"
    second = tmp_path / "different-name.svg"
    payload = b"<svg xmlns='http://www.w3.org/2000/svg'><path d='M0 0h1'/></svg>"
    first.write_bytes(payload)
    second.write_bytes(payload)
    request = tmp_path / "request.json"
    request.write_text(json.dumps({"artifacts": [
        {"path": str(first), "media_type": "image/svg+xml", "logical_kind": "symbol"},
        {"path": str(second), "media_type": "image/svg+xml", "logical_kind": "symbol-copy"},
    ]}), encoding="utf-8")
    store = tmp_path / "store"
    artifact_set = tmp_path / "set.json"
    result = json.loads(call("artifact-store-build-set", "--store", str(store), "--input", str(request), "--output", str(artifact_set)).stdout)
    digest = hashlib.sha256(payload).hexdigest()
    assert result["artifact_count"] == 2
    assert result["unique_object_count"] == 1
    assert result["logical_bytes"] == len(payload) * 2
    assert result["unique_bytes"] == len(payload)
    assert result["deduplicated_bytes"] == len(payload)
    assert result["dedup_ratio_basis_points"] == 5000
    assert result["new_object_count"] == 1
    assert result["reused_object_count"] == 1
    assert result["new_bytes"] == len(payload)
    assert result["reused_bytes"] == len(payload)
    assert result["store_write_ratio_basis_points"] == 5000
    assert list((store / "objects" / "sha256" / digest[:2]).iterdir()) == [store / "objects" / "sha256" / digest[:2] / digest]
    verified = json.loads(call("artifact-store-verify-set", "--store", str(store), "--input", str(artifact_set)).stdout)
    assert verified["status"] == "verified" and verified["altium_required"] is False
    assert all("path" not in row for row in result["artifacts"])

    second_set = tmp_path / "set-second.json"
    second_result = json.loads(call("artifact-store-build-set", "--store", str(store), "--input", str(request), "--output", str(second_set)).stdout)
    assert second_result["new_object_count"] == 0
    assert second_result["reused_object_count"] == 2
    assert second_result["new_bytes"] == 0
    assert second_result["reused_bytes"] == len(payload) * 2
    assert second_result["store_write_ratio_basis_points"] == 0

    unique = tmp_path / "unique.svg"
    unique.write_bytes(b"<svg/>")
    unique_request = tmp_path / "unique-request.json"
    unique_request.write_text(json.dumps({"artifacts": [
        {"path": str(unique), "media_type": "image/svg+xml", "logical_kind": "unique"},
    ]}), encoding="utf-8")
    unique_set = tmp_path / "unique-set.json"
    unique_result = json.loads(call("artifact-store-build-set", "--store", str(store), "--input", str(unique_request), "--output", str(unique_set)).stdout)
    assert unique_result["deduplicated_bytes"] == 0
    assert unique_result["dedup_ratio_basis_points"] == 0


def test_missing_and_mismatched_objects_are_typed_failures(tmp_path: Path):
    source = tmp_path / "capture.png"
    source.write_bytes(b"native-render")
    store = tmp_path / "store"
    reference_path = tmp_path / "reference.json"
    reference = json.loads(call(
        "artifact-store-put", "--store", str(store), "--input", str(source),
        "--media-type", "image/png", "--kind", "native-capture", "--output", str(reference_path),
    ).stdout)
    object_path = store / "objects" / "sha256" / reference["sha256"][7:9] / reference["sha256"][7:]
    object_path.write_bytes(b"tampered")
    failed = call("artifact-store-verify", "--store", str(store), "--reference", str(reference_path), check=False)
    assert failed.returncode == 3
    assert json.loads(failed.stderr)["error"]["code"] in {"ARTIFACT_SIZE_MISMATCH", "ARTIFACT_HASH_MISMATCH"}
    object_path.unlink()
    missing = call("artifact-store-verify", "--store", str(store), "--reference", str(reference_path), check=False)
    assert missing.returncode == 3
    assert json.loads(missing.stderr)["error"]["code"] == "ARTIFACT_OBJECT_MISSING"

    unsupported = tmp_path / "unsupported.json"
    unsupported.write_text(json.dumps({"schema": "org.example.future-reference", "path": str(source), "sha256": reference["sha256"]}), encoding="utf-8")
    rejected = call("artifact-store-verify", "--store", str(store), "--reference", str(unsupported), check=False)
    assert rejected.returncode == 3
    assert json.loads(rejected.stderr)["error"]["code"] == "ARTIFACT_REFERENCE_SCHEMA_UNSUPPORTED"


def test_legacy_path_reference_remains_readable(tmp_path: Path):
    source = tmp_path / "legacy.json"
    source.write_bytes(b'{"legacy":true}')
    reference = tmp_path / "reference.json"
    reference.write_text(json.dumps({
        "path": str(source), "bytes": source.stat().st_size,
        "sha256": hashlib.sha256(source.read_bytes()).hexdigest(), "media_type": "application/json",
    }), encoding="utf-8")
    result = json.loads(call("artifact-store-verify", "--store", str(tmp_path / "unused"), "--reference", str(reference)).stdout)
    assert result["status"] == "verified"
    assert Path(result["resolved_path"]) == source


def test_pre_cas_project_review_receipt_still_verifies():
    old_receipt = require(ROOT / "tests/fixtures/receipts/etch-mb2-single-project-review.json")
    assert json.loads(call("verify-project-review", "--input", str(old_receipt)).stdout)["status"] == "verified"
