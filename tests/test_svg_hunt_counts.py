"""SVGHUNT-GAP: svg.hunt's identified_pin_count vs per-sheet pin_count.

pin_count counts every pin of every component, including hidden pins and pins of other parts / display modes that the
painter never draws (no SVG group id). On a live 8-sheet project: 683 pins, 663 identified, the 20 others all
undrawn pins with zero hits. The hunt now reports drawn_pin_count and drawn_unidentified_pin_count so a real
miss (a painted pin without a unique group id) is visible, using the same PinDrawn rule as the region renderer.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SOURCE = (ROOT / "native/managed-plugin/src/Etch.Plugin/PinTerminalSources.cs").read_text(encoding="utf-8")


def test_svg_hunt_separates_drawn_pins_from_all_pins() -> None:
    assert "var drawn = SchRegionMath.PinDrawn(pin.GetState_IsHidden(), pin.GetState_OwnerPartId(), currentPart, (int)pin.GetState_OwnerPartDisplayMode(), currentMode);" in SOURCE
    assert "drawn_pin_count = sheetDrawn," in SOURCE
    assert "drawn_pin_count = drawnTotal," in SOURCE and "drawn_unidentified_pin_count = drawnUnidentified," in SOURCE
    # A drawn pin without exactly one group id is the miss; undrawn pins never count as misses.
    block = SOURCE[SOURCE.index("if (drawn)\n"):SOURCE.index("pins.Add(new", SOURCE.index("if (drawn)\n"))]
    assert "sheetDrawn++" in block and "if (hits.Length != 1)\n                                drawnUnidentified++;" in block
    # identified_pin_count keeps its meaning (exactly one hit) for existing readers.
    assert "if (hits.Length == 1)\n                            identified++;" in SOURCE
