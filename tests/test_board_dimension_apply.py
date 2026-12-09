"""PCB dimensions are design.pcb desired state: an added, modified or deleted dimension plans exactly one operation and its
save/reopen readback (the native snapshot the writer leaves behind, with the UnionIndex it stamps from the address) plans
empty. Pulled native dimensions are observed; footprint dimensions are never deleted. Each cycle runs through the Python
twins and the C# ProviderDataCli."""
from __future__ import annotations

import json
import subprocess
from copy import deepcopy
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import build_bundle, qualified_hash
from etch_for_altium.design_plan import build_pcb_plan
from etch_for_altium.pcb_mirror import SNAPSHOT_SCHEMA, VERSION, _dimension_ownership_index, project
from providerdata_cli import LAZY_CLI

MIGRATION = qualified_hash({"registry": "board-dimension"})


def _geometry(x_nm: int, text_height_nm: int = 1_000_000) -> dict:
    return {"references_nm": [[x_nm, 5_000_000], [x_nm + 20_000_000, 5_000_000]], "text_at_nm": [x_nm + 9_000_000, 7_000_000],
            "line_width_nm": 100_000, "text_height_nm": text_height_nm, "text_width_nm": 100_000, "text_line_width_nm": 100_000,
            "text_gap_nm": 250_000, "precision": 2, "prefix": "", "suffix": "", "arrow_size_nm": 1_000_000,
            "arrow_line_width_nm": 100_000, "arrow_length_nm": 2_500_000, "extension_offset_nm": 250_000,
            "extension_line_width_nm": 100_000, "extension_pick_gap_nm": 250_000, "unit": 1, "style": 0, "text_position": 0,
            "arrow_position": 0}


def _row(x_nm: int, *, union_index: int = 0, unique_id: str = "", kind: str = "linear", component_key: str | None = None) -> dict:
    row = {"unique_id": unique_id, "ownership_index": union_index, "kind": kind, "layer_name": "Mechanical 1", "locked": False,
           "geometry": _geometry(x_nm)}
    if component_key:
        row["component_key"] = component_key
    return row


def _snapshot(rows: list[dict]) -> dict:
    return {"schema": SNAPSHOT_SCHEMA, "version": VERSION, "path": "C:/lab/board.PcbDoc", "document_id": "lab-board",
            "native_sha256": qualified_hash({"rows": rows}), "provider_fingerprint": qualified_hash({"provider": 1}),
            "dimensions": rows}


def _written(resource: dict) -> dict:
    """The native dimension the writer creates for a managed resource (UnionIndex from its address, a fresh UniqueID)."""
    spec = resource["spec"]
    row = _row(0, union_index=_dimension_ownership_index(resource["address"]), unique_id="NEW" + resource["address"][-4:].upper())
    row.update({key: deepcopy(spec[key]) for key in ("kind", "layer_name", "locked", "geometry")})
    return row


class Twin:
    def __init__(self, tmp_path: Path, use_cli: bool):
        self.tmp, self.cli, self.count = tmp_path, use_cli, 0

    def _dir(self, name: str) -> Path:
        self.count += 1
        return self.tmp / f"{self.count:02d}-{name}"

    def pull(self, rows: list[dict], prior: Path | None = None) -> Path:
        out = self._dir("observed")
        if not self.cli:
            prior_collections = json.loads((prior / "source.json").read_text())["collections"] if prior is not None else None
            source = project(_snapshot(rows), prior_collections)["bundle_input"]
            build_bundle(source, out)
            (out / "source.json").write_text(json.dumps(source))
            return out
        snapshot = self.tmp / f"snapshot-{self.count}.json"
        snapshot.write_text(json.dumps(_snapshot(rows)))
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
        source["collections"]["dimensions"] = edit(source["collections"].get("dimensions", []))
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


def test_pulled_native_dimension_is_observed_and_keeps_its_address(twin: Twin):
    first = twin.pull([_row(1_000_000, unique_id="ABCD1234")])
    rows = twin.collections(first)["dimensions"]
    assert [(row["ownership"], row["spec"]["kind"]) for row in rows] == [("observe", "linear")]
    again = twin.pull([_row(1_000_000, unique_id="ABCD1234")], prior=first)
    assert [row["address"] for row in twin.collections(again)["dimensions"]] == [rows[0]["address"]]


def test_added_dimension_plans_one_create_and_its_readback_converges(twin: Twin):
    observed = twin.pull([])
    template = twin.collections(twin.pull([_row(0)]))["dimensions"][0]
    added = deepcopy(template) | {"address": "pcb/dimension/width", "ownership": "managed"}
    added["spec"]["kind"] = "angular"
    desired = twin.desired(observed, lambda rows: rows + [added])
    plan = twin.plan(desired, observed)
    assert _ops(plan) == {"pcb/dimension/width": "create"}
    assert plan["operations"][0]["risk"] == "low-risk"
    written = _written(twin.collections(desired)["dimensions"][0])
    readback = twin.pull([written], prior=desired)
    managed = [row for row in twin.collections(readback)["dimensions"] if row["ownership"] == "managed"]
    assert [row["address"] for row in managed] == ["pcb/dimension/width"]
    assert twin.plan(desired, readback)["operations"] == []


def test_modified_and_deleted_managed_dimensions_plan_update_and_delete(twin: Twin):
    a = {"address": "pcb/dimension/a"}; b = {"address": "pcb/dimension/b"}
    rows = [_row(0, union_index=_dimension_ownership_index(a["address"]), unique_id="AAAA0001"),
            _row(30_000_000, union_index=_dimension_ownership_index(b["address"]), unique_id="BBBB0002")]
    observed = twin.pull(rows)
    names = sorted(row["address"] for row in twin.collections(observed)["dimensions"])
    assert names == sorted(["pcb/dimension/u-%08x" % _dimension_ownership_index(a["address"]),
                     "pcb/dimension/u-%08x" % _dimension_ownership_index(b["address"])])

    def edit(items):
        keep = [deepcopy(row) for row in items if row["address"] == names[0]]
        keep[0]["spec"]["geometry"]["text_height_nm"] = 1_500_000
        return keep
    desired = twin.desired(observed, edit)
    assert _ops(twin.plan(desired, observed)) == {names[0]: "update", names[1]: "delete"}


def test_footprint_dimension_and_identity_only_difference_plan_nothing(twin: Twin):
    footprint = _row(0, unique_id="FFFF0001", component_key="source-uid:\\U1")
    owned = _row(10_000_000, union_index=_dimension_ownership_index("pcb/dimension/x"), unique_id="CCCC0003")
    observed = twin.pull([footprint, owned])

    def edit(items):
        result = [deepcopy(row) for row in items if row["ownership"] == "managed"]
        result[0]["altium"]["properties"]["ownership_index"] = 7
        return result
    desired = twin.desired(observed, edit)
    assert twin.plan(desired, observed)["operations"] == []



def test_angular_radius_and_sector_are_desired_state(twin: Twin):
    """An angular dimension carries its arc radius and sector (without them AD26 draws a zero-radius sliver); a 1 nm
    coordinate-rounding readback plans nothing and a sector change plans one update."""
    address = "pcb/dimension/angle"
    row = _row(0, union_index=_dimension_ownership_index(address), unique_id="DDDD0004", kind="angular")
    row["geometry"].update({"references_nm": [[99_000_000, 46_000_000], [91_000_000, 46_000_000], [99_000_000, 46_000_000],
                                              [93_343_146, 51_656_854]], "radius_nm": 6_000_001, "sector": 1})
    observed = twin.pull([row])
    name = twin.collections(observed)["dimensions"][0]["address"]

    def rounded(items):
        result = deepcopy(items)
        result[0]["spec"]["geometry"]["radius_nm"] = 6_000_000
        return result
    assert twin.plan(twin.desired(observed, rounded), observed)["operations"] == []

    def sector(items):
        result = deepcopy(items)
        result[0]["spec"]["geometry"]["sector"] = 2
        return result
    assert _ops(twin.plan(twin.desired(observed, sector), observed)) == {name: "update"}


def test_ownership_only_adopt_of_a_dimension_is_one_adopt_op_and_converges(twin: Twin):
    # C04-ADOPT: a board dimension stores ownership in its UnionIndex (probe 2026-12-09: pcb.unions.create on two SL1
    # dimensions persisted index 6 across save + reopen), so observe -> managed is a storable adopt.
    native = _row(1_000_000, unique_id="ABCD1234")
    observed = twin.pull([native])
    address = twin.collections(observed)["dimensions"][0]["address"]

    def adopt(items):
        for row in items:
            row["ownership"] = "managed"
        return items
    desired = twin.desired(observed, adopt)
    plan = twin.plan(desired, observed)
    assert [(op["address"], op["action"], [c["path"] for c in op["changes"]]) for op in plan["operations"]] \
        == [(address, "adopt", ["/ownership"])]
    assert [row["reason"] for row in plan["blockers"]] == ["exact approval tuple is absent"]
    adopted = dict(deepcopy(native), ownership_index=_dimension_ownership_index(address))
    readback = twin.pull([adopted], prior=desired)
    assert [(row["address"], row["ownership"]) for row in twin.collections(readback)["dimensions"]] == [(address, "managed")]
    second = twin.plan(desired, readback)
    assert second["operations"] == [] and second["blockers"] == []


def test_dimension_adopt_writes_only_the_union_index_and_refuses_a_foreign_union():
    source = (Path(__file__).resolve().parents[1]
              / "native/managed-plugin/src/Etch.Plugin/PcbDimensionState.cs").read_text(encoding="utf-8")
    body = source[source.index("internal static void Apply("):]
    assert "adoptAddresses" in body, "an adopt op must not remove and recreate the dimension"
    adopt = body[body.index("foreach (var (value, address) in adopted)"):]
    refuse = adopt.index('throw new ApiException(409, "ADOPT_UNION_FOREIGN"')
    assert refuse < adopt.index("value.BeginModify();") < adopt.index("value.SetState_UnionIndex(")
    assert "CreateGeometry" not in adopt[:adopt.index("value.EndModify();")]
