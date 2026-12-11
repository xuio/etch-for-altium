"""PLANE-NET1: an internal plane's net must reach its split-plane regions.

Altium keeps the plane net twice: on the layer (InternalPlaneNetName) and on every derived
split-plane region (IPCB_SplitPlane.Net). The writers set only the layer, so the region kept
its old net (or none) through save/reopen and vias of the plane net became NetAntennae.
"""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin"


def _src(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def _method(text: str, signature: str) -> str:
    start = text.index(signature)
    nxt = re.compile(r"^    (?:internal|private|public) static ", re.M).search(text, start + len(signature))
    return text[start:nxt.start() if nxt else len(text)]


def test_region_rule_is_shared_and_keeps_foreign_split_nets():
    topo = _src("PcbTopologyActions.cs")
    rule = _method(topo, "internal static bool RegionFollowsLayer(")
    # one region (no split lines) always takes the layer net; split regions only when on no net or the old layer net
    assert "regionCount == 1" in rule
    assert "string.IsNullOrEmpty(regionNet)" in rule
    assert "oldNet" in rule
    sync = _method(topo, "internal static int SyncPlaneRegionNets(")
    assert "RegionFollowsLayer(" in sync
    assert "SetState_Net(" in sync and "BeginModify()" in sync and "EndModify()" in sync


def test_stack_writer_syncs_regions_after_layer_net():
    body = _method(_src("DesignPcbStateActions.cs"), "private static void ConfigureStack(")
    set_at = body.index("SetState_InternalPlaneNetName(")
    sync_at = body.index("PcbTopologyActions.SyncPlaneRegionNets(")
    assert sync_at > set_at
    assert body.index("GetState_InternalPlaneNetName(") < set_at  # old net read before the write


def test_planes_apply_syncs_regions_on_assign_and_noop_and_reads_them_back():
    body = _method(_src("PcbTopologyActions.cs"), "internal static object PlanesApply(")
    assert body.count("SyncPlaneRegionNets(") >= 2  # layer already on the net still repairs its regions
    assert '"plane-region"' in body  # persisted readback names a region left off the layer net


def test_snapshot_reports_effective_plane_net():
    rows = _src("PcbMirrorActions.cs")
    assert "PcbTopologyActions.RegionFollowsLayer(" in rows
    assert "PcbTopologyActions.PlaneRegions(" in rows


def test_changelog_names_the_fix():
    text = (ROOT / "CHANGELOG.md").read_text(encoding="utf-8")
    head = text[: text.index("\n## ", text.index("## ") + 3)] if text.count("\n## ") > 1 else text
    assert "split-plane region" in head and "NetAntennae" in head
