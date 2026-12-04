from __future__ import annotations

from copy import deepcopy
import hashlib
import json
from pathlib import Path
from unittest.mock import Mock

import pytest

from etch_for_altium.design_merkle import VERSION as IR_VERSION, build_bundle, qualified_hash
from etch_for_altium.etch_cli import main as etch_main
from etch_for_altium.mcp_server import McpServer
from etch_for_altium.si_pi_dataset import build_manifest, seal


def _resource(address: str, kind: str, spec: dict) -> dict:
    return {"schema": "org.etch.pcb-resource", "version": IR_VERSION, "address": address,
            "resource_type": kind, "ownership": "observe", "spec": spec,
            "altium": {"object_kind": "test", "round_trip_required": True, "properties": {}}}


def _write(path: Path, value: dict) -> Path:
    path.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8")
    return path


def _fixture(tmp_path: Path) -> dict[str, Path]:
    stack = _resource("pcb/layer-stack/physical", "layer-stack", {"name": "physical-stack", "region_id": "physical", "layers": [
        {"index": 0, "layer_id": 1, "name": "Top Layer", "role": "signal", "copper_thickness_nm": 35_000,
         "dielectric": {"material": "FR-4", "dielectric_constant_ppm": 4_300_000,
                        "loss_tangent_ppb": 20_000_000, "height_nm": 180_000, "type": 0, "is_stiffener": False}},
        {"index": 1, "layer_id": 32, "name": "Bottom Layer", "role": "signal", "copper_thickness_nm": 35_000,
         "dielectric": {"material": "FR-4", "dielectric_constant_ppm": 4_300_000,
                        "loss_tangent_ppb": 20_000_000, "height_nm": 180_000, "type": 0, "is_stiffener": False}},
    ]})
    net1 = _resource("pcb/net/one", "net", {"net_name": "SIG", "endpoint_addresses": ["pcb/component/a/pad/1", "pcb/component/b/pad/1"]})
    net2 = _resource("pcb/net/two", "net", {"net_name": "CLK", "endpoint_addresses": ["pcb/component/a/pad/2", "pcb/component/b/pad/2"]})
    xsignal = _resource("pcb/xsignal/sig", "xsignal", {"name": "A-1 -> B-1", "net_address": net1["address"],
        "from_endpoint_address": net1["spec"]["endpoint_addresses"][0], "to_endpoint_address": net1["spec"]["endpoint_addresses"][1]})
    net_class = _resource("pcb/class/signals", "class", {"name": "SIGNALS", "class_kind": "net", "generated": False,
                                                               "member_addresses": [net1["address"], net2["address"]]})
    profile = _resource("pcb/impedance-profile/se50", "impedance-profile", {"name": "SE50", "display_name": "SE50",
        "kind": "single-ended", "target_milliohms": 50_000, "tolerance_ppm": 100_000, "coplanar": False,
        "traces": [{"signal_layer_id": 1, "signal_layer_name": "Top Layer", "reference_top_layer_id": 32,
                    "reference_top_layer_name": "Bottom Layer", "reference_bottom_layer_id": 32,
                    "reference_bottom_layer_name": "Bottom Layer", "trace_width_nm": 200_000,
                    "trace_min_width_nm": 180_000, "trace_max_width_nm": 220_000, "diff_pair_gap_nm": 0,
                    "diff_pair_min_gap_nm": 0, "diff_pair_max_gap_nm": 0, "etch_factor_ppm": 0, "use_solder_mask": True}]})
    bundle = tmp_path / "pcb"
    built = build_bundle({"document_kind": "pcbdoc", "document_id": "pcbdoc:test.PcbDoc",
        "native": {"path": "C:\\candidate\\test.PcbDoc", "sha256": "sha256:" + "1" * 64,
                   "provider_fingerprint": "sha256:" + "2" * 64},
        "policy_hash": "sha256:" + "3" * 64,
        "collections": {"layer-stacks": [stack], "nets": [net1, net2], "xsignals": [xsignal],
                        "classes": [net_class], "impedance-profiles": [profile]},
        "loss_report": {"schema": "org.etch.design-loss-report", "version": IR_VERSION, "complete": True,
                        "blockers": [], "reviewed_observe_only": []},
        "assets": {"schema": "org.etch.asset-index", "version": IR_VERSION, "assets": []}}, bundle)
    native = built["manifest"]
    settings1 = {"kind": "ipc-2581", "role": "primary", "output_medium": "IPC-2581 Carrier",
                 "view_name": "IPC-2581", "generator_name": "IPC2581", "document_path": "[PCB Document]",
                 "print_order": 1, "parameters": []}
    settings2 = {"kind": "odb++", "role": "secondary", "output_medium": "ODB++ Carrier",
                 "view_name": "Fabrication ODB", "generator_name": "ODB", "document_path": "[PCB Document]",
                 "print_order": 1, "parameters": []}
    carriers = []
    for kind, role, directory, filename, settings in (
        ("ipc-2581", "primary", "ipc-2581", "test.cvg", settings1),
        ("odb++", "secondary", "odbpp", "test.tgz", settings2),
    ):
        root = f"C:\\candidate\\artifacts\\{directory}"
        carriers.append({"kind": kind, "role": role, "variant_name": "Default", "settings": settings,
            "settings_hash": qualified_hash(settings), "artifact_root": root,
            "artifacts": [{"path": root + "\\" + filename, "relative_path": filename, "bytes": 10,
                           "last_write_utc": "2026-08-22T00:00:00Z", "sha256": "sha256:" + ("4" if role == "primary" else "5") * 64}],
            "native_run": {"status": "succeeded", "target_medium_restored": True,
                           "native_hash_before_run": "abc", "native_hash_after_run": "abc"}})
    receipt = seal({"schema": "org.etch.si-pi-carrier-capture", "version": "1.0.0", "status": "captured",
        "project": {"path": "C:\\candidate\\test.PrjPcb", "sha256": "sha256:" + "6" * 64},
        "pcb": {"path": native["native"]["path"], "sha256": native["native"]["sha256"], "manifest_path": "C:\\candidate\\pcb\\manifest.json",
                "manifest_hash": native["content_hash"], "policy_hash": native["policy_hash"],
                "layer_stack_address": stack["address"], "layer_stack_hash": qualified_hash(stack)},
        "outjob": {"path": "C:\\candidate\\Fabrication.OutJob", "sha256": "sha256:" + "7" * 64},
        "provider_hash": "sha256:" + "8" * 64, "carriers": carriers,
        "opaque_payload_policy": "capture-and-hash-only", "production_documents_touched": False, "authority": "native"})
    receipt_path = _write(tmp_path / "carrier.json", receipt)
    selection = seal({"schema": "org.etch.si-pi-selection-set", "version": "1.0.0",
        "pcb_manifest_hash": native["content_hash"], "xsignal_addresses": [xsignal["address"]],
        "net_class_addresses": [net_class["address"]], "impedance_profile_addresses": [profile["address"]],
        "ibis_model_ids": ["controller"]})
    selection_path = _write(tmp_path / "selection.json", selection)
    ibis_raw = b"[IBIS Ver] 4.2\n"
    (tmp_path / "controller.ibs").write_bytes(ibis_raw)
    registry = seal({"schema": "org.etch.ibis-reference-registry", "version": "1.0.0", "models": [{
        "id": "controller", "path": "controller.ibs", "bytes": len(ibis_raw),
        "sha256": "sha256:" + hashlib.sha256(ibis_raw).hexdigest(), "provenance": "vendor fixture"}]})
    registry_path = _write(tmp_path / "ibis.json", registry)
    return {"bundle": bundle, "receipt": receipt_path, "selection": selection_path, "registry": registry_path}


def test_manifest_binds_native_carriers_stackup_selections_and_ibis_deterministically(tmp_path):
    paths = _fixture(tmp_path)
    first = build_manifest(paths["receipt"], paths["bundle"], paths["selection"], paths["registry"])
    second = build_manifest(paths["receipt"], paths["bundle"], paths["selection"], paths["registry"])
    assert first == second
    assert first["content_hash"] == qualified_hash(first)
    assert [(row["kind"], row["role"]) for row in first["carriers"]] == [("ipc-2581", "primary"), ("odb++", "secondary")]
    assert len(first["stackup"]["layers"]) == 2
    assert len(first["selections"]["xsignals"]) == 1
    assert len(first["selections"]["net_classes"]) == 1
    assert len(first["selections"]["impedance_profiles"]) == 1
    assert first["ibis_references"][0]["id"] == "controller"
    assert first["authority"]["simulator_driven"] is False


@pytest.mark.parametrize("mutation,code", [
    ("unknown_selection", "SELECTION_IDENTITY_UNKNOWN"),
    ("unknown_material", "STACKUP_MATERIAL_UNKNOWN"),
    ("unknown_ibis", "IBIS_IDENTITY_UNKNOWN"),
    ("missing_ibis", "IBIS_FILE_MISSING"),
    ("ibis_hash", "IBIS_HASH_MISMATCH"),
    ("carrier_binding", "CARRIER_PCB_BINDING_MISMATCH"),
])
def test_manifest_fails_closed_on_unknown_or_stale_identity(tmp_path, mutation, code):
    paths = _fixture(tmp_path)
    if mutation == "unknown_selection":
        value = json.loads(paths["selection"].read_text()); value["xsignal_addresses"] = ["pcb/xsignal/missing"]
        _write(paths["selection"], seal(value))
    elif mutation == "unknown_material":
        # Build a second valid bundle whose exact physical stack has an explicitly unknown material.
        from etch_for_altium.design_merkle import read_collections
        native = json.loads((paths["bundle"] / "manifest.json").read_text())
        collections = read_collections(paths["bundle"] / "manifest.json", paths["bundle"])
        collections["layer-stacks"][0]["spec"]["layers"][0]["dielectric"]["material"] = "UNKNOWN"
        changed = tmp_path / "unknown-pcb"
        built = build_bundle({"document_kind": "pcbdoc", "document_id": native["document_id"], "native": native["native"],
            "policy_hash": native["policy_hash"], "collections": collections,
            "loss_report": {"schema": "org.etch.design-loss-report", "version": IR_VERSION, "complete": True, "blockers": [], "reviewed_observe_only": []},
            "assets": {"schema": "org.etch.asset-index", "version": IR_VERSION, "assets": []}}, changed)
        paths["bundle"] = changed
        selection = json.loads(paths["selection"].read_text()); selection["pcb_manifest_hash"] = built["manifest"]["content_hash"]
        _write(paths["selection"], seal(selection))
        receipt = json.loads(paths["receipt"].read_text()); receipt["pcb"]["manifest_hash"] = built["manifest"]["content_hash"]
        receipt["pcb"]["layer_stack_hash"] = qualified_hash(collections["layer-stacks"][0])
        _write(paths["receipt"], seal(receipt))
    elif mutation == "unknown_ibis":
        value = json.loads(paths["selection"].read_text()); value["ibis_model_ids"] = ["missing"]
        _write(paths["selection"], seal(value))
    elif mutation == "missing_ibis":
        (tmp_path / "controller.ibs").unlink()
    elif mutation == "ibis_hash":
        value = json.loads(paths["registry"].read_text()); value["models"][0]["sha256"] = "sha256:" + "0" * 64
        _write(paths["registry"], seal(value))
    else:
        value = json.loads(paths["receipt"].read_text()); value["pcb"]["sha256"] = "sha256:" + "0" * 64
        _write(paths["receipt"], seal(value))
    with pytest.raises(ValueError, match=code):
        build_manifest(paths["receipt"], paths["bundle"], paths["selection"], paths["registry"])


def test_cli_and_mcp_use_the_same_altium_free_manifest_path(tmp_path):
    paths = _fixture(tmp_path)
    cli_out, mcp_out = tmp_path / "cli.json", tmp_path / "mcp.json"
    assert etch_main(["ops", "si-pi-manifest", "--carrier-receipt", str(paths["receipt"]),
        "--pcb-bundle", str(paths["bundle"]), "--selection", str(paths["selection"]),
        "--ibis-registry", str(paths["registry"]), "--output", str(cli_out)]) == 0
    response = McpServer(Mock(), profile="all").handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {
        "name": "etch_si_pi_manifest", "arguments": {"carrier_receipt_path": str(paths["receipt"]),
        "pcb_bundle_path": str(paths["bundle"]), "selection_path": str(paths["selection"]),
        "ibis_registry_path": str(paths["registry"]), "output_path": str(mcp_out)}}})
    assert "result" in response, response
    assert json.loads(response["result"]["content"][0]["text"]) == json.loads(cli_out.read_text())
    assert cli_out.read_bytes() == mcp_out.read_bytes()
