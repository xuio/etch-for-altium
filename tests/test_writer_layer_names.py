"""PCB writers take layer names in one spelling rule and compare their readback with the same rule.

The room/cutout apply accepted "Multi Layer" (the input lookup ignores spaces and '-'), but the readback compare was an
exact case-insensitive match against Altium's "Multi-Layer", so a correct write rolled back with ROOM_READBACK_MISMATCH
layer-mismatch. RenderLayerResolver.NameKey / SameLayerName is now the one rule for input and readback; the behaviour
cases run in tools/RenderLayerTests (test_render_layer_resolver.py)."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
WRITERS = ("RoomActions.cs", "PcbTopologyActions.cs")


def _read(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def test_layer_input_lookup_uses_the_shared_key():
    room = _read("RoomActions.cs")
    body = room[room.index("internal static void SetLayer("):room.index('throw new ApiException(409, "TARGET_LAYER_NOT_FOUND", requested);')]
    assert "var key = RenderLayerResolver.NameKey(requested);" in body
    assert "RenderLayerResolver.SameLayerName(requested, name)" in body
    assert "RenderLayerResolver.NameKey(value ?? \"TopLayer\")" in _read("LibraryMutationActions.cs")
    assert "FixedName(string layer) => NameKey(layer) switch" in _read("RenderLayerResolver.cs")


def test_no_writer_compares_a_readback_layer_name_exactly():
    # string.Equals(x, LayerName(board, v), ...), string.Equals(LayerName(board, v), x, ...), x.Equals(LayerName(board, v), ...)
    call = r"(?:RoomActions\.)?LayerName\(board, \w+\)"
    exact = re.compile(rf"string\.Equals\([^(),]+, {call}|string\.Equals\({call},|\.Equals\({call}")
    for name in WRITERS:
        for number, line in enumerate(_read(name).splitlines(), 1):
            assert not exact.search(line), f"{name}:{number} compares a layer readback exactly: {line.strip()}"
    room = _read("RoomActions.cs")
    assert "!RenderLayerResolver.SameLayerName(expectedLayer, LayerName(board, primitive))" in room
    assert "!RenderLayerResolver.SameLayerName(layer, LayerName(board, text))" in room
    topology = _read("PcbTopologyActions.cs")
    # split readback, split-region lookup, plane-region net (regions on the plane layer), teardrop placement, teardrop repour (polygons on a touched layer)
    assert topology.count("RenderLayerResolver.SameLayerName(") == 5


# design.pcb.apply: a desired keepout or polygon names its layer (layer_name). The keepout writer looks it up with the
# shared key (RoomActions.SetLayer), and the board plan, which also proves convergence (second plan empty), compares the
# desired spelling with Altium's readback by the same rule. Output (the pull) keeps Altium's spelling.
CORE = ROOT / "native/managed-plugin/src/Etch.ProviderData"


def _keepout(layer_name: str) -> dict:
    return {"resource_type": "keepout", "spec": {"family": "track", "layer_id": 56, "layer_name": layer_name, "locked": False}}


def test_plan_treats_layer_name_spellings_as_one_layer():
    from etch_for_altium.design_plan import _changes, _same_layer_name

    observed = _keepout("Keep-Out Layer")
    for spelling in ("Keep Out Layer", "keepoutlayer", "KEEP-OUT LAYER", "Keep-Out Layer"):
        assert _changes(observed, _keepout(spelling)) == []
    assert _changes({"spec": {"layer_name": "Multi-Layer"}}, {"spec": {"layer_name": "Multi Layer"}}) == []
    moved = _changes(_keepout("Keep-Out Layer"), _keepout("Top Layer"))
    assert moved == [{"path": "/spec/layer_name", "before": "Keep-Out Layer", "after": "Top Layer"}]
    # '_' is significant, other fields keep exact compare, and only layer_name paths use the rule.
    assert not _same_layer_name("/spec/layer_name", "Mid_Layer1", "MidLayer1")
    assert not _same_layer_name("/spec/name", "Keep Out", "Keep-Out")
    assert not _same_layer_name("/spec/layer_name", "Mechanical 1", "Mechanical 11")
    assert not _same_layer_name("/spec/layer_name", None, "Top Layer")


def test_dotnet_planner_and_writers_share_one_layer_name_rule():
    rule = (CORE / "PcbLayerNames.cs").read_text(encoding="utf-8")
    assert 'public static string Key(string layer) => layer.Replace(" ", "").Replace("-", "").ToLowerInvariant();' in rule
    resolver = _read("RenderLayerResolver.cs")
    assert "internal static string NameKey(string layer) => Etch.ProviderData.PcbLayerNames.Key(layer);" in resolver
    assert "Etch.ProviderData.PcbLayerNames.Same(requested, actual);" in resolver
    core = (CORE / "DesignPlanCore.cs").read_text(encoding="utf-8")
    assert "SameNativeLength(path, before, after) || SameLayerName(path, before, after)" in core
    assert 'path.EndsWith("/layer_name", StringComparison.Ordinal)' in core
    assert "PcbLayerNames.Same(left.GetValue<string>(), right.GetValue<string>())" in core
    # The keepout writer hands layer_name to the shared geometry writer (SetLayer, the shared key), never a raw compare.
    keepout = _read("PcbKeepoutState.cs")
    assert 'props["layer"] = spec["layer_name"]?.DeepClone();' in keepout and "RoomActions.CreateGeometry(" in keepout
    assert not re.search(r'Equals\([^)]*layer_name', keepout)
    linked = (ROOT / "native/managed-plugin/tools/RenderLayerTests/RenderLayerTests.csproj").read_text(encoding="utf-8")
    assert "PcbLayerNames.cs" in linked


# A keepout names its layer by layer_name. layer_id (optional, deprecated, never used by the writer) and its derived
# layer_kind are readback only: a desired keepout that omits them or carries a stale number converges, and a real layer
# move still shows, once, through layer_name.
def test_plan_ignores_keepout_layer_id_and_kind_but_not_a_layer_move():
    from etch_for_altium.design_plan import _changes

    observed = _keepout("Keep-Out Layer")
    observed["spec"]["layer_kind"] = "keepout"
    missing = _keepout("Keep Out Layer")
    del missing["spec"]["layer_id"]
    assert _changes(observed, missing) == []
    stale = _keepout("Keep-Out Layer")
    stale["spec"].update(layer_id=9999, layer_kind="other")
    assert _changes(observed, stale) == []
    moved = _keepout("Top Layer")
    moved["spec"]["layer_id"] = 56
    assert _changes(observed, moved) == [{"path": "/spec/layer_name", "before": "Keep-Out Layer", "after": "Top Layer"}]
    # Only keepouts: a polygon's writer places it by layer_id, so its number stays compared.
    polygon = {"resource_type": "polygon", "spec": {"layer_id": 1, "layer_name": "Top Layer"}}
    assert _changes(polygon, {"resource_type": "polygon", "spec": {"layer_id": 32, "layer_name": "Top Layer"}}) == [
        {"path": "/spec/layer_id", "before": 1, "after": 32}]


def test_dotnet_planner_ignores_keepout_layer_id_and_kind_like_the_python_twin():
    core = (CORE / "DesignPlanCore.cs").read_text(encoding="utf-8")
    block = core[core.index('if (after["resource_type"]?.GetValue<string>() == "keepout")'):]
    block = block[:block.index("}")]
    for path in ("/altium/properties", "/spec/layer_id", "/spec/layer_kind"):
        assert f'ignored.Add("{path}");' in block
    assert "/spec/layer_name" not in block
    # The writer never reads layer_id: Validate type-checks it only, and Properties takes the layer from layer_name.
    keepout = _read("PcbKeepoutState.cs")
    assert 'spec["layer_id"]' in keepout and keepout.count('"layer_id"') == 3
