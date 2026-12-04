from __future__ import annotations

import json
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import build_bundle, verify_bundle
from etch_for_altium.v1_design_migration import (
    create_receipt,
    registry_fingerprint,
    unwrap_document,
    verify_wrap,
    wrap_document,
)


ROOT = Path(__file__).resolve().parents[1]


def _schematic() -> dict:
    return json.loads((ROOT / "fixtures/design-ir-v2/v1/schematic-bundle.json").read_bytes())


def test_v1_wrap_retains_complete_payload_and_is_deterministic():
    source = _schematic()
    first = wrap_document(source, "compat/v1/schdoc/café")
    second = wrap_document(source, "compat/v1/schdoc/cafe\u0301")
    assert first == second
    assert unwrap_document(first) == source
    verification = verify_wrap(source, first)
    assert verification["semantic_diff_empty"] is True
    assert verification["source_semantic_hash"] == verification["unwrapped_semantic_hash"]
    assert first["source"]["legacy_content_hash"] == source["content_hash"]
    assert first["ownership"] == "observe"


def test_v1_wrap_receipt_is_dry_run_and_lossless():
    source = _schematic()
    wrapped = wrap_document(source, "compat/v1/schdoc/test")
    receipt = create_receipt(source, wrapped)
    assert receipt["status"] == "passed"
    assert receipt["dry_run"] is True
    assert receipt["native_mutation_performed"] is False
    assert receipt["dropped_paths"] == []
    assert receipt["registry_fingerprint"] == registry_fingerprint()
    assert receipt["old_root"] == receipt["source_semantic_hash"]
    assert receipt["new_root"] == receipt["wrapped_content_hash"]


def test_v1_wrap_rejects_tamper_and_unregistered_schema():
    source = _schematic()
    wrapped = wrap_document(source, "compat/v1/schdoc/test")
    wrapped["payload"]["sheet_name"] = "tampered"
    with pytest.raises(ValueError):
        verify_wrap(source, wrapped)
    with pytest.raises(ValueError, match="no registered"):
        wrap_document({"schema": "org.etch.unknown", "version": "1.0.0"}, "compat/v1/unknown")


def test_v1_compatibility_leaf_is_a_verified_merkle_resource(tmp_path: Path):
    source = _schematic()
    wrapped = wrap_document(source, "compat/v1/schdoc/test")
    bundle_input = {
        "document_kind": "schdoc",
        "document_id": "m9:test",
        "native": {"path": "candidate/Test.SchDoc", "sha256": "sha256:" + "1" * 64, "provider_fingerprint": "sha256:" + "2" * 64},
        "policy_hash": registry_fingerprint(),
        "collections": {"compatibility": [wrapped]},
        "loss_report": {"schema": "org.etch.design-loss-report", "version": "2.0.0", "complete": True, "blockers": [], "reviewed_observe_only": []},
        "assets": {"schema": "org.etch.asset-index", "version": "2.0.0", "assets": []},
    }
    result = build_bundle(bundle_input, tmp_path / "bundle")
    verified = verify_bundle(tmp_path / "bundle/manifest.json", tmp_path / "bundle")
    assert verified["manifest_hash"] == result["manifest"]["content_hash"]


def test_m2_schema_slice_is_closed_and_strict():
    names = {
        "wrapped-v1-resource-2.0.0.schema.json",
        "design-migration-descriptor-2.0.0.schema.json",
        "design-migration-receipt-2.0.0.schema.json",
    }
    for name in names:
        schema = json.loads((ROOT / "schemas" / name).read_text())
        assert schema["$schema"].endswith("2020-12/schema")
        assert schema["additionalProperties"] is False
