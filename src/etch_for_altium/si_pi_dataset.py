from __future__ import annotations

"""Strict, tool-neutral SI/PI dataset manifests over native Altium evidence."""

import hashlib
import json
from pathlib import Path, PureWindowsPath
from typing import Any

from .design_merkle import qualified_hash, read_collections, verify_bundle


VERSION = "1.0.0"
MANIFEST_SCHEMA = "org.etch.si-pi-dataset-manifest"
SELECTION_SCHEMA = "org.etch.si-pi-selection-set"
IBIS_REGISTRY_SCHEMA = "org.etch.ibis-reference-registry"


def _fail(code: str, detail: str) -> None:
    raise ValueError(f"{code}: {detail}")


def _load(path: str | Path) -> dict[str, Any]:
    raw = Path(path).read_bytes()
    if raw.startswith(b"\xef\xbb\xbf"):
        _fail("JSON_UTF8_BOM", str(path))
    value = json.loads(raw)
    if not isinstance(value, dict):
        _fail("JSON_ROOT_INVALID", str(path))
    return value


def _require_hash(value: Any, field: str) -> str:
    text = str(value or "")
    if len(text) != 71 or not text.startswith("sha256:") or any(c not in "0123456789abcdef" for c in text[7:]):
        _fail("HASH_INVALID", field)
    return text


def _check_registry_fields(registry: dict[str, Any]) -> None:
    """The IBIS registry's top-level fields; the error counts them and never echoes keys or values from the file."""
    expected = {"schema", "version", "models", "content_hash"}
    if set(registry) != expected:
        _fail("IBIS_REGISTRY_INVALID", f"{len(set(registry) - expected)} unexpected and "
                                       f"{len(expected - set(registry))} missing top-level field(s)")


def _verify_sealed(value: dict[str, Any], schema: str, label: str) -> str:
    if value.get("schema") != schema or value.get("version") != VERSION:
        _fail(f"{label}_SCHEMA_INVALID", f"expected {schema} {VERSION}")
    supplied = _require_hash(value.get("content_hash"), f"{label}.content_hash")
    actual = qualified_hash(value)
    if supplied != actual:
        _fail(f"{label}_HASH_MISMATCH", f"supplied={supplied} actual={actual}")
    return actual


def seal(value: dict[str, Any]) -> dict[str, Any]:
    """Seal an input metadata document using the canonical IR-v2 hash contract."""
    result = dict(value)
    result["content_hash"] = qualified_hash(result)
    return result


def _object(root: Path, reference: dict[str, Any]) -> dict[str, Any]:
    digest = _require_hash(reference.get("hash"), "content reference").removeprefix("sha256:")
    return json.loads((root / "objects" / "sha256" / digest[:2] / digest[2:]).read_bytes())


def _strict_stack(stack: dict[str, Any]) -> list[dict[str, Any]]:
    layers = stack.get("spec", {}).get("layers")
    if not isinstance(layers, list) or not layers:
        _fail("STACKUP_MISSING", "physical layer stack has no layers")
    result: list[dict[str, Any]] = []
    identities: set[tuple[int, str]] = set()
    for layer in layers:
        identity = (int(layer.get("layer_id", 0)), str(layer.get("name") or "").strip())
        if identity[0] <= 0 or not identity[1] or identity in identities:
            _fail("STACKUP_LAYER_IDENTITY_INVALID", repr(identity))
        identities.add(identity)
        dielectric = layer.get("dielectric")
        if not isinstance(dielectric, dict):
            _fail("STACKUP_MATERIAL_UNKNOWN", identity[1])
        material = str(dielectric.get("material") or "").strip()
        if not material or material.casefold() in {"unknown", "tbd", "unspecified", "n/a"}:
            _fail("STACKUP_MATERIAL_UNKNOWN", identity[1])
        dk = dielectric.get("dielectric_constant_ppm")
        height = dielectric.get("height_nm")
        if not isinstance(dk, int) or dk <= 0 or not isinstance(height, int) or height <= 0:
            _fail("STACKUP_MATERIAL_PROPERTIES_INVALID", identity[1])
        loss = dielectric.get("loss_tangent_ppb")
        if not isinstance(loss, int) or loss < 0:
            _fail("STACKUP_MATERIAL_PROPERTIES_INVALID", f"{identity[1]} loss tangent")
        result.append({
            "index": layer.get("index"), "layer_id": identity[0], "name": identity[1],
            "role": layer.get("role"), "copper_thickness_nm": layer.get("copper_thickness_nm"),
            "dielectric": {
                "material": material, "dielectric_constant_ppm": dk,
                "loss_tangent_ppb": loss, "height_nm": height,
                "type": dielectric.get("type"), "is_stiffener": dielectric.get("is_stiffener"),
            },
        })
    return result


def _payload(carrier: dict[str, Any]) -> dict[str, Any]:
    expected_suffix = ".cvg" if carrier["kind"] == "ipc-2581" else ".tgz"
    payloads = [item for item in carrier.get("artifacts") or []
                if str(item.get("relative_path") or "").lower().endswith(expected_suffix)]
    if len(payloads) != 1:
        _fail("CARRIER_PAYLOAD_AMBIGUOUS", f"{carrier['kind']} has {len(payloads)} payloads")
    item = payloads[0]
    relative = str(item.get("relative_path") or "")
    root = PureWindowsPath(str(carrier.get("artifact_root") or ""))
    path = PureWindowsPath(str(item.get("path") or ""))
    try:
        if path.relative_to(root) != PureWindowsPath(relative):
            _fail("CARRIER_ARTIFACT_PATH_MISMATCH", relative)
    except ValueError:
        _fail("CARRIER_ARTIFACT_OUTSIDE_ROOT", str(path))
    size = item.get("bytes")
    if not isinstance(size, int) or size <= 0:
        _fail("CARRIER_PAYLOAD_EMPTY", relative)
    return {"path": str(path), "relative_path": relative, "bytes": size,
            "sha256": _require_hash(item.get("sha256"), f"carrier {relative}")}


def _strict_carriers(receipt: dict[str, Any], manifest: dict[str, Any], stack_hash: str) -> list[dict[str, Any]]:
    if receipt.get("schema") != "org.etch.si-pi-carrier-capture" or receipt.get("version") != VERSION:
        _fail("CARRIER_RECEIPT_SCHEMA_INVALID", "expected native M15 receipt")
    if receipt.get("status") != "captured" or receipt.get("production_documents_touched") is not False:
        _fail("CARRIER_RECEIPT_INVALID", "not a clean candidate capture")
    supplied = _require_hash(receipt.get("content_hash"), "carrier receipt")
    if supplied != qualified_hash(receipt):
        _fail("CARRIER_RECEIPT_HASH_MISMATCH", "content_hash")
    pcb = receipt.get("pcb") or {}
    bindings = {
        "native": (pcb.get("sha256"), manifest.get("native", {}).get("sha256")),
        "manifest": (pcb.get("manifest_hash"), manifest.get("content_hash")),
        "policy": (pcb.get("policy_hash"), manifest.get("policy_hash")),
        "stack": (pcb.get("layer_stack_hash"), stack_hash),
    }
    for name, (actual, expected) in bindings.items():
        if actual != expected:
            _fail("CARRIER_PCB_BINDING_MISMATCH", name)
    carriers = receipt.get("carriers")
    if not isinstance(carriers, list) or len(carriers) != 2:
        _fail("CARRIER_SET_INVALID", "exactly two carriers required")
    expected = {("ipc-2581", "primary"), ("odb++", "secondary")}
    actual = {(str(row.get("kind")), str(row.get("role"))) for row in carriers}
    if actual != expected:
        _fail("CARRIER_SET_INVALID", repr(actual))
    variants = {str(row.get("variant_name") or "") for row in carriers}
    if len(variants) != 1 or not next(iter(variants)):
        _fail("CARRIER_VARIANT_MISMATCH", repr(variants))
    result = []
    for carrier in sorted(carriers, key=lambda row: row["role"]):
        expected_generator = "IPC2581" if carrier["kind"] == "ipc-2581" else "ODB"
        expected_medium = "IPC-2581 Carrier" if carrier["kind"] == "ipc-2581" else "ODB++ Carrier"
        settings = carrier.get("settings") or {}
        if (settings.get("kind") != carrier["kind"] or settings.get("role") != carrier["role"]
                or settings.get("generator_name") != expected_generator
                or settings.get("output_medium") != expected_medium):
            _fail("CARRIER_SETTINGS_IDENTITY_MISMATCH", carrier["kind"])
        settings_hash = _require_hash(carrier.get("settings_hash"), "carrier settings")
        if settings_hash != qualified_hash(settings):
            _fail("CARRIER_SETTINGS_HASH_MISMATCH", carrier["kind"])
        run = carrier.get("native_run") or {}
        if (run.get("status") != "succeeded" or run.get("target_medium_restored") is not True
                or run.get("native_hash_before_run") != run.get("native_hash_after_run")):
            _fail("CARRIER_NATIVE_RUN_INVALID", carrier["kind"])
        result.append({
            "kind": carrier["kind"], "role": carrier["role"],
            "variant_name": carrier.get("variant_name"),
            "native_generator": settings.get("generator_name"),
            "output_medium": settings.get("output_medium"),
            "settings_hash": settings_hash, "payload": _payload(carrier),
        })
    return result


def _select(addresses: Any, kind: str, resources: dict[str, dict[str, Any]]) -> list[dict[str, Any]]:
    if not isinstance(addresses, list) or any(not isinstance(value, str) or not value for value in addresses):
        _fail("SELECTION_SET_INVALID", kind)
    if len(addresses) != len(set(addresses)):
        _fail("SELECTION_IDENTITY_DUPLICATE", kind)
    result = []
    for address in sorted(addresses):
        resource = resources.get(address)
        if resource is None:
            _fail("SELECTION_IDENTITY_UNKNOWN", address)
        if resource.get("resource_type") != kind:
            _fail("SELECTION_TYPE_MISMATCH", f"{address} is {resource.get('resource_type')}, expected {kind}")
        result.append({"address": address, "resource_hash": qualified_hash(resource), "spec": resource["spec"]})
    return result


def _validate_selections(selected: dict[str, list[dict[str, Any]]], resources: dict[str, dict[str, Any]]) -> None:
    for row in selected["xsignals"]:
        spec = row["spec"]
        net = resources.get(spec.get("net_address"))
        if net is None or net.get("resource_type") != "net":
            _fail("XSIGNAL_NET_UNRESOLVED", row["address"])
        endpoints = set(net.get("spec", {}).get("endpoint_addresses") or [])
        if spec.get("from_endpoint_address") not in endpoints or spec.get("to_endpoint_address") not in endpoints:
            _fail("XSIGNAL_ENDPOINT_UNRESOLVED", row["address"])
    for row in selected["net_classes"]:
        spec = row["spec"]
        if spec.get("class_kind") != "net":
            _fail("NET_CLASS_KIND_INVALID", row["address"])
        members = spec.get("member_addresses")
        if not isinstance(members, list) or not members:
            _fail("NET_CLASS_EMPTY", row["address"])
        for address in members:
            if resources.get(address, {}).get("resource_type") != "net":
                _fail("NET_CLASS_MEMBER_UNRESOLVED", f"{row['address']} -> {address}")
    for row in selected["impedance_profiles"]:
        spec = row["spec"]
        if not isinstance(spec.get("target_milliohms"), int) or spec["target_milliohms"] <= 0:
            _fail("IMPEDANCE_PROFILE_INVALID", row["address"])
        traces = spec.get("traces")
        if not isinstance(traces, list) or not traces:
            _fail("IMPEDANCE_PROFILE_INVALID", f"{row['address']} has no trace profiles")
        if any(not isinstance(trace.get("trace_width_nm"), int) or trace["trace_width_nm"] <= 0 for trace in traces):
            _fail("IMPEDANCE_PROFILE_INVALID", f"{row['address']} trace width")
    if not selected["xsignals"] and not selected["net_classes"]:
        _fail("NET_SELECTION_EMPTY", "select at least one xSignal or net class")
    if not selected["impedance_profiles"]:
        _fail("IMPEDANCE_SELECTION_EMPTY", "select at least one controlled-impedance profile")


def _ibis_references(registry: dict[str, Any], selected_ids: Any, registry_path: Path) -> list[dict[str, Any]]:
    if not isinstance(selected_ids, list) or any(not isinstance(value, str) or not value for value in selected_ids):
        _fail("IBIS_SELECTION_INVALID", "ibis_model_ids")
    if len(selected_ids) != len(set(selected_ids)):
        _fail("IBIS_IDENTITY_DUPLICATE", "ibis_model_ids")
    models = registry.get("models")
    if not isinstance(models, list):
        _fail("IBIS_REGISTRY_INVALID", "models")
    by_id: dict[str, dict[str, Any]] = {}
    for model in models:
        identity = str(model.get("id") or "")
        if not identity or identity in by_id:
            _fail("IBIS_IDENTITY_INVALID", identity or "empty")
        by_id[identity] = model
    result = []
    for identity in sorted(selected_ids):
        model = by_id.get(identity)
        if model is None:
            _fail("IBIS_IDENTITY_UNKNOWN", identity)
        relative = str(model.get("path") or "")
        if not relative:
            _fail("IBIS_PATH_INVALID", identity)
        path = Path(relative)
        resolved = path if path.is_absolute() else registry_path.parent / path
        if not resolved.is_file():
            _fail("IBIS_FILE_MISSING", relative)
        raw = resolved.read_bytes()
        digest = "sha256:" + hashlib.sha256(raw).hexdigest()
        if digest != _require_hash(model.get("sha256"), f"IBIS {identity}"):
            _fail("IBIS_HASH_MISMATCH", identity)
        if model.get("bytes") != len(raw):
            _fail("IBIS_SIZE_MISMATCH", identity)
        provenance = str(model.get("provenance") or "").strip()
        if not provenance:
            _fail("IBIS_PROVENANCE_MISSING", identity)
        result.append({"id": identity, "path": relative, "bytes": len(raw), "sha256": digest,
                       "provenance": provenance})
    return result


def build_manifest(carrier_receipt_path: str | Path, pcb_bundle: str | Path,
                   selection_path: str | Path, ibis_registry_path: str | Path) -> dict[str, Any]:
    bundle = Path(pcb_bundle)
    manifest_path = bundle / "manifest.json"
    verify_bundle(manifest_path, bundle)
    native = _load(manifest_path)
    if native.get("document_kind") != "pcbdoc":
        _fail("PCB_BUNDLE_KIND_INVALID", str(native.get("document_kind")))
    loss = _object(bundle, native["roots"]["loss"])
    if loss.get("complete") is not True or loss.get("blockers"):
        _fail("PCB_MIRROR_LOSS_BLOCKS_DATASET", repr(loss.get("blockers")))
    collections = read_collections(manifest_path, bundle)
    all_resources = {row["address"]: row for rows in collections.values() for row in rows}
    stack = all_resources.get("pcb/layer-stack/physical")
    if stack is None or stack.get("resource_type") != "layer-stack":
        _fail("STACKUP_MISSING", "pcb/layer-stack/physical")
    stack_hash = qualified_hash(stack)
    layers = _strict_stack(stack)

    selection = _load(selection_path)
    selection_hash = _verify_sealed(selection, SELECTION_SCHEMA, "SELECTION")
    expected_selection_fields = {"schema", "version", "pcb_manifest_hash", "xsignal_addresses",
                                 "net_class_addresses", "impedance_profile_addresses", "ibis_model_ids", "content_hash"}
    if set(selection) != expected_selection_fields:
        _fail("SELECTION_SET_INVALID", f"{len(set(selection) ^ expected_selection_fields)} field(s) missing or not allowed")
    if selection.get("pcb_manifest_hash") != native.get("content_hash"):
        _fail("SELECTION_PCB_BINDING_MISMATCH", "pcb_manifest_hash")
    selected = {
        "xsignals": _select(selection.get("xsignal_addresses"), "xsignal", all_resources),
        "net_classes": _select(selection.get("net_class_addresses"), "class", all_resources),
        "impedance_profiles": _select(selection.get("impedance_profile_addresses"), "impedance-profile", all_resources),
    }
    _validate_selections(selected, all_resources)

    registry_path = Path(ibis_registry_path)
    registry = _load(registry_path)
    registry_hash = _verify_sealed(registry, IBIS_REGISTRY_SCHEMA, "IBIS_REGISTRY")
    _check_registry_fields(registry)
    ibis = _ibis_references(registry, selection.get("ibis_model_ids"), registry_path)
    carrier_receipt = _load(carrier_receipt_path)
    carriers = _strict_carriers(carrier_receipt, native, stack_hash)

    result: dict[str, Any] = {
        "schema": MANIFEST_SCHEMA, "version": VERSION, "status": "ready",
        "board": {
            "document_id": native["document_id"], "native_sha256": native["native"]["sha256"],
            "pcb_manifest_hash": native["content_hash"], "policy_hash": native["policy_hash"],
            "provider_fingerprint": native["native"]["provider_fingerprint"],
        },
        "sources": {
            "carrier_receipt_hash": carrier_receipt["content_hash"],
            "carrier_provider_hash": carrier_receipt["provider_hash"],
            "selection_set_hash": selection_hash, "ibis_registry_hash": registry_hash,
        },
        "carriers": carriers,
        "stackup": {"address": stack["address"], "resource_hash": stack_hash,
                    "region_id": stack["spec"].get("region_id"), "layers": layers},
        "selections": selected,
        "ibis_references": ibis,
        "consumers": ["keysight-ads-sipro", "keysight-ads-pipro"],
        "authority": {
            "primary_import": "native opaque IPC-2581 carrier",
            "secondary_import": "native opaque ODB++ carrier",
            "metadata": "managed Altium PCB IR v2 resources and exact IBIS file references",
            "carrier_payloads_interpreted": False, "ibis_models_interpreted": False,
            "simulator_driven": False, "tool_neutral": True,
        },
    }
    result["content_hash"] = qualified_hash(result)
    return result


def write_manifest(path: str | Path, value: dict[str, Any]) -> None:
    target = Path(path)
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(value, ensure_ascii=False, sort_keys=True, indent=2) + "\n", encoding="utf-8")
