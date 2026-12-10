"""Free board text, fill and region (C04) as design.pcb resources: pull, plan, readback convergence.

Both twins (Python pcb_mirror/design_plan and the C# ProviderData CLI) run every case.
"""
from __future__ import annotations

import json
import subprocess
from copy import deepcopy
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import build_bundle, qualified_hash
from etch_for_altium.design_plan import build_pcb_plan
from etch_for_altium.pcb_mirror import SNAPSHOT_SCHEMA, VERSION, _free_primitive_ownership_index, project
from providerdata_cli import LAZY_CLI

MIGRATION = qualified_hash({"registry": "board-free-primitive"})
COLLECTION = {"text": "texts", "fill": "fills", "region": "regions"}


def _geometry(family: str, x_nm: int) -> dict:
    if family == "text":
        return {"at_nm": [x_nm, 5_000_000], "text": "REV A", "text_height_nm": 1_524_000, "stroke_width_nm": 254_000,
                "rotation_udeg": 0}
    if family == "fill":
        return {"at_nm": [x_nm, 5_000_000], "width_nm": 2_000_000, "height_nm": 1_000_000, "rotation_udeg": 0}
    return {"name": "", "region_kind": 0, "contours": [{"hole": False, "points_nm": [[x_nm, 0], [x_nm + 1_000_000, 0],
                                                                                  [x_nm + 1_000_000, 1_000_000]]}]}


def _row(family: str, x_nm: int, *, union_index: int = 0, unique_id: str = "", net_name: str | None = None) -> dict:
    return {"unique_id": unique_id, "ownership_index": union_index, "family": family,
            "layer_name": "Top Overlay" if family == "text" else "Top Layer", "locked": False, "net_name": net_name,
            "geometry": _geometry(family, x_nm)}


def _snapshot(rows: list[dict], components: list[dict] | None = None, polygons: list[dict] | None = None,
              layers: list[dict] | None = None) -> dict:
    snapshot = {"schema": SNAPSHOT_SCHEMA, "version": VERSION, "path": "C:/lab/board.PcbDoc", "document_id": "lab-board",
                "native_sha256": qualified_hash({"rows": rows, "components": components, "polygons": polygons}),
                "provider_fingerprint": qualified_hash({"provider": 1}), "free_primitives": rows}
    if components:
        snapshot["components"] = components
    if polygons:
        snapshot["polygons"] = polygons
    if layers:
        snapshot["layers"] = layers
    return snapshot


def _written(resource: dict, unique_id: str) -> dict:
    """The native object the writer leaves for a managed resource: UnionIndex from its address, its spec, the UniqueID
    kept on an in-place update (or a fresh one on create)."""
    spec = resource["spec"]
    family = resource["resource_type"]
    row = _row(family, 0, union_index=_free_primitive_ownership_index(family, resource["address"]), unique_id=unique_id)
    row.update({key: deepcopy(spec[key]) for key in ("layer_name", "locked", "geometry")})
    return row


class Twin:
    def __init__(self, tmp_path: Path, use_cli: bool):
        self.tmp, self.cli, self.count = tmp_path, use_cli, 0

    def _dir(self, name: str) -> Path:
        self.count += 1
        return self.tmp / f"{self.count:02d}-{name}"

    def pull(self, rows: list[dict], prior: Path | None = None, components: list[dict] | None = None,
             polygons: list[dict] | None = None, layers: list[dict] | None = None) -> Path:
        out = self._dir("observed")
        if not self.cli:
            prior_collections = json.loads((prior / "source.json").read_text())["collections"] if prior is not None else None
            source = project(_snapshot(rows, components, polygons, layers), prior_collections)["bundle_input"]
            build_bundle(source, out)
            (out / "source.json").write_text(json.dumps(source))
            return out
        snapshot = self.tmp / f"snapshot-{self.count}.json"
        snapshot.write_text(json.dumps(_snapshot(rows, components, polygons, layers)))
        args = ["project-pcb-snapshot", "--snapshot", snapshot, "--output", out]
        if prior is not None:
            args += ["--prior-manifest", prior / "manifest.json", "--prior-objects", prior]
        result = subprocess.run(["dotnet", str(LAZY_CLI), *map(str, args)], capture_output=True, text=True)
        assert result.returncode == 0, result.stderr
        return out

    def collections(self, root: Path) -> dict:
        from etch_for_altium.design_merkle import read_collections
        return read_collections(root / "manifest.json", root)

    def desired(self, observed: Path, edit) -> Path:
        out = self._dir("desired")
        source = json.loads((observed / "source.json").read_text()) if (observed / "source.json").exists() else None
        if source is None:
            source = project(_snapshot([]))["bundle_input"]
            manifest = json.loads((observed / "manifest.json").read_text())
            source["native"] = manifest["native"]
            source["policy_hash"] = manifest["policy_hash"]
        source["collections"] = deepcopy(self.collections(observed))
        edit(source["collections"])
        source["collections"] = {name: rows for name, rows in source["collections"].items() if rows}
        build_bundle(source, out)
        (out / "source.json").write_text(json.dumps(source))
        return out

    def plan(self, desired: Path, observed: Path) -> dict:
        if not self.cli:
            return build_pcb_plan(desired, observed, MIGRATION)
        out = self.tmp / f"plan-{self.count}.json"
        result = subprocess.run(["dotnet", str(LAZY_CLI), "plan-design-pcb", "--desired-manifest", str(desired / "manifest.json"),
                                 "--desired-objects", str(desired), "--observed-manifest", str(observed / "manifest.json"),
                                 "--observed-objects", str(observed), "--migration-fingerprint", MIGRATION, "--output", str(out)],
                                capture_output=True, text=True)
        assert result.returncode == 0, result.stderr
        return json.loads(out.read_text())


def _ops(plan: dict) -> dict:
    return {row["address"]: row["action"] for row in plan["operations"]}


@pytest.fixture(params=["python", "csharp"])
def twin(request, tmp_path: Path) -> Twin:
    return Twin(tmp_path, request.param == "csharp")


@pytest.mark.parametrize("family", ["text", "fill", "region"])
def test_pulled_free_primitive_is_an_observed_resource_with_a_stable_address(twin: Twin, family: str):
    first = twin.pull([_row(family, 1_000_000, unique_id="ABCD1234", net_name="GND" if family != "text" else None)])
    rows = twin.collections(first)[COLLECTION[family]]
    assert [(row["resource_type"], row["ownership"]) for row in rows] == [(family, "observe")]
    assert rows[0]["address"].startswith(f"pcb/{family}/")
    assert set(rows[0]["spec"]) == {"layer_name", "locked", "geometry"}
    # Moved on the board: the native UniqueID keeps the address.
    again = twin.pull([_row(family, 4_000_000, unique_id="ABCD1234")], prior=first)
    assert [row["address"] for row in twin.collections(again)[COLLECTION[family]]] == [rows[0]["address"]]


def test_sparse_text_edit_plans_one_update_and_its_in_place_readback_converges(twin: Twin):
    observed = twin.pull([_row("text", 1_000_000, unique_id="TEXT0001"), _row("text", 9_000_000, unique_id="TEXT0002")])
    texts = twin.collections(observed)["texts"]
    target = next(row for row in texts if row["spec"]["geometry"]["at_nm"][0] == 1_000_000)

    def edit(collections):
        for row in collections["texts"]:
            if row["address"] == target["address"]:
                row["ownership"] = "managed"
                row["spec"]["geometry"]["text"] = "REV B"
    desired = twin.desired(observed, edit)
    plan = twin.plan(desired, observed)
    assert _ops(plan) == {target["address"]: "update"}
    assert plan["operations"][0]["risk"] == "low-risk"
    edited = next(row for row in twin.collections(desired)["texts"] if row["address"] == target["address"])
    other = next(row for row in texts if row["address"] != target["address"])
    readback = twin.pull([_written(edited, "TEXT0001"), _row("text", 9_000_000, unique_id="TEXT0002")], prior=desired)
    rows = {row["address"]: row for row in twin.collections(readback)["texts"]}
    assert rows[target["address"]]["ownership"] == "managed"
    assert rows[target["address"]]["spec"]["geometry"]["text"] == "REV B"
    assert rows[other["address"]]["ownership"] == "observe"
    assert twin.plan(desired, readback)["operations"] == []


def test_added_fill_plans_one_create_and_its_readback_converges(twin: Twin):
    observed = twin.pull([])
    template = twin.collections(twin.pull([_row("fill", 0)]))["fills"][0]
    added = deepcopy(template) | {"address": "pcb/fill/logo-pad", "ownership": "managed"}
    desired = twin.desired(observed, lambda collections: collections.setdefault("fills", []).append(added))
    plan = twin.plan(desired, observed)
    assert _ops(plan) == {"pcb/fill/logo-pad": "create"}
    readback = twin.pull([_written(twin.collections(desired)["fills"][0], "NEWFILL1")], prior=desired)
    assert [(row["address"], row["ownership"]) for row in twin.collections(readback)["fills"]] == [("pcb/fill/logo-pad", "managed")]
    assert twin.plan(desired, readback)["operations"] == []


def test_dropped_managed_region_deletes_but_a_dropped_observed_text_is_kept(twin: Twin):
    region = _row("region", 0, union_index=_free_primitive_ownership_index("region", "pcb/region/cut"), unique_id="REGN0001")
    observed = twin.pull([region, _row("text", 0, unique_id="TEXT0003")])
    names = {row["resource_type"]: row["address"] for name in ("regions", "texts") for row in twin.collections(observed)[name]}
    assert names["region"] == "pcb/region/u-%08x" % _free_primitive_ownership_index("region", "pcb/region/cut")

    def edit(collections):
        collections["regions"] = []
        collections["texts"] = []
    assert _ops(twin.plan(twin.desired(observed, edit), observed)) == {names["region"]: "delete"}


def test_net_and_identity_only_differences_plan_nothing(twin: Twin):
    owned = _row("fill", 0, union_index=_free_primitive_ownership_index("fill", "pcb/fill/x"), unique_id="FILL0009", net_name="GND")
    observed = twin.pull([owned])

    def edit(collections):
        properties = collections["fills"][0]["altium"]["properties"]
        properties["ownership_index"] = 7
        properties["net_name"] = "VCC"
    assert twin.plan(twin.desired(observed, edit), observed)["operations"] == []


def test_ownership_only_adopt_plans_one_metadata_adopt_op(twin: Twin):
    # ADOPT-NOOP ruling: observe -> managed with the same geometry is a real change (an "adopt" op), never 0 ops.
    observed = twin.pull([_row("region", 0, unique_id="REGN0002")])
    address = twin.collections(observed)["regions"][0]["address"]

    def edit(collections):
        collections["regions"][0]["ownership"] = "managed"
    plan = twin.plan(twin.desired(observed, edit), observed)
    assert [(op["address"], op["action"], [c["path"] for c in op["changes"]]) for op in plan["operations"]] \
        == [(address, "adopt", ["/ownership"])]
    assert plan["operations"][0]["changes"][0]["before"] == "observe"
    assert [row["reason"] for row in plan["blockers"]] == ["exact approval tuple is absent"]


_COMPONENT = {"correlation_key": "source:U1", "source_unique_id": "U1SRC", "source_designator": "U1", "designator": "U1",
              "library_address": "pcb-lib/footprint/SOIC8", "comment": "OPA1656", "side": "top", "at_nm": [10_000_000, 5_000_000],
              "rotation_udeg": 0, "locked": False}


def test_a_declared_managed_component_with_no_change_is_converged_not_an_adopt(twin: Twin):
    # ADOPT-COMPONENT-NOT-STORABLE: a component's ownership is declared per plan (the pull reads every component as
    # observe; no native field stores it), so after a placement apply the second plan must stay empty.
    observed = twin.pull([], components=[_COMPONENT])
    assert twin.collections(observed)["components"][0]["ownership"] == "observe"

    def edit(collections):
        collections["components"][0]["ownership"] = "managed"
    plan = twin.plan(twin.desired(observed, edit), observed)
    assert (plan["operations"], plan["blockers"]) == ([], [])


def test_a_declared_managed_component_move_is_an_update_not_an_adopt_blocker(twin: Twin):
    observed = twin.pull([], components=[_COMPONENT])
    address = twin.collections(observed)["components"][0]["address"]

    def edit(collections):
        collections["components"][0]["ownership"] = "managed"
        collections["components"][0]["spec"]["at_nm"] = [20_000_000, 5_000_000]
    plan = twin.plan(twin.desired(observed, edit), observed)
    assert [(op["address"], op["action"], [c["path"] for c in op["changes"]]) for op in plan["operations"]] \
        == [(address, "update", ["/spec/at_nm/0"])]
    assert not any("ADOPT_NOT_STORABLE" in row["reason"] for row in plan["blockers"])


_POLYGON = {"name": "GND_TOP", "unique_id": "etch:pcb/polygon/gnd-top", "semantic_key": "gnd-top", "layer_id": 1,
            "layer_name": "Top Layer", "net_name": "", "enabled": True, "locked": False, "shelved": False,
            "boundary": [[0, 0], [10_000_000, 0], [10_000_000, 10_000_000], [0, 10_000_000]],
            "pour_settings": {"pour_index": 1}}


def test_a_declared_managed_polygon_and_manager_with_no_change_are_converged_not_adopts(twin: Twin):
    # POLYGON-ADOPT-NOT-STORABLE: the pull reads every polygon and the polygon manager as observe, so "managed" on them is
    # declared per plan (like components); after a pour apply the second plan must stay empty.
    observed = twin.pull([], polygons=[_POLYGON])
    rows = twin.collections(observed)["polygons"]
    assert sorted((row["resource_type"], row["ownership"]) for row in rows) \
        == [("polygon", "observe"), ("polygon-manager", "observe")]

    def edit(collections):
        for row in collections["polygons"]:
            row["ownership"] = "managed"
    plan = twin.plan(twin.desired(observed, edit), observed)
    assert (plan["operations"], plan["blockers"]) == ([], [])


def test_a_declared_managed_polygon_edit_is_an_update_not_an_adopt_blocker(twin: Twin):
    observed = twin.pull([], polygons=[_POLYGON])
    polygon = next(row for row in twin.collections(observed)["polygons"] if row["resource_type"] == "polygon")

    def edit(collections):
        for row in collections["polygons"]:
            row["ownership"] = "managed"
            if row["resource_type"] == "polygon":
                row["spec"]["locked"] = True
    plan = twin.plan(twin.desired(observed, edit), observed)
    assert [(op["address"], op["action"], [c["path"] for c in op["changes"]]) for op in plan["operations"]] \
        == [(polygon["address"], "update", ["/spec/locked"])]
    assert not any("ADOPT_NOT_STORABLE" in row["reason"] for row in plan["blockers"])


def _layer(index: int, layer_id: int, name: str, role: str) -> dict:
    return {"index": index, "layer_id": layer_id, "name": name, "role": role, "copper_thickness_nm": 35_560,
            "plane_net_name": "", "dielectric": {"material": "FR-4", "height_nm": 200_000, "dielectric_constant_ppm": 4_200_000,
                                                 "loss_tangent_ppb": 0, "type": 0, "is_stiffener": False}}


_TWO_LAYER = [_layer(0, 1, "Top Layer", "signal"), _layer(1, 32, "Bottom Layer", "signal")]
_SGGS = [_layer(0, 1, "Top Layer", "signal"), _layer(1, 39, "GND1", "internal-plane"),
         _layer(2, 40, "GND2", "internal-plane"), _layer(3, 32, "Bottom Layer", "signal")]


def test_a_declared_managed_layer_stack_with_no_change_is_converged_not_an_adopt(twin: Twin):
    # STACKUP-FIX1 (B10): the pull reads the layer stack as observe (no native field stores the ownership key), so
    # "managed" on it is declared per plan; with nothing else changed the plan is empty, not an ADOPT_NOT_STORABLE blocker.
    observed = twin.pull([], layers=_TWO_LAYER)
    stack = next(row for rows in twin.collections(observed).values() for row in rows if row["resource_type"] == "layer-stack")
    assert stack["ownership"] == "observe"

    def edit(collections):
        for rows in collections.values():
            for row in rows:
                if row["resource_type"] == "layer-stack":
                    row["ownership"] = "managed"
    plan = twin.plan(twin.desired(observed, edit), observed)
    assert (plan["operations"], plan["blockers"]) == ([], [])


def test_a_managed_two_to_four_layer_stack_update_converges_after_readback(twin: Twin):
    # STACKUP-FIX1 (B10): 2 -> S-G-G-S is an update; after the writer's save the re-pull (observe, 4 layers) must give
    # an empty second plan. A leftover value difference still fails: ownership is declared, layers compare by value.
    from etch_for_altium.design_plan import converged_after_create
    observed = twin.pull([], layers=_TWO_LAYER)

    def edit(collections):
        for rows in collections.values():
            for row in rows:
                if row["resource_type"] == "layer-stack":
                    row["ownership"] = "managed"
                    row["spec"]["layers"] = deepcopy(next(
                        r for rs in twin.collections(written).values() for r in rs
                        if r["resource_type"] == "layer-stack")["spec"]["layers"])
    written = twin.pull([], layers=_SGGS)
    desired = twin.desired(observed, edit)
    first = twin.plan(desired, observed)
    assert [(op["address"], op["action"]) for op in first["operations"]] == [("pcb/layer-stack/physical", "update")]
    assert not any("ADOPT_NOT_STORABLE" in row["reason"] for row in first["blockers"])
    second = twin.plan(desired, written)
    assert (second["operations"], second["blockers"]) == ([], [])
    assert converged_after_create(first, second)
    # Honest ownership: a stack that came back with only 3 layers is still a change, so the apply cannot converge.
    short = twin.pull([], layers=[_SGGS[0], _SGGS[1], _SGGS[3]])
    third = twin.plan(desired, short)
    assert [(op["address"], op["action"]) for op in third["operations"]] == [("pcb/layer-stack/physical", "update")]
    assert not converged_after_create(first, third)


def test_adopt_writes_only_the_union_index_not_the_geometry():
    source = (Path(__file__).resolve().parents[1]
              / "native/managed-plugin/src/Etch.Plugin/PcbFreePrimitiveState.cs").read_text(encoding="utf-8")
    body = source[source.index("internal static void Apply("):source.index("private static JsonObject Properties(")]
    assert "adoptAddresses" in body and "adoptAddresses.Contains(address)" in body, \
        "an adopt op must set the UnionIndex without calling ConfigureGeometry"


def test_a_primitive_in_a_foreign_union_is_refused_before_any_write():
    # A non-zero UnionIndex outside the family's provider namespace (a user union or another etch feature) must refuse
    # the whole apply with FREE_PRIMITIVE_UNION_FOREIGN before BeginModify, geometry or UnionIndex setters run.
    from etch_for_altium.etch_errors import CODES as ERRORS
    source = (Path(__file__).resolve().parents[1]
              / "native/managed-plugin/src/Etch.Plugin/PcbFreePrimitiveState.cs").read_text(encoding="utf-8")
    body = source[source.index("internal static void Apply("):source.index("private static JsonObject Properties(")]
    update = body[body.index("if (byAddress.TryGetValue(address, out var existing))"):]
    check = "if (current != 0 && !PcbMirrorCodec.IsFreePrimitiveOwnershipIndex(family, current))"
    assert check in update, "the update path must classify the current UnionIndex"
    refuse = update.index('throw new ApiException(409, "FREE_PRIMITIVE_UNION_FOREIGN"')
    assert update.index(check) < refuse < update.index("existing.BeginModify();")
    assert refuse < update.index("existing.SetState_UnionIndex(") and refuse < update.index("RoomActions.ConfigureGeometry(")
    assert "FREE_PRIMITIVE_UNION_FOREIGN" in ERRORS
    assert "`FREE_PRIMITIVE_UNION_FOREIGN`" in (Path(__file__).resolve().parents[1] / "docs/ERROR-CODES.md").read_text()
