import copy
import json
import math
import random

import pytest

from etch_for_altium import copper_ir, etch_daily
from etch_for_altium.copper_ir import CopperInputError, address, net_resource, normalize, parse_select, plan

NM = 25_400  # 1 mil


def track(x1, y1, x2, y2, layer="Top Layer", width=10 * NM, **extra):
    return {"kind": "track", "layer": layer, "width_nm": width, "start_nm": [x1, y1], "end_nm": [x2, y2],
            "net_name": "N", "union_id": None, "id": f"s-{random.random()}", **extra}


def arc(cx, cy, r, a0, a1, layer="Top Layer", width=10 * NM):
    return {"kind": "arc", "layer": layer, "width_nm": width, "center_nm": [cx, cy], "radius_nm": r,
            "start_angle_udeg": a0, "end_angle_udeg": a1, "id": f"s-{random.random()}"}


def via(x, y):
    return {"kind": "via", "layer": "Multi Layer", "at_nm": [x, y], "diameter_nm": 24 * NM, "hole_diameter_nm": 12 * NM,
            "start_layer": "Top Layer", "stop_layer": "Bottom Layer", "id": f"s-{random.random()}"}


def _route(rng):
    """A human-looking route: an orthogonal/45-degree polyline with a via and a layer change."""
    x, y = rng.randrange(0, 4000) * NM, rng.randrange(0, 4000) * NM
    out = []
    layer = "Top Layer"
    for step in range(rng.randrange(3, 9)):
        dx, dy = rng.choice([(1, 0), (0, 1), (1, 1), (-1, 1), (0, -1)])
        length = rng.randrange(20, 400) * NM
        nx, ny = x + dx * length, y + dy * length
        out.append(track(x, y, nx, ny, layer))
        x, y = nx, ny
        if step == 2:
            out.append(via(x, y)); layer = "Bottom Layer"
    return out


def _split(segment, rng):
    """Editor split: break a track at an interior point snapped to Altium's internal unit (2.54 nm)."""
    t = rng.uniform(0.2, 0.8)
    (x1, y1), (x2, y2) = segment["start_nm"], segment["end_nm"]
    mx = round((x1 + t * (x2 - x1)) / 2.54) * 2.54
    my = round((y1 + t * (y2 - y1)) / 2.54) * 2.54
    mx, my = int(round(mx)), int(round(my))
    return [{**segment, "end_nm": [mx, my], "id": "a"}, {**segment, "start_nm": [mx, my], "id": "b"}]


@pytest.mark.parametrize("seed", range(40))
def test_split_reorder_reverse_keep_the_hash(seed):
    rng = random.Random(seed)
    route = _route(rng)
    base = net_resource("N", route)["summary"]["hash"]
    edited = []
    for segment in route:
        if segment["kind"] == "track" and rng.random() < 0.6:
            pieces = _split(segment, rng)
            if rng.random() < 0.5:
                pieces = [p for piece in pieces for p in _split(piece, rng)]
            edited += pieces
        else:
            edited.append(segment)
    for segment in edited:
        if segment["kind"] == "track" and rng.random() < 0.5:
            segment["start_nm"], segment["end_nm"] = segment["end_nm"], segment["start_nm"]
    rng.shuffle(edited)
    assert net_resource("N", edited)["summary"]["hash"] == base


def test_split_arc_and_volatile_ids_keep_the_hash():
    whole = [arc(0, 0, 100 * NM, 0, 90_000_000)]
    split = [arc(0, 0, 100 * NM, 45_000_000, 90_000_000), arc(0, 0, 100 * NM, 0, 45_000_000)]
    assert normalize(whole)[0] == normalize(split)[0]
    circle = [arc(0, 0, 50 * NM, 0, 180_000_000), arc(0, 0, 50 * NM, 180_000_000, 0)]
    assert normalize(circle)[0] == normalize([arc(0, 0, 50 * NM, 90_000_000, 90_000_000 + 360_000_000)])[0]


def test_real_edits_change_the_hash():
    base = [track(0, 0, 1000 * NM, 0)]
    h = net_resource("N", base)["summary"]["hash"]
    assert net_resource("N", [track(0, 0, 1000 * NM, 0, width=12 * NM)])["summary"]["hash"] != h
    assert net_resource("N", [track(0, 0, 1000 * NM, 0, layer="Bottom Layer")])["summary"]["hash"] != h
    assert net_resource("N", [track(0, 0, 900 * NM, 0)])["summary"]["hash"] != h


def test_joints_with_a_third_member_or_corner_are_not_merged():
    corner = [track(0, 0, 100 * NM, 0), track(100 * NM, 0, 100 * NM, 100 * NM)]
    assert len(normalize(corner)[0]) == 2
    tee = [track(0, 0, 100 * NM, 0), track(100 * NM, 0, 200 * NM, 0), track(100 * NM, 0, 100 * NM, 50 * NM)]
    assert len(normalize(tee)[0]) == 3
    at_via = [track(0, 0, 100 * NM, 0), track(100 * NM, 0, 200 * NM, 0), via(100 * NM, 0)]
    assert len(normalize(at_via)[0]) == 3
    neck = [track(0, 0, 100 * NM, 0), track(100 * NM, 0, 200 * NM, 0, width=6 * NM)]
    assert len(normalize(neck)[0]) == 2
    other_layer = [track(0, 0, 100 * NM, 0), track(100 * NM, 0, 200 * NM, 0, layer="Bottom Layer")]
    assert len(normalize(other_layer)[0]) == 2


def test_resource_shape_summary_and_footprint_owned_exclusion():
    segments = [track(0, 0, 300 * NM, 400 * NM), via(300 * NM, 400 * NM),
                track(300 * NM, 400 * NM, 300 * NM, 900 * NM, layer="Bottom Layer"),
                arc(0, 0, 100 * NM, 0, 90_000_000), track(0, 0, 1, 1, altium={"component_key": "c-1"})]
    resource = net_resource("GND", segments)
    assert resource["address"] == 'pcb.copper.net["GND"]' and resource["schema"] == copper_ir.SCHEMA
    assert resource["footprint_owned_excluded"] == 1
    s = resource["summary"]
    assert (s["track_count"], s["arc_count"], s["via_count"]) == (2, 1, 1)
    assert s["length_nm"]["Bottom Layer"] == 500 * NM
    assert s["length_nm"]["Top Layer"] == 500 * NM + int(round(100 * NM * math.pi / 2))
    assert all("id" not in m and "net_name" not in m for m in resource["members"])


def test_select_parsing_and_scoped_rows():
    assert parse_select(["pcb.copper"]) is None
    assert parse_select(['pcb.copper.net["A\\"B"]', 'pcb.copper.net["GND"]']) == ['A"B', "GND"]
    assert address('A"B') == 'pcb.copper.net["A\\"B"]'
    for bad in (['pcb.copper.net[GND]'], ['pcb.net["GND"]'], ['pcb.copper.net[""]'], []):
        with pytest.raises(CopperInputError):
            parse_select(bad)
    rows = [{"net": "GND", "segments": [track(0, 0, NM, 0)]}, {"net": "VCC", "segments": [track(0, NM, NM, NM)]}]
    scoped = copper_ir.from_route_rows(rows, ['pcb.copper.net["VCC"]', 'pcb.copper.net["NOPE"]'])
    assert [r["net"] for r in scoped["resources"]] == ["VCC"] and scoped["missing"] == ['pcb.copper.net["NOPE"]']
    assert [r["net"] for r in copper_ir.from_route_rows(rows)["resources"]] == ["GND", "VCC"]
    assert "members" not in copper_ir.compact_pull(scoped)["resources"][0]


def test_select_is_case_insensitive_with_canonical_names_and_ambiguity():
    # Altium net names are case-insensitive: select resolves to the board's canonical spelling.
    assert parse_select(['pcb.copper.net["gnd"]', 'pcb.copper.net["GND"]']) == ["gnd"]
    rows = [{"net": "GND", "segments": [track(0, 0, NM, 0)]}, {"net": "Vcc", "segments": [track(0, NM, NM, NM)]}]
    scoped = copper_ir.from_route_rows(rows, ['pcb.copper.net["gnd"]', 'pcb.copper.net["VCC"]', 'pcb.copper.net["nope"]'])
    assert [(r["net"], r["address"]) for r in scoped["resources"]] == [("GND", 'pcb.copper.net["GND"]'),
                                                                        ("Vcc", 'pcb.copper.net["Vcc"]')]
    assert scoped["missing"] == ['pcb.copper.net["nope"]']
    clash = rows + [{"net": "gnd", "segments": [track(0, 2 * NM, NM, 2 * NM)]}]
    with pytest.raises(CopperInputError) as error:
        copper_ir.from_route_rows(clash, ['pcb.copper.net["Gnd"]'])
    assert error.value.code == "SELECT_AMBIGUOUS" and "GND, gnd" in str(error.value)
    # the whole scope keeps both case variants as separate resources; an unrelated select is unaffected
    assert [r["net"] for r in copper_ir.from_route_rows(clash)["resources"]] == ["GND", "Vcc", "gnd"]
    assert [r["net"] for r in copper_ir.from_route_rows(clash, ['pcb.copper.net["vcc"]'])["resources"]] == ["Vcc"]


def test_from_collections_maps_route_to_net_name():
    collections = {"nets": [{"address": "pcb/net/n-1", "spec": {"net_name": "SDA"}}],
                   "routes": [{"address": "pcb/route/n-1", "segments": [{**track(0, 0, NM, 0), "net_address": "pcb/net/n-1"}]}]}
    assert copper_ir.from_collections(collections)["resources"][0]["address"] == 'pcb.copper.net["SDA"]'


def _r(net, *segments):
    return net_resource(net, segments)


A = _r("A", track(0, 0, 100 * NM, 0))
A2 = _r("A", track(0, 0, 200 * NM, 0))
A_SPLIT = _r("A", track(0, 0, 50 * NM, 0), track(50 * NM, 0, 100 * NM, 0))
A_MOVED = _r("A", track(0, 10 * NM, 100 * NM, 10 * NM))
B = _r("B", track(0, 0, 0, 100 * NM))


def _ops(p):
    return [(op["op"], op["address"]) for op in p["ops"]]


def test_plan_add_update_remove_noop_and_unmanaged():
    p = plan([A2, B], [A], last_applied=[A])
    assert _ops(p) == [("update", address("A")), ("add", address("B"))] and p["applicable"]
    assert len(p["ops"][0]["add_members"]) == 1 and len(p["ops"][0]["remove_members"]) == 1
    p = plan([], [A], last_applied=[A])
    assert _ops(p) == [("remove", address("A"))]
    p = plan([A], [A_SPLIT, B], last_applied=[A])
    assert p["ops"] == [] and p["counts"] == {"noop": 1, "unmanaged": 1}
    assert p["writes"].startswith("none")


def test_plan_drift_is_never_silent():
    out_of_band = plan([A], [A_MOVED], last_applied=[A])
    op = out_of_band["ops"][0]
    assert (op["op"], op["reason"], op["choices"]) == ("drift", "out-of-band", ["adopt", "revert"])
    assert not out_of_band["applicable"] and out_of_band["counts"]["unresolved"] == 1
    adopted = plan([A], [A_MOVED], last_applied=[A], resolutions={address("A"): "adopt"})
    assert adopted["applicable"] and adopted["ops"][0]["desired_update"]["members_hash"] == A_MOVED["summary"]["hash"]
    reverted = plan([A], [A_MOVED], last_applied=[A], resolutions={address("A"): "revert"})
    assert reverted["applicable"] and len(reverted["ops"][0]["revert"]["add_members"]) == 1
    assert adopted["plan_hash"] != reverted["plan_hash"]
    assert plan([A2], [A_MOVED], last_applied=[A])["ops"][0]["reason"] == "conflict"
    assert plan([A], [A_MOVED])["ops"][0]["reason"] == "unmanaged-actual"
    assert plan([A], [A_MOVED], last_applied=[A_MOVED])["ops"][0]["op"] == "update"
    assert plan([A], [A], last_applied=[A_MOVED])["counts"] == {"state_refresh": 1}


def test_plan_input_errors_and_compact():
    with pytest.raises(CopperInputError) as error:
        plan([A], [A_MOVED], last_applied=[A], resolutions={address("A"): "merge"})
    assert error.value.code == "RESOLUTION_INVALID"
    with pytest.raises(CopperInputError) as error:
        plan([A], [A], resolutions={address("A"): "adopt"})
    assert error.value.code == "RESOLUTION_UNMATCHED"
    with pytest.raises(CopperInputError):
        plan([{"schema": "x", "address": "y"}], [])
    compact = copper_ir.compact_plan(plan([A2], [A], last_applied=[A]))
    assert compact["ops"][0]["members"] == {"add": 1, "remove": 1}
    drift = copper_ir.compact_plan(plan([A], [A_MOVED], last_applied=[A]))["ops"][0]
    assert drift["revert"] == {"add": 1, "remove": 1} and "add_members" not in str(drift)


def test_plan_is_deterministic():
    one = plan([B, A2], [A], last_applied=[A])
    two = plan([A2, B], copy.deepcopy([A]), last_applied=[A])
    assert one == two


class _Bridge:
    def __init__(self, reply):
        self.reply, self.calls = reply, []

    def call(self, action, params):
        self.calls.append((action, params)); return dict(self.reply)


_RAW = {"status": "cache-hit", "copper_scope": "pcb.copper", "copper_missing": ["NOPE"],
        "copper_routes": [{"net": "GND", "segments": [track(0, 0, 50 * NM, 0), track(50 * NM, 0, 100 * NM, 0)]}]}


def test_scoped_pull_mcp_and_cli_twins_send_select_and_return_compact_copper(capsys, monkeypatch, tmp_path):
    import json as _json
    from types import SimpleNamespace
    from etch_for_altium import mcp_server, etch_cli
    from unittest.mock import patch
    # The bare-name segment below goes through design_sparse.pull, which is mode-aware (SPARSE5): pin the mode
    # instead of inheriting the machine's etch config (remote by default -> host pull + artifact-route mirror).
    mode = {"value": "local"}
    monkeypatch.setattr(etch_daily, "load_settings",
                        lambda *a, **k: SimpleNamespace(mode=mode["value"], state_dir=tmp_path / "state"))
    bridge = _Bridge(_RAW)
    value = mcp_server._etch_pull(bridge, {"path": "C:/w/B.PcbDoc", "bundle_path": "C:/w/b", "scope": "pcb.copper",
                                           "select": ['pcb.copper.net["GND"]', 'pcb.copper.net["NOPE"]']})
    assert bridge.calls[0] == ("design.pcb.pull", {"path": "C:/w/B.PcbDoc", "output_directory": "C:/w/b",
                                                   "select": ['pcb.copper.net["GND"]', 'pcb.copper.net["NOPE"]']})
    gnd = value["copper"]["resources"][0]
    assert gnd["address"] == 'pcb.copper.net["GND"]' and "members" not in gnd and gnd["summary"]["track_count"] == 1
    assert value["copper"]["missing"] == ['pcb.copper.net["NOPE"]'] and "copper_routes" not in value
    full = mcp_server._etch_pull(_Bridge(_RAW), {"path": "C:/w/B.PcbDoc", "bundle_path": "C:/w/b", "scope": "pcb.copper",
                                                 "members": True})
    assert len(full["copper"]["resources"][0]["members"]) == 1
    plain = _Bridge({"status": "pulled"})
    assert mcp_server._etch_pull(plain, {"path": "C:/w/B.PcbDoc", "bundle_path": "C:/w/b"}) == {"status": "pulled"}
    assert "select" not in plain.calls[0][1]
    # A bare name without scope is a sparse resource selector (SPARSE3); an unreadable bundle folder stops it before the host.
    bare = _Bridge(_RAW)
    with pytest.raises(etch_daily.InputError) as caught:
        mcp_server._etch_pull(bare, {"path": "C:/w/B.PcbDoc", "bundle_path": "C:/w/b", "select": ["GND"]})
    assert caught.value.code == "PATCH_BASE_UNREADABLE" and "pcb.copper.net" in str(caught.value) and not bare.calls
    # Remote mode: the host folder is not client-readable, so the host pulls first and the root is mirrored over the
    # artifact route (a bridge without it is no real bridge: ManagedBridge is the only one and has _request_bytes).
    mode["value"] = "remote"
    remote = _Bridge(_RAW)
    with pytest.raises(AttributeError, match="_request_bytes"):
        mcp_server._etch_pull(remote, {"path": "C:/w/B.PcbDoc", "bundle_path": "C:/w/b", "select": ["GND"]})
    assert remote.calls == [("design.pcb.pull", {"path": "C:/w/B.PcbDoc", "output_directory": "C:/w/b"})]
    mode["value"] = "local"
    with pytest.raises(Exception):
        mcp_server._etch_pull(_Bridge(_RAW), {"path": "C:/w/M.MbaDoc", "bundle_path": "C:/w/b", "scope": "pcb.copper"})
    with pytest.raises(CopperInputError) as error:
        mcp_server._etch_pull(_Bridge({"status": "pulled"}), {"path": "C:/w/B.PcbDoc", "bundle_path": "C:/w/b", "scope": "pcb.copper"})
    assert error.value.code == "SCOPED_PULL_UNSUPPORTED"
    cli_bridge = _Bridge(_RAW)
    with patch.object(etch_cli, "_bridge", return_value=cli_bridge):
        code = etch_cli.main(["pull", "C:/w/B.PcbDoc", "--bundle", "C:/w/b", "--scope", "pcb.copper",
                              "--select", 'pcb.copper.net["GND"]'])
    assert code == 0 and cli_bridge.calls[0][1]["select"] == ['pcb.copper.net["GND"]']
    out = capsys.readouterr().out
    assert 'pcb.copper.net[\\"GND\\"]' in out and "members" not in out


def test_altium_ir_plan_copper_cli(tmp_path, capsys):
    import json as _json
    from etch_for_altium import ir_cli
    for name, rows in (("d", [A]), ("a", {"resources": [A_MOVED]}), ("l", [A])):
        (tmp_path / f"{name}.json").write_text(_json.dumps(rows))
    base = ["plan-copper", "--desired", str(tmp_path / "d.json"), "--actual", str(tmp_path / "a.json"),
            "--prior-state", str(tmp_path / "l.json")]
    with pytest.raises(SystemExit) as code:
        ir_cli.main(base)
    assert code.value.code == 1 and _json.loads(capsys.readouterr().out)["ops"][0]["revert"] == {"add": 1, "remove": 1}
    with pytest.raises(SystemExit) as code:
        ir_cli.main(base + ["--resolve", address("A") + "=revert", "--output", str(tmp_path / "p.json")])
    assert code.value.code == 0
    assert _json.loads((tmp_path / "p.json").read_text())["ops"][0]["resolution"] == "revert"


def test_plan_copper_mcp_twin_is_the_cli_reply_on_all_three_surfaces(tmp_path, capsys):
    """etch_plan_copper (MCP), `etch plan-copper` and `altium-ir plan-copper` share one route: same reply, same exit."""
    import json as _json
    from test_mcp_server import call, daily_server
    from etch_for_altium import etch_cli, ir_cli
    for name, rows in (("d", [A]), ("a", {"resources": [A_MOVED]}), ("l", [A])):
        (tmp_path / f"{name}.json").write_text(_json.dumps(rows))
    files = {"desired": str(tmp_path / "d.json"), "actual": str(tmp_path / "a.json"), "prior_state": str(tmp_path / "l.json")}
    base = ["--desired", files["desired"], "--actual", files["actual"], "--prior-state", files["prior_state"]]
    server = daily_server(object())[0]

    def first_json(text):
        return _json.JSONDecoder().raw_decode(text[text.index("{"):])[0]

    for extra, args, applicable in (([], {}, False),
                                    (["--full"], {"full": True}, False),
                                    (["--resolve", address("A") + "=adopt"], {"resolve": [address("A") + "=adopt"]}, True)):
        mcp = call(server, "etch_plan_copper", {**files, **args})
        assert not mcp.get("isError") and mcp["value"]["applicable"] is applicable, extra
        assert etch_cli.main(["plan-copper", *base, *extra]) == (0 if applicable else 1)
        assert first_json(capsys.readouterr().out) == mcp["value"], extra
        with pytest.raises(SystemExit) as code:
            ir_cli.main(["plan-copper", *base, *extra])
        assert code.value.code == (0 if applicable else 1)
        assert _json.loads(capsys.readouterr().out) == mcp["value"], extra
    compact = call(server, "etch_plan_copper", files)["value"]["ops"][0]
    assert compact["revert"] == {"add": 1, "remove": 1} and "add_members" not in str(compact)
    out = tmp_path / "p.json"
    call(server, "etch_plan_copper", {**files, "resolve": [address("A") + "=revert"], "output": str(out)})
    assert _json.loads(out.read_text())["ops"][0]["revert"]["add_members"]
    # bad input = product refusal on MCP, the same code on the CLI
    for bad, code_ in (({"resolve": ["no-equals-sign"]}, "RESOLUTION_INVALID"),
                       ({"resolve": [address("A") + "=keep"]}, "RESOLUTION_INVALID"),
                       ({"actual": str(tmp_path / "missing.json")}, "COPPER_INPUT_NOT_FOUND")):
        refused = call(server, "etch_plan_copper", {**files, **bad})
        assert refused.get("isError") and refused["value"]["error"]["code"] == code_, bad
    assert etch_cli.main(["plan-copper", *base, "--resolve", "no-equals-sign"]) == 2
    assert "RESOLUTION_INVALID" in capsys.readouterr().err + capsys.readouterr().out


def test_plan_normalizes_a_hand_written_desired_on_load():
    """A desired state written by hand or an LLM (split pieces, reversed ends, extra fields, any order) plans like
    the pulled resource: noop, not drift. Unknown kinds and summary-only resources fail instead of dropping."""
    w = 10 * NM
    pieces = [{"kind": "track", "layer": "Top Layer", "width_nm": w, "start_nm": [100 * NM, 0], "end_nm": [50 * NM, 0]},
              {"kind": "track", "layer": "Top Layer", "width_nm": w, "start_nm": [0, 0], "end_nm": [50 * NM, 0], "id": "x"}]
    hand = {**A, "members": pieces}
    result = plan([hand], [A], [A])
    assert result["ops"] == [] and result["counts"] == {"noop": 1}
    assert plan([hand], [A], [A])["inputs"] == plan([A], [A], [A])["inputs"]
    assert plan([A_SPLIT], [A], [A])["counts"] == {"noop": 1}
    moved = plan([hand], [A_MOVED], [A])
    assert moved["ops"][0]["op"] == "drift" and moved["ops"][0]["reason"] == "out-of-band"
    for bad in ({**A, "members": [{"kind": "pad", "at_nm": [0, 0]}]}, {k: v for k, v in A.items() if k != "members"},
                {**A, "members": [{"kind": "track", "layer": "Top Layer"}]}):
        with pytest.raises(CopperInputError) as error:
            plan([bad], [A], [A])
        assert error.value.code == "COPPER_RESOURCE_INVALID"


def test_scoped_pull_compact_reply_counts_board_wide_dirty_addresses(capsys):
    import json as _json
    from etch_for_altium import mcp_server, etch_cli
    from unittest.mock import patch
    raw = {**_RAW, "dirty_addresses": [f"pcb/route/n-{i}" for i in range(854)]}
    base = {"path": "C:/w/B.PcbDoc", "bundle_path": "C:/w/b", "scope": "pcb.copper", "select": ['pcb.copper.net["GND"]']}
    compact = mcp_server._etch_pull(_Bridge(raw), base)
    assert "dirty_addresses" not in compact and compact["dirty_address_count"] == 854
    assert "members" not in compact["copper"]["resources"][0]
    full = mcp_server._etch_pull(_Bridge(raw), {**base, "full": True})
    assert len(full["dirty_addresses"]) == 854 and "dirty_address_count" not in full
    assert len(full["copper"]["resources"][0]["members"]) == 1
    assert "dirty_address_count" not in mcp_server._etch_pull(_Bridge(_RAW), base)
    for extra, listed in (([], False), (["--full"], True)):
        with patch.object(etch_cli, "_bridge", return_value=_Bridge(raw)):
            code = etch_cli.main(["pull", "C:/w/B.PcbDoc", "--bundle", "C:/w/b", "--scope", "pcb.copper",
                                  "--select", 'pcb.copper.net["GND"]', *extra])
        out = capsys.readouterr().out
        assert code == 0 and ("pcb/route/n-853" in out) is listed and ("dirty_address_count" in out) is not listed


# H255 (MOVEPADS1): after a place, the board's pad nets win for the moved parts (BENCH1R 6H/6I: C6 moved).
G_PRIOR = _r("GND", track(0, 0, 100 * NM, 0), track(0, 50 * NM, 0, 150 * NM))
G_BOARD = _r("GND", track(0, 0, 100 * NM, 0), track(0, 60 * NM, 0, 150 * NM))  # the place re-cut the C6 pad stub
G_WANT = _r("GND", track(0, 0, 120 * NM, 0), track(0, 60 * NM, 0, 150 * NM))  # intended edit on top of the re-cut
P_PRIOR = _r("+3V3", track(200 * NM, 0, 300 * NM, 0))
P_BOARD = _r("+3V3", track(200 * NM, 10 * NM, 300 * NM, 10 * NM))
C6_PADS = [{"part": "C6", "pad": "1", "net": "+3V3"}, {"part": "C6", "pad": "2", "net": "GND"}]


def test_moved_part_pad_nets_plan_board_wins_without_resolve():
    # MOVEPADS6 (ruling main 00:49): desired unchanged on the moved part's pad nets -> the board is adopted, IR-only
    before = plan([G_PRIOR, P_PRIOR], [G_BOARD, P_BOARD], last_applied=[G_PRIOR, P_PRIOR])
    assert before["counts"]["unresolved"] == 2 and not before["applicable"]  # without H255 both nets need --resolve
    p = plan([G_PRIOR, P_PRIOR], [G_BOARD, P_BOARD], last_applied=[G_PRIOR, P_PRIOR], moved_pads={"moved_pads": C6_PADS})
    assert p["applicable"] and p["counts"] == {"board_wins": 2, "drift": 2}
    by = {op["address"]: op for op in p["ops"]}
    gnd = by[address("GND")]
    assert (gnd["op"], gnd["resolution"], gnd["board_wins"], gnd["pads"]) == ("drift", "adopt", True, [C6_PADS[1]])
    assert gnd["desired_update"]["address"] == address("GND")
    assert p["adopted_pad_nets"] == C6_PADS  # reported: (part, pad, net) of each adopted pad net
    assert "adopted_pad_nets" not in before
    # 6H: desired edited GND on top of the re-cut -> both sides changed -> conflict as before, moved pads named
    both = plan([G_WANT, P_BOARD], [G_BOARD, P_BOARD], last_applied=[G_PRIOR, P_PRIOR], moved_pads=C6_PADS)
    assert both["counts"] == {"drift": 1, "state_refresh": 1, "unresolved": 1} and not both["applicable"]
    (op,) = both["ops"]
    assert (op["reason"], op["board_wins_candidate"]) == ("conflict", [C6_PADS[1]]) and "board_wins" not in op
    assert both["adopted_pad_nets"] == [C6_PADS[0]]  # +3V3: desired already equals the board
    # nets that are no moved part's pad net keep the old drift rule
    other = plan([G_PRIOR], [G_BOARD], last_applied=[G_PRIOR], moved_pads=[{"part": "R1", "pad": "1", "net": "VBUS"}])
    assert other["counts"]["unresolved"] == 1 and "adopted_pad_nets" not in other
    # an explicit resolution still wins over the default
    res = plan([G_PRIOR], [G_BOARD], last_applied=[G_PRIOR], resolutions={address("GND"): "revert"}, moved_pads=C6_PADS)
    assert res["ops"][0]["resolution"] == "revert" and "board_wins" not in res["ops"][0]


# MOVEPADS2: with no moved_pads given, plan-copper derives the moved parts (prior vs pull placement) itself.
C6_OLD = {"part": "C6", "at_nm": [0, 40 * NM], "rotation_udeg": 0, "side": "top"}
C6_NEW = {"part": "C6", "at_nm": [0, 50 * NM], "rotation_udeg": 90_000_000, "side": "top",
          "pads": [{"pad": "1", "net": "+3V3"}, {"pad": "2", "net": "GND"}]}
R1_ROW = {"part": "R1", "at_nm": [500 * NM, 0], "rotation_udeg": 0, "side": "top", "pads": [{"pad": "1", "net": "VBUS"}]}


def test_moved_parts_are_derived_without_moved_pads(tmp_path):
    from etch_for_altium.copper_ir import plan_files, pull_reply
    actual = {"copper": {"resources": [G_BOARD, P_BOARD], "components": [C6_NEW, R1_ROW]}}  # pull as written
    prior = {"resources": [G_PRIOR, P_PRIOR], "components": [C6_OLD, {k: v for k, v in R1_ROW.items() if k != "pads"}]}
    p = plan([G_PRIOR, P_PRIOR], actual, last_applied=prior)  # 6I, desired unchanged, NO moved_pads
    assert p["applicable"] and "unresolved" not in p["counts"]
    assert p["counts"] == {"board_wins": 2, "drift": 2}
    assert p["adopted_pad_nets"] == C6_PADS and p["moved_pads"] == {"source": "derived", "moved_parts": ["C6"],
                                                       "added_parts": [], "removed_parts": []}
    explicit = plan([G_PRIOR, P_PRIOR], actual, last_applied=prior, moved_pads=C6_PADS)
    assert explicit["plan_hash"] == p["plan_hash"] and explicit["moved_pads"] == {"source": "explicit"}
    # the explicit input overrides the derivation (here: no moved pads -> the old conflict)
    assert plan([G_PRIOR, P_PRIOR], actual, last_applied=prior, moved_pads=[])["counts"]["unresolved"] == 2
    # a side without components: nothing derived, the input named, old drift rule
    bare = plan([G_PRIOR, P_PRIOR], [G_BOARD, P_BOARD], last_applied=prior)
    assert bare["counts"]["unresolved"] == 2 and bare["moved_pads"] == {"source": "none", "missing": ["actual.components"]}
    # a part that did not move adopts nothing
    still = {**prior, "components": [C6_NEW, R1_ROW]}
    assert plan([G_PRIOR, P_PRIOR], actual, last_applied=still)["moved_pads"]["moved_parts"] == []
    # the host's copper_components ride through the pull normalizer into copper.components
    raw = {"status": "pulled", "copper_routes": [], "copper_components": [C6_NEW]}
    assert pull_reply(raw, None, members=True)["copper"]["components"] == [C6_NEW]
    # CLI/MCP route (plan_files) with no --moved-pads derives the same plan
    paths = {}
    for name, value in (("desired", [G_PRIOR, P_PRIOR]), ("actual", actual), ("prior", prior)):
        paths[name] = tmp_path / f"{name}.json"; paths[name].write_text(json.dumps(value), encoding="utf-8")
    cli = plan_files(str(paths["desired"]), str(paths["actual"]), str(paths["prior"]))
    assert cli["plan_hash"] == p["plan_hash"] and cli["moved_pads"]["source"] == "derived"


def test_moved_part_pad_net_real_disagreement_keeps_the_conflict():
    desired = {"resources": [G_WANT, P_BOARD], "pad_nets": [{"part": "C6", "pad": "2", "net": "+3V3"}]}
    p = plan(desired, [G_BOARD, P_BOARD], last_applied=[G_PRIOR, P_PRIOR], moved_pads=C6_PADS)
    assert not p["applicable"] and p["counts"]["unresolved"] == 1
    (op,) = p["ops"]
    assert (op["op"], op["address"], op["reason"]) == ("drift", address("GND"), "pad_net_disagreement")
    assert op["pads"] == [{"part": "C6", "pad": "2", "board_net": "GND", "desired_net": "+3V3"}]
    fixed = plan(desired, [G_BOARD, P_BOARD], last_applied=[G_PRIOR, P_PRIOR], moved_pads=C6_PADS,
                 resolutions={address("GND"): "revert"})
    assert fixed["applicable"]
    agree = {"resources": [G_PRIOR, P_BOARD], "pad_nets": C6_PADS}
    assert plan(agree, [G_BOARD, P_BOARD], last_applied=[G_PRIOR, P_PRIOR], moved_pads=C6_PADS)["applicable"]
    with pytest.raises(CopperInputError) as bad:
        plan([G_WANT], [G_BOARD], last_applied=[G_PRIOR], moved_pads=[{"part": "C6", "net": "GND"}])
    assert bad.value.code == "COPPER_INPUT_INVALID"


def test_plan_copper_moved_pads_on_cli_and_mcp_twins(tmp_path, capsys):
    import json as _json
    from etch_for_altium import ir_cli, mcp_server
    paths = {}
    for name, value in (("desired", [G_PRIOR, P_PRIOR]), ("actual", [G_BOARD, P_BOARD]),
                        ("prior", [G_PRIOR, P_PRIOR]), ("pads", {"moved_pads": C6_PADS})):
        paths[name] = tmp_path / f"{name}.json"; paths[name].write_text(_json.dumps(value))
    args = ["--desired", str(paths["desired"]), "--actual", str(paths["actual"]), "--prior-state", str(paths["prior"]),
            "--moved-pads", str(paths["pads"])]
    with pytest.raises(SystemExit) as done:
        ir_cli.main(["plan-copper", *args])
    assert done.value.code == 0
    cli = _json.loads(capsys.readouterr().out)
    twin = mcp_server._etch_plan_copper({"desired": str(paths["desired"]), "actual": str(paths["actual"]),
                                         "prior_state": str(paths["prior"]), "moved_pads": str(paths["pads"])})
    assert cli["adopted_pad_nets"] == twin["adopted_pad_nets"] == C6_PADS and cli["plan_hash"] == twin["plan_hash"]


# MOVEPADS6 (review HIGH-1, ruling main 00:49): board wins = adopt the board, never a board write, and only when
# desired is unchanged on that net; both sides changed stays a conflict; unrelated hand edits are never reverted.
C6_ACTUAL = {"copper": {"resources": [G_BOARD, P_BOARD], "components": [C6_NEW]}}
C6_PRIOR_STATE = {"resources": [G_PRIOR, P_PRIOR], "components": [C6_OLD]}


def test_moved_part_with_desired_unchanged_adopts_the_board_without_a_write():
    from etch_for_altium.copper_apply import write_ops
    p = plan([G_PRIOR, P_PRIOR], C6_ACTUAL, last_applied=C6_PRIOR_STATE)  # review scenario 1: desired == prior
    assert p["applicable"] and "unresolved" not in p["counts"] and "update" not in p["counts"]
    assert {(o["op"], o["address"], o.get("resolution"), o.get("board_wins")) for o in p["ops"]} == {
        ("drift", address("GND"), "adopt", True), ("drift", address("+3V3"), "adopt", True)}
    nets, adopted = write_ops(p)
    assert nets == [] and {r["address"] for r in adopted} == {address("GND"), address("+3V3")}
    assert p["adopted_pad_nets"] == C6_PADS


def test_moved_part_does_not_turn_off_conflict_detection_for_its_nets():
    hand = _r("GND", track(0, 0, 100 * NM, 0), track(0, 60 * NM, 0, 150 * NM), track(900 * NM, 0, 990 * NM, 0))
    actual = {"copper": {"resources": [hand, P_BOARD], "components": [C6_NEW]}}
    p = plan([G_WANT, P_BOARD], actual, last_applied=C6_PRIOR_STATE)  # review scenario 7: hand track + desired edit
    assert not p["applicable"] and p["counts"]["unresolved"] == 1
    (op,) = [o for o in p["ops"] if o["address"] == address("GND")]
    assert (op["op"], op["reason"]) == ("drift", "conflict") and "resolution" not in op
    assert op["board_wins_candidate"] == [C6_PADS[1]]
    assert not any(m.get("start_nm") == [900 * NM, 0] for o in p["ops"] if not o.get("resolution")
                   for m in o.get("remove_members", []))
    still = {"copper": {"resources": [hand, P_BOARD], "components": [dict(C6_NEW, at_nm=C6_OLD["at_nm"], rotation_udeg=0)]}}
    assert plan([G_WANT, P_BOARD], still, last_applied=C6_PRIOR_STATE)["counts"]["unresolved"] == 1


def test_placed_parts_are_detected_and_partial_prior_rows_are_not_moves():
    from etch_for_altium.copper_ir import derive_moved_pads
    # MEDIUM-1: a part in the pull but not in the prior state was placed: reported, its pads count like a move's
    p = plan([G_PRIOR, P_PRIOR], C6_ACTUAL, last_applied={**C6_PRIOR_STATE, "components": [R1_ROW]})
    assert p["moved_pads"] == {"source": "derived", "moved_parts": [], "added_parts": ["C6"], "removed_parts": ["R1"]}
    assert p["applicable"] and p["adopted_pad_nets"] == C6_PADS
    # LOW-1: a missing field is unknown, not a move; rotation compares mod 360 deg; at_nm as rounded ints
    partial = {"part": "C6", "at_nm": C6_NEW["at_nm"], "side": "top"}
    wrapped = dict(partial, rotation_udeg=C6_NEW["rotation_udeg"] + 360_000_000, at_nm=[float(v) for v in C6_NEW["at_nm"]])
    for row in (partial, wrapped):
        rows, report = derive_moved_pads(C6_ACTUAL, {"components": [row]})
        assert rows == [] and report["moved_parts"] == []
    assert derive_moved_pads(C6_ACTUAL, {"components": [dict(wrapped, rotation_udeg=0)]})[1]["moved_parts"] == ["C6"]
