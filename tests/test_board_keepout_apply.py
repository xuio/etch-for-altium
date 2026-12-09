"""Board keepouts written through design.pcb.apply converge: the save/reopen readback of an added, modified or deleted
keepout plans empty. The readback is simulated as the native snapshot the writer leaves behind (the provider UnionIndex
the writer stamps from the address), projected with the desired state as prior, exactly like the apply's re-export.
Each cycle runs through the Python twins and the C# ProviderDataCli."""
from __future__ import annotations

import json
import subprocess
from copy import deepcopy
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import build_bundle, qualified_hash
from etch_for_altium.design_plan import build_pcb_plan
from etch_for_altium.pcb_mirror import SNAPSHOT_SCHEMA, VERSION, _keepout_ownership_index, project
from providerdata_cli import LAZY_CLI

MIGRATION = qualified_hash({"registry": "board-keepout"})


def _row(x_nm: int, *, union_index: int = 0, unique_id: str = "", width_nm: int = 200_000, component_key: str | None = None) -> dict:
    row = {"unique_id": unique_id, "family": "track", "ownership_index": union_index, "source_mode": "is-keepout",
           "keepout_class": "routing", "layer_id": 1, "layer_name": "Top Layer", "locked": False,
           "geometry": {"start_nm": [x_nm, 9_000_000], "end_nm": [x_nm + 3_000_000, 9_000_000], "width_nm": width_nm}}
    if component_key:
        row["component_key"] = component_key
    return row


def _snapshot(rows: list[dict]) -> dict:
    return {"schema": SNAPSHOT_SCHEMA, "version": VERSION, "path": "C:/lab/board.PcbDoc", "document_id": "lab-board",
            "native_sha256": qualified_hash({"rows": rows}), "provider_fingerprint": qualified_hash({"provider": 1}),
            "keepouts": rows}


def _footprint_keepout() -> dict:
    return _row(20_000_000, component_key="source-uid:\\NT1")


def _written(resource: dict) -> dict:
    """The native keepout the writer creates for a managed resource (UnionIndex from its address, no UniqueID)."""
    spec = resource["spec"]
    row = _row(0, union_index=_keepout_ownership_index(resource["address"]))
    row.update({key: deepcopy(spec[key]) for key in ("family", "source_mode", "keepout_class", "layer_id", "layer_name", "locked", "geometry")})
    return row


class Twin:
    """Projection + plan through either implementation."""

    def __init__(self, tmp_path: Path, use_cli: bool):
        self.tmp, self.cli, self.count = tmp_path, use_cli, 0

    def _dir(self, name: str) -> Path:
        self.count += 1
        return self.tmp / f"{self.count:02d}-{name}"

    def pull(self, rows: list[dict], prior: Path | None = None) -> Path:
        out = self._dir("observed")
        if not self.cli:
            prior_collections = None
            if prior is not None:
                prior_collections = json.loads((prior / "source.json").read_text())["collections"]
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
        source["collections"]["keepouts"] = edit(source["collections"].get("keepouts", []))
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

    def readback(self, rows: list[dict], desired: Path) -> dict:
        """Second plan after the writer left `rows` on the board: the apply's convergence check."""
        return self.plan(desired, self.pull(rows, prior=desired))


def _ops(plan: dict) -> dict:
    return {row["address"]: row["action"] for row in plan["operations"]}


def _managed(rows: list[dict]) -> list[dict]:
    return [row for row in rows if row["ownership"] == "managed"]


@pytest.fixture(params=["python", "csharp"])
def twin(request, tmp_path: Path) -> Twin:
    return Twin(tmp_path, request.param == "csharp")


def test_added_board_keepout_converges_and_reads_back_managed(twin: Twin):
    observed = twin.pull([_footprint_keepout()])
    added = {"schema": "org.etch.pcb-resource", "version": "2.0.0", "address": "pcb/keepout/u-6b4f0abc",
             "resource_type": "keepout", "ownership": "managed",
             "spec": {"family": "track", "geometry": {"start_nm": [2_000_000, 9_000_000], "end_nm": [5_000_000, 9_000_000], "width_nm": 200_000},
                      "keepout_class": "routing", "layer_id": 1, "layer_name": "Top Layer", "locked": False, "source_mode": "is-keepout"},
             "altium": {"object_kind": "IPCB_Primitive keepout", "properties": {}, "round_trip_required": True}}
    desired = twin.desired(observed, lambda rows: rows + [added])
    assert _ops(twin.plan(desired, observed)) == {"pcb/keepout/u-6b4f0abc": "create"}
    written = _written(added)
    assert written["ownership_index"] == 0x6B4F0ABC
    second = twin.readback([_footprint_keepout(), written], desired)
    # Before the fix the readback's provider identity (UnionIndex provenance) was a blocked change on the new address.
    assert second["operations"] == [] and second["blockers"] == []
    readback = twin.pull([_footprint_keepout(), written], prior=desired)
    keepouts = twin.collections(readback)["keepouts"]
    assert [row["address"] for row in _managed(keepouts)] == ["pcb/keepout/u-6b4f0abc"]
    assert [row["ownership"] for row in keepouts if "component_key" in row["altium"]] == ["observe"]


def test_adopting_and_modifying_a_pulled_board_keepout_keeps_its_address(twin: Twin):
    native = _row(1_000_000)  # drawn in Altium: no UniqueID, UnionIndex 0, semantic k- address
    observed = twin.pull([native, _footprint_keepout()])
    address = next(row["address"] for row in twin.collections(observed)["keepouts"] if "component_key" not in row["altium"])
    assert address.startswith("pcb/keepout/k-")

    def widen(rows):
        for row in rows:
            if row["address"] == address:
                row["ownership"] = "managed"
                row["spec"]["geometry"]["width_nm"] = 400_000
        return rows
    desired = twin.desired(observed, widen)
    assert _ops(twin.plan(desired, observed)) == {address: "update"}
    resource = next(row for row in twin.collections(desired)["keepouts"] if row["address"] == address)
    # Before the fix the written UnionIndex read back under a new u- address: create + delete, never converging.
    second = twin.readback([_written(resource), _footprint_keepout()], desired)
    assert second["operations"] == [] and second["blockers"] == []


def test_deleting_the_last_managed_board_keepout_is_planned_and_converges(twin: Twin):
    managed_row = _row(2_000_000, union_index=0x6B4F0ABC)
    observed = twin.pull([managed_row, _footprint_keepout()])
    desired = twin.desired(observed, lambda rows: [row for row in rows if row["address"] != "pcb/keepout/u-6b4f0abc"])
    # A provider-written keepout reads back managed, so dropping it from the desired state is a delete.
    assert _ops(twin.plan(desired, observed)) == {"pcb/keepout/u-6b4f0abc": "delete"}
    second = twin.readback([_footprint_keepout()], desired)
    assert second["operations"] == [] and second["blockers"] == []


def test_a_footprint_keepout_missing_from_the_desired_state_is_never_a_delete(twin: Twin):
    observed = twin.pull([_row(2_000_000, union_index=0x6B4F0ABC), _footprint_keepout()])

    def edit(rows):
        rows = [row for row in rows if "component_key" not in row["altium"]]
        rows[0]["spec"]["locked"] = True
        return rows
    desired = twin.desired(observed, edit)
    assert _ops(twin.plan(desired, observed)) == {"pcb/keepout/u-6b4f0abc": "update"}


def test_a_keepout_identity_property_alone_is_no_change(twin: Twin):
    observed = twin.pull([_row(2_000_000, union_index=0x6B4F0ABC)])

    def edit(rows):
        rows[0]["altium"]["properties"] = {"identity": "edited", "ownership_index": 7, "native_unique_id": "X"}
        return rows
    desired = twin.desired(observed, edit)
    assert twin.plan(desired, observed)["operations"] == []


def _keepout_addresses(twin: Twin, root: Path) -> list[str]:
    return sorted(row["address"] for row in twin.collections(root)["keepouts"])


@pytest.mark.parametrize("rows", [
    pytest.param([_row(1_000_000), _row(1_000_000), _row(4_000_000)], id="board"),
    pytest.param([_footprint_keepout(), _footprint_keepout(), _row(1_000_000)], id="footprint"),
])
def test_identical_keepouts_get_distinct_stable_addresses(twin: Twin, rows: list[dict]):
    # A classic board can carry two byte-identical keepouts (no UniqueID, same shape and layer); the pull failed with a
    # duplicate dictionary key on the shared semantic address.
    observed = twin.pull(rows)
    addresses = _keepout_addresses(twin, observed)
    assert len(addresses) == 3 and len(set(addresses)) == 3
    assert all(address.startswith("pcb/keepout/k-") for address in addresses)
    # Input order never changes the addresses.
    assert _keepout_addresses(twin, twin.pull(list(reversed(rows)))) == addresses
    # A re-pull of the unchanged board (with the first pull as prior) gives byte-identical IR and a noop plan.
    again = twin.pull(rows, prior=observed)
    assert (again / "manifest.json").read_bytes() == (observed / "manifest.json").read_bytes()
    assert twin.plan(twin.desired(observed, lambda current: current), observed)["operations"] == []
    assert twin.plan(again, observed)["operations"] == []


def test_a_copied_provider_keepout_keeps_one_managed_address_and_observes_the_copy(twin: Twin):
    # Copy/paste of an etch-written keepout duplicates its UnionIndex: exactly one row keeps the managed u- address,
    # the other gets its own observed address (never dropped, never a second owner of the same native identity).
    rows = [_row(2_000_000, union_index=0x6B4F0ABC), _row(2_000_000, union_index=0x6B4F0ABC)]
    observed = twin.pull(rows)
    keepouts = twin.collections(observed)["keepouts"]
    assert [row["address"] for row in _managed(keepouts)] == ["pcb/keepout/u-6b4f0abc"]
    assert len({row["address"] for row in keepouts}) == 2
    assert twin.plan(twin.pull(rows, prior=observed), observed)["operations"] == []


def test_ownership_only_adopt_of_a_board_keepout_is_one_adopt_op_and_converges(twin: Twin):
    # C04-ADOPT: a board keepout stores ownership in its UnionIndex (probe + live 2026-12-09), so observe -> managed
    # with the same geometry is a storable adopt, not an ADOPT_NOT_STORABLE blocker.
    native = _row(1_000_000)
    observed = twin.pull([native, _footprint_keepout()])
    address = next(row["address"] for row in twin.collections(observed)["keepouts"] if "component_key" not in row["altium"])

    def adopt(rows):
        for row in rows:
            if row["address"] == address:
                row["ownership"] = "managed"
        return rows
    desired = twin.desired(observed, adopt)
    plan = twin.plan(desired, observed)
    assert [(op["address"], op["action"], [c["path"] for c in op["changes"]]) for op in plan["operations"]] \
        == [(address, "adopt", ["/ownership"])]
    assert [row["reason"] for row in plan["blockers"]] == ["exact approval tuple is absent"]
    # The writer sets only the UnionIndex on the existing keepout; the re-pull reads it managed at the same address.
    adopted = dict(deepcopy(native), ownership_index=_keepout_ownership_index(address))
    second = twin.readback([adopted, _footprint_keepout()], desired)
    assert second["operations"] == [] and second["blockers"] == []


def test_keepout_adopt_writes_only_the_union_index_and_refuses_a_foreign_union():
    from etch_for_altium.etch_errors import CODES as ERRORS
    source = (Path(__file__).resolve().parents[1]
              / "native/managed-plugin/src/Etch.Plugin/PcbKeepoutState.cs").read_text(encoding="utf-8")
    body = source[source.index("internal static void Apply("):source.index("private static JsonObject Properties(")]
    assert "adoptAddresses" in body, "an adopt op must not remove and recreate the keepout"
    adopt = body[body.index("foreach (var (value, address) in adopted)"):]
    refuse = adopt.index('throw new ApiException(409, "ADOPT_UNION_FOREIGN"')
    assert refuse < adopt.index("value.BeginModify();") < adopt.index("value.SetState_UnionIndex(")
    assert "CreateGeometry" not in adopt[:adopt.index("value.EndModify();")]
    assert "ADOPT_UNION_FOREIGN" in ERRORS
    assert "`ADOPT_UNION_FOREIGN`" in (Path(__file__).resolve().parents[1] / "docs/ERROR-CODES.md").read_text()
