from __future__ import annotations

"""Schematic-level multi-board assembly, connector and harness IR."""

from copy import deepcopy
from pathlib import PurePosixPath
from pathlib import Path
import json
import re
from typing import Any

from .desired_state import DESIRED_SCHEMA, VERSION, canonical_graph, content_hash, validate_graph


RESOURCE_TYPES = {
    "assembly", "board-module", "board-interface", "module-port",
    "connector", "connector-pin", "direct-connection", "signal",
    "harness", "harness-end", "harness-contact", "conductor", "splice",
    "bundle", "shield", "termination", "differential-pair", "note", "parameter",
}
CONNECTIVITY_TYPES = {
    "module-port", "connector-pin", "direct-connection", "signal",
    "harness-contact", "conductor", "splice", "termination", "differential-pair",
}
ENDPOINT_TYPES = {"module-port", "connector-pin", "harness-contact", "splice", "termination"}
PIN_RE = re.compile(r"^[A-Za-z0-9_.:+/-]{1,80}$")
HASH_RE = re.compile(r"^sha256:[0-9a-f]{64}$")


def _refs(value: Any) -> list[str]:
    return value if isinstance(value, list) else []


def _safe_project_ref(value: Any) -> bool:
    if not isinstance(value, str) or not value: return False
    path = PurePosixPath(value)
    return not path.is_absolute() and ".." not in path.parts and path.suffix.casefold() == ".prjpcb"


def _safe_json_ref(value: Any) -> bool:
    if not isinstance(value, str) or not value: return False
    path = PurePosixPath(value)
    return not path.is_absolute() and ".." not in path.parts and path.suffix.casefold() == ".json"


def _error(errors: list[dict], path: str, code: str, message: str = "") -> None:
    item = {"path": path, "code": code}
    if message: item["message"] = message
    errors.append(item)


def validate_multiboard(document: dict) -> dict:
    base = validate_graph(document, schemas={DESIRED_SCHEMA})
    errors = list(base["errors"])
    if document.get("document_kind") != "mbsdoc":
        _error(errors, "$.document_kind", "mbsdoc-required")
    items = [item for item in document.get("resources", []) if isinstance(item, dict)]
    resources = {item.get("address"): item for item in items}
    stable_ids: set[str] = set()
    connector_pins: dict[str, list[dict]] = {}; harness_contacts: dict[str, list[dict]] = {}
    mating_owners: dict[str, list[str]] = {}
    contact_usage: dict[str, list[str]] = {}; mapped_board_pins: dict[str, list[str]] = {}
    designators_by_board: dict[str, list[str]] = {}

    for index, item in enumerate(items):
        path = f"$.resources[{index}]"; kind = item.get("type"); props = item.get("properties", {})
        if kind not in RESOURCE_TYPES: _error(errors, path + ".type", "unsupported-resource-type")
        stable_id = props.get("stable_id")
        if not isinstance(stable_id, str) or not re.fullmatch(r"[A-Za-z0-9_.:-]{1,160}", stable_id):
            _error(errors, path + ".properties.stable_id", "stable-id")
        elif stable_id in stable_ids: _error(errors, path + ".properties.stable_id", "duplicate-stable-id")
        else: stable_ids.add(stable_id)

        parent = item.get("parent"); parent_item = resources.get(parent)
        expected_parent = {
            "board-module": {"assembly"}, "board-interface": {"board-module"},
            "module-port": {"board-interface"}, "connector": {"board-module"},
            "connector-pin": {"connector"}, "harness": {"assembly"},
            "harness-end": {"harness"}, "harness-contact": {"harness-end"},
            "conductor": {"harness"}, "bundle": {"harness"}, "shield": {"harness"},
            "splice": {"harness"}, "termination": {"harness"},
        }.get(kind)
        if expected_parent and (not parent_item or parent_item.get("type") not in expected_parent):
            _error(errors, path + ".parent", "parent-type", f"{kind} requires {sorted(expected_parent)}")

        if kind == "assembly" and parent is not None:
            if not parent_item or parent_item.get("type") != "assembly":
                _error(errors, path + ".parent", "assembly-parent")
        elif kind == "board-module":
            project_ref = props.get("project_ref")
            if not _safe_project_ref(project_ref): _error(errors, path + ".properties.project_ref", "project-ref")
            if "project_sha256" in props and not HASH_RE.fullmatch(str(props["project_sha256"])):
                _error(errors, path + ".properties.project_sha256", "sha256")
            if not _safe_json_ref(props.get("connectivity_contract_ref")):
                _error(errors, path + ".properties.connectivity_contract_ref", "contract-ref")
            if not HASH_RE.fullmatch(str(props.get("connectivity_contract_sha256", ""))):
                _error(errors, path + ".properties.connectivity_contract_sha256", "sha256")
        elif kind == "module-port":
            for field in ("name", "schematic_endpoint"):
                if not isinstance(props.get(field), str) or not props[field]:
                    _error(errors, path + f".properties.{field}", "required")
        elif kind == "connector":
            for field in ("designator", "part_number"):
                if not isinstance(props.get(field), str) or not props[field]:
                    _error(errors, path + f".properties.{field}", "required")
            if props.get("gender", "unspecified") not in {"male", "female", "hermaphroditic", "unspecified"}:
                _error(errors, path + ".properties.gender", "connector-gender")
            if not isinstance(props.get("positions"), int) or props.get("positions", 0) < 1:
                _error(errors, path + ".properties.positions", "positive-integer")
            designators_by_board.setdefault(parent, []).append(str(props.get("designator")))
        elif kind == "connector-pin":
            pin = props.get("pin")
            if not isinstance(pin, str) or not PIN_RE.fullmatch(pin): _error(errors, path + ".properties.pin", "pin")
            connector_pins.setdefault(parent, []).append(item)
            if not props.get("signal") and props.get("no_connect") is not True:
                _error(errors, path + ".properties", "signal-or-no-connect")
            if not isinstance(props.get("schematic_endpoint"), str) or not props["schematic_endpoint"]:
                _error(errors, path + ".properties.schematic_endpoint", "required")
        elif kind == "harness":
            if not isinstance(props.get("part_number"), str) or not props["part_number"]:
                _error(errors, path + ".properties.part_number", "required")
        elif kind == "harness-end":
            mate = props.get("mates_with")
            if not isinstance(props.get("part_number"), str) or not props["part_number"]:
                _error(errors, path + ".properties.part_number", "required")
            if props.get("gender", "unspecified") not in {"male", "female", "hermaphroditic", "unspecified"}:
                _error(errors, path + ".properties.gender", "connector-gender")
            if not isinstance(props.get("positions"), int) or props.get("positions", 0) < 1:
                _error(errors, path + ".properties.positions", "positive-integer")
            if not isinstance(mate, str) or resources.get(mate, {}).get("type") != "connector":
                _error(errors, path + ".properties.mates_with", "connector-ref")
            else:
                mating_owners.setdefault(mate, []).append(item["address"])
                connector_props = resources[mate]["properties"]
                genders = {props.get("gender", "unspecified"), connector_props.get("gender", "unspecified")}
                if ("unspecified" not in genders and "hermaphroditic" not in genders and
                        genders != {"male", "female"}):
                    _error(errors, path + ".properties.gender", "incompatible-mate-gender")
                if (isinstance(props.get("positions"), int) and
                        props["positions"] != connector_props.get("positions")):
                    _error(errors, path + ".properties.positions", "mate-position-count")
                if props.get("keying") and connector_props.get("keying") and props["keying"] != connector_props["keying"]:
                    _error(errors, path + ".properties.keying", "mate-keying")
        elif kind == "harness-contact":
            contact = props.get("contact")
            if not isinstance(contact, str) or not PIN_RE.fullmatch(contact):
                _error(errors, path + ".properties.contact", "contact")
            mate_pin = props.get("mate_pin")
            if not isinstance(mate_pin, str) or resources.get(mate_pin, {}).get("type") != "connector-pin":
                _error(errors, path + ".properties.mate_pin", "connector-pin-ref")
            elif parent_item and resources[mate_pin].get("parent") != parent_item.get("properties", {}).get("mates_with"):
                _error(errors, path + ".properties.mate_pin", "wrong-mated-connector")
            else: mapped_board_pins.setdefault(str(mate_pin), []).append(item["address"])
            harness_contacts.setdefault(parent, []).append(item)
        elif kind in {"conductor", "direct-connection"}:
            endpoints = props.get("endpoints")
            if not isinstance(endpoints, list) or len(endpoints) != 2 or len(set(endpoints)) != 2:
                _error(errors, path + ".properties.endpoints", "two-distinct-endpoints")
            else:
                allowed = {"harness-contact", "splice", "termination"} if kind == "conductor" else {"connector-pin", "module-port"}
                for endpoint in endpoints:
                    if resources.get(endpoint, {}).get("type") not in allowed:
                        _error(errors, path + ".properties.endpoints", "endpoint-type", f"{kind}: {endpoint}")
                    if kind == "conductor" and resources.get(endpoint, {}).get("type") == "harness-contact":
                        contact_usage.setdefault(endpoint, []).append(item["address"])
                    if kind == "conductor" and resources.get(endpoint, {}).get("type") in {
                            "harness-contact", "splice", "termination"}:
                        endpoint_owner = resources[endpoint].get("parent")
                        if resources[endpoint].get("type") == "harness-contact":
                            endpoint_owner = resources.get(endpoint_owner, {}).get("parent")
                        if endpoint_owner != parent:
                            _error(errors, path + ".properties.endpoints", "cross-harness-endpoint", endpoint)
                    if kind == "direct-connection" and resources.get(endpoint, {}).get("type") == "connector-pin":
                        mapped_board_pins.setdefault(endpoint, []).append(item["address"])
                if kind == "conductor" and all(resources.get(endpoint, {}).get("type") == "harness-contact" for endpoint in endpoints):
                    parents = {resources[endpoint].get("parent") for endpoint in endpoints}
                    if len(parents) != 2: _error(errors, path + ".properties.endpoints", "same-harness-end")
                    endpoint_signals = {resources[resources[endpoint]["properties"]["mate_pin"]]["properties"].get("signal")
                                        for endpoint in endpoints if resources[endpoint]["properties"].get("mate_pin") in resources}
                    if len(endpoint_signals) > 1:
                        _error(errors, path + ".properties.endpoints", "signal-mismatch")
                    if props.get("signal") and endpoint_signals and props["signal"] not in endpoint_signals:
                        _error(errors, path + ".properties.signal", "signal-mismatch")
        elif kind == "differential-pair":
            members = props.get("members")
            if not isinstance(members, list) or len(members) != 2 or any(
                    resources.get(member, {}).get("type") != "conductor" for member in (members or [])):
                _error(errors, path + ".properties.members", "two-conductors")
            elif len({resources[member].get("parent") for member in members}) != 1:
                _error(errors, path + ".properties.members", "cross-harness-members")
        elif kind in {"bundle", "shield"}:
            members = props.get("members")
            if not isinstance(members, list) or not members or any(
                    resources.get(member, {}).get("type") != "conductor" for member in (members or [])):
                _error(errors, path + ".properties.members", "conductor-members")
            elif any(resources[member].get("parent") != parent for member in members):
                _error(errors, path + ".properties.members", "cross-harness-members")

        for ref in _refs(props.get("connects")):
            if ref not in resources: _error(errors, path + ".properties.connects", "unknown-endpoint", ref)

    for connector, pins in connector_pins.items():
        values = [item["properties"].get("pin") for item in pins]
        if len(values) != len(set(values)): _error(errors, f"$.resources[{connector}]", "duplicate-connector-pin")
        declared = resources.get(connector, {}).get("properties", {}).get("positions")
        if isinstance(declared, int) and len(pins) > declared:
            _error(errors, f"$.resources[{connector}]", "too-many-connector-pins")
        unmodeled = resources.get(connector, {}).get("properties", {}).get("unmodeled_pins", [])
        if not isinstance(unmodeled, list) or any(not isinstance(value, str) for value in unmodeled):
            _error(errors, f"$.resources[{connector}].properties.unmodeled_pins", "pin-list")
            unmodeled = []
        if len(set(values) | set(unmodeled)) != declared or set(values) & set(unmodeled):
            _error(errors, f"$.resources[{connector}]", "connector-position-coverage")
    for end, contacts in harness_contacts.items():
        values = [item["properties"].get("contact") for item in contacts]
        mate_pins = [item["properties"].get("mate_pin") for item in contacts]
        if len(values) != len(set(values)): _error(errors, f"$.resources[{end}]", "duplicate-harness-contact")
        if len(mate_pins) != len(set(mate_pins)): _error(errors, f"$.resources[{end}]", "duplicate-mate-pin")
        declared = resources.get(end, {}).get("properties", {}).get("positions")
        if isinstance(declared, int) and len(contacts) > declared:
            _error(errors, f"$.resources[{end}]", "too-many-harness-contacts")
        unused = resources.get(end, {}).get("properties", {}).get("unused_contacts", [])
        if not isinstance(unused, list) or any(not isinstance(value, str) for value in unused):
            _error(errors, f"$.resources[{end}].properties.unused_contacts", "contact-list")
            unused = []
        if len(set(values) | set(unused)) != declared or set(values) & set(unused):
            _error(errors, f"$.resources[{end}]", "harness-position-coverage")
    for board, designators in designators_by_board.items():
        if len(designators) != len(set(designators)):
            _error(errors, f"$.resources[{board}]", "duplicate-connector-designator")
    for connector, ends in mating_owners.items():
        if len(ends) > 1 and not resources[connector]["properties"].get("allow_multiple_mates", False):
            _error(errors, f"$.resources[{connector}]", "multiple-harness-mates")
    for address, item in resources.items():
        if item.get("type") == "connector" and item["properties"].get("required_mate", True) and address not in mating_owners:
            _error(errors, f"$.resources[{address}]", "unmated-required-connector")
        if item.get("type") == "connector-pin" and item["properties"].get("no_connect") is not True:
            users = mapped_board_pins.get(address, [])
            if len(users) != 1: _error(errors, f"$.resources[{address}]", "connector-pin-connection-count", str(users))
        if item.get("type") == "harness-contact" and item["properties"].get("no_connect") is not True:
            users = contact_usage.get(address, [])
            if len(users) != 1: _error(errors, f"$.resources[{address}]", "contact-conductor-count", str(users))

    return {**base, "valid": not errors, "errors": errors,
            "content_hash": canonical_graph(document)["content_hash"],
            "resource_types": sorted({item.get("type") for item in items}),
            "board_count": sum(item.get("type") == "board-module" for item in items),
            "connector_count": sum(item.get("type") == "connector" for item in items),
            "harness_count": sum(item.get("type") == "harness" for item in items)}


def canonical_multiboard(document: dict) -> dict:
    result = deepcopy(document); result.setdefault("schema", DESIRED_SCHEMA)
    result.setdefault("version", VERSION); result["document_kind"] = "mbsdoc"
    validation = validate_multiboard(result)
    if not validation["valid"]: raise ValueError(f"invalid multi-board IR: {validation['errors']}")
    return canonical_graph(result)


def validate_bundle(document: dict, bundle_root: Path) -> dict:
    result = validate_multiboard(document); errors = list(result["errors"])
    resources = {item["address"]: item for item in document.get("resources", [])}
    endpoint_sets: dict[str, set[str]] = {}
    contracts = []
    from .artifacts import sha256
    for address, item in resources.items():
        if item.get("type") != "board-module": continue
        props = item.get("properties", {})
        project_reference = props.get("project_ref")
        if _safe_project_ref(project_reference):
            project_path = (bundle_root / project_reference).resolve()
            try: project_path.relative_to(bundle_root.resolve())
            except ValueError:
                _error(errors, f"$.resources[{address}].properties.project_ref", "project-escape")
            else:
                if not project_path.is_file():
                    _error(errors, f"$.resources[{address}].properties.project_ref", "missing-project")
                elif props.get("project_sha256"):
                    actual_project_hash = "sha256:" + sha256(project_path)
                    if actual_project_hash != props["project_sha256"]:
                        _error(errors, f"$.resources[{address}].properties.project_sha256", "project-hash")
        reference = props.get("connectivity_contract_ref")
        if not _safe_json_ref(reference): continue
        path = (bundle_root / reference).resolve()
        try: path.relative_to(bundle_root.resolve())
        except ValueError:
            _error(errors, f"$.resources[{address}].properties.connectivity_contract_ref", "contract-escape"); continue
        if not path.is_file():
            _error(errors, f"$.resources[{address}].properties.connectivity_contract_ref", "missing-contract"); continue
        actual_hash = "sha256:" + sha256(path)
        if actual_hash != props.get("connectivity_contract_sha256"):
            _error(errors, f"$.resources[{address}].properties.connectivity_contract_sha256", "contract-hash")
        try: contract = json.loads(path.read_text(encoding="utf-8-sig"))
        except (OSError, json.JSONDecodeError) as exc:
            _error(errors, f"$.resources[{address}]", "invalid-contract-json", str(exc)); continue
        if contract.get("schema") != "org.etch.connectivity-contract":
            _error(errors, f"$.resources[{address}]", "child-contract-schema"); continue
        if contract.get("version") != VERSION:
            _error(errors, f"$.resources[{address}]", "child-contract-version"); continue
        if contract.get("content_hash") != content_hash(contract):
            _error(errors, f"$.resources[{address}]", "child-contract-content-hash"); continue
        if not isinstance(contract.get("nets"), list) or any(
                not isinstance(net, dict) or not isinstance(net.get("members"), list)
                for net in contract.get("nets", [])):
            _error(errors, f"$.resources[{address}]", "child-contract-nets"); continue
        endpoints = {str(member) for net in contract.get("nets", []) for member in net.get("members", [])}
        endpoint_sets[address] = endpoints
        contracts.append({"board": address, "path": str(path), "sha256": actual_hash,
                          "endpoint_count": len(endpoints)})
    for address, item in resources.items():
        if item.get("type") not in {"connector-pin", "module-port"}: continue
        owner = item.get("parent")
        while owner in resources and resources[owner].get("type") != "board-module":
            owner = resources[owner].get("parent")
        endpoint = item.get("properties", {}).get("schematic_endpoint")
        if owner not in endpoint_sets or endpoint not in endpoint_sets.get(owner, set()):
            _error(errors, f"$.resources[{address}].properties.schematic_endpoint",
                   "unknown-child-schematic-endpoint", str(endpoint))
    return {**result, "valid": not errors, "errors": errors, "contracts": contracts}


def connectivity_contract(document: dict) -> dict:
    validation = validate_multiboard(document)
    if not validation["valid"]: raise ValueError(f"invalid multi-board IR: {validation['errors']}")
    resources = {item["address"]: item for item in document["resources"]}
    nodes = {address for address, item in resources.items() if item["type"] in CONNECTIVITY_TYPES}
    adjacency = {address: set() for address in nodes}
    def edge(left: str, right: str) -> None:
        if left in adjacency and right in adjacency:
            adjacency[left].add(right); adjacency[right].add(left)
    for address in sorted(nodes):
        item = resources[address]; props = item["properties"]
        for endpoint in _refs(props.get("connects")): edge(address, endpoint)
        for endpoint in _refs(props.get("endpoints")): edge(address, endpoint)
        mate_pin = props.get("mate_pin")
        if isinstance(mate_pin, str): edge(address, mate_pin)
    visited = set(); circuits = []
    for address in sorted(nodes):
        if address in visited or not adjacency[address]: continue
        pending = [address]; members = []
        while pending:
            current = pending.pop()
            if current in visited: continue
            visited.add(current); members.append(current)
            pending.extend(sorted(adjacency[current] - visited, reverse=True))
        names = sorted({str(resources[member]["properties"].get(field))
                        for member in members for field in ("signal", "name", "net_name")
                        if resources[member]["properties"].get(field)})
        board_pins = sorted(member for member in members if resources[member]["type"] in {"connector-pin", "module-port"})
        circuits.append({"id": "circuit-" + content_hash(sorted(members)).split(":", 1)[1][:16],
                         "members": sorted(members), "board_endpoints": board_pins, "names": names})
    connectors = [{"address": item["address"], "board": item.get("parent"),
                   **{key: item["properties"].get(key) for key in ("designator", "part_number", "positions", "gender", "keying")}}
                  for item in document["resources"] if item["type"] == "connector"]
    harnesses = [{"address": item["address"], "assembly": item.get("parent"),
                  **{key: item["properties"].get(key) for key in ("designator", "part_number", "description")}}
                 for item in document["resources"] if item["type"] == "harness"]
    mates = []
    for item in document["resources"]:
        if item["type"] != "harness-end": continue
        contacts = [contact for contact in document["resources"]
                    if contact["type"] == "harness-contact" and contact.get("parent") == item["address"]]
        mates.append({"harness_end": item["address"], "harness": item.get("parent"),
                      "connector": item["properties"]["mates_with"],
                      "part_number": item["properties"]["part_number"],
                      "pin_map": sorted(({"contact": contact["properties"]["contact"],
                                           "connector_pin": contact["properties"]["mate_pin"]}
                                          for contact in contacts), key=lambda value: value["contact"])})
    pairs = [{"address": item["address"], "members": item["properties"]["members"],
              "name": item["properties"].get("name")}
             for item in document["resources"] if item["type"] == "differential-pair"]
    direct = [{"address": item["address"], "endpoints": item["properties"]["endpoints"],
               "name": item["properties"].get("name")}
              for item in document["resources"] if item["type"] == "direct-connection"]
    result = {"schema": "org.etch.multiboard-connectivity", "version": VERSION,
              "source_hash": content_hash(document),
              "circuits": sorted(circuits, key=lambda item: item["id"]),
              "connectors": sorted(connectors, key=lambda item: item["address"]),
              "harnesses": sorted(harnesses, key=lambda item: item["address"]),
              "mates": sorted(mates, key=lambda item: item["harness_end"]),
              "differential_pairs": sorted(pairs, key=lambda item: item["address"]),
              "direct_connections": sorted(direct, key=lambda item: item["address"])}
    result["content_hash"] = content_hash(result); return result


def verify_connectivity(document: dict, contract: dict) -> dict:
    actual = connectivity_contract(document)
    fields = ("circuits", "connectors", "harnesses", "mates", "differential_pairs", "direct_connections")
    differences = {field: {"expected": contract.get(field, []), "actual": actual[field]}
                   for field in fields if contract.get(field, []) != actual[field]}
    return {"schema": "org.etch.multiboard-connectivity-verification",
            "version": VERSION, "passed": not differences,
            "expected_hash": contract.get("content_hash"), "actual_hash": actual["content_hash"],
            "differences": differences}


CAPABILITIES = {name: set() for name in RESOURCE_TYPES}
