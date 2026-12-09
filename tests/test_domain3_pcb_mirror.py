import copy
import io
import json
from pathlib import Path
from contextlib import redirect_stdout
from unittest.mock import MagicMock, patch

from etch_for_altium.design_merkle import build_bundle, diff_bundles, read_collections, verify_bundle
from etch_for_altium.etch_cli import main
from etch_for_altium.pcb_mirror import _mint, project
from monorepo_files import require  # noqa: E402


ROOT = Path(__file__).resolve().parents[1]
SNAPSHOT = ROOT / "tests/fixtures/receipts/etch-d3-m4-pcb-native-snapshot.json"
EXPECTED = "sha256:33ff87d144b7094931b93d16f6589be6efdcb95117778e499172a78f4f1c95d6"


def _base(tmp_path: Path):
    snapshot = json.loads(require(SNAPSHOT).read_text())
    projection = project(snapshot)
    output = tmp_path / "base"
    built = build_bundle(projection["bundle_input"], output)
    return snapshot, projection, output, built


def _resources(projection):
    return {resource["address"]: resource for rows in projection["bundle_input"]["collections"].values() for resource in rows}


def test_native_and_independent_projection_are_hash_bound_and_read_only(tmp_path):
    snapshot, projection, output, built = _base(tmp_path)
    assert built["manifest"]["content_hash"] == EXPECTED
    assert verify_bundle(output / "manifest.json", output)["object_count"] == 292
    assert len(projection["dirty_addresses"]) == 204
    assert projection["bundle_input"]["native"]["sha256"] == snapshot["native_sha256"]


def test_volatile_ids_do_not_churn_and_semantic_edits_are_minimal(tmp_path):
    snapshot, projection, base, _ = _base(tmp_path)
    prior = read_collections(base / "manifest.json", base)
    volatile = copy.deepcopy(snapshot)
    for component in volatile["components"]: component["unique_id"] = "volatile-" + component["unique_id"]
    for net in volatile["nets"]: net["unique_id"] = "volatile-" + net["unique_id"]
    for polygon in volatile["polygons"]: polygon["unique_id"] = "volatile-" + polygon["unique_id"]
    assert project(volatile, prior)["dirty_addresses"] == []

    moved = copy.deepcopy(snapshot); moved["components"][0]["at_nm"][0] += 100_000
    moved_projection = project(moved, prior)
    moved_key = moved["components"][0]["correlation_key"]
    moved_address = next(r["address"] for r in _resources(projection).values()
                         if r.get("resource_type") == "component" and r["spec"]["source_link"]["correlation_key"] == moved_key)
    assert moved_projection["dirty_addresses"] == [moved_address]
    moved_out = tmp_path / "moved"; build_bundle(moved_projection["bundle_input"], moved_out)
    diff = diff_bundles(base / "manifest.json", base, moved_out / "manifest.json", moved_out)
    assert diff["change_count"] == 1 and diff["changes"][0]["address"].startswith("pcb/component/")

    route = copy.deepcopy(snapshot); route["routes"][0]["segments"][0]["width_nm"] += 1
    route_projection = project(route, prior)
    assert len(route_projection["dirty_addresses"]) == 1 and route_projection["dirty_addresses"][0].startswith("pcb/route/")


def test_net_rename_retains_address_and_split_merge_emit_lineage(tmp_path):
    snapshot, projection, base, _ = _base(tmp_path); prior = read_collections(base / "manifest.json", base)
    original = next(net for net in snapshot["nets"] if len(net["endpoints"]) >= 4)
    old_resource = next(resource for resource in _resources(projection).values() if resource.get("resource_type") == "net" and resource["spec"]["net_name"] == original["name"])

    renamed = copy.deepcopy(snapshot); renamed_net = next(net for net in renamed["nets"] if net["name"] == original["name"]); renamed_net["name"] += "_RENAMED"
    for route in renamed["routes"]:
        if route["net_name"] == original["name"]: route["net_name"] = renamed_net["name"]
    for polygon in renamed["polygons"]:
        if polygon.get("net_name") == original["name"]: polygon["net_name"] = renamed_net["name"]
    for cls in renamed["classes"]:
        if cls["class_kind"] == "net": cls["members"] = [renamed_net["name"] if value == original["name"] else value for value in cls["members"]]
    renamed_projection = project(renamed, prior)
    renamed_resource = _resources(renamed_projection)[old_resource["address"]]
    assert renamed_resource["spec"]["net_name"].endswith("_RENAMED")

    split = copy.deepcopy(snapshot); split["nets"] = [] ; split["routes"] = []; split["classes"] = []; split["polygons"] = []
    midpoint = len(original["endpoints"]) // 2
    split["nets"] = [{"name": original["name"] + "_A", "unique_id": "", "endpoints": original["endpoints"][:midpoint]},
                     {"name": original["name"] + "_B", "unique_id": "", "endpoints": original["endpoints"][midpoint:]}]
    split_resources = [r for r in _resources(project(split, prior)).values() if r.get("resource_type") == "net"]
    assert len(split_resources) == 2
    assert all(r["spec"]["predecessor_addresses"] == [old_resource["address"]] for r in split_resources)

    pair = [net for net in snapshot["nets"] if net["endpoints"]][:2]
    prior_addresses = {r["spec"]["net_name"]: r["address"] for r in _resources(projection).values() if r.get("resource_type") == "net"}
    merged = copy.deepcopy(snapshot); merged["nets"] = [{"name": "MERGED", "unique_id": "", "endpoints": pair[0]["endpoints"] + pair[1]["endpoints"]}]
    merged["routes"] = []; merged["classes"] = []; merged["polygons"] = []
    merged_net = next(r for r in _resources(project(merged, prior)).values() if r.get("resource_type") == "net")
    assert merged_net["spec"]["predecessor_addresses"] == sorted([prior_addresses[pair[0]["name"]], prior_addresses[pair[1]["name"]]])


def test_managed_class_and_room_name_changes_retain_addresses_by_native_unique_id(tmp_path):
    snapshot = json.loads(require(SNAPSHOT).read_text()); target = next(value for value in snapshot["classes"] if value["name"] == "NODEMCU_ESP12")
    class_address = _mint("pcb/class/", f"component:{target['name']}"); target["native_unique_id"] = "etch:" + class_address
    room_address = _mint("pcb/room/", "NODEMCU_ROOM")
    snapshot["rooms"] = [{"name": "NODEMCU_ROOM", "component_class_name": target["name"], "native_unique_id": "etch:" + room_address,
        "boundary_nm": [[0, 0], [10_000_000, 0], [10_000_000, 10_000_000], [0, 10_000_000]], "shape_kind": "polygon",
        "rectangle_nm": [0, 0, 10_000_000, 10_000_000], "constraint_layer_id": 74, "constraint_layer_name": "Component Layer",
        "confinement_style": 0, "lock_components": False, "scope1": "InComponentClass('NODEMCU_ESP12')", "scope2": "All",
        "priority": 1, "enabled": True, "native_kind": "eRule_ConfinementConstraint", "native_storage": {}}]
    first = project(snapshot); prior = first["bundle_input"]["collections"]
    renamed = copy.deepcopy(snapshot); renamed_class = next(value for value in renamed["classes"] if value["name"] == "NODEMCU_ESP12")
    renamed_class["name"] = "NODEMCU_DIGITAL"; renamed["rooms"][0]["name"] = "NODEMCU_PLACEMENT"; renamed["rooms"][0]["component_class_name"] = "NODEMCU_DIGITAL"
    renamed["rooms"][0]["scope1"] = "InComponentClass('NODEMCU_DIGITAL')"
    projection = project(renamed, prior); resources = _resources(projection)
    assert resources[class_address]["spec"]["name"] == "NODEMCU_DIGITAL"
    assert resources[room_address]["spec"]["name"] == "NODEMCU_PLACEMENT"
    assert resources[class_address]["ownership"] == resources[room_address]["ownership"] == "managed"
    assert class_address not in projection["removed_addresses"] and room_address not in projection["removed_addresses"]


def test_identity_ambiguity_fails_closed(tmp_path):
    snapshot, _, base, _ = _base(tmp_path); prior = read_collections(base / "manifest.json", base)
    ambiguous = copy.deepcopy(snapshot); duplicate = copy.deepcopy(ambiguous["components"][0]); duplicate["designator"] += "X"; ambiguous["components"].append(duplicate)
    loss = project(ambiguous, prior)["bundle_input"]["loss_report"]
    assert not loss["complete"]
    assert "COMPONENT_IDENTITY_AMBIGUOUS" in {row["code"] for row in loss["blockers"]}
    duplicate_net = copy.deepcopy(snapshot)
    net = next(row for row in duplicate_net["nets"] if row["endpoints"])
    twin = copy.deepcopy(net); twin["name"] += "_DUPLICATE"; duplicate_net["nets"].append(twin)
    loss = project(duplicate_net, prior)["bundle_input"]["loss_report"]
    assert "NET_IDENTITY_AMBIGUOUS" in {row["code"] for row in loss["blockers"]}


def test_differential_pair_and_explicit_class_use_stable_addresses():
    snapshot = json.loads(require(SNAPSHOT).read_text())
    nets = [row for row in snapshot["nets"] if row["endpoints"]][:2]
    snapshot["differential_pairs"] = [{
        "name": "USB_DP", "positive_net_name": nets[0]["name"], "negative_net_name": nets[1]["name"], "unique_id": "volatile",
    }]
    snapshot["classes"].append({
        "name": "USB PAIRS", "class_kind": "differential-pair", "native_member_kind": 6,
        "members": ["USB_DP"], "generated": False,
    })
    projection = project(snapshot)
    resources = _resources(projection)
    pair = next(row for row in resources.values() if row.get("resource_type") == "differential-pair")
    cls = next(row for row in resources.values() if row.get("resource_type") == "class" and row["spec"]["name"] == "USB PAIRS")
    assert pair["address"].startswith("pcb/differential-pair/dp-")
    assert cls["spec"]["member_addresses"] == [pair["address"]]
    assert "DIFFERENTIAL_PAIR_IDENTITY_UNRESOLVED" not in {
        row["code"] for row in projection["bundle_input"]["loss_report"]["blockers"]
    }


def test_from_to_and_legacy_xsignal_class_kind_use_stable_endpoints_without_route_geometry():
    snapshot = json.loads(require(SNAPSHOT).read_text())
    net = next(row for row in snapshot["nets"] if len(row["endpoints"]) >= 2)
    first, second = net["endpoints"][:2]
    snapshot["from_tos"] = [{
        "unique_id": "USB_TX_PATH", "net_name": net["name"],
        "from": {"native_name": "U1-1", **first}, "to": {"native_name": "U2-2", **second},
        "routed_length_nm": 12_345_000,
    }]
    snapshot["classes"].append({
        "name": "USB_TX_XSIGNALS", "class_kind": "xsignal", "native_member_kind": 2,
        "members": ["USB_TX_PATH"], "generated": False,
    })
    projection = project(snapshot); resources = _resources(projection)
    xsignal = next(row for row in resources.values() if row.get("resource_type") == "from-to")
    cls = next(row for row in resources.values() if row.get("resource_type") == "class" and row["spec"]["name"] == "USB_TX_XSIGNALS")
    assert xsignal["address"].startswith("pcb/xsignal/x-")
    assert xsignal["spec"]["from_endpoint_address"].startswith("pcb/component/")
    assert xsignal["spec"]["to_endpoint_address"].startswith("pcb/component/")
    assert "route_geometry" not in xsignal["spec"]
    assert xsignal["altium"]["properties"]["routed_length_nm"] == 12_345_000
    assert xsignal["altium"]["properties"]["tuning_geometry"] == "observe-only"
    assert cls["spec"]["member_addresses"] == [xsignal["address"]]


def test_room_uses_component_class_and_never_owns_component_placement():
    snapshot = json.loads(require(SNAPSHOT).read_text())
    component = snapshot["components"][0]
    snapshot["classes"].append({
        "name": "AUDIO ROOM", "class_kind": "component", "native_member_kind": 1,
        "members": [component["designator"]], "generated": False,
    })
    snapshot["rooms"] = [{
        "name": "AUDIO", "native_unique_id": "ROOM-AUDIO-1", "component_class_name": "AUDIO ROOM", "native_kind": 22,
        "scope1": "InComponentClass('AUDIO ROOM')", "scope2": "All", "enabled": True,
        "priority": 1, "confinement_style": 0, "constraint_layer_id": 1, "constraint_layer_name": "eTopLayer",
        "lock_components": False,
        "shape_kind": "rectangle", "rectangle_nm": [0, 0, 20_000_000, 10_000_000],
        "boundary_nm": [[0, 0], [20_000_000, 0], [20_000_000, 10_000_000], [0, 10_000_000]],
        "native_storage": {"x_internal": 0, "y_internal": 0, "point_count": 4, "segments": [
            {"index": 0, "kind": 0, "vertex_nm": [0, 0], "center_nm": [0, 0], "radius_nm": 0,
             "angle1_udeg": 0, "angle2_udeg": 0},
        ]},
    }]
    snapshot["rules"].append({
        "name": "AUDIO CLEARANCE", "native_kind": 0, "rule_kind": "eRule_Clearance", "priority": 2,
        "enabled": True, "scope1": "InRoom('AUDIO')", "scope2": "All", "constraints": {"gap_nm": 250_000},
    })
    resources = _resources(project(snapshot))
    room = next(row for row in resources.values() if row.get("resource_type") == "room")
    cls = resources[room["spec"]["component_class_address"]]
    assert cls["resource_type"] == "class" and cls["spec"]["class_kind"] == "component"
    assert room["spec"]["boundary_nm"] == snapshot["rooms"][0]["boundary_nm"]
    assert room["spec"]["shape_kind"] == "rectangle"
    assert room["spec"]["rectangle_nm"] == [0, 0, 20_000_000, 10_000_000]
    assert room["spec"]["constraint_layer_name"] == "eTopLayer"
    assert room["spec"]["membership_rule"]["component_class_address"] == cls["address"]
    assert len(room["spec"]["rule_addresses"]) == 1
    component_resource = resources[next(address for address in cls["spec"]["member_addresses"])]
    assert component_resource["spec"]["room_address"] == room["address"]
    assert component_resource["spec"]["room_addresses"] == [room["address"]]
    assert room["altium"]["properties"]["native_unique_id"] == "ROOM-AUDIO-1"
    assert room["altium"]["properties"]["native_storage"]["point_count"] == 4
    assert "component_placement" not in room["spec"]
    assert room["altium"]["properties"]["component_placement"] == "observe-only"


def test_polygon_room_retains_exact_native_segments_and_multiple_room_membership():
    snapshot = json.loads(require(SNAPSHOT).read_text())
    component = snapshot["components"][0]
    snapshot["classes"].extend([
        {"name": "POLYGON A", "class_kind": "component", "native_member_kind": 1,
         "members": [component["designator"]], "generated": False},
        {"name": "POLYGON B", "class_kind": "component", "native_member_kind": 1,
         "members": [component["designator"]], "generated": False},
    ])
    segments = [
        {"index": index, "kind": 0, "vertex_nm": point, "center_nm": [0, 0], "radius_nm": 0,
         "angle1_udeg": 0, "angle2_udeg": 0}
        for index, point in enumerate([[0, 0], [8_000_000, 0], [10_000_000, 4_000_000], [3_000_000, 9_000_000], [0, 5_000_000]])
    ]
    snapshot["rooms"] = [
        {"name": name, "native_unique_id": f"ROOM-{name[-1]}", "component_class_name": f"POLYGON {name[-1]}",
         "native_kind": 22, "scope1": f"InComponentClass('POLYGON {name[-1]}')", "scope2": "All",
         "enabled": True, "priority": index + 1, "confinement_style": 0, "constraint_layer_id": 1,
         "constraint_layer_name": "eTopLayer", "lock_components": index == 1, "shape_kind": "polygon",
         "rectangle_nm": None, "boundary_nm": [row["vertex_nm"] for row in segments],
         "native_storage": {"x_internal": 17 + index, "y_internal": 23 + index,
                            "point_count": len(segments), "segments": copy.deepcopy(segments)}}
        for index, name in enumerate(["ROOM A", "ROOM B"])
    ]
    resources = _resources(project(snapshot))
    rooms = sorted((row for row in resources.values() if row.get("resource_type") == "room"),
                   key=lambda row: row["spec"]["name"])
    assert [row["spec"]["shape_kind"] for row in rooms] == ["polygon", "polygon"]
    assert rooms[0]["spec"]["rectangle_nm"] is None
    assert rooms[0]["altium"]["properties"]["native_storage"]["segments"] == segments
    component_resource = next(row for row in resources.values()
                              if row.get("resource_type") == "component" and row["spec"]["designator"] == component["designator"])
    assert component_resource["spec"]["room_address"] is None
    assert component_resource["spec"]["room_addresses"] == sorted(row["address"] for row in rooms)


def test_provider_owned_room_and_class_identity_survive_native_refresh():
    snapshot = json.loads(require(SNAPSHOT).read_text())
    component = snapshot["components"][0]
    class_name = "MANAGED ROOM CLASS"
    class_address = _mint("pcb/class/", "component:" + class_name)
    room_name = "MANAGED ROOM"
    room_address = _mint("pcb/room/", room_name)
    snapshot["classes"].append({
        "name": class_name, "native_unique_id": "etch:" + class_address, "class_kind": "component",
        "native_member_kind": 1, "members": [component["designator"]], "generated": False,
    })
    snapshot["rooms"] = [{
        "name": room_name, "native_unique_id": "etch:" + room_address, "component_class_name": class_name,
        "native_kind": 22, "scope1": f"InComponentClass('{class_name}')", "scope2": "All", "enabled": True,
        "priority": 1, "confinement_style": 0, "constraint_layer_id": 1, "constraint_layer_name": "eTopLayer",
        "lock_components": False, "shape_kind": "rectangle", "rectangle_nm": [0, 0, 10_000_000, 10_000_000],
        "boundary_nm": [[0, 0], [10_000_000, 0], [10_000_000, 10_000_000], [0, 10_000_000]],
        "native_storage": {"x_internal": 0, "y_internal": 0, "point_count": 4, "segments": []},
    }]
    resources = _resources(project(snapshot))
    assert resources[class_address]["ownership"] == "managed"
    assert resources[room_address]["ownership"] == "managed"
    assert "/altium/properties/native_unique_id" in resources[class_address]["ignore_changes"]


def test_via_and_impedance_profiles_are_canonical_and_calculated_results_are_observed():
    snapshot = json.loads(require(SNAPSHOT).read_text())
    snapshot["via_profiles"] = [{"name": "THROUGH", "description": "default", "template_id": "v1", "internal": True,
        "hole_nm": 300_000, "mode": 0, "tenting_top": False, "tenting_bottom": False, "manual_solder_mask": False,
        "separate_mask_expansions": False, "solder_mask_top_nm": 0, "solder_mask_bottom_nm": 0,
        "solder_mask_from_hole_edge": False, "stack": [{"layer_id": 1, "layer_name": "Top Layer", "diameter_nm": 600_000}],
        "via_structure_serialized": "native"}]
    snapshot["impedance_profiles"] = [{"name": "USB90", "display_name": "USB90", "kind": "differential",
        "target_milliohms": 90_000, "tolerance_ppm": 100_000, "coplanar": False,
        "traces": [{"signal_layer_id": 1, "signal_layer_name": "Top Layer", "reference_top_layer_id": 1,
            "reference_top_layer_name": "Top Layer", "reference_bottom_layer_id": 32, "reference_bottom_layer_name": "Bottom Layer",
            "trace_width_nm": 150_000, "trace_min_width_nm": 140_000, "trace_max_width_nm": 160_000,
            "diff_pair_gap_nm": 150_000, "diff_pair_min_gap_nm": 140_000, "diff_pair_max_gap_nm": 160_000,
            "etch_factor_ppm": 0, "use_solder_mask": True}],
        "calculated": [{"signal_layer_id": 1, "calculated_milliohms": 89_700, "impedance_error_ppm": 300_000}]}]
    resources = _resources(project(snapshot))
    via = next(row for row in resources.values() if row.get("resource_type") == "via-profile")
    impedance = next(row for row in resources.values() if row.get("resource_type") == "impedance-profile")
    assert via["address"].startswith("pcb/via-profile/")
    assert "calculated" not in impedance["spec"]
    assert impedance["altium"]["properties"]["calculated"][0]["calculated_milliohms"] == 89_700


def test_polygon_intent_retains_identity_and_pour_result_is_derived():
    snapshot = json.loads(require(SNAPSHOT).read_text())
    polygon = snapshot["polygons"][0]
    polygon.update({
        "name": "GND POUR", "unique_id": "", "layer_name": "Top Layer", "layer_id": 1,
        "enabled": True, "locked": True,
        "boundary": [
            {"kind": "line", "vertex_nm": [0, 0], "center_nm": None, "radius_nm": None,
             "start_angle_udeg": None, "end_angle_udeg": None},
            {"kind": "line", "vertex_nm": [20_000_000, 0], "center_nm": None, "radius_nm": None,
             "start_angle_udeg": None, "end_angle_udeg": None},
            {"kind": "line", "vertex_nm": [20_000_000, 10_000_000], "center_nm": None, "radius_nm": None,
             "start_angle_udeg": None, "end_angle_udeg": None},
        ],
        "pour_settings": {"polygon_type": 0, "pour_over": 1, "hatch_style": 5,
            "track_width_nm": 203_200, "grid_nm": 508_000, "min_track_nm": 76_200,
            "border_width_nm": 0, "arc_approximation_nm": 12_700,
            "neck_width_threshold_nm": 127_000, "island_area_threshold_nm2": 1_612_996_774_451,
            "remove_dead": True, "use_octagons": False, "avoid_obstacles": True,
            "expand_outline": False, "remove_islands_by_area": True, "remove_narrow_necks": True,
            "clip_acute_corners": False, "mitre_corners": False, "draw_removed_necks": False,
            "draw_removed_islands": False, "draw_dead_copper": False, "ignore_violations": False,
            "pour_index": 1, "auto_generate_name": False, "arc_pour_mode": False}, "shelved": False,
        "derived_result": {"poured": True, "copper_invalid": False, "area_nm2": 794, "in_repour": False},
    })
    first = project(snapshot); resources = _resources(first)
    resource = next(row for row in resources.values() if row.get("resource_type") == "polygon" and row["spec"]["name"] == "GND POUR")
    manager = resources["pcb/polygon-manager/main"]
    assert resource["ignore_changes"] == ["/altium/properties/derived_result"]
    assert "pour_index" not in resource["spec"]["pour_settings"]
    assert resource["spec"]["pour_settings"]["pour_over"] == 1 and resource["spec"]["name"] == "GND POUR"
    assert manager["resource_type"] == "polygon-manager" and len(manager["spec"]["order"]) == len(snapshot["polygons"])
    prior = first["bundle_input"]["collections"]
    changed = copy.deepcopy(snapshot)
    target = next(row for row in changed["polygons"] if row["name"] == "GND POUR")
    target["boundary"][1]["vertex_nm"][0] += 2_540
    target["derived_result"]["area_nm2"] += 999
    changed_resource = _resources(project(changed, prior))[resource["address"]]
    assert changed_resource["spec"]["boundary"] != resource["spec"]["boundary"]
    assert changed_resource["altium"]["properties"]["derived_result"] != resource["altium"]["properties"]["derived_result"]

    reordered = copy.deepcopy(snapshot)
    reordered["polygons"][0]["pour_settings"]["pour_index"] = 1
    reordered["polygons"][1].setdefault("pour_settings", {})["pour_index"] = 2
    reorder_projection = project(reordered, prior)
    assert reorder_projection["dirty_addresses"] == ["pcb/polygon-manager/main"]


def test_keepout_projection_covers_native_modes_families_classes_and_identity():
    snapshot = json.loads(require(SNAPSHOT).read_text())
    snapshot["keepouts"] = [
        {"unique_id": "native-edge", "ownership_index": 0x6B4F00ED,
         "family": "track", "source_mode": "keepout-layer",
         "keepout_class": "routing", "layer_id": 56, "layer_name": "Keep-Out Layer", "locked": False,
         "geometry": {"start_nm": [0, 0], "end_nm": [10_000_000, 0], "width_nm": 250_000}},
        {"unique_id": "native-placement", "family": "region", "source_mode": "is-keepout",
         "keepout_class": "placement", "layer_id": 1, "layer_name": "Top Layer", "locked": True,
         "geometry": {"name": "PLACE", "region_kind": 0, "contours": [
             {"hole": False, "points_nm": [[0, 0], [2_000_000, 0], [2_000_000, 2_000_000]]},
             {"hole": True, "points_nm": [[500_000, 500_000], [750_000, 500_000], [500_000, 750_000]]},
         ]}},
    ]
    first = project(snapshot); resources = _resources(first)
    edge = resources["pcb/keepout/u-6b4f00ed"]
    placement = next(row for row in resources.values() if row.get("resource_type") == "keepout" and row["spec"]["family"] == "region")
    assert edge["spec"]["source_mode"] == "keepout-layer" and edge["spec"]["keepout_class"] == "routing"
    assert placement["spec"]["keepout_class"] == "placement" and placement["spec"]["geometry"]["contours"][1]["hole"]
    prior = first["bundle_input"]["collections"]
    changed = copy.deepcopy(snapshot); changed["keepouts"][1]["geometry"]["contours"][0]["points_nm"][1][0] += 100_000
    second = project(changed, prior)
    assert second["dirty_addresses"] == [placement["address"]]
    assert _resources(second)[placement["address"]]["altium"]["properties"]["native_unique_id"] == "native-placement"


def test_etch_pull_dispatches_pcbdoc_to_native_mirror():
    bridge = MagicMock()
    bridge.call.return_value = {"status": "pulled"}
    with patch("etch_for_altium.etch_cli._bridge", return_value=bridge), redirect_stdout(io.StringIO()):
        assert main(["pull", r"C:\work\Board.PcbDoc", "--bundle", r"C:\work\observed.bundle"]) == 0
    bridge.call.assert_called_once_with("design.pcb.pull", {
        "path": r"C:\work\Board.PcbDoc",
        "output_directory": r"C:\work\observed.bundle",
    })


def test_m13_document_resources_are_canonical_and_cross_language_matched():
    snapshot = json.loads(require(SNAPSHOT).read_text())
    snapshot["document_state"] = {
        "units": "mm", "coordinate_origin_nm": [1_000_000, 2_000_000], "world_origin_nm": [0, 0],
        "draw_dot_grid": False, "snap_grid_unit": "mm", "visible_grid_unit": "mm", "big_visible_grid_unit": "mm",
        "visible_grid_multiplier_ppm": 5_000_000, "big_visible_grid_multiplier_ppm": 25_000_000,
        "standard_grids": {"snap_nm": 250_000, "snap_x_nm": 250_000, "snap_y_nm": 250_000,
            "visible_nm": 500_000, "big_visible_nm": 2_500_000, "track_nm": 100_000, "via_nm": 100_000,
            "component_nm": 500_000, "component_x_nm": 500_000, "component_y_nm": 500_000},
    }
    snapshot["user_grids"] = [
        {"name": "Fine Parts", "kind": "cartesian", "enabled": True, "component_grid": True, "priority": 1,
         "origin_nm": [0, 0], "units": "mm", "color": 1, "color_large": 2, "show_origin": True,
         "draw_mode": 0, "draw_mode_large": 0, "draw_multiplier": 1, "draw_multiplier_large": 5,
         "scope": "all-layers", "step_x_nm": 100_000, "step_y_nm": 100_000, "extent_x_nm": 10_000_000,
         "extent_y_nm": 10_000_000, "rotation_udeg": 0, "valid_quadrants": 15},
        {"name": "Radial", "kind": "polar", "enabled": True, "component_grid": False, "priority": 2,
         "origin_nm": [5_000_000, 5_000_000], "units": "mm", "color": 3, "color_large": 4, "show_origin": True,
         "draw_mode": 0, "draw_mode_large": 0, "draw_multiplier": 1, "draw_multiplier_large": 5,
         "scope": "all-layers", "radial_step_nm": 500_000, "angular_step_udeg": 15_000_000,
         "min_radius_nm": 0, "max_radius_nm": 20_000_000, "start_angle_udeg": 0, "end_angle_udeg": 360_000_000},
    ]
    snapshot["guides"] = [
        {"kind": "horizontal", "origin_nm": [0, 2_000_000], "enabled": True, "color": 255, "scope": "all-layers", "source_unique_id": None},
        {"kind": "point", "origin_nm": [3_000_000, 4_000_000], "enabled": True, "color": 255, "scope": "all-layers", "source_unique_id": None},
    ]
    snapshot["layer_sets"] = [{"name": "Signal", "position": 0, "layer_ids": [1, 32], "active": True, "active_layer_id": 1}]
    resources = _resources(project(snapshot))
    assert resources["pcb/document/main"]["spec"]["standard_grids"]["snap_nm"] == 250_000
    assert resources["pcb/grid/fine~20parts"]["spec"]["kind"] == "cartesian"
    assert len([r for r in resources.values() if r.get("resource_type") == "guide"]) == 2
    assert resources["pcb/layer-set/signal"]["spec"]["active"] is True
    # Altium has no per-set active-layer read (IPCB_BoardLayerSet: GetName + GetLayers only); hosts up to 1.8.9 sent
    # the board's current layer on every row, so the field is not projected and never becomes an editable spec.
    assert "active_layer_id" not in resources["pcb/layer-set/signal"]["spec"]


def test_layer_set_rows_carry_no_per_set_active_layer_and_the_writer_refuses_one():
    reader = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbDocumentResources.cs").read_text()
    assert '["active_layer_id"] =' not in reader
    assert "PCB_LAYER_SET_ACTIVE_LAYER_UNREADABLE" in reader
    assert "GetState_CurrentLayerV7(board).ID })" not in reader
    codec = (ROOT / "native/managed-plugin/src/Etch.ProviderData/PcbMirrorCodec.cs").read_text()
    assert 'Remove("active_layer_id")' in codec
    mirror = (ROOT / "src/etch_for_altium/pcb_mirror.py").read_text()
    assert 'spec.pop("active_layer_id", None)' in mirror
    from etch_for_altium import etch_errors
    assert "PCB_LAYER_SET_ACTIVE_LAYER_UNREADABLE" in etch_errors.CODES


def test_from_to_resource_keeps_the_xsignal_alias_for_one_release():
    # The design.pcb resource for native From-Tos is "from-to"; "xsignal" stays accepted on input for one release.
    from etch_for_altium import design_plan
    assert {"from-to", "xsignal"} <= design_plan.PROMOTED
    for name in ("pcb-ir.schema.json", "pcb-resource-2.0.0.schema.json"):
        text = (ROOT / "schemas" / name).read_text()
        assert '"from-to"' in text and '"xsignal"' in text
    codec = (ROOT / "native/managed-plugin/src/Etch.ProviderData/PcbMirrorCodec.cs").read_text()
    assert 'Resource(address, "from-to", "observe"' in codec
    apply = (ROOT / "native/managed-plugin/src/Etch.Plugin/DesignPcbStateActions.cs").read_text()
    assert 'CanonicalKind(string? kind) => kind == "xsignal" ? "from-to"' in apply


def test_layer_set_projection_change_is_in_the_provider_fingerprint_of_both_twins():
    # A pull cache-hits on native hash + provider fingerprint + policy hash. The active_layer_id drop changed the
    # projected layer-set rows without changing the fingerprint, so a bundle cached by an older host kept
    # active_layer_id=60, the apply's force-refresh readback dropped it, and the churn check rolled back an
    # adopt-only apply on 5 layer-sets (C04-TEXT5 live, wifi-a). The projection contract must be fingerprinted.
    import re
    from etch_for_altium import pcb_mirror
    codec = (ROOT / "native/managed-plugin/src/Etch.ProviderData/PcbMirrorCodec.cs").read_text()
    mirror = (ROOT / "src/etch_for_altium/pcb_mirror.py").read_text()
    contract = "named-layer-ids-and-active-flag; no-per-set-active-layer-id"
    assert f'["layer_sets"] = "{contract}"' in codec
    assert f'"layer_sets": "{contract}"' in mirror
    cs_version = re.search(r'\["codec"\] = "org\.etch\.pcb-mirror-codec",\s*\["version"\] = "([0-9.]+)"', codec).group(1)
    py_version = re.search(r'"codec": "org\.etch\.pcb-mirror-codec", "version": "([0-9.]+)"', mirror).group(1)
    assert cs_version == py_version == "2.7.1"
    assert pcb_mirror.PROVIDER_FINGERPRINT.startswith("sha256:")
