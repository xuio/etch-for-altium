from copy import deepcopy

import pytest

from etch_for_altium.library_state import (
    ADOPTION_SCHEMA, BUNDLE_SCHEMA, LOSS_SCHEMA, VERSION, adopt_observed, canonical, content_hash, generator_source,
    move_state_address, plan, plan_review_html, pm_to_tcoord, semantic_diff, state_from_observed, tcoord_to_pm,
    validate, validate_bundle, validate_layer_profile, semantic_step_hash,
)


def bundle(resources=None, blockers=None):
    blockers = blockers or []
    return canonical({
        "schema": BUNDLE_SCHEMA, "version": VERSION, "library_kind": "PcbLib",
        "library_name": "canary", "coordinate_system": {"linear_unit": "pm", "angle_encoding": "round-trip-decimal-string"},
        "layer_profile": {"schema": "org.etch.library-layer-profile", "version": VERSION,
                          "id": "test", "roles": {"assembly.top": "Mechanical 1"}, "ambiguities": []},
        "resources": resources or [], "assets": [],
        "loss_report": {"schema": LOSS_SCHEMA, "version": VERSION,
                        "complete": not blockers, "blockers": blockers},
    })


def resource(address="footprint.r1", width=100):
    return {"address": address, "kind": "footprint", "name": address.split(".")[-1],
            "ownership": "managed", "spec": {"width_pm": width, "altium": {"properties": {"Moveable": True}}}}


def test_exact_tcoord_picometre_contract():
    assert tcoord_to_pm(1) == 2540
    assert tcoord_to_pm(-5) == -12700
    assert pm_to_tcoord(2540) == 1
    with pytest.raises(ValueError): pm_to_tcoord(1)


def test_track_endpoint_order_is_not_semantic():
    forward = {"kind": "track", "x1_internal": -10, "y1_internal": -20,
               "x2_internal": -10, "y2_internal": 20, "width_internal": 5}
    reversed_track = {"kind": "track", "x1_internal": -10, "y1_internal": 20,
                      "x2_internal": -10, "y2_internal": -20, "width_internal": 5}
    assert content_hash(forward) == content_hash(reversed_track)


def test_bundle_validation_is_fail_closed_on_loss():
    complete = bundle([resource()])
    assert validate_bundle(complete, require_complete=True)["managed"]
    incomplete = bundle([resource()], [{"id": "b1", "code": "unknown-object", "resource": "footprint.r1", "message": "native object is unregistered"}])
    assert not validate_bundle(incomplete, require_complete=True)["valid"]


def test_plan_is_empty_then_exactly_one_update():
    desired = bundle([resource()]); observed = deepcopy(desired)
    first = plan(desired, observed)
    assert [item["action"] for item in first["operations"]] == ["no-op"]
    changed = bundle([resource(width=101)])
    second = plan(changed, observed, state_from_observed(observed, lineage="test"))
    assert [item["action"] for item in second["operations"]] == ["update"]
    assert semantic_diff(desired, changed)["changes"] == [{"path": "$.resources[0].spec.width_pm", "before": 100, "after": 101}]


def test_conflict_and_delete_protection():
    old = bundle([resource(width=100)]); state = state_from_observed(old, lineage="test")
    desired = bundle([resource(width=101)]); observed = bundle([resource(width=102)])
    assert plan(desired, observed, state)["operations"][0]["action"] == "conflict"
    assert plan(bundle([]), old, state)["operations"][0]["action"] == "blocked"
    assert plan(bundle([]), old, state, allow_delete=True)["operations"][0]["action"] == "blocked"
    state["resources"][0]["lifecycle"] = {"prevent_destroy": False}
    assert plan(bundle([]), old, state, allow_delete=True)["operations"][0]["action"] == "delete"


def test_ignore_changes_is_applied_to_plan_and_materialized_spec():
    observed = bundle([resource(width=100)])
    desired_resource = resource(width=101)
    desired_resource["lifecycle"] = {"ignore_changes": ["/width_pm"]}
    desired = bundle([desired_resource])
    proposed = plan(desired, observed, state_from_observed(observed, lineage="test"))
    assert proposed["operations"][0]["action"] == "no-op"
    assert proposed["operations"][0]["after_hash"] == proposed["operations"][0]["before_hash"]


def test_electrical_change_requires_exact_hash_bound_approval():
    old_resource = resource()
    old_resource["spec"]["primitives"] = [{"kind": "pad", "designator": "1", "hole_size_internal": 0}]
    old = bundle([old_resource]); state = state_from_observed(old, lineage="test")
    desired_resource = deepcopy(old_resource); desired_resource["spec"]["primitives"][0]["designator"] = "2"
    desired = bundle([desired_resource])
    blocked = plan(desired, old, state)
    operation = blocked["operations"][0]
    assert operation["action"] == "blocked" and operation["risks"] == ["pad-designator"]
    approval = operation["required_approvals"][0]
    approved = plan(desired, old, state, approvals=[approval])
    assert approved["operations"][0]["action"] == "update"
    stale = deepcopy(approval); stale["after_hash"] = "sha256:" + "0" * 64
    assert plan(desired, old, state, approvals=[stale])["operations"][0]["action"] == "blocked"


def test_pad_number_permutation_preserving_name_set_is_electrical_risk():
    old_resource = resource()
    old_resource["spec"]["primitives"] = [
        {"kind": "pad", "designator": "1", "x_internal": -100, "y_internal": 0},
        {"kind": "pad", "designator": "2", "x_internal": 100, "y_internal": 0},
    ]
    observed = bundle([old_resource])
    desired_resource = deepcopy(old_resource)
    for pad in desired_resource["spec"]["primitives"]:
        pad["designator"] = "2" if pad["designator"] == "1" else "1"
    proposed = plan(bundle([desired_resource]), observed,
                    state_from_observed(observed, lineage="test"))
    operation = proposed["operations"][0]
    assert operation["action"] == "blocked"
    assert operation["risks"] == ["pad-designator"]
    approved = plan(bundle([desired_resource]), observed,
                    state_from_observed(observed, lineage="test"),
                    approvals=operation["required_approvals"])
    assert approved["operations"][0]["action"] == "update"


def test_drilled_pad_risk_signature_is_canonical_json_not_host_tuple():
    old_resource=resource();old_resource["spec"]["primitives"]=[{"kind":"pad","designator":"1","hole_size_internal":100,"plated":True}]
    desired_resource=deepcopy(old_resource);desired_resource["spec"]["primitives"][0]["hole_size_internal"]=110
    observed=bundle([old_resource]);proposed=plan(bundle([desired_resource]),observed,state_from_observed(observed,lineage="test"))
    assert proposed["operations"][0]["action"]=="blocked"
    assert "drill" in proposed["operations"][0]["risks"]


def test_layer_profile_change_is_state_only_and_approval_gated():
    observed = bundle([resource()]); state = state_from_observed(observed, lineage="test")
    desired = deepcopy(observed); desired["layer_profile"]["roles"]["assembly.top"] = "Mechanical 13"; desired = canonical(desired)
    # The observed profile is supplied using the desired mapping by the native
    # refresh; prior state is what makes the policy transition reviewable.
    current = deepcopy(observed); current["layer_profile"] = deepcopy(desired["layer_profile"]); current = canonical(current)
    blocked = plan(desired, current, state)
    layer_op = next(item for item in blocked["operations"] if item["address"] == "library.layer_profile")
    assert layer_op["action"] == "blocked" and layer_op["risks"] == ["layer-role"]
    approved = plan(desired, current, state, approvals=layer_op["required_approvals"])
    assert next(item for item in approved["operations"] if item["address"] == "library.layer_profile")["action"] == "state-update"


def test_imported_and_observed_ownership_never_mutate_native_state():
    observed = bundle([resource(width=102)])
    for mode in ("imported", "observe"):
        desired, state, report = adopt_observed(observed, lineage="test", path="x.PcbLib",
                                                native_sha256="a"*64, asset_directory="assets", ownership=mode)
        desired["resources"][0]["spec"]["width_pm"] = 101; desired = canonical(desired)
        operation = plan(desired, observed, state)["operations"][0]
        assert operation["action"] == "preserve"
        assert operation["reason"] == f"ownership mode {mode}"
        assert report["schema"] == ADOPTION_SCHEMA and report["native_mutations"] == 0
        assert validate(report)["valid"]


def test_adoption_supports_explicit_mixed_ownership_and_rejects_unknown_addresses():
    observed = bundle([resource("footprint.a"), resource("footprint.b")])
    desired, state, report = adopt_observed(
        observed, lineage="test", path="x.PcbLib", native_sha256="a"*64, asset_directory="assets", ownership="imported",
        ownership_overrides={"footprint.a": "managed", "footprint.b": "observe"})
    assert [item["ownership"] for item in desired["resources"]] == ["managed", "observe"]
    assert [item["ownership"] for item in state["resources"]] == ["managed", "observe"]
    assert report["ownership_counts"] == {"managed": 1, "imported": 0, "observe": 1}
    with pytest.raises(ValueError, match="not observed"):
        adopt_observed(observed, lineage="test", path="x.PcbLib", native_sha256="a"*64,
                       asset_directory="assets", ownership_overrides={"footprint.missing": "managed"})


def test_nonmanaged_resource_cannot_be_created_or_moved():
    imported = resource(); imported["ownership"] = "imported"
    create_plan = plan(bundle([imported]), bundle([]))
    assert create_plan["blockers"][0]["reason"] == "ownership mode imported requires an existing native resource"
    old = bundle([resource("footprint.old")]); target = resource("footprint.new"); target["ownership"] = "observe"
    desired = bundle([target]); desired["moved"] = [{"from": "footprint.old", "to": "footprint.new"}]; desired = canonical(desired)
    assert plan(desired, old)["blockers"][0]["reason"] == "moved target is not managed"


def test_generator_source_binds_runtime_and_inputs():
    row = generator_source(generator="ipc-compliant-footprint", inputs={"density": "high"},
                           capability_fingerprint="managed-worker:abc", baseline_bundle_hash=content_hash(bundle()))
    changed = generator_source(generator="ipc-compliant-footprint", inputs={"density": "low"},
                               capability_fingerprint="managed-worker:abc", baseline_bundle_hash=content_hash(bundle()))
    assert row["cache_key"] != changed["cache_key"]
    assert validate(row)["valid"]


def test_state_and_plan_documents_use_schema_specific_validation():
    observed=bundle([resource()]);state=state_from_observed(observed,lineage="test")
    proposed=plan(observed,observed,state)
    assert validate(state)["valid"] and validate(proposed)["valid"]


def test_apply_receipt_uses_schema_specific_validation():
    from etch_for_altium.library_state import RECEIPT_SCHEMA
    receipt=canonical({"schema":RECEIPT_SCHEMA,"version":VERSION,"status":"converged","path":"x.PcbLib",
        "desired_hash":"sha256:"+"a"*64,"observed_hash_before":"sha256:"+"b"*64,
        "observed_hash_after":"sha256:"+"a"*64,"native_sha256_before":"d"*64,"native_sha256_after":"d"*64,"plan_hash":"sha256:"+"c"*64,
        "state_hash":"sha256:"+"e"*64,"state_lineage":"test","state_serial":1,
        "journal_path":None,"native_result":{},"applied_utc":"2026-01-01T00:00:00Z"})
    assert validate(receipt)["valid"]


def test_state_lineage_serial_advances_on_state_move():
    state=state_from_observed(bundle([resource("footprint.old")]),lineage="lineage-a",serial=7)
    moved=move_state_address(state,"footprint.old","footprint.new")
    assert moved["lineage"]=="lineage-a" and moved["serial"]==8
    assert moved["previous_state_hash"]==state["content_hash"]


def test_provider_local_model_paths_do_not_create_semantic_drift():
    left = resource()
    left["spec"]["primitives"] = [{"kind": "component-body", "model_sha256": "a" * 64,
                                      "model_path": r"C:\stage-a\body.step"}]
    right = deepcopy(left)
    right["spec"]["primitives"][0]["model_path"] = r"D:\stage-b\body.step"
    assert content_hash(left["spec"]) == content_hash(right["spec"])


def test_altium_model_checksum_does_not_create_semantic_drift():
    left = resource()
    left["spec"]["primitives"] = [{"kind": "component-body", "model_sha256": "a" * 64,
                                      "model_checksum": "3996285845"}]
    right = deepcopy(left)
    right["spec"]["primitives"][0]["model_checksum"] = "228213014"
    assert content_hash(left["spec"]) == content_hash(right["spec"])


def test_native_primitive_enumeration_order_does_not_create_semantic_drift():
    left = resource()
    left["spec"]["primitives"] = [
        {"kind": "track", "unique_id": "track:b", "width_internal": 20},
        {"kind": "pad", "unique_id": "pad:a", "x_internal": 10},
    ]
    right = deepcopy(left)
    right["spec"]["primitives"].reverse()
    assert content_hash(left["spec"]) == content_hash(right["spec"])


def test_runtime_primitive_ids_do_not_create_semantic_drift():
    left = resource(); left["spec"]["primitives"] = [
        {"kind": "track", "unique_id": "native-a", "width_internal": 20},
    ]
    right = deepcopy(left); right["spec"]["primitives"][0]["unique_id"] = "native-b"
    assert content_hash(left["spec"]) == content_hash(right["spec"])


def test_explicit_move_plans_one_move_and_state_mv_is_collision_safe():
    old = bundle([resource("footprint.old")]); state = state_from_observed(old, lineage="test")
    desired = bundle([resource("footprint.new")]); desired["moved"] = [
        {"from": "footprint.old", "to": "footprint.new"},
    ]; desired = canonical(desired)
    proposed = plan(desired, old, state)
    changed = [item for item in proposed["operations"] if item["action"] != "no-op"]
    assert changed == [{
        "address": "footprint.new", "from_address": "footprint.old",
        "from_name": "old", "name": "new", "action": "move",
        "reason": "explicit moved declaration",
        "before_hash": content_hash(old["resources"][0]["spec"]),
        "after_hash": content_hash(desired["resources"][0]["spec"]),
        "risks": [], "required_approvals": [], "property_changes": [],
    }]
    moved = move_state_address(state, "footprint.old", "footprint.new")
    assert [item["address"] for item in moved["resources"]] == ["footprint.new"]
    with pytest.raises(ValueError): move_state_address(moved, "footprint.new", "footprint.new")


def test_move_cannot_bypass_electrical_approval():
    source=resource("footprint.old");source["spec"]["primitives"]=[{"kind":"pad","designator":"1","hole_size_internal":0}]
    target=deepcopy(source);target["address"]="footprint.new";target["name"]="new";target["spec"]["primitives"][0]["designator"]="A1"
    observed=bundle([source]);desired=bundle([target]);desired["moved"]=[{"from":"footprint.old","to":"footprint.new"}];desired=canonical(desired)
    blocked=plan(desired,observed,state_from_observed(observed,lineage="test"));operation=blocked["operations"][0]
    assert operation["action"]=="blocked" and operation["risks"]==["pad-designator"]
    approved=plan(desired,observed,state_from_observed(observed,lineage="test"),approvals=operation["required_approvals"])
    assert approved["operations"][0]["action"]=="move"


def test_plan_exposes_property_level_review_and_changed_render_targets():
    old=resource();old["spec"]["description"]="before";old["spec"]["primitives"]=[{"kind":"track","width_internal":20}]
    new=deepcopy(old);new["spec"]["description"]="after";new["spec"]["primitives"][0]["width_internal"]=21
    observed=bundle([old]);desired=bundle([new]);proposed=plan(desired,observed,state_from_observed(observed,lineage="test"))
    operation=proposed["operations"][0]
    assert operation["action"]=="update"
    assert {item["path"] for item in operation["property_changes"]}=={"$/description","$/primitives/0/width_internal"}
    assert proposed["summary"]=={
        "operation_count":1,"change_count":1,"blocker_count":0,"electrical_risk_count":0,
        "property_change_count":2,"render_targets":{"before":["r1"],"after":["r1"]},
    }
    review=plan_review_html(proposed,{"content_hash":"sha256:"+"1"*64,"render_targets":["part"]})
    assert "$/description" in review and "Electrical risk" in review and "rendered 1 affected resources" in review


def test_ambiguous_or_colliding_move_fails_closed():
    old = bundle([resource("footprint.old"), resource("footprint.new")])
    desired = bundle([resource("footprint.new")]); desired["moved"] = [
        {"from": "footprint.old", "to": "footprint.new"},
    ]; desired = canonical(desired)
    proposed = plan(desired, old)
    assert proposed["blockers"][0]["reason"] == "moved source/target address collision"


def test_applied_move_declaration_is_inert_and_target_is_compared_normally():
    prior = state_from_observed(bundle([resource("footprint.old")]), lineage="test")
    desired = bundle([resource("footprint.new")]); desired["moved"] = [
        {"from": "footprint.old", "to": "footprint.new"},
    ]; desired = canonical(desired)
    observed = bundle([resource("footprint.new")])
    proposed = plan(desired, observed, prior)
    assert proposed["blockers"] == []
    assert [(item["address"], item["action"]) for item in proposed["operations"]] == [
        ("footprint.new", "no-op"),
    ]


def test_native_equivalent_angle_encodings_do_not_create_semantic_drift():
    left = {"rotation_deg": "-270", "start_deg": "0", "end_deg": "3.6E+2",
            "model_rotation": ["-180", "0", "360"]}
    right = {"rotation_deg": "90", "start_deg": "0", "end_deg": "360",
             "model_rotation": ["180", "0", "360"]}
    assert content_hash(left) == content_hash(right)


def test_native_full_circle_arc_encodings_do_not_create_semantic_drift():
    for angle in ("0", "90", "180"):
        desired = {"primitives": [{"kind": "arc", "start_deg": angle, "end_deg": angle}]}
        observed = {"primitives": [{"kind": "arc", "start_deg": "0", "end_deg": "360"}]}
        assert content_hash(desired) == content_hash(observed)


def test_schlib_native_save_invariants_do_not_create_semantic_drift():
    desired = {
        "implementations": [{"map_as_string": "(8:8),(1:1),(3:3)"}],
        "primitives": [
            {"unique_id": "sch-1", "kind": "designator", "read_only_state": 0},
            {"unique_id": "sch-2", "kind": "parameter", "name": "Comment", "area_color": 0},
        ],
    }
    observed = {
        "implementations": [{"map_as_string": "(3:3),(8:8),(1:1)"}],
        "primitives": [
            {"unique_id": "sch-1", "kind": "designator", "read_only_state": 1},
            {"unique_id": "sch-2", "kind": "parameter", "name": "Comment", "area_color": 12632256},
        ],
    }
    assert content_hash(desired) == content_hash(observed)


def test_source_snapshot_is_hash_bound_and_propagated_to_plan_and_state():
    snapshot={"vcs":"git","commit":"2a236865ed956b07a0bbe83136bdcdf09d3850fe",
              "source_root":"libs"}
    desired=bundle([resource()]);desired["source_snapshot"]=snapshot;desired=canonical(desired)
    observed=bundle([resource()])
    proposed=plan(desired,observed)
    assert proposed["source_snapshot"] == snapshot
    assert proposed["desired_hash"] == content_hash(desired)
    adopted=deepcopy(observed);adopted["source_snapshot"]=snapshot;adopted=canonical(adopted)
    assert state_from_observed(adopted,lineage="test")["source_snapshot"] == snapshot


def test_semantic_step_hash_ignores_native_export_writer_artifacts():
    first = """ISO-10303-21;\nFILE_NAME('shape','2026-08-17T20:00:00',('A'),('B'),'P','S','');\n#1=MANIFOLD_SOLID_BREP('',#2);\n#3=NEXT_ASSEMBLY_USAGE_OCCURRENCE('462','pin1','',#4,#5,$);\n#6=MECHANICAL_DESIGN_GEOMETRIC_PRESENTATION_REPRESENTATION('',(#7),#8);\n#7=STYLED_ITEM('color',(#9),#1);\nENDSEC;\n"""
    second = first.replace("20:00:00", "21:00:00").replace("'462'", "'485'").replace("(#7)", "(#7,#10)")
    assert semantic_step_hash(first) == semantic_step_hash(second)
    assert semantic_step_hash(first) != semantic_step_hash(first.replace("MANIFOLD_SOLID_BREP", "SHELL_BASED_SURFACE_MODEL"))


def test_semantic_step_hash_ignores_native_entity_line_reflow():
    first = "#1=NEXT_ASSEMBLY_USAGE_OCCURRENCE('7','part','',#2,#3,$);\n#4=MANIFOLD_SOLID_BREP('a b',#5);\n"
    second = "#1 = NEXT_ASSEMBLY_USAGE_OCCURRENCE( '99', 'part', '', #2,\n #3, $ ); #4 = MANIFOLD_SOLID_BREP('a b', #5);"
    assert semantic_step_hash(first) == semantic_step_hash(second)


def test_semantic_step_hash_matches_dotnet_utf8_replacement_for_legacy_headers():
    payload = b"ISO-10303-21;\nFILE_DESCRIPTION(('vendor \x91 model'),'2;1');\nENDSEC;\n"
    replacement = payload.decode("utf-8", errors="replace")
    assert semantic_step_hash(payload) == semantic_step_hash(replacement)


def test_schematic_polyline_solid_is_a_canonical_native_invariant():
    source = {"kind": "polyline", "vertices_internal": [[0, 0], [1, 0]], "solid": False}
    assert canonical(source)["solid"] is True


def test_autopositioned_schematic_text_coordinate_is_derived_native_state():
    first = {"kind": "parameter", "name": "Comment", "autoposition": True,
             "at_internal": [0, -2_000_000], "value": "R"}
    moved = {**first, "at_internal": [0, -3_000_000]}
    assert content_hash(first) == content_hash(moved)
    assert "at_internal" not in canonical(first)
    fixed = {**first, "autoposition": False}
    assert content_hash(fixed) != content_hash({**fixed, "at_internal": [0, -3_000_000]})


def test_url_parameter_color_is_an_ad26_native_invariant():
    source = {"kind": "parameter", "name": "Source", "value": "https://example.invalid", "color": 0}
    native = {**source, "color": 8388608}
    assert content_hash(source) == content_hash(native)
    assert canonical(source)["color"] == 8388608


def test_semantic_font_spec_supersedes_document_local_font_id():
    spec = {"name": "Times New Roman", "size_internal": 12, "rotation": 0,
            "underline": False, "italic": False, "bold": False, "strikeout": False}
    first = {"kind": "parameter", "font_id": 4, "font_spec": spec}
    second = {**first, "font_id": 6}
    assert content_hash(first) == content_hash(second)
    assert "font_id" not in canonical(first)


def test_layer_profile_requires_explicit_resolution_for_ambiguity():
    profile = {"schema": "org.etch.library-layer-profile", "version": VERSION,
               "id": "test", "roles": {"assembly.top": "Mechanical13"},
               "ambiguities": [{"role": "assembly.top", "candidates": ["Mechanical1", "Mechanical13"],
                                  "selected": "Mechanical13", "rationale": "project source convention"}]}
    assert validate_layer_profile(profile, require_assembly=True) == []
    profile["ambiguities"][0]["selected"] = "Mechanical1"
    assert {item["code"] for item in validate_layer_profile(profile, require_assembly=True)} == {"role-selection-mismatch"}
