from __future__ import annotations

"""Complete schematic-document IR vocabulary and structural validation."""

from copy import deepcopy
import re
from typing import Any

from .desired_state import DESIRED_SCHEMA, VERSION, canonical_graph, validate_graph
from .desired_state import content_hash


SCHEMATIC_RESOURCE_TYPES = {
    "component", "pin", "wire", "junction", "net-label", "power-port", "port",
    "no-connect", "directive", "parameter-set", "compile-mask", "blanket",
    "sheet-symbol", "sheet-entry", "bus", "bus-entry", "harness",
    "harness-entry", "harness-connector", "harness-type",
    "text", "note", "line", "polyline", "rectangle", "rounded-rectangle",
    "arc", "ellipse", "polygon", "bezier", "image", "table", "callout",
    "hyperlink", "dimension", "graphic-symbol", "title-block",
    "probe", "pcb-directive", "implementation-list", "template", "parameter",
}
CONNECTIVITY_TYPES = {"component", "pin", "wire", "junction", "net-label", "power-port",
                      "port", "no-connect", "bus", "bus-entry", "harness",
                      "harness-entry", "sheet-symbol", "sheet-entry"}
GRAPHIC_TYPES = {"text", "note", "line", "polyline", "rectangle", "rounded-rectangle",
                 "arc", "ellipse", "polygon", "bezier", "image", "table", "callout",
                 "hyperlink", "dimension", "graphic-symbol", "title-block"}

REQUIRED_PROPERTIES = {
    "component": {"stable_id", "library_reference", "designator", "at_nm"},
    "pin": {"stable_id", "designator"}, "wire": {"stable_id", "vertices_nm"},
    "junction": {"stable_id", "at_nm"}, "net-label": {"stable_id", "text", "at_nm"},
    "power-port": {"stable_id", "name", "at_nm"}, "port": {"stable_id", "name", "at_nm"},
    "no-connect": {"stable_id", "at_nm"},
    "sheet-symbol": {"stable_id", "file_name", "at_nm"},
    "sheet-entry": {"stable_id", "name"}, "bus": {"stable_id", "vertices_nm"},
    "bus-entry": {"stable_id", "at_nm"}, "harness": {"stable_id", "vertices_nm"},
    "harness-entry": {"stable_id", "name"},
    "harness-connector": {"stable_id", "name", "at_nm"},
    "parameter": {"stable_id", "name", "value"},
}


def _point(value: Any) -> bool:
    return isinstance(value, list) and len(value) == 2 and all(
        isinstance(item, int) and not isinstance(item, bool) for item in value)


def validate_schematic(document: dict) -> dict:
    base = validate_graph(document, schemas={DESIRED_SCHEMA})
    errors = list(base["errors"])
    if document.get("document_kind") != "schdoc":
        errors.append({"path": "$.document_kind", "code": "schdoc-required"})
    resources = {item.get("address"): item for item in document.get("resources", [])
                 if isinstance(item, dict)}
    stable_ids: set[str] = set()
    for index, item in enumerate(document.get("resources", [])):
        if not isinstance(item, dict): continue
        path = f"$.resources[{index}]"; resource_type = item.get("type")
        if resource_type not in SCHEMATIC_RESOURCE_TYPES:
            errors.append({"path": path + ".type", "code": "unsupported-resource-type"})
        props = item.get("properties", {})
        for field in sorted(REQUIRED_PROPERTIES.get(resource_type, set()) - set(props)):
            errors.append({"path": path + ".properties." + field, "code": "required"})
        stable_id = props.get("stable_id")
        if not isinstance(stable_id, str) or not re.fullmatch(r"[A-Za-z0-9_.:-]{1,160}", stable_id):
            errors.append({"path": path + ".properties.stable_id", "code": "stable-id"})
        elif stable_id in stable_ids:
            errors.append({"path": path + ".properties.stable_id", "code": "duplicate-stable-id"})
        else: stable_ids.add(stable_id)
        if "at_nm" in props and not _point(props["at_nm"]):
            errors.append({"path": path + ".properties.at_nm", "code": "point"})
        if "rotation_udeg" in props and (not isinstance(props["rotation_udeg"], int) or
                                           props["rotation_udeg"] % 90_000_000):
            errors.append({"path": path + ".properties.rotation_udeg", "code": "orthogonal-rotation"})
        if resource_type in {"wire", "bus", "polyline", "polygon", "bezier"}:
            points = props.get("vertices_nm")
            minimum = 3 if resource_type == "polygon" else 2
            if not isinstance(points, list) or len(points) < minimum or not all(_point(v) for v in points):
                errors.append({"path": path + ".properties.vertices_nm", "code": "vertices"})
        if resource_type == "image":
            asset = props.get("asset")
            if not isinstance(asset, dict) or not isinstance(asset.get("sha256"), str):
                errors.append({"path": path + ".properties.asset", "code": "content-addressed-asset"})
        if resource_type in CONNECTIVITY_TYPES:
            connects = props.get("connects", [])
            if not isinstance(connects, list) or any(not isinstance(value, str) for value in connects):
                errors.append({"path": path + ".properties.connects", "code": "address-list"})
                connects = []
            for endpoint in connects:
                if endpoint not in resources:
                    errors.append({"path": path + ".properties.connects", "code": "unknown-endpoint",
                                   "value": endpoint})
        if resource_type == "component":
            if not isinstance(props.get("library_reference"), str):
                errors.append({"path": path + ".properties.library_reference", "code": "required"})
            if not isinstance(props.get("designator"), str):
                errors.append({"path": path + ".properties.designator", "code": "required"})
        if resource_type == "pin" and item.get("parent") and resources.get(item["parent"], {}).get("type") != "component":
            errors.append({"path": path + ".parent", "code": "pin-parent-component"})
        if resource_type in {"sheet-entry", "harness-entry"} and item.get("parent") is None:
            errors.append({"path": path + ".parent", "code": "parent-required"})
        if resource_type in GRAPHIC_TYPES and "style" not in props:
            errors.append({"path": path + ".properties.style", "code": "explicit-style-required"})
    return {**base, "valid": not errors, "errors": errors,
            "content_hash": canonical_graph(document)["content_hash"],
            "resource_types": sorted({item.get("type") for item in document.get("resources", [])
                                      if isinstance(item, dict)})}


def canonical_schematic(document: dict) -> dict:
    result = deepcopy(document)
    result.setdefault("schema", DESIRED_SCHEMA)
    result.setdefault("version", VERSION)
    result["document_kind"] = "schdoc"
    validation = validate_schematic(result)
    if not validation["valid"]: raise ValueError(f"invalid schematic IR: {validation['errors']}")
    return canonical_graph(result)


def connectivity_contract(document: dict) -> dict:
    validation = validate_schematic(document)
    if not validation["valid"]: raise ValueError(f"invalid schematic IR: {validation['errors']}")
    resources = {item["address"]: item for item in document["resources"]
                 if item["type"] in CONNECTIVITY_TYPES}
    adjacency = {address: set() for address in resources}
    for address, item in resources.items():
        for endpoint in item["properties"].get("connects", []):
            if endpoint in adjacency:
                adjacency[address].add(endpoint); adjacency[endpoint].add(address)
    visited = set(); nets = []
    for address in sorted(adjacency):
        if address in visited: continue
        pending = [address]; members = []
        while pending:
            current = pending.pop()
            if current in visited: continue
            visited.add(current); members.append(current)
            pending.extend(sorted(adjacency[current] - visited, reverse=True))
        if len(members) == 1 and not adjacency[members[0]]: continue
        names = sorted({str(resources[item]["properties"].get(key))
                        for item in members for key in ("name", "text", "net_name")
                        if resources[item]["properties"].get(key)})
        nets.append({"id": "net-" + content_hash(sorted(members)).split(":", 1)[1][:16],
                     "members": sorted(members), "names": names})
    contract = {"schema": "org.etch.connectivity-contract", "version": VERSION,
                "source_hash": content_hash(document), "nets": sorted(nets, key=lambda item: item["id"])}
    contract["content_hash"] = content_hash(contract)
    return contract


def verify_connectivity(document: dict, contract: dict) -> dict:
    actual = connectivity_contract(document)
    expected_nets = [{"members": item.get("members", []), "names": item.get("names", [])}
                     for item in contract.get("nets", [])]
    actual_nets = [{"members": item["members"], "names": item["names"]} for item in actual["nets"]]
    passed = expected_nets == actual_nets
    return {"schema": "org.etch.connectivity-verification", "version": VERSION,
            "passed": passed, "expected_hash": contract.get("content_hash"),
            "actual_hash": actual["content_hash"],
            "expected_net_count": len(expected_nets), "actual_net_count": len(actual_nets),
            "expected": expected_nets if not passed else None,
            "actual": actual_nets if not passed else None}


# Native apply is promoted resource family by family after AD26 save/reopen
# acceptance.  Read/plan support is intentionally broader than write support.
SCHEMATIC_CAPABILITIES = {name: ({"read"} if name in {
    "component", "pin", "wire", "junction", "net-label", "port", "power-port", "no-connect", "parameter"
} else set()) for name in SCHEMATIC_RESOURCE_TYPES}
