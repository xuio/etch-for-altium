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


def match(tmp_path: Path, before: list, after: list) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "geometry.json"
    path.write_text(json.dumps({"before": before, "after": after}), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "analyze-net-geometry", "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def track(x1, y1, x2, y2, width=10, net="LED_G", layer="Top"):
    return {"kind": "track", "group": f"track|{net}|{layer}", "state": [x1, y1, x2, y2, width]}


def arc(start, end, net="+3V3"):
    return {"kind": "arc", "group": f"arc|{net}|Top", "state": [100, 100, 50, 10, start, end]}


def test_unchanged_copper_needs_nothing(tmp_path):
    rows = [track(0, 0, 100, 0), track(100, 0, 100, 100), arc(134.418, 314.421)]
    assert match(tmp_path, rows, list(reversed(rows))) == {"restore": [], "remove": [], "recreate": [], "unchanged": True}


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


def _source(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def test_every_write_analyze_net_runs_inside_the_geometry_guard():
    lines = _source("PcbConnectionLines.cs")
    assert lines.count("board.AnalyzeNet(") == 1
    guard = lines[lines.index("private static void AnalyzeKeepingGeometry("):]
    assert guard.index("Copper(board, nets)") < guard.index("board.AnalyzeNet(") < guard.index("AnalyzeNetGeometryCore.Match(")
    assert lines.count("AnalyzeKeepingGeometry(board, nets, geometry);") == 2   # ReanalyzeNetsOf + ReanalyzeNetsNamed
    # Outside PcbConnectionLines only the explicit maintenance operation (pcb.maintenance.run reanalyze-nets) calls it.
    callers = sorted(p.name for p in PLUGIN.glob("*.cs") if re.search(r"\.AnalyzeNet\(", p.read_text(encoding="utf-8")))
    assert callers == ["PcbAdvancedActions.cs", "PcbConnectionLines.cs"]


def test_design_pcb_apply_reports_the_geometry_restore():
    source = _source("DesignPcbStateActions.cs")
    assert "ReanalyzeNetsOf(board, movedComponentKeys, reanalyzeGeometry)" in source
    assert source.count("reanalyze_geometry") == 2
