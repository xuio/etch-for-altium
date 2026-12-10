"""etch design source library (1.9.0, IR-1/IR-2): typed Python front end compiled to canonical project IR."""
from .compiler import (altium_auto_net_name, canonical_bytes, compile_design, compile_file, content_hash, lint_source,
                       load_design, split_documents)
from .core import (Board, DesignError, Footprint, Interface, Library, Module, Net, Part, Pin, Symbol, deg, mil, mm, nm,
                   parse_value, um)
from .schematic import Length, PinEnd, PlacedSymbol, Sheet, from_tcoord, length, pins, point, to_tcoord

__all__ = [
    "Board", "DesignError", "Footprint", "Interface", "Length", "Library", "Module", "Net", "Part", "Pin", "altium_auto_net_name",
    "canonical_bytes", "compile_design", "compile_file", "content_hash", "deg", "lint_source", "load_design",
    "from_tcoord", "length", "mil", "mm", "nm", "parse_value", "PinEnd", "pins", "PlacedSymbol", "point", "Sheet",
    "split_documents", "Symbol", "to_tcoord", "um",
]
