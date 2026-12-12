"""IR-4C: a declared placement / room file (compiled from a Board's placement() / rooms()) bound against a pulled
PcbDoc bundle offline, and `etch board place` (pull -> bind -> design.pcb.plan, apply unless --dry-run)."""
import copy
import json

import pytest

from etch_for_altium import etch_board_place
from etch_for_altium.managed_bridge import ManagedBridgeError
from etch_for_altium.placement_moves import PLAN_SCHEMA, apply_placement_moves, bind_declared
from etch_for_altium.room_edits import PLAN_SCHEMA as ROOM_SCHEMA, apply_room_plan, bind_rooms

MM = 1_000_000
DEG = 1_000_000


def resource(address, kind, spec):
    return {"schema": "org.etch.pcb-resource", "version": 2, "address": address, "resource_type": kind,
            "ownership": "observed", "spec": spec, "altium": {"properties": {}}}


def component(designator, x, y, rotation=0, side="top"):
    return resource(f"pcb/component/{designator.lower()}", "component",
                    {"designator": designator, "at_nm": [x, y], "rotation_udeg": rotation, "side": side})


def bundle():
    cls = resource("pcb/class/a", "class", {"name": "PWR", "class_kind": "component",
                                            "member_addresses": ["pcb/component/u1"], "generated": False})
    cls["altium"]["properties"]["native_member_kind"] = 1
    room = resource("pcb/room/r", "room", {"name": "PWR", "component_class_address": "pcb/class/a",
                                           "boundary_nm": [[0, 0], [MM, 0], [MM, MM], [0, MM]], "shape_kind": "rectangle",
                                           "rectangle_nm": [0, 0, MM, MM], "constraint_layer_id": 1,
                                           "constraint_layer_name": "eV6_TopLayer", "confinement_style": 0,
                                           "lock_components": False, "enabled": True, "priority": 1})
    room["altium"]["properties"]["native_rule_kind"] = 7
    return {"classes": [cls], "rooms": [room],
            "components": [component("U1", 0, 0), component("C1", 5 * MM, 5 * MM, 90 * DEG), component("C2", MM, MM)]}


def declared(*moves):
    return {"schema": PLAN_SCHEMA, "status": "declared",
            "moves": [{"designator": d, "to": {"at_nm": list(at), "rotation_udeg": rot}, "side": side}
                      for d, at, rot, side in moves]}


def rect_room(name, cls, x2, *, action="create"):
    return {"action": action, "name": name, "component_class": cls, "boundary_nm": [[0, 0], [x2, 0], [x2, MM], [0, MM]],
            "shape_kind": "rectangle", "rectangle_nm": [0, 0, x2, MM], "constraint_layer_id": 1,
            "constraint_layer_name": "eV6_TopLayer", "confinement_style": 0, "lock_components": False, "enabled": True}


def room_file(rooms, classes):
    return {"schema": ROOM_SCHEMA, "status": "planned", "rooms": rooms,
            "component_classes": [{"action": "create", "name": n, "members": m} for n, m in classes]}


# ---- placement ----

def test_bind_fills_from_and_drops_parts_already_in_place():
    data = bundle()
    plan = bind_declared(data, declared(("U1", (2 * MM, 3 * MM), 180 * DEG, "top"),
                                        ("C1", (5 * MM, 5 * MM), 90 * DEG, "top")))
    assert plan["schema"] == PLAN_SCHEMA and plan["status"] == "planned"
    assert [m["designator"] for m in plan["moves"]] == ["U1"]
    assert plan["moves"][0]["from"] == {"at_nm": [0, 0], "rotation_udeg": 0, "side": "top"}
    assert plan["moves"][0]["to"] == {"at_nm": [2 * MM, 3 * MM], "rotation_udeg": 180 * DEG, "side": "top"}
    assert apply_placement_moves(data, plan) == ["U1"]
    assert data["components"][0]["spec"]["at_nm"] == [2 * MM, 3 * MM]


def test_bind_rotation_is_compared_modulo_a_turn():
    plan = bind_declared(bundle(), declared(("C1", (5 * MM, 5 * MM), 450 * DEG, "top")))
    assert plan["status"] == "no-change" and plan["moves"] == []


# PLACE-TOL1: Altium reads a declared 24229999 nm back as 24230000 (BENCH1R-4R C12). The dry-run uses the planner's
# native-unit tolerance (design_plan.HALF_NATIVE_UNIT_NM), so a 1 nm readback difference is no move.
def c12_bundle():
    return {"components": [component("C12", 24_230_000, 14_249_999, 90 * DEG)]}


def test_bind_one_nm_readback_difference_is_no_move():
    plan = bind_declared(c12_bundle(), declared(("C12", (24_229_999, 14_250_000), 90 * DEG, "top")))
    assert plan["status"] == "no-change" and plan["moves"] == []


@pytest.mark.parametrize("to", [(24_240_000, 14_249_999), (24_230_000, 14_239_999), (24_230_002, 14_249_999)])
def test_bind_real_move_beyond_the_tolerance_is_reported(to):
    plan = bind_declared(c12_bundle(), declared(("C12", to, 90 * DEG, "top")))
    assert [m["designator"] for m in plan["moves"]] == ["C12"]
    assert plan["moves"][0]["from"]["at_nm"] == [24_230_000, 14_249_999]
    assert plan["moves"][0]["to"]["at_nm"] == list(to)


@pytest.mark.parametrize("rotation", [90 * DEG + 1, 270 * DEG])
def test_bind_rotation_compare_is_unchanged_within_the_position_tolerance(rotation):
    plan = bind_declared(c12_bundle(), declared(("C12", (24_229_999, 14_250_000), rotation, "top")))
    assert [m["designator"] for m in plan["moves"]] == ["C12"]


def test_bind_tolerance_is_the_planner_constant():
    from etch_for_altium import design_plan, placement_moves
    assert placement_moves.HALF_NATIVE_UNIT_NM is design_plan.HALF_NATIVE_UNIT_NM


def test_apply_accepts_a_one_nm_readback_drift_of_from_and_refuses_a_real_one():
    data = c12_bundle()
    plan = {"schema": PLAN_SCHEMA, "status": "planned",
            "moves": [{"designator": "C12", "from": {"at_nm": [24_229_999, 14_250_000], "rotation_udeg": 90 * DEG},
                       "to": {"at_nm": [20 * MM, 10 * MM], "rotation_udeg": 0}}]}
    assert apply_placement_moves(data, plan) == ["C12"]
    assert data["components"][0]["spec"]["at_nm"] == [20 * MM, 10 * MM]
    plan["moves"][0]["from"]["at_nm"] = [24_220_000, 14_249_999]
    with pytest.raises(ValueError, match="moved since the plan"):
        apply_placement_moves(c12_bundle(), plan)


@pytest.mark.parametrize("document, message", [
    (declared(("U9", (0, 0), 0, "top")), "U9"),
    (declared(("U1", (0, 0), 0, "top"), ("U1", (MM, 0), 0, "top")), "twice"),
    (declared(("U1", (0, 0), 0, "middle")), "side"),
    ({"schema": "x", "status": "declared", "moves": []}, "not a declared placement"),
    ({"schema": PLAN_SCHEMA, "status": "planned", "moves": []}, "declared"),
])
def test_bind_refusals(document, message):
    with pytest.raises(ValueError, match=message):
        bind_declared(bundle(), document)


def test_side_flip_reaches_the_edited_collection():
    data = bundle()
    plan = bind_declared(data, declared(("C2", (MM, MM), 0, "bottom")))
    assert plan["moves"][0]["to"]["side"] == "bottom"
    apply_placement_moves(data, plan)
    spec = data["components"][2]["spec"]
    assert spec["side"] == "bottom" and data["components"][2]["ownership"] == "managed"


def test_second_bind_after_apply_is_empty():
    data = bundle()
    document = declared(("U1", (2 * MM, 3 * MM), 90 * DEG, "bottom"), ("C2", (4 * MM, MM), 0, "top"))
    apply_placement_moves(data, bind_declared(data, document))
    again = bind_declared(data, document)
    assert again["status"] == "no-change" and again["moves"] == []


# ---- rooms ----

def test_bind_rooms_create_when_absent():
    data = bundle()
    plan = bind_rooms(data, room_file([rect_room("DECAP", "DECAP", 2 * MM)], [("DECAP", ["C1", "C2"])]))
    assert plan["status"] == "planned"
    assert [(r["action"], r["name"]) for r in plan["rooms"]] == [("create", "DECAP")]
    assert plan["component_classes"] == [{"action": "create", "name": "DECAP", "members": ["C1", "C2"]}]
    apply_room_plan(data, plan)
    assert {r["spec"]["name"] for r in data["rooms"]} == {"PWR", "DECAP"}


def test_bind_rooms_update_shape_and_members():
    data = bundle()
    plan = bind_rooms(data, room_file([rect_room("PWR", "PWR", 3 * MM)], [("PWR", ["U1", "C1"])]))
    assert [(r["action"], r["rectangle_nm"]) for r in plan["rooms"]] == [("update", [0, 0, 3 * MM, MM])]
    assert plan["component_classes"] == [{"action": "update", "name": "PWR", "add": ["C1"], "remove": []}]
    apply_room_plan(data, plan)
    assert data["rooms"][0]["spec"]["rectangle_nm"] == [0, 0, 3 * MM, MM]
    assert data["classes"][0]["spec"]["member_addresses"] == ["pcb/component/c1", "pcb/component/u1"]


def test_bind_rooms_nothing_when_equal():
    plan = bind_rooms(bundle(), room_file([rect_room("PWR", "PWR", MM)], [("PWR", ["U1"])]))
    assert plan["status"] == "no-change" and plan["rooms"] == [] and plan["component_classes"] == []


def test_second_room_bind_after_apply_is_empty():
    data = bundle()
    document = room_file([rect_room("DECAP", "DECAP", 2 * MM), rect_room("PWR", "PWR", 3 * MM)],
                         [("DECAP", ["C1"]), ("PWR", ["U1", "C2"])])
    apply_room_plan(data, bind_rooms(data, document))
    again = bind_rooms(data, document)
    assert again["status"] == "no-change" and again["rooms"] == [] and again["component_classes"] == []


@pytest.mark.parametrize("mutate, message", [
    (lambda d: d["component_classes"][0]["members"].append("U9"), "U9"),
    (lambda d: d["rooms"][0].update(constraint_layer_id=32, constraint_layer_name="eV6_BottomLayer"), "constraint_layer"),
    (lambda d: d["rooms"][0].update(component_class="OTHER"), "OTHER"),
    (lambda d: d.update(status="no-change"), "planned"),
])
def test_bind_rooms_refusals(mutate, message):
    document = room_file([rect_room("PWR", "PWR", MM)], [("PWR", ["U1"])])
    mutate(document)
    with pytest.raises(ValueError, match=message):
        bind_rooms(bundle(), document)


# ---- etch board place (stubbed host) ----

class Host:
    """A stubbed host: design.pcb.pull returns the bundle, plan/apply record the desired collections."""

    def __init__(self, data, owned=()):
        self.data, self.calls, self.owned_pours = data, [], set(owned)

    def owned(self, native_pcb):
        """The polygon rows of the project state file (POUR-WRITE1D); an apply writes a row per managed pour."""
        self.calls.append(("owned", native_pcb))
        return set(self.owned_pours)

    def move_state(self, native_pcb, moves):
        self.calls.append(("move_state", native_pcb))
        for m in moves:
            self.owned_pours = (self.owned_pours - {m["from"]}) | {m["to"]}
        return "sha256:moved"

    def state_snapshot(self, native_pcb):
        self.calls.append(("state_snapshot", native_pcb))
        return frozenset(self.owned_pours)

    def restore_state(self, native_pcb, snapshot):
        self.calls.append(("restore_state", native_pcb))
        self.owned_pours = set(snapshot)

    def pull(self, native_pcb):
        self.calls.append(("pull", native_pcb))
        return copy.deepcopy(self.data)

    def plan(self, native_pcb, collections):
        self.calls.append(("plan", native_pcb))
        self.desired = collections
        return {"plan_hash": "sha256:p", "operations": 2}

    def apply(self, native_pcb, collections, planned):
        self.calls.append(("apply", planned["plan_hash"]))
        self.data = copy.deepcopy(collections)
        self.owned_pours |= {r["address"] for r in collections.get("polygons", [])
                             if r["resource_type"] == "polygon" and r.get("ownership") == "managed"}
        return {"receipt_path": "r.json"}


def files(tmp_path):
    placement = tmp_path / "Bench.placement.json"
    placement.write_text(json.dumps(declared(("U1", (2 * MM, 3 * MM), 0, "top"), ("C2", (MM, MM), 0, "bottom"))))
    rooms = tmp_path / "Bench.rooms.json"
    rooms.write_text(json.dumps(room_file([rect_room("DECAP", "DECAP", 2 * MM)], [("DECAP", ["C1"])])))
    return placement, rooms


def test_board_place_dry_run_returns_the_plan_and_writes_nothing(tmp_path):
    host = Host(bundle())
    placement, rooms = files(tmp_path)
    summary = etch_board_place.place(host, "C:\\E\\B.PcbDoc", placement=placement, rooms=rooms, dry_run=True)
    assert [c[0] for c in host.calls] == ["pull", "plan"]
    assert summary["moves"] == ["U1", "C2"] and summary["rooms"] == {"create": ["DECAP"], "update": []}
    assert summary["classes"] == {"create": ["DECAP"], "update": []}
    assert summary["plan"] == {"plan_hash": "sha256:p", "operations": 2} and summary["applied"] is False
    assert host.data == bundle()
    lines = etch_board_place.format_place(summary)
    assert lines[0].startswith("warning: BOARD_OUTLINE_UNAVAILABLE: ")  # BOARDFIX6: bundle() has no outline
    assert lines[1].startswith("would change: 2 moves, 1 room created")


def test_board_place_apply_then_second_run_is_a_no_op(tmp_path):
    host = Host(bundle())
    placement, rooms = files(tmp_path)
    first = etch_board_place.place(host, "C:\\E\\B.PcbDoc", placement=placement, rooms=rooms)
    assert first["applied"] is True and [c[0] for c in host.calls] == ["pull", "plan", "state_snapshot", "apply"]
    host.calls.clear()
    second = etch_board_place.place(host, "C:\\E\\B.PcbDoc", placement=placement, rooms=rooms)
    assert [c[0] for c in host.calls] == ["pull"] and second["moves"] == [] and second["plan"] is None
    assert etch_board_place.format_place(second) == ["placement, rooms and pours already match"]


def test_board_place_pours_create_then_second_run_is_a_no_op(tmp_path):
    from etch_for_altium.design.pours import POUR_DEFAULTS, pour_address, pours_document
    data = bundle()
    data["nets"] = [resource("pcb/net/gnd", "net", {"net_name": "GND"})]
    data["layers"] = [resource("pcb/layer-stack/main", "layer-stack", {"layers": [
        {"layer_id": 1, "name": "Top Layer", "role": "signal"}, {"layer_id": 32, "name": "Bottom Layer", "role": "signal"}]})]
    pours = tmp_path / "Bench.pours.json"
    pours.write_text(json.dumps(pours_document({"board": "Bench", "pours": [
        {"name": "GND_BOTTOM", "net": "GND", "layer": "Bottom Layer", "order": 1,
         "boundary_nm": [[0, 0], [MM, 0], [MM, MM]], "pour_settings": dict(POUR_DEFAULTS)}]})))
    host = Host(data)
    first = etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=pours)
    assert first["pours"] == {"create": ["GND_BOTTOM"], "update": [], "adopt": [], "remove": [], "move": []}
    assert first["pour_order_changed"] is True
    created = next(r for r in host.desired["polygons"] if r["resource_type"] == "polygon")
    assert (created["address"], created["spec"]["net_address"], created["spec"]["layer_id"]) \
        == (pour_address("GND_BOTTOM"), "pcb/net/gnd", 32)
    assert etch_board_place.format_place(first)[0] == "changed: 1 pour created, pour order updated"
    host.calls.clear()
    second = etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=pours)
    assert [c[0] for c in host.calls] == ["pull", "owned"] and second["plan"] is None


def test_poursum1_a_pour_read_back_on_the_native_grid_is_not_counted_as_updated(tmp_path):
    """POURSUM1 (POURCONV7 flag 3): the second run of an applied pour whose outline reads back on the 2.54 nm native
    grid (declared 1000000 nm -> 1000001 nm) plans 0 operations, so the summary counts 0 pours updated."""
    from etch_for_altium import project_state
    from etch_for_altium.design.pours import POUR_DEFAULTS, pours_document
    data = bundle()
    data["nets"] = [resource("pcb/net/gnd", "net", {"net_name": "GND"})]
    data["layers"] = [resource("pcb/layer-stack/main", "layer-stack", {"layers": [
        {"layer_id": 1, "name": "Top Layer", "role": "signal"}, {"layer_id": 32, "name": "Bottom Layer", "role": "signal"}]})]
    pours = tmp_path / "Bench.pours.json"
    pours.write_text(json.dumps(pours_document({"board": "Bench", "pours": [
        {"name": "GND_BOTTOM", "net": "GND", "layer": "Bottom Layer", "order": 1,
         "boundary_nm": [[0, 0], [MM, 0], [MM, MM]], "pour_settings": dict(POUR_DEFAULTS)}]})))
    host = Host(data)
    etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=pours)
    for row in host.data["polygons"]:
        if row["resource_type"] == "polygon":
            snapped = project_state._snap_native_lengths(row["spec"]["boundary"], False)
            assert snapped != row["spec"]["boundary"]  # the read-back really differs from the declared outline
            row["spec"]["boundary"] = snapped
    host.calls.clear()
    second = etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=pours, dry_run=True)
    assert second["pours"]["update"] == [] and second["plan"] is None
    assert etch_board_place.format_place(second) == ["placement, rooms and pours already match"]


def test_board_place_needs_a_file(tmp_path):
    with pytest.raises(ValueError, match="--placement"):
        etch_board_place.place(Host(bundle()), "C:\\E\\B.PcbDoc")


# ---- etch board place (real BridgeHost, recording bridge): every host call carries what the action requires ----

class RecordingBridge:
    """Records each bridge call; design.pcb.pull writes a pulled root, plan returns a plan_id."""

    def __init__(self):
        self.calls = []

    def call(self, action, params):
        self.calls.append((action, copy.deepcopy(params)))
        if action == "design.pcb.plan":
            return {"result": {"plan_id": "plan-1", "plan_summary": {"plan_hash": "sha256:p", "operations": 2}}}
        return {"result": {"status": "applied", "receipt_path": "r.json"}}


def _pulled_root(root):
    root.mkdir(parents=True, exist_ok=True)
    (root / "manifest.json").write_text(json.dumps({"document_kind": "pcbdoc", "document_id": "pcb/b",
                                                    "native": {}, "policy_hash": "sha256:h"}))


def _host_schema_errors(action, params):
    """The host's own param schema (generated/action-schemas.json, old names mapped by action-aliases.json)."""
    import jsonschema
    from pathlib import Path
    root = Path(__file__).resolve().parents[1] / "generated"
    schema = json.loads((root / "action-schemas.json").read_text(encoding="utf-8"))["params"][action]
    renames = json.loads((root / "action-aliases.json").read_text(encoding="utf-8"))["params"].get(action, {})
    canonical = {renames.get(key, key): value for key, value in params.items()}
    return [error.message for error in jsonschema.Draft202012Validator(schema).iter_errors(canonical)]


@pytest.mark.parametrize("mode", ["local", "remote"])
def test_board_place_bridge_calls_carry_every_field_the_host_requires(tmp_path, monkeypatch, mode):
    from types import SimpleNamespace
    from etch_for_altium import design_merkle, design_sparse, etch_daily
    from etch_for_altium.schema_migrations import REGISTRY_FINGERPRINT
    monkeypatch.setattr(design_sparse, "_collections", lambda root: bundle())
    monkeypatch.setattr(design_sparse, "mirror", lambda stager, host_root, root: _pulled_root(root))
    monkeypatch.setattr(design_sparse, "upload_root", lambda stager, local, desired: None)
    monkeypatch.setattr(etch_daily, "Stager", lambda bridge, settings: None)
    monkeypatch.setattr(design_merkle, "read_root_document", lambda manifest, root, name: {})
    monkeypatch.setattr(design_merkle, "build_bundle", lambda source, out: {"manifest": {"content_hash": "sha256:c"}})
    bridge = RecordingBridge()
    host = etch_board_place.BridgeHost(bridge, SimpleNamespace(mode=mode, state_dir=str(tmp_path / "state")))
    pull = host.pull
    def pull_and_write(native_pcb):
        if mode == "local":
            monkeypatch.setattr(bridge, "call", _writing(bridge.call))
        return pull(native_pcb)
    host.pull = pull_and_write
    placement, rooms = files(tmp_path)
    summary = etch_board_place.place(host, str(tmp_path / "B.PcbDoc"), placement=placement, rooms=rooms)
    assert summary["applied"] is True
    actions = [action for action, _ in bridge.calls]
    assert actions == ["design.pcb.pull", "design.pcb.plan", "design.pcb.apply"]
    for action, params in bridge.calls:
        assert _host_schema_errors(action, params) == [], action
    pulled = bridge.calls[0][1]["output_directory"]
    plan = bridge.calls[1][1]
    assert plan["observed_bundle_path"] == (pulled if mode == "remote" else str(host.root))
    assert plan["migration_registry_fingerprint"] == REGISTRY_FINGERPRINT
    assert bridge.calls[2][1] == {"plan_id": "plan-1"}


def _writing(call):
    """Local mode: the host writes the pulled root at output_directory itself."""
    from pathlib import Path
    def wrapped(action, params):
        if action == "design.pcb.pull":
            _pulled_root(Path(params["output_directory"]))
        return call(action, params)
    return wrapped


# ---- POUR-WRITE1D (H220): adoption by source match, the host reads the project state file ----

def _pour_bundle_and_file(tmp_path, observed_pour: bool):
    from etch_for_altium.design.pours import POUR_DEFAULTS, pours_document
    from etch_for_altium.pour_edits import bind_pours
    data = bundle()
    data["nets"] = [resource("pcb/net/gnd", "net", {"net_name": "GND"})]
    data["layers"] = [resource("pcb/layer-stack/main", "layer-stack", {"layers": [
        {"layer_id": 1, "name": "Top Layer", "role": "signal"}, {"layer_id": 32, "name": "Bottom Layer", "role": "signal"}]})]
    document = pours_document({"board": "Bench", "pours": [
        {"name": "GND_BOTTOM", "net": "GND", "layer": "Bottom Layer", "order": 1,
         "boundary_nm": [[0, 0], [MM, 0], [MM, MM]], "pour_settings": dict(POUR_DEFAULTS)}]})
    pours = tmp_path / "Bench.pours.json"
    pours.write_text(json.dumps(document))
    if observed_pour:  # the pour as an earlier apply left it, reported "observe" by the pull
        data, _ = bind_pours(data, document)
        for row in data["polygons"]:
            row["ownership"] = "observe"
    return data, pours


def test_pour_write1d_place_adopts_an_unchanged_pour_the_state_does_not_own(tmp_path):
    from etch_for_altium.design.pours import pour_address
    data, pours = _pour_bundle_and_file(tmp_path, observed_pour=True)
    host = Host(data)
    first = etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=pours)
    assert first["pours"]["adopt"] == ["GND_BOTTOM"] and first["applied"] is True
    assert first["pours"]["create"] == first["pours"]["update"] == []
    assert host.owned_pours == {pour_address("GND_BOTTOM")}
    host.calls.clear()
    second = etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=pours)
    assert [c[0] for c in host.calls] == ["pull", "owned"] and second["plan"] is None


def test_pour_write1d_place_removes_an_owned_pour_dropped_from_source(tmp_path):
    from etch_for_altium.design.pours import pours_document
    data, _ = _pour_bundle_and_file(tmp_path, observed_pour=True)
    address = next(r["address"] for r in data["polygons"] if r["resource_type"] == "polygon")
    empty = tmp_path / "Empty.pours.json"
    empty.write_text(json.dumps(pours_document({"board": "Bench", "pours": []})))
    host = Host(data, owned={address})
    summary = etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=empty)
    assert summary["pours"]["remove"] == ["GND_BOTTOM"] and summary["applied"] is True
    assert address not in {r["address"] for r in host.desired["polygons"]}
    # not owned: the same pour is never touched
    untouched = etch_board_place.place(Host(data), "C:\\E\\B.PcbDoc", pours=empty)
    assert untouched["pours"]["remove"] == [] and untouched["plan"] is None


@pytest.mark.parametrize("mode", ["local", "remote"])
def test_pour_write1d_bridge_host_reads_the_project_state_file(tmp_path, monkeypatch, mode):
    from types import SimpleNamespace
    from etch_for_altium import etch_daily, project_state
    state = project_state.empty_state()
    state["resources"] = [{"address": "pcb/polygon/a", "resource_type": "polygon", "ownership": "managed",
                           "native_id": None, "name": "A", "last_applied_hash": "sha256:" + "0" * 64},
                          {"address": "pcb/room/r", "resource_type": "room", "ownership": "managed",
                           "native_id": None, "name": "R", "last_applied_hash": "sha256:" + "1" * 64}]
    project = tmp_path / "proj"
    (project / ".etch").mkdir(parents=True)
    (project / "B.PrjPcb").write_text("")
    project_state.write(project / ".etch" / "state.json", state)
    if mode == "local":
        host = etch_board_place.BridgeHost(RecordingBridge(), SimpleNamespace(mode=mode, state_dir=str(tmp_path / "s")))
        assert set(host.owned(str(project / "B.PcbDoc"))) == {"pcb/polygon/a"}
        assert set(host.owned(str(tmp_path / "none" / "B.PcbDoc"))) == set()
        return
    asked = []
    class Stager:
        def __init__(self, bridge, settings): pass
        def remote_sha256(self, native):
            asked.append(native)
            return "ab" * 32 if native.startswith("C:\\P\\") else None
    class Bridge(RecordingBridge):
        def download_artifact(self, native, digest, target):
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes((project / ".etch" / "state.json").read_bytes())
    monkeypatch.setattr(etch_daily, "Stager", Stager)
    monkeypatch.setattr(etch_daily, "_is_local", lambda settings: False)
    host = etch_board_place.BridgeHost(Bridge(), SimpleNamespace(mode=mode, state_dir=str(tmp_path / "s")),
                                       native_project="C:\\P\\B.PrjPcb")
    assert set(host.owned("C:\\P\\sub\\B.PcbDoc")) == {"pcb/polygon/a"} and asked == ["C:\\P\\.etch\\state.json"]
    missing = etch_board_place.BridgeHost(Bridge(), SimpleNamespace(mode=mode, state_dir=str(tmp_path / "s")))
    assert missing.owned("D:\\X\\B.PcbDoc") == {}


def test_pour_moved1_place_renamed_pour_with_moved_is_state_only(tmp_path):
    from etch_for_altium.design.pours import pour_address
    data, pours = _pour_bundle_and_file(tmp_path, observed_pour=True)
    host = Host(data)
    etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=pours)
    doc = json.loads(pours.read_text())
    doc["polygons"][0]["address"] = doc["polygon_manager"]["order"][0] = pour_address("GND_MAIN")
    doc["moved"] = [{"from": pour_address("GND_BOTTOM"), "to": pour_address("GND_MAIN"), "from_name": "GND_BOTTOM", "to_name": "GND_MAIN"}]
    moved = tmp_path / "Moved.pours.json"
    moved.write_text(json.dumps(doc))  # address moved, pour name kept: the move alone writes nothing to the board
    host.calls.clear()
    dry = etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=moved, dry_run=True)
    assert dry["pours"]["move"] == ["GND_BOTTOM -> GND_MAIN"] and [c[0] for c in host.calls] == ["pull", "owned"]
    assert etch_board_place.format_place(dry)[0] == "would change: 1 pour moved (state only)"
    host.calls.clear()
    summary = etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=moved)
    assert [c[0] for c in host.calls] == ["pull", "owned", "move_state"] and summary["state_moved"] == "sha256:moved"
    assert summary["pours"]["create"] == summary["pours"]["remove"] == summary["pours"]["update"] == []
    assert host.owned_pours == {pour_address("GND_MAIN")}
    host.calls.clear()
    again = etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=moved)
    # the stub's rows are address-only (no fingerprint), so its rerun re-adopts by name; the fingerprinted rerun is a
    # no-op (test_pour_moved1_rename_with_moved_is_one_move_and_no_create_or_remove)
    assert "move_state" not in [c[0] for c in host.calls] and again["pours"]["move"] == []
    assert again["pours"]["create"] == again["pours"]["remove"] == []


def _renamed_with_moved(tmp_path, host):
    """Apply the stub board, then rename its pour GND_BOTTOM -> GND_MAIN (address and name) with a moved block."""
    from etch_for_altium.design.pours import pour_address
    _data, pours = _pour_bundle_and_file(tmp_path, observed_pour=True)
    etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=pours)
    doc = json.loads(pours.read_text())
    doc["polygons"][0]["address"] = doc["polygon_manager"]["order"][0] = pour_address("GND_MAIN")
    doc["polygons"][0]["spec"]["name"] = "GND_MAIN"
    doc["moved"] = [{"from": pour_address("GND_BOTTOM"), "to": pour_address("GND_MAIN"), "from_name": "GND_BOTTOM", "to_name": "GND_MAIN"}]
    moved = tmp_path / "Renamed.pours.json"
    moved.write_text(json.dumps(doc))
    host.calls.clear()
    return moved, pour_address


def test_pour_moved2_dry_run_lists_the_move_beside_the_plan_and_writes_no_state(tmp_path):
    host = Host(_pour_bundle_and_file(tmp_path, observed_pour=True)[0])
    moved, pour_address = _renamed_with_moved(tmp_path, host)
    owned = set(host.owned_pours)
    dry = etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=moved, dry_run=True)
    assert [c[0] for c in host.calls] == ["pull", "owned", "plan"] and host.owned_pours == owned
    assert dry["pours"]["move"] == ["GND_BOTTOM -> GND_MAIN"] and "state_moved" not in dry
    assert etch_board_place.format_place(dry)[0].startswith("would change: 1 pour moved (state only)")


def test_pour_moved2_apply_writes_the_move_behind_the_plan_then_replans(tmp_path):
    host = Host(_pour_bundle_and_file(tmp_path, observed_pour=True)[0])
    moved, pour_address = _renamed_with_moved(tmp_path, host)
    summary = etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=moved)
    assert [c[0] for c in host.calls] == ["pull", "owned", "plan", "state_snapshot", "move_state", "plan", "apply"]
    assert summary["state_moved"] == "sha256:moved" and summary["applied"] and summary["pours"]["move"] == ["GND_BOTTOM -> GND_MAIN"]
    # the stub's apply adds rows at the pulled (address-only) collection address, so only the moved row is checked
    # here; the Worker's fingerprinted rows are proven live (POUR-MOVED2 live table)
    assert pour_address("GND_MAIN") in host.owned_pours


def test_pour_moved2_failed_apply_moves_the_state_back(tmp_path):
    host = Host(_pour_bundle_and_file(tmp_path, observed_pour=True)[0])
    moved, pour_address = _renamed_with_moved(tmp_path, host)
    owned = set(host.owned_pours)
    def boom(*_args):
        host.calls.append(("apply", None))
        raise ManagedBridgeError(409, {"error": {"code": "DESIGN_PLAN_STALE", "message": "DESIGN_PLAN_STALE"}})
    host.apply = boom
    with pytest.raises(RuntimeError, match="DESIGN_PLAN_STALE"):
        etch_board_place.place(host, "C:\\E\\B.PcbDoc", pours=moved)
    assert [c[0] for c in host.calls] == ["pull", "owned", "plan", "state_snapshot", "move_state", "plan", "apply",
                                          "restore_state"]
    assert host.owned_pours == owned


def _state_project(tmp_path):
    from etch_for_altium import project_state
    state = project_state.empty_state()
    state["resources"] = [{"address": "pcb/polygon/a", "resource_type": "polygon", "ownership": "managed",
                           "native_id": None, "name": "A", "last_applied_hash": "sha256:" + "0" * 64}]
    project = tmp_path / "proj"
    (project / ".etch").mkdir(parents=True)
    (project / "B.PrjPcb").write_text("")
    project_state.write(project / ".etch" / "state.json", state)
    return project, project / ".etch" / "state.json"


@pytest.mark.parametrize("fail_in", ["move", "apply"])
def test_auth1_rolled_back_place_leaves_state_json_byte_identical(tmp_path, fail_in):
    """AUTH1 (BENCH1R retro item 7): a place whose write fails (the Worker rolled the PcbDoc back) restores
    .etch/state.json to its exact pre-write bytes, also after the state move and a Worker-side state write."""
    from types import SimpleNamespace
    project, path = _state_project(tmp_path)
    before = path.read_bytes()
    host = etch_board_place.BridgeHost(RecordingBridge(), SimpleNamespace(mode="local", state_dir=str(tmp_path / "s")))
    pcb = str(project / "B.PcbDoc")
    snapshot = host.state_snapshot(pcb)
    host.move_state(pcb, [{"from": "pcb/polygon/a", "to": "pcb/polygon/b"}])
    if fail_in == "apply":
        path.write_text(path.read_text().replace('"serial":1', '"serial":7'))   # the Worker's own state write
    assert path.read_bytes() != before
    host.restore_state(pcb, snapshot)
    assert path.read_bytes() == before


def test_auth1_rolled_back_place_through_place_restores_state_bytes(tmp_path):
    from types import SimpleNamespace
    project, path = _state_project(tmp_path)
    before = path.read_bytes()

    class Rolled(etch_board_place.BridgeHost):
        def pull(self, native_pcb):
            return bundle()

        def plan(self, native_pcb, collections):
            return {"plan_id": "p1"}

        def apply(self, native_pcb, collections, planned):
            path.write_text(path.read_text().replace('"serial":0', '"serial":3'))
            raise ManagedBridgeError(500, {"error": {"code": "DESIGN_APPLY_ROLLED_BACK", "message": "rolled back"}})

    host = Rolled(RecordingBridge(), SimpleNamespace(mode="local", state_dir=str(tmp_path / "s")))
    placement = tmp_path / "B.placement.json"
    placement.write_text(json.dumps(declared(("U1", (2 * MM, 3 * MM), 0, "top"))))
    with pytest.raises(RuntimeError, match="rolled back"):
        etch_board_place.place(host, str(project / "B.PcbDoc"), placement=placement)
    assert path.read_bytes() == before


def test_auth1_restore_without_a_prior_state_removes_the_new_file(tmp_path):
    from types import SimpleNamespace
    project, path = _state_project(tmp_path)
    path.unlink()
    host = etch_board_place.BridgeHost(RecordingBridge(), SimpleNamespace(mode="local", state_dir=str(tmp_path / "s")))
    pcb = str(project / "B.PcbDoc")
    assert host.state_snapshot(pcb) is None
    path.write_text("{}")
    host.restore_state(pcb, None)
    assert not path.exists()


def _place_failing(tmp_path, error, *, plan_id="p1"):
    """place() through a BridgeHost whose apply first changes the state bytes (the Worker's own state write), then
    raises ``error``; returns (raised exception, state bytes before, state path, log lines)."""
    from types import SimpleNamespace
    project, path = _state_project(tmp_path)
    before = path.read_bytes()

    class Failing(etch_board_place.BridgeHost):
        def pull(self, native_pcb):
            return bundle()

        def plan(self, native_pcb, collections):
            return {"plan_id": plan_id}

        def apply(self, native_pcb, collections, planned):
            path.write_text(path.read_text().replace('"serial":0', '"serial":3'))
            if not planned.get("plan_id"):
                return super().apply(native_pcb, collections, planned)
            raise error

    host = Failing(RecordingBridge(), SimpleNamespace(mode="local", state_dir=str(tmp_path / "s")))
    placement = tmp_path / "B.placement.json"
    placement.write_text(json.dumps(declared(("U1", (2 * MM, 3 * MM), 0, "top"))))
    lines = []
    with pytest.raises(BaseException) as raised:
        etch_board_place.place(host, str(project / "B.PcbDoc"), placement=placement, log=lines.append)
    return raised.value, before, path, lines


@pytest.mark.parametrize("error", [
    ManagedBridgeError(0, {"error": {"code": "CONNECTION_ERROR", "message": "connection reset"}}),
    ManagedBridgeError(500, {"error": {"code": "JOB_NOT_SUCCEEDED", "message": "job ended as interrupted"}}),
    ManagedBridgeError(500, {"error": {"code": "JOB_RESTART_ROLLBACK_NEEDS_ATTENTION", "message": "left as found"}}),
    ManagedBridgeError(500, {"error": {"code": "WORKER_PROTOCOL_ERROR", "message": "reply not decodable"}}),
    TimeoutError("client wait"), KeyboardInterrupt()],
    ids=["connection", "job-interrupted", "restart-needs-attention", "worker-protocol", "timeout", "ctrl-c"])
def test_auth1fix_s1_unknown_outcome_keeps_the_state_and_says_it_may_be_stale(tmp_path, error):
    """AUTH1FIX S1: after the apply call, a failure that does not prove a rollback (lost reply, client timeout,
    Ctrl-C) keeps the state the Worker may have written and says so; restoring it would drift from the board."""
    raised, before, path, lines = _place_failing(tmp_path, error)
    assert raised is error
    assert path.read_bytes() != before and b'"serial":3' in path.read_bytes()
    assert any("may have committed" in note for note in raised.__notes__)
    assert any("may have committed" in line for line in lines)


def test_auth1fix_s1_refusal_before_the_apply_call_restores_the_state(tmp_path):
    """AUTH1FIX S1: no plan_id = ApplyNotStarted, nothing reached the Worker: the state is put back."""
    raised, before, path, _lines = _place_failing(tmp_path, None, plan_id=None)
    assert isinstance(raised, etch_board_place.ApplyNotStarted)
    assert path.read_bytes() == before


def test_auth1fix_s2_failing_restore_keeps_the_original_error(tmp_path):
    """AUTH1FIX S2: a restore that raises is attached to the apply error, which is the one raised."""
    host = Host(bundle())
    def apply(*_args):
        raise ManagedBridgeError(409, {"error": {"code": "DESIGN_PLAN_STALE", "message": "plan stale"}})
    def restore(*_args):
        raise OSError("upload refused: expected hash mismatch")
    host.apply, host.restore_state = apply, restore
    placement = tmp_path / "B.placement.json"
    placement.write_text(json.dumps(declared(("U1", (2 * MM, 3 * MM), 0, "top"))))
    with pytest.raises(ManagedBridgeError, match="plan stale") as raised:
        etch_board_place.place(host, "C:\\E\\B.PcbDoc", placement=placement)
    assert any("restore failed (OSError: upload refused" in note for note in raised.value.__notes__)
    # AUTH1FIX3 N4: a Worker reply said rollback here, so the note must not claim the write may have committed
    assert not any("may have committed" in note for note in raised.value.__notes__)
    assert any("rolled-back or never-started write" in note for note in raised.value.__notes__)


class _ArtifactBridge(RecordingBridge):
    """Remote-mode stub (AUTH1FIX N1): one host file, downloads copy it, uploads check the expected hash."""

    def __init__(self, content):
        super().__init__()
        self.content, self.uploads = content, []

    def digest(self):
        import hashlib
        return None if self.content is None else "sha256:" + hashlib.sha256(self.content).hexdigest()

    def download_artifact(self, native, digest, target):
        assert digest == self.digest()
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(self.content)

    def upload_artifact(self, local, native, *, overwrite, expected_current_sha256):
        assert overwrite and expected_current_sha256 == self.digest()
        self.uploads.append(native)
        self.content = local.read_bytes()


def _remote_host(tmp_path, monkeypatch, content):
    from types import SimpleNamespace
    from etch_for_altium import etch_daily
    bridge = _ArtifactBridge(content)
    monkeypatch.setattr(etch_daily, "_is_local", lambda _settings: False)
    monkeypatch.setattr(etch_daily.Stager, "remote_sha256", lambda self, native: bridge.digest())
    host = etch_board_place.BridgeHost(bridge, SimpleNamespace(mode="remote", state_dir=tmp_path / "s"),
                                       native_project="C:\\E\\B.PrjPcb")
    return host, bridge


def test_auth1fix_n1_remote_snapshot_and_restore(tmp_path, monkeypatch):
    """AUTH1FIX N1: remote snapshot downloads the bytes; restore uploads them with the expected hash only when the
    host file changed; an unchanged file is a no-op."""
    host, bridge = _remote_host(tmp_path, monkeypatch, b'{"serial":1}')
    snapshot = host.state_snapshot("C:\\E\\B.PcbDoc")
    assert snapshot == b'{"serial":1}'
    assert host.restore_state("C:\\E\\B.PcbDoc", snapshot) is None and bridge.uploads == []
    bridge.content = b'{"serial":2}'
    assert host.restore_state("C:\\E\\B.PcbDoc", snapshot) is None
    assert bridge.uploads == ["C:\\E\\.etch\\state.json"] and bridge.content == b'{"serial":1}'


def test_auth1fix_n2_state_created_by_the_failed_write_is_reported(tmp_path, monkeypatch):
    """AUTH1FIX N2: no state before, one after the failed write: restore returns the warning place() raises with."""
    host, bridge = _remote_host(tmp_path, monkeypatch, None)
    assert host.state_snapshot("C:\\E\\B.PcbDoc") is None
    bridge.content = b"{}"
    warning = host.restore_state("C:\\E\\B.PcbDoc", None)
    assert "created by the failed write" in warning and bridge.uploads == []


# POURCONV1 (main 01:05 ruling): the hidden test-only --fault-after reaches design.pcb.apply; absent = not sent.
@pytest.mark.parametrize("fault", [None, "first-setter"])
def test_pourconv1_bridge_host_apply_passes_fault_after_only_when_set(fault):
    from types import SimpleNamespace
    bridge = RecordingBridge()
    host = etch_board_place.BridgeHost(bridge, SimpleNamespace(mode="local", state_dir="s"), fault_after=fault)
    host.apply("B.PcbDoc", {}, {"plan_id": "plan-1"})
    (action, params), = bridge.calls
    assert action == "design.pcb.apply"
    assert params == ({"plan_id": "plan-1"} if fault is None else {"plan_id": "plan-1", "fault_after": fault})
    assert _host_schema_errors(action, params) == []


def test_pourconv1_board_place_cli_has_a_hidden_fault_after_option():
    from etch_for_altium import etch_cli
    args = etch_cli.build_parser().parse_args(["board", "place", "B.PrjPcb", "--fault-after", "first-setter"])
    assert args.fault_after == "first-setter"
    with pytest.raises(SystemExit):  # POURCONV3 LOW-1: a misspelt point is refused, never silently ignored
        etch_cli.build_parser().parse_args(["board", "place", "B.PrjPcb", "--fault-after", "first-settr"])


# BOARDFIX1 (AUTH1LIVE ruling): a move whose part ends off the board, and an apply to a read-only PcbDoc, are refused
# before any plan/write call.
def outlined(data, x2=30 * MM, y2=20 * MM):
    data = copy.deepcopy(data)
    data["board-geometrys"] = [resource("pcb/board-geometry/main", "board-geometry", {"name": "board-outline", "cutouts": [], "outline": [
        {"kind": "line", "vertex_nm": [x, y], "center_nm": None, "radius_nm": None}
        for x, y in ((-MM, -MM), (x2, -MM), (x2, y2), (-MM, y2))]})]
    return data


@pytest.mark.parametrize("dry_run", [True, False])
def test_place_refuses_a_part_moved_off_the_board_outline(tmp_path, dry_run):
    placement = tmp_path / "p.json"
    placement.write_text(json.dumps(declared(("C1", (5_000_000_000, 5_000_000_000), 0, "top"))), encoding="utf-8")
    host = Host(outlined(bundle()))
    with pytest.raises(ValueError, match="^BOARD_PLACE_OFF_BOARD: .*C1"):
        etch_board_place.place(host, "C:\\E\\B.PcbDoc", placement=placement, dry_run=dry_run)
    assert [c[0] for c in host.calls] == ["pull"]


def test_place_keeps_a_move_inside_the_outline_and_on_its_edge(tmp_path):
    placement = tmp_path / "p.json"
    placement.write_text(json.dumps(declared(("C1", (10 * MM, 10 * MM), 0, "top"), ("C2", (30 * MM, 3 * MM), 0, "top"))),
                         encoding="utf-8")
    summary = etch_board_place.place(Host(outlined(bundle())), "C:\\E\\B.PcbDoc", placement=placement, dry_run=True)
    assert sorted(summary["moves"]) == ["C1", "C2"]


@pytest.mark.parametrize("dry_run", [True, False])
def test_place_without_an_outline_refuses_a_move_beyond_the_altium_workspace(tmp_path, dry_run):
    placement = tmp_path / "p.json"
    placement.write_text(json.dumps(declared(("C1", (5_000_000_000, 5_000_000_000), 0, "top"))), encoding="utf-8")
    host = Host(bundle())
    with pytest.raises(ValueError, match="^BOARD_PLACE_OUT_OF_RANGE: .*C1"):
        etch_board_place.place(host, "C:\\E\\B.PcbDoc", placement=placement, dry_run=dry_run)
    assert [c[0] for c in host.calls] == ["pull"]



def test_range_limit_without_an_outline_is_symmetric_and_documented_as_a_sanity_limit():
    # BOARDFIX4 (review LOW-4): the frame of at_nm is not pinned to the workspace corner, so the bound is |x|, |y|.
    from etch_for_altium.placement_moves import MAX_EXTENT_NM, check_on_board
    move = lambda x, y: {"designator": "C1", "to": {"at_nm": [x, y]}}
    check_on_board({}, [move(-MAX_EXTENT_NM, MAX_EXTENT_NM)])
    for x, y in ((-MAX_EXTENT_NM - 1, 0), (0, -MAX_EXTENT_NM - 1)):
        with pytest.raises(ValueError, match="^BOARD_PLACE_OUT_OF_RANGE: .*100 in sanity limit"):
            check_on_board({}, [move(x, y)])


# BOARDFIX6 (BOARDFIXLIVE1 ruling): live, a 1 m move APPLIED because board_outline() read collections["resources"],
# while the exporter (pcb_mirror.project / PcbMirrorCodec.Collection) files resource_type "board-geometry" under the
# collection "board-geometrys". The outline here comes from the exporter code path, not a hand-built row.
def mirrored(data, x2=30 * MM, y2=20 * MM):
    from etch_for_altium.design_merkle import qualified_hash
    from etch_for_altium.pcb_mirror import SNAPSHOT_SCHEMA, VERSION, project
    outline = [{"kind": "line", "vertex_nm": [x, y], "center_nm": None, "radius_nm": None}
               for x, y in ((-MM, -MM), (x2, -MM), (x2, y2), (-MM, y2))]
    snapshot = {"schema": SNAPSHOT_SCHEMA, "version": VERSION, "path": "C:/E/B.PcbDoc", "document_id": "b",
                "native_sha256": qualified_hash({"outline": outline}), "provider_fingerprint": qualified_hash({"p": 1}),
                "outline": outline, "components": []}
    pulled = project(snapshot)["bundle_input"]["collections"]
    data = copy.deepcopy(data)
    data.update({name: rows for name, rows in pulled.items()
                 if any(row.get("address") == "pcb/board-geometry/main" for row in rows)})
    return data


def test_board_outline_is_found_in_the_collection_the_exporter_writes():
    from etch_for_altium.placement_moves import board_outline
    data = mirrored(bundle())
    assert "board-geometrys" in data and "resources" not in data
    assert board_outline(data) is not None


@pytest.mark.parametrize("dry_run", [True, False])
def test_place_refuses_a_1_m_move_off_a_pulled_outline(tmp_path, dry_run):
    placement = tmp_path / "p.json"
    placement.write_text(json.dumps(declared(("C1", (1_010_679_999, 24_749_999), 0, "top"))), encoding="utf-8")
    host = Host(mirrored(bundle()))
    with pytest.raises(ValueError, match="^BOARD_PLACE_OFF_BOARD: .*C1"):
        etch_board_place.place(host, "C:\\E\\B.PcbDoc", placement=placement, dry_run=dry_run)
    assert [c[0] for c in host.calls] == ["pull"]


def test_place_without_a_readable_outline_warns_board_outline_unavailable(tmp_path):
    placement = tmp_path / "p.json"
    placement.write_text(json.dumps(declared(("C1", (10 * MM, 10 * MM), 0, "top"))), encoding="utf-8")
    summary = etch_board_place.place(Host(bundle()), "C:\\E\\B.PcbDoc", placement=placement, dry_run=True)
    assert [w.split(":")[0] for w in summary["warnings"]] == ["BOARD_OUTLINE_UNAVAILABLE"]
    assert etch_board_place.format_place(summary)[0].startswith("warning: BOARD_OUTLINE_UNAVAILABLE: ")
    summary = etch_board_place.place(Host(mirrored(bundle())), "C:\\E\\B.PcbDoc", placement=placement, dry_run=True)
    assert summary["warnings"] == [] and summary["moves"] == ["C1"]


def test_place_apply_refuses_a_read_only_pcbdoc_before_any_write(tmp_path):
    class ReadOnlyHost(Host):
        def read_only(self, native_pcb):
            self.calls.append(("read_only", native_pcb))
            return True

    placement = tmp_path / "p.json"
    placement.write_text(json.dumps(declared(("C1", (10 * MM, 10 * MM), 0, "top"))), encoding="utf-8")
    assert etch_board_place.place(ReadOnlyHost(bundle()), "C:\\E\\B.PcbDoc", placement=placement, dry_run=True)["plan"]
    host = ReadOnlyHost(bundle())
    with pytest.raises(ValueError, match="^PCBDOC_READ_ONLY: "):
        etch_board_place.place(host, "C:\\E\\B.PcbDoc", placement=placement)
    assert not {"apply", "move_state", "state_snapshot"} & {c[0] for c in host.calls}


def test_bridge_host_read_only_checks_the_local_file(tmp_path):
    doc = tmp_path / "B.PcbDoc"
    doc.write_bytes(b"x")
    host = etch_board_place.BridgeHost(None, None)
    host._remote = lambda: False
    assert host.read_only(str(doc)) is False
    doc.chmod(0o444)
    try:
        assert host.read_only(str(doc)) is True
    finally:
        doc.chmod(0o644)
    host._remote = lambda: True
    assert host.read_only(str(doc)) is False


# BPCOPPER1 (ROUTEW1D Next 3): board place carries the copper a placement file declares with its moves.
from etch_for_altium import etch_cli  # noqa: E402
from test_route_writer import route, seg  # noqa: E402


def copper_bundle():
    data = bundle()
    data["nets"] = [resource("pcb/net/n-gnd", "net", {"net_name": "GND", "endpoint_addresses": ["pcb/component/u1/pad/1"]}),
                    resource("pcb/net/n-sig", "net", {"net_name": "SIG", "endpoint_addresses": ["pcb/component/c1/pad/2"]})]
    data["routes"] = [route("n-gnd", seg("t1", [0, 0], [MM, 0])), route("n-sig", seg("t2", [0, MM], [MM, MM], "n-sig"))]
    return data


def copper_placement(tmp_path, routes=None):
    document = declared(("U1", (2 * MM, 3 * MM), 0, "top"))
    if routes is not None:
        document["routes"] = routes
    path = tmp_path / "Bench.placement.json"
    path.write_text(json.dumps(document))
    return path


def test_moved_pad_nets_are_the_nets_on_the_moved_parts_pads():
    assert etch_board_place.moved_pad_nets(copper_bundle(), ["U1"]) == ["pcb/net/n-gnd"]
    assert etch_board_place.moved_pad_nets(copper_bundle(), []) == []


def test_board_place_carries_declared_copper_in_the_same_change_set(tmp_path):
    host = Host(copper_bundle())
    moved = [seg("t1", [2 * MM, 3 * MM], [3 * MM, 3 * MM])]
    summary = etch_board_place.place(host, "C:\\E\\B.PcbDoc", dry_run=True,
                                     placement=copper_placement(tmp_path, [{"address": "pcb/route/n-gnd", "segments": moved}]))
    assert [c[0] for c in host.calls] == ["pull", "plan"]  # one plan: move + copper together
    assert summary["moves"] == ["U1"] and summary["routes"] == ["pcb/route/n-gnd"]
    routes = {r["address"]: r for r in host.desired["routes"]}
    assert routes["pcb/route/n-gnd"]["segments"] == moved and routes["pcb/route/n-gnd"]["ownership"] == "managed"
    assert routes["pcb/route/n-sig"] == copper_bundle()["routes"][1]
    component = next(r for r in host.desired["components"] if r["spec"]["designator"] == "U1")
    assert component["spec"]["at_nm"] == [2 * MM, 3 * MM] and component["ownership"] == "managed"
    assert "copper carried: pcb/route/n-gnd" in etch_board_place.format_place(summary)


@pytest.mark.parametrize("routes", [None, []])
def test_board_place_without_declared_copper_plans_byte_identical_to_before(tmp_path, routes):
    host = Host(copper_bundle())
    summary = etch_board_place.place(host, "C:\\E\\B.PcbDoc", dry_run=True, placement=copper_placement(tmp_path, routes))
    expected = copy.deepcopy(copper_bundle())
    apply_placement_moves(expected, bind_declared(copper_bundle(), declared(("U1", (2 * MM, 3 * MM), 0, "top"))))
    assert json.dumps(host.desired, sort_keys=True) == json.dumps(expected, sort_keys=True)
    assert "routes" not in summary


def test_board_place_refuses_declared_copper_on_a_net_no_moved_pad_touches(tmp_path):
    host = Host(copper_bundle())
    other = [{"address": "pcb/route/n-sig", "segments": [seg("t2", [0, 2 * MM], [MM, 2 * MM], "n-sig")]}]
    with pytest.raises(ValueError) as caught:
        etch_board_place.place(host, "C:\\E\\B.PcbDoc", dry_run=True, placement=copper_placement(tmp_path, other))
    assert etch_cli._error_code(caught.value) == "ROUTE_CHANGE_UNRELATED" and [c[0] for c in host.calls] == ["pull"]


@pytest.mark.parametrize("message, code", [
    ("BOARD_PLACE_OFF_BOARD: component 'C1' at_nm [1, 2] is outside", "BOARD_PLACE_OFF_BOARD"),
    ("BOARD_PLACE_OUT_OF_RANGE: component 'C1' is beyond", "BOARD_PLACE_OUT_OF_RANGE"),
    ("PCBDOC_READ_ONLY: C:\\B.PcbDoc is read-only", "PCBDOC_READ_ONLY"),
    ("POUR_MOVED_UNKNOWN: no project state at x", "POUR_MOVED_UNKNOWN"),
    ("NOT_A_REGISTERED_CODE: text", "VALUEERROR"),
    ("component 'C1' is placed twice", "VALUEERROR"),
])
def test_cli_error_code_is_the_registered_code_a_value_error_starts_with(message, code):
    assert etch_cli._error_code(ValueError(message)) == code
    assert etch_cli._error_code(RuntimeError(message)) == "RUNTIMEERROR"  # only plain ValueErrors are read
