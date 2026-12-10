"""Routing helpers from the direct-placement benchmark: T-joins on a mitered corner snap onto the chamfer, duplicated pad
names need a unique ref, and the corridor / via-site CLI modes pass their parameters and print compact text."""
from __future__ import annotations

import argparse
import math

import pytest

from etch_for_altium import etch_routing_paths as rp

CONTEXT = {
    "rules": {"width": {"rows": [["A", "*", 0.1, 0.2, 0.5, "W"], ["B", "*", 0.1, 0.2, 0.5, "W"]]}, "via": {"rows": []}, "diff_pair": {"rows": []}},
    "pads": {"rows": [["X1.6#1", "VBUS", 1.0, 2.0, "Top Layer", 0.3, 1.0, 0, "rect"], ["X1.6#2", "VBUS", 5.0, 2.0, "Top Layer", 0.3, 1.0, 0, "rect"],
                      ["U1.1", "A", 0.0, 0.0, "Top Layer", 0.6, 0.3, 90, "rect"]]},
    "layers": {"rows": [["Top Layer", "signal"]]},
}


def _on(p, a, b):
    return rp._on_segment(p, a, b, 1e-9)


def test_t_join_on_a_mitered_corner_moves_onto_the_chamfer_keeping_its_direction():
    spec = {"paths": [{"id": "main", "net": "A", "layer": "Top Layer", "style": "90", "miter_mm": 0.5, "points": [[0, 0], [5, 0], [5, 5]]},
                      {"id": "tee", "net": "A", "layer": "Top Layer", "points": [[2, -3], [5, -3], [5, 0]]}]}
    pieces, notes = rp.expand(spec, rp.Rules(CONTEXT))
    chamfer = next(p for p in pieces if p["path"] == "main" and p["a"][0] < 5 and p["b"][1] > 0)
    assert math.isclose(chamfer["a"][0], 4.5) and math.isclose(chamfer["b"][1], 0.5)
    end = next(p for p in pieces if p["path"] == "tee" and p["a"] == (5.0, -3.0))
    # the tee's last leg runs up x = 5: it meets the chamfer (4.5,0)-(5,0.5) at (5, 0.5), the chamfer end, which is copper
    assert math.isclose(end["b"][0], 5.0) and math.isclose(end["b"][1], 0.5) and _on(end["b"], chamfer["a"], chamfer["b"])
    assert any("moved to (5.0000, 0.5000) on the miter chamfer of path main" in n for n in notes)


def test_t_join_leg_that_misses_the_chamfer_goes_to_the_nearest_chamfer_point():
    spec = {"paths": [{"id": "main", "net": "A", "layer": "Top Layer", "miter_mm": 1.0, "points": [[0, 0], [5, 0], [5, 5]]},
                      {"id": "tee", "net": "A", "layer": "Top Layer", "points": [[8, 0], [5, 0]]}]}
    pieces, _ = rp.expand(spec, rp.Rules(CONTEXT))
    tee = next(p for p in pieces if p["path"] == "tee")
    # leg from (8,0) towards (5,0) runs along y = 0 and meets the chamfer (4,0)-(5,1) at its start (4, 0)
    assert math.isclose(tee["b"][0], 4.0) and math.isclose(tee["b"][1], 0.0)


def test_a_join_on_a_kept_corner_or_another_net_is_not_moved():
    spec = {"paths": [{"id": "main", "net": "A", "layer": "Top Layer", "points": [[0, 0], [5, 0], [5, 5]]},
                      {"id": "tee", "net": "A", "layer": "Top Layer", "points": [[8, 0], [5, 0]]},
                      {"id": "other", "net": "B", "layer": "Top Layer", "miter_mm": 1.0, "points": [[0, 9], [5, 9], [5, 14]]}]}
    pieces, notes = rp.expand(spec, rp.Rules(CONTEXT))
    assert next(p for p in pieces if p["path"] == "tee")["b"] == (5.0, 0.0) and not any("chamfer" in n for n in notes)


def test_a_duplicated_pad_name_must_be_given_with_its_suffix():
    rules = rp.Rules(CONTEXT)
    with pytest.raises(rp.RouteError, match=r"pad X1.6 is not unique .*X1.6#1 \(1.0, 2.0\), X1.6#2 \(5.0, 2.0\)"):
        rules.pad("X1.6")
    assert rules.pad("x1.6#2") == (5.0, 2.0, "VBUS", "Top Layer")


class Bridge:
    def __init__(self, result):
        self.calls, self.result = [], result

    def call(self, action, params):
        self.calls.append((action, params))
        return {"result": self.result}


def _args(**kw):
    base = dict(route_mode=None, pcb="C:/w/b.PcbDoc", start=None, end=None, net=None, layers=None, width=None, search=None, max_bands=None,
                pads=None, count=None, max_escape=None, step=None, via=None, layer=None, angles=None, tented=None, include_pours=False,
                json=False, out=None)
    return argparse.Namespace(**{**base, **kw})


def test_corridors_cli_passes_the_query_and_prints_one_line_per_band(capsys):
    result = {"path": "C:/w/b.PcbDoc", "sha256": "ab" * 32, "from_mm": [1, 2], "to_mm": [9, 2], "net": "SPI_SCK", "search_mm": 2, "include_pours": False,
              "layers": [{"layer": "Top Layer", "width": 0.2, "pitch": 0.4, "obstacles": 7,
                          "bands": {"columns": [], "rows": [[-0.4, 0.6, 3, 1, 2, 9, 2, "via ETH_CS Top Layer", "pad U2.5", "ok"]], "total": 4}},
                         {"layer": "Bottom Layer", "width": 0.2, "pitch": 0.4, "obstacles": 3, "bands": {"columns": [], "rows": []}}],
              "rules": [{"rule": "Clearance", "gap": 0.2}], "not_checked": ["internal-plane copper (negative)"]}
    bridge = Bridge(result)
    assert rp.run(_args(route_mode="corridors", start="1,2", end="9,2", net="SPI_SCK", layers="Top Layer,Bottom Layer", search=2.0, max_bands=1), lambda: bridge) == 0
    action, params = bridge.calls[0]
    assert action == "pcb.routing.corridors"
    assert params == {"path": "C:/w/b.PcbDoc", "from_mm": [1.0, 2.0], "to_mm": [9.0, 2.0], "net": "SPI_SCK", "layers": ["Top Layer", "Bottom Layer"],
                      "search_mm": 2.0, "max_bands": 1}
    text = capsys.readouterr().out
    assert "Top Layer: width 0.2 pitch 0.4, 1 band(s) of 4 (raise --max-bands)" in text
    assert "offset -0.4000..+0.6000 fits 3  line (1, 2)-(9, 2)  right: via ETH_CS Top Layer  left: pad U2.5  ok" in text
    assert "Bottom Layer: width 0.2 pitch 0.4, 0 band(s): no free band (widen --search or try another layer)" in text


def test_corridors_cli_needs_two_points():
    with pytest.raises(rp.RouteError, match="--from X,Y and --to X,Y"):
        rp.run(_args(route_mode="corridors", start="1,2"), lambda: Bridge({}))
    with pytest.raises(rp.RouteError, match="--from is X,Y"):
        rp.run(_args(route_mode="corridors", start="1;2", end="3,4"), lambda: Bridge({}))


def test_vias_cli_passes_pads_via_and_tenting_and_lists_blocked_pads(capsys):
    result = {"path": "C:/w/b.PcbDoc", "sha256": "cd" * 32, "via": {"SPI_SCK": "0.6/0.3"}, "mask": {"tented": False, "via_expansion": 0.05,
              "tented_source": "parameter", "sliver": 0.1}, "sites": {"columns": ["pad", "net", "rank", "x", "y", "escape", "dir", "limit", "mask", "verified"],
              "rows": [["U2.5", "SPI_SCK", 1, 10.2, 4.1, 0.35, 90, "pad U2.4 +0.012", "clear", "ok"]]}, "blocked": ["U2.6"],
              "warnings": ["pad X1.6 appears 2 times: refs X1.6#1 (1, 2), X1.6#2 (5, 2)"], "rules": [], "not_checked": []}
    bridge = Bridge(result)
    rp.run(_args(route_mode="vias", pads="U2.5,U2.6", via="0.6/0.3", tented="no", angles="90,270", count=2), lambda: bridge)
    assert bridge.calls[0] == ("pcb.routing.vias.suggest", {"path": "C:/w/b.PcbDoc", "pads": ["U2.5", "U2.6"], "count": 2,
                                                            "via": {"diameter_mm": 0.6, "hole_mm": 0.3}, "directions": [90.0, 270.0], "tented": False})
    text = capsys.readouterr().out
    assert "via d/hole per net: SPI_SCK 0.6/0.3; mask: open, expansion 0.05 (parameter), sliver 0.1" in text
    assert "  U2.5\tSPI_SCK\t1\t10.2\t4.1\t0.35\t90\tpad U2.4 +0.012\tclear\tok" in text
    assert "no legal site within reach (most frequent refusals): U2.6 (raise --max-escape or give --angles)" in text and "warning: pad X1.6 appears 2 times" in text
    with pytest.raises(rp.RouteError, match="DIAMETER/HOLE"):
        rp.run(_args(route_mode="vias", pads="U2.5", via="0.6"), lambda: Bridge({}))


@pytest.mark.parametrize("via, angles, message", [
    ("a/0.3", None, "DIAMETER/HOLE"),
    ("0.6/x", None, "DIAMETER/HOLE"),
    (None, "90,down", "--angles is a comma list"),
    (None, "nan", "--angles is a comma list"),
    (None, ",".join(["10"] * 37), "--angles is a comma list"),
])
def test_vias_cli_refuses_bad_via_and_angles_before_calling_the_host(via, angles, message):
    with pytest.raises(rp.RouteError, match=message):
        rp.run(_args(route_mode="vias", pads="U2.5", via=via, angles=angles), lambda: Bridge({}))
