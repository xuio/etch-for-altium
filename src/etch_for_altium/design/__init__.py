"""etch design source library (1.9.0, IR-1/IR-2): typed Python front end compiled to canonical project IR."""
from .compiler import (altium_auto_net_name, canonical_bytes, compile_design, compile_file, content_hash, lint_source,
                       load_design, split_documents)
from .core import (Board, DesignError, Footprint, Interface, Library, Module, Net, Part, Pin, Symbol, deg, mil, mm, nm,
                   parse_value, um)
from .header import (Copper, Dielectric, DiffPair, Hole, NetClass, Outline, Rule, Stackup,
                     compare_applied)
from .layout import Place, Room
from .pours import Pour, board_margin
from .route import Placement, Routes, ViaStyle, at, compile_routes, mark, pad
from .schematic import Length, PinEnd, PlacedSymbol, Sheet, from_tcoord, length, pins, point, to_tcoord

__all__ = [
    "Board", "Copper", "Dielectric", "DiffPair", "Hole", "NetClass", "Outline", "Rule", "Stackup", "compare_applied", "DesignError", "Footprint", "Interface", "Length", "Library", "Module", "Net", "Part", "Pin", "altium_auto_net_name",
    "canonical_bytes", "compile_design", "compile_file", "content_hash", "deg", "lint_source", "load_design",
    "from_tcoord", "length", "mil", "mm", "nm", "parse_value", "PinEnd", "pins", "PlacedSymbol", "point", "Sheet",
    "Place", "Placement", "Pour", "Room", "board_margin", "Routes", "ViaStyle", "at", "compile_routes", "mark", "pad",
    "split_documents", "Symbol", "to_tcoord", "um",
]
