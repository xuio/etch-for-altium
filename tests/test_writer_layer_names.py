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
    assert topology.count("RenderLayerResolver.SameLayerName(") == 2
