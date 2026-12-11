"""BATCH-FIX17: F21 (test-only families out of the compat summary), F19 (complete next calls for reads without a
native page), F18 (the maintainer-proven families of 26.12.2.9)."""
from __future__ import annotations

import re
from pathlib import Path

import pytest

from etch_for_altium import etch_paging, etch_upgrade_families as fam

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin"


# ---------------------------------------------------------------- F21

def test_f21_compat_summary_leaves_out_test_only_families() -> None:
    summary = (PLUGIN / "src/Etch.Plugin/AltiumCompat.cs").read_text(encoding="utf-8")
    body = summary[summary.index("internal static object Summary("):]
    body = body[:body.index("var qualified")]
    assert "AltiumCompatCore.QualifiableFamilies(" in body and "Select(c => c.Family)" not in body
    core = (PLUGIN / "src/Etch.Plugin/AltiumCompatCore.cs").read_text(encoding="utf-8")
    helper = core[core.index("internal static string[] QualifiableFamilies("):]
    assert "c.Maturity != CapabilityMaturityCore.TestOnly" in helper[:600]
    probe = (PLUGIN / "tools/AltiumSurfaceProbeTests/AltiumSurfaceProbeTests.csproj").read_text(encoding="utf-8")
    assert "CapabilityMaturityCore.cs" in probe
    cases = (PLUGIN / "tools/AltiumSurfaceProbeTests/Program.cs").read_text(encoding="utf-8")
    assert "compat families: test-only capabilities never become a family" in cases


# ---------------------------------------------------------------- F19

def _paging(action: str, params: dict, result: dict) -> dict:
    _, spec = etch_paging.to_native(action, params)
    return etch_paging.annotate({"status": "succeeded", "result": result}, spec)["result"]["paging"]


def _table(total: int, shown: int) -> dict:
    return {"columns": ["id"], "rows": [[i] for i in range(shown)], "total": total}


def test_f19_routing_context_splits_the_area_into_strips_that_cover_all_rows() -> None:
    params = {"path": "b.PcbDoc", "nets": ["CC1"], "area_mm": [0, 0, 40, 10], "limit": 10}
    paging = _paging("pcb.routing.context", params, {"pads": _table(35, 10), "obstacles": _table(12, 10)})
    assert paging["truncated"] is True and paging["next_page"] is None and paging["total"] == 35
    calls = paging["next_calls"]
    assert [call["area_mm"] for call in calls] == [[0, 0, 10, 10], [10, 0, 20, 10], [20, 0, 30, 10], [30, 0, 40, 10]]
    assert all({k: v for k, v in call.items() if k != "area_mm"} == {"path": "b.PcbDoc", "nets": ["CC1"], "limit": 10}
               for call in calls)
    assert "next_calls" in paging["hint"] and "area_mm" in paging["hint"] and "limit" in paging["hint"]


def test_f19_strips_run_along_the_longer_side_and_use_the_result_area() -> None:
    paging = _paging("pcb.routing.quality", {"path": "b.PcbDoc", "nets": ["A"], "max_rows": 5},
                     {"nets": _table(9, 5), "obstacle_area_mm": [1, 2, 4, 14]})
    assert [call["area_mm"] for call in paging["next_calls"]] == [[1, 2, 4, 8], [1, 8, 4, 14]]
    assert all(call["max_rows"] == 5 and call["nets"] == ["A"] for call in paging["next_calls"])


def test_f19_strip_count_is_capped_at_16() -> None:
    paging = _paging("pcb.routing.context", {"area_mm": [0, 0, 16, 1], "limit": 1}, {"pads": _table(1000, 1)})
    calls = paging["next_calls"]
    assert len(calls) == 16 and calls[0]["area_mm"] == [0, 0, 1, 1] and calls[-1]["area_mm"] == [15, 0, 16, 1]


def test_f19_without_an_area_the_next_call_raises_the_limit_to_the_total() -> None:
    paging = _paging("pcb.routing.context", {"path": "b.PcbDoc", "nets": ["CC1"], "max_rows": 10},
                     {"pads": _table(35, 10)})
    assert paging["next_calls"] == [{"path": "b.PcbDoc", "nets": ["CC1"], "limit": 35}]
    paging = _paging("pcb.routing.paths.check", {"primitives": [], "limit": 2}, {"violations": _table(7, 2)})
    assert paging["next_calls"] == [{"primitives": [], "limit": 7}]


def test_f19_untruncated_and_pageable_reads_carry_no_next_calls() -> None:
    assert "next_calls" not in _paging("pcb.routing.context", {"limit": 10}, {"pads": _table(3, 3)})
    paged = _paging("schematic.inspect", {"limit": 10}, {"primitives_page": {"next_offset": 10}})
    assert paged["next_page"] == 1 and "next_calls" not in paged
    # a truncated read without any total keeps the refine hint only
    assert "next_calls" not in _paging("pcb.query", {"limit": 1}, {"matches": [1], "truncated": True})


def test_f19_describe_names_next_calls() -> None:
    from etch_for_altium import mcp_server
    assert "next_calls" in mcp_server.describe_reply({"name": "pcb.routing.context"})["paging"]["reply"]


# ---------------------------------------------------------------- F18

def test_f18_harness_multiboard_lists_only_the_proven_document_routes() -> None:
    entry = fam.MAINTAINER_PROVEN["harness-multiboard"]
    assert entry["routes"] == ["harness.document.inspect", "harness.document.create",
                               "multiboard.assembly.initialize"]
    limits = " ".join(entry["limits"])
    assert "multiboard" in limits and "26.12.2.9" in limits and "QUALIFY-ALL" in limits


@pytest.mark.parametrize("family,routes,needle", [
    ("variant-bom", ["design.variant.pull", "bom.activebom.apply", "design.variant.apply"], "VARIANT-PROVE-B"),
    ("multiboard", ["multiboard.native_types"], "QUALIFY-ALL"),
    ("project-state", ["project.options.pull"], "project.options.apply"),
])
def test_f18_new_hand_proven_families(family, routes, needle) -> None:
    entry = fam.MAINTAINER_PROVEN[family]
    assert entry["routes"] == routes and needle in " ".join(entry["limits"])
    assert "proof_job" not in entry          # only 8-char ids exist in the notes (ruling d)


def test_f18_every_route_is_a_catalogue_action() -> None:
    catalog = (PLUGIN / "src/Etch.Plugin/CapabilityCatalog.cs").read_text(encoding="utf-8")
    for name, entry in fam.MAINTAINER_PROVEN.items():
        for route in entry["routes"]:
            assert f'"{route}"' in catalog, (name, route)


def test_f18_docs_name_every_proven_family() -> None:
    doc = (ROOT / "docs/ALTIUM-UPDATES.md").read_text(encoding="utf-8")
    script = (ROOT / "scripts/make_altium_compat_list.py").read_text(encoding="utf-8")
    standing = re.search(r"([a-z, -]+) are standing hand-proven families", doc)
    assert standing is not None
    for name in fam.MAINTAINER_PROVEN:
        assert name in standing.group(1), name
        assert name in script[:2500], name
