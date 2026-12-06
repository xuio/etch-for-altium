"""Source contracts for board-stack layer resolution and the framed-capture pixel mapping (RenderLayerMapping.cs)."""
from pathlib import Path

POC = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (POC / "RenderLayerMapping.cs").read_text(encoding="utf-8")
RENDER = (POC / "RenderActions.cs").read_text(encoding="utf-8")
HIGHLIGHT = (POC / "RenderHighlight.cs").read_text(encoding="utf-8")
RESOLVER = (POC / "RenderLayerResolver.cs").read_text(encoding="utf-8")
WORKER = (POC.parent / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")


def test_resolution_goes_through_the_pure_resolver_with_all_errors():
    body = SOURCE[SOURCE.index("private static ResolvedPcbLayer[] ResolveRequestedLayers("):SOURCE.index("private static object[]? LayerReport")]
    assert "RenderLayerResolver.ResolveAll(layers, copper," in body
    assert '"UNKNOWN_LAYER"' in body and '"DUPLICATE_LAYER"' in body and "stack_copper_layers" in body and "fixed_layers" in body
    assert '"AMBIGUOUS_LAYER"' in RESOLVER and "ResolvePcbLayer(" not in SOURCE + RENDER + HIGHLIGHT


def test_render_document_resolves_once_before_views_and_captures_the_resolved_layer():
    document = RENDER[RENDER.index("private static object RenderDocumentCore("):RENDER.index("private static object BuildPcbPixelMapping(")]
    assert "FixedLayerName(value) ?? " in document and "layers.Select(CanonicalLayer)" not in document
    assert document.index("ResolveRequestedLayers(pcbBoard, layers)") < document.index("foreach (var view in views)")
    assert document.count("ResolveRequestedLayers(") == 1
    capture = RENDER[RENDER.index("private static object CapturePcbLayer("):RENDER.index("private static void ApplySelectedFit2D(")]
    assert "ResolvedPcbLayer resolved" in capture and "StackCopperLayers(board)" in capture
    assert "mapPixels" in capture and "PcbAffineMapping(graphical, width, height, regionNm, framing)" in capture
    for label in ('"pcb-region-fit"', '"direct-fit"', '"selected-fit"', '"native-2d-board-fit"'):
        assert label in capture
    assert 'fileLayer: fileLayer' in capture and "RenderLayerResolver.FileLayer(canonical, resolved.Match, resolved.CopperIndex)" in capture
    assert '$"{name}-L{position}"' in RESOLVER
    assert "ZoomRegionToFit(graphicalView, region, width, height)" in capture
    assert "layers_resolved = LayerReport(resolvedLayers)" in RENDER


def test_resource_captures_file_stack_layers_by_copper_position():
    store = RENDER[RENDER.index("private static CaptureResult[] StoreResourceCaptures("):RENDER.index("private static object ResourceRenderResult(")]
    assert "RenderLayerResolver.FileLayer(resolved.Name, resolved.Match, resolved.CopperIndex)" in store
    assert "ResourceCapturePath(output, binding, capture.view, fileLayer)" in store and "ResourceCacheKey(documentPath, binding, capture.view, fileLayer," in store
    assert "StoreResourceCaptures(path, output, resource, captures, views, layers, resolvedLayers, width, height)" in RENDER
    lookup = RENDER[RENDER.index("private static bool TryCachedResourceCaptures("):RENDER.index("private static CaptureResult[] StoreResourceCaptures(")]
    assert "layers.Any(value => FixedLayerName(value) is null)" in lookup


def test_pcblib_layer_loop_resolves_once_and_fixed_names_come_from_the_pure_table():
    library = RENDER[RENDER.index("ResolvedPcbLayer[]? resolvedLibraryLayers = null;"):]
    assert "resolvedLibraryLayers ??= ResolveRequestedLayers(board, layers);" in library[:4000]
    assert "ResolveRequestedLayers(board, [layer])" not in RENDER
    assert 'RenderLayerResolver.FixedName(layer) ?? throw new ApiException(400, "UNKNOWN_LAYER", layer)' in RENDER
    assert "internal static string? FixedName(string layer)" in RESOLVER and "FixedLayerName(string layer) => RenderLayerResolver.FixedName(layer)" in SOURCE


def test_legacy_paths_record_mapping_errors_instead_of_failing():
    assert 'LegacyPixelMapping(() => PcbAffineMapping(view, outputWidth, outputHeight, null, "selected-native-2d-fit"))' in RENDER
    assert "LegacyPixelMapping(() => PcbAffineMapping(graphical, width, height, framing.RegionNm, framingMode))" in HIGHLIGHT


def test_region_may_frame_layers_but_not_highlight_or_camera():
    assert "var regionLayers = layers.Length > 0 && hasRegion && !hasHighlight && !hasCamera && views.Length == 0;" in HIGHLIGHT
    assert "framing.Layers is { Length: > 0 } layers" in HIGHLIGHT


def test_affine_is_native_verified_and_worker_compiles_it():
    assert "PCBLocationToClient" in SOURCE and '"PIXEL_MAPPING_NOT_AFFINE"' in SOURCE and "graphical.Is3D()" in SOURCE
    assert "mm_to_px" in SOURCE and "px_to_mm" in SOURCE
    assert 'Include="..\\Etch.Plugin\\RenderLayerMapping.cs"' in WORKER
    assert 'Include="..\\Etch.Plugin\\RenderLayerResolver.cs"' in WORKER
    assert "RenderLayerResolver.Affine.FromProbes(" in SOURCE and "fit.Inverse()" in SOURCE and "accuracy_px = 1" in SOURCE
