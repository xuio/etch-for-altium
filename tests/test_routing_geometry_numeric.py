"""Numeric checks of the routing helper geometry (RoutingGeometry.cs: free corridors and via sites). The file has no Altium
dependency; it is compiled whole into a small console program and run on hand-made copper. Skipped without a dotnet SDK."""
from __future__ import annotations

import json
import math
import shutil
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "native/managed-plugin/src/Etch.Plugin/RoutingGeometry.cs"

MAIN = r"""
static class Program {
  const double M = 1e6;
  static void Emit(string name, object value) => Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { name, value }));
  static object Bands(List<RoutingGeometry.Band> b) => b.Select(x => new[] { x.Lo / M, x.Hi / M, x.LoBy, x.HiBy }).ToArray();
  static List<(double, double, int)> Block(RoutingGeometry.Frame f, (RoutingGeometry.Piece P, double Reach)[] pieces) =>
    pieces.SelectMany((p, i) => RoutingGeometry.Blocked(f, p.P, p.Reach).Select(b => (b.Lo, b.Hi, i))).ToList();
  static void Main() {
    // Straight corridor 0..10 mm along x; a track at y=1 (x 2..8, width 0.2) and a via at (5,-1) d 0.6; track width 0.2, gap 0.2.
    var f = RoutingGeometry.Frame.Of(0, 0, 10 * M, 0);
    var reach = 0.1 * M + 0.2 * M;
    var basic = Block(f, new[] { (new RoutingGeometry.Piece(2 * M, 1 * M, 8 * M, 1 * M, 0.1 * M), reach), (new RoutingGeometry.Piece(5 * M, -1 * M, 5 * M, -1 * M, 0.3 * M), reach) });
    var bands = RoutingGeometry.FreeBands(basic, 2 * M);
    Emit("basic", Bands(bands));
    var mid = bands.Single(b => b.Lo < 0 && b.Hi > 0);
    var s = RoutingGeometry.Suggest(mid, 0.4 * M);
    Emit("suggest", new[] { s.Offset / M, s.Fits });
    // Diagonal corridor: a disc 1 mm left of the (0,0)-(10,10) line.
    var d = RoutingGeometry.Frame.Of(0, 0, 10 * M, 10 * M);
    double k = 1 / Math.Sqrt(2);
    var diag = RoutingGeometry.Blocked(d, new RoutingGeometry.Piece((5 - k) * M, (5 + k) * M, (5 - k) * M, (5 + k) * M, 0.1 * M), reach);
    Emit("diagonal", diag.Select(b => new[] { b.Lo / M, b.Hi / M }).ToArray());
    var (cx, cy) = d.ToXY(d.Length / 2, 1 * M);
    Emit("frame", new[] { cx / M, cy / M });
    // A disc beyond the end of the span never blocks; one 0.2 mm past the end blocks only offsets within reach of the end cap.
    Emit("beyond", RoutingGeometry.Blocked(f, new RoutingGeometry.Piece(12 * M, 0.5 * M, 12 * M, 0.5 * M, 0.1 * M), reach).Count);
    Emit("endcap", RoutingGeometry.Blocked(f, new RoutingGeometry.Piece(10.2 * M, 0, 10.2 * M, 0, 0.1 * M), reach).Select(b => new[] { b.Lo / M, b.Hi / M }).ToArray());
    // A polygon that covers the whole span between y 0.5 and 3: blocked from 0.5 - reach to 3 + reach (edges plus inside).
    var poly = new RoutingGeometry.Piece(0, 0, 0, 0, 0, new[] { -1 * M, 0.5 * M, 11 * M, 0.5 * M, 11 * M, 3 * M, -1 * M, 3 * M });
    Emit("polygon", Bands(RoutingGeometry.FreeBands(RoutingGeometry.Blocked(f, poly, reach).Select(b => (b.Lo, b.Hi, 0)), 5 * M)));
    // Pads: extent and reach of a rotated rectangle, oval as a capsule.
    var e = RoutingGeometry.Extent(1 * M, 0.5 * M, 90);
    var e45 = RoutingGeometry.Extent(1 * M, 1 * M, 45);
    Emit("extent", new[] { e.X / M, e.Y / M, e45.X / M, e45.Y / M });
    Emit("reach", new[] { RoutingGeometry.PadReach(1 * M, 0.5 * M, 90, false, 0) / M, RoutingGeometry.PadReach(1 * M, 0.5 * M, 90, false, 90) / M,
                          RoutingGeometry.PadReach(1 * M, 1 * M, 0, false, 45) / M, RoutingGeometry.PadReach(0.6 * M, 0.6 * M, 0, true, 30) / M });
    var oval = RoutingGeometry.Pad(0, 0, 1 * M, 0.4 * M, 90, true);
    Emit("oval", new[] { oval.Ax / M, oval.Ay / M, oval.Bx / M, oval.By / M, oval.Radius / M, RoutingGeometry.Distance(oval, 0, 1 * M, 0, 1 * M) / M });
    // Via sites next to a 1x1 mm pad at the origin: another net's via at (1.5, 0) (d 0.6, gap 0.2) blocks direction 0 (the via
    // would sit too close, and further out the escape track would cross it).
    var obstacles = new List<RoutingGeometry.Obstacle> { new(new(1.5 * M, 0, 1.5 * M, 0, 0.3 * M), 0.2 * M, 0.2 * M, -1) };
    var sites = RoutingGeometry.ViaSites(0, 0, dir => RoutingGeometry.PadReach(1 * M, 1 * M, 0, false, dir), new double[] { 0, 45, 90, 135, 180, 225, 270, 315 },
        0.3 * M, 0.1 * M, -1, 0, 0.05 * M, 2 * M, obstacles);
    Emit("sites", sites.Select(x => new[] { x.X / M, x.Y / M, x.Escape / M, x.Direction, x.Limit }).ToArray());
    // Mask: own pad opening (expansion 0.05) and another net's pad at (0, 1.5) r 0.2 with opening 0.05; via opening 0.05,
    // sliver 0.15: sites 0.3 and 0.35 from the edge would leave a sliver; 0.4 merges the openings (gap 0) and keeps clearance 0.1.
    var own = new RoutingGeometry.Piece(0, 0, 0, 0, 0, RoutingGeometry.Rectangle(0, 0, 1 * M, 1 * M, 0));
    var mask = new List<RoutingGeometry.Obstacle> { new(own, double.NegativeInfinity, -1, 0.05 * M), new(new(0, 1.5 * M, 0, 1.5 * M, 0.2 * M), 0.1 * M, -1, 0.05 * M) };
    var up = RoutingGeometry.ViaSites(0, 0, dir => RoutingGeometry.PadReach(1 * M, 1 * M, 0, false, dir), new double[] { 90 }, 0.3 * M, 0.1 * M, 0.05 * M, 0.15 * M, 0.05 * M, 2 * M, mask);
    Emit("mask", up.Select(x => new object[] { x.X / M, x.Y / M, x.Escape / M, x.MaskMerged }).ToArray());
    var tented = RoutingGeometry.ViaSites(0, 0, dir => RoutingGeometry.PadReach(1 * M, 1 * M, 0, false, dir), new double[] { 90 }, 0.3 * M, 0.1 * M, -1, 0.15 * M, 0.05 * M, 2 * M, mask);
    Emit("tented", tented.Select(x => new object[] { x.Y / M, x.MaskMerged }).ToArray());
    // Keepouts: V6 ids as in Altium (Top 1, Mechanical1 57, KeepOut 56, MultiLayer 74); a region across the line y=0 on Top.
    const int Top = 1, Mech1 = 57, KeepOutLayer = 56, Multi = 74;
    Emit("keepout_scope", new[] {
      RoutingGeometry.Keepout(true, Top, KeepOutLayer, Multi, true).ToString(), RoutingGeometry.Keepout(true, Mech1, KeepOutLayer, Multi, false).ToString(),
      RoutingGeometry.Keepout(false, KeepOutLayer, KeepOutLayer, Multi, false).ToString(), RoutingGeometry.Keepout(true, Multi, KeepOutLayer, Multi, true).ToString(),
      RoutingGeometry.Keepout(false, Top, KeepOutLayer, Multi, true).ToString() });
    var region = new RoutingGeometry.Piece(0, 0, 0, 0, 0, RoutingGeometry.Rectangle(5 * M, -0.5 * M, 1 * M, 1 * M, 0));
    List<RoutingGeometry.Band> TopBands(int layerId, bool copper) =>
      RoutingGeometry.FreeBands(RoutingGeometry.Keepout(true, layerId, KeepOutLayer, Multi, copper) == RoutingGeometry.KeepoutScope.None
        ? new List<(double, double, int)>() : RoutingGeometry.Blocked(f, region, reach).Select(b => (b.Lo, b.Hi, 0)).ToList(), 2 * M);
    Emit("keepout_top", Bands(TopBands(Top, true)));
    Emit("keepout_mech", Bands(TopBands(Mech1, false)));
    // Obstacle rows (pcb.routing.context include obstacles) and a keepout on an internal plane (V6 InternalPlane1 = 39: copper).
    const int Plane1 = 39;
    var planeScope = RoutingGeometry.Keepout(true, Plane1, KeepOutLayer, Multi, true);
    Emit("keepout_rows", new[] {
      RoutingGeometry.KeepoutRow("region", RoutingGeometry.Keepout(true, Top, KeepOutLayer, Multi, true), "Top Layer"),
      RoutingGeometry.KeepoutRow("track", RoutingGeometry.Keepout(false, KeepOutLayer, KeepOutLayer, Multi, false), "Keep-Out Layer"),
      RoutingGeometry.KeepoutRow("fill", planeScope, "Internal Plane 1") }.Select(r => new[] { r.Kind, r.Layer }).ToArray());
    Emit("beyond_window", Bands(RoutingGeometry.FreeBands(new[] { (3.0 * M, 4.0 * M, 0) }, 2 * M)));
  }
}
"""


@pytest.fixture(scope="module")
def out(tmp_path_factory):
    if shutil.which("dotnet") is None:
        pytest.skip("no dotnet SDK")
    work = tmp_path_factory.mktemp("routing-geometry")
    (work / "Program.cs").write_text("using System; using System.Linq; using System.Collections.Generic;\n"
                                     + SOURCE.read_text(encoding="utf-8").replace("namespace Etch.Plugin;", "") + MAIN, encoding="utf-8")
    (work / "g.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework>'
                                   '<Nullable>enable</Nullable><RollForward>Major</RollForward><InvariantGlobalization>true</InvariantGlobalization>'
                                   '</PropertyGroup></Project>', encoding="utf-8")
    run = subprocess.run(["dotnet", "run", "-v", "q", "--project", str(work)], capture_output=True, text=True, timeout=600)
    assert run.returncode == 0, run.stdout[-2000:] + run.stderr[-2000:]
    return {row["name"]: row["value"] for row in (json.loads(line) for line in run.stdout.splitlines() if line.startswith("{"))}


def close(a, b, tol=2e-4):
    return all(math.isclose(x, y, abs_tol=tol) for x, y in zip(a, b, strict=True))


def test_corridor_bands_are_the_gaps_between_obstacles_grown_by_half_width_and_clearance(out):
    # track y=1 (r 0.1) blocks (0.6, 1.4); via (5,-1) r 0.3 blocks (-1.6, -0.4); window +/-2; band edges rounded inward 0.1 um.
    lo, mid, hi = out["basic"]
    assert close(lo[:2], [-2.0, -1.6001]) and lo[2:] == [-1, 1]
    assert close(mid[:2], [-0.3999, 0.5999]) and mid[2:] == [1, 0]
    assert close(hi[:2], [1.4001, 2.0]) and hi[2:] == [0, -1]
    offset, fits = out["suggest"]
    assert offset == 0 and fits == 3   # 0.9998 mm of centrelines at pitch 0.4


def test_corridor_frame_is_rotation_invariant_and_offsets_are_left_of_travel(out):
    assert close(out["diagonal"][0], [0.6, 1.4])
    assert close(out["frame"], [5 - 1 / math.sqrt(2), 5 + 1 / math.sqrt(2)])


def test_copper_beyond_the_span_only_blocks_within_reach_of_the_end_cap(out):
    assert out["beyond"] == 0
    (lo, hi), = out["endcap"]
    # end cap (10, v) to the disc edge at x 10.2 r 0.1: blocked while sqrt(0.2^2 + v^2) < 0.4
    assert close([lo, hi], [-math.sqrt(0.16 - 0.04), math.sqrt(0.16 - 0.04)])


def test_a_polygon_covering_the_whole_span_blocks_its_inside_too(out):
    below, above = out["polygon"]
    assert close(below[:2], [-5.0, 0.1999]) and close(above[:2], [3.3001, 5.0])


def test_pad_extent_reach_and_oval_shape(out):
    assert close(out["extent"], [0.5, 1.0, math.sqrt(2), math.sqrt(2)])
    assert close(out["reach"], [0.25, 0.5, 0.5 * math.sqrt(2), 0.3])
    ax, ay, bx, by, r, gap = out["oval"]
    assert close([ax, ay, bx, by, r], [0, -0.3, 0, 0.3, 0.2]) and close([gap], [0.5])


def test_via_sites_skip_a_blocked_direction_and_rank_by_escape(out):
    sites = out["sites"]
    assert [s[3] for s in sites] == [90, 180, 270, 45, 135, 225, 315]   # 0 blocked; equal escape, axis directions first
    assert all(close([s[2]], [0.3]) for s in sites)
    up = sites[0]
    assert close(up[:2], [0, 0.8]) and up[4] == 0


def test_via_sites_avoid_mask_slivers_and_accept_merged_openings(out):
    (x, y, escape, merged), = out["mask"]
    assert close([x, y, escape], [0, 0.9, 0.4]) and merged is True
    (y_tented, merged_tented), = out["tented"]
    assert close([y_tented], [0.8]) and merged_tented is False   # tented via: no opening, first clear site


def test_a_top_keepout_region_blocks_the_top_corridor_and_a_mechanical_keepout_does_not(out):
    assert out["keepout_scope"] == ["OwnLayer", "None", "AllLayers", "AllLayers", "None"]
    # region (4.5..5.5, -1..0) grown by reach 0.3 (r 0.1 + 0.2): blocked offsets -1.3..+0.3 -> two bands, the line itself not free
    below, above = out["keepout_top"]
    assert close(below[:2], [-2.0, -1.3001]) and close(above[:2], [0.3001, 2.0])
    assert all(not (b[0] <= 0 <= b[1]) for b in out["keepout_top"])
    (whole,) = out["keepout_mech"]
    assert close(whole[:2], [-2.0, 2.0]) and whole[2:] == [-1, -1]


def test_a_band_ending_at_the_window_is_limited_by_the_window_not_by_copper_beyond_it(out):
    (band,) = out["beyond_window"]
    assert close(band[:2], [-2.0, 2.0]) and band[2:] == [-1, -1]


def test_context_obstacle_rows_name_keepouts_with_their_family_and_reach(out):
    # a keepout on an internal plane is a copper-layer keepout: a through via meets it, so via suggestions treat it as an obstacle
    assert out["keepout_rows"] == [["keepout region", "Top Layer"], ["keepout track", "all"], ["keepout fill", "Internal Plane 1"]]
