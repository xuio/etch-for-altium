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
            abs(member[k] - native[k]) <= grid // 2 for k in ("diameter_nm", "hole_diameter_nm")) and all(
            member[k] == native[k] for k in ("start_layer", "stop_layer"))
    return (member["layer"] == native["layer"] and abs(member["width_nm"] - native["width_nm"]) <= grid // 2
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
            if params["expected_sha256"] != self.sha():          # PcbTopologyActions.GuardHash
                raise RefusedError(409, "NATIVE_STATE_STALE")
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
                if (self.corrupt is True or spec["net"] in (self.corrupt or ())) and made["kind"] == "track":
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


# ---- B23: verify detail + native unit round trip ----------------------------------------------------------------

def _coord_nm(nm):
    """AD26 nm -> coord (1 coord = 2.54 nm, nearest) -> nm (AwayFromZero), as NativeUnits does."""
    sign = -1 if nm < 0 else 1
    coord = (abs(nm) * 100 + 127) // 254
    return sign * ((coord * 254 + 50) // 100)


def _native(member):
    """A canonical member as the native action reads it back: every length through the coord grid."""
    out = copy.deepcopy(member)
    for key in ("width_nm", "diameter_nm", "hole_diameter_nm", "radius_nm"):
        if key in out:
            out[key] = _coord_nm(out[key])
    for key in ("start_nm", "end_nm", "at_nm", "center_nm"):
        if key in out:
            out[key] = [_coord_nm(v) for v in out[key]]
    return out


class CoordBridge(FakeBridge):
    """FakeBridge whose written members come back through AD26's coord grid (the Bench1 B23 readback)."""

    def call(self, action, params):
        value = super().call(action, params)
        if action == copper_apply.NATIVE_ACTION and "nets" in params and value.get("status") == "written":
            for row in value["nets"]:
                row["segments"] = [_native(m) for m in row["segments"]]
            for spec in params["nets"]:
                self.board[spec["net"]] = [_native(m) for m in self.board[spec["net"]]]
            value["output_sha256"] = self.sha()
        return value


# Bench1 plan5j sizes: 0.4/0.25 mm tracks, 0.6/0.3 mm vias; none is a whole number of 2.54 nm coords.
BENCH = {"GND": [track(10_250_000, 20_000_000, 10_250_000, 24_750_000, width=400_000),
                 track(27_000_000, 13_750_000, 27_250_000, 13_750_000, width=250_000),
                 {**via(10_250_000, 20_000_000), "diameter_nm": 600_000, "hole_diameter_nm": 300_000}],
         "VBUS": [track(11_600_000, 8_500_000, 11_600_000, 1_200_000, layer="Bottom Layer", width=400_000)]}


def test_native_round_trip_of_bench_sizes_is_identity():
    """plan members -> native coords -> route rows -> from_route_rows hashes like the plan (B23 cause: raw sizes)."""
    for net, members in BENCH.items():
        want = net_resource(net, members)
        rows = [{"net": net, "segments": [_native(m) for m in want["members"]]}]
        got = copper_ir.from_route_rows(rows, [address(net)])["resources"][0]
        assert got["members"] == want["members"], net
        assert _native({"width_nm": 400_000})["width_nm"] == 399_999   # the readback the old hash compared raw


def test_apply_verifies_through_the_native_coord_grid(tmp_path):
    bridge = CoordBridge({})                      # plan5j: all three nets were "add" on an unrouted board
    desired = resources(BENCH); actual = {"resources": []}
    p = plan(desired, actual, None)
    receipt = copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, work_dir=str(tmp_path))
    assert receipt["status"] == "applied"
    # and a later update removes those 399999 nm natives with the grid-rounded 400000 nm plan members
    again = resources({n: m[:1] for n, m in BENCH.items()})
    p2 = plan(again, resources(bridge.board), desired)
    assert copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p2, p2["plan_hash"], again, last_applied=desired,
                              work_dir=str(tmp_path))["status"] == "applied"


class SkewBridge(FakeBridge):
    """Reads back one member wider, one moved and one extra via (the verify-detail fixture)."""

    def call(self, action, params):
        value = super().call(action, params)
        if action == copper_apply.NATIVE_ACTION and "nets" in params and value.get("status") == "written":
            for row in value["nets"]:
                if row["net"] == "B":
                    segs = row["segments"]
                    t = next(i for i, m in enumerate(segs) if m["kind"] == "track")
                    v = next(i for i, m in enumerate(segs) if m["kind"] == "via")
                    segs[t] = {**segs[t], "width_nm": segs[t]["width_nm"] + NM}
                    segs[v] = {**segs[v], "at_nm": [segs[v]["at_nm"][0] + 5 * NM, segs[v]["at_nm"][1]]}
                    segs.append(via(300 * NM, 300 * NM))
        return value


def test_verify_failure_names_missing_extra_and_changed_members(tmp_path):
    bridge = SkewBridge(BOARD)
    desired = resources(DESIRED); last = resources(BOARD)
    p = plan(desired, resources(BOARD), last)
    with pytest.raises(copper_apply.CopperApplyError) as error:
        copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, last_applied=last, work_dir=str(tmp_path))
    details = error.value.details
    assert error.value.code == "COPPER_APPLY_VERIFY_FAILED" and details["rollback"]["status"] == "rolled_back"
    (row,) = details["mismatches"]
    assert row["address"] == address("B")
    assert (row["missing_count"], row["extra_count"], row["changed_count"]) == (0, 1, 2)
    fields = sorted(tuple(c["fields"]) for c in row["changed"])
    assert fields == [("at_nm",), ("width_nm",)]
    width = next(c for c in row["changed"] if "width_nm" in c["fields"])
    assert width["fields"]["width_nm"] == [10 * NM, 11 * NM] and width["kind"] == "track"
    assert row["extra"] == [copper_ir.normalize([via(300 * NM, 300 * NM)])[0][0]]
    artifact = json.loads((tmp_path / details["verify_path"].rsplit("/", 1)[-1]).read_text())
    assert artifact["schema"] == copper_apply.VERIFY_SCHEMA and artifact["status"] == "mismatch"
    net = artifact["nets"][address("B")]
    assert len(net["desired"]) == 2 and len(net["readback"]) == 3 and net["desired_hash"] != net["readback_hash"]


def test_verify_readback_offline_matches_and_caps():
    desired = copper_ir._index(resources({"N": [track(i * 100 * NM, 0, i * 100 * NM, 50 * NM) for i in range(12)]}))
    after, mismatches, artifact = copper_apply.verify_readback(desired, [{"net": "N", "segments": []}], [address("N")], 10)
    assert artifact["status"] == "mismatch" and mismatches[0]["missing_count"] == 12 and len(mismatches[0]["missing"]) == 10
    rows = [{"net": "N", "segments": desired[address("N")]["members"]}]
    assert copper_apply.verify_readback(desired, rows, [address("N")], 10)[1] == []


def test_grid_finer_than_the_native_round_trip_is_refused(tmp_path):
    board = {"A": []}
    desired = {"resources": [net_resource("A", [track(0, 0, 100 * NM, 0)], grid_nm=2)]}
    actual = {"resources": []}
    p = plan(desired, actual, None)
    bridge = FakeBridge(board)
    with pytest.raises(copper_apply.CopperApplyError) as error:
        copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, work_dir=str(tmp_path))
    assert error.value.code == "GRID_TOO_FINE" and native_writes(bridge) == []


# --- partial apply (H182, APPLY-PARTIAL1) ---------------------------------------------------------------------------
D_TRACK = track(0, 300 * NM, 40 * NM, 300 * NM)
DESIRED3 = {**DESIRED, "D": [D_TRACK]}                          # three written nets: A update, B add, D add
D_ROW = {"rule": "Clearance Constraint", "descriptor": "Clearance Constraint: Track (0mm,7.62mm)(1.016mm,7.62mm) on Top Layer"}


class NetError(RefusedError):
    def __init__(self, net):
        super().__init__(409, "COPPER_REMOVE_UNMATCHED"); self.details = {"net": net}


class PartialBridge(FakeBridge):
    """FakeBridge plus a per-net native op error and DRC rows that exist only while their net is written."""

    def __init__(self, board, corrupt=False, op_fail=None, drc_rows=None):
        super().__init__(board, corrupt); self.op_fail = op_fail; self.drc_rows = drc_rows or {}

    def call(self, action, params):
        writing = action == copper_apply.NATIVE_ACTION and "nets" in params
        if writing and self.op_fail in [n["net"] for n in params["nets"]]:
            self.calls.append((action, copy.deepcopy(params)))
            raise NetError(self.op_fail)
        value = super().call(action, params)
        if writing:
            rows = [row for n in params["nets"] for row in self.drc_rows.get(n["net"], [])]
            value["drc"] = {"added_count": len(rows), "added": rows, "added_by_rule": {}}
        return value


def partial_setup(tmp_path, **kw):
    bridge = PartialBridge(BOARD, **kw)
    last = resources(BOARD); desired = resources(DESIRED3)
    return bridge, desired, last, plan(desired, resources(BOARD), last)


def run_partial(tmp_path, bridge, desired, last, p, **kw):
    state = tmp_path / "state.json"
    receipt = copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, last_applied=last,
                                 state_path=str(state), work_dir=str(tmp_path / "w"), partial=True, **kw)
    return receipt, json.loads(state.read_text())


def assert_second_plan_is_failed_net_only(bridge, desired, state, net):
    again = plan(desired, resources(bridge.board), state)
    assert [op["address"] for op in again["ops"]] == [address(net)] and again["applicable"]


def test_partial_verify_failure_lands_the_other_nets(tmp_path):
    bridge, desired, last, p = partial_setup(tmp_path, corrupt={"B"})
    receipt, state = run_partial(tmp_path, bridge, desired, last, p)
    assert receipt["status"] == "partial" and receipt["partial"] is True
    assert [n["address"] for n in receipt["nets"]] == [address("A"), address("D")]
    [row] = receipt["failed_nets"]
    assert (row["net"], row["stage"], row["code"]) == ("B", "verify", "COPPER_APPLY_VERIFY_FAILED")
    assert row["dropped_ops"] == [{"op": "add", "remove_members": 0, "add_members": 2}] and row["reason"]
    assert "B" not in bridge.board or bridge.board["B"] == []                    # B's write rolled back
    assert address("B") not in {r["address"] for r in state["resources"]}      # state: landed nets only (H165)
    writes = [c[1] for c in native_writes(bridge) if "nets" in c[1]]
    assert [[n["net"] for n in w["nets"]] for w in writes] == [["A", "B", "D"], ["A", "D"]]
    assert_second_plan_is_failed_net_only(bridge, desired, state, "B")


def test_partial_gate_drc_regression_drops_only_that_net(tmp_path):
    bridge, desired, last, p = partial_setup(tmp_path, drc_rows={"D": [D_ROW]})
    receipt, state = run_partial(tmp_path, bridge, desired, last, p, drc_mode="gate")
    [row] = receipt["failed_nets"]
    assert (row["net"], row["stage"], row["code"]) == ("D", "drc", "COPPER_DRC_REGRESSION") and "Clearance" in row["reason"]
    assert [n["address"] for n in receipt["nets"]] == [address("A"), address("B")]
    assert receipt["drc"]["blocking_count"] == 0 and "D" not in bridge.board
    assert_second_plan_is_failed_net_only(bridge, desired, state, "D")


def test_partial_op_error_naming_a_net_drops_that_net(tmp_path):
    bridge, desired, last, p = partial_setup(tmp_path, op_fail="A")
    receipt, state = run_partial(tmp_path, bridge, desired, last, p)
    [row] = receipt["failed_nets"]
    assert (row["net"], row["stage"], row["code"]) == ("A", "op", "COPPER_REMOVE_UNMATCHED")
    assert row["dropped_ops"] == [{"op": "update", "remove_members": 1, "add_members": 1}]
    assert bridge.board["A"] == BOARD["A"]
    assert_second_plan_is_failed_net_only(bridge, desired, state, "A")


@pytest.mark.parametrize("unmapped", ["drc", "op"])
def test_partial_board_level_failure_rolls_back_everything(tmp_path, unmapped):
    rows = {"B": [{"rule": "Clearance Constraint", "descriptor": "Clearance Constraint: Polygon on Top Layer"}]}
    bridge, desired, last, p = partial_setup(tmp_path, drc_rows=rows if unmapped == "drc" else None,
                                             op_fail="ZZ" if unmapped == "op" else None)
    if unmapped == "op":
        bridge.op_fail = None
        original_call = bridge.call
        def call(action, params):                     # an error that names no planned net is board-level
            if action == copper_apply.NATIVE_ACTION and "nets" in params:
                raise RefusedError(500, "NATIVE_ERROR")
            return original_call(action, params)
        bridge.call = call
    original = bridge.sha(); state = tmp_path / "state.json"
    with pytest.raises((copper_apply.CopperApplyError, RefusedError)) as error:
        copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, last_applied=last,
                           state_path=str(state), work_dir=str(tmp_path / "w"), drc_mode="gate", partial=True)
    assert error.value.code == ("COPPER_DRC_REGRESSION" if unmapped == "drc" else "NATIVE_ERROR")
    if unmapped == "drc":
        assert error.value.details["board_level"] is True
    assert bridge.sha() == original and not state.exists()


def test_partial_off_keeps_whole_rollback(tmp_path):
    bridge, desired, last, p = partial_setup(tmp_path, corrupt={"B"})
    with pytest.raises(copper_apply.CopperApplyError) as error:
        copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, last_applied=last,
                           work_dir=str(tmp_path / "w"))
    assert error.value.code == "COPPER_APPLY_VERIFY_FAILED" and bridge.sha() == PartialBridge(BOARD).sha()


def test_partial_all_clean_is_applied_with_empty_failed_nets(tmp_path):
    bridge, desired, last, p = partial_setup(tmp_path)
    receipt, state = run_partial(tmp_path, bridge, desired, last, p)
    assert receipt["status"] == "applied" and receipt["failed_nets"] == [] and len(receipt["nets"]) == 3


U1_AT = {"part": "U1", "at_nm": [1000, 2000], "rotation_udeg": 0, "side": "top",
         "pads": [{"pad": "a1", "net": "A"}, {"pad": "a2", "net": "Z"}]}
R9_AT = {"part": "R9", "at_nm": [5000, 0], "rotation_udeg": 90000000, "side": "top", "pads": [{"pad": "1", "net": "Q"}]}


class PlacedBridge(FakeBridge):
    """MOVEPADS3: a host whose scoped pull carries copper_components (PcbMirrorActions.CopperComponents)."""

    def __init__(self, board, components):
        super().__init__(board); self.components = components

    def call(self, action, params):
        reply = super().call(action, params)
        if action == "design.pcb.pull":
            reply["copper_components"] = copy.deepcopy(self.components)
        return reply


def test_apply_writes_state_components_and_the_next_plan_derives_moved_pads(tmp_path):
    bridge, desired, last, p = setup(tmp_path, DESIRED)
    bridge = PlacedBridge(BOARD, [R9_AT, U1_AT])
    state = tmp_path / "state.json"
    copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, last_applied=last,
                       state_path=str(state), work_dir=str(tmp_path / "w"))
    saved = json.loads(state.read_text())
    assert saved["components"] == [U1_AT]          # only parts with a pad on a managed net (R9 sits on Q only)
    assert saved["plan_hash"] == p["plan_hash"]    # the section is outside the plan hash
    # a simulated place moves U1: the next scoped pull carries the new placement, the plan derives the moved pads
    moved = {**U1_AT, "at_nm": [1500, 2000]}
    actual = {"copper": {**resources(bridge.board), "components": [moved]}}
    nxt = plan(desired, actual, saved)
    assert nxt["moved_pads"] == {"source": "derived", "moved_parts": ["U1"], "added_parts": [], "removed_parts": []}
    assert nxt["applicable"]
    assert nxt["plan_hash"] == plan(desired, resources(bridge.board), saved, moved_pads=[])["plan_hash"]
    # unmoved: derived, nothing moved
    assert plan(desired, {"copper": {**resources(bridge.board), "components": [U1_AT]}}, saved)["moved_pads"]["moved_parts"] == []
    # host pad names are lower case: a desired pad_nets row "A1" matches the board pad "a1" (no false disagreement)
    adopted, disagree = copper_ir._board_wins([{"part": "U1", "pad": "a1", "net": "A"}],
                                               {"resources": [], "pad_nets": [{"part": "U1", "pad": "A1", "net": "A"}]})
    assert adopted == {address("A"): [{"part": "U1", "pad": "a1", "net": "A"}]} and disagree == {}


def test_old_host_writes_no_state_components_and_the_plan_names_the_gap(tmp_path):
    bridge, desired, last, p = setup(tmp_path, DESIRED)
    state = tmp_path / "state.json"
    copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, last_applied=last,
                       state_path=str(state), work_dir=str(tmp_path / "w"))
    saved = json.loads(state.read_text())
    assert "components" not in saved
    nxt = plan(desired, {"copper": {**resources(bridge.board), "components": [U1_AT]}}, saved)
    assert nxt["moved_pads"] == {"source": "none", "missing": ["prior_state.components"]}


def test_apply_without_pulled_placements_carries_the_prior_components_forward(tmp_path):
    # MOVEPADS6 (review LOW-2): the pull gave no placements -> the prior state's components section is kept
    bridge, desired, last, p = setup(tmp_path, DESIRED)
    bridge = PlacedBridge(BOARD, [R9_AT, U1_AT])
    state = tmp_path / "state.json"
    copper_apply.apply(bridge, "C:/canary/b.PcbDoc", p, p["plan_hash"], desired, last_applied=last,
                       state_path=str(state), work_dir=str(tmp_path / "w"))
    saved = json.loads(state.read_text())
    assert saved["components"] == [U1_AT]
    bridge2 = PlacedBridge(bridge.board, [])
    again = plan(desired, resources(bridge2.board), saved)
    state2 = tmp_path / "state2.json"
    copper_apply.apply(bridge2, "C:/canary/b.PcbDoc", again, again["plan_hash"], desired, last_applied=saved,
                       state_path=str(state2), work_dir=str(tmp_path / "w2"))
    assert json.loads(state2.read_text())["components"] == [U1_AT]
    assert copper_apply.prior_components(None) is None and copper_apply.prior_components([]) is None
