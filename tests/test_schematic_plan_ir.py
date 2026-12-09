"""Schematic IR plan path (SCHIR, IFACE unit 11): three-way golden cases, old-flag mapping, routed wrapper."""
from __future__ import annotations

import pytest

from etch_for_altium import schematic_plan_ir as ir

SHEET = r"C:\Etch\work\demo\Power Supply.SchDoc"
LABEL = {"action": "create", "stable_id": "LBL1", "kind": "net-label",
         "properties": {"text": "VBUS", "location_internal": [1000000, 2000000]}}
WIRE = {"action": "create", "stable_id": "W1", "kind": "wire",
        "properties": {"vertices_internal": [[0, 0], [2540000, 0]]}}


def observed(*rows, sha="aa" * 32):
    """A minimal observe bundle: (kind, stable_id, spec) per resource, addressed the way the C# observer does."""
    return ir._seal({"schema": "org.etch.schematic-bundle", "native_sha256": sha, "resources": [
        {"address": ir.address(SHEET, kind, sid), "name": sid, "kind": kind, "ownership": "observe", "spec": spec}
        for kind, sid, spec in rows]})


def applied(desired, obs):
    plan = ir.plan(desired, obs)
    return ir.applied_record(desired, obs, plan)


def actions(plan):
    return {row["address"].split("/", 2)[-1]: row["action"] for row in plan["operations"]}


def test_address_matches_the_observe_bundle_slug():
    assert ir.address(SHEET, "Net-Label", "{AB CD}") == "schematic/power-supply/net-label/ab-cd"
    assert ir.address("/tmp/1st.SchDoc", "port", "_7") == "schematic/item-1st/port/item-7"
    assert ir.entry_address("schematic/top/sheet-symbol/u1", "E 1") == "schematic/top/sheet-symbol/u1/entry/e-1"


def test_first_apply_creates_and_preserves_unmanaged_objects():
    desired = ir.desired_from_operations(SHEET, [LABEL, WIRE])
    plan = ir.plan(desired, observed(("port", "P9", {"name": "X"})))
    assert actions(plan) == {"net-label/lbl1": "create", "port/p9": "preserve", "wire/w1": "create"}
    assert plan["summary"]["change_count"] == 2 and plan["blockers"] == []


def test_unchanged_desired_is_a_no_op_and_needs_no_write():
    desired = ir.desired_from_operations(SHEET, [LABEL])
    obs = observed(("net-label", "LBL1", {"text": "VBUS", "codec": 1}))
    last = applied(desired, obs)
    again = ir.desired_from_operations(SHEET, [{**LABEL, "action": "update"}], last)
    plan = ir.plan(again, obs, last)
    assert actions(plan) == {"net-label/lbl1": "no-op"} and ir.apply_operations(plan) == []


def test_changed_desired_without_drift_updates():
    obs = observed(("net-label", "LBL1", {"text": "VBUS"}))
    last = applied(ir.desired_from_operations(SHEET, [LABEL]), obs)
    edit = {**LABEL, "action": "update", "properties": {**LABEL["properties"], "text": "VSYS"}}
    plan = ir.plan(ir.desired_from_operations(SHEET, [edit], last), obs, last)
    assert actions(plan) == {"net-label/lbl1": "update"}
    assert ir.apply_operations(plan) == [{**edit, "action": "update"}]


@pytest.mark.parametrize("on_drift,expected", [("block", "conflict"), ("overwrite", "update"), ("adopt", "no-op")])
def test_native_drift_on_a_managed_object(on_drift, expected):
    obs = observed(("net-label", "LBL1", {"text": "VBUS"}))
    last = applied(ir.desired_from_operations(SHEET, [LABEL]), obs)
    edited = observed(("net-label", "LBL1", {"text": "HAND-EDIT"}), sha="bb" * 32)
    edit = {**LABEL, "action": "update", "properties": {"text": "VSYS"}}
    plan = ir.plan(ir.desired_from_operations(SHEET, [edit], last), edited, last, on_drift=on_drift)
    assert actions(plan) == {"net-label/lbl1": expected}
    assert (len(plan["blockers"]) == 1) is (expected == "conflict")
    if expected == "conflict":
        with pytest.raises(ValueError, match="blocker"):
            ir.change_set(plan, SHEET, edited["native_sha256"])


def test_deleted_natively_blocks_and_removed_from_desired_deletes():
    obs = observed(("net-label", "LBL1", {"text": "VBUS"}), ("wire", "W1", {"v": 1}))
    last = applied(ir.desired_from_operations(SHEET, [LABEL, WIRE]), obs)
    gone = observed(("wire", "W1", {"v": 1}))
    assert actions(ir.plan(ir.desired_from_operations(SHEET, [], last), gone, last))["net-label/lbl1"] == "conflict"
    removal = ir.desired_from_operations(SHEET, [{"action": "delete", "stable_id": "W1", "kind": "wire"}], last)
    plan = ir.plan(removal, obs, last)
    assert actions(plan) == {"net-label/lbl1": "no-op", "wire/w1": "delete"}
    assert ir.apply_operations(plan) == [{"action": "delete", "stable_id": "W1", "kind": "wire"}]


def test_explicit_delete_of_an_unmanaged_object_keeps_the_old_meaning():
    plan = ir.plan(ir.desired_from_operations(SHEET, [{"action": "delete", "stable_id": "P9", "kind": "port"}]),
                   observed(("port", "P9", {"name": "X"})))
    assert actions(plan) == {"port/p9": "delete"}


def test_harness_and_sheet_entries_get_their_own_rows():
    conn = {"action": "create", "stable_id": "H1", "kind": "harness-connector",
            "properties": {"entries": [{"stable_id": "E1", "name": "SDA", "side": 0}]}}
    obs = observed(("harness-connector", "H1", {"entries": [{"unique_id": "E1"}]}))
    last = applied(ir.desired_from_operations(SHEET, [conn]), obs)
    edit = {**conn, "action": "update", "properties": {"entries": [{"stable_id": "E1", "name": "SDA", "side": 0},
                                                                  {"stable_id": "E2", "name": "SCL", "side": 0}]}}
    plan = ir.plan(ir.desired_from_operations(SHEET, [edit], last), obs, last)
    assert actions(plan) == {"harness-connector/h1": "update", "harness-connector/h1/entry/e1": "no-op",
                             "harness-connector/h1/entry/e2": "create"}
    assert [op["stable_id"] for op in ir.apply_operations(plan)] == ["H1"]


def test_old_flags_map_to_the_same_schematic_apply_call():
    """No drift, nothing managed yet: the change set carries exactly the old schematic.apply parameters."""
    old = {"path": SHEET, "expected_sha256": "aa" * 32, "operations": [LABEL, WIRE]}
    plan = ir.plan(ir.desired_from_operations(SHEET, old["operations"]), observed())
    cs = ir.change_set(plan, SHEET, "aa" * 32)
    child = cs["operations"][0]
    assert child["action"] == "schematic.apply" and cs["resources"][0]["expected_sha256"] == "aa" * 32
    assert sorted(child["params"]["operations"], key=lambda op: op["stable_id"]) == \
        sorted(old["operations"], key=lambda op: op["stable_id"])
    assert {k: v for k, v in child["params"].items() if k != "operations"} == {"path": SHEET, "expected_sha256": "aa" * 32}


def test_sheet_plan_producer_records_the_generator():
    native = {"target_path": SHEET, "source_plan_hash": "sha256:" + "c" * 64, "operations": [
        {"address": "N1", "action": "create", "kind": "net-label", "after": {"text": "A"}},
        {"address": "W9", "action": "delete", "kind": "wire"}]}
    desired = ir.desired_from_sheet_plan(native)
    plan = ir.plan(desired, observed(("wire", "W9", {"v": 1})))
    assert actions(plan) == {"net-label/n1": "create", "wire/w9": "delete"}
    created = next(row for row in plan["operations"] if row["action"] == "create")
    assert created["generator"] == {"action": "schematic.sheet_plan.plan", "source_plan_hash": native["source_plan_hash"]}


def test_plan_is_deterministic_and_hash_sealed():
    desired = ir.desired_from_operations(SHEET, [WIRE, LABEL])
    assert ir.plan(desired, observed()) == ir.plan(ir.desired_from_operations(SHEET, [LABEL, WIRE]), observed())
    assert ir.plan(desired, observed())["content_hash"].startswith("sha256:")


def test_routed_wrapper_plans_then_applies_through_the_change_set_engine():
    calls, sheets = [], [observed(), observed(("net-label", "LBL1", {"text": "VBUS"}), sha="bb" * 32)]

    def call(action, params):
        calls.append(action)
        return {"plan_hash": "sha256:" + "d" * 64} if action == "design.state.plan" else {"status": "applied"}

    reply = ir.apply_via_plan(call, {"path": SHEET, "operations": [LABEL]}, observe=lambda path: sheets.pop(0))
    assert calls == ["design.state.plan", "design.state.apply"] and reply["route"] == "ir"
    assert reply["applied"]["resources"][0]["address"] == "schematic/power-supply/net-label/lbl1"
    with pytest.raises(ValueError, match="DELETE_NOT_ALLOWED"):
        ir.apply_via_plan(call, {"path": SHEET, "operations": [{"action": "delete", "stable_id": "P", "kind": "port"}]},
                          observe=lambda path: observed(("port", "P", {})))


def test_flag_is_off_by_default(monkeypatch):
    monkeypatch.delenv(ir.FLAG, raising=False)
    assert ir.enabled() is False
    monkeypatch.setenv(ir.FLAG, "1")
    assert ir.enabled() is True


def test_cli_release_plan_scope_schematic_is_offline(tmp_path, capsys, monkeypatch):
    import json
    from etch_for_altium import etch_cli
    monkeypatch.setenv("ETCH_PROFILE_DIR", str(tmp_path / "profile"))
    desired = tmp_path / "ops.json"
    desired.write_text(json.dumps({"path": SHEET, "operations": [LABEL]}), encoding="utf-8")
    bundle = tmp_path / "observed.json"
    bundle.write_text(json.dumps(observed()), encoding="utf-8")
    out = tmp_path / "plan.json"
    rc = etch_cli.main(["release", "plan", SHEET, str(desired), "--scope", "schematic", "--observed", str(bundle),
                        "--out", str(out)])
    reply = json.loads(capsys.readouterr().out)
    assert rc == 0 and reply["summary"]["change_count"] == 1 and reply["plan_path"] == str(out)
    assert reply["change_set"]["operations"][0]["params"]["operations"] == [LABEL]
    assert json.loads(out.read_text())["content_hash"] == reply["plan_hash"]


def test_cli_pull_scope_schematic_refuses_other_documents():
    import argparse
    from etch_for_altium import etch_cli, etch_daily
    with pytest.raises(etch_daily.InputError):
        etch_cli._schematic_scope(argparse.Namespace(scope="schematic"), "pcb")
    etch_cli._schematic_scope(argparse.Namespace(scope="schematic"), "sheet")
    etch_cli._schematic_scope(argparse.Namespace(scope="pcb.copper"), "pcb")


def test_etch_call_routes_schematic_apply_only_with_the_flag(monkeypatch, tmp_path):
    from types import SimpleNamespace
    from etch_for_altium import etch_ops, schematic_plan_ir as schematic_ir
    seen = []
    monkeypatch.setattr(schematic_ir, "routed_apply", lambda bridge, params, state_dir, action="schematic.apply": seen.append(params) or {"ok": 1})
    monkeypatch.setattr(etch_ops, "_call_job_file_result", lambda *a, **k: {"state": "succeeded", "result": "old"})
    settings = SimpleNamespace(state_dir=tmp_path)
    params = {"path": SHEET, "operations": [LABEL]}
    monkeypatch.delenv(schematic_ir.FLAG, raising=False)
    assert etch_ops.call_job_file_result(None, settings, "schematic.apply", params)["result"] == "old"
    monkeypatch.setenv(schematic_ir.FLAG, "1")
    assert etch_ops.call_job_file_result(None, settings, "schematic.apply", params)["route"] == "ir"
    assert etch_ops.call_job_file_result(None, settings, "schematic.apply", {**params, "compare": True})["result"] == "old"
    assert seen == [params]


def test_routed_apply_keeps_the_last_applied_record(tmp_path, monkeypatch):
    sheets = [observed(), observed(("net-label", "LBL1", {"text": "VBUS"}), sha="bb" * 32)]
    monkeypatch.setattr(ir, "bridge_observer", lambda bridge, workdir: lambda path: sheets.pop(0))

    class Bridge:
        def call_job(self, action, params):
            return {"result": {"plan_hash": "sha256:" + "e" * 64}} if action == "design.state.plan" else {"result": {}}

    reply = ir.routed_apply(Bridge(), {"path": SHEET, "operations": [LABEL]}, tmp_path)
    record = ir.record_path(tmp_path, SHEET)
    assert reply["last_applied_path"] == str(record) and record.is_file()
    sheets.append(observed(("net-label", "LBL1", {"text": "VBUS"}), sha="bb" * 32))
    again = ir.routed_apply(Bridge(), {"path": SHEET, "operations": [{**LABEL, "action": "update"}]}, tmp_path)
    assert again["status"] == "no-op"


def test_routed_apply_goes_through_design_state_in_change_set_only_mode():
    """Flag 1: no desired_state_path; the change set rides design.state.plan/apply bound to its plan hash."""
    seen = []

    def call(action, params):
        seen.append((action, params))
        return {"plan_hash": "sha256:" + "f" * 64} if action == "design.state.plan" else {"status": "applied"}

    sheets = [observed(), observed(("net-label", "LBL1", {"text": "VBUS"}), sha="bb" * 32)]
    reply = ir.apply_via_plan(call, {"path": SHEET, "operations": [LABEL]}, observe=lambda path: sheets.pop(0),
                              project_path="C:/p/Demo.PrjPcb")
    (plan_action, plan_params), (apply_action, apply_params) = seen
    assert "desired_state_path" not in plan_params and plan_params["project_path"] == "C:/p/Demo.PrjPcb"
    assert apply_params == {**plan_params, "expected_plan_hash": "sha256:" + "f" * 64}
    assert plan_params["change_set"]["operations"][0]["action"] == "schematic.apply"
    assert reply["design_state_plan_hash"] == "sha256:" + "f" * 64


def test_harness_apply_routes_through_the_same_ir_path(monkeypatch, tmp_path):
    from types import SimpleNamespace
    from etch_for_altium import etch_ops
    """Flag 5: harness.apply (same params as schematic.apply) becomes a harness.apply change-set child."""
    plan = ir.plan(ir.desired_from_operations(SHEET, [LABEL]), observed())
    cs = ir.change_set(plan, SHEET, "aa" * 32, action="harness.apply")
    assert cs["operations"][0]["action"] == "harness.apply" and cs["operations"][0]["id"] == "harness-apply"
    with pytest.raises(ValueError):
        ir.change_set(plan, SHEET, None, action="pcb.rules.apply")
    seen = []
    monkeypatch.setenv(ir.FLAG, "1")
    monkeypatch.setattr(ir, "routed_apply", lambda bridge, params, state_dir=None, action="": seen.append(action) or {})
    etch_ops.call_job_file_result(None, SimpleNamespace(state_dir=tmp_path), "harness.apply", {"path": SHEET, "operations": [LABEL]})
    assert seen == ["harness.apply"]


def test_sheet_plan_producer_change_set_applies_through_design_state():
    """Flag 4: a C# emit_change_set producer reply goes through design.state; gaps withhold it."""
    cs = {"schema": "org.etch.change-set", "version": "1.0.0", "change_set_id": "x", "resources": [], "operations": []}
    gen = {"action": "schematic.sheet_plan.plan", "source_plan_hash": "sha256:" + "c" * 64}
    seen = []

    def call(action, params):
        seen.append(action)
        return {"plan_hash": "sha256:" + "1" * 64} if action == "design.state.plan" else {"status": "applied"}

    reply = ir.apply_producer(call, {"change_set": cs, "generator": gen, "generated_objects": [{}, {}]}, "C:/p/D.PrjPcb")
    assert seen == ["design.state.plan", "design.state.apply"] and reply["generator"] == gen
    with pytest.raises(ValueError, match="new page"):
        ir.apply_producer(call, {"change_set": None, "gaps": ["P2: new page (scaffold)"]}, "C:/p/D.PrjPcb")


def test_python_plan_observe_agrees_with_csharp_on_unchanged_managed_objects():
    """Flag 2: SchematicStateActions.Plan (C#) returns no-op for an equal managed spec, update otherwise;
    schematic_state.plan_observe must agree (it said update for both)."""
    from etch_for_altium.library_state import content_hash
    from etch_for_altium.schematic_state import BUNDLE_SCHEMA, plan_observe

    def bundle(text):
        doc = {"schema": BUNDLE_SCHEMA, "version": "1.0.0", "sheet_name": "s", "native_sha256": "aa" * 32,
               "loss_report": {"losses": []}, "coordinate_system": {"unit": "nm"}, "resources": [
            {"address": "schematic/s/net-label/l1", "name": "l1", "kind": "net-label", "ownership": "managed",
             "spec": {"kind": "net-label", "text": text, "location": {"x": 1, "y": 2}}}]}
        return {**doc, "content_hash": content_hash(doc)}

    same = plan_observe(bundle("VBUS"), bundle("VBUS"))
    assert [row["action"] for row in same["operations"]] == ["no-op"] and same["summary"]["change_count"] == 0
    assert same["operations"][0]["reason"] == "desired matches observed"
    changed = plan_observe(bundle("VCC"), bundle("VBUS"))
    assert [row["action"] for row in changed["operations"]] == ["update"] and changed["summary"]["change_count"] == 1


def test_routed_apply_record_survives_a_live_receipt_with_timing_floats():
    """SCHIR-LIVE bug 1: the live design.state.apply result carries native_result.operations[].elapsed_ms (a
    non-integral float); sealing it into the last-applied record raised 'canonical ... non-integral JSON numbers'
    after the sheet had already been written. The record keeps only the stable receipt fields."""
    live = {"status": "applied", "plan_hash": "sha256:" + "e" * 64, "converged": True, "authority": "native",
            "native_result": {"status": "applied", "change_set_id": "schir-1", "plan_hash": "c" * 64,
                              "backup_root": r"C:\w\.etch-change-sets\1", "authority": "managed",
                              "operations": [{"operation": "op-1", "action": "schematic.apply", "status": "applied",
                                              "elapsed_ms": 2508.081, "result": {"seconds": 0.5}}]}}

    def call(action, params):
        return {"plan_hash": "sha256:" + "f" * 64} if action == "design.state.plan" else {"result": live}

    sheets = [observed(), observed(("net-label", "LBL1", {"text": "VBUS"}), sha="bb" * 32)]
    reply = ir.apply_via_plan(call, {"path": SHEET, "operations": [LABEL]}, observe=lambda path: sheets.pop(0))
    receipt = reply["applied"]["receipt"]
    assert receipt == {"status": "applied", "plan_hash": "sha256:" + "e" * 64, "converged": True,
                       "change_set_id": "schir-1", "native_plan_hash": "c" * 64,
                       "backup_root": r"C:\w\.etch-change-sets\1",
                       "operations": [{"operation": "op-1", "action": "schematic.apply", "status": "applied"}]}
    assert reply["result"] is live                      # the caller still sees the full engine reply


def _drifted_label():
    """A last-applied VBUS label that was hand-edited to HAND-EDIT natively."""
    desired = ir.desired_from_operations(SHEET, [LABEL])
    last = applied(desired, observed(("net-label", "LBL1", {"text": "VBUS"})))
    return last, observed(("net-label", "LBL1", {"text": "HAND-EDIT"}), sha="bb" * 32)


def test_routed_apply_blocks_loudly_on_a_drift_conflict_without_writes():
    """SCHIR-LIVE bug 2: a conflict with no other change returned status 'no-op' (rc 0); it must fail like a
    conflict next to writes does, naming the address, and call nothing."""
    last, edited = _drifted_label()
    calls = []
    with pytest.raises(ValueError, match="SCHEMATIC_DRIFT_CONFLICT.*net-label/lbl1"):
        ir.apply_via_plan(lambda action, params: calls.append(action), {"path": SHEET, "operations": [LABEL]},
                          observe=lambda path: edited, last_applied=last)
    assert calls == []


def test_routed_apply_adopt_rewrites_the_record_without_writing():
    """SCHIR-LIVE bug 3: on_drift=adopt returned no-op but kept the old record, so the next block run conflicted
    again. Adopting rewrites the last-applied record from the observed sheet; the sheet is not written."""
    last, edited = _drifted_label()
    calls = []
    reply = ir.apply_via_plan(lambda action, params: calls.append(action), {"path": SHEET, "operations": [LABEL]},
                              observe=lambda path: edited, last_applied=last, on_drift="adopt")
    assert calls == [] and reply["status"] == "adopted"
    again = ir.plan(ir.desired_from_operations(SHEET, [LABEL], reply["applied"]), edited, reply["applied"])
    assert again["blockers"] == [] and again["summary"]["change_count"] == 0


def test_cli_pull_scope_schematic_with_select_or_only_keeps_the_sparse_pull_error_order(tmp_path, monkeypatch, capsys):
    """--scope schematic + --select/--only: the sparse-pull checks run first (SELECT_UNSUPPORTED / ARGUMENT_INVALID as
    without --scope), then the schematic scope check; one error code per case and no bridge call."""
    import json
    from etch_for_altium import etch_cli

    class _NoBridge:
        calls: list = []

    monkeypatch.setattr(etch_cli, "_bridge", lambda args: _NoBridge())
    sheet = tmp_path / "A.SchDoc"; sheet.write_bytes(b"x")
    lib = tmp_path / "L.PcbLib"; lib.write_bytes(b"x")
    pcb = tmp_path / "B.PcbDoc"; pcb.write_bytes(b"x")
    cases = [
        (["pull", str(sheet), "--scope", "schematic", "--select", "U1"], "SELECT_UNSUPPORTED"),
        (["pull", str(sheet), "--scope", "schematic", "--only", "p.json"], "ARGUMENT_INVALID"),
        (["pull", "C:\\W\\B.SchDoc", "--bundle", "C:\\W\\o.json", "--scope", "schematic", "--select", "x"], "SELECT_UNSUPPORTED"),
        (["pull", "C:\\W\\B.SchDoc", "--bundle", "C:\\W\\o.json", "--scope", "schematic", "--only", "p.json"], "SELECT_UNSUPPORTED"),
        (["pull", "C:\\W\\B.PcbDoc", "--bundle", "C:\\W\\o.json", "--scope", "schematic", "--select", "x"], "ARGUMENT_INVALID"),
        (["pull", str(lib), "--scope", "schematic", "--select", "x"], "ARGUMENT_INVALID"),
        # both checks would refuse these: the sparse-pull code wins (main's order)
        (["pull", str(pcb), "--scope", "schematic", "--select", "x"], "SELECT_UNSUPPORTED"),
        (["pull", "C:\\W\\L.PcbLib", "--bundle", "C:\\W\\o.json", "--scope", "schematic", "--select", "x"], "SELECT_UNSUPPORTED"),
    ]
    for argv, code in cases:
        rc = etch_cli._main(argv)
        err = capsys.readouterr().err
        assert rc and json.loads(err)["error"]["code"] == code, (argv, err[:200])
    assert _NoBridge.calls == []
