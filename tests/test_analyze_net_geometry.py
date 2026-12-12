"""REANALYZE1: a write leaves every primitive it does not own unchanged. IPCB_Board.AnalyzeNet re-fits track/arc joints
across a whole net and splits tracks at T-junctions, so PcbConnectionLines reads the analysed nets' copper before it and
restores it after. The pairing is the pure AnalyzeNetGeometryCore, checked here on values through ProviderDataCli; the
plugin wiring is checked on source."""
from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path

import pytest

from test_copper_inspect import CLI

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin"


def match(tmp_path: Path, before: list, after: list, **extra) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "geometry.json"
    path.write_text(json.dumps({"before": before, "after": after, **extra}), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "analyze-net-geometry", "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def track(x1, y1, x2, y2, width=10, net="LED_G", layer="Top"):
    return {"kind": "track", "group": f"track|{net}|{layer}", "state": [x1, y1, x2, y2, width]}


def arc(start, end, net="+3V3"):
    return {"kind": "arc", "group": f"arc|{net}|Top", "state": [100, 100, 50, 10, start, end]}


def test_unchanged_copper_needs_nothing(tmp_path):
    rows = [track(0, 0, 100, 0), track(100, 0, 100, 100), arc(134.418, 314.421)]
    assert match(tmp_path, rows, list(reversed(rows))) == {"restore": [], "remove": [], "recreate": [], "unchanged": True, "copper_checked": 3,
                                                           "restored": 0, "removed_added": 0, "recreated": 0, "unrestored": [], "warning": None}


def test_refitted_track_end_and_arc_angles_pair_with_their_old_state(tmp_path):
    # DRAGPROBE2 case A (track end moved ~142 nm) and case C (arc angles 134.418 -> 134.420, 314.421 -> 314.420).
    before = [track(0, 0, 28585361, 7085360), arc(134.418, 314.421), track(5, 5, 9, 9)]
    after = [track(5, 5, 9, 9), arc(134.420, 314.420), track(0, 0, 28585218, 7085218)]
    out = match(tmp_path, before, after)
    assert sorted(map(tuple, out["restore"])) == [(1, 1), (2, 0)]
    assert out["remove"] == [] and out["recreate"] == [] and not out["unchanged"]


def test_split_track_keeps_the_closer_piece_and_removes_the_added_one(tmp_path):
    # F62: AnalyzeNet splits a track at a T-junction: (0,0)-(100,0) becomes (0,0)-(30,0) + (30,0)-(100,0).
    out = match(tmp_path, [track(0, 0, 100, 0)], [track(0, 0, 30, 0), track(30, 0, 100, 0)])
    assert out["restore"] == [[1, 0]] and out["remove"] == [0] and out["recreate"] == []


def test_reversed_track_pairs_at_zero_cost_and_groups_never_mix(tmp_path):
    out = match(tmp_path, [track(0, 0, 100, 0)], [track(100, 0, 0, 0)])
    assert out["restore"] == [[0, 0]]   # same segment, other direction: restored to the stored direction
    out = match(tmp_path, [track(0, 0, 100, 0, net="A")], [track(0, 0, 101, 0, net="B")])
    assert out["restore"] == [] and out["remove"] == [0] and out["recreate"] == [0]


def test_removed_copper_is_recreated(tmp_path):
    out = match(tmp_path, [track(0, 0, 30, 0), track(30, 0, 100, 0)], [track(0, 0, 30, 0)])
    assert out["restore"] == [] and out["remove"] == [] and out["recreate"] == [1]


def via(x, y, net="GND"):
    return {"kind": "via", "group": f"via|{net}|MultiLayer", "state": [x, y, 24, 12]}


def test_removed_via_is_reported_by_net_and_location_with_a_warning(tmp_path):
    # REANALYZE1B ruling: vias AnalyzeNet removed are reported, not re-created, and never ok-silent.
    out = match(tmp_path, [via(1000, 2000), track(0, 0, 30, 0)], [])
    assert out["recreate"] == [0, 1]
    assert out["unrestored"] == [{"kind": "via", "net": "GND", "layer": "MultiLayer", "x": 1000, "y": 2000, "reason": "via_removed"}]
    assert out["recreated"] == 1 and out["warning"] == "REANALYZE_COPPER_NOT_RESTORED"


def test_split_track_keeps_the_original_object_by_unique_id(tmp_path):
    # Review M2: Altium shortens the original (id A) and adds the tail (id B): A is restored, B removed, never the reverse.
    original = {**track(0, 0, 100, 0), "id": "A"}
    out = match(tmp_path, [original], [{**track(0, 0, 10, 0), "id": "A"}, {**track(10, 0, 100, 0), "id": "B"}])
    assert out["restore"] == [[0, 0]] and out["remove"] == [1] and out["recreate"] == []
    assert (out["restored"], out["removed_added"], out["warning"]) == (1, 1, None)
    # Without ids the geometry fallback keeps the closer piece (the tail here).
    out = match(tmp_path, [track(0, 0, 100, 0)], [track(0, 0, 10, 0), track(10, 0, 100, 0)])
    assert out["restore"] == [[1, 0]] and out["remove"] == [0]


def test_duplicate_or_cross_group_ids_fall_back_to_geometry(tmp_path):
    before = [{**track(0, 0, 100, 0), "id": "D"}, {**track(0, 50, 100, 50), "id": "D"}]
    after = [{**track(0, 50, 100, 50), "id": "D"}, {**track(0, 0, 100, 1), "id": "D"}]
    out = match(tmp_path, before, after)
    assert out["restore"] == [[1, 0]] and out["remove"] == [] and out["recreate"] == []
    out = match(tmp_path, [{**track(0, 0, 100, 0, net="A"), "id": "X"}], [{**track(0, 0, 100, 0, net="B"), "id": "X"}])
    assert out["remove"] == [0] and out["recreate"] == [0]


def test_a_failed_recreate_is_unrestored_not_counted(tmp_path):
    out = match(tmp_path, [track(0, 0, 30, 0), track(30, 0, 100, 0)], [track(0, 0, 30, 0)], recreate_failed=[1])
    assert out["recreated"] == 0 and out["warning"] == "REANALYZE_COPPER_NOT_RESTORED"
    assert out["unrestored"] == [{"kind": "track", "net": "LED_G", "layer": "Top", "x": 30, "y": 0, "reason": "recreate_failed"}]


def test_counts_are_verified_against_the_re_read(tmp_path):
    # Review M3: Altium re-normalises a restored arc (final still differs) and an added piece survives the removal.
    before = [arc(134.418, 314.421), track(0, 0, 100, 0)]
    after = [arc(134.420, 314.420), track(0, 0, 30, 0), track(30, 0, 100, 0)]
    out = match(tmp_path, before, after, final=[arc(134.419, 314.420), track(0, 0, 100, 0), track(0, 0, 30, 0)])
    assert out["restore"] == [[0, 0], [2, 1]] and out["remove"] == [1]
    assert (out["restored"], out["removed_added"]) == (1, 0)
    assert [u["reason"] for u in out["unrestored"]] == ["not_verified", "extra_piece"]
    assert out["warning"] == "REANALYZE_COPPER_NOT_RESTORED"
    # The same plan with a final that equals the snapshot verifies everything.
    out = match(tmp_path, before, after, final=list(reversed(before)))
    assert (out["restored"], out["removed_added"], out["unrestored"], out["warning"]) == (2, 1, [], None)


def _source(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def test_every_write_analyze_net_runs_inside_the_geometry_guard():
    lines = _source("PcbConnectionLines.cs")
    assert lines.count("board.AnalyzeNet(") == 1
    guard = lines[lines.index("private static void AnalyzeKeepingGeometry("):]
    assert guard.index("Copper(board, nets)") < guard.index("board.AnalyzeNet(") < guard.index("AnalyzeNetGeometryCore.Match(") < guard.index("AnalyzeNetGeometryCore.Report(")
    assert lines.count("AnalyzeKeepingGeometry(board, nets, geometry);") == 3   # ReanalyzeNetsOf, ReanalyzeNetsNamed, ReanalyzeAllNets
    # REANALYZE1B: no caller outside PcbConnectionLines, pcb.maintenance.run reanalyze-nets included.
    callers = sorted(p.name for p in PLUGIN.glob("*.cs") if re.search(r"\.AnalyzeNet\(", p.read_text(encoding="utf-8")))
    assert callers == ["PcbConnectionLines.cs"]
    # REANALYZE1D M5: the warning comes from the shared Report step (CLI and plugin), never decided locally.
    assert 'entry["warning"] = outcome.Warning;' in lines and "Recreatable(" not in guard[:guard.index("private static bool Recreate(")].replace("AnalyzeNetGeometryCore.Recreatable(old.Row)", "")
    # REANALYZE1D H1: geometry is required on every entry point.
    assert "List<JsonObject>? geometry" not in lines
    # REANALYZE1D M1/M4: a removed object is never read again; recreate sets layer/geometry/net before AddPCBObject.
    recreate = lines[lines.index("private static bool Recreate("):]
    assert "Internal_GetState_Layer" not in recreate
    assert recreate.index("SetState_Layer(old.Layer)") < recreate.index("SetState_Net(old.Net)") < recreate.index("board.AddPCBObject(value)") < recreate.index("SetState_UnionIndex(old.Union)")


GUARDED_WRITERS = ["ConnectivityActions.cs", "PcbConvertActions.cs", "PcbPrimitiveActions.cs", "PcbTopologyActions.cs", "RoomActions.cs", "LibraryUpdateActions.cs"]


@pytest.mark.parametrize("name", GUARDED_WRITERS)
def test_every_guarded_writer_reports_geometry_and_warning(name):
    # Review H1: each writer passes a list to the guard and puts it into its reply (no silent loss).
    source = _source(name)
    calls = re.findall(r"PcbConnectionLines\.(?:ValidateNetsForSave|ReanalyzeNets\w*)\(([^;]*)\);", source)
    assert calls and all(call.rstrip(")").endswith("reanalyzeGeometry") for call in calls), calls
    assert "reanalyze_geometry = PcbConnectionLines.GeometryJson(reanalyzeGeometry)," in source
    assert "warnings = PcbConnectionLines.Warnings(reanalyzeGeometry)," in source


def test_reanalyze_nets_maintenance_runs_inside_the_guard_and_reports_it():
    source = _source("PcbAdvancedActions.cs")
    body = source[source.index('else if (operation == "reanalyze-nets")'):source.index('else if (operation == "reset-error-markers")')]
    assert "PcbConnectionLines.ReanalyzeAllNets(board, reanalyzeGeometry);" in body and "AnalyzeNet(" not in body
    assert "reanalyze_geometry = reanalyzeGeometry is null ? null : PcbConnectionLines.GeometryJson(reanalyzeGeometry)" in source
    assert "warnings = reanalyzeGeometry is null ? [] : PcbConnectionLines.Warnings(reanalyzeGeometry)," in source


def test_design_pcb_apply_reports_the_geometry_restore():
    source = _source("DesignPcbStateActions.cs")
    assert "ReanalyzeNetsOf(board, movedComponentKeys, reanalyzeGeometry)" in source
    assert source.count("reanalyze_geometry") == 2
    assert source.count("PcbConnectionLines.Warnings(reanalyzeGeometry)") == 2   # receipt + reply
