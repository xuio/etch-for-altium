"""etch design source library (1.9.0, IR-1/IR-2): typed Python front end compiled to canonical project IR."""
from .compiler import (altium_auto_net_name, canonical_bytes, compile_design, compile_file, content_hash, lint_source,
                       load_design, split_documents)
from .core import (Board, DesignError, Footprint, Interface, Library, Module, Net, Part, Pin, Symbol, deg, mil, mm, nm,
                   parse_value, um)

__all__ = [
    "Board", "DesignError", "Footprint", "Interface", "Library", "Module", "Net", "Part", "Pin", "altium_auto_net_name",
    "canonical_bytes", "compile_design", "compile_file", "content_hash", "deg", "lint_source", "load_design",
    "mil", "mm", "nm", "parse_value", "split_documents", "Symbol", "um",
]
