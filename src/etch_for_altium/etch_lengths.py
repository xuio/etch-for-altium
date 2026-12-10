"""Lengths with units (H170): the one parser and formatter for every length or coordinate etch takes.

Twin of ``native/managed-plugin/src/Etch.ProviderData/LengthCore.cs``; both read the shared vectors in
``tests/fixtures/length_vectors.json`` and must give the same nm or the same code for every case.

Internal unit: integer nanometres (nm), converted once at the input edge, exact or refused.

Parse (``parse_length(value)``):
- Accepted: a string ``<number><unit>``. Number: optional sign (``+``/``-``), decimal digits, optional ``.``
  followed by at least one digit (``0.25``, ``-3``, ``+1.5``); no leading ``.`` (``.5mm``), no trailing ``.``
  (``5.mm``), no exponent (``1e3mm``), no digit separators. Unit: ``nm``, ``um``, ``mm``, ``mil``, ``in``,
  ASCII case-insensitive (``MM``, ``Mil``). Spaces and tabs are allowed around the text and between number and
  unit (``" 0.25 mm "``); nothing else. At most 64 characters.
- Result: integer nm = number x unit factor (nm 1, um 1000, mm 1e6, mil 25400, in 25400000), exact decimal
  arithmetic; ``-0mm`` is 0.
- Refusals (``LengthError.code``):
  ``BARE_LENGTH`` an int, or a string that is a number without a unit (``"0.25"``, ``7``);
  ``FLOAT_QUANTITY`` a float (``0.25``; a JSON number with ``.`` or an exponent);
  ``LENGTH_UNIT_UNKNOWN`` a number followed by letters that are not a unit (``"5cm"``, ``"5px"``);
  ``LENGTH_SYNTAX`` any other string (empty, ``"abc"``, ``"1e3mm"``, ``".5mm"``, ``"1,5mm"``) or a value that
  is not a string or number (bool, None, list, dict);
  ``QUANTITY_PRECISION`` not a whole number of nm (``"0.1nm"``, ``"0.0001um"``);
  ``LENGTH_OUT_OF_RANGE`` ``|nm|`` above ``MAX_NM`` (1e12 nm = 1 km).
- Fields whose name states the unit (``*_nm``, ``*_um``, ``*_mm``, ``*_mil``, ``*_in``; ``parse_length_field``)
  take an int in that unit (``width_nm: 250000``, ``grid_mil: 50``); a float there is ``FLOAT_QUANTITY``, any
  other value ``LENGTH_SYNTAX``; a name without a unit suffix goes through ``parse_length``.

Format (``format_length(nm, unit)``): the shortest exact decimal in ``unit`` with the suffix (``250000, "mm"`` ->
``"0.25mm"``; ``0`` -> ``"0mm"``; negative with ``-``; no exponent, no trailing zeros, no trailing ``.``). A value
that is not an exact decimal in that unit (mil and in need nm divisible by 127) is ``QUANTITY_PRECISION``; an
unknown unit ``LENGTH_UNIT_UNKNOWN``; non-int nm ``FLOAT_QUANTITY``/``LENGTH_SYNTAX``. ``parse_length(
format_length(x, u)) == x`` for every accepted x and u.

Altium boundary (rounding rule, main 15:34; 1 mil = 10000 coord, 1 coord = 2.54 nm). User text -> nm stays exact
or refused (above); nm <-> Altium coordinate rounds, because Altium itself rounds every mm value:
- ``nm_to_coord(nm)`` rounds nm x 50 / 127 to the nearest coord, ties away from zero (no tie exists: 127 is odd);
  error at most 1.27 nm. ``coord_to_nm(coord)`` rounds coord x 127 / 50 to the nearest nm, ties away from zero
  (``25`` -> 64, ``-25`` -> -64); error at most 0.5 nm. Never refused for inexactness; coordinates must fit
  Altium's int32 (``LENGTH_OUT_OF_RANGE``). ``strict=True`` keeps the exact-or-refused form for callers that must
  prove exactness: ``nm_to_coord`` ``COORD_UNREPRESENTABLE`` (nm not divisible by 127), ``coord_to_nm``
  ``QUANTITY_PRECISION`` (coord not divisible by 50).
- ``format_for_altium(nm, board_unit)`` (board unit ``mm`` or ``mil``) returns ``AltiumText(text, coord,
  rounding_nm)``: ``text`` is what etch writes into a rule string or query, ``coord`` the coordinate Altium stores
  for it, ``rounding_nm = coord_to_nm(coord) - nm`` (in -1..1; report it next to the text). In ``mm`` the text is
  the exact decimal of nm (an integer nm is at most 6 decimals, finer than Altium's 0.00000254 mm, so Altium does
  the rounding and rounding_nm says by how much: ``1mm`` -> coord 393701, rounding_nm 1). In ``mil`` the text is
  the coordinate at Altium's resolution of 0.0001 mil (exact ``10mil`` when nm is a multiple of 127, else rounded:
  1000000 nm -> ``39.3701mil``). ``strict=True`` refuses with ``COORD_UNREPRESENTABLE`` unless coord-exact.
- ``parse_altium_length(text)`` reads a length back from Altium text (same grammar and units as ``parse_length``)
  and rounds to the nearest nm, ties away from zero (``"0.0001mil"`` -> 3, ``"-0.0025mil"`` -> -64), instead of
  ``QUANTITY_PRECISION``. Never use it on user input. ``parse_altium_length(format_for_altium(x, u).text)`` is
  within 1 nm of x (equal to x in mm; equal to x + rounding_nm in mil).

``Length`` is the typed quantity for Python sources (``Length.of("0.25mm")``; ``+``/``-`` with Lengths, ``*``
with ints only); it replaces the private Length of design/schematic.py when the IR branch integrates.
"""
from __future__ import annotations

import re
from typing import Any, NamedTuple

UNIT_NM: dict[str, int] = {"nm": 1, "um": 1_000, "mm": 1_000_000, "mil": 25_400, "in": 25_400_000}
ALTIUM_UNITS = ("mm", "mil")
MAX_NM = 10**12
MAX_TEXT = 64
COORDS_PER_MIL = 10_000
INT32_MAX = 2**31 - 1

class AltiumText(NamedTuple):
    """Rule-string text for Altium, the coordinate Altium stores for it and coord_to_nm(coord) - requested nm."""

    text: str
    coord: int
    rounding_nm: int


_TEXT = re.compile(r"[ \t]*([+-]?[0-9]+(?:\.[0-9]+)?)[ \t]*([A-Za-z]*)[ \t]*")


class LengthError(ValueError):
    """A refused length; ``code`` is the etch error code (etch_errors.CODES)."""

    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code


def _check_range(nm: int, what: str) -> int:
    if abs(nm) > MAX_NM:
        raise LengthError("LENGTH_OUT_OF_RANGE", f"{what}: {nm} nm is beyond +-{MAX_NM} nm")
    return nm


def _reject_non_int(value: Any, what: str) -> int:
    if isinstance(value, float):
        raise LengthError("FLOAT_QUANTITY", f"{what}: float {value!r} is not allowed; give a string with a unit")
    if isinstance(value, bool) or not isinstance(value, int):
        raise LengthError("LENGTH_SYNTAX", f"{what}: {value!r} is not an integer")
    return value


def parse_length(value: Any, what: str = "length") -> int:
    """``"0.25mm"`` -> 250000 (integer nm), exact or ``LengthError`` (see the module docstring)."""
    if isinstance(value, Length):
        return value.nm
    if isinstance(value, float):
        raise LengthError("FLOAT_QUANTITY", f"{what}: float {value!r} is not allowed; give a string with a unit "
                          "such as '0.25mm'")
    if isinstance(value, int) and not isinstance(value, bool):
        raise LengthError("BARE_LENGTH", f"{what}: {value!r} has no unit; give a string such as '0.25mm' or '10mil'")
    if not isinstance(value, str):
        raise LengthError("LENGTH_SYNTAX", f"{what}: {value!r} is not a length; give a string such as '0.25mm'")
    number, unit = _match(value, what)
    return _check_range(_scaled(number, UNIT_NM[unit], value, what), what)


def parse_length_list(text: Any, what: str, count: int, sep: str = ",") -> list[int]:
    """``"0mm,2.5mm"`` -> ``[0, 2500000]``: exactly ``count`` lengths split on ``sep``, each with its unit
    (``parse_length``); a wrong count is ``LENGTH_SYNTAX``."""
    if not isinstance(text, str):
        return [parse_length(text, what)]
    parts = text.split(sep)
    if len(parts) != count:
        raise LengthError("LENGTH_SYNTAX", f"{what}: {text!r} needs {count} lengths separated by {sep!r}, "
                          f"each with a unit (e.g. {sep.join(['1mm'] * count)!r})")
    return [parse_length(part, what) for part in parts]


def parse_altium_length(value: Any, what: str = "Altium length") -> int:
    """Altium readback text -> integer nm rounded to nearest, ties away from zero (never for user input)."""
    if not isinstance(value, str):
        return parse_length(value, what)
    number, unit = _match(value, what)
    negative = number.startswith("-")
    whole, _, frac = number.lstrip("+-").partition(".")
    nm = _round_div(int(whole + frac) * UNIT_NM[unit], 10 ** len(frac))
    return _check_range(-nm if negative else nm, what)


def _round_div(numerator: int, denominator: int) -> int:
    """numerator / denominator (denominator > 0) rounded to nearest, ties away from zero."""
    q, r = divmod(abs(numerator), denominator)
    if 2 * r >= denominator:
        q += 1
    return q if numerator >= 0 else -q


def _match(value: str, what: str) -> tuple[str, str]:
    if len(value) > MAX_TEXT:
        raise LengthError("LENGTH_SYNTAX", f"{what}: text longer than {MAX_TEXT} characters")
    m = _TEXT.fullmatch(value)
    if not m:
        raise LengthError("LENGTH_SYNTAX", f"{what}: {value!r} is not <number><unit> (units nm, um, mm, mil, in)")
    number, unit = m.group(1), m.group(2).lower()
    if not unit:
        raise LengthError("BARE_LENGTH", f"{what}: {value!r} has no unit; write e.g. '{number}mm' or '{number}mil'")
    if unit not in UNIT_NM:
        raise LengthError("LENGTH_UNIT_UNKNOWN", f"{what}: unit {m.group(2)!r} is not one of nm, um, mm, mil, in")
    return number, unit


def _scaled(number: str, factor: int, text: str, what: str) -> int:
    negative = number.startswith("-")
    digits = number.lstrip("+-")
    whole, _, frac = digits.partition(".")
    scale = 10 ** len(frac)
    numerator = int(whole + frac) * factor
    if numerator % scale:
        raise LengthError("QUANTITY_PRECISION", f"{what}: {text!r} is not a whole number of nm")
    nm = numerator // scale
    return -nm if negative else nm


def parse_length_field(name: str, value: Any) -> int:
    """A field value in nm: ``*_nm``/``*_um``/``*_mm``/``*_mil``/``*_in`` take an int in that unit; other names
    take a string with a unit (``parse_length``)."""
    unit = unit_of_field(name)
    if unit is None:
        return parse_length(value, name)
    return _check_range(_reject_non_int(value, name) * UNIT_NM[unit], name)


def unit_of_field(name: str) -> str | None:
    """The unit a field name states (``width_mm`` -> ``mm``), else None."""
    _, sep, suffix = name.rpartition("_")
    return suffix if sep and suffix in UNIT_NM else None


def format_length(nm: Any, unit: str) -> str:
    """Integer nm -> the shortest exact decimal in ``unit`` with its suffix (``250000, "mm"`` -> ``"0.25mm"``)."""
    nm = _check_range(_reject_non_int(nm, "nm"), "nm")
    if unit not in UNIT_NM:
        raise LengthError("LENGTH_UNIT_UNKNOWN", f"unit {unit!r} is not one of nm, um, mm, mil, in")
    factor = UNIT_NM[unit]
    magnitude = abs(nm)
    whole, rest = divmod(magnitude, factor)
    frac = ""
    seen = 0
    while rest:
        if seen > 12:
            raise LengthError("QUANTITY_PRECISION", f"{nm} nm is not an exact decimal in {unit}")
        rest *= 10
        frac += str(rest // factor)
        rest %= factor
        seen += 1
    text = str(whole) + ("." + frac if frac else "")
    return ("-" if nm < 0 else "") + text + unit


def nm_to_coord(nm: Any, strict: bool = False) -> int:
    """Integer nm -> nearest Altium coordinate (1 mil = 10000); ``strict`` refuses unless exact."""
    nm = _check_range(_reject_non_int(nm, "nm"), "nm")
    if strict and nm % 127:
        raise LengthError("COORD_UNREPRESENTABLE", f"{nm} nm is not a whole Altium coordinate (2.54 nm); use a "
                          "multiple of 127 nm")
    coord = _round_div(nm * 50, 127)
    if abs(coord) > INT32_MAX:
        raise LengthError("LENGTH_OUT_OF_RANGE", f"{nm} nm is beyond Altium's coordinate range")
    return coord


def coord_to_nm(coord: Any, strict: bool = False) -> int:
    """Altium internal coordinate -> nearest integer nm; ``strict`` refuses (``QUANTITY_PRECISION``) unless exact."""
    coord = _reject_non_int(coord, "coord")
    if abs(coord) > INT32_MAX:
        raise LengthError("LENGTH_OUT_OF_RANGE", f"coordinate {coord} is beyond Altium's int32 range")
    if strict and coord % 50:
        raise LengthError("QUANTITY_PRECISION", f"coordinate {coord} is not a whole number of nm")
    return _round_div(coord * 127, 50)


def format_for_altium(nm: Any, board_unit: str, strict: bool = False) -> AltiumText:
    """Rule-string text in the board unit (``mm`` or ``mil``), the stored coordinate and the rounding in nm."""
    if board_unit not in ALTIUM_UNITS:
        raise LengthError("LENGTH_UNIT_UNKNOWN", f"board unit {board_unit!r} is not mm or mil")
    coord = nm_to_coord(nm, strict)
    if board_unit == "mm":
        text = format_length(nm, "mm")
    else:
        whole, frac = divmod(abs(coord), COORDS_PER_MIL)
        digits = f"{frac:04d}".rstrip("0")
        text = ("-" if coord < 0 else "") + str(whole) + ("." + digits if digits else "") + "mil"
    return AltiumText(text, coord, coord_to_nm(coord) - nm)


class Length:
    """An exact length in integer nm: ``Length.of("0.25mm")``; ``Length(250000)`` takes int nm only."""

    __slots__ = ("nm",)

    def __init__(self, nm: int):
        if isinstance(nm, float):
            raise LengthError("FLOAT_QUANTITY", f"Length(nm) needs an int nm, got {nm!r}")
        if isinstance(nm, bool) or not isinstance(nm, int):
            raise LengthError("BARE_LENGTH", f"Length(nm) needs an int nm, got {nm!r}")
        self.nm = _check_range(nm, "Length")

    @classmethod
    def of(cls, value: Any) -> "Length":
        return value if isinstance(value, Length) else cls(parse_length(value))

    def __add__(self, other: Any) -> "Length":
        return Length(self.nm + Length.of(other).nm)

    def __sub__(self, other: Any) -> "Length":
        return Length(self.nm - Length.of(other).nm)

    def __mul__(self, k: Any) -> "Length":
        if isinstance(k, float):
            raise LengthError("FLOAT_QUANTITY", f"a Length scales by an int only, got {k!r}")
        if isinstance(k, bool) or not isinstance(k, int):
            raise LengthError("BARE_LENGTH", f"a Length scales by an int only, got {k!r}")
        return Length(self.nm * k)

    __rmul__ = __mul__

    def __neg__(self) -> "Length":
        return Length(-self.nm)

    def __eq__(self, other: object) -> bool:
        return isinstance(other, Length) and other.nm == self.nm

    def __hash__(self) -> int:
        return hash(("Length", self.nm))

    def __repr__(self) -> str:
        return f"Length({self.nm}nm)"

    def format(self, unit: str) -> str:
        return format_length(self.nm, unit)


# ---------------------------------------------------------------- replies (H170 point 4, U7A)
# Pattern: a reply keeps every existing field byte-identical and gains a top-level ``board_unit`` (``"mm"``/``"mil"``,
# None when the source did not record it) plus a ``<base>_nm`` integer sibling for every ``<base>_mm`` length
# (and, with ``internal=True``, every ``<base>_internal`` Altium coordinate; keys with ``area`` or ``_per_`` and
# ``units`` subtrees excluded). An existing
# ``<base>_nm`` is never overwritten. Twin of ``Etch.Plugin/ReplyUnits.cs``.

_AREA = "area"


def mm_to_nm(mm: Any) -> int:
    """A reply's mm number -> integer nm: the shortest decimal of the value x 10^6, ties away from zero (so a
    coordinate shown in mm gives the same nm as :func:`coord_to_nm`)."""
    from decimal import ROUND_HALF_UP, Decimal
    if isinstance(mm, bool) or not isinstance(mm, (int, float)):
        raise LengthError("LENGTH_SYNTAX", f"mm value {mm!r} is not a number")
    nm = int((Decimal(repr(float(mm))) * 1_000_000).quantize(Decimal(1), rounding=ROUND_HALF_UP))
    return _check_range(nm, "nm")


def _nm_tree(value: Any, convert: Any) -> tuple[bool, Any]:
    if value is None:
        return True, None
    if isinstance(value, bool):
        return False, None
    if isinstance(value, (int, float)):
        return True, convert(value)
    if isinstance(value, list):
        out = []
        for item in value:
            ok, nm = _nm_tree(item, convert)
            if not ok:
                return False, None
            out.append(nm)
        return True, out
    return False, None


def _add_nm_walk(node: Any, internal: bool) -> None:
    if isinstance(node, list):
        for item in node:
            _add_nm_walk(item, internal)
        return
    if not isinstance(node, dict):
        return
    for key in list(node):
        value = node[key]
        if key == "units":      # unit contracts (coordinate_per_mm ...) are ratios, not lengths
            continue
        for suffix, convert in (("_mm", mm_to_nm), ("_internal", lambda c: coord_to_nm(int(c)) if float(c).is_integer() else None)):
            if suffix == "_internal" and not internal:
                continue
            if not key.endswith(suffix) or _AREA in key or "_per_" in key:
                continue
            target = key[: -len(suffix)] + "_nm"
            if target in node:
                continue
            ok, nm = _nm_tree(value, convert)
            if ok:
                node[target] = nm
        if isinstance(value, (dict, list)):
            _add_nm_walk(value, internal)


def add_nm(reply: dict[str, Any], board_unit: str | None, *, internal: bool = False) -> dict[str, Any]:
    """Add ``board_unit`` and the ``*_nm`` siblings in place (see the pattern above); returns ``reply``."""
    _add_nm_walk(reply, internal)
    if internal:
        reply.setdefault("internal_unit", "altium_coord")
        if board_unit is not None:
            reply.setdefault("board_unit", board_unit)
    else:
        reply.setdefault("board_unit", board_unit)
    return reply
