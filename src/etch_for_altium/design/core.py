"""Typed Python design source (IR-1): Net, Pin, Part, Module, Interface, Board and quantity helpers.

A design source states connectivity and intent only. Identity is the instance path (``power.c_out[0]``);
designators, net names and sheet names are attributes. Every instantiation records the caller's file:line
for the source map. Floats are rejected everywhere a quantity or attribute value is accepted.
"""
from __future__ import annotations

import os
import re
import sys
from decimal import Decimal, InvalidOperation
from typing import Any, Iterable, Iterator

_NAME_RE = re.compile(r"^[a-z_][a-z0-9_]*(\[[0-9]+\])?$")
_PKG_DIR = os.path.dirname(os.path.abspath(__file__))


class DesignError(Exception):
    """A design source or compile error. ``findings`` lists every problem found (code, message, where)."""

    def __init__(self, code: str, message: str, findings: list[dict[str, Any]] | None = None, **detail: Any):
        self.code = code
        self.findings = findings or []
        self.detail = detail
        lines = [f"{code}: {message}"]
        for f in self.findings:
            where = f" ({f['source']})" if f.get("source") else ""
            lines.append(f"  {f['code']}: {f['message']}{where}")
        super().__init__("\n".join(lines))


def _caller_site() -> tuple[str, int]:
    """First stack frame outside this package: the line in the design source that made the object."""
    frame = sys._getframe(1)
    while frame is not None and os.path.dirname(os.path.abspath(frame.f_code.co_filename)) == _PKG_DIR:
        frame = frame.f_back
    if frame is None:  # pragma: no cover - defensive
        return ("<unknown>", 0)
    return (frame.f_code.co_filename, frame.f_lineno)


def _reject_float(value: Any, what: str) -> None:
    if isinstance(value, float):
        raise DesignError("FLOAT_QUANTITY", f"{what}: float {value!r} is not allowed; use a string or an integer")
    if isinstance(value, (list, tuple)):
        for v in value:
            _reject_float(v, what)
    if isinstance(value, dict):
        for k, v in value.items():
            _reject_float(v, f"{what}.{k}")


# ---------------------------------------------------------------- quantities

_LENGTH_NM = {"nm": 1, "um": 1_000, "mm": 1_000_000, "mil": 25_400, "in": 25_400_000}


def _exact_int(text: str | int, scale: int, unit: str) -> int:
    _reject_float(text, unit)
    if isinstance(text, bool) or not isinstance(text, (str, int)):
        raise DesignError("QUANTITY_TYPE", f"{unit}({text!r}): give a string or an integer")
    try:
        d = Decimal(str(text).strip()) * scale
    except InvalidOperation:
        raise DesignError("QUANTITY_SYNTAX", f"{unit}({text!r}) is not a number") from None
    if d != d.to_integral_value():
        raise DesignError("QUANTITY_PRECISION", f"{unit}({text!r}) is not a whole number of base units")
    return int(d)


def nm(v: str | int) -> int:
    return _exact_int(v, 1, "nm")


def um(v: str | int) -> int:
    return _exact_int(v, _LENGTH_NM["um"], "um")


def mm(v: str | int) -> int:
    return _exact_int(v, _LENGTH_NM["mm"], "mm")


def mil(v: str | int) -> int:
    return _exact_int(v, _LENGTH_NM["mil"], "mil")


def deg(v: str | int) -> int:
    """Angle in micro-degrees."""
    return _exact_int(v, 1_000_000, "deg")


_SI = {"p": -12, "n": -9, "u": -6, "µ": -6, "m": -3, "": 0, "k": 3, "M": 6, "G": 9}
_VALUE_RE = re.compile(r"^\s*([0-9]+(?:\.[0-9]+)?)\s*([pnuµmkMG]?)([A-Za-zΩ]*)\s*$")
_RKM_RE = re.compile(r"^\s*([0-9]+)([RkKM])([0-9]+)\s*$")  # 4k7, 2R2


def parse_value(text: str | int) -> dict[str, Any]:
    """Parse a component value such as "10uF", "4.7k", "22R" or "4k7" into an exact integer form.

    Returns {"text", "mantissa", "exp10", "unit"} with value = mantissa * 10**exp10. Floats are rejected.
    """
    _reject_float(text, "value")
    if isinstance(text, int) and not isinstance(text, bool):
        return {"text": str(text), "mantissa": text, "exp10": 0, "unit": ""}
    if not isinstance(text, str):
        raise DesignError("QUANTITY_TYPE", f"value {text!r}: give a string or an integer")
    m = _RKM_RE.match(text)
    if m:
        whole, mark, frac = m.groups()
        prefix = {"R": "", "k": "k", "K": "k", "M": "M"}[mark]
        number, unit = f"{whole}.{frac}", "R"
    else:
        m = _VALUE_RE.match(text)
        if not m:
            raise DesignError("QUANTITY_SYNTAX", f"value {text!r} is not a number with an optional SI prefix and unit")
        number, prefix, unit = m.groups()
    d = Decimal(number)
    exp = _SI[prefix]
    sign, digits, e = d.as_tuple()
    mantissa = int("".join(map(str, digits))) * (-1 if sign else 1)
    exp10 = exp + int(e)
    while mantissa and mantissa % 10 == 0:
        mantissa //= 10
        exp10 += 1
    if mantissa == 0:
        exp10 = 0
    return {"text": text, "mantissa": mantissa, "exp10": exp10, "unit": "Ω" if unit in ("R", "Ω", "ohm") else unit}


# ---------------------------------------------------------------- library (IR-2)


class Library:
    """One native library a design binds to: ``kind`` "SchLib" or "PcbLib" and its bundle ``library_name``.

    A PcbLib may carry the bundle's ``layer_profile`` verbatim. Resources (Symbol, Footprint) name their Library;
    the compiler emits one ``org.etch.library-bundle`` per Library from the resources the design's parts use.
    """

    def __init__(self, name: str, kind: str, *, layer_profile: dict[str, Any] | None = None):
        if kind not in ("SchLib", "PcbLib"):
            raise DesignError("LIBRARY_KIND", f"Library {name!r}: kind must be 'SchLib' or 'PcbLib', got {kind!r}")
        if not isinstance(name, str) or not name:
            raise DesignError("LIBRARY_NAME", "Library needs a non-empty name")
        _reject_float(layer_profile, f"Library {name} layer_profile")
        if layer_profile is not None and kind != "PcbLib":
            raise DesignError("LIBRARY_KIND", f"Library {name!r}: layer_profile belongs to a PcbLib")
        self.name, self.kind, self.layer_profile = name, kind, layer_profile
        self.site = _caller_site()

    def __repr__(self) -> str:
        return f"Library({self.name!r}, {self.kind!r})"


class _Resource:
    kind = ""
    lib_kind = ""

    def __init__(self, library: Library, name: str, spec: dict[str, Any], *, address: str | None = None):
        what = f"{type(self).__name__} {name!r}"
        if not isinstance(library, Library) or library.kind != self.lib_kind:
            raise DesignError("LIBRARY_KIND", f"{what}: needs a {self.lib_kind} Library, got {library!r}")
        if not isinstance(name, str) or not name or not isinstance(spec, dict):
            raise DesignError("LIBRARY_RESOURCE", f"{what}: needs a non-empty name and a spec dict")
        _reject_float(spec, what)
        self.library, self.name, self.spec = library, name, spec
        self.address = address or f"{self.lib_kind.lower()}.{self.kind}.{name.lower()}"
        self.site = _caller_site()

    def resource(self) -> dict[str, Any]:
        """The bundle resource (short form, as ``etch pull`` writes it)."""
        return {"address": self.address, "kind": self.kind, "name": self.name, "spec": self.spec}

    def __repr__(self) -> str:
        return f"{type(self).__name__}({self.library.name!r}, {self.name!r})"


class Symbol(_Resource):
    """A SchLib symbol in the library-bundle resource form: spec = description, implementations, primitives."""

    kind, lib_kind = "symbol", "SchLib"


class Footprint(_Resource):
    """A PcbLib footprint in the library-bundle resource form: spec = description, primitives."""

    kind, lib_kind = "footprint", "PcbLib"


# ---------------------------------------------------------------- connectivity

class Net:
    """A net. ``Net("GND")`` is named; ``Net()`` is anonymous and gets an Altium-style name at compile time.

    ``net += pin`` or ``net += (pin, pin)`` connects pins. ``allow_single=True`` permits a one-member net.
    """

    def __init__(self, name: str | None = None, *, allow_single: bool = False):
        if name is not None and (not isinstance(name, str) or not name.strip()):
            raise DesignError("NET_NAME_INVALID", f"net name {name!r} must be a non-empty string")
        self.name = name
        self.allow_single = allow_single
        self.pins: list[Pin] = []
        self.site = _caller_site()

    def connect(self, *items: "Pin | Iterable[Pin]") -> "Net":
        for item in items:
            if isinstance(item, Pin):
                item._attach(self)
            elif isinstance(item, (list, tuple)):
                self.connect(*item)
            else:
                raise DesignError("NET_CONNECT_TYPE", f"cannot connect {item!r} to net {self.name or '<anon>'}")
        return self

    def __iadd__(self, other: "Pin | Iterable[Pin]") -> "Net":
        return self.connect(other)

    def __repr__(self) -> str:
        return f"Net({self.name!r})" if self.name else f"Net(<anon>@{id(self):x})"


class Pin:
    def __init__(self, part: "Part", number: str, name: str):
        self.part = part
        self.number = number
        self.name = name
        self.nets: list[Net] = []
        self.no_connect = False
        self.nc_site: tuple[str, int] | None = None

    def _attach(self, net: Net) -> None:
        if net not in self.nets:
            self.nets.append(net)
            net.pins.append(self)

    def connect(self, net: Net) -> "Pin":
        self._attach(net)
        return self

    def nc(self) -> "Pin":
        """Mark this pin as intentionally unconnected (no-connect)."""
        self.no_connect = True
        self.nc_site = _caller_site()
        return self

    def __repr__(self) -> str:
        return f"Pin({self.part.address or '?'}.{self.number}={self.name})"


class Part:
    """A component instance. Subclasses declare ``pins`` as ((number, name), ...) and plain library attributes.

    Pins are reached by unique name (``u.VIN``, ``u["D+"]``) or by number (``u.pin(1)``, ``u[1]``).
    """

    pins: tuple[tuple[str | int, str], ...] = ()
    symbol: "str | Symbol | None" = None  # IR-2: a Symbol binds the symbol, its SchLib and the footprint model
    footprint: "str | Footprint | None" = None
    library: str | None = None
    prefix: str = "U"

    def __init__(self, value: str | int | None = None, *, ref: str | None = None, comment: str | None = None,
                 **params: str | int):
        _reject_float(value, f"{type(self).__name__} value")
        _reject_float(params, f"{type(self).__name__} params")
        self.value = value
        self.value_parsed = parse_value(value) if value is not None else None
        self.ref = ref
        self.comment = comment
        self.params = dict(params)
        self.site = _caller_site()
        self.parent: Module | None = None
        self.local_name: str | None = None
        self._pins: dict[str, Pin] = {}
        names: dict[str, list[Pin]] = {}
        for number, name in type(self).pins:
            key = str(number)
            if key in self._pins:
                raise DesignError("PIN_NUMBER_DUPLICATE", f"{type(self).__name__}: pin number {key} declared twice")
            p = Pin(self, key, name)
            self._pins[key] = p
            names.setdefault(name, []).append(p)
        self._by_name = names

    @property
    def address(self) -> str | None:
        if self.parent is None or self.local_name is None:
            return None
        return _join(self.parent.address, self.local_name)

    def pin(self, number: str | int) -> Pin:
        try:
            return self._pins[str(number)]
        except KeyError:
            raise DesignError("PIN_UNKNOWN", f"{type(self).__name__} has no pin number {number}") from None

    def pins_named(self, name: str) -> list[Pin]:
        return list(self._by_name.get(name, []))

    def all_pins(self) -> list[Pin]:
        return list(self._pins.values())

    def __getitem__(self, key: str | int) -> Pin:
        if isinstance(key, int) or key in self._pins:
            return self.pin(key)
        found = self._by_name.get(key)
        if not found:
            raise DesignError("PIN_UNKNOWN", f"{type(self).__name__} has no pin named {key!r}")
        if len(found) > 1:
            raise DesignError("PIN_AMBIGUOUS", f"{type(self).__name__}: pin name {key!r} is on pins "
                              f"{[p.number for p in found]}; use pin(number) or pins_named()")
        return found[0]

    def __getattr__(self, key: str) -> Pin:
        if key.startswith("_"):
            raise AttributeError(key)
        try:
            return self[key]
        except DesignError as exc:
            if exc.code == "PIN_UNKNOWN":
                raise AttributeError(f"{type(self).__name__} has no attribute or pin {key!r}") from None
            raise

    def connect(self, *nets: Net | None) -> "Part":
        """Connect pins in declaration order to the given nets (``None`` skips a pin)."""
        pins = self.all_pins()
        if len(nets) > len(pins):
            raise DesignError("PIN_COUNT", f"{type(self).__name__} has {len(pins)} pins, got {len(nets)} nets")
        for p, n in zip(pins, nets):
            if n is not None:
                p.connect(n)
        return self


class Interface:
    """A named bundle of signals. ``class I2C(Interface): signals = ("SDA", "SCL")``; ``I2C("I2C").SDA`` is the
    net "I2C.SDA" (Altium harness naming)."""

    signals: tuple[str, ...] = ()

    def __init__(self, name: str):
        self.name = name
        self.site = _caller_site()
        self.nets = {s: Net(f"{name}.{s}") for s in type(self).signals}
        for n in self.nets.values():
            n.site = self.site

    def __getattr__(self, key: str) -> Net:
        if key.startswith("_") or key not in type(self).signals:
            raise AttributeError(key)
        return self.__dict__["nets"][key]

    def __iter__(self) -> Iterator[Net]:
        return iter(self.nets[s] for s in type(self).signals)


def _join(parent: str, name: str) -> str:
    return f"{parent}.{name}" if parent else name


class Module:
    """A reusable circuit block. Subclasses implement ``build(self, *args, **kwargs)``; the arguments given to the
    constructor are passed to ``build`` when the module is added to a parent. Each module instance is a sheet
    (``sheet`` class attribute, default: its address upper-cased)."""

    sheet: str | None = None

    def __init__(self, *args: Any, **kwargs: Any):
        _reject_float(list(args), f"{type(self).__name__} args")
        _reject_float(kwargs, f"{type(self).__name__} kwargs")
        self._args = args
        self._kwargs = kwargs
        self.site = _caller_site()
        self.parent: Module | None = None
        self.local_name: str | None = None
        self.children: dict[str, Part | Module] = {}
        self.intent: list[dict[str, Any]] = []
        self.room: Any = None
        self._built = False

    @property
    def address(self) -> str:
        if self.parent is None:
            return ""
        return _join(self.parent.address, self.local_name or "")

    def build(self, *args: Any, **kwargs: Any) -> None:  # pragma: no cover - overridden
        pass

    def _run_build(self) -> None:
        if self._built:
            raise DesignError("MODULE_BUILT_TWICE", f"{type(self).__name__} at {self.address or '<root>'} built twice")
        self._built = True
        self.build(*self._args, **self._kwargs)

    def add(self, name: str, child: "Part | Module") -> Any:
        if not isinstance(name, str) or not _NAME_RE.match(name):
            raise DesignError("ADDRESS_NAME_INVALID", f"name {name!r} must match {_NAME_RE.pattern}")
        if not isinstance(child, (Part, Module)):
            raise DesignError("ADD_TYPE", f"{name}: can only add a Part or a Module, got {type(child).__name__}")
        if child.parent is not None:
            raise DesignError("ADD_TWICE", f"{name}: object already added at {child.address}")
        if name in self.children:
            raise DesignError("DUPLICATE_ADDRESS", f"address {_join(self.address, name)} added twice",
                              address=_join(self.address, name))
        child.parent = self
        child.local_name = name
        self.children[name] = child
        if isinstance(child, Module):
            child._run_build()
        return child

    def all(self, base: str) -> list[Part | Module]:
        """Children named ``base`` or ``base[i]``, in index order."""
        out = []
        for n, c in self.children.items():
            if n == base or (n.startswith(base + "[") and n.endswith("]")):
                out.append(c)
        return out

    def near(self, part: Part | Module, target: Part | Pin | Module, within: int | None = None) -> None:
        """Placement intent (stored for IR-4, not compiled in IR-1)."""
        _reject_float(within, "near.within")
        self.intent.append({"kind": "near", "part": part, "target": target, "within": within,
                            "site": _caller_site()})


class Board(Module):
    """The top of a design. Holds header data (outline, holes, stackup: IR-3) and builds the top module content."""

    name: str | None = None
    sheet = "TOP"
