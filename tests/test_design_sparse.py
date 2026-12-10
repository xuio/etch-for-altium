"""Sparse PcbDoc pulls and patch plans (IFACE unit 13, PCB phase): select resources of a pulled root by address, write
a patch bound to that root, merge it back into a whole desired root so unnamed resources plan as no-op, refuse a stale
base or a plan beyond the patch. Local sheet pulls refuse --select instead of ignoring it."""
from __future__ import annotations

import hashlib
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
        _require_plan_fields(options)
        self.calls.append(("plan", desired))
        self.options = options
        return self.plan


def _require_plan_fields(options):
    """The real host (DesignPcbStateActions.ReadPlanRequest) refuses a plan without these two fields."""
    from etch_for_altium.managed_bridge import ManagedBridgeError
    for field in ("observed_bundle_path", "migration_registry_fingerprint"):
        if not options.get(field):
            raise ManagedBridgeError(400, {"error": {"code": "FIELD_REQUIRED", "message": f"{field} is required"}})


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


class _RemoteHost:
    """A remote-mode host: design.pcb.pull writes under C:\\W on the host, reachable only over the artifact route."""

    def __init__(self, disk: Path, plan=None):
        self.disk, self.plan, self.xs = disk, plan, (0, 30_000_000, 60_000_000)
        self.calls, self.downloads, self.uploads = [], 0, []

    def _file(self, native: str) -> Path:
        assert native.startswith("C:\\W\\"), native
        return self.disk.joinpath(*native[5:].split("\\"))

    def call(self, action, params):
        self.calls.append((action, params))
        _pull(self._file(params["output_directory"]), self.xs)
        return {"status": "ok"}

    def _request_bytes(self, route):
        from urllib.parse import parse_qs, urlsplit
        from etch_for_altium.managed_bridge import ManagedBridgeError
        target = self._file(parse_qs(urlsplit(route).query)["path"][0])
        if not target.is_file():
            raise ManagedBridgeError(404, {"error": {"code": "ARTIFACT_NOT_FOUND", "message": "no"}})
        actual = hashlib.sha256(target.read_bytes()).hexdigest()
        raise ManagedBridgeError(409, {"error": {"code": "ARTIFACT_HASH_MISMATCH", "message": "x", "details": {"actual": actual}}})

    def download_artifact(self, native, sha256, destination):
        data = self._file(native).read_bytes()
        assert hashlib.sha256(data).hexdigest() == sha256
        self.downloads += 1
        Path(destination).write_bytes(data)

    def upload_artifact(self, source, native, *, overwrite=False, expected_current_sha256=None):
        target = self._file(native)
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(Path(source).read_bytes())
        self.uploads.append(native)

    def plan_design_pcb(self, path, desired, **options):
        _require_plan_fields(options)
        self.calls.append(("plan", desired))
        self.options = options
        return self.plan


def _remote(tmp_path, monkeypatch, mode="remote") -> _RemoteHost:
    from types import SimpleNamespace
    monkeypatch.setattr(etch_daily, "load_settings", lambda *a, **k: SimpleNamespace(mode=mode, state_dir=tmp_path / "state"))
    host = _RemoteHost(tmp_path / "host")
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: host)
    return host


def test_remote_sparse_pull_mirrors_the_host_root_and_plan_uploads_the_merged_root(tmp_path, monkeypatch, capsys):
    from etch_for_altium.design_merkle import verify_bundle
    host = _remote(tmp_path, monkeypatch)
    pull = {"path": "C:\\W\\B.PcbDoc", "bundle_path": "C:\\W\\board.observed", "select": ["pcb/dimension/*"],
            "only": str(tmp_path / "m.patch.json")}
    value = mcp_server._etch_pull(host, pull)          # before: PATCH_BASE_UNREADABLE (host folder not visible)
    objects = value["mirror"]["objects"]
    assert value["mirror"] == {"objects": objects, "downloaded": objects} and objects > 3
    patch = json.loads((tmp_path / "m.patch.json").read_text())
    assert patch[design_sparse.PATCH_KEY]["host_base"] == "C:\\W\\board.observed"
    assert patch[design_sparse.PATCH_KEY]["base"] == "m.patch.base" and value["selected"]["selected_count"] == 3
    assert verify_bundle(tmp_path / "m.patch.base" / "manifest.json", tmp_path / "m.patch.base")["status"] == "verified"
    assert mcp_server._etch_pull(host, pull)["mirror"] == {"objects": objects, "downloaded": 0}
    address = patch["resources"][0]["address"]
    _edit_patch(tmp_path / "m.patch.json", address)
    host.plan = {"operations": [{"address": address, "action": "update"}]}
    mcp_server._etch_plan(host, {"path": "C:\\W\\B.PcbDoc", "desired_bundle_path": str(tmp_path / "m.patch.json")})
    native = host.calls[-1][1]                          # before: the local merged root, which the host cannot read
    assert native.startswith("C:\\W\\board.observed.m.patch.") and native.endswith(".desired")
    assert host.uploads[-1] == native + "\\manifest.json"
    disk = host._file(native)
    assert verify_bundle(disk / "manifest.json", disk)["status"] == "verified"
    assert [row["spec"]["geometry"]["text_height_nm"] for row in _dimensions(disk)][0] == 2_000_000
    sent = len(host.uploads)
    mcp_server._etch_plan(host, {"path": "C:\\W\\B.PcbDoc", "desired_bundle_path": str(tmp_path / "m.patch.json")})
    assert host.calls[-1] == ("plan", native) and len(host.uploads) == sent    # same merge -> same folder, nothing re-sent
    # CLI twin: same reply keys, same host path shape
    assert etch_cli._main(["pull", "C:\\W\\B.PcbDoc", "--bundle", "C:\\W\\board.observed", "--select", "pcb/dimension/*",
                           "--only", str(tmp_path / "c.patch.json"), "--json"]) == 0
    capsys.readouterr()
    _edit_patch(tmp_path / "c.patch.json", address)
    assert _cli_code(["release", "plan", "C:\\W\\B.PcbDoc", str(tmp_path / "c.patch.json")], capsys) is None
    assert host.calls[-1][1] == native.replace(".m.patch.", ".c.patch.")
    # the host root changed after the pull: refused before any upload
    host.xs = (0, 30_000_000, 90_000_000)
    host.call("design.pcb.pull", {"output_directory": "C:\\W\\board.observed"})
    with pytest.raises(SparseError) as caught:
        mcp_server._etch_plan(host, {"path": "C:\\W\\B.PcbDoc", "desired_bundle_path": str(tmp_path / "m.patch.json")})
    assert caught.value.code == "PATCH_BASE_STALE"


def test_remote_pull_without_only_mirrors_into_the_client_state_dir_and_local_mode_still_refuses(tmp_path, monkeypatch):
    host = _remote(tmp_path, monkeypatch)
    value = mcp_server._etch_pull(host, {"path": "C:\\W\\B.PcbDoc", "bundle_path": "C:\\W\\o", "select": ["pcb/dimension/*"]})
    assert value["selected"]["selected_count"] == 3 and len(list((tmp_path / "state" / "pcb-roots").iterdir())) == 1
    host = _remote(tmp_path, monkeypatch, mode="local")
    with pytest.raises(SparseError) as caught:
        mcp_server._etch_pull(host, {"path": "C:\\W\\B.PcbDoc", "bundle_path": str(tmp_path / "nowhere" / "o"),
                                     "select": ["pcb/dimension/*"]})
    assert caught.value.code == "PATCH_BASE_UNREADABLE" and host.calls == []


def test_patch_plan_fills_the_observed_root_and_migration_fingerprint_for_the_host(tmp_path, monkeypatch, capsys):
    from etch_for_altium.schema_migrations import REGISTRY_FINGERPRINT
    # local mode: the observed root is the patch base the pull wrote
    root = _pull(tmp_path / "board.observed")
    first = _dimensions(root)[0]["address"]
    bridge = _Bridge(plan={"operations": []})
    mcp_server._etch_pull(bridge, {"path": "C:\\W\\B.PcbDoc", "bundle_path": str(root), "select": [first],
                                   "only": str(tmp_path / "m.patch.json")})
    mcp_server._etch_plan(bridge, {"path": "C:\\W\\B.PcbDoc", "desired_bundle_path": str(tmp_path / "m.patch.json")})
    assert bridge.options == {"observed_bundle_path": str(root), "migration_registry_fingerprint": REGISTRY_FINGERPRINT}
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: bridge)
    assert _cli_code(["release", "plan", "C:\\W\\B.PcbDoc", str(tmp_path / "m.patch.json")], capsys) is None
    assert bridge.options["observed_bundle_path"] == str(root)
    # explicit options win
    mcp_server._etch_plan(bridge, {"path": "C:\\W\\B.PcbDoc", "desired_bundle_path": str(tmp_path / "m.patch.json"),
                                   "options": {"observed_bundle_path": "C:\\W\\other", "migration_registry_fingerprint": "sha256:" + "0" * 64}})
    assert bridge.options == {"observed_bundle_path": "C:\\W\\other", "migration_registry_fingerprint": "sha256:" + "0" * 64}
    # remote mode: the observed root is the host root the patch was pulled from (host_base), CLI and MCP alike
    host = _remote(tmp_path / "r", monkeypatch)
    host.plan = {"operations": []}
    mcp_server._etch_pull(host, {"path": "C:\\W\\B.PcbDoc", "bundle_path": "C:\\W\\board.observed",
                                 "select": ["pcb/dimension/*"], "only": str(tmp_path / "r.patch.json")})
    mcp_server._etch_plan(host, {"path": "C:\\W\\B.PcbDoc", "desired_bundle_path": str(tmp_path / "r.patch.json")})
    assert host.options == {"observed_bundle_path": "C:\\W\\board.observed", "migration_registry_fingerprint": REGISTRY_FINGERPRINT}
    host.options = None
    assert _cli_code(["release", "plan", "C:\\W\\B.PcbDoc", str(tmp_path / "r.patch.json")], capsys) is None
    assert host.options["observed_bundle_path"] == "C:\\W\\board.observed"


def test_pull_reply_hints_that_observed_resources_need_managed_ownership(tmp_path, monkeypatch, capsys):
    assert design_sparse.ownership_hint([{"ownership": "managed"}]) is None
    hint = design_sparse.ownership_hint([{"ownership": "observe"}, {"ownership": "managed"}])
    assert "1 of 2" in hint and '"ownership": "managed"' in hint
    root = _pull(tmp_path / "board.observed")
    owners = [item["ownership"] for item in _dimensions(root)]
    bridge = _Bridge()
    value = mcp_server._etch_pull(bridge, {"path": "C:\\W\\B.PcbDoc", "bundle_path": str(root),
                                           "select": ["pcb/dimension/*"], "only": str(tmp_path / "m.patch.json")})
    assert value.get("hint") == design_sparse.ownership_hint([{"ownership": o} for o in owners])
    assert "observe" in owners and "managed" in value["hint"]      # pulled dimensions come back observe
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: bridge)
    assert etch_cli._main(["pull", "C:\\W\\B.PcbDoc", "--bundle", str(root), "--select", "pcb/dimension/*", "--json"]) == 0
    assert json.loads(capsys.readouterr().out).get("hint") == value["hint"]


def test_first_resource_of_a_family_the_board_lacks_finds_its_collection(tmp_path):
    # C04-TEXT3 Flag 3: a new managed fill on a board without fills needed a hand-written patch.collections entry.
    root = _pull(tmp_path / "board.observed")
    first = _dimensions(root)[0]
    patch_file = tmp_path / "f.patch.json"
    design_sparse.pull_extras(root, [first["address"]], patch_file)
    patch = json.loads(patch_file.read_text())
    fill = deepcopy(first); fill.update(address="pcb/fill/f-new", resource_type="fill", ownership="managed")
    patch["resources"] = [fill]; patch_file.write_text(json.dumps(patch))
    desired, named = design_sparse.resolve(patch_file)
    assert named == ["pcb/fill/f-new"]
    assert [row["address"] for row in read_collections(Path(desired) / "manifest.json", Path(desired))["fills"]] == ["pcb/fill/f-new"]


def _managed_pull(root: Path) -> tuple[Path, str, str]:
    """A pulled root with one managed dimension (etch UnionIndex) and one observed one."""
    from etch_for_altium.pcb_mirror import _dimension_ownership_index
    plain = _pull(root.with_name("probe.observed"), xs=(0,))
    address = _dimensions(plain)[0]["address"]
    rows = [_row(0, union_index=_dimension_ownership_index(address), unique_id="AAAA0001"),
            _row(30_000_000, unique_id="BBBB0002")]
    build_bundle(project(_snapshot(rows))["bundle_input"], root)
    dims = {row["ownership"]: row["address"] for row in _dimensions(root)}
    assert set(dims) == {"managed", "observe"}
    return root, dims["managed"], dims["observe"]


def test_patch_delete_list_removes_a_managed_resource_as_one_delete_op(tmp_path):
    # SPARSE-DELETE ruling: a sparse patch is additive; only an explicit `delete: [addr]` removes, and only a managed one.
    root, managed, observed = _managed_pull(tmp_path / "board.observed")
    patch_file = tmp_path / "d.patch.json"
    design_sparse.pull_extras(root, [managed], patch_file)
    patch = json.loads(patch_file.read_text())
    patch["resources"] = []
    patch["delete"] = [managed]
    patch_file.write_text(json.dumps(patch))
    desired, named = design_sparse.resolve(patch_file)
    assert named == [managed]
    assert managed not in {row["address"] for row in _dimensions(Path(desired))}
    plan = build_pcb_plan(Path(desired), root, MIGRATION)
    assert [(op["address"], op["action"]) for op in plan["operations"]] == [(managed, "delete")]
    design_sparse.refuse_violations(plan, named)


@pytest.mark.parametrize("which, code", [("observe", "PATCH_DELETE_NOT_MANAGED"), ("unknown", "PATCH_DELETE_UNKNOWN"),
                                         ("both", "PATCH_RESOURCE_INVALID")])
def test_patch_delete_of_an_observed_unknown_or_also_edited_address_is_refused(tmp_path, which, code):
    root, managed, observed = _managed_pull(tmp_path / "board.observed")
    patch_file = tmp_path / "d.patch.json"
    design_sparse.pull_extras(root, [managed], patch_file)
    patch = json.loads(patch_file.read_text())
    target = {"observe": observed, "unknown": "pcb/dimension/nope", "both": managed}[which]
    if which != "both":
        patch["resources"] = []
    patch["delete"] = [target]
    patch_file.write_text(json.dumps(patch))
    with pytest.raises(SparseError) as caught:
        design_sparse.resolve(patch_file)
    assert caught.value.code == code and target in str(caught.value)


def test_adopt_of_a_dimension_through_a_sparse_patch_is_a_storable_adopt(tmp_path):
    # ADOPT-NOOP ruling + C04-ADOPT: text/fill/region/keepout/dimension store an adopt (UnionIndex); others refuse.
    root, managed, observed = _managed_pull(tmp_path / "board.observed")
    patch_file = tmp_path / "d.patch.json"
    design_sparse.pull_extras(root, [observed], patch_file)
    patch = json.loads(patch_file.read_text())
    patch["resources"][0]["ownership"] = "managed"
    patch_file.write_text(json.dumps(patch))
    plan = build_pcb_plan(Path(design_sparse.resolve(patch_file)[0]), root, MIGRATION)
    assert [(op["address"], op["action"]) for op in plan["operations"]] == [(observed, "adopt")]
    assert [row["reason"] for row in plan["blockers"]] == ["exact approval tuple is absent"]


# OWN-7: the component family (move one placed component through a sparse patch).
def _component(designator, key, at, locked=False):
    return {"designator": designator, "correlation_key": key, "source_unique_id": "S" + key, "at_nm": list(at),
            "side": "top", "rotation_udeg": 0, "locked": locked, "library_address": "lib:cap", "comment": "100n"}


def _board_with_parts(root: Path, components=None) -> Path:
    snapshot = _snapshot([_row(0, unique_id="U0")])
    snapshot["components"] = components or [_component("C14", "K14", (23_500_001, 14_499_999)),
                                            _component("C15", "K15", (30_000_000, 10_000_000), locked=True)]
    source = project(snapshot)["bundle_input"]
    # Footprint copper of C14 (tagged with its correlation key) and one unrelated keepout.
    from etch_for_altium.pcb_mirror import _resource
    footprint = _resource("pcb/keepout/fp-c14", "keepout", {"name": "fp"}, "IPCB_Fill", {})
    footprint["altium"]["component_key"] = "K14"
    route = _resource("pcb/route/osc", "route", {"segments": [{"altium": {"component_key": "K14"}}, {"altium": {}}]},
                      "IPCB_Track", {})
    source["collections"].setdefault("keepouts", []).extend(
        [footprint, _resource("pcb/keepout/free", "keepout", {"name": "free"}, "IPCB_Fill", {})])
    source["collections"].setdefault("routes", []).append(route)
    build_bundle(source, root)
    return root


def _move(patch_file: Path, at=("23mm", "14.5mm"), **spec) -> None:
    patch = json.loads(patch_file.read_text())
    item = patch["resources"][0]
    item["spec"]["at"] = list(at)
    item["spec"].update(spec)
    patch_file.write_text(json.dumps(patch))


def test_select_by_designator_writes_a_component_patch(tmp_path):
    root = _board_with_parts(tmp_path / "board.observed")
    value = design_sparse.pull_extras(root, ["C14"], tmp_path / "c14.patch.json")
    [row] = value["selected"]["resources"]
    assert row["resource_type"] == "component" and row["spec"]["designator"] == "C14"
    assert row["address"].startswith("pcb/component/c-") and value["patch_addresses"] == [row["address"]]


def test_component_move_merges_unit_strings_and_plans_one_update_plus_follow_ops(tmp_path):
    root = _board_with_parts(tmp_path / "board.observed")
    patch_file = tmp_path / "c14.patch.json"
    address = design_sparse.pull_extras(root, ["C14"], patch_file)["patch_addresses"][0]
    _move(patch_file, rotation=90)
    desired, named = design_sparse.resolve(patch_file)
    [row] = [r for r in read_collections(Path(desired) / "manifest.json", Path(desired))["components"] if r["address"] == address]
    assert row["spec"]["at_nm"] == [23_000_000, 14_500_000] and row["spec"]["rotation_udeg"] == 90_000_000
    assert row["ownership"] == "managed" and "at" not in row["spec"] and "rotation" not in row["spec"]
    plan = build_pcb_plan(Path(desired), root, MIGRATION)
    assert [(op["address"], op["action"]) for op in plan["operations"]] == [(address, "update")]
    design_sparse.refuse_violations(plan, named)
    follows = design_sparse.follow_ops(patch_file)
    assert [(op["address"], op["action"]) for op in follows] == [("pcb/keepout/fp-c14", "follows-component"),
                                                                 ("pcb/route/osc", "follows-component")]
    assert follows[1]["segments"] == 1 and all(op["component"] == address for op in follows)
    assert follows[0]["before_component_at_nm"] == [23_500_001, 14_499_999]


@pytest.mark.parametrize("edit, code", [
    ({"at": ["23", "14.5mm"]}, "BARE_LENGTH"),
    ({"at": [23_000_000, "14.5mm"]}, "BARE_LENGTH"),
    ({"at": ["23mm"]}, "PATCH_RESOURCE_INVALID"),
    ({"designator": "C99"}, "PATCH_FIELD_NOT_WRITABLE"),
    ({"side": "left"}, "PATCH_RESOURCE_INVALID"),
])
def test_component_patch_field_errors_are_named(tmp_path, edit, code):
    root = _board_with_parts(tmp_path / "board.observed")
    patch_file = tmp_path / "c14.patch.json"
    design_sparse.pull_extras(root, ["C14"], patch_file)
    patch = json.loads(patch_file.read_text())
    patch["resources"][0]["spec"].update(edit)
    patch_file.write_text(json.dumps(patch))
    with pytest.raises(SparseError) as caught:
        design_sparse.resolve(patch_file)
    assert caught.value.code == code


def test_primitive_lock_alone_does_not_block_a_component_move(tmp_path):
    # BUILD5D: Altium's "Lock Primitives" is on by default and only stops a component's own primitives from moving
    # one by one; it is not a position lock. Only `locked` (position lock) refuses the move.
    c14 = _component("C14", "K14", (23_500_001, 14_499_999))
    c14["primitive_lock"] = True
    root = _board_with_parts(tmp_path / "board.observed", [c14])
    patch_file = tmp_path / "c14.patch.json"
    design_sparse.pull_extras(root, ["C14"], patch_file)
    _move(patch_file)
    desired, _named = design_sparse.resolve(patch_file)
    assert desired


def test_locked_component_and_unknown_or_ambiguous_designators_are_refused(tmp_path):
    root = _board_with_parts(tmp_path / "board.observed")
    patch_file = tmp_path / "c15.patch.json"
    design_sparse.pull_extras(root, ["C15"], patch_file)
    _move(patch_file)
    with pytest.raises(SparseError) as caught:
        design_sparse.resolve(patch_file)
    assert caught.value.code == "PATCH_COMPONENT_LOCKED"
    with pytest.raises(SparseError) as caught:
        design_sparse.pull_extras(root, ["C99"], None)
    assert caught.value.code == "SELECT_NO_MATCH"
    twins = {"components": [{"address": f"pcb/component/c-{i}", "resource_type": "component",
                             "spec": {"designator": "C1"}} for i in range(2)]}
    with pytest.raises(SparseError) as caught:
        design_sparse.selected_rows(twins, ["C1"])
    assert caught.value.code == "SELECT_DESIGNATOR_AMBIGUOUS"
