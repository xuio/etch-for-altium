"""Placement what-if (ROUTE-FEAS2, owner H223 part 2): ratsnest length / crossings per proposed move or rotation,
a score, a best-of-4 rotation hint and a congestion map. Advisory only: nothing is moved, nothing is picked."""
import copy
import re

import pytest

from etch_for_altium.design import DesignError
from etch_for_altium.design.feasibility import placement_whatif
from test_design_route_resolve import _ctx

# U1.1 (N1) below U1.2 (N2) on the west; their partners swapped on the east: the two ratsnest lines cross once
CROSSED = [("U1.1", "N1", 4, 4, 1, 1), ("U1.2", "N2", 4, 6, 1, 1), ("A.1", "N1", 16, 6, 1, 1),
           ("B.1", "N2", 16, 4, 1, 1)]


def test_rotation_removes_the_crossing_and_scores_better():
    ctx = _ctx(CROSSED)
    rep = placement_whatif(ctx, moves=[{"ref": "U1", "rotate": 180}])
    assert rep["advisory"] is True and rep["schema"] == "org.etch.placement-whatif"
    assert (rep["before"]["edges"], rep["before"]["crossings"]) == (2, 1)
    (m,) = rep["moves"]
    assert m["ref"] == "U1" and m["after"]["crossings"] == 0 and m["delta"]["crossings"] == -1
    assert m["delta"]["length_mm"] == pytest.approx(-0.331, abs=0.01)  # 2 x 12.166 -> 2 x 12
    assert m["delta"]["score"] < 0 and m["code"] == "ROUTE_WHATIF_GAIN"
    assert m["overlaps"] == []
    text = rep["text"] if isinstance(rep["text"], str) else "\n".join(rep["text"])
    assert re.search(r"score -\S+ GAIN$", text, re.M)  # full code suffix, not "AIN"


def test_move_reports_length_delta_and_best_of_4_rotation_hint():
    ctx = _ctx(CROSSED)
    before = copy.deepcopy(ctx)
    rep = placement_whatif(ctx, moves=[{"ref": "U1", "dx_mm": 2, "dy_mm": 0}])
    (m,) = rep["moves"]
    assert m["delta"]["length_mm"] == pytest.approx(-3.935, abs=0.01) and m["after"]["crossings"] == 1
    h = m["rotation_hint"]
    assert h["hint_only"] is True and h["rotate"] in (90, 180, 270) and h["crossings"] == 0
    assert h["score"] < m["after"]["score"] and len(h["scores"]) == 4
    assert ctx == before  # nothing moved in the input
    assert placement_whatif(ctx, moves=[{"ref": "U1", "dx_mm": 2}])["report_sha256"] == rep["report_sha256"]


def test_congestion_map_counts_lines_per_cell_in_stable_order():
    ctx = _ctx(CROSSED)
    rep = placement_whatif(ctx, cell="3mm")
    cells = rep["congestion"]["before"]
    assert rep["congestion"]["cell_mm"] == 3.0 and rep["moves"] == []
    (at,) = [c for c in cells if c["at_mm"] == [9.0, 3.0]]  # the cell holding the crossing at (10, 5)
    assert at["count"] == 2 == cells[0]["count"] and at["nets"] == ["N1", "N2"]
    assert all(c["count"] >= 1 for c in cells)
    key = [(-c["count"], c["at_mm"][1], c["at_mm"][0]) for c in cells]
    assert key == sorted(key)
    assert "congestion" in rep["text"] and "U1" not in rep["text"].split("\n")[0]


def test_overlap_and_unknown_part():
    ctx = _ctx(CROSSED)
    m = placement_whatif(ctx, moves=[{"ref": "U1", "dx_mm": 12}])["moves"][0]
    assert m["overlaps"] and m["overlaps"][0]["code"] == "ROUTE_WHATIF_OVERLAP"
    with pytest.raises(DesignError) as exc:
        placement_whatif(ctx, moves=[{"ref": "Q7", "dx_mm": 1}])
    assert exc.value.code == "ROUTE_WHATIF_INPUT"
