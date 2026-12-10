"""design.pcb.copper.apply host half (copper_apply.py) against a fake bridge that models the native action."""
import copy
import hashlib
import json

import pytest

from etch_for_altium import copper_apply, copper_ir
from etch_for_altium.copper_ir import address, net_resource, plan

NM = 25_400


def track(x1, y1, x2, y2, layer="Top Layer", width=10 * NM):
    return {"kind": "track", "layer": layer, "width_nm": width, "start_nm": [x1, y1], "end_nm": [x2, y2]}


def via(x, y):
    return {"kind": "via", "layer": "Multi-Layer", "at_nm": [x, y], "diameter_nm": 24 * NM, "hole_diameter_nm": 12 * NM,
            "start_layer": "Top Layer", "stop_layer": "Bottom Layer"}


def _on(a, b, p, tol):
    dx, dy = b[0] - a[0], b[1] - a[1]; n = dx * dx + dy * dy
    t = 0 if n == 0 else min(1, max(0, ((p[0] - a[0]) * dx + (p[1] - a[1]) * dy) / n))
    return ((a[0] + t * dx - p[0]) ** 2 + (a[1] + t * dy - p[1]) ** 2) ** 0.5 <= tol * 2 ** 0.5 + 1


def covers(member, native, grid):
    """Python model of PcbCopperApplyActions.Covers for tracks and vias."""
    if member["kind"] != native["kind"]:
        return False
    if member["kind"] == "via":
        return all(abs(m - n) <= grid for m, n in zip(member["at_nm"], native["at_nm"])) and all(
            member[k] == native[k] for k in ("diameter_nm", "hole_diameter_nm", "start_layer", "stop_layer"))
    return (member["layer"] == native["layer"] and member["width_nm"] == native["width_nm"]
            and _on(member["start_nm"], member["end_nm"], native["start_nm"], grid)
            and _on(member["start_nm"], member["end_nm"], native["end_nm"], grid))


class RefusedError(Exception):
    def __init__(self, status, code):
        super().__init__(f"{status} {code}"); self.status = status; self.code = code


def native_writes(bridge):
    return [c for c in bridge.calls if c[0] == copper_apply.NATIVE_ACTION and not c[1].get("preflight")]


class FakeBridge:
    """A board as {net: [native segments]}; pull + the native write/rollback with the C# action's semantics."""

    def __init__(self, board, corrupt=False, candidate=True):
        self.board = copy.deepcopy(board); self.corrupt = corrupt; self.candidate = candidate; self.calls = []; self.backups = {}

    def sha(self):
        return hashlib.sha256(json.dumps(self.board, sort_keys=True).encode()).hexdigest()

    def call(self, action, params):
        self.calls.append((action, copy.deepcopy(params)))
        if action == "design.pcb.pull":
            names = [copper_ir.parse_address(a) for a in params["select"]]
            return {"native_sha256": "sha256:" + self.sha(),
                    "copper_routes": [{"net": n, "segments": copy.deepcopy(self.board[n])} for n in names if n in self.board],
                    "copper_missing": [n for n in names if n not in self.board]}
        assert action == copper_apply.NATIVE_ACTION
        if params.get("preflight"):
            # The C# preflight: allowed path + candidate rule only; no document open, no hash, no write.
            assert set(params) == {"path", "preflight"}
            if not self.candidate:
                raise RefusedError(403, "COPPER_APPLY_CANDIDATE_ONLY")
            return {"status": "preflight_ok", "path": params["path"], "candidate_target": True}
        if "rollback_backup" in params:
            assert params["expected_sha256"] == self.sha()
            self.board = self.backups.pop(params["rollback_backup"])
            assert self.sha() == params["restore_sha256"]
            return {"status": "rolled_back", "restored_sha256": self.sha()}
        assert params["expected_sha256"] == self.sha()
        before = self.sha(); backup = f"bak-{len(self.backups)}"; self.backups[backup] = copy.deepcopy(self.board)
        rows = []
        for spec in params["nets"]:
            natives = self.board.setdefault(spec["net"], [])
            gone = set()
            for member in spec["remove_members"]:
                hit = {i for i, n in enumerate(natives) if covers(member, n, params["grid_nm"])}
                assert hit, "COPPER_REMOVE_UNMATCHED"
                gone |= hit
            natives[:] = [n for i, n in enumerate(natives) if i not in gone]
            for member in spec["add_members"]:
                made = copy.deepcopy(member)
                if self.corrupt and made["kind"] == "track":
                    made["width_nm"] += NM
                natives.append(made)
            rows.append({"net": spec["net"], "segments": copy.deepcopy(natives)})
        return {"status": "written", "backup": backup, "input_sha256": before, "output_sha256": self.sha(), "nets": rows,
                "drc": {"added_count": 0}, "changes": []}


BOARD = {"A": [track(0, 0, 100 * NM, 0), track(100 * NM, 0, 200 * NM, 0)],  # one merged member, two native pieces
         "C": [track(0, 50 * NM, 50 * NM, 50 * NM)]}


def resources(board):
    return {"resources": [net_resource(n, segs) for n, segs in sorted(board.items())]}


def setup(tmp_path, desired_board, board=BOARD, last=None, resolutions=None, corrupt=False):
    bridge = FakeBridge(board, corrupt)
    actual = resources(board)
    last = resources(board) if last is None else last
    desired = resources(desired_board)
    p = plan(desired, actual, last, resolutions)
    return bridge, desired, last, p


DESIRED = {"A": [track(0, 0, 200 * NM, 0, width=12 * NM)], "B": [track(0, 0, 0, 80 * NM), via(0, 80 * NM)],
           "C": [track(0, 50 * NM, 50 * NM, 50 * NM)]}


def test_write_ops_golden():
    board = {"A": BOARD["A"], "D": [track(0, 0, 5 * NM, 0)], "E": [track(0, 0, 9 * NM, 0)], "F": [track(0, 0, 7 * NM, 0)]}
    last = resources({"A": BOARD["A"], "D": [track(0, 0, 5 * NM, 0)], "E": [track(0, 0, 8 * NM, 0)], "F": [track(0, 0, 6 * NM, 0)]})
    desired = resources({"A": [track(0, 0, 200 * NM, 0, width=12 * NM)], "B": [via(0, 0)],
                         "E": [track(0, 0, 8 * NM, 0)], "F": [track(0, 0, 6 * NM, 0)]})
    p = plan(desired, resources(board), last, {address("E"): "revert", address("F"): "adopt"})
    nets, adopted = copper_apply.write_ops(p)
    assert [(r["net"], r["op"], len(r["remove_members"]), len(r["add_members"])) for r in nets] == [
        ("A", "update", 1, 1), ("B", "add", 0, 1), ("D", "remove", 1, 0), ("E", "drift", 1, 1)]
    assert nets[0]["remove_members"] == [copper_ir.normalize(BOARD["A"])[0][0]]          # merged member, not the pieces
    assert nets[3]["add_members"] == [copper_ir.normalize([track(0, 0, 8 * NM, 0)])[0][0]]
    assert [r["address"] for r in adopted] == [address("F")]
    assert p["actual_scope"] == sorted([*(address(n) for n in board), address("B")]) and "actual_scope" not in copper_ir.compact_plan(p)


def test_apply_writes_verifies_and_records_state(tmp_path):
    bridge, desired, last, p = setup(tmp_path, DESIRED)
    state = tmp_path / "state.json"
    receipt = copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, last_applied=last,
                                 state_path=str(state), work_dir=str(tmp_path / "w"))
    assert receipt["status"] == "applied"
    assert [(n["address"], n["op"], n["removed"], n["added"]) for n in receipt["nets"]] == [
        (address("A"), "update", 1, 1), (address("B"), "add", 0, 2)]
    assert receipt["unchanged_nets"] == [address("C")]
    native = native_writes(bridge)[0][1]
    assert native["expected_sha256"] and native["plan_hash"] == p["plan_hash"] and [n["net"] for n in native["nets"]] == ["A", "B"]
    pull = [c for c in bridge.calls if c[0] == "design.pcb.pull"][0][1]
    # the pull bundle is a HOST path beside the PcbDoc (live: a local work dir is PATH_NOT_ALLOWED on the host)
    assert pull["output_directory"] == "C:/canary\\.etch-copper-apply\\pull-" + p["plan_hash"].removeprefix("sha256:")[:16]
    assert str(tmp_path) not in pull["output_directory"]
    assert len(bridge.board["A"]) == 1                                  # both native pieces of the merged member removed
    again = plan(desired, resources(bridge.board), json.loads(state.read_text()))
    assert again["ops"] == [] and again["applicable"]
    assert json.loads((tmp_path / "w" / (receipt["receipt_path"].rsplit("/", 1)[-1])).read_text())["plan_hash"] == p["plan_hash"]


def test_stale_actual_refuses_before_any_write(tmp_path):
    bridge, desired, last, p = setup(tmp_path, DESIRED)
    bridge.board["C"].append(track(0, 0, 1 * NM, 1 * NM))                # someone edited Altium after planning
    with pytest.raises(copper_apply.CopperApplyError) as error:
        copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, last_applied=last, work_dir=str(tmp_path))
    assert error.value.code == "PLAN_STALE"
    assert [(c[0], bool(c[1].get("preflight"))) for c in bridge.calls] == [(copper_apply.NATIVE_ACTION, True), ("design.pcb.pull", False)]


@pytest.mark.parametrize("change, code", [
    (lambda p, d: p.update(plan_hash="sha256:" + "0" * 64), "PLAN_HASH_MISMATCH"),
    (lambda p, d: p["ops"].pop(), "PLAN_HASH_MISMATCH"),
    (lambda p, d: p.update(applicable=False), "PLAN_NOT_APPLICABLE"),
    (lambda p, d: p.pop("actual_scope"), "PLAN_SCOPE_MISSING"),
    (lambda p, d: d["resources"][0]["members"].append(track(1, 1, 9 * NM, 9 * NM)), "PLAN_STALE"),
])
def test_plan_and_desired_guards(tmp_path, change, code):
    bridge, desired, last, p = setup(tmp_path, DESIRED)
    plan_hash = p["plan_hash"]
    change(p, desired)
    with pytest.raises(copper_apply.CopperApplyError) as error:
        copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, plan_hash, desired, last_applied=last, work_dir=str(tmp_path))
    assert error.value.code == code and bridge.calls == []


def test_readback_mismatch_rolls_back_byte_exact(tmp_path):
    bridge, desired, last, p = setup(tmp_path, DESIRED, corrupt=True)
    original = bridge.sha(); state = tmp_path / "state.json"
    with pytest.raises(copper_apply.CopperApplyError) as error:
        copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, last_applied=last,
                           state_path=str(state), work_dir=str(tmp_path))
    assert error.value.code == "COPPER_APPLY_VERIFY_FAILED"
    assert error.value.details["rollback"]["status"] == "rolled_back"
    assert bridge.sha() == original and not state.exists()
    assert "rollback_backup" in bridge.calls[-1][1]


def test_unresolved_drift_and_adopt_is_ir_only(tmp_path):
    drifted = {**BOARD, "C": [track(0, 50 * NM, 60 * NM, 50 * NM)]}
    last = resources(BOARD)
    desired = resources(BOARD)
    unresolved = plan(desired, resources(drifted), last)
    with pytest.raises(copper_apply.CopperApplyError) as error:
        copper_apply.verify_plan(unresolved, unresolved["plan_hash"])
    assert error.value.code == "PLAN_NOT_APPLICABLE"
    p = plan(desired, resources(drifted), last, {address("C"): "adopt"})
    bridge = FakeBridge(drifted); state = tmp_path / "s.json"
    receipt = copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, last_applied=last,
                                 state_path=str(state), work_dir=str(tmp_path))
    assert receipt["status"] == "ir-only" and receipt["desired_updates"][0]["address"] == address("C")
    assert [(c[0], bool(c[1].get("preflight"))) for c in bridge.calls] == [(copper_apply.NATIVE_ACTION, True), ("design.pcb.pull", False)]
    saved = {r["address"]: r for r in json.loads(state.read_text())["resources"]}
    assert saved[address("C")]["summary"]["hash"] == net_resource("C", drifted["C"])["summary"]["hash"]


def test_apply_files_and_mcp_twin_share_one_route(tmp_path):
    from test_mcp_server import call
    from etch_for_altium.mcp_server import McpServer
    bridge, desired, last, p = setup(tmp_path, DESIRED)
    for name, value in (("d.json", desired), ("p.json", p), ("s.json", last)):
        (tmp_path / name).write_text(json.dumps(value))
    args = {"path": "C:/canary/b.PcbDoc", "plan": str(tmp_path / "p.json"), "plan_hash": p["plan_hash"],
            "desired": str(tmp_path / "d.json"), "state": str(tmp_path / "s.json"), "work_dir": str(tmp_path / "w")}
    from unittest.mock import Mock
    host = Mock(name="bridge"); host.call.side_effect = bridge.call   # the MCP tool table binds other bridge methods
    server = McpServer(host, profile="all")
    reply = call(server, "etch_apply_copper", args)
    assert reply["value"]["status"] == "applied", reply
    again = call(server, "etch_apply_copper", args)                      # same plan on the written board: stale
    assert "PLAN_STALE" in json.dumps(again)


def test_apply_copper_cli_offline_applies_then_refuses_stale(tmp_path, monkeypatch, capsys):
    """`etch apply-copper` runs the same route as the MCP twin: rc 0 + applied, then the same plan is PLAN_STALE (rc 2, no write)."""
    from etch_for_altium import etch_cli
    bridge, desired, last, p = setup(tmp_path, DESIRED)
    for name, value in (("d.json", desired), ("p.json", p), ("s.json", last)):
        (tmp_path / name).write_text(json.dumps(value))
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: bridge)
    argv = ["apply-copper", "C:/canary/b.PcbDoc", "--plan", str(tmp_path / "p.json"), "--plan-hash", p["plan_hash"],
            "--desired", str(tmp_path / "d.json"), "--state", str(tmp_path / "s.json"), "--work-dir", str(tmp_path / "w")]
    assert etch_cli.main(argv) == 0
    out = capsys.readouterr().out
    value = json.JSONDecoder().raw_decode(out[out.index("{"):])[0]
    assert value["status"] == "applied", value
    written = bridge.sha()
    saved = {r["address"]: r for r in json.loads((tmp_path / "s.json").read_text())["resources"]}
    assert saved[address("B")]["summary"]["hash"] == net_resource("B", DESIRED["B"])["summary"]["hash"]
    assert etch_cli.main(argv) == 2
    assert "PLAN_STALE" in capsys.readouterr().err
    assert bridge.sha() == written and len(native_writes(bridge)) == 1


def test_non_candidate_target_is_refused_before_any_pull_or_open(tmp_path):
    """COPPERAPPLY-SAFE: the host candidate rule runs first (preflight), so a refused board is never pulled
    (pull opens the document and writes a bundle beside it) and never reaches the native write."""
    bridge, desired, last, p = setup(tmp_path, DESIRED)
    bridge.candidate = False
    before = bridge.sha()
    with pytest.raises(RefusedError) as error:
        copper_apply.apply(bridge, "C:/owner/b.PcbDoc", p, p["plan_hash"], desired, last_applied=last, work_dir=str(tmp_path))
    assert error.value.status == 403 and error.value.code == "COPPER_APPLY_CANDIDATE_ONLY"
    assert bridge.calls == [(copper_apply.NATIVE_ACTION, {"path": "C:/owner/b.PcbDoc", "preflight": True})]
    assert bridge.sha() == before and not list(tmp_path.glob("receipt-*"))


def test_native_apply_checks_the_candidate_rule_before_it_opens_the_document():
    from pathlib import Path
    source = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbCopperApplyActions.cs").read_text(encoding="utf-8")
    body = source[source.index("internal static object Apply("):source.index("private static object RestoreBackup(")]
    opened = body.index("PcbTopologyActions.Open(")
    assert body.index("RequireCandidate(") < opened
    assert body.index("RequireAllowedPath(") < body.index("RequireCandidate(")
    preflight = body[body.index('"preflight"'):]
    preflight = preflight[:preflight.index("return ")]
    assert "RequireCandidate(" in preflight and "IClientHelper" not in preflight and "Open(" not in preflight


@pytest.mark.parametrize("legacy_scope", [False, True])
def test_empty_actual_plans_a_scope_and_applies(tmp_path, legacy_scope):
    """B16: an empty actual (a board with no copper on the planned nets) gave actual_scope [], the apply skipped the
    re-pull and refused PULL_HASH_MISSING. The plan now scopes the added nets; a legacy plan with [] is widened by apply."""
    board = {"C": BOARD["C"]}
    bridge = FakeBridge(board)
    desired = resources({"A": DESIRED["A"], "B": DESIRED["B"]})
    p = plan(desired, {"resources": []}, None)
    assert p["actual_scope"] == sorted([address("A"), address("B")])
    if legacy_scope:
        p["actual_scope"] = []                                           # outside plan_hash: a pre-fix plan file
    receipt = copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, work_dir=str(tmp_path / "w"))
    assert receipt["status"] == "applied"
    pull = [c for c in bridge.calls if c[0] == "design.pcb.pull"][0][1]
    assert pull["select"] == sorted([address("A"), address("B")])
    assert native_writes(bridge)[0][1]["expected_sha256"]


def test_added_net_with_copper_since_planning_is_stale(tmp_path):
    board = {"C": BOARD["C"]}
    bridge = FakeBridge(board)
    desired = resources({"B": DESIRED["B"]})
    p = plan(desired, {"resources": []}, None)
    bridge.board["B"] = [track(0, 0, 3 * NM, 0)]                         # copper appeared on the added net
    with pytest.raises(copper_apply.CopperApplyError) as error:
        copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, work_dir=str(tmp_path / "w"))
    assert error.value.code == "PLAN_STALE" and native_writes(bridge) == []
