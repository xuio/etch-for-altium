from __future__ import annotations

"""Independent Python cross-check of native PcbDoc snapshot projection."""

from collections import defaultdict
from copy import deepcopy
import hashlib
from decimal import Decimal
import json
import math
from typing import Any, Callable, Iterable
from urllib.parse import quote

from .design_merkle import VERSION, qualified_hash


SNAPSHOT_SCHEMA = "org.etch.pcb-native-snapshot"
DEFAULT_POLICY_HASH = qualified_hash({
    "policy": "org.etch.pcb-observe-v1", "route_geometry": "observe",
    "component_xy": "observe", "rooms": "first-class-native-confinement-state",
    "mechanical_layers": "explicit-profile",
})
PROVIDER_FINGERPRINT = qualified_hash({
    "codec": "org.etch.pcb-mirror-codec", "version": "2.7.2",
    "route_geometry": "observe-only-by-net; footprint-owned-segments-tagged-with-component-key", "component_xy": "observe-only",
    "identity": "mint-on-first-observation-correlate-from-prior",
    "layer_stack": "nanometres-and-plane-net-addresses",
    "native_classes": "explicit-net-component-differential-pair-managed-generated-observed; etch-unique-id-retains-address-across-name-change",
    "typed_rules": "supported-durable-native-constraints-exact",
    "via_profiles": "internal-pad-via-library-exact",
    "impedance_profiles": "master-stack-intent-exact-calculated-observed",
    "xsignals": "native-from-to-endpoint-intent; routed-and-tuning-geometry-observed",
    "rooms": "native-confinement-rule-identity-exact-storage-shape-layer-lock-membership-and-bound-rules; etch-unique-id-retains-address-across-name-change",
    "polygons": "native-outline-net-layer-settings-intent; poured-copper-derived",
    "document_resources": "typed-document-options-visible-layer-set-standard-and-user-grids-guides-and-layer-sets",
    "keepouts": "typed-track-arc-fill-region; keepout-layer-and-is-keepout; placement-and-routing-class; footprint-owned-tagged-with-component-key",
    "dimensions": "typed-native-dimension-kind-layer-references-text-and-arrow-style; provider-owned-union-index; footprint-owned-tagged-with-component-key",
    "polygon_manager": "document-scoped-canonical-pour-order-and-shelved-state; native-repour-derived",
    "free_primitives": "board-text-fill-region-not-component-polygon-dimension-or-coordinate-owned; provider-owned-union-index; net-observed",
    "layer_sets": "named-layer-ids-and-active-flag; no-per-set-active-layer-id",
    "duplicate_addresses": "provider-owned-rows-claim-first; then-canonical-order",
})
DURABLE_RULE_FIELDS = {
    "eRule_MaxMinWidth": {"min_nm", "preferred_nm", "max_nm", "impedance_driven", "min_ohm", "preferred_ohm", "max_ohm", "check_connected_copper"},
    "eRule_DifferentialPairsRouting": {"min_width_nm", "preferred_width_nm", "max_width_nm", "min_gap_nm", "preferred_gap_nm", "max_gap_nm", "max_uncoupled_nm", "impedance_driven"},
    "eRule_Clearance": {"gap_nm"}, "eRule_ParallelSegment": {"gap_nm", "limit_nm"},
    "eRule_MaxMinLength": {"min_nm", "max_nm"}, "eRule_MatchedLengths": {"tolerance_nm"},
    "eRule_DaisyChainStubLength": {"limit_nm"}, "eRule_ShortCircuit": {"allowed"}, "eRule_ViasUnderSMD": {"allowed"},
    "eRule_PolygonConnectStyle": {"connect_style", "relief_width_nm", "relief_entries", "relief_angle", "air_gap_nm"},
    "eRule_ComponentClearance": {"gap_nm", "vertical_gap_nm", "horizontal_gap_nm", "collision_mode", "check_component_boundary", "do_not_check_without_3d_body", "show_distances"},
    "eRule_MaxMinImpedance": {"minimum_ohm", "maximum_ohm"}, "eRule_MaxMinHoleSize": {"min_nm", "max_nm"},
    "eRule_SMDToCorner": {"distance_nm"}, "eRule_SMDToPlane": {"distance_nm"},
    "eRule_MaxMinHeight": {"min_nm", "max_nm", "preferred_nm"},
    "eRule_TestPointStyle": {"under_components", "min_size_nm", "max_size_nm", "preferred_size_nm", "min_hole_nm", "max_hole_nm", "preferred_hole_nm", "use_grid", "grid_nm", "grid_tolerance_nm", "min_spacing_nm", "component_clearance_nm", "board_edge_clearance_nm"},
    "eRule_AssyTestPointStyle": {"under_components", "min_size_nm", "max_size_nm", "preferred_size_nm", "min_hole_nm", "max_hole_nm", "preferred_hole_nm", "use_grid", "grid_nm", "grid_tolerance_nm", "min_spacing_nm", "component_clearance_nm"},
    "eRule_TestPointUsage": {"valid", "allow_multiple_on_net"}, "eRule_AssyTestPointUsage": {"valid", "allow_multiple_on_net"},
}


def _legacy_internal_plane(layer: dict[str, Any]) -> bool:
    """Internal plane test for a pre-M7 snapshot layer: the Altium member name (``layer_kind``) wins; the number
    range 39..54 (the TV6_Layer numbering those snapshots were written under) is used only without a name."""
    kind = layer.get("layer_kind")
    if isinstance(kind, str):
        return kind.startswith("eV6_InternalPlane")
    return 39 <= int(layer.get("layer_id") or 0) <= 54


def _mint(prefix: str, seed: str) -> str:
    return prefix + hashlib.sha256(seed.encode()).hexdigest()[:20]


def _member_kind(cls: dict) -> str:
    value = cls.get("native_member_kind")
    return "" if value is None else json.dumps(value)


def _escape(value: str) -> str:
    return quote(value, safe="-_.~").replace("%", "~").lower()


def _endpoint_key(values: Iterable[str]) -> str:
    return "\n".join(sorted(values))


_SEED_SHORT_ESCAPES = {"\\": "\\\\", "\n": "\\n", "\r": "\\r", "\t": "\\t", "\b": "\\b", "\f": "\\f"}
_SEED_ESCAPED_ASCII = frozenset("\"&'+<>\\`")


def _seed_string(text: str) -> str:
    """One JSON string exactly as the System.Text.Json default encoder writes it (see _canonical_seed)."""
    out = ['"']
    for char in text:
        code = ord(char)
        if 0x20 <= code <= 0x7E and char not in _SEED_ESCAPED_ASCII:
            out.append(char)
        elif char in _SEED_SHORT_ESCAPES:
            out.append(_SEED_SHORT_ESCAPES[char])
        elif code > 0xFFFF:
            code -= 0x10000
            out.append(f"\\u{0xD800 + (code >> 10):04X}\\u{0xDC00 + (code & 0x3FF):04X}")
        else:
            out.append(f"\\u{code:04X}")
    out.append('"')
    return "".join(out)


def _seed_number(value: float) -> str:
    """A float exactly as .NET writes a double (shortest round-trip digits, like Python repr): fixed notation unless the
    decimal point lies more than max(digit count, 17) places right of the first digit or 4+ places left of it, then
    d[.ddd]E+NN / E-NN (at least two exponent digits); integral values without ".0"; negative zero as "-0".
    C# twin: live in-memory doubles and PcbMirrorCodec.WriteSeed for parsed snapshot numbers."""
    if not math.isfinite(value):
        return json.dumps(value)
    if value == 0:
        return "-0" if math.copysign(1.0, value) < 0 else "0"
    sign, digit_tuple, exponent = Decimal(repr(value)).normalize().as_tuple()
    digits = "".join(map(str, digit_tuple))
    scale = exponent + len(digits)
    if scale > max(len(digits), 17) or scale < -3:
        power = scale - 1
        body = digits[0] + ("." + digits[1:] if len(digits) > 1 else "") + f"E{'+' if power >= 0 else '-'}{abs(power):02d}"
    elif scale <= 0:
        body = "0." + "0" * -scale + digits
    elif scale >= len(digits):
        body = digits + "0" * (scale - len(digits))
    else:
        body = digits[:scale] + "." + digits[scale:]
    return ("-" if sign else "") + body


def _canonical_seed(value: Any) -> str:
    """The one seed rule for every row-hash mint and canonical row order (C# twin PcbMirrorCodec.CanonicalSeed).

    Compact JSON in insertion key order (keys NOT sorted); strings escaped like the System.Text.Json default encoder:
    printable ASCII kept except " & ' + < > \\ and backtick; \\n \\r \\t \\b \\f and \\\\ as short escapes; everything
    else (quote, DEL, other controls, all non-ASCII, non-BMP as a surrogate pair) as an uppercase \\uXXXX escape.
    Floats as .NET writes a double (_seed_number); other non-string scalars by json.dumps as before. Plain printable-ASCII rows give the same seed as the old
    ensure_ascii=False rule, so their addresses do not move.
    """
    if isinstance(value, str):
        return _seed_string(value)
    if isinstance(value, dict):
        return "{" + ",".join(f"{_seed_string(str(key))}:{_canonical_seed(item)}" for key, item in value.items()) + "}"
    if isinstance(value, (list, tuple)):
        return "[" + ",".join(_canonical_seed(item) for item in value) + "]"
    if isinstance(value, float):
        return _seed_number(value)
    return json.dumps(value)


def _rule_seed(rule: dict) -> str:
    """Rule mint seed as the plugin builds it (C# twin: native_kind JSON text, "" when absent, then ":" and the name)."""
    kind = rule.get("native_kind")
    return ("" if kind is None else _canonical_seed(kind)) + ":" + (rule.get("name") or "")


#: Correlation-key prefix of a component linked only by its source designator (H165: reviewed, not identity; OWN-2).
#: Twin: PcbMirrorCodec.DesignatorOnlyKeyPrefix.
DESIGNATOR_ONLY_KEY_PREFIX = "designator:"


def _component_key(component: dict[str, Any]) -> str:
    """Source correlation key; a board-only component (no schematic link at all) is keyed by its native board UniqueID,
    else its designator (SL1KEY1). Empty = no key can be made (loss). Twin: PcbMirrorCodec.ComponentKey."""
    key = component.get("correlation_key") or ""
    if key or any(component.get(f) for f in ("source_unique_id", "source_hierarchical_path", "source_designator")):
        return key
    if component.get("unique_id"):
        return "board-only:uid:" + component["unique_id"]
    return "board-only:designator:" + component["designator"] if component.get("designator") else ""


def _unkeyed_component_review(component: dict[str, Any]) -> str:
    """Names a component that has no schematic link, board UniqueID or designator. Twin: PcbMirrorCodec.UnkeyedComponentReview."""
    at = component.get("at_nm") or [0, 0]
    return (f"Component without schematic link, board UniqueID or designator (at x={int(at[0])} y={int(at[1])} nm, "
            f"side {component.get('side') or ''}, comment '{component.get('comment') or ''}') is observe-only, "
            "with the pads, keepouts and dimensions it owns.")


def _distinct_addresses(rows: list[dict], address_of: Callable[[dict], tuple[str, bool]],
                        mint_prefix: str) -> list[tuple[str, bool, int]]:
    """Shared address rule for families whose address can be a row hash (C# twin PcbMirrorCodec.DistinctAddresses).

    Index-aligned with rows. Provider-owned rows are visited first, then the rest, each group in canonical order; the
    first keeps its address, every later row that
    repeats a taken address gets mint_prefix + hash(row + "\\n#" + occurrence) and is never provider-owned. Identical rows
    are interchangeable, so a re-pull in any input order gives the same addresses.
    """
    result: list[tuple[str, bool, int]] = [("", False, 0)] * len(rows)
    used: set[str] = set()
    claimed = [address_of(row) for row in rows]
    # Provider-owned rows claim their recorded address first, so an unowned identical twin never takes it.
    for index in sorted(range(len(rows)), key=lambda i: (0 if claimed[i][1] else 1, _canonical_seed(rows[i]))):
        address, owned = claimed[index]
        occurrence = 1
        if address in used:
            seed = _canonical_seed(rows[index])
            while address in used:
                occurrence += 1
                address = _mint(mint_prefix, f"{seed}\n#{occurrence}")
            owned = False
        used.add(address)
        result[index] = (address, owned, occurrence)
    return result


def _references_room(scope: str | None, name: str) -> bool:
    return bool(scope) and f"inroom('{name}')".lower() in scope.lower()


def _keepout_ownership_index(address: str) -> int:
    if address.startswith("pcb/keepout/u-"):
        try:
            encoded = int(address.removeprefix("pcb/keepout/u-"), 16)
            if encoded & 0x7fff0000 == 0x6B4F0000:
                return encoded
        except ValueError:
            pass
    item = int.from_bytes(hashlib.sha256(("pcb-keepout-item:" + address).encode()).digest()[:2], "little") or 1
    return 0x6B4F0000 | item


def _dimension_ownership_index(address: str) -> int:
    if address.startswith("pcb/dimension/u-"):
        try:
            encoded = int(address.removeprefix("pcb/dimension/u-"), 16)
            if encoded & 0x7fff0000 == 0x644D0000:
                return encoded
        except ValueError:
            pass
    item = int.from_bytes(hashlib.sha256(("pcb-dimension-item:" + address).encode()).digest()[:2], "little") or 1
    return 0x644D0000 | item


# Free board text, fill and region (C04): one provider UnionIndex namespace per family (the C# twin
# PcbMirrorCodec.FreePrimitiveOwnershipIndex agrees). "TX", "FL", "RG" in the high word.
FREE_PRIMITIVE_NAMESPACES = {"text": 0x54580000, "fill": 0x464C0000, "region": 0x52470000}
FREE_PRIMITIVE_MINTS = {"text": "t-", "fill": "f-", "region": "r-"}


def _free_primitive_ownership_index(family: str, address: str) -> int:
    namespace = FREE_PRIMITIVE_NAMESPACES[family]
    derived = f"pcb/{family}/u-"
    if address.startswith(derived):
        try:
            encoded = int(address.removeprefix(derived), 16)
            if encoded & 0x7fff0000 == namespace:
                return encoded
        except ValueError:
            pass
    item = int.from_bytes(hashlib.sha256((f"pcb-{family}-item:" + address).encode()).digest()[:2], "little") or 1
    return namespace | item


def _resource(address: str, kind: str, spec: dict[str, Any], object_kind: str, properties: dict[str, Any]) -> dict[str, Any]:
    return {
        "schema": "org.etch.pcb-resource", "version": VERSION, "address": address,
        "resource_type": kind, "ownership": "observe", "spec": spec,
        "altium": {"object_kind": object_kind, "round_trip_required": True, "properties": properties},
    }


def project(snapshot: dict[str, Any], prior_collections: dict[str, list[dict[str, Any]]] | None = None,
            policy_hash: str = DEFAULT_POLICY_HASH) -> dict[str, Any]:
    if snapshot.get("schema") != SNAPSHOT_SCHEMA or snapshot.get("version") != VERSION:
        raise ValueError("unsupported PcbDoc native snapshot")
    prior = {r["address"]: r for rows in (prior_collections or {}).values() for r in rows}

    def prior_index(kind: str, key):
        grouped: dict[str, list[str]] = defaultdict(list)
        for resource in prior.values():
            if resource.get("resource_type") == kind and (value := key(resource)):
                grouped[value].append(resource["address"])
        return {key: values[0] for key, values in grouped.items() if len(values) == 1}

    prior_component = prior_index("component", lambda r: r.get("spec", {}).get("source_link", {}).get("correlation_key"))
    prior_polygon = prior_index("polygon", lambda r: r.get("spec", {}).get("name"))
    prior_keepout = prior_index("keepout", lambda r: r.get("altium", {}).get("properties", {}).get("native_unique_id"))
    prior_class = prior_index("class", lambda r: r.get("altium", {}).get("properties", {}).get("native_unique_id"))
    prior_room = prior_index("room", lambda r: r.get("altium", {}).get("properties", {}).get("native_unique_id"))
    prior_keepout_ownership_groups: dict[int, list[str]] = defaultdict(list)
    for resource in prior.values():
        if resource.get("resource_type") == "keepout":
            prior_keepout_ownership_groups[_keepout_ownership_index(resource["address"])].append(resource["address"])
    prior_keepout_ownership = {key: values[0] for key, values in prior_keepout_ownership_groups.items()
                               if len(values) == 1}
    prior_dimension = prior_index("dimension", lambda r: r.get("altium", {}).get("properties", {}).get("native_unique_id"))
    prior_dimension_groups: dict[int, list[str]] = defaultdict(list)
    for resource in prior.values():
        if resource.get("resource_type") == "dimension":
            prior_dimension_groups[_dimension_ownership_index(resource["address"])].append(resource["address"])
    prior_dimension_ownership = {key: values[0] for key, values in prior_dimension_groups.items() if len(values) == 1}
    prior_free: dict[str, dict[str, str]] = {}
    prior_free_ownership: dict[str, dict[int, str]] = {}
    for family in FREE_PRIMITIVE_NAMESPACES:
        prior_free[family] = prior_index(family, lambda r: r.get("altium", {}).get("properties", {}).get("native_unique_id"))
        groups: dict[int, list[str]] = defaultdict(list)
        for resource in prior.values():
            if resource.get("resource_type") == family:
                groups[_free_primitive_ownership_index(family, resource["address"])].append(resource["address"])
        prior_free_ownership[family] = {key: values[0] for key, values in groups.items() if len(values) == 1}
    prior_net_groups: dict[str, list[str]] = defaultdict(list)
    for resource in prior.values():
        if resource.get("resource_type") == "net" and (key := _endpoint_key(resource.get("spec", {}).get("endpoint_addresses", []))):
            prior_net_groups[key].append(resource["address"])
    prior_net = {key: values[0] for key, values in prior_net_groups.items() if len(values) == 1}
    ambiguous_prior_net_keys = {key for key, values in prior_net_groups.items() if len(values) > 1}
    prior_net_rows = [(r["address"], set(r.get("spec", {}).get("endpoint_addresses", [])))
                      for r in prior.values() if r.get("resource_type") == "net"]
    resources: list[dict[str, Any]] = []
    blockers: list[dict[str, Any]] = []
    reviewed: list[dict[str, Any]] = []

    def blocker(code: str, address: str, message: str, capability: str, native: Any) -> None:
        blockers.append({"id": _mint("loss-", f"{code}:{address}"), "code": code, "address": address,
                         "message": message, "capability": capability, "native": deepcopy(native)})

    def review(address: str, code: str, text: str) -> None:
        reviewed.append({"address": address, "code": code, "review": text})

    document_spec = deepcopy(snapshot.get("document_state") or {"units": "mm"})
    document_spec["name"] = snapshot.get("document_name")
    resources += [
        _resource("pcb/document/main", "document", document_spec,
                  "IPCB_Board", {"native_file_name": snapshot.get("document_name"), "scope": "document-persisted-only"}),
        _resource("pcb/board-geometry/main", "board-geometry", {"name": "board-outline", "outline": deepcopy(snapshot.get("outline")), "cutouts": []},
                  "IPCB_BoardOutline", {}),
    ]
    for grid in sorted(snapshot.get("user_grids", []), key=lambda row: row.get("name", "").lower()):
        name = grid.get("name", "")
        if not name:
            blocker("PCB_GRID_NAME_EMPTY", "pcb/grid/unresolved", "A native user grid has no stable name.", "document-grid", grid)
            continue
        resources.append(_resource("pcb/grid/" + _escape(name), "grid", deepcopy(grid), "IPCB_PlacementGrid",
                                   {"identity": "case-insensitive native grid name", "native_scope": "all-layers"}))
    guide_rows = list(snapshot.get("guides", []))
    guide_addresses = _distinct_addresses(guide_rows, lambda row: (_mint("pcb/guide/g-", qualified_hash(row)), False), "pcb/guide/g-")
    for guide_index in sorted(range(len(guide_rows)), key=lambda i: qualified_hash(guide_rows[i])):
        spec = deepcopy(guide_rows[guide_index])
        guide_address, _, occurrence = guide_addresses[guide_index]
        if occurrence > 1:
            review(guide_address, "GUIDE_DUPLICATE_DISAMBIGUATED",
                   f"Native guide repeats an earlier guide exactly; occurrence {occurrence} got its own stable address.")
        resources.append(_resource(guide_address, "guide", spec, "IPCB_RealPlacementGuide",
                                   {"identity": "exact native guide semantics; coordinate edits are delete/create", "native_name": "unavailable"}))
    for layer_set in sorted(snapshot.get("layer_sets", []), key=lambda row: row.get("position", 2**31 - 1)):
        name = layer_set.get("name", "")
        if not name:
            blocker("PCB_LAYER_SET_NAME_EMPTY", "pcb/layer-set/unresolved", "A native layer set has no stable name.", "layer-set", layer_set)
            continue
        # Hosts up to 1.8.9 sent the board's current layer as a per-set active_layer_id; Altium has no such read.
        spec = deepcopy(layer_set)
        spec.pop("active_layer_id", None)
        resources.append(_resource("pcb/layer-set/" + _escape(name), "layer-set", spec, "IPCB_BoardLayerSet",
                                   {"identity": "case-insensitive native layer-set name", "delete": "native-api-unavailable"}))
    component_addresses: dict[str, str] = {}
    component_by_designator: dict[str, str] = {}
    for component in sorted(snapshot.get("components", []), key=_component_key):
        key = _component_key(component)
        if not key:  # SL1KEY2: only this component (and the rows it owns) is observe-only, not the board
            review("pcb/component/unresolved", "COMPONENT_IDENTITY_UNAVAILABLE", _unkeyed_component_review(component)); continue
        address = prior_component.get(key) or _mint("pcb/component/c-", key)
        board_only = key.startswith("board-only:")
        designator_only = key.startswith(DESIGNATOR_ONLY_KEY_PREFIX)
        if key in component_addresses:
            blocker("COMPONENT_IDENTITY_AMBIGUOUS", address, "More than one native component has the same correlation key.", "identity", component); continue
        component_addresses[key] = address
        source_link = {field: component.get(field) for field in (
            "correlation_key", "source_unique_id", "source_hierarchical_path", "source_designator", "source_library", "source_reference")}
        source_link["correlation_key"] = key
        component_resource = _resource(address, "component", {
            "library_address": component.get("library_address") or "observe:unknown", "designator": component.get("designator"),
            "comment": component.get("comment"), "side": component.get("side"), "at_nm": deepcopy(component.get("at_nm")),
            "rotation_udeg": int(component.get("rotation_udeg") or 0) % 360_000_000, "locked": component.get("locked"), "source_link": source_link,
        }, "IPCB_Component", {"identity": "board-only: native board UniqueID, else designator (no schematic link)" if board_only
                              else "designator only (reviewed): not a stable identity" if designator_only
                              else "source correlation; volatile native UniqueID excluded"})
        component_resource["ignore_changes"] = ["/spec/room_address", "/spec/room_addresses"]
        # locked = position lock (Moveable); primitive_lock = the group's primitive lock, only when the pull read it.
        if component.get("primitive_lock") is not None:
            component_resource["spec"]["primitive_lock"] = component["primitive_lock"]
        resources.append(component_resource)
        designator = component.get("designator", "")
        if designator in component_by_designator:
            blocker("COMPONENT_DESIGNATOR_AMBIGUOUS", address, "More than one native component has the same designator.", "class-membership", component)
        elif designator:
            component_by_designator[designator] = address
        if board_only:
            review(address, "COMPONENT_BOARD_ONLY", "Component has no schematic link; keyed by its native board UniqueID (else designator).")
        if designator_only:
            review(address, "COMPONENT_KEY_DESIGNATOR_ONLY", "Component is keyed only by its source designator (no source UniqueID or hierarchy); reviewed, not a stable identity: a re-annotation re-keys it.")
        review(address, "COMPONENT_PLACEMENT_OBSERVED", "Component XY/rotation/side are mirrored for review and are not writable or adoptable.")

    net_addresses: dict[str, str] = {}
    net_endpoints: dict[str, list[str]] = {}
    current_endpoint_keys: set[str] = set()
    net_rows: list[tuple[str, list[str], str, bool]] = []
    for net in sorted(snapshot.get("nets", []), key=lambda r: r.get("name", "").lower()):
        name = net.get("name", "")
        endpoints = sorted({f"{component_addresses[e['component_key']]}/pad/{_escape(e['pad'])}"
                            for e in net.get("endpoints", []) if e.get("component_key") in component_addresses and e.get("pad")})
        key = _endpoint_key(endpoints)
        unkeyed_owner = any(e.get("pad") and not e.get("component_key") for e in net.get("endpoints", []))
        if not key and not unkeyed_owner:
            blocker("NET_ENDPOINT_MEMBERSHIP_EMPTY", _mint("pcb/net/unresolved-", name), "Net has no correlatable component-pad endpoints.", "identity", net)
        address = prior_net.get(key) if key else None
        address = address or _mint("pcb/net/n-", key or f"unresolved:{name}")
        if unkeyed_owner:
            review(address, "NET_ENDPOINT_OWNER_UNKEYED", "Net has pads of a component without any key; those pads are left out of its endpoint membership (observe-only).")
        if key and (key in ambiguous_prior_net_keys or key in current_endpoint_keys):
            blocker("NET_IDENTITY_AMBIGUOUS", address, "Endpoint membership maps to more than one net identity.", "identity", net); continue
        if key:
            current_endpoint_keys.add(key)
        if name.lower() in {value.lower() for value in net_addresses}:
            blocker("NET_NAME_AMBIGUOUS", address, "Native board contains duplicate net names.", "identity", net); continue
        net_addresses[name] = address; net_endpoints[address] = endpoints
        net_rows.append((name, endpoints, address, bool(key and key in prior_net)))
    for name, endpoints, address, exact in net_rows:
        endpoint_set = set(endpoints)
        predecessors = [] if exact else sorted(prior_address for prior_address, prior_endpoints in prior_net_rows if prior_endpoints & endpoint_set)
        split_predecessors = [prior_address for prior_address in predecessors
                              if sum(bool(prior_endpoints & set(candidate_endpoints)) for candidate_name, candidate_endpoints, candidate_address, candidate_exact in net_rows if not candidate_exact
                                     for candidate_prior, prior_endpoints in prior_net_rows if candidate_prior == prior_address) > 1]
        resources.append(_resource(address, "net", {"net_name": name, "aliases": [], "endpoint_addresses": endpoints,
            "predecessor_addresses": predecessors, "successor_addresses": []}, "IPCB_Net",
            {"correlation": "compiled endpoint membership; volatile native UniqueID excluded"}))
        if len(predecessors) > 1: review(address, "NET_MERGE_LINEAGE_OBSERVED", f"Net has {len(predecessors)} predecessor resources by endpoint overlap.")
        if split_predecessors: review(address, "NET_SPLIT_LINEAGE_OBSERVED", f"Net is one of multiple successors of {', '.join(split_predecessors)}.")

    differential_pair_by_name: dict[str, str] = {}
    for pair in sorted(snapshot.get("differential_pairs", []), key=lambda r: r.get("name", "").lower()):
        name = pair.get("name", "")
        positive_name, negative_name = pair.get("positive_net_name", ""), pair.get("negative_net_name", "")
        positive = next((v for k, v in net_addresses.items() if k.lower() == positive_name.lower()), None)
        negative = next((v for k, v in net_addresses.items() if k.lower() == negative_name.lower()), None)
        address = _mint("pcb/differential-pair/dp-", f"{positive or positive_name}\n{negative or negative_name}")
        if not name or positive is None or negative is None or name.lower() in {key.lower() for key in differential_pair_by_name}:
            blocker("DIFFERENTIAL_PAIR_IDENTITY_UNRESOLVED", address,
                    "Differential pair requires a unique name and two stable net addresses.", "class-membership", pair)
            continue
        differential_pair_by_name[name] = address
        resources.append(_resource(address, "differential-pair", {
            "name": name, "positive_net_address": positive, "negative_net_address": negative,
        }, "IPCB_DifferentialPair", {"identity": "ordered stable positive/negative net addresses; native name is correlation"}))

    xsignal_by_name: dict[str, str] = {}
    for from_to in sorted(snapshot.get("from_tos", []), key=lambda r: r.get("unique_id", "")):
        native_from = from_to.get("from", {}).get("native_name", "")
        native_to = from_to.get("to", {}).get("native_name", "")
        name = from_to.get("unique_id", "") or f"{native_from} -> {native_to}"
        net_name = from_to.get("net_name", "")
        net_address = next((v for k, v in net_addresses.items() if k.lower() == net_name.lower()), None)
        def endpoint(value: dict[str, Any]) -> str | None:
            component, pad = component_addresses.get(value.get("component_key", "")), value.get("pad", "")
            return f"{component}/pad/{_escape(pad)}" if component and pad else None
        from_address, to_address = endpoint(from_to.get("from", {})), endpoint(from_to.get("to", {}))
        address = _mint("pcb/xsignal/x-", f"{from_address or ''}\n{to_address or ''}")
        if not native_from or not native_to or net_address is None or from_address is None or to_address is None or name.lower() in {key.lower() for key in xsignal_by_name}:
            blocker("XSIGNAL_IDENTITY_UNRESOLVED", address,
                    "Native From-To requires a unique name, stable net address and two stable component-pad endpoints.",
                    "xsignal-intent", from_to)
            continue
        xsignal_by_name[name] = address
        resources.append(_resource(address, "from-to", {
            "name": name, "net_address": net_address,
            "from_endpoint_address": from_address, "to_endpoint_address": to_address,
        }, "IPCB_FromTo", {
            "native_from_pad": from_to.get("from", {}).get("native_name"),
            "native_to_pad": from_to.get("to", {}).get("native_name"),
            "routed_length_nm": from_to.get("routed_length_nm"), "tuning_geometry": "observe-only",
        }))

    layer_rows = []
    layer_users: dict[str, list[str]] = {}
    layer_removal: dict[str, dict[str, Any]] = {}
    for source in sorted(snapshot.get("layers", []), key=lambda row: row.get("index", 2**31 - 1)):
        layer = deepcopy(source)
        plane_net_name = layer.pop("plane_net_name", "") or ""
        # H215: the objects that keep this layer in use are evidence on the stack resource, not a layer field.
        users = layer.pop("users", None) or []
        if users:
            layer_users[str(layer["layer_id"])] = sorted(set(users))
        # STACK-APPLY8: what removing this plane drops (split planes, plane connections) is evidence too.
        removal = layer.pop("removal", None)
        if isinstance(removal, dict):
            layer_removal[str(layer["layer_id"])] = deepcopy(removal)
        # Compatibility for pre-M7 evidence snapshots. New native snapshots
        # already carry integer nm/ppm/ppb fields and take this branch only as
        # a deterministic migration input, never as apply-capable evidence.
        if "copper_thickness_internal" in layer:
            layer["copper_thickness_nm"] = round(layer.pop("copper_thickness_internal") * 2.54)
            layer["role"] = "internal-plane" if _legacy_internal_plane(layer) else "signal"
            layer["dielectric"] = {
                "material": layer.pop("dielectric_material", ""),
                "height_nm": round(layer.pop("dielectric_height_internal", 0) * 2.54),
                "dielectric_constant_ppm": 0,
                "loss_tangent_ppb": 0,
                "type": 0,
                "is_stiffener": False,
            }
        plane_address = next((value for name, value in net_addresses.items() if name.lower() == plane_net_name.lower()), None) if plane_net_name else None
        layer["plane_net_address"] = plane_address
        if plane_net_name and plane_address is None:
            blocker("PLANE_NET_UNRESOLVED", "pcb/layer-stack/physical",
                    f"Internal plane '{layer.get('name')}' references native net '{plane_net_name}' without a stable IR address.",
                    "plane-assignment", source)
        # layer_kind (the Altium member name) is snapshot evidence; the IR names layers by "name" and keeps its shape.
        layer.pop("layer_kind", None)
        layer_rows.append(layer)
    resources.append(_resource("pcb/layer-stack/physical", "layer-stack", {
        "name": "physical-stack", "region_id": "physical", "layers": layer_rows,
    }, "IPCB_LayerStack_V7", {
        "stack_region_count": 1,
        "mechanical_roles": "explicit-layer-profile-required",
        "plane_binding": "stable net address; native name is correlation-only",
        **({"layer_users": layer_users} if layer_users else {}),
        **({"layer_removal": layer_removal} if layer_removal else {}),
    }))

    for profile in sorted(snapshot.get("via_profiles", []), key=lambda row: row.get("name", "").lower()):
        spec = deepcopy(profile)
        for row in spec.get("stack") or []:
            if isinstance(row, dict):
                row.pop("layer_kind", None)
        resources.append(_resource(_mint("pcb/via-profile/", profile.get("name", "")), "via-profile", spec,
                                   "IPCB_ViaTemplate", {"identity": "internal pad/via library template name"}))
    for profile in sorted(snapshot.get("impedance_profiles", []), key=lambda row: row.get("name", "").lower()):
        spec = deepcopy(profile); calculated = spec.pop("calculated", None)
        resources.append(_resource(_mint("pcb/impedance-profile/", profile.get("name", "")), "impedance-profile", spec,
                                   "IPCB_ImpedanceProfile", {"identity": "master-stack profile name", "calculated": calculated}))

    component_class_addresses: dict[str, str] = {}
    used_class_addresses: set[str] = set()
    for cls in sorted(snapshot.get("classes", []), key=lambda r: (r.get("name", "").lower(), _member_kind(r), r.get("name", ""))):
        name, kind = cls.get("name", ""), cls.get("class_kind", "native")
        native_unique_id = cls.get("native_unique_id", "")
        # One name may exist in several native member kinds: later ones add the member kind (then an ordinal).
        minted = _mint("pcb/class/", f"{kind}:{name}")
        if minted in used_class_addresses:
            minted = _mint("pcb/class/", f"{kind}:{_member_kind(cls)}:{name}")
        ordinal = 2
        while minted in used_class_addresses:
            minted = _mint("pcb/class/", f"{kind}:{_member_kind(cls)}:{name}#{ordinal}"); ordinal += 1
        retained = prior_class.get(native_unique_id)
        address = retained if retained and retained not in used_class_addresses else minted; members = []
        used_class_addresses.add(address)
        for member in cls.get("members", []):
            resolved = next((v for k, v in net_addresses.items() if kind == "net" and k.lower() == str(member).lower()), None)
            if kind == "component": resolved = next((v for k, v in component_by_designator.items() if k.lower() == str(member).lower()), None)
            if kind == "differential-pair": resolved = next((v for k, v in differential_pair_by_name.items() if k.lower() == str(member).lower()), None)
            if kind in {"from-to", "xsignal"}: resolved = next((v for k, v in xsignal_by_name.items() if k.lower() == str(member).lower()), None)
            if resolved is None:
                if kind in {"net", "component", "differential-pair", "from-to", "xsignal"}:
                    blocker("CLASS_MEMBER_UNRESOLVED", address, f"Class member '{member}' cannot be mapped to a stable {kind} resource address.", "class-membership", cls)
                else:
                    review(address, "NATIVE_CLASS_MEMBERSHIP_OBSERVED",
                           f"Native {kind} class member '{member}' is retained by Altium but has no promoted stable-address projection.")
            else: members.append(resolved)
        class_resource = _resource(address, "class", {"name": name, "class_kind": kind, "member_addresses": members,
            "generated": cls.get("generated", False)}, "IPCB_ObjectClass", {
                "native_member_kind": cls.get("native_member_kind"),
                "native_member_names": None if kind in {"net", "component", "differential-pair", "from-to", "xsignal"} else deepcopy(cls.get("members")),
                "native_unique_id": native_unique_id,
            })
        class_resource["ownership"] = "managed" if native_unique_id.startswith("etch:") and (native_unique_id == "etch:" + address or prior_class.get(native_unique_id) == address) else "observe"
        class_resource["ignore_changes"] = ["/altium/properties/native_unique_id"]
        resources.append(class_resource)
        if kind == "component":
            if name.lower() in {key.lower() for key in component_class_addresses}:
                blocker("ROOM_COMPONENT_CLASS_AMBIGUOUS", address, f"More than one component class is named '{name}'.", "room-assignment", cls)
            else:
                component_class_addresses[name] = address

    component_rooms: dict[str, list[str]] = defaultdict(list)
    for room in sorted(snapshot.get("rooms", []), key=lambda r: r.get("name", "").lower()):
        name, class_name = room.get("name", ""), room.get("component_class_name", "")
        class_address = next((value for key, value in component_class_addresses.items() if key.lower() == class_name.lower()), None)
        native_unique_id = room.get("native_unique_id", "")
        address = prior_room.get(native_unique_id) or _mint("pcb/room/", name)
        if not name or class_address is None:
            blocker("ROOM_COMPONENT_CLASS_UNRESOLVED", address,
                    "Native confinement room requires a unique name and an exact component-class scope.",
                    "room-assignment", room)
            continue
        class_resource = next(resource for resource in resources if resource["address"] == class_address)
        for component_address in class_resource["spec"]["member_addresses"]:
            component_rooms[component_address].append(address)
        bound_rule_addresses = sorted(
            _mint("pcb/rule/", _rule_seed(rule))
            for rule in snapshot.get("rules", [])
            if _references_room(rule.get("scope1"), name) or _references_room(rule.get("scope2"), name)
        )
        room_resource = _resource(address, "room", {
            "name": name, "component_class_address": class_address,
            "boundary_nm": deepcopy(room.get("boundary_nm")),
            "shape_kind": room.get("shape_kind"), "rectangle_nm": deepcopy(room.get("rectangle_nm")),
            "constraint_layer_id": room.get("constraint_layer_id"),
            "constraint_layer_name": room.get("constraint_layer_name"),
            "confinement_style": room.get("confinement_style"),
            "lock_components": room.get("lock_components"),
            "locked": room.get("lock_components"),
            "membership_rule": {"scope1": room.get("scope1"), "scope2": room.get("scope2"),
                                "component_class_address": class_address},
            "rule_addresses": bound_rule_addresses,
            "priority": room.get("priority"), "enabled": room.get("enabled"),
        }, "IPCB_ConfinementConstraint", {
            "native_rule_kind": room.get("native_kind"), "native_unique_id": room.get("native_unique_id"),
            "scope_expression": room.get("scope1"), "native_storage": deepcopy(room.get("native_storage")),
            "component_placement": "observe-only",
        })
        room_resource["ignore_changes"] = [
            "/altium/properties/native_unique_id", "/altium/properties/native_storage",
        ]
        room_resource["ownership"] = "managed" if native_unique_id.startswith("etch:") and (native_unique_id == "etch:" + address or prior_room.get(native_unique_id) == address) else "observe"
        resources.append(room_resource)

    for resource in resources:
        if resource.get("resource_type") != "component":
            continue
        room_addresses = sorted(component_rooms.get(resource["address"], []))
        resource["spec"]["room_addresses"] = room_addresses
        resource["spec"]["room_address"] = room_addresses[0] if len(room_addresses) == 1 else None

    for rule in sorted(snapshot.get("rules", []), key=lambda r: r.get("name", "").lower()):
        name = rule.get("name", ""); address = _mint("pcb/rule/", _rule_seed(rule))
        constraints = deepcopy(rule.get("constraints") or {})
        if allowed := DURABLE_RULE_FIELDS.get(rule.get("rule_kind")):
            constraints = {key: value for key, value in constraints.items() if key in allowed}
        resources.append(_resource(address, "rule", {"name": name, "rule_kind": rule.get("rule_kind"), "priority": rule.get("priority"),
            "enabled": rule.get("enabled"), "scope1": rule.get("scope1"), "scope2": rule.get("scope2"),
            "constraints": constraints}, "IPCB_Rule", {"native_kind": rule.get("native_kind")}))

    polygon_name_counts: dict[str, int] = defaultdict(int)
    for polygon in snapshot.get("polygons", []):
        polygon_name_counts[polygon.get("name", "").lower()] += 1
    polygon_manager_rows: list[tuple[str, int, bool]] = []
    def polygon_address(row: dict) -> tuple[str, bool]:
        row_name, row_unique_id = row.get("name", ""), row.get("unique_id", "")
        row_managed = row_unique_id.removeprefix("etch:") if row_unique_id.startswith("etch:pcb/polygon/") else None
        return (row_managed or (prior_polygon.get(row_name) if polygon_name_counts[row_name.lower()] == 1 else None)
                or _mint("pcb/polygon/", row["semantic_key"] if row.get("semantic_key") is not None else _canonical_seed(row))), False

    # Two polygons with the same name, layer, net and outline (or a copied etch polygon) share a semantic address.
    polygon_rows = list(snapshot.get("polygons", []))
    polygon_addresses = _distinct_addresses(polygon_rows, polygon_address, "pcb/polygon/")
    for polygon_index in sorted(range(len(polygon_rows)), key=lambda i: polygon_rows[i].get("semantic_key", "")):
        polygon = polygon_rows[polygon_index]; net_name = polygon.get("net_name", "")
        name = polygon.get("name", "")
        address, _, occurrence = polygon_addresses[polygon_index]
        if occurrence > 1:
            review(address, "POLYGON_DUPLICATE_DISAMBIGUATED",
                   f"Native polygon repeats an earlier polygon's identity; occurrence {occurrence} got its own stable address.")
        pour_settings = deepcopy(polygon.get("pour_settings") or {})
        pour_index = pour_settings.pop("pour_index", 0)
        shelved = polygon.get("shelved", False)
        resource = _resource(address, "polygon", {"name": name, "layer_id": polygon.get("layer_id"), "layer_name": polygon.get("layer_name"),
            "net_address": next((v for k, v in net_addresses.items() if k.lower() == net_name.lower()), None), "boundary": deepcopy(polygon.get("boundary")),
            "pour_settings": pour_settings, "enabled": polygon.get("enabled"), "locked": polygon.get("locked")}, "IPCB_Polygon",
            {"identity": "unique native name correlated from prior observation",
             "derived_result": deepcopy(polygon.get("derived_result"))})
        resource["ignore_changes"] = ["/altium/properties/derived_result"]
        resources.append(resource)
        polygon_manager_rows.append((address, pour_index, shelved))
    if polygon_manager_rows:
        ordered = sorted(polygon_manager_rows, key=lambda row: (row[1], row[0]))
        resources.append(_resource("pcb/polygon-manager/main", "polygon-manager", {
            "order": [row[0] for row in ordered],
            "shelved_polygon_addresses": [row[0] for row in ordered if row[2]],
        }, "IPCB_Polygon collection", {
            "ordering_authority": "IPCB_Polygon.PourIndex ascending; numeric gaps are canonicalized away",
            "shelving_authority": "PCBInterfaces.IPCB_Polygon2 Shelve/UnShelve and GetState_Shelved; poured copper remains derived",
        }))

    def keepout_address(row: dict) -> tuple[str, bool]:
        # A provider UnionIndex keeps the prior address that owns it (a keepout written for a pulled k- address reads back
        # under that address), else names its u- address (the C# twin PcbMirrorCodec.KeepoutAddress agrees).
        index = row.get("ownership_index", 0)
        owned = prior_keepout_ownership.get(index) or (f"pcb/keepout/u-{index:08x}" if index & 0x7fff0000 == 0x6B4F0000 else None)
        return (owned, True) if owned else (prior_keepout.get(row.get("unique_id", "")) or _mint("pcb/keepout/k-", _canonical_seed(row)), False)

    # Two native keepouts can project to the same address (identical rows without a UniqueID, or a shared prior
    # identity); later ones get a deterministic occurrence disambiguator (shared rule, C# twin agrees).
    keepout_rows = list(snapshot.get("keepouts", []))
    keepout_addresses = _distinct_addresses(keepout_rows, keepout_address, "pcb/keepout/k-")
    for keepout_index in sorted(range(len(keepout_rows)), key=lambda i: qualified_hash(keepout_rows[i])):
        keepout = keepout_rows[keepout_index]
        unique_id = keepout.get("unique_id", "")
        ownership_index = keepout.get("ownership_index", 0)
        address, owned, ordinal = keepout_addresses[keepout_index]
        managed_address = address if owned else None
        if ordinal > 1:
            review(address, "KEEPOUT_DUPLICATE_DISAMBIGUATED",
                   f"Native keepout repeats an earlier keepout's identity; occurrence {ordinal} got its own stable address.")
        # A provider-written board keepout is managed (removing it from the desired state deletes it); a footprint's own
        # keepout always belongs to its component.
        # An owner without any key (SL1KEY2) still owns the keepout: presence of component_key, not its value, decides.
        ownership = "managed" if managed_address and "component_key" not in keepout else "observe"
        if "component_key" in keepout and not keepout["component_key"]:
            review(address, "KEEPOUT_OWNER_UNKEYED", "Keepout belongs to a component without any key; observe-only.")
        resource = _resource(address, "keepout", {
            "family": keepout.get("family"), "source_mode": keepout.get("source_mode"),
            "keepout_class": keepout.get("keepout_class"), "layer_id": keepout.get("layer_id"),
            "layer_name": keepout.get("layer_name"), "locked": keepout.get("locked"),
            "geometry": deepcopy(keepout.get("geometry")),
        }, "IPCB_Primitive keepout", {
            "identity": "provider-owned durable UnionIndex correlated from prior state" if managed_address else "native UniqueID correlated from prior observation; semantic mint fallback",
            "ownership_index": ownership_index,
            "native_unique_id": None if managed_address else unique_id,
        })
        # A footprint keepout carries its component's key (it moves with the component); board keepouts carry none.
        if keepout.get("component_key"):
            resource["altium"]["component_key"] = keepout["component_key"]
        resource["ownership"] = ownership
        resources.append(resource)

    def dimension_address(row: dict) -> tuple[str, bool]:
        # Same identity rules as keepouts (the C# twin PcbMirrorCodec.DimensionAddress agrees).
        index = row.get("ownership_index", 0)
        owned = prior_dimension_ownership.get(index) or (f"pcb/dimension/u-{index:08x}" if index & 0x7fff0000 == 0x644D0000 else None)
        return (owned, True) if owned else (prior_dimension.get(row.get("unique_id", "")) or _mint("pcb/dimension/d-", _canonical_seed(row)), False)

    dimension_rows = list(snapshot.get("dimensions", []))
    dimension_addresses = _distinct_addresses(dimension_rows, dimension_address, "pcb/dimension/d-")
    for dimension_index in sorted(range(len(dimension_rows)), key=lambda i: qualified_hash(dimension_rows[i])):
        dimension = dimension_rows[dimension_index]
        unique_id = dimension.get("unique_id", "")
        ownership_index = dimension.get("ownership_index", 0)
        address, owned, occurrence = dimension_addresses[dimension_index]
        managed_address = address if owned else None
        if occurrence > 1:
            review(address, "DIMENSION_DUPLICATE_DISAMBIGUATED",
                   f"Native dimension repeats an earlier dimension's identity; occurrence {occurrence} got its own stable address.")
        resource = _resource(address, "dimension", {
            "kind": dimension.get("kind"), "layer_name": dimension.get("layer_name"), "locked": dimension.get("locked"),
            "geometry": deepcopy(dimension.get("geometry")),
        }, "IPCB_Dimension", {
            "identity": "provider-owned durable UnionIndex correlated from prior state" if managed_address else "native UniqueID correlated from prior observation; semantic mint fallback",
            "ownership_index": ownership_index,
            "native_unique_id": None if managed_address else unique_id,
        })
        if dimension.get("component_key"):
            resource["altium"]["component_key"] = dimension["component_key"]
        elif "component_key" in dimension:
            review(address, "DIMENSION_OWNER_UNKEYED", "Dimension belongs to a component without any key; observe-only.")
        resource["ownership"] = "managed" if managed_address and "component_key" not in dimension else "observe"
        resources.append(resource)

    # Free board text, fill and region (C04): same identity rules as dimensions, one namespace per family. A provider-
    # written one is managed; every other one is observed until a desired state names it managed (then the writer
    # updates it in place and gives it the provider UnionIndex). The net is readback only (altium.properties.net_name).
    for family in ("text", "fill", "region"):
        namespace = FREE_PRIMITIVE_NAMESPACES[family]
        mint = f"pcb/{family}/{FREE_PRIMITIVE_MINTS[family]}"

        def free_address(row: dict, family=family, namespace=namespace, mint=mint) -> tuple[str, bool]:
            index = row.get("ownership_index", 0)
            owned = prior_free_ownership[family].get(index) or (f"pcb/{family}/u-{index:08x}" if index & 0x7fff0000 == namespace else None)
            return (owned, True) if owned else (prior_free[family].get(row.get("unique_id", "")) or _mint(mint, _canonical_seed(row)), False)

        free_rows = [row for row in snapshot.get("free_primitives", []) if row.get("family") == family]
        free_addresses = _distinct_addresses(free_rows, free_address, mint)
        for free_index in sorted(range(len(free_rows)), key=lambda i: qualified_hash(free_rows[i])):
            row = free_rows[free_index]
            address, owned, occurrence = free_addresses[free_index]
            if occurrence > 1:
                review(address, "FREE_PRIMITIVE_DUPLICATE_DISAMBIGUATED",
                       f"Native {family} repeats an earlier {family}'s identity; occurrence {occurrence} got its own stable address.")
            resource = _resource(address, family, {
                "layer_name": row.get("layer_name"), "locked": row.get("locked"), "geometry": deepcopy(row.get("geometry")),
            }, "IPCB_" + family.capitalize(), {
                "identity": "provider-owned durable UnionIndex correlated from prior state" if owned else "native UniqueID correlated from prior observation; semantic mint fallback",
                "ownership_index": row.get("ownership_index", 0),
                "native_unique_id": None if owned else row.get("unique_id", ""),
                "net_name": row.get("net_name"),
            })
            resource["ownership"] = "managed" if owned else "observe"
            resources.append(resource)

    for route in sorted(snapshot.get("routes", []), key=lambda r: r.get("net_name", "").lower()):
        name = route.get("net_name", ""); net_address = next((v for k, v in net_addresses.items() if k.lower() == name.lower()), None)
        if net_address is None:
            blocker("ROUTE_NET_UNRESOLVED", _mint("pcb/route/unresolved-", name), "Route geometry cannot bind to a stable net address.", "identity", route); continue
        suffix = net_address.removeprefix("pcb/net/"); connection_address = "pcb/connection/" + suffix; route_address = "pcb/route/" + suffix
        endpoints = net_endpoints.get(net_address, [])
        if len(endpoints) < 2:
            review(connection_address, "ROUTE_CONNECTION_ENDPOINTS_INCOMPLETE_OBSERVED",
                   "Routed net has fewer than two correlatable endpoints; its unpromoted route geometry remains observed without asserting a connection resource.")
        else:
            resources.append(_resource(connection_address, "connection", {"endpoint_a": endpoints[0], "endpoint_b": endpoints[-1],
                "branch_id": "native-net-route", "route_geometry": None}, "IPCB_Net route topology",
                {"net_address": net_address, "endpoint_count": len(endpoints)}))
            if len(endpoints) > 2: review(connection_address, "BRANCHED_CONNECTION_OBSERVED", f"Native routed net has {len(endpoints)} endpoints; complete endpoint membership is authoritative on the net resource while branch/FromTo topology remains observe-only.")
        segments = []
        for source in route.get("segments", []):
            segment = deepcopy(source); segment.pop("net_name", None); segment["net_address"] = net_address; segments.append(segment)
        resources.append({"schema": "org.etch.pcb-route-geometry", "version": VERSION, "address": route_address,
            "connection_address": connection_address, "ownership": "observe", "segments": segments, "derived_tuning": None,
            "altium": {"topology": "native observed by net; branch/FromTo ownership unresolved"}})
        review(route_address, "ROUTE_GEOMETRY_OBSERVED", "Native route geometry is queryable but never written or adopted.")

    reviewed += deepcopy(snapshot.get("reviewed_observe_only", [])); blockers += deepcopy(snapshot.get("loss_blockers", []))
    collections: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for resource in resources:
        name = ("routes" if resource["schema"] == "org.etch.pcb-route-geometry"
                else "classes" if resource["resource_type"] == "class"
                else "polygons" if resource["resource_type"] == "polygon-manager"
                else resource["resource_type"] + "s")
        collections[name].append(resource)
    collections = {name: sorted(rows, key=lambda r: r["address"]) for name, rows in sorted(collections.items())}
    loss = {"schema": "org.etch.design-loss-report", "version": VERSION, "complete": not blockers,
            "blockers": blockers, "reviewed_observe_only": reviewed}
    current = {r["address"]: qualified_hash(r) for r in resources}; prior_hash = {a: qualified_hash(r) for a, r in prior.items()}
    return {"bundle_input": {"document_kind": "pcbdoc", "document_id": snapshot.get("document_id"),
        "native": {"path": snapshot.get("path"), "sha256": snapshot.get("native_sha256"), "provider_fingerprint": PROVIDER_FINGERPRINT},
        "policy_hash": policy_hash, "collections": collections, "loss_report": loss,
        "assets": {"schema": "org.etch.asset-index", "version": VERSION, "assets": []}},
        "dirty_addresses": sorted(a for a, h in current.items() if prior_hash.get(a) != h),
        "reused_addresses": sorted(a for a, h in current.items() if prior_hash.get(a) == h),
        "removed_addresses": sorted(set(prior_hash) - set(current))}
