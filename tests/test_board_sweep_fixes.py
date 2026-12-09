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
    assert "managed.Any(owned => ReferenceEquals(owned, all[index]))" in body
    assert "BoardSweepCore.NativeTeardrops(all.Select(value => value.GetState_TearDrop()).ToArray(), managedIndexes)" in body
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


EXCHANGE = (POC / "PcbExchangeActions.cs").read_text()
OUTPUTS = (POC / "OutJobOutputsActions.cs").read_text()
DXF = (POC / "NativeDxfImport.cs").read_text()


def test_dxf_export_goes_through_the_outjob_outputer_with_parser_readback():
    # The outputer cannot be created through CreateOutputer under a known generator name yet (26.12 live: null).
    assert 'new("dxf",' not in OUTPUTS
    export = between(EXCHANGE, "internal static object Export(", "private static (string Process")
    assert export.index('format == "dxf" && parameters.TryGetProperty("project_path", out _)') < export.index('JsonFields.Only(parameters, "pcb.export params"')
    # Without a project the direct route refuses before the board is opened, naming the OutJob route.
    refusal = export.index('"DXF_EXPORT_NEEDS_OUTJOB"')
    assert refusal < export.index("IClientHelper.GetDocumentByPath(client, boardPath)")
    body = between(EXCHANGE, "private static object ExportDxfOutJob(", "private static (string Path, string Sha256, long WriteTicks)[] DxfFiles(")
    assert "OutJobActions.Run(" in body and '"DXF_EXPORT_MISSING"' in body and '"DXF_EXPORT_EMPTY"' in body
    assert body.index("var before = DxfFiles(") < body.index("OutJobActions.Run(") < body.index("BoardSweepCore.FreshDxfFiles(before, DxfFiles(outputDirectory))")
    assert body.index("NativeDxfImport.ReadContent(") < body.index("BoardSweepCore.DxfHasContent(")
    # No guessed outputer name in the route text; the route is proven live on 26.12 (MCADX3), so no caveat remains.
    assert "ExportDXF outputer" not in EXCHANGE and "'Export AutoCAD dwg/dxf PCB' output" in body and "not yet proven live" not in body
    content = between(DXF, "internal static (string[] Layers, int ModelSpaceEntities) ReadContent(", "private static Dxf.IAcadBlock ModelBlock(")
    assert "importer.Open(path)" in content and "ModelBlock(importer).GetItemsCount()" in content and "DisposeTeigha()" in content


DRAWING = (POC / "DraftsmanDrawingActions.cs").read_text()


def test_draftsman_update_opens_the_project_and_names_an_unbound_board():
    apply = between(DRAWING, "internal static object Apply(", "private static bool OpenProjectForUpdate(")
    opened = apply.index("var projectOpenedHere = !creating && input.ProjectPath is not null && OpenProjectForUpdate(client, input.ProjectPath);")
    # Closed again in a finally around the whole mutate/readback/rollback, only when this apply opened it.
    assert opened < apply.index("journal[\"status\"] = \"mutating\";") < apply.index("finally") < apply.index("if (projectOpenedHere)") < apply.index("CloseProjectOpenedHere(client, input.ProjectPath!)")
    helper = between(DRAWING, "private static bool OpenProjectForUpdate(", "private static void CloseProjectOpenedHere(")
    assert 'GetProperty("was_open").GetBoolean()' in helper and "WorkspaceActions.OpenProject(" not in between(DRAWING, "private static JsonArray Mutate(", "private static int ExportPdf(")
    assert '"DRAFTSMAN_BOARD_PROJECT_NOT_OPEN"' in DRAWING and 'error.GetType().Name == "InformationMessageException"' in DRAWING
