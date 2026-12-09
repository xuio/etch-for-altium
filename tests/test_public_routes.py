"""Typed public routes beside the overlay routes: the proven ones are the default, ETCH_RE_ROUTES forces the overlay
route back, ETCH_PUBLIC_ROUTES selects the not-yet-proven ones."""

from __future__ import annotations

import re
from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin"


def _read(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def test_proven_routes_are_default_on_and_the_re_switch_is_environment_only() -> None:
    source = _read("PublicRoutes.cs")
    assert 'EnvironmentKey = "ETCH_PUBLIC_ROUTES"' in source and 'ReEnvironmentKey = "ETCH_RE_ROUTES"' in source
    assert "Environment.GetEnvironmentVariable(EnvironmentKey), Environment.GetEnvironmentVariable(ReEnvironmentKey)" in source
    assert re.findall(r'internal const string \w+ = "([a-z-]+)";', source) == ["sch-svg", "iterator-filters", "routing-options", "eco-differences"]
    assert "internal static readonly string[] Known = [SchSvg, IteratorFilters, RoutingOptions, EcoDifferences];" in source
    # Live-proven routes only: eco-differences stays off until it is proven.
    assert "internal static readonly string[] DefaultOn = [SchSvg, IteratorFilters, RoutingOptions];" in source
    resolve = source[source.index("internal static IReadOnlySet<string> Resolve("):source.index("internal static IReadOnlySet<string> Parse(")]
    assert "DefaultOn.Concat(Parse(publicValue))" in resolve and "selected.ExceptWith(Parse(reValue));" in resolve
    # Unknown words are ignored; "all" selects every known route.
    assert "words.Where(Known.Contains)" in source and 'words.Contains("all")' in source


def test_schematic_vector_export_is_public_and_typed_by_default() -> None:
    render = _read("RenderActions.cs")
    route = render[render.index("private static ISchPainterRe? SchSvgOverlayRoute"):render.index("private static bool TrySchDocMetafile(")]
    assert "PublicRoutes.Use(PublicRoutes.SchSvg) ? null : ReOverlay.Current?.SchPainter" in route
    assert "SchSvgOverlayRoute is { } overlay ? overlay.TryExportSvg(schematic, svgPath, stamp) : TypedTrySchDocNativeSvg(schematic, svgPath, stamp)" in route
    typed = route[route.index("internal static bool TypedTrySchDocNativeSvg("):]
    assert "BindingFlags" not in typed and "GetMethod" not in typed and "Invoke(" not in typed
    assert "Altium.Sch.DataModel.Utils.PainterFactory.Instance.GetMetafilePainter()" in typed
    for flag in ("SetState_DisplaySelections(false)", "SetState_DisplayErrors(false)", "SetState_PaintWaterMark(false)",
                 "SetState_DrawComments(false)", "SetState_DrawFullDetail(true)"):
        assert flag in typed
    # A build without the overlay keeps the vector export: no action degrades for it any more.
    seam = _read("ReOverlay.cs")
    assert "schematic.pin.terminal.svg.hunt" not in seam and "window-capture fallback" not in seam


def test_routing_options_read_the_public_class_by_default() -> None:
    reader = _read("RoutingOptionsReader.cs")
    read = reader[reader.index("internal static Row[] Read("):reader.index("internal static string? Call(")]
    assert read.index("if (!PublicRoutes.Use(PublicRoutes.RoutingOptions))") < read.index("NativeBindings.DeclaredMethods(BindingOperation)")
    assert "BindingFlags.NonPublic" not in reader and len(re.findall(r'"Get\w+"', reader)) == 13


def test_iterator_filters_keep_the_default_route_unless_selected() -> None:
    source = _read("PadOwnershipProbeActions.cs")
    invoke = source[source.index("private static JsonObject Invoke("):source.index("internal static JsonObject? PublicInvoke(")]
    assert "PublicRoutes.Use(PublicRoutes.IteratorFilters) ? PublicInvoke(" in invoke
    assert "?? ReOverlay.Current?.Census?.IteratorInvoke(" in invoke
    typed = source[source.index("internal static JsonObject? PublicInvoke("):]
    assert "PCB.IPCB_AbstractIteratorHelper.AddFilter_ObjectSet(typed, new PCB.TObjectSet(" in typed
    assert "PCB.IPCB_AbstractIteratorHelper.AddFilter_LayerSet(typed, new PCB.TV6_LayerSet(" in typed
    assert "BindingFlags" not in typed


def test_eco_execution_keeps_the_overlay_route_unless_selected() -> None:
    eco = _read("PcbEcoActions.cs")
    selector = eco[eco.index("internal static NativeEcoExecutionResult ExecuteSelected("):eco.index("internal static NativeEcoExecutionResult ExecuteSelectedDifferencesTyped(")]
    assert "PublicRoutes.Use(PublicRoutes.EcoDifferences)" in selector
    assert ': ReOverlay.Require(o => o.Eco, "eco.execute").ExecuteSelectedDifferences(' in selector
    typed = eco[eco.index("internal static NativeEcoExecutionResult ExecuteSelectedDifferencesTyped("):]
    # Every selected difference is validated before the first one is performed.
    assert typed.index("DoEcoAction(validate)") < typed.index("DoEcoAction(perform)")
    for source in (eco, _read("PcbEcoStateActions.cs")):
        assert 'ReOverlay.Require(o => o.Eco, "eco.execute")' not in source.replace(selector, "")


def test_swap_schematic_sync_requests_native_pin_swap_normalization() -> None:
    """PINSWAP24: only the swap apply's Update Schematics asks the overlay to NormalizePinSwaps before execution;
    the typed public route cannot normalize and refuses instead of executing raw membership changes."""
    eco = _read("PcbEcoActions.cs")
    assert "bool normalizePinSwaps);" in eco[eco.index("internal interface IEcoRe"):]
    selector = eco[eco.index("internal static NativeEcoExecutionResult ExecuteSelected("):eco.index("internal static NativeEcoExecutionResult ExecuteSelectedDifferencesTyped(")]
    assert "bool normalizePinSwaps = false" in selector and "decision, normalizePinSwaps)" in selector
    assert '"NATIVE_SWAP_NORMALIZATION_UNAVAILABLE"' in selector
    to_schematic = eco[eco.index("internal static NativeSyncApplyResult ApplyCompiledAllToSchematic("):]
    assert "bool normalizePinSwaps = false" in to_schematic.split("\n", 1)[0]
    assert 'AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument1"), normalizePinSwaps)' in to_schematic
    swap = _read("AnnotationSwapActions.cs")
    assert "keptDifferenceIds, preexistingTargetOnlyIds, normalizePinSwaps: true)" in swap
