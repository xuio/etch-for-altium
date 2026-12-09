from __future__ import annotations

from copy import deepcopy
import json
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import InvalidUnicodeError, ObjectStore, build_bundle, canonical_bytes, manifest_hash, manifest_hash_payload, qualified_hash, verify_bundle


ROOT = Path(__file__).resolve().parents[1]


def _source(count: int = 40) -> dict:
    source = json.loads((ROOT / "fixtures/design-ir-v2/canary.input.json").read_text())
    source["collections"]["components"] = [
        {
            "schema": "org.etch.pcb-resource",
            "version": "2.0.0",
            "address": f"pcb/component/u{index:03d}",
            "resource_type": "component",
            "ownership": "observe",
            "spec": {
                "designator": f"U{index}",
                "library_address": "lib/component/demo",
                "side": "top",
                "at_nm": [index * 1_000_000, 10_000_000],
                "rotation_udeg": 0,
                "locked": False,
            },
        }
        for index in range(count)
    ]
    return source


def _resource_hashes(store: ObjectStore) -> dict[str, str]:
    result = {}
    for digest, data in store.objects.items():
        value = json.loads(data)
        if value.get("schema") in {"org.etch.pcb-resource", "org.etch.pcb-route-geometry", "org.etch.multiboard-resource"}:
            result[value["address"]] = digest
    return result


def test_ir_v2_canonicalization_is_nfc_ordered_integer_only():
    left = {"z": [2, 1], "é": "café", "a": 1, "content_hash": "ignored"}
    right = {"a": 1, "e\u0301": "cafe\u0301", "z": [2, 1]}
    assert canonical_bytes(left) == canonical_bytes(right)
    assert qualified_hash(left) == qualified_hash(right)
    with pytest.raises(ValueError, match="floating-point"):
        canonical_bytes({"bad": 0.1})
    with pytest.raises(ValueError, match="normalization collision"):
        canonical_bytes({"é": 1, "e\u0301": 2})


def test_ir_v2_merkle_root_is_order_independent(tmp_path: Path):
    first = _source()
    second = deepcopy(first)
    second["collections"] = dict(reversed(list(second["collections"].items())))
    second["collections"]["components"].reverse()
    a = build_bundle(first, tmp_path / "a")
    b = build_bundle(second, tmp_path / "b")
    assert a["manifest"]["content_hash"] == b["manifest"]["content_hash"]
    assert a["object_hashes"] == b["object_hashes"]


def test_ir_v2_manifest_identity_excludes_advisory_native_path(tmp_path: Path):
    first = _source(2)
    second = deepcopy(first)
    second["native"]["path"] = r"D:\FreshCheckout\Board.PcbDoc"
    a = build_bundle(first, tmp_path / "a")["manifest"]
    b = build_bundle(second, tmp_path / "b")["manifest"]
    assert a["native"]["path"] != b["native"]["path"]
    assert a["content_hash"] == b["content_hash"]
    assert "path" not in manifest_hash_payload(a)["native"]


def test_ir_v2_rejects_nfc_duplicate_addresses(tmp_path: Path):
    source = _source(2)
    source["collections"]["components"][0]["address"] = "pcb/component/café"
    source["collections"]["components"][1]["address"] = "pcb/component/cafe\u0301"
    with pytest.raises(ValueError, match="duplicate resource address"):
        build_bundle(source, tmp_path / "duplicate")


def test_ir_v2_verify_rejects_wrong_media_and_extra_objects(tmp_path: Path):
    source = _source(2)
    built = build_bundle(source, tmp_path / "bundle")
    manifest_path = tmp_path / "bundle/manifest.json"
    manifest = json.loads(manifest_path.read_text())
    manifest["roots"]["board"]["media_type"] = "application/vnd.etch.asset-index+json"
    manifest["content_hash"] = manifest_hash(manifest)
    manifest_path.write_text(json.dumps(manifest, sort_keys=True), encoding="utf-8")
    with pytest.raises(ValueError, match="media type mismatch"):
        verify_bundle(manifest_path, tmp_path / "bundle")

    manifest = built["manifest"]
    manifest_path.write_text(json.dumps(manifest, sort_keys=True), encoding="utf-8")
    extra = canonical_bytes({"schema": "org.etch.asset-index", "version": "2.0.0", "assets": ["extra"]})
    digest = __import__("hashlib").sha256(extra).hexdigest()
    extra_path = tmp_path / "bundle/objects/sha256" / digest[:2] / digest[2:]
    extra_path.parent.mkdir(parents=True, exist_ok=True)
    extra_path.write_bytes(extra)
    with pytest.raises(ValueError, match="unreferenced content object"):
        verify_bundle(manifest_path, tmp_path / "bundle")


def test_one_resource_edit_has_bounded_merkle_churn(tmp_path: Path):
    before = _source()
    after = deepcopy(before)
    after["collections"]["components"][17]["spec"]["locked"] = True
    a_store = ObjectStore()
    b_store = ObjectStore()
    # Build through the public bundle path, then inspect canonical objects.
    a = build_bundle(before, tmp_path / "a")
    b = build_bundle(after, tmp_path / "b")
    for root, store in ((tmp_path / "a", a_store), (tmp_path / "b", b_store)):
        for path in (root / "objects" / "sha256").glob("*/*"):
            data = path.read_bytes()
            store.objects["sha256:" + path.parent.name + path.name] = data
    changed_addresses = {
        address for address in set(_resource_hashes(a_store)) | set(_resource_hashes(b_store))
        if _resource_hashes(a_store).get(address) != _resource_hashes(b_store).get(address)
    }
    assert changed_addresses == {"pcb/component/u017"}
    symmetric = set(a["object_hashes"]) ^ set(b["object_hashes"])
    assert 2 <= len(symmetric) <= 8


def test_ir_v2_schema_slice_is_closed_and_strict():
    names = {
        "design-content-2.0.0.schema.json",
        "design-manifest-2.0.0.schema.json",
        "pcb-resource-2.0.0.schema.json",
        "pcb-route-geometry-2.0.0.schema.json",
        "design-loss-report-2.0.0.schema.json",
        "design-plan-2.0.0.schema.json",
        "design-approval-request-2.0.0.schema.json",
        "design-approval-ledger-2.0.0.schema.json",
        "multiboard-resource-2.0.0.schema.json",
        "mba-child-bindings-2.0.0.schema.json",
    }
    for name in names:
        schema = json.loads((ROOT / "schemas" / name).read_text())
        assert schema["$schema"].endswith("2020-12/schema")
        assert schema.get("additionalProperties") is False or name == "design-content-2.0.0.schema.json"
    pcb = json.loads((ROOT / "schemas/pcb-resource-2.0.0.schema.json").read_text())
    assert pcb["properties"]["spec"]["additionalProperties"] is False
    assert "connection" in pcb["properties"]["resource_type"]["enum"]
    route = json.loads((ROOT / "schemas/pcb-route-geometry-2.0.0.schema.json").read_text())
    assert route["properties"]["ownership"]["enum"][0] == "observe"


@pytest.mark.parametrize("text", ["a\ud800b", "\udfff", "\ud83d\ude00"])
def test_lone_surrogates_raise_invalid_unicode(text: str) -> None:
    for value in ({"k": text}, {text: 1}, [text]):
        with pytest.raises(InvalidUnicodeError, match="INVALID_UNICODE_CODE_POINTS") as caught:
            canonical_bytes(value)
        assert caught.value.code == "INVALID_UNICODE_CODE_POINTS"
