from copy import deepcopy
import json
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import build_bundle, qualified_hash
from etch_for_altium.design_plan import LOSS_TANGENT_UNWRITABLE, _unwritable_change, approval_ledger, approval_request, build_pcb_plan
from etch_for_altium.pcb_mirror import project
from monorepo_files import require  # noqa: E402


ROOT = Path(__file__).resolve().parents[1]
SNAPSHOT = ROOT / "tests/fixtures/receipts/etch-d3-m4-pcb-native-snapshot.json"
MIGRATION = qualified_hash({"registry": "m7-crosscheck"})


def _bundles(tmp_path: Path):
    snapshot = json.loads(require(SNAPSHOT).read_text())
    snapshot["routes"] = []  # the old evidence route has only one correlatable endpoint
    source = project(snapshot)["bundle_input"]
    assert source["loss_report"]["complete"]
    build_bundle(source, tmp_path / "observed")
    desired = deepcopy(source)
    stack = desired["collections"]["layer-stacks"][0]
    stack["ownership"] = "managed"
    stack["spec"]["layers"][0]["copper_thickness_nm"] += 2_540
    build_bundle(desired, tmp_path / "desired")
    return desired


def test_independent_pcb_plan_is_stable_top_approval_and_exact_delta(tmp_path: Path):
    _bundles(tmp_path)
    plan = build_pcb_plan(tmp_path / "desired", tmp_path / "observed", MIGRATION)
    assert plan["content_hash"] == "sha256:2521452762070741d2eb3148c51cb3cf88f9196c3e547eb33c3ffc99059cc758"
    assert plan["summary"] == {
        "operation_count": 1, "change_count": 1, "blocker_count": 1,
        "approval_count": 0, "affected_addresses": ["pcb/layer-stack/physical"],
    }
    operation = plan["operations"][0]
    assert operation["risk"] == "top"
    assert operation["changes"] == [{
        "path": "/spec/layers/0/copper_thickness_nm", "before": 35_560, "after": 38_100,
    }]
    request = approval_request(plan)
    assert request["content_hash"] == "sha256:72eefd833846b7ab3ebc857555cb71f20ff89f0163352cf5d243c19735f53572"
    approved = build_pcb_plan(tmp_path / "desired", tmp_path / "observed", MIGRATION, request["approvals"])
    assert approved["blockers"] == [] and approved["summary"]["approval_count"] == 1
    assert approved["content_hash"] == "sha256:c982adebcf5ced42c6d7f94ca0863f1ab46e2d61efe9caadb27f377bb8a07e22"
    ledger = approval_ledger(request, "candidate-gate")
    assert ledger["request_plan_hash"] == plan["content_hash"]
    assert ledger["approvals"] == request["approvals"]


def test_plan_fails_closed_on_loss_or_unpromoted_resource(tmp_path: Path):
    desired = _bundles(tmp_path)
    loss = deepcopy(desired)
    loss["loss_report"] = {
        "schema": "org.etch.design-loss-report", "version": "2.0.0", "complete": False,
        "blockers": [{"code": "TEST"}], "reviewed_observe_only": [],
    }
    build_bundle(loss, tmp_path / "lossy")
    with pytest.raises(ValueError, match="nonempty loss report"):
        build_pcb_plan(tmp_path / "lossy", tmp_path / "observed", MIGRATION)

    unpromoted = deepcopy(desired)
    rule = unpromoted["collections"]["rules"][0]
    rule["ownership"] = "managed"
    rule["spec"]["enabled"] = not rule["spec"]["enabled"]
    build_bundle(unpromoted, tmp_path / "unpromoted")
    plan = build_pcb_plan(tmp_path / "unpromoted", tmp_path / "observed", MIGRATION)
    assert any("exact approval tuple is absent" == row["reason"] and row["address"] == rule["address"] for row in plan["blockers"])

    unsupported = deepcopy(desired)
    rule = unsupported["collections"]["rules"][0]
    rule["ownership"] = "managed"
    rule["spec"]["rule_kind"] = "eRule_RoutingTopology"
    build_bundle(unsupported, tmp_path / "unsupported")
    plan = build_pcb_plan(tmp_path / "unsupported", tmp_path / "observed", MIGRATION)
    assert any("writer not promoted for resource_type=rule" == row["reason"] for row in plan["blockers"])

    generated = deepcopy(desired)
    cls = next(row for row in generated["collections"]["classes"] if not row["spec"]["generated"])
    cls["ownership"] = "managed"
    cls["spec"]["generated"] = True
    build_bundle(generated, tmp_path / "generated")
    plan = build_pcb_plan(tmp_path / "generated", tmp_path / "observed", MIGRATION)
    assert any("writer not promoted for resource_type=class" == row["reason"] for row in plan["blockers"])


def test_keepouts_are_electrical_risk_and_a_managed_replace_collection(tmp_path: Path):
    snapshot = json.loads(require(SNAPSHOT).read_text())
    snapshot["routes"] = []
    source = project(snapshot)["bundle_input"]
    def keepout(address: str, x_nm: int) -> dict:
        return {
            "schema": "org.etch.pcb-resource", "version": "2.0.0", "address": address,
            "resource_type": "keepout", "ownership": "observe",
            "spec": {"family": "track", "source_mode": "keepout-layer", "keepout_class": "routing",
                     "layer_id": 56, "layer_name": "Keep-Out Layer", "locked": False,
                     "geometry": {"start_nm": [x_nm, 0], "end_nm": [x_nm + 1_000_000, 0], "width_nm": 254_000}},
            "altium": {"object_kind": "IPCB_Primitive keepout", "round_trip_required": True,
                       "properties": {"ownership_index": 0, "native_unique_id": "native-" + address}},
        }
    source["collections"]["keepouts"] = [keepout("pcb/keepout/retained", 0), keepout("pcb/keepout/retired", 2_000_000)]
    build_bundle(source, tmp_path / "observed")
    desired = deepcopy(source)
    desired["collections"]["keepouts"][0]["ownership"] = "managed"
    desired["collections"]["keepouts"][0]["spec"]["geometry"]["width_nm"] += 2_540
    desired["collections"]["keepouts"] = desired["collections"]["keepouts"][:1]
    build_bundle(desired, tmp_path / "desired")
    plan = build_pcb_plan(tmp_path / "desired", tmp_path / "observed", MIGRATION)
    operations = {row["address"]: row for row in plan["operations"]}
    assert operations["pcb/keepout/retained"]["risk"] == "electrical-risk"
    assert operations["pcb/keepout/retired"]["action"] == "delete"
    assert operations["pcb/keepout/retired"]["risk"] == "electrical-risk"


def test_polygon_reorder_is_one_document_resource_and_never_polygon_churn(tmp_path: Path):
    snapshot = json.loads(require(SNAPSHOT).read_text())
    snapshot["routes"] = []
    for index, polygon in enumerate(snapshot["polygons"], 1):
        polygon.setdefault("pour_settings", {})["pour_index"] = index
    source = project(snapshot)["bundle_input"]
    build_bundle(source, tmp_path / "observed")

    desired = deepcopy(source)
    manager = next(row for row in desired["collections"]["polygons"]
                   if row["address"] == "pcb/polygon-manager/main")
    manager["ownership"] = "managed"
    manager["spec"]["order"].reverse()
    build_bundle(desired, tmp_path / "desired")

    plan = build_pcb_plan(tmp_path / "desired", tmp_path / "observed", MIGRATION)
    assert [row["address"] for row in plan["operations"]] == ["pcb/polygon-manager/main"]
    assert plan["operations"][0]["risk"] == "electrical-risk"
    assert [row["path"] for row in plan["operations"][0]["changes"]] == [
        "/spec/order/0", "/spec/order/1",
    ]
    assert [row["after"] for row in plan["operations"][0]["changes"]] == manager["spec"]["order"]
    observed_polygons = {row["address"]: qualified_hash(row) for row in source["collections"]["polygons"]
                         if row["resource_type"] == "polygon"}
    desired_polygons = {row["address"]: qualified_hash(row) for row in desired["collections"]["polygons"]
                        if row["resource_type"] == "polygon"}
    assert desired_polygons == observed_polygons



def _row(layer_id: int, loss: int | None) -> dict:
    return {"layer_id": layer_id, "name": f"L{layer_id}", "dielectric": None if loss is None else {"loss_tangent_ppb": loss}}


def test_a_loss_tangent_change_is_unwritable_and_blocks_the_plan():
    """Altium keeps a dielectric's loss tangent after the setter (live: read back 0 after writing 0.02), so the plan
    blocks it instead of an apply that rolls back on a non-empty second plan."""
    fine = [{"path": "/spec/layers/2/dielectric/loss_tangent_ppb", "before": 0, "after": 20_000_000}]
    assert _unwritable_change("layer-stack", fine) == LOSS_TANGENT_UNWRITABLE
    assert _unwritable_change("rule", fine) is None
    coarse = [{"path": "/spec/layers", "before": [_row(1, 0), _row(32, None)],
               "after": [_row(1, 0), _row(39, 15_000_000), _row(32, None)]}]
    assert _unwritable_change("layer-stack", coarse) == LOSS_TANGENT_UNWRITABLE


def test_a_layer_count_change_keeping_loss_tangents_is_writable():
    kept = [{"path": "/spec/layers", "before": [_row(1, 20_000_000), _row(32, None)],
             "after": [_row(1, 20_000_000), _row(39, 0), _row(2, 0), _row(32, None)]}]
    assert _unwritable_change("layer-stack", kept) is None
    other = [{"path": "/spec/layers/0/copper_thickness_nm", "before": 35_560, "after": 38_100}]
    assert _unwritable_change("layer-stack", other) is None

def test_the_csharp_planner_has_the_same_loss_tangent_rule():
    source = (ROOT / "native/managed-plugin/src/Etch.ProviderData/DesignPlanCore.cs").read_text()
    assert "var unwritable = UnwritableChange(resourceType, changes);" in source
    assert "loss_tangent_ppb is not writable through Altium's API (the dielectric keeps its old loss tangent); keep the observed value and set it in Altium's Layer Stack Manager" in source
    assert LOSS_TANGENT_UNWRITABLE == ("loss_tangent_ppb is not writable through Altium's API (the dielectric keeps its old "
                                       "loss tangent); keep the observed value and set it in Altium's Layer Stack Manager")
