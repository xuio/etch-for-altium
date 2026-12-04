from __future__ import annotations

"""Deterministically materialize schematic views and child overlays from multi-board IR."""

from copy import deepcopy
from pathlib import Path
import csv
import io
import json
import re

from .artifacts import atomic_json, artifact_record
from .desired_state import DESIRED_SCHEMA, VERSION, canonical_graph, content_hash
from .multiboard_ir import connectivity_contract
from .schematic_ir import canonical_schematic


def _slug(value: object) -> str:
    result = re.sub(r"[^a-z0-9]+", "-", str(value).casefold()).strip("-")
    return result or "unnamed"


def _base(address: str, kind: str, properties: dict, *, parent: str | None = None,
          observe_geometry: bool = False) -> dict:
    item = {"address": address, "type": kind, "properties": properties,
            "ownership": {"mode": "managed"},
            "lifecycle": {"prevent_destroy": True,
                          "ignore_changes": (["at_nm", "vertices_nm"] if observe_geometry else [])}}
    if parent: item["parent"] = parent
    return item


def _board_owner(resources: dict[str, dict], address: str) -> str | None:
    current = address
    while current in resources:
        if resources[current]["type"] == "board-module": return current
        current = resources[current].get("parent")
    return None


def _restore_ignored(generated: list[dict], prior: dict | None) -> list[dict]:
    if not prior: return generated
    old = {item["address"]: item for item in prior.get("resources", [])}
    result = []
    for item in generated:
        previous = old.get(item["address"]); value = deepcopy(item)
        if previous:
            for key in value.get("lifecycle", {}).get("ignore_changes", []):
                if key in previous.get("properties", {}):
                    value["properties"][key] = deepcopy(previous["properties"][key])
        result.append(value)
    generated_addresses = {item["address"] for item in generated}
    for item in prior.get("resources", []):
        if item["address"] not in generated_addresses and item.get("ownership", {}).get("mode") in {"observe", "imported"}:
            result.append(deepcopy(item))
    return result


def materialize(document: dict, *, prior_assembly: dict | None = None) -> dict:
    resources = {item["address"]: item for item in document["resources"]}
    contract = connectivity_contract(document); assembly_resources = []; overlays: dict[str, list[dict]] = {}
    endpoint_to_entry: dict[str, str] = {}; connector_to_harness: dict[str, str] = {}
    boards = sorted((item for item in document["resources"] if item["type"] == "board-module"),
                    key=lambda item: item["address"])
    for board_index, board in enumerate(boards):
        board_key = _slug(board["address"]); sheet_address = f"sheet.{board_key}"
        assembly_resources.append(_base(sheet_address, "sheet-symbol", {
            "stable_id": "materialized:" + board["properties"]["stable_id"],
            "name": board["properties"].get("name", board["address"]),
            "file_name": board["properties"]["project_ref"],
            "at_nm": [board_index * 50_000_000, 0], "board_address": board["address"]},
            observe_geometry=True))
        overlay = []
        connectors = sorted((item for item in document["resources"]
                             if item["type"] == "connector" and item.get("parent") == board["address"]),
                            key=lambda item: item["address"])
        for connector_index, connector in enumerate(connectors):
            connector_key = _slug(connector["address"]); component_address = f"component.{connector_key}"
            overlay.append(_base(component_address, "component", {
                "stable_id": "materialized:" + connector["properties"]["stable_id"],
                "library_reference": connector["properties"]["part_number"],
                "designator": connector["properties"]["designator"],
                "at_nm": [0, connector_index * -15_000_000], "rotation_udeg": 0,
                "assembly_managed": True}, observe_geometry=True))
            harness_address = f"harness-connector.{connector_key}"
            connector_to_harness[connector["address"]] = harness_address
            assembly_resources.append(_base(harness_address, "harness-connector", {
                "stable_id": "materialized:" + connector["properties"]["stable_id"] + ":harness-view",
                "name": connector["properties"]["designator"],
                "part_number": connector["properties"]["part_number"],
                "at_nm": [board_index * 50_000_000 + 15_000_000, connector_index * -15_000_000],
                "board_address": board["address"]}, observe_geometry=True))
            pins = sorted((item for item in document["resources"] if item["type"] == "connector-pin"
                           and item.get("parent") == connector["address"]),
                          key=lambda item: item["properties"]["pin"])
            for pin_index, pin in enumerate(pins):
                pin_address = f"{component_address}.pin.{_slug(pin['properties']['pin'])}"
                overlay.append(_base(pin_address, "pin", {
                    "stable_id": "materialized:" + pin["properties"]["stable_id"],
                    "designator": pin["properties"]["pin"], "name": pin["properties"].get("signal", ""),
                    "schematic_endpoint": pin["properties"]["schematic_endpoint"],
                    "assembly_managed": True}, parent=component_address))
                entry = f"{harness_address}.entry.{_slug(pin['properties']['pin'])}"
                endpoint_to_entry[pin["address"]] = entry
                assembly_resources.append(_base(entry, "harness-entry", {
                    "stable_id": "materialized:" + pin["properties"]["stable_id"] + ":entry",
                    "name": pin["properties"].get("signal", pin["properties"]["pin"]),
                    "pin": pin["properties"]["pin"], "connects": []}, parent=harness_address))
        ports = sorted((item for item in document["resources"] if item["type"] == "module-port"
                        and _board_owner(resources, item["address"]) == board["address"]),
                       key=lambda item: item["address"])
        for port_index, port in enumerate(ports):
            overlay_address = f"port.{board_key}.{_slug(port['properties']['name'])}"
            overlay.append(_base(overlay_address, "port", {
                "stable_id": "materialized:" + port["properties"]["stable_id"],
                "name": port["properties"]["name"], "at_nm": [20_000_000, port_index * -5_000_000],
                "schematic_endpoint": port["properties"]["schematic_endpoint"],
                "assembly_managed": True}, observe_geometry=True))
            entry = f"{sheet_address}.entry.{_slug(port['properties']['name'])}"
            endpoint_to_entry[port["address"]] = entry
            assembly_resources.append(_base(entry, "sheet-entry", {
                "stable_id": "materialized:" + port["properties"]["stable_id"] + ":entry",
                "name": port["properties"]["name"], "connects": []}, parent=sheet_address))
        overlays[board["address"]] = overlay
    assembly_map = {item["address"]: item for item in assembly_resources}
    for circuit_index, circuit in enumerate(contract["circuits"]):
        entries = sorted(endpoint_to_entry[value] for value in circuit["board_endpoints"]
                         if value in endpoint_to_entry)
        if len(entries) < 2: continue
        has_conductor = any(resources.get(member, {}).get("type") == "conductor"
                            for member in circuit["members"])
        kind = "harness" if has_conductor else "wire"
        address = f"{kind}.circuit.{_slug(circuit['id'])}"
        path = [[index * 20_000_000, circuit_index * -5_000_000]
                for index in range(max(2, len(entries)))]
        assembly_resources.append(_base(address, kind, {
            "stable_id": "materialized:" + circuit["id"], "name": (circuit["names"][0]
                if circuit["names"] else circuit["id"]), "vertices_nm": path,
            "connects": entries, "source_circuit": circuit["id"],
            **({} if kind == "harness" else {"style": {"source": "materialized"}})},
            observe_geometry=True))
        for entry in entries: assembly_map[entry]["properties"].setdefault("connects", []).append(address)
    assembly_resources = _restore_ignored(assembly_resources, prior_assembly)
    assembly = canonical_schematic({"schema": DESIRED_SCHEMA, "version": VERSION,
        "document_kind": "schdoc", "resources": assembly_resources,
        "generated_from": {"multiboard_hash": content_hash(document),
                           "connectivity_hash": contract["content_hash"]}})
    overlay_docs = {board: canonical_schematic({"schema": DESIRED_SCHEMA, "version": VERSION,
        "document_kind": "schdoc", "resources": items,
        "overlay": {"mode": "ensure-external-endpoints", "board_address": board,
                    "multiboard_hash": content_hash(document)}}) for board, items in overlays.items()}
    return {"assembly": assembly, "board_overlays": overlay_docs, "connectivity": contract}


def harness_rows(document: dict) -> list[dict]:
    resources = {item["address"]: item for item in document["resources"]}; rows = []
    for conductor in sorted((item for item in document["resources"] if item["type"] == "conductor"),
                            key=lambda item: item["address"]):
        endpoints = conductor["properties"]["endpoints"]; contacts = [resources[value] for value in endpoints]
        pins = [resources[item["properties"]["mate_pin"]] for item in contacts]
        ends = [resources[item["parent"]] for item in contacts]
        rows.append({"harness": conductor["parent"], "conductor": conductor["address"],
            "signal": conductor["properties"].get("signal", ""),
            "from_end": ends[0]["properties"].get("name", ends[0]["address"]),
            "from_contact": contacts[0]["properties"]["contact"],
            "from_pin": pins[0]["properties"]["pin"],
            "to_end": ends[1]["properties"].get("name", ends[1]["address"]),
            "to_contact": contacts[1]["properties"]["contact"],
            "to_pin": pins[1]["properties"]["pin"],
            "color": conductor["properties"].get("color", ""),
            "gauge_awg": conductor["properties"].get("gauge_awg", "")})
    return rows


def write_materialization(*, document: dict, artifact_root: Path,
                          prior_assembly: dict | None = None) -> dict:
    if prior_assembly is not None:
        from .schematic_ir import validate_schematic
        validation = validate_schematic(prior_assembly)
        if not validation["valid"]:
            raise ValueError(f"invalid prior assembly: {validation['errors']}")
    result = materialize(document, prior_assembly=prior_assembly); artifact_root.mkdir(parents=True, exist_ok=True)
    assembly_path = artifact_root / "assembly.schdoc-ir.json"; atomic_json(assembly_path, result["assembly"])
    overlay_records = []
    for board, overlay in sorted(result["board_overlays"].items()):
        path = artifact_root / "board-overlays" / (_slug(board) + ".schdoc-ir.json")
        atomic_json(path, overlay); overlay_records.append({"board": board, **artifact_record(path, root=artifact_root)})
    rows = harness_rows(document); json_path = artifact_root / "harness-pinmap.json"
    atomic_json(json_path, {"schema": "org.etch.harness-pinmap", "version": VERSION,
                            "source_hash": content_hash(document), "rows": rows})
    csv_path = artifact_root / "harness-pinmap.csv"; buffer = io.StringIO()
    fields = ["harness", "conductor", "signal", "from_end", "from_contact", "from_pin",
              "to_end", "to_contact", "to_pin", "color", "gauge_awg"]
    writer = csv.DictWriter(buffer, fieldnames=fields, lineterminator="\n"); writer.writeheader(); writer.writerows(rows)
    csv_path.write_text(buffer.getvalue(), encoding="utf-8")
    return {"assembly": artifact_record(assembly_path, root=artifact_root),
            "board_overlays": overlay_records, "board_count": len(overlay_records),
            "harness_rows": len(rows), "harness_json": artifact_record(json_path, root=artifact_root),
            "harness_csv": artifact_record(csv_path, root=artifact_root),
            "assembly_content_hash": result["assembly"]["content_hash"]}
