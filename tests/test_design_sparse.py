"""Sparse PcbDoc pulls and patch plans (IFACE unit 13, PCB phase): select resources of a pulled root by address, write
a patch bound to that root, merge it back into a whole desired root so unnamed resources plan as no-op, refuse a stale
base or a plan beyond the patch. Local sheet pulls refuse --select instead of ignoring it."""
from __future__ import annotations

import json
from copy import deepcopy
from pathlib import Path

import pytest

from etch_for_altium import design_sparse, etch_cli, etch_daily, mcp_server
from etch_for_altium.design_merkle import build_bundle, qualified_hash, read_collections
from etch_for_altium.design_plan import build_pcb_plan
from etch_for_altium.library_sparse import SparseError
from test_board_dimension_apply import MIGRATION, _row, _snapshot
from etch_for_altium.pcb_mirror import project


def _pull(root: Path, xs=(0, 30_000_000, 60_000_000)) -> Path:
    """What design.pcb.pull writes: a whole observed root with three board dimensions."""
    build_bundle(project(_snapshot([_row(x, unique_id=f"U{i}") for i, x in enumerate(xs)]))["bundle_input"], root)
    return root


def _dimensions(root: Path) -> list[dict]:
    return read_collections(root / "manifest.json", root)["dimensions"]


def _edit_patch(patch_file: Path, address: str) -> None:
    patch = json.loads(patch_file.read_text())
    for item in patch["resources"]:
        if item["address"] == address:
            item["ownership"] = "managed"
            item["spec"]["geometry"]["text_height_nm"] = 2_000_000
    patch_file.write_text(json.dumps(patch))


def test_pull_select_lists_only_the_selection_and_writes_a_bound_patch(tmp_path):
    root = _pull(tmp_path / "board.observed")
    before = {path.relative_to(root): path.read_bytes() for path in root.rglob("*") if path.is_file()}
    first = _dimensions(root)[0]["address"]
    value = design_sparse.pull_extras(root, [first], tmp_path / "work" / "d.patch.json")
    total = sum(len(rows) for rows in read_collections(root / "manifest.json", root).values())
    assert value["selected"]["selected_count"] == 1 and value["selected"]["resource_count"] == total > 3
    patch = json.loads((tmp_path / "work" / "d.patch.json").read_text())
    manifest = json.loads((root / "manifest.json").read_text())
    assert patch["schema"] == design_sparse.PATCH_SCHEMA and [r["address"] for r in patch["resources"]] == [first]
    assert patch["patch"] == {"base": "../board.observed", "base_hash": manifest["content_hash"],
                              "native_sha256": manifest["native"]["sha256"], "collections": {first: "dimensions"},
                              "addresses": [first]}
    assert {path.relative_to(root): path.read_bytes() for path in root.rglob("*") if path.is_file()} == before
    assert design_sparse.pull_extras(root, None, None) == {}


def test_patch_plan_changes_only_the_named_dimension_and_deletes_nothing(tmp_path):
    root = _pull(tmp_path / "board.observed")
    first = _dimensions(root)[0]["address"]
    patch_file = tmp_path / "d.patch.json"
    design_sparse.pull_extras(root, [first], patch_file)
    _edit_patch(patch_file, first)
    desired, named = design_sparse.resolve(patch_file)
    assert named == [first] and Path(desired) == tmp_path / "d.patch.desired"
    plan = build_pcb_plan(Path(desired), root, MIGRATION)
    # A managed dimension switches the collection to replace mode: unnamed ones survive only because the merge keeps them.
    assert [(op["address"], op["action"]) for op in plan["operations"]] == [(first, "update")]
    design_sparse.refuse_violations(plan, named)
    hash_one = json.loads((Path(desired) / "manifest.json").read_text())["content_hash"]
    assert json.loads((Path(design_sparse.resolve(patch_file)[0]) / "manifest.json").read_text())["content_hash"] == hash_one


def test_plan_beyond_the_patch_is_refused(tmp_path):
    root = _pull(tmp_path / "board.observed")
    rows = _dimensions(root)
    plan = {"operations": [{"address": rows[0]["address"], "action": "update"},
                           {"address": rows[1]["address"], "action": "delete"}]}
    with pytest.raises(SparseError) as caught:
        design_sparse.refuse_violations(plan, [rows[0]["address"]])
    assert caught.value.code == "PATCH_SCOPE_VIOLATION" and rows[1]["address"] in str(caught.value)


def test_stale_or_missing_base_is_refused(tmp_path):
    root = _pull(tmp_path / "board.observed")
    first = _dimensions(root)[0]["address"]
    patch_file = tmp_path / "d.patch.json"
    design_sparse.pull_extras(root, [first], patch_file)
    import shutil
    shutil.rmtree(root)
    _pull(root, xs=(0, 30_000_000, 61_000_000))             # a later pull into the same folder
    with pytest.raises(SparseError) as caught:
        design_sparse.resolve(patch_file)
    assert caught.value.code == "PATCH_BASE_STALE"
    patch = json.loads(patch_file.read_text()); patch["patch"]["base"] = "gone"; patch_file.write_text(json.dumps(patch))
    with pytest.raises(SparseError) as caught:
        design_sparse.resolve(patch_file)
    assert caught.value.code == "PATCH_BASE_NOT_FOUND"


def test_new_address_is_a_create_in_its_family_collection(tmp_path):
    root = _pull(tmp_path / "board.observed")
    first = _dimensions(root)[0]
    patch_file = tmp_path / "d.patch.json"
    design_sparse.pull_extras(root, [first["address"]], patch_file)
    patch = json.loads(patch_file.read_text())
    extra = deepcopy(first); extra["address"] = "pcb/dimension/d-new"; extra["ownership"] = "managed"
    patch["resources"].append(extra); patch_file.write_text(json.dumps(patch))
    desired, named = design_sparse.resolve(patch_file)
    assert len(_dimensions(Path(desired))) == 4 and named[-1] == "pcb/dimension/d-new"


def test_selection_outside_the_sparse_families_or_matching_nothing_is_refused():
    collections = {"nets": [{"address": "pcb/net/n-1", "resource_type": "net", "spec": {"name": "GND"}}],
                   "rules": [{"address": "pcb/rule/r-1", "resource_type": "rule", "spec": {"name": "Clearance"}}]}
    assert [row["address"] for _, row in design_sparse.selected_rows(collections, ["Clear*"])] == ["pcb/rule/r-1"]
    for selectors, code in ((["GND"], "SELECT_FAMILY_UNSUPPORTED"), (["pcb/*"], "SELECT_FAMILY_UNSUPPORTED"),
                            (["nope"], "SELECT_NO_MATCH")):
        with pytest.raises(SparseError) as caught:
            design_sparse.selected_rows(collections, selectors)
        assert caught.value.code == code
    assert design_sparse.is_copper_select(None, ['pcb.copper.net["GND"]'])
    assert design_sparse.is_copper_select("pcb.copper", None)
    assert not design_sparse.is_copper_select(None, ["pcb/rule/*"])
    with pytest.raises(SparseError):
        design_sparse.is_copper_select(None, ['pcb.copper.net["GND"]', "pcb/rule/*"])


def test_plain_desired_root_passes_through_unchanged(tmp_path):
    root = _pull(tmp_path / "board.observed")
    assert design_sparse.resolve(root) == (str(root), None)
    assert design_sparse.resolve("C:\\W\\desired") == ("C:\\W\\desired", None)


class _Bridge:
    def __init__(self, plan=None):
        self.calls, self.plan = [], plan

    def call(self, action, params):
        self.calls.append((action, params))
        return {"status": "ok"}

    def plan_design_pcb(self, path, desired, **options):
        self.calls.append(("plan", desired))
        return self.plan


def _cli_code(argv, capsys) -> str | None:
    rc = etch_cli._main(argv)
    err = capsys.readouterr().err
    return json.loads(err)["error"]["code"] if rc and err.strip().startswith("{") else None


def test_local_sheet_and_host_non_pcb_pulls_refuse_select(tmp_path, monkeypatch, capsys):
    sheet = tmp_path / "A.SchDoc"; sheet.write_bytes(b"x")
    bridge = _Bridge()
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: bridge)
    for argv in (["pull", str(sheet), "--select", "U1"], ["pull", "C:\\W\\B.MbaDoc", "--bundle", "C:\\W\\o", "--select", "x"],
                 ["pull", "C:\\W\\B.SchDoc", "--bundle", "C:\\W\\o.json", "--only", "p.json"]):
        assert _cli_code(argv, capsys) == "SELECT_UNSUPPORTED", argv
    assert bridge.calls == []
    with pytest.raises(etch_daily.InputError) as caught:
        mcp_server._etch_pull(bridge, {"path": "C:\\W\\B.MbaDoc", "bundle_path": "C:\\W\\o", "select": ["x"]})
    assert caught.value.code == "SELECT_UNSUPPORTED" and bridge.calls == []


def test_cli_and_mcp_sparse_pcb_pull_and_patch_plan(tmp_path, monkeypatch, capsys):
    root = _pull(tmp_path / "board.observed")
    first = _dimensions(root)[0]["address"]
    bridge = _Bridge()
    value = mcp_server._etch_pull(bridge, {"path": "C:\\W\\B.PcbDoc", "bundle_path": str(root), "select": [first],
                                           "only": str(tmp_path / "m.patch.json")})
    assert bridge.calls == [("design.pcb.pull", {"path": "C:\\W\\B.PcbDoc", "output_directory": str(root)})]
    assert value["patch_addresses"] == [first] and value["status"] == "ok"
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: bridge)
    etch_cli._main(["pull", "C:\\W\\B.PcbDoc", "--bundle", str(root), "--select", first, "--only", str(tmp_path / "c.patch.json")])
    assert (tmp_path / "c.patch.json").read_bytes() == (tmp_path / "m.patch.json").read_bytes()
    rows = _dimensions(root)
    bridge.plan = {"operations": [{"address": rows[1]["address"], "action": "delete"}]}
    with pytest.raises(SparseError) as caught:
        mcp_server._etch_plan(bridge, {"path": "C:\\W\\B.PcbDoc", "desired_bundle_path": str(tmp_path / "m.patch.json")})
    assert caught.value.code == "PATCH_SCOPE_VIOLATION" and bridge.calls[-1] == ("plan", str(tmp_path / "m.patch.desired"))
    assert _cli_code(["release", "plan", "C:\\W\\B.PcbDoc", str(tmp_path / "c.patch.json")], capsys) == "PATCH_SCOPE_VIOLATION"
    assert bridge.calls[-1] == ("plan", str(tmp_path / "c.patch.desired"))
