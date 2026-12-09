from copy import deepcopy
import json

import pytest

from etch_for_altium import library_sparse as sparse
from etch_for_altium.library_state import canonical, content_hash, plan, state_from_observed, validate_bundle

from test_library_state import bundle, resource


def _observed():
    observed = bundle([resource("footprint.r1", 100), resource("footprint.r2", 200), resource("footprint.c1", 300)])
    rows = {r["address"]: r for r in observed["resources"]}   # canonical() sorts and drops unique_id; add after
    rows["footprint.r1"]["spec"]["primitives"] = [{"kind": "pad", "designator": "1", "unique_id": "ABCDEFGHAAAAAAAAAAAAAAAA"},
                                     {"kind": "pad", "designator": "2", "unique_id": "ABCDEFGHABBBBBBBBBBBBBBB"}]
    rows["footprint.r2"]["spec"]["primitives"] = [{"kind": "pad", "designator": "1", "unique_id": "ZZZZZZZZZZZZZZZZZZZZZZZZ"}]
    for error in validate_bundle(observed)["errors"]:          # restamp after adding the primitives
        if error["code"] == "stale-hash":
            observed["content_hash"] = error["expected"]
    return observed


def _patch(observed, selectors=("footprint.r1",), **kw):
    return sparse.patch_document(observed, selectors, base="lib.observed.json", base_hash=content_hash(observed),
                                 library_sha256="f" * 64, **kw)


def test_select_by_address_name_and_glob_without_touching_the_bundle():
    observed = _observed()
    before = json.dumps(observed, sort_keys=True)
    picked = sparse.select(observed, ["footprint.r*"])
    assert [r["address"] for r in picked["resources"]] == ["footprint.r1", "footprint.r2"]
    assert picked["selected_count"] == 2 and picked["resource_count"] == 3
    assert [r["address"] for r in sparse.select(observed, ["c1"])["resources"]] == ["footprint.c1"]
    assert json.dumps(observed, sort_keys=True) == before          # full bundle byte-identical
    with pytest.raises(sparse.SparseError) as error:
        sparse.select(observed, ["footprint.nope"])
    assert error.value.code == "SELECT_NO_MATCH"


def test_short_ids_are_unambiguous_and_map_back():
    observed = _observed()
    rows = sparse.select(observed, ["footprint.r1", "footprint.r2"])["resources"]
    ids = [p["unique_id"] for r in rows for p in r["spec"]["primitives"]]
    assert ids == ["ABCDEFGHA", "ABCDEFGHAB", "ZZZZZZZZ"] or ids == ["ABCDEFGHAA", "ABCDEFGHAB", "ZZZZZZZZ"]
    assert len(set(ids)) == 3 and all(len(i) < 24 for i in ids)
    full = sparse.expand_ids(rows, sparse._unique_ids(observed["resources"], []))
    assert full == sparse.selected_resources(observed, ["footprint.r1", "footprint.r2"])
    with pytest.raises(sparse.SparseError) as error:
        sparse.expand_ids([{"unique_id": "ABCDEFGH"}], sparse._unique_ids(observed["resources"], []))
    assert error.value.code == "SHORT_ID_AMBIGUOUS"


def test_patch_plan_changes_only_named_resources_and_never_deletes():
    observed = _observed()
    prior = state_from_observed(observed, lineage="canary")
    for row in prior["resources"]:
        row.setdefault("lifecycle", {})["prevent_destroy"] = False
    patch = _patch(observed)
    patch["resources"][0]["spec"]["width_pm"] = 150
    # Fail-before: the raw partial bundle as desired state deletes every resource it does not name.
    raw = deepcopy(patch); raw.pop(sparse.PATCH_KEY)
    raw["resources"] = sparse.expand_ids(raw["resources"], sparse._unique_ids(observed["resources"], []))
    raw_actions = {op["address"]: op["action"] for op in plan(canonical(raw), observed, prior, allow_delete=True)["operations"]}
    assert raw_actions["footprint.r2"] == "delete" and raw_actions["footprint.c1"] == "delete"
    merged = sparse.merge_patch(observed, patch, base_hash=content_hash(observed), library_sha256="f" * 64)
    result = plan(canonical(merged), observed, prior, allow_delete=True)
    actions = {op["address"]: op["action"] for op in result["operations"]}
    assert actions == {"footprint.r1": "update", "footprint.r2": "no-op", "footprint.c1": "no-op"}
    assert sparse.patch_violations(result, patch[sparse.PATCH_KEY]["addresses"]) == []
    assert sparse.patch_violations(plan(canonical(raw), observed, prior, allow_delete=True), ["footprint.r1"])
    # Ids were mapped back: the unchanged pads keep their full native unique_ids.
    by_address = {r["address"]: r for r in merged["resources"]}
    assert by_address["footprint.r1"]["spec"]["primitives"][0]["unique_id"] == "ABCDEFGHAAAAAAAAAAAAAAAA"


def test_patch_new_address_is_a_create_and_stale_base_is_refused():
    observed = _observed()
    patch = _patch(observed)
    patch["resources"].append(resource("footprint.new", 5))
    merged = sparse.merge_patch(observed, patch, base_hash=content_hash(observed), library_sha256="f" * 64)
    assert [r["address"] for r in merged["resources"]][-1] == "footprint.new" and len(merged["resources"]) == 4
    for kw, code in (({"base_hash": "sha256:" + "0" * 64}, "PATCH_BASE_STALE"),
                     ({"library_sha256": "0" * 64}, "PATCH_BASE_STALE")):
        with pytest.raises(sparse.SparseError) as error:
            sparse.merge_patch(observed, patch, **kw)
        assert error.value.code == code
    unbound = deepcopy(patch); unbound[sparse.PATCH_KEY]["library_sha256"] = None
    with pytest.raises(sparse.SparseError) as error:
        sparse.merge_patch(observed, unbound)
    assert error.value.code == "PATCH_BINDING_MISSING"
    assert sparse.is_patch(patch) and not sparse.is_patch(observed)
