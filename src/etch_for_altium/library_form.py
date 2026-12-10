"""Short, readable form of a library bundle (``org.etch.library-bundle``) and its exact expansion.

The host reads and writes the *full* form: every field of every primitive, lengths as integers in
Altium's internal unit (``*_internal``, 1 mil = 10000), enums and colours as Altium integers, and
three per-layer copies of each pad's shape and size. ``etch pull`` writes the *short* form instead:

* values equal to Altium's default are left out (they read back as the default);
* a pad whose layers are all the same carries one ``shape`` / ``x_size`` / ``y_size``;
* lengths carry a unit and drop the ``_internal`` suffix (``"x_size": "0.8mm"``; mil on symbols: ``"length": "200mil"``);
  a bare number is refused (``BARE_LENGTH``, H170), on footprints and symbols alike (no implied unit);
* layers use the names Altium's UI shows (``"Top Layer"``, ``"Mechanical 15"``);
* enums use the names Altium's UI shows (``"orientation": "180 Degrees"``, ``"electrical": "Passive"``);
* colours are ``#RRGGBB``;
* host-local transport hints (``model_path``, ``native_path``, raw hashes) are left out and
  rebuilt when the bundle is staged for apply.

:func:`expand` accepts the short form, the full form and any mix (``*_internal`` or ``*_coord`` integers in Altium
coordinates, 1 mil = 10000, the unit stated by the name;
numeric enums, Altium colour integers, ``round`` for ``rounded``, numbers for angles) and returns
the full form. :func:`compact` is its inverse on host output: ``expand(compact(x)) == x``.
The bundle's ``content_hash`` is always the hash of the full form, so a short file and the
full file it came from carry the same hash and plan identically.
"""

from __future__ import annotations

from copy import deepcopy
from decimal import Decimal, InvalidOperation, ROUND_HALF_EVEN, ROUND_HALF_UP
import re
from typing import Any

from . import etch_lengths
from .ir_namespace import matches

BUNDLE_SCHEMA = "org.etch.library-bundle"

# --------------------------------------------------------------------------- lengths

#: Altium internal units per unit of each accepted length suffix.
UNIT_COORDS = {"mm": Decimal(100_000_000) / Decimal(254), "mil": Decimal(10_000), "in": Decimal(10_000_000)}
_MM_PER_COORD = Decimal("0.00000254")
_LENGTH_RE = re.compile(r"^\s*([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?)\s*(mm|mil|mils|in|inch)?\s*$", re.IGNORECASE)

#: Primitive fields that hold lengths, named without the ``_internal`` suffix.
LENGTH_FIELDS = frozenset({
    "x", "y", "x1", "y1", "x2", "y2", "x_size", "y_size", "mid_x_size", "mid_y_size", "bottom_x_size",
    "bottom_y_size", "corner_radius", "hole_size", "hole_width", "hole_positive_tolerance",
    "hole_negative_tolerance", "paste_mask_expansion", "solder_mask_expansion", "solder_mask_bottom_expansion",
    "offset_x", "offset_y", "mid_offset_x", "mid_offset_y", "bottom_offset_x", "bottom_offset_y",
    "width", "length", "size",
    "radius", "secondary_radius", "designator_margin", "center_x", "center_y", "location_x", "location_y", "model_dz",
    "standoff_height", "overall_height", "model_origin", "main_contour", "holes", "inverted_border",
    "inverted_rect_width", "inverted_rect_height", "ttf_text_width", "ttf_text_height", "ttf_offset",
    "multiline_width", "multiline_height", "at", "corner", "vertices",
})


class FormError(ValueError):
    """A short-form value etch cannot read; ``code`` is the stable error code."""

    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code


def coords_to_mm(value: int) -> str:
    """The shortest ``"<decimal>mm"`` that :func:`length_to_coords` turns back into exactly ``value``."""
    exact = Decimal(value) * _MM_PER_COORD
    for places in range(0, 9):
        candidate = exact.quantize(Decimal(1).scaleb(-places), rounding=ROUND_HALF_EVEN)
        if _to_coords(candidate, UNIT_COORDS["mm"]) == value:
            break
    else:  # unreachable: 8 places is the exact value
        candidate = exact
    text = format(candidate.normalize(), "f")
    if "." in text:
        text = text.rstrip("0").rstrip(".")
    return ("0" if text in {"-0", ""} else text) + "mm"


def _to_coords(amount: Decimal, per_unit: Decimal) -> int:
    return int((amount * per_unit).quantize(Decimal(1), rounding=ROUND_HALF_UP))


def length_to_coords(value: Any, field: str, *, bare_unit: str = "mm") -> int:
    """A length (``"0.8mm"``, ``"31.5mil"``, ``"0.1in"``, a bare number in ``bare_unit``) in internal units."""
    if isinstance(value, bool):
        raise FormError("LENGTH_INVALID", f"{field}: a length, not {value!r}")
    if isinstance(value, int):
        return value if bare_unit == "coord" else _to_coords(Decimal(value), UNIT_COORDS[bare_unit])
    if isinstance(value, float):
        value = repr(value)
    if isinstance(value, str):
        match = _LENGTH_RE.match(value)
        if match:
            try:
                amount = Decimal(match.group(1))
            except InvalidOperation:
                amount = None
            if amount is not None and amount.is_finite():
                unit = (match.group(2) or "").lower()
                unit = {"mils": "mil", "inch": "in"}.get(unit, unit)
                if not unit:
                    if bare_unit == "coord":
                        if amount != amount.to_integral_value():
                            raise FormError("LENGTH_INVALID", f"{field}: internal units are integers, not {value!r}")
                        return int(amount)
                    unit = bare_unit
                return _to_coords(amount, UNIT_COORDS[unit])
    raise FormError("LENGTH_INVALID", f"{field}: expected a length such as \"0.8mm\", \"31.5mil\" or \"0.1in\", not {value!r}")


#: Nanometres per unit, for the formats whose full form counts lengths in nm (``*_nm``).
UNIT_NM = {"mm": Decimal(1_000_000), "mil": Decimal(25_400), "in": Decimal(25_400_000)}


def length_to_nm(value: Any, field: str) -> int:
    """A length (``"0.8mm"``, ``"200mil"``, ``"0.1in"``, a bare number in mm) in whole nanometres."""
    if isinstance(value, list):
        return [length_to_nm(item, field) for item in value]  # type: ignore[return-value]
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        value = repr(value)
    if isinstance(value, str) and (match := _LENGTH_RE.match(value)):
        unit = {"mils": "mil", "inch": "in"}.get((match.group(2) or "mm").lower(), (match.group(2) or "mm").lower())
        try:
            amount = Decimal(match.group(1))
        except InvalidOperation:
            amount = None
        if amount is not None and amount.is_finite():
            return int((amount * UNIT_NM[unit]).quantize(Decimal(1), rounding=ROUND_HALF_UP))
    raise FormError("LENGTH_INVALID", f"{field}: expected a length such as \"0.8mm\", \"200mil\" or \"0.1in\", not {value!r}")


def _length_in(value: Any, field: str) -> int:
    """A short-form length (``"0.8mm"``, ``"200mil"``) in Altium coordinates; a bare number is refused (H170).

    Any JSON number (``0.8``, ``200``) or unitless text (``"0.8"``) is ``BARE_LENGTH`` naming the field path; other
    text goes through :func:`etch_lengths.parse_length` (whole nm or refused), then to the nearest coordinate.
    """
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        raise FormError("BARE_LENGTH", f"{field}: {value!r} has no unit; write e.g. '{value}mm' or '{value}mil' "
                        f"(or {field.rpartition('.')[2]}_coord for Altium coordinates, 1 mil = 10000)")
    try:
        return etch_lengths.nm_to_coord(etch_lengths.parse_length(value, field))
    except etch_lengths.LengthError as error:
        raise FormError(error.code, str(error)) from None


def _coord_in(value: Any, field: str) -> int:
    """A ``*_internal`` / ``*_coord`` value: an int in Altium coordinates (the unit the field name states)."""
    if isinstance(value, float):
        raise FormError("FLOAT_QUANTITY", f"{field}: float {value!r}; Altium coordinates are integers (1 mil = 10000)")
    if isinstance(value, bool) or not isinstance(value, int):
        raise FormError("LENGTH_SYNTAX", f"{field}: {value!r} is not an integer Altium coordinate (1 mil = 10000); "
                        "write the length without the suffix and with a unit, e.g. '0.8mm'")
    if abs(value) > etch_lengths.INT32_MAX:
        raise FormError("LENGTH_OUT_OF_RANGE", f"{field}: coordinate {value} is beyond Altium's int32 range")
    return value


def _lengths_in(value: Any, field: str, convert: Any) -> Any:
    if isinstance(value, list):
        return [_lengths_in(item, field, convert) for item in value]
    return convert(value, field)


def coords_to_mil(value: int) -> str:
    """``value`` in mil (exact: 1 mil = 10000 internal units), e.g. ``"200mil"``."""
    if value % 50:  # not a whole nm in mil text (2.54 nm per coordinate): the shortest exact mm text instead
        return coords_to_mm(value)
    text = format((Decimal(value) / UNIT_COORDS["mil"]).normalize(), "f")
    if "." in text:
        text = text.rstrip("0").rstrip(".")
    return ("0" if text in {"-0", ""} else text) + "mil"


def coords_to_length(value: int, unit: str = "mm") -> str:
    """The written form of a length: mil on the schematic side, mm on the PCB side."""
    return coords_to_mil(value) if unit == "mil" else coords_to_mm(value)


def _lengths_out(value: Any, unit: str = "mm") -> Any:
    if isinstance(value, list):
        return [_lengths_out(item, unit) for item in value]
    if isinstance(value, int) and not isinstance(value, bool):
        return coords_to_length(value, unit)
    return value


# --------------------------------------------------------------------------- layer names

#: Altium layer IDs (as the library host writes them) -> the name Altium's UI shows. Numbered layers are
#: handled by :data:`_NUMBERED_LAYERS`. Both spellings are accepted on input.
LAYER_UI_NAMES = {
    "TopLayer": "Top Layer", "BottomLayer": "Bottom Layer", "MultiLayer": "Multi-Layer",
    "TopOverlay": "Top Overlay", "BottomOverlay": "Bottom Overlay", "TopPaste": "Top Paste",
    "BottomPaste": "Bottom Paste", "TopSolder": "Top Solder", "BottomSolder": "Bottom Solder",
    "KeepOutLayer": "Keep-Out Layer", "DrillGuide": "Drill Guide", "DrillDrawing": "Drill Drawing",
}
_NUMBERED_LAYERS = (("Mechanical", "Mechanical "), ("MidLayer", "Mid-Layer "), ("InternalPlane", "Internal Plane "))
_LAYER_IDS = {re.sub(r"[\s_-]", "", name).lower(): layer_id for layer_id, name in LAYER_UI_NAMES.items()}


def layer_ui_name(value: Any) -> Any:
    """Altium's UI name for a layer ID (``TopLayer`` -> ``Top Layer``, ``Mechanical15`` -> ``Mechanical 15``)."""
    if not isinstance(value, str):
        return value
    if value in LAYER_UI_NAMES:
        return LAYER_UI_NAMES[value]
    for prefix, ui in _NUMBERED_LAYERS:
        match = re.fullmatch(prefix + r"(\d+)", value)
        if match:
            return ui + match.group(1)
    return value


def layer_id_name(value: Any) -> Any:
    """The layer ID spelling for an Altium UI name or an ID (both accepted, any case and spacing)."""
    if not isinstance(value, str):
        return value
    key = re.sub(r"[\s_-]", "", value).lower()
    if key in _LAYER_IDS:
        return _LAYER_IDS[key]
    for prefix, _ui in _NUMBERED_LAYERS:
        match = re.fullmatch(prefix.lower() + r"(\d+)", key)
        if match:
            return prefix + str(int(match.group(1)))
    return value


# --------------------------------------------------------------------------- enums, colours, synonyms

#: Altium enum values written with the names Altium's UI uses. The Altium number is always accepted too.
ENUMS: dict[tuple[str | None, str], dict[int, str]] = {
    ("pin", "electrical"): {0: "Input", 1: "I/O", 2: "Output", 3: "Open Collector", 4: "Passive",
                            5: "HiZ", 6: "Open Emitter", 7: "Power"},
    ("pad", "pad_mode"): {0: "Simple", 1: "Top-Middle-Bottom", 2: "Full Stack"},
    ("pad", "hole_type"): {0: "Round", 1: "Rect", 2: "Slot"},
    # IEEE symbol glyphs (Altium's TIeeeSymbol, in its order).
    ("ieee-symbol", "symbol"): {0: "No Symbol", 1: "Dot", 2: "Right Left Signal Flow", 3: "Clock", 4: "Active Low Input", 5: "Analog Signal In", 6: "Not Logic Connection", 7: "Shift Right", 8: "Postponed Output", 9: "Open Collector", 10: "HiZ", 11: "High Current", 12: "Pulse", 13: "Schmitt", 14: "Delay", 15: "Group Line", 16: "Group Bin", 17: "Active Low Output", 18: "Pi Symbol", 19: "Greater Equal", 20: "Less Equal", 21: "Sigma", 22: "Open Collector Pull Up", 23: "Open Emitter", 24: "Open Emitter Pull Up", 25: "Digital Signal In", 26: "And", 27: "Inverter", 28: "Or", 29: "Xor", 30: "Shift Left", 31: "Input Output", 32: "Open Circuit Output", 33: "Left Right Signal Flow", 34: "Bidirectional Signal Flow", 35: "Internal Pull Up", 36: "Internal Pull Down"},
    ("sch", "orientation"): {0: "0 Degrees", 1: "90 Degrees", 2: "180 Degrees", 3: "270 Degrees"},
    ("sch", "line_width"): {0: "Smallest", 1: "Small", 2: "Medium", 3: "Large"},
    ("sch", "line_style"): {0: "Solid", 1: "Dashed", 2: "Dotted", 3: "Dash Dotted"},
    ("sch", "justification"): {0: "Bottom Left", 1: "Bottom Center", 2: "Bottom Right", 3: "Center Left",
                               4: "Center", 5: "Center Right", 6: "Top Left", 7: "Top Center", 8: "Top Right"},
}
#: Pin IEEE symbol fields: Altium's glyph number per pin edge, written with the IEEE symbol names.
PIN_IEEE_FIELDS = ("symbol_inner", "symbol_inner_edge", "symbol_outer", "symbol_outer_edge")
for _field in PIN_IEEE_FIELDS:
    ENUMS[("pin", _field)] = ENUMS[("ieee-symbol", "symbol")]
#: Other spellings accepted on input (compared without case, spaces or punctuation).
ENUM_SYNONYMS: dict[str, dict[str, int]] = {
    "electrical": {"bidirectional": 1, "hiz": 5},
    "pad_mode": {"topmidbottom": 1, "localstack": 1, "externalstack": 2},
    "hole_type": {"square": 1, "rectangular": 1},
    "orientation": {"0": 0, "90": 1, "180": 2, "270": 3, "0deg": 0, "90deg": 1, "180deg": 2, "270deg": 3,
                    "right": 0, "up": 1, "left": 2, "down": 3},
    "line_style": {"dashdot": 3},
}

#: Component type of a footprint or symbol (Altium's "Component Type"; the host maps each token to the running
#: Altium's ``TComponentKind`` member by name). ``standard`` is the default and is left out of every form, so a
#: library without net ties or jumpers hashes exactly as before. UI names and Altium member names are accepted.
COMPONENT_KINDS = {"standard": "eComponentKind_Standard", "mechanical": "eComponentKind_Mechanical",
                   "graphical": "eComponentKind_Graphical", "net_tie_bom": "eComponentKind_NetTie_BOM",
                   "net_tie": "eComponentKind_NetTie_NoBOM", "standard_no_bom": "eComponentKind_Standard_NoBOM",
                   "jumper": "eComponentKind_Jumper"}
COMPONENT_KIND_DEFAULT = "standard"
_COMPONENT_KIND_SYNONYMS = {"nettieinbom": "net_tie_bom", "nettienobom": "net_tie", "standardnobom": "standard_no_bom",
                            "nettiebom": "net_tie_bom"}
NET_TIE_KINDS = frozenset({"net_tie", "net_tie_bom"})


def canonical_component_kind(value: Any, field: str = "component_kind") -> str:
    """Any accepted spelling of a component type -> its token (``net_tie``, ``jumper``, ...)."""
    if not isinstance(value, str):
        raise FormError("ENUM_INVALID", f"{field}: expected one of {', '.join(COMPONENT_KINDS)}, not {value!r}")
    key = _enum_key(value)
    for token, member in COMPONENT_KINDS.items():
        if key in (_enum_key(token), _enum_key(member)):
            return token
    if key in _COMPONENT_KIND_SYNONYMS:
        return _COMPONENT_KIND_SYNONYMS[key]
    raise FormError("ENUM_INVALID", f"{field}: expected one of {', '.join(COMPONENT_KINDS)} (or Altium's UI name), "
                    f"not {value!r}")


def _normalize_component_kind(spec: dict, where: str) -> None:
    if "component_kind" not in spec:
        return
    token = canonical_component_kind(spec["component_kind"], f"{where}.component_kind")
    if token == COMPONENT_KIND_DEFAULT:
        spec.pop("component_kind")
    else:
        spec["component_kind"] = token


PAD_SHAPES = {"rect": "rectangular", "rectangle": "rectangular", "rectangular": "rectangular", "erectangular": "rectangular",
              "round": "rounded", "rounded": "rounded", "erounded": "rounded",
              "octagon": "octagonal", "octagonal": "octagonal", "eoctagonal": "octagonal",
              "roundrect": "roundedrectangular", "roundedrect": "roundedrectangular",
              "roundedrectangle": "roundedrectangular", "roundedrectangular": "roundedrectangular",
              "eroundedrectangular": "roundedrectangular",
              # A custom-shape pad: pull writes "customshape" with its outline in `custom_shapes`; the outline is
              # compared, the x/y size fields stay as pulled (they are part of the content hash).
              "custom": "customshape", "customshape": "customshape", "ecustomshape": "customshape"}
SHAPE_FIELDS = ("shape", "top_shape", "mid_shape", "bottom_shape")
MASK_MODES = {"none": "none", "nomask": "none", "no": "none", "rule": "rule", "fromrule": "rule", "manual": "manual"}
MASK_MODE_FIELDS = ("paste_mask_expansion_mode", "solder_mask_expansion_mode")
COLOUR_FIELDS = ("color", "area_color", "color_3d")
_COLOUR_RE = re.compile(r"^#([0-9a-fA-F]{6})$")

#: Angle fields: strings in the full form (round-trip decimals); numbers are accepted.
ANGLE_FIELDS = ("rotation_deg", "hole_rotation_deg", "start_deg", "end_deg", "start_angle_deg", "end_angle_deg", "model_planar_rotation", "model_rotation")


def _enum_table(lib: str, kind: str, field: str) -> dict[int, str] | None:
    return ENUMS.get((kind, field)) or (ENUMS.get(("sch", field)) if lib == "SchLib" else None)


def _enum_key(value: str) -> str:
    return re.sub(r"[^a-z0-9]", "", value.lower())


def _enum_in(lib: str, kind: str, field: str, value: Any) -> Any:
    table = _enum_table(lib, kind, field)
    if table is None or isinstance(value, bool):
        return value
    if isinstance(value, int):
        # orientation in degrees (90/180/270) or Altium's 0..3
        return {90: 1, 180: 2, 270: 3}.get(value, value) if field == "orientation" else value
    if not isinstance(value, str):
        return value
    key = _enum_key(value)
    for number, name in table.items():
        if key == _enum_key(name):
            return number
    synonyms = ENUM_SYNONYMS.get(field, {})
    if key in synonyms:
        return synonyms[key]
    if re.fullmatch(r"-?\d+", value.strip()):
        return int(value.strip())
    raise FormError("ENUM_INVALID", f"{kind}.{field}: expected one of {', '.join(table.values())} (or the Altium number), not {value!r}")


def _enum_out(lib: str, kind: str, field: str, value: Any) -> Any:
    table = _enum_table(lib, kind, field)
    if table is None or isinstance(value, bool) or not isinstance(value, int):
        return value
    return table.get(value, value)


def colour_to_hex(value: int) -> str:
    """Altium's BGR colour integer as ``#RRGGBB``."""
    return "#{:02X}{:02X}{:02X}".format(value & 0xFF, (value >> 8) & 0xFF, (value >> 16) & 0xFF)


def hex_to_colour(value: str, field: str) -> int:
    match = _COLOUR_RE.match(value.strip())
    if not match:
        raise FormError("COLOR_INVALID", f"{field}: expected #RRGGBB or an Altium colour integer, not {value!r}")
    rgb = int(match.group(1), 16)
    return ((rgb >> 16) & 0xFF) | (rgb & 0xFF00) | ((rgb & 0xFF) << 16)


def canonical_shape(value: Any, field: str = "shape") -> Any:
    if not isinstance(value, str):
        return value
    key = re.sub(r"[\s_-]", "", value).lower()
    if key not in PAD_SHAPES:
        raise FormError("PAD_SHAPE_INVALID", f"{field}: expected rectangular, rounded, roundedrectangular, octagonal or customshape, not {value!r}")
    return PAD_SHAPES[key]


def _angle_in(value: Any) -> Any:
    if isinstance(value, list):
        return [_angle_in(item) for item in value]
    if isinstance(value, bool):
        return value
    if isinstance(value, int):
        return str(value)
    if isinstance(value, float):
        text = repr(value)
        return text[:-2] if text.endswith(".0") else text
    return value


# --------------------------------------------------------------------------- defaults

_PCB_COMMON = {"keepout": False, "locked": False, "enabled": True, "union_index": 0,
               "tenting_top": False, "tenting_bottom": False, "testpoint_top": False, "testpoint_bottom": False,
               "assembly_testpoint_top": False, "assembly_testpoint_bottom": False,
               "paste_mask_expansion_internal": 0, "solder_mask_expansion_internal": 0}
_PCB_NO_MASK = {"paste_mask_enabled": False, "paste_mask_expansion_mode": "none", "solder_mask_expansion_mode": "none"}
_FONT = {"name": "Times New Roman", "size_internal": 10, "rotation": 0, "underline": False, "italic": False,
         "bold": False, "strikeout": False}
_SCH_TEXT = {"area_color": 12632256, "color": 8388608, "allow_database_synchronize": True,
             "allow_library_synchronize": True, "autoposition": True, "hidden": False, "justification": 0,
             "mirrored": False, "orientation": 0, "parameter_type": 0, "read_only_state": 0, "show_name": False,
             "text_horz_anchor": 0, "text_vert_anchor": 0, "font_spec": _FONT}

#: (library kind, primitive kind) -> fields the host always writes, with Altium's default value.
DEFAULTS: dict[tuple[str, str], dict[str, Any]] = {
    ("PcbLib", "pad"): {**_PCB_COMMON, "paste_mask_enabled": True, "paste_mask_expansion_mode": "rule",
                        "solder_mask_expansion_mode": "rule", "pad_mode": 0, "corner_radius_internal": 0,
                        "hole_size_internal": 0, "hole_width_internal": 0, "hole_type": 0, "drill_type": 0,
                        "hole_rotation_deg": "0", "hole_positive_tolerance_internal": 2147483647,
                        "hole_negative_tolerance_internal": 2147483647, "jumper_id": 0, "plated": True,
                        "solder_mask_expansion_from_hole_edge": False, "rotation_deg": "0"},
    ("PcbLib", "track"): {**_PCB_COMMON, **_PCB_NO_MASK},
    ("PcbLib", "arc"): {**_PCB_COMMON, **_PCB_NO_MASK},
    ("PcbLib", "fill"): {**_PCB_COMMON, **_PCB_NO_MASK, "rotation_deg": "0"},
    ("PcbLib", "text"): {**_PCB_COMMON, **_PCB_NO_MASK, "rotation_deg": "0", "mirror": False, "bold": False,
                         "italic": False, "inverted": False, "multiline": False, "word_wrap": False,
                         "use_inverted_rectangle": False, "inverted_border_internal": 0, "ttf_offset_internal": 0,
                         "multiline_width_internal": 0, "multiline_height_internal": 0},
    ("PcbLib", "region"): dict(_PCB_COMMON),
    ("PcbLib", "via"): dict(_PCB_COMMON),
    ("PcbLib", "component-body"): {**_PCB_COMMON, **_PCB_NO_MASK, "projection": 0, "opacity": "1", "embedded": True,
                                   "override_color": False, "model_dz_internal": 0, "standoff_height_internal": 0,
                                   "model_planar_rotation": "0", "model_rotation": ["0", "0", "0"],
                                   "model_origin_internal": [0, 0]},
    ("SchLib", "parameter"): {"part": 0, "display_mode": 0, **_SCH_TEXT},
    ("SchLib", "designator"): {"part": 0, "display_mode": 0, **_SCH_TEXT, "name": "Designator", "read_only_state": 1},
    ("SchLib", "pin"): {"part": 1, "display_mode": 0, "area_color": 12632256, "color": 0, "electrical": 4,
                        "hidden": False, "orientation": 0, "show_designator": True, "show_name": True,
                        "symbol_line_width": 0},
    ("SchLib", "label"): {"part": 1, "display_mode": 0, "area_color": 12632256, "color": 8388608,
                          "justification": 0, "mirrored": False, "orientation": 0, "font_spec": _FONT},
    ("SchLib", "line"): {"part": 1, "display_mode": 0, "area_color": 12632256, "line_style": 0},
    ("SchLib", "polyline"): {"part": 1, "display_mode": 0, "area_color": 12632256, "solid": True, "transparent": False},
    ("SchLib", "rectangle"): {"part": 1, "display_mode": 0, "transparent": False},
    ("SchLib", "polygon"): {"part": 1, "display_mode": 0, "transparent": False},
    ("SchLib", "ellipse"): {"part": 1, "display_mode": 0, "transparent": False},
    ("SchLib", "arc"): {"part": 1, "display_mode": 0, "area_color": 12632256},
    ("SchLib", "elliptical-arc"): {"part": 1, "display_mode": 0},
    ("SchLib", "text"): {"part": 1, "display_mode": 0},
    ("SchLib", "ieee-symbol"): {"part": 1, "display_mode": 0, "orientation": 0, "mirrored": False},
}
#: Fields the default fill skips when an older form marker is present (font_id = pre-font_spec symbol IR).
_SKIP_DEFAULT_WHEN = {"font_spec": "font_id"}

SYMBOL_SPEC_DEFAULTS = {"part_count": 1, "display_mode_count": 1, "show_hidden_pins": False}
IMPLEMENTATION_DEFAULTS = {"database_datalinks_locked": False, "database_model": False, "datalinks_locked": False,
                           "integrated_model": False, "use_component_library": False, "is_current": True,
                           "model_item_guid": "", "model_revision_guid": "", "model_vault_guid": "",
                           "model_type": "PCBLIB"}
RESOURCE_DEFAULTS = {"ownership": "managed"}
BUNDLE_DEFAULTS = {
    "coordinate_system": {"angle_encoding": "round-trip-decimal-string", "linear_unit": "pm",
                          "native_envelope_unit": "tcoord", "native_tcoord_pm": 2540},
    "layer_profile": {"ambiguities": [], "id": "native-layer-identities", "roles": {},
                      "schema": "org.etch.library-layer-profile", "version": "1.0.0"},
    "loss_report": {"blockers": [], "complete": True, "schema": "org.etch.library-loss-report", "version": "1.0.0"},
    "generator_sources": [],
    "assets": [],
}
#: Host-local transport hints: never part of the content hash, rebuilt when the bundle is staged.
BODY_TRANSPORT = ("model_path", "model_asset_sha256", "model_checksum")
ASSET_TRANSPORT = ("native_path", "raw_sha256")

_LAYERS = (("top_shape", "x_size_internal", "y_size_internal"),
           ("mid_shape", "mid_x_size_internal", "mid_y_size_internal"),
           ("bottom_shape", "bottom_x_size_internal", "bottom_y_size_internal"))


#: Always written: they name the document.
BUNDLE_IDENTITY = {"schema": BUNDLE_SCHEMA, "version": "1.0.0"}


def is_bundle(document: Any) -> bool:
    """A library bundle in any form (a hand-written short file may leave out ``schema``)."""
    if not isinstance(document, dict):
        return False
    if "schema" in document:
        return matches(document.get("schema"), BUNDLE_SCHEMA)
    return isinstance(document.get("resources"), list) and "library_kind" in document


def _library_kind(document: dict, resource: dict | None = None) -> str:
    kind = str(document.get("library_kind") or "").lower()
    if kind in {"pcblib", "schlib"}:
        return "PcbLib" if kind == "pcblib" else "SchLib"
    address = str((resource or {}).get("address") or "")
    return "SchLib" if address.startswith("schlib.") else "PcbLib"


# --------------------------------------------------------------------------- expand

def _expand_pad(p: dict, where: str) -> None:
    for field in SHAPE_FIELDS:
        if field in p:
            p[field] = canonical_shape(p[field], f"{where}.{field}")
    if "shape" not in p and "top_shape" not in p:
        return  # not a pad etch can write; validation reports it
    for row in p.get("stack_layers") or []:
        if isinstance(row, dict) and "shape" in row:
            row["shape"] = canonical_shape(row["shape"], f"{where}.stack_layers.{row.get('layer')}.shape")
    mode = p.get("pad_mode", 0)
    if "shape" in p and "top_shape" in p and p["shape"] != p["top_shape"]:
        rest = {p.get("mid_shape", p["top_shape"]), p.get("bottom_shape", p["top_shape"])}
        if mode == 0 and rest == {p["top_shape"]}:
            # An older long-form file where only `shape` was edited: `shape` wins.
            for field, _, _ in _LAYERS:
                p[field] = p["shape"]
        else:
            raise FormError("PAD_SHAPE_CONFLICT",
                            f"{where}: shape {p['shape']!r} and top_shape {p['top_shape']!r} disagree; set shape for a pad "
                            "whose layers are all the same, or the per-layer *_shape fields, not both")
    shape = p.get("shape", p.get("top_shape"))
    p["shape"] = shape
    for field, _, _ in _LAYERS:
        p.setdefault(field, shape)
    for axis in ("x", "y"):
        if f"{axis}_size_internal" not in p:
            continue  # not a pad etch can write; validation reports it
        mid, bottom = f"mid_{axis}_size_internal", f"bottom_{axis}_size_internal"
        top = p[f"{axis}_size_internal"]
        if mode == 0 and p.get(mid, top) == p.get(bottom, top):
            # A simple pad has one size on every layer: x_size/y_size win (the one-line size edit).
            p[mid] = p[bottom] = top
        p.setdefault(mid, top)
        p.setdefault(bottom, top)


def expand_primitive(primitive: dict, lib: str, where: str = "primitive") -> dict:
    """One primitive in any accepted form -> the full host form."""
    if not isinstance(primitive, dict):
        return primitive
    p: dict = {}
    kind = primitive.get("kind")
    for key, value in primitive.items():
        base = key[:-9] if key.endswith("_internal") else key[:-6] if key.endswith("_coord") else key
        if base in LENGTH_FIELDS:
            spellings = [name for name in (base, base + "_internal", base + "_coord") if name in primitive]
            if len(spellings) > 1:
                raise FormError("FIELD_DUPLICATE", f"{where}: both {spellings[0]} and {spellings[1]} are set; keep one")
            p[base + "_internal"] = _lengths_in(value, f"{where}.{key}", _length_in if key == base else _coord_in)
        else:
            p[key] = deepcopy(value)
    for key in list(p):
        if key in ANGLE_FIELDS:
            p[key] = _angle_in(p[key])
        elif key in COLOUR_FIELDS and isinstance(p[key], str):
            p[key] = hex_to_colour(p[key], f"{where}.{key}")
        elif key == "layer":
            p[key] = layer_id_name(p[key])
        elif key in MASK_MODE_FIELDS and isinstance(p[key], str):
            mode = re.sub(r"[\s_-]", "", p[key]).lower()
            if mode not in MASK_MODES:
                raise FormError("MASK_MODE_INVALID", f"{where}.{key}: expected rule, manual or none, not {p[key]!r}")
            p[key] = MASK_MODES[mode]
        elif isinstance(kind, str):
            p[key] = _enum_in(lib, kind, key, p[key])
    if isinstance(p.get("font_spec"), dict) and "size" in p["font_spec"]:
        if "size_internal" in p["font_spec"]:
            raise FormError("FIELD_DUPLICATE", f"{where}.font_spec: both size and size_internal are set; keep one")
        p["font_spec"] = {("size_internal" if key == "size" else key): value for key, value in p["font_spec"].items()}
    if kind == "pad" and lib == "PcbLib":
        _expand_pad(p, where)
    for key, value in DEFAULTS.get((lib, str(kind)), {}).items():
        if key not in p and _SKIP_DEFAULT_WHEN.get(key) not in p:
            p[key] = deepcopy(value)
    if lib == "SchLib" and kind == "pin":
        # A pin IEEE symbol is carried only when set: "No Symbol" (0) is the same as leaving the field out.
        for key in PIN_IEEE_FIELDS:
            if p.get(key) == 0:
                p.pop(key)
    return p


def _expand_implementation(implementation: dict, description: Any) -> dict:
    item = deepcopy(implementation)
    for key, value in IMPLEMENTATION_DEFAULTS.items():
        item.setdefault(key, value)
    if "description" not in item and isinstance(description, str):
        item["description"] = description
    if "datafile_links" not in item and str(item.get("model_type", "")).upper() == "PCBLIB" and "model_name" in item:
        item["datafile_links"] = [{"entity_name": item["model_name"], "file_kind": "PCBLib", "location": ""}]
    return item


def expand(document: dict) -> dict:
    """Any accepted bundle form -> the full form the host reads. Idempotent on the full form."""
    if not is_bundle(document):
        return document
    result = deepcopy(document)
    for key, value in {**BUNDLE_IDENTITY, **BUNDLE_DEFAULTS}.items():
        result.setdefault(key, deepcopy(value))
    for index, resource in enumerate(result.get("resources") or []):
        if not isinstance(resource, dict):
            continue
        for key, value in RESOURCE_DEFAULTS.items():
            resource.setdefault(key, value)
        lib = _library_kind(result, resource)
        spec = resource.get("spec")
        if not isinstance(spec, dict):
            continue
        name = resource.get("name") or resource.get("address") or f"resources[{index}]"
        _normalize_component_kind(spec, str(name))
        if lib == "SchLib":
            for key, value in SYMBOL_SPEC_DEFAULTS.items():
                spec.setdefault(key, value)
            if isinstance(spec.get("implementations"), list):
                spec["implementations"] = [_expand_implementation(item, spec.get("description"))
                                           if isinstance(item, dict) else item for item in spec["implementations"]]
        if isinstance(spec.get("primitives"), list):
            spec["primitives"] = [expand_primitive(item, lib, f"{name}.primitives[{position}]")
                                  for position, item in enumerate(spec["primitives"])]
    return result


# --------------------------------------------------------------------------- compact

def compact_primitive(primitive: dict, lib: str, *, transport: bool = False) -> dict:
    """One full-form primitive -> the short readable form (exact inverse of :func:`expand_primitive`)."""
    p = dict(primitive)
    kind = p.get("kind")
    if kind == "pad" and lib == "PcbLib" and all(field in p for layer in _LAYERS for field in layer) \
            and p.get("shape") == p["top_shape"]:
        stacks = {tuple(p[field] for field in layer) for layer in _LAYERS}
        if len(stacks) == 1 and p.get("pad_mode", 0) == 0:
            for field in ("top_shape", "mid_shape", "bottom_shape", "mid_x_size_internal", "mid_y_size_internal",
                          "bottom_x_size_internal", "bottom_y_size_internal"):
                p.pop(field)
        elif len(stacks) > 1 or p.get("pad_mode", 0) != 0:
            if p.get("pad_mode", 0) != 0:
                p.pop("shape")
    for key, value in DEFAULTS.get((lib, str(kind)), {}).items():
        if key in p and p[key] == value and _SKIP_DEFAULT_WHEN.get(key) not in p:
            p.pop(key)
    if not transport and kind == "component-body":
        for key in BODY_TRANSPORT:
            p.pop(key, None)
    if isinstance(p.get("font_spec"), dict) and "size_internal" in p["font_spec"]:
        # A point size, written as "size" (the suffix-free spelling); "size_internal" is still read.
        p["font_spec"] = {("size" if key == "size_internal" else key): value for key, value in p["font_spec"].items()}
    out: dict = {}
    unit = "mil" if lib == "SchLib" else "mm"
    for key, value in p.items():
        if key.endswith("_internal") and key[:-9] in LENGTH_FIELDS:
            out[key[:-9]] = _lengths_out(value, unit)
        elif key == "layer":
            out[key] = layer_ui_name(value)
        elif key in COLOUR_FIELDS and isinstance(value, int) and not isinstance(value, bool) and 0 <= value <= 0xFFFFFF:
            out[key] = colour_to_hex(value)
        elif isinstance(kind, str):
            out[key] = _enum_out(lib, kind, key, value)
        else:
            out[key] = value
    return out


def _compact_implementation(implementation: dict, description: Any) -> dict:
    item = dict(implementation)
    links = item.get("datafile_links")
    if str(item.get("model_type", "")).upper() == "PCBLIB" and "model_name" in item and \
            links == [{"entity_name": item["model_name"], "file_kind": "PCBLib", "location": ""}]:
        item.pop("datafile_links")
    if "description" in item and item["description"] == description:
        item.pop("description")
    for key, value in IMPLEMENTATION_DEFAULTS.items():
        if key in item and item[key] == value:
            item.pop(key)
    return item


def compact(document: dict, *, transport: bool = False) -> dict:
    """Full-form bundle -> the short form ``etch pull`` writes. ``content_hash`` is kept (it is the full form's).

    ``expand(compact(x)) == x`` for every full-form bundle the host writes, except for the host-local
    transport hints, which are dropped unless ``transport`` is set and rebuilt at staging.
    """
    if not is_bundle(document):
        return document
    result = deepcopy(document)
    for key, value in BUNDLE_DEFAULTS.items():
        if key in result and result[key] == value:
            result.pop(key)
    if not transport:
        for asset in result.get("assets") or []:
            if isinstance(asset, dict):
                for key in ASSET_TRANSPORT:
                    asset.pop(key, None)
    for resource in result.get("resources") or []:
        if not isinstance(resource, dict):
            continue
        for key, value in RESOURCE_DEFAULTS.items():
            if resource.get(key) == value:
                resource.pop(key)
        lib = _library_kind(document, resource)
        spec = resource.get("spec")
        if not isinstance(spec, dict):
            continue
        if spec.get("component_kind") == COMPONENT_KIND_DEFAULT:
            spec.pop("component_kind")
        if lib == "SchLib":
            if isinstance(spec.get("implementations"), list):
                spec["implementations"] = [_compact_implementation(item, spec.get("description"))
                                           if isinstance(item, dict) else item for item in spec["implementations"]]
            for key, value in SYMBOL_SPEC_DEFAULTS.items():
                if key in spec and spec[key] == value:
                    spec.pop(key)
        if isinstance(spec.get("primitives"), list):
            spec["primitives"] = [compact_primitive(item, lib, transport=transport) if isinstance(item, dict) else item
                                  for item in spec["primitives"]]
    return result


