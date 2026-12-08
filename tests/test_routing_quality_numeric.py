"""Numeric checks of the routing quality geometry (PcbRoutingQualityActions.cs). The pure geometry block of the host
source (Seg/Spot records, Track, Arc, DistanceTo, ManhattanTree, Measure, Couple) is compiled into a small console
program and run on hand-made nets; it has no Altium dependency. Skipped when no dotnet SDK is installed."""
from __future__ import annotations

import json
import shutil
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "native/managed-plugin/src/Etch.Plugin/PcbRoutingQualityActions.cs"

MAIN = r"""
static partial class Q {
  const double M = 1e6;
  static List<Spot> P(params (double X, double Y)[] at) => at.Select(a => new Spot(a.X * M, a.Y * M, 0.3 * M, "Top")).ToList();
  static Seg T(double x1, double y1, double x2, double y2, double w = 0.2) => Track("A", "Top", x1 * M, y1 * M, x2 * M, y2 * M, w * M);
  static void Emit(string name, NetQuality q) => Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { name, q.Tracks, q.Arcs, length = q.Length / M,
      manhattan = q.Manhattan / M, q.Corners, q.Corners90, q.Acute, q.Stubs, q.Neckdowns }));
  static void Main() {
    var none = new List<Spot>();
    Emit("zero-length", Measure(new List<Seg> { T(0, 0, 5, 0), T(5, 0, 5, 0), T(5, 0, 10, 0) }, none, P((0, 0), (10, 0)), null));
    Emit("tee", Measure(new List<Seg> { T(0, 0, 5, 0), T(5, 0, 10, 0), T(5, 0, 5, 5) }, none, P((0, 0), (10, 0), (5, 5)), null));
    Emit("bend45", Measure(new List<Seg> { T(0, 0, 5, 0), T(5, 0, 10, 5) }, none, P((0, 0), (10, 5)), null));
    Emit("split", Measure(new List<Seg> { T(0, 0, 5, 0), T(5, 0, 10, 0) }, none, P((0, 0), (10, 0)), null));
    Emit("l90", Measure(new List<Seg> { T(0, 0, 10, 0), T(10, 0, 10, 10) }, none, P((0, 0), (10, 10)), ManhattanTree(new[] { (0.0, 0.0), (10 * M, 10 * M) })));
    Emit("acute-stub-neck", Measure(new List<Seg> { T(0, 0, 10, 0), T(10, 0, 2, 3, 0.3) }, none, P((0, 0)), null));
    var arc = Arc("A", "Top", 10 * M, 5 * M, 5 * M, 270, 360, 0.2 * M);
    Emit("tangent-arc", Measure(new List<Seg> { T(0, 0, 10, 0), arc, T(15, 5, 15, 9) }, none, P((0, 0), (15, 9)), null));
    Emit("via-end", Measure(new List<Seg> { T(0, 0, 5, 0) }, new List<Spot> { new(5 * M, 0, 0.3 * M, null) }, P((0, 0)), null));
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { name = "mst", a = ManhattanTree(new[] { (0.0, 0.0), (10 * M, 0.0), (10 * M, 10 * M) }) / M,
        b = ManhattanTree(new[] { (0.0, 0.0), (3 * M, 4 * M) }) / M, single = ManhattanTree(new[] { (0.0, 0.0) }) }));
    var c = Couple(new List<Seg> { Track("P", "Top", 0, 0, 10 * M, 0, 0.2 * M) }, new List<Seg> { Track("N", "Top", 1 * M, 0.35 * M, 10 * M, 0.35 * M, 0.2 * M) });
    var ca = Couple(new List<Seg> { Arc("P", "Top", 0, 0, 5 * M, 0, 90, 0.2 * M) }, new List<Seg> { Arc("N", "Top", 0, 0, 5.35 * M, 0, 90, 0.2 * M) });
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { name = "pair", lp = c.LengthP / M, ln = c.LengthN / M, coupled = c.Coupled / M,
        gap = c.GapMin / M, arc_coupled = ca.Coupled / M, arc_gap = ca.GapMin / M }));
  }
}
"""


@pytest.fixture(scope="module")
def results(tmp_path_factory):
    if shutil.which("dotnet") is None:
        pytest.skip("no dotnet SDK")
    text = SOURCE.read_text(encoding="utf-8")
    block = text[text.index("    const double JoinToleranceNm"):text.index("    internal static object Quality(")]
    work = tmp_path_factory.mktemp("quality-geometry")
    (work / "Program.cs").write_text("using System; using System.Linq; using System.Collections.Generic;\nstatic partial class Q {\n"
                                     + block + "}\n" + MAIN, encoding="utf-8")
    (work / "q.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework>'
                                   '<Nullable>enable</Nullable><RollForward>Major</RollForward><InvariantGlobalization>true</InvariantGlobalization>'
                                   '</PropertyGroup></Project>', encoding="utf-8")
    run = subprocess.run(["dotnet", "run", "-v", "q", "--project", str(work)], capture_output=True, text=True, timeout=600)
    assert run.returncode == 0, run.stdout[-2000:] + run.stderr[-2000:]
    return {row["name"]: row for row in (json.loads(line) for line in run.stdout.splitlines() if line.startswith("{"))}


def test_a_zero_length_track_in_a_straight_run_is_no_corner(results):
    r = results["zero-length"]
    assert (r["Tracks"], r["Corners"], r["Stubs"]) == (3, 0, 0) and r["length"] == pytest.approx(10)


def test_a_tee_junction_is_two_90_degree_corners(results):
    r = results["tee"]
    assert (r["Corners"], r["Corners90"], r["Acute"], r["Stubs"]) == (2, 2, 0, 0)


def test_bends_splits_and_l_paths(results):
    assert (results["bend45"]["Corners"], results["bend45"]["Corners90"], results["bend45"]["Acute"]) == (1, 0, 0)
    assert results["split"]["Corners"] == 0 and results["split"]["Stubs"] == 0
    l90 = results["l90"]
    assert (l90["Corners"], l90["Corners90"], l90["length"], l90["manhattan"]) == (1, 1, 20, 20)


def test_acute_corner_stub_and_neckdown(results):
    r = results["acute-stub-neck"]
    assert (r["Corners"], r["Acute"], r["Stubs"], r["Neckdowns"]) == (1, 1, 1, 1)


def test_a_tangent_arc_join_is_no_corner_and_a_via_ends_a_track(results):
    r = results["tangent-arc"]
    assert (r["Arcs"], r["Corners"], r["Stubs"]) == (1, 0, 0) and r["length"] == pytest.approx(10 + 7.854 + 4, abs=1e-3)
    assert results["via-end"]["Stubs"] == 0


def test_manhattan_spanning_tree(results):
    r = results["mst"]
    assert (r["a"], r["b"], r["single"]) == (20, 7, None)


def test_pair_skew_coupling_and_gaps(results):
    r = results["pair"]
    assert (r["lp"], r["ln"], r["coupled"]) == (10, 9, 9)
    assert r["gap"] == pytest.approx(0.15) and r["arc_gap"] == pytest.approx(0.15)
    assert r["arc_coupled"] == pytest.approx(7.854, abs=1e-3)
