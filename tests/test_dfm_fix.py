"""Opt-in DFM copper fixes (pcb.dfm_fix.plan / pcb.dfm_fix.apply). The planning and safety rules (DfmFixCore) are
checked on synthetic boards through ProviderDataCli `dfm-fix`; the Altium-bound wiring gets static checks here and a
live check on a demo copy."""
from __future__ import annotations

import copy
import json
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def run(tmp_path: Path, **document) -> dict:
    cli = ensure_cli()
    path = tmp_path / "dfm-fix-input.json"
    path.write_text(json.dumps(document), encoding="utf-8")
    result = subprocess.run(["dotnet", str(cli), "dfm-fix", "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def circle(id_, net, x, y, r, layers=("Top Layer", "Bottom Layer")):
    return {"id": id_, "net": net, "layers": list(layers), "shape": "circle", "x": x, "y": y, "r": r}


def capsule(id_, net, layer, x1, y1, x2, y2, width):
    return {"id": id_, "net": net, "layers": [layer], "shape": "capsule", "x1": x1, "y1": y1, "x2": x2, "y2": y2, "width": width}


def track(id_, net, x1, y1, x2, y2, width=200_000, layer="Top Layer", min_angle=90.0, **extra):
    return {"id": id_, "net": net, "layer": layer, "x1": x1, "y1": y1, "x2": x2, "y2": y2, "width": width,
            "min_angle": min_angle, "angle_rule": "DFM_AcuteAngle", **extra}


def via(id_, net, x, y, diameter=400_000, hole=300_000, **extra):
    return {"id": id_, "net": net, "x": x, "y": y, "diameter": diameter, "hole": hole, "layers": ["Top Layer", "Bottom Layer"],
            "simple_stack": True, "locked": False, "min_ring": 100_000, "ring_rule": "DFM_AnnularRing", **extra}


def board() -> dict:
    tracks = [
        track("T1", "A", 0, 3_000_000, 1_000_000, 3_000_000),
        track("T2", "A", 0, 3_000_000, 1_000_000, 3_300_000),   # ~16.7 deg corner with T1
        track("TB", "B", 1_000_000, 400_000, 1_500_000, 400_000, width=100_000),
    ]
    vias = [via("V1", "A", 0, 0), via("V2", "A", 1_000_000, 0)]
    copper = [circle(v["id"], v["net"], v["x"], v["y"], v["diameter"] / 2) for v in vias]
    copper += [capsule(t["id"], t["net"], t["layer"], t["x1"], t["y1"], t["x2"], t["y2"], t["width"]) for t in tracks]
    pads = [{"id": "P1", "designator": "J1", "pin": "1", "net": "A", "size_min": 1_000_000, "hole": 900_000, "min_ring": 100_000, "ring_rule": "DFM_AnnularRing"}]
    return {"vias": vias, "tracks": tracks, "pads": pads, "copper": copper,
            "clearances": {"V2|TB": 150_000}, "max_gap": 150_000}


def test_plan_lists_safe_fixes_and_refuses_the_unsafe_one(tmp_path: Path) -> None:
    plan = run(tmp_path, op="plan", snapshot=board())
    assert plan["schema"] == "org.etch.pcb-dfm-fix-plan"
    fixes = {fix["id"]: fix for fix in plan["fixes"]}
    assert set(fixes) == {"via:V1", "corner:T1+T2"}
    ring = fixes["via:V1"]
    assert ring["rule"] == "minimum-annular-ring" and ring["before"]["annular_ring_nm"] == 50_000
    assert ring["after"] == {"diameter_nm": 500_000, "annular_ring_nm": 100_000}
    assert ring["why_safe"]["checked"] and ring["object"]["at_nm"] == [0, 0]
    corner = fixes["corner:T1+T2"]
    assert corner["rule"] == "acute-angle" and corner["before"]["angle_deg"] < 90
    assert all(angle >= 90 for angle in corner["after"]["corner_angles_deg"])
    add = corner["after"]["add_track"]
    assert add["layer"] == "Top Layer" and add["net"] == "A" and add["width_nm"] == 200_000
    moved = {row["id"]: row for row in corner["after"]["tracks"]}
    assert moved["T1"]["start_nm"] == add["start_nm"] and moved["T2"]["start_nm"] == add["end_nm"]
    # Unsafe: growing V2 to 0.5 mm leaves 0.1 mm to net B where the pair rule needs 0.15 mm.
    refused = {row["id"]: row for row in plan["refused"]}
    assert refused["via:V2"]["reason"] == "would_violate_clearance"
    assert refused["via:V2"]["detail"] == {"obstacle": "TB", "obstacle_net": "B", "planned_gap_nm": 100_000, "required_gap_nm": 150_000}
    assert [row["id"] for row in plan["reported"]] == ["pad:P1"]
    assert plan["counts"] == {"fixes": 2, "refused": 1, "reported": 1}


def test_plan_is_deterministic(tmp_path: Path) -> None:
    first = run(tmp_path, op="plan", snapshot=board())
    again = run(tmp_path, op="plan", snapshot=board())
    assert first == again and len(first["plan_sha256"]) == 64


def test_second_plan_is_empty_after_apply(tmp_path: Path) -> None:
    snapshot = board()
    plan = run(tmp_path, op="plan", snapshot=snapshot)
    after = run(tmp_path, op="simulate", snapshot=snapshot, fixes=[fix["id"] for fix in plan["fixes"]])
    second = run(tmp_path, op="plan", snapshot=after)
    assert second["fixes"] == []
    # Nothing new: only the refused V2 finding and the reported pad remain.
    assert [row["id"] for row in second["refused"]] == ["via:V2"]
    assert [row["id"] for row in second["reported"]] == ["pad:P1"]


def test_no_fix_without_the_opt_in_flag(tmp_path: Path) -> None:
    snapshot = board()
    plan = run(tmp_path, op="plan", snapshot=snapshot)
    sha = plan["plan_sha256"]
    for flag in (None, False):
        gate = run(tmp_path, op="gate", snapshot=snapshot, allow_copper_changes=flag, expected_plan_sha256=sha)
        assert gate["status"] == 400 and gate["code"] == "DFM_FIX_OPT_IN_REQUIRED" and gate["selected"] == []
    assert run(tmp_path, op="gate", snapshot=snapshot, allow_copper_changes=True)["code"] == "DFM_FIX_PLAN_SHA_REQUIRED"
    assert run(tmp_path, op="gate", snapshot=snapshot, allow_copper_changes=True, expected_plan_sha256="0" * 64)["code"] == "DFM_FIX_PLAN_STALE"
    ok = run(tmp_path, op="gate", snapshot=snapshot, allow_copper_changes=True, expected_plan_sha256="sha256:" + sha.upper())
    assert ok["status"] == 200 and ok["code"] is None and ok["selected"] == ["via:V1", "corner:T1+T2"]
    one = run(tmp_path, op="gate", snapshot=snapshot, allow_copper_changes=True, expected_plan_sha256=sha, fixes=["corner:T1+T2"])
    assert one["selected"] == ["corner:T1+T2"]
    # A refused finding cannot be forced through the selection.
    assert run(tmp_path, op="gate", snapshot=snapshot, allow_copper_changes=True, expected_plan_sha256=sha, fixes=["via:V2"])["code"] == "DFM_FIX_UNKNOWN"


def test_plan_goes_stale_when_the_board_changes(tmp_path: Path) -> None:
    snapshot = board()
    sha = run(tmp_path, op="plan", snapshot=snapshot)["plan_sha256"]
    moved = copy.deepcopy(snapshot)
    moved["vias"][0]["x"] = 10_000
    moved["copper"][0]["x"] = 10_000
    gate = run(tmp_path, op="gate", snapshot=moved, allow_copper_changes=True, expected_plan_sha256=sha)
    assert gate["status"] == 409 and gate["code"] == "DFM_FIX_PLAN_STALE"


def test_miter_refused_when_the_chamfer_would_crowd_other_copper(tmp_path: Path) -> None:
    # 60 deg corner, 0.1 mm tracks; a net-B point on the bisector 0.16 mm from the corner keeps 0.03 mm to both
    # tracks (rule 0.025 mm) but the chamfer would come to 0.0234 mm.
    tracks = [track("A1", "A", 0, 0, 2_000_000, 0, width=100_000), track("A2", "A", 0, 0, 1_000_000, 1_732_051, width=100_000)]
    copper = [capsule(t["id"], t["net"], t["layer"], t["x1"], t["y1"], t["x2"], t["y2"], t["width"]) for t in tracks]
    copper.append(circle("OB", "B", 138_564, 80_000, 0, layers=("Top Layer",)))
    plan = run(tmp_path, op="plan", snapshot={"tracks": tracks, "copper": copper, "max_gap": 25_000})
    assert plan["fixes"] == []
    [row] = plan["refused"]
    assert row["reason"] == "would_violate_clearance" and row["detail"]["obstacle"] == "OB"
    # Same geometry with the obstacle on another layer: the fix is safe.
    copper[-1]["layers"] = ["Bottom Layer"]
    assert [fix["id"] for fix in run(tmp_path, op="plan", snapshot={"tracks": tracks, "copper": copper, "max_gap": 25_000})["fixes"]] == ["corner:A1+A2"]


def test_shared_or_locked_corners_and_oversized_vias_are_refused(tmp_path: Path) -> None:
    snapshot = board()
    third = track("T3", "A", 0, 3_000_000, -1_000_000, 3_000_000)
    shared = copy.deepcopy(snapshot)
    shared["tracks"].append(third)
    shared["copper"].append(capsule("T3", "A", "Top Layer", 0, 3_000_000, -1_000_000, 3_000_000, 200_000))
    reasons = {row["id"]: row["reason"] for row in run(tmp_path, op="plan", snapshot=shared)["refused"]}
    assert reasons["corner:T1+T2"] == "corner_shared"
    at_via = copy.deepcopy(snapshot)
    at_via["copper"].append(circle("VC", "A", 0, 3_000_000, 200_000))
    assert {row["id"]: row["reason"] for row in run(tmp_path, op="plan", snapshot=at_via)["refused"]}["corner:T1+T2"] == "corner_shared"
    locked = copy.deepcopy(snapshot)
    locked["tracks"][0]["locked"] = True
    locked["vias"][0]["max_diameter"] = 450_000
    reasons = {row["id"]: row["reason"] for row in run(tmp_path, op="plan", snapshot=locked)["refused"]}
    assert reasons["corner:T1+T2"] == "locked" and reasons["via:V1"] == "exceeds_via_style_maximum"
    complex_stack = copy.deepcopy(snapshot)
    complex_stack["vias"][0]["simple_stack"] = False
    assert {row["id"]: row["reason"] for row in run(tmp_path, op="plan", snapshot=complex_stack)["refused"]}["via:V1"] == "via_stack_not_simple"


def test_no_rule_no_finding(tmp_path: Path) -> None:
    snapshot = board()
    for row in snapshot["vias"] + snapshot["tracks"] + snapshot["pads"]:
        row.pop("min_ring", None)
        row.pop("min_angle", None)
    plan = run(tmp_path, op="plan", snapshot=snapshot)
    assert plan["counts"] == {"fixes": 0, "refused": 0, "reported": 0}


def test_native_apply_is_opt_in_hash_bound_and_rolls_back() -> None:
    source = (PLUGIN / "PcbDfmFixActions.cs").read_text(encoding="utf-8")
    apply = source[source.index("internal static object Apply("):source.index("static HashSet<string> Findings(")]
    # The opt-in refusal comes before the document is opened.
    assert apply.index('"DFM_FIX_OPT_IN_REQUIRED"') < apply.index("PcbTopologyActions.Open(client, parameters, true)")
    for pin in ("PcbTopologyActions.GuardHash(context.Path, inputSha)", "DfmFixCore.ApplyGate(allow,", "PcbTopologyActions.Backup(context.Path)",
                "GeometryDistanceActions.GatedActualCheck(context.Board, piece, other, clearance,", "PcbTopologyActions.SaveReopen(client, context)",
                '"DFM_FIX_READBACK_MISMATCH"', 'PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_DFM_FIX_ROLLED_BACK")'):
        assert pin in apply, pin
    # Native check before the save, readback after it.
    assert apply.index("GatedActualCheck") < apply.index("SaveReopen") < apply.index("DFM_FIX_READBACK_MISMATCH")
    plan = source[source.index("internal static object Plan("):source.index("internal static object Apply(")]
    assert "mutation" not in plan and "SaveReopen" not in plan and "Backup" not in plan
    # Poured and footprint copper are obstacles, never candidates.
    assert "GetState_InPolygon() || PCB.IPCB_PrimitiveHelper.GetState_Component(p) is not null" in source
    # Ring findings on pads: plated holes only (non-plated holes have no ring; Altium's DRC skips them).
    assert "pad.GetState_HoleSize() > 0 && pad.GetState_Plated() &&" in source


def test_catalogue_and_dispatch() -> None:
    catalogue = (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    assert 'new("pcb.dfm_fix.plan", "pcb", "available", false,' in catalogue
    assert 'new("pcb.dfm_fix.apply", "pcb", "available", true,' in catalogue
    dispatch = (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    assert '"pcb.dfm_fix.plan" => PcbDfmFixActions.Plan(client, parameters)' in dispatch
    assert '"pcb.dfm_fix.apply" => PcbDfmFixActions.Apply(client, parameters)' in dispatch
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert "PcbDfmFixActions.cs" in worker
