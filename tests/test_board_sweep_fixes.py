"""Source assertions for board-side inspect fixes: native teardrops counted next to etch-managed ones,
pcb.panel.inspect skipping a non-rectangular board's own region, and the required drill-pair substack_ids."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
TOPOLOGY = (POC / "PcbTopologyActions.cs").read_text()
PANEL = (POC / "PanelActions.cs").read_text()
DRILL = (POC / "PcbDrillActions.cs").read_text()
CATALOG = (POC / "CapabilityCatalog.cs").read_text()
DOCS = (ROOT / "docs/MANAGED-API.md").read_text()


def between(text: str, start: str, end: str) -> str:
    return text[text.index(start):text.index(end, text.index(start))]


def test_teardrops_inspect_counts_native_teardrops_separately():
    body = between(TOPOLOGY, "internal static object TeardropsInspect(", "internal static object TeardropsApply(")
    # The etch-managed fields keep their meaning (apply reads them back); native ones are a separate count.
    assert "teardrop_count = regions.Length" in body and "teardrops = regions" in body and 'teardrop_scope = "etch_managed"' in body
    assert "value.GetState_TearDrop() && !managed.Any(owned => ReferenceEquals(owned, value))" in body
    assert "native_teardrop_count = native.Length" in body
    for field in ["by_family = By(", "by_layer = By(", "net_count ="]:
        assert field in body, field


def test_panel_inspect_skips_the_board_region_of_any_shape():
    body = between(PANEL, "var cutouts = new List<Owned>();", "return new State(")
    rect = body.index("Same([xs.Min(), ys.Min(), xs.Max(), ys.Max()], box)")
    phantom = body.index("PcbCopperActions.PhantomReason(board, (PCB.IPCB_Region)value, boardRegions, outlineRaw) is not null")
    assert rect < phantom < body.index("cutouts.Add(")
    assert "boardRegions ??= PcbCopperActions.BoardRegionIdentities(" in body and "outlineRaw ??= PcbCopperActions.OutlineRaw(board)" in body


def test_drill_pairs_apply_documents_required_substack_ids():
    entry = next(line for line in CATALOG.splitlines() if 'new("pcb.drill_pairs.apply"' in line)
    assert "non-empty substack_ids" in entry and "pcb.drill_pairs.inspect" in entry
    assert '"DRILL_PAIR_SUBSTACK_REQUIRED"' in DRILL and 'required = "substack_ids"' in DRILL
    assert "non-empty `substack_ids`" in DOCS and "DRILL_PAIR_SUBSTACK_REQUIRED" in DOCS
