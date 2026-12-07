"""A reusable netlist graph over one ``etch export`` document (``org.etch.design-export``).

Nothing here talks to Altium. Inputs used from the export (see ``etch_design.normalize``):

- ``nets``: net name -> ``["DES.pin", ...]``
- ``components[DES]``: ``comment`` (``=Param`` resolved), ``description``, ``library_reference``,
  ``footprint``, ``fitted``, ``parameters`` (incl. ``Value`` and the manufacturer part number), and
  ``component_kind`` / ``pcb_component_kind`` (Altium's component type, when not standard: a Net Tie or
  Jumper type decides the kind before any prefix or keyword)

Each part gets a *kind* (``resistor``, ``capacitor``, ``isolator``, ``connector`` ...) with the reason it
was chosen, and a value parsed to SI (ohm, farad, henry) where the kind has one. Consumers
(``etch islands``, later trace/SPICE) build on :class:`Netlist`.
"""
from __future__ import annotations

import fnmatch
import re
from dataclasses import dataclass, field
from typing import Any

from .etch_design import pin_ref, split_pin, upgrade
from .etch_views import part_number, value_of

#: Part kinds. ``unknown`` is a part no rule recognised.
KINDS = ("resistor", "resistor_array", "thermistor", "varistor", "capacitor", "inductor", "common_mode_choke",
         "ferrite", "fuse", "diode", "led", "jumper", "net_tie", "transistor", "ic", "crystal", "switch", "relay",
         "transformer", "optocoupler", "isolator", "magnetics_connector", "connector", "test_point", "mechanical",
         "antenna", "clamp", "unknown")

# Case: ``m`` = milli, ``M`` = mega (BOM convention: a ``1M`` resistor is 1 Mohm; SPICE itself would read ``1M`` as
# milli, which is why the writer prints plain exponents). Uppercase ``P``/``N``/``U`` (``100NF``, ``0.1UF``, ``10UH``)
# are accepted only as a plain prefix, never as an infix (``4N35`` stays a part number, not 4.35 n).
_SI = {"p": 1e-12, "n": 1e-9, "u": 1e-6, "µ": 1e-6, "μ": 1e-6, "m": 1e-3, "k": 1e3, "K": 1e3, "M": 1e6, "G": 1e9,
       "meg": 1e6, "R": 1.0, "Ω": 1.0, "P": 1e-12, "N": 1e-9, "U": 1e-6}
_UPPER_ONLY_PLAIN = set("PNU")
_UNIT_OF = {"resistor": "ohm", "thermistor": "ohm", "capacitor": "F", "inductor": "H", "common_mode_choke": "H"}

# Designator prefix -> kind (longest prefix first). Ambiguous prefixes (X, J, T, ...) are refined by keywords.
_PREFIX = (("LED", "led"), ("FID", "mechanical"), ("ANT", "antenna"), ("NET", "net_tie"), ("NT", "net_tie"),
           ("RLY", "relay"), ("REL", "relay"), ("RL", "relay"), ("PS", "ic"), ("GDT", "clamp"), ("SA", "clamp"),
           ("RN", "resistor_array"), ("RA", "resistor_array"), ("RT", "thermistor"), ("TH", "thermistor"),
           ("RV", "varistor"), ("VR", "varistor"), ("FB", "ferrite"), ("FL", "ferrite"), ("BR", "diode"),
           ("TVS", "clamp"), ("BH", "mechanical"), ("TE", "test_point"), ("QZ", "crystal"), ("ZD", "diode"), ("JP", "jumper"), ("SJ", "jumper"), ("TP", "test_point"),
           ("MH", "mechanical"), ("PAD", "mechanical"), ("SW", "switch"), ("IC", "ic"), ("CN", "connector"),
           ("CON", "connector"), ("TR", "transformer"), ("TX", "transformer"), ("OK", "optocoupler"),
           ("ISO", "isolator"), ("R", "resistor"), ("C", "capacitor"), ("L", "inductor"), ("F", "fuse"),
           ("D", "diode"), ("Q", "transistor"), ("U", "ic"), ("Y", "crystal"), ("X", "connector"),
           ("J", "connector"), ("P", "connector"), ("K", "relay"), ("S", "switch"), ("T", "transformer"),
           ("H", "mechanical"), ("M", "mechanical"))

# Isolating ICs. Three groups, see :func:`is_isolator`:
# - nouns/ratings (_ISO_NOUN): digital isolator, isolation amplifier, isolated gate driver/transceiver/amplifier/ADC/
#   DC-DC/module, "gate driver ... isolated", kVrms/VRMS, "5kV isolation", "reinforced isolation", iCoupler, isoPower;
#   phrases in _NOT_ISOLATOR are cut out of the text first ("isolated flyback controller", "for isolated", "non-isolated"),
#   so "Isolated CAN transceiver with integrated controller" or "Isolated gate driver with PWM input" stay isolators;
# - families (_ISO_FAMILY): ADuM, Si86xx.., TI ISO/ISOW families (standard numbers such as ISO11898, ISO7637 excluded),
#   UCC21, AMC0/1/3xxx, IL7, CA-IS, pi1xx, ISOM, PS28, VO6, EL3, KPC, Mornsun B0505S, Recom R1SE;
# - families that are also MOSFET names (Si82xx/Si84xx, Vishay Si8xxxDB) count only with a noun.
_ISO_NOUN = (r"\bisolators?\b|\b(?:digital|galvanic)\s+isolat|galvanically|\bisolation\s+(?:amplifier|amp|barrier)\b|"
             r"\bisolated\s+(?:(?:dual|quad|half|full|single|[\w-]+-channel|\d+(?:\.\d+)?\s*k?W|\d+(?:\.\d+)?\s*k?V)[\s,-]+)*"
             r"(?:gate\s+driver|(?:[\w/-]+\s+)?transceiver|(?:[\w/-]+\s+)?amplifier|amp\b|(?:[\w/-]+\s+)?ADC\b|"
             r"DC\s*[/-]?\s*DC|power\s+module|module\b|(?:RS-?485|RS-?232|CAN|LIN|I2C|SPI|USB)\b)|"
             r"\b(?:gate\s+driver|transceiver|amplifier|DC\s*[/-]?\s*DC|converter|module)\b(?:[\s,/-]+[\w.]+){0,3}?"
             r"[\s,/-]+isolated\b|\bDGTL\s+ISO|\d\s*k?V\s*rms\b|\b\d+(?:\.\d+)?\s*kV\s+isolation\b|"
             r"\breinforced\s+(?:isolation|insulation)\b|\biCoupler|\bisoPower")
_STANDARD = r"(?:9001|7637|9141|11898|14229|15765|16750|17987|26262|10605)(?!\d)"
_ISO_FAMILY = (rf"\bADuM\d|\bSi8[5-9]\d\d(?![\w-]*DB\b)|\bISOW?(?!{_STANDARD})(?:1[0-4]\d\d|15\d\d|35\d\d|5\d{{3}}|"
               r"6\d{3}|7\d{3}|12\d|22\d)(?!\d)|\bUCC21\d{3}|\bAMC[013]\d{3}|\bIL7\d\d|\bCA-IS\d|π1\d\d|\bISOM\d|\bPS28\d\d|"
               r"\bVO6\d\d|\bEL3\d\d|\bKPC\d|\bB\d{4}[SXL]\b|\bR1SE")
_ISO_FAMILY_WEAK = r"\bSi8[24]\d\d"
_NOT_ISOLATOR = (r"non-?\s?isolat\w*|\bfor\s+isolated\b|\bisolated\s+(?:(?:flyback|forward|push-?pull|PWM|switching|"
                 r"DC\s*[/-]?\s*DC|power|power\s+supply|current-mode|primary-side)\s+)*(?:controller|regulator)\b"
                 r"(?!\s+module)|\bisolated\s+tab\b")
# Hall-effect current sensors: the sensed conductor is isolated from the signal side (isolator), but the conductor's own
# two pins are a DC path that this tool does not merge, so every one is reviewed.
_HALL = r"\bACS7\d\d|\bACS37\d\d|\bMLX9121\d|\bTMCS11\d\d|\bCZ3\d{3}|hall[\s-]*(?:effect\s+)?(?:based\s+)?current\s+sens"
_ISOLATOR = rf"(?:{_ISO_NOUN}|{_ISO_FAMILY}|{_ISO_FAMILY_WEAK}|{_HALL})"   # coarse pre-filter; is_isolator decides
# PhotoMOS / photorelays / solid-state relays: an LED driving MOSFET contacts. Bridge like a relay, reviewed like one.
_SSR = r"photo\s*mos|photo\s*relay|solid[\s-]*state\s+relay|\bSSR\b|\bPVT\d|\bAQ[YVWZ]\d|\bG3VM|\bCPC1\d"
# Clamps. A plain "ESD" in an IC description ("RS-485 transceiver, 15kV ESD") is NOT a clamp: an IC becomes a clamp
# only by _CLAMP_STRONG (a clamp turned bridge would split the IC's nets - a false barrier).
_CLAMP_FAMILY = r"\bSM[AB-D]J\d|\bPESD|\bUSBLC|\bTPD\dE|\bSP0\d|\bESD\d"
_CLAMP_STRONG = (rf"\bTVS\b|transient\s+voltage\s+supp|\bESD\s+(?:protection\s+)?(?:diode|array|suppress\w*|clamp)|"
                 rf"surge\s+(?:protection\s+)?(?:diode|array)|\bGDT\b|gas\s+discharge|{_CLAMP_FAMILY}")


def is_isolator(text: str) -> str | None:
    """The reason ``text`` names an isolating IC, or ``None``."""
    if re.search(_ISO_FAMILY, text, re.IGNORECASE):
        return "keyword isolator family"
    if re.search(_HALL, text, re.IGNORECASE):
        return "keyword hall current sensor"
    cut = re.sub(_NOT_ISOLATOR, " ", text, flags=re.IGNORECASE)
    if re.search(_ISO_NOUN, cut, re.IGNORECASE):
        return "keyword isolator"
    return None


# Keyword rules over description + comment + library reference + part number, first match wins.
# Isolating parts come first so "isolated RS-485 transceiver" is an isolator, not a plain IC.
_KEYWORDS: tuple[tuple[str, str, str], ...] = (
    ("magnetics_connector", r"magnetic|magjack|lan\s*transformer|integrated\s+transformer", "keyword magnetics"),
    ("relay", _SSR, "keyword solid-state relay"),
    ("optocoupler", r"opto|photo\s*coupler|photocoupler|\bPC81\d|\bTLP\d|\b6N13\d|\bHCPL|\bLTV-?\d|\b4N[23]\d\b|"
                    r"\bEL8\d\d|\bFOD\d|\bMOC3\d|\bH11[A-Z]", "keyword optocoupler"),
    ("isolator", _ISOLATOR, "keyword isolator"),
    ("transformer", r"transformer|\btrafo\b", "keyword transformer"),
    ("common_mode_choke", r"common[\s-]*mode", "keyword common mode"),
    ("ferrite", r"ferrite|\bbead\b", "keyword ferrite"),
    ("net_tie", r"net[\s_-]*tie", "keyword net tie"),
    ("jumper", r"jumper|solder\s*bridge|0\s*ohm\s*link", "keyword jumper"),
    ("crystal", r"crystal|\bxtal\b|oscillat|resonator", "keyword crystal"),
    ("relay", r"\brelay\b", "keyword relay"),
    ("fuse", r"\bfuse\b|polyfuse|\bPTC\b", "keyword fuse"),
    ("varistor", r"varistor|\bMOV\b", "keyword varistor"),
    ("clamp", rf"{_CLAMP_STRONG}|spark\s*gap|surge\s+arrest|\bESD\b", "keyword clamp"),
    ("thermistor", r"thermistor|\bNTC\b", "keyword thermistor"),
    ("led", r"\bLED\b", "keyword LED"),
    ("diode", r"diode|rectifier|zener|schottky", "keyword diode"),
    ("transistor", r"transistor|mosfet|\bNPN\b|\bPNP\b|\bFET\b", "keyword transistor"),
    ("capacitor", r"capacitor|\bcap\b", "keyword capacitor"),
    ("resistor", r"resistor|\bres\b", "keyword resistor"),
    ("inductor", r"inductor|\bchoke\b", "keyword inductor"),
    ("connector", r"connector|\bconn\b|header|\bjack\b|socket|terminal\s*block|receptacle|\bRJ45\b|\bUSB\b",
     "keyword connector"),
)
ISOLATING = ("transformer", "optocoupler", "isolator", "magnetics_connector")
# Which keyword kinds may refine a prefix kind (a 'U' that is an isolator, an 'X' that is a crystal, a 'T' that is a
# transistor). A keyword never turns an R into a capacitor because its description mentions one.
_REFINES = {"ic": set(ISOLATING) | {"crystal", "relay", "clamp"}, "connector": {"magnetics_connector", "crystal", "fuse"},
            "transformer": {"transistor", "common_mode_choke", "optocoupler", "isolator"},
            "inductor": {"common_mode_choke", "ferrite", "transformer"}, "relay": {"optocoupler"},
            "diode": {"led", "optocoupler", "clamp"}, "varistor": {"clamp"}, "switch": set(KINDS), "mechanical": set(KINDS), "unknown": set(KINDS)}

# number [SI prefix incl. meg] [digits after an infix prefix: 4k7, 2M2, 0R5] [unit], then only suffix tokens
# (tolerance, voltage, power, dielectric, package) after a separator. Anything else is refused.
_VALUE = re.compile(r"^(?:(?P<lead>[RΩ])(?P<frac>\d+)|(?P<num>\d+(?:[.,]\d+)?(?:[eE][+-]?\d+)?)\s*"
                    r"(?:(?P<prefix>[Mm][Ee][Gg]|[pnuµμmkKMGRΩPNU])(?P<tail>\d+)?)?)"
                    r"\s*(?P<unit>Ω|(?:[Oo][Hh][Mm][Ss]?|F|H)(?![A-Za-z]))?(?P<rest>.*)$")
_SUFFIX = (r"(?:±\s*)?\d+(?:[.,]\d+)?\s*(?:%|[kK]?V(?:AC|DC|ac|dc|rms)?|m?W)|\d+/\d+\s*W|±?\d+\s*ppm(?:/°?[CK])?|"
           r"X[5-8][RSTPU]|Y5V|C0G|COG|NP0|[XY][123]|\d{4}|SMD")
# "Do not populate" marks in a value or comment. A marked value never parses to a value (``0R DNP`` must not merge);
# NC / NF / N/C only as the whole text or after one value token, case-sensitive ("100 nF" is not "NF").
_DNP = re.compile(r"(?i:\b(?:DNP|DNF|DNI|DNM|no[\s_-]*(?:pop|fit|stuff|place)\w*|not[\s_-]*(?:populated|fitted|mounted))\b)|"
                  r"^\s*(?:\S+[\s_/-]+)?(?:NC|NF|N/C|N\.C\.)\s*$")


def dnp_mark(text: Any) -> bool:
    """True when ``text`` (a value or comment) says the part is not populated."""
    return bool(text) and bool(_DNP.search(str(text)))


_REST = re.compile(rf"^(?:\s*[/_]?\s*(?:{_SUFFIX}))*\s*$")


def parse_si(text: Any) -> float | None:
    """``2.2M`` / ``2M2`` / ``4k7`` / ``0R`` / ``R47`` / ``100nF`` / ``1 MOhm`` / ``1Meg`` / ``2.2e6`` /
    ``1.5n 500V`` / ``10k/1%`` -> float; anything with other trailing text (``0603WAF1004T5E``, ``4N35``,
    ``1k-10k``, ``1,000``) -> ``None``."""
    if text is None or dnp_mark(text):
        return None
    m = _VALUE.match(str(text).strip())
    if not m or not _REST.match(m.group("rest")):
        return None
    if m.group("lead"):
        return float(f"0.{m.group('frac')}")
    number, prefix, tail = m.group("num"), m.group("prefix"), m.group("tail")
    if "," in number:
        if re.search(r",\d{3}$", number):         # 1,000: a thousands separator or a decimal? refuse.
            return None
        number = number.replace(",", ".")
    if tail:
        if not prefix or prefix in _UPPER_ONLY_PLAIN or "." in number or "e" in number.lower():
            return None
        number = f"{number}.{tail}"                # 4k7, 2M2, 4R7
    try:
        value = float(number)
    except ValueError:
        return None
    if prefix:
        value *= _SI["meg" if prefix.lower() == "meg" else prefix]
    return value


def _description_value(kind: str, text: str) -> float | None:
    """A value stated inside a description: ``1 MOhms ±1%``, ``RES 2.2M OHM``, ``CAP 2.2nF``."""
    if kind in ("resistor", "thermistor"):
        m = re.search(r"(\d+(?:[.,]\d+)?\s*[kKmMG]?)\s*(?:Ω|ohms?\b|OHMS?\b|Ohms?\b)", text)
    elif kind == "capacitor":
        m = re.search(r"(\d+(?:[.,]\d+)?\s*[pnuµμmPNU])F\b", text)
    elif kind in ("inductor", "common_mode_choke"):
        m = re.search(r"(\d+(?:[.,]\d+)?\s*[pnuµμmPNU])H\b", text)
    else:
        m = None
    return parse_value(kind, m.group(1).replace(" ", "")) if m else None


#: Kinds whose value is a capacitance/inductance: a bare number (``0.1``, ``104``, ``100``) or the R/Ohm infix
#: (``4R7``) does not say which unit is meant (F? uF? EIA code?), so such a value is refused (the part goes to review).
_REACTIVE = ("capacitor", "inductor", "common_mode_choke", "ferrite")


def parse_value(kind: str, text: Any) -> float | None:
    """:func:`parse_si`, plus for capacitors/inductors: an SI prefix or the unit (F/H) is required and the R/Ohm
    notation is refused. Other kinds parse as :func:`parse_si` but refuse an F/H unit (``100nF`` on a resistor)."""
    value = parse_si(text)
    if value is None:
        return value
    if kind not in _REACTIVE:
        m = _VALUE.match(str(text).strip())
        return None if m and m.group("unit") in ("F", "H") else value   # 100NF on a resistor: a wrong unit, not 1e-7 ohm
    m = _VALUE.match(str(text).strip())
    if m.group("lead") or (m.group("prefix") or "") in ("R", "Ω") or (m.group("unit") or "").lower().startswith(("ω", "o")):
        return None
    unit = m.group("unit") or ""
    if not m.group("prefix") and not unit:
        return None
    if unit and unit != ("F" if kind == "capacitor" else "H"):        # 10uH on a capacitor: the wrong unit
        return None
    return value


# Ground-like nets. COM and VEE are left out on purpose (COM ports, negative supplies: too many false positives).
_GROUND = re.compile(r"GND|GROUND|VSS|(^|[_\W])0V($|[_\W])|(^|[_\W\d])(RTN|RETURN)($|[_\W\d])", re.IGNORECASE)
# Ground-like nets that are not the reference: isolated/secondary/primary/HV grounds, shields and earth.
_NOT_MAIN = re.compile(r"ISO|SEC|PRI|HV|_S($|_)|SHIELD|SHLD|CHASSIS|EARTH|(^|[_\W])PE($|[_\W])", re.IGNORECASE)
_SHIELD = re.compile(r"SHIELD|SHLD|EARTH|CHASSIS|(^|[_\W])PE($|[_\W])|(^|[_\W])FG($|[_\W])", re.IGNORECASE)
# Supply-like nets (``net_role``): +3V3, 5V, -12V, 3V3_ADC, VCC*, VDD*, AVDD, VBUS, VBAT, VIN, VREF, VSYS, VIO,
# op-amp rails +V, -VS, +VA, -V_BIAS, VPOS, VNEG.
# Not: +IN/-OUT (a bare sign), nor control/status/sense nets of a rail (3V3_EN, 5V_PG, VIN_SENSE, VCC_FB, VDD_OK).
_SUPPLY = re.compile(r"^[+-]?\d+(?:[.,]\d+)?V\d*(?![A-Z]{2})|^[+-]?(?:[AD]|IO)?V(?:CC|DD|EE|BUS|BAT|IN|REF|SYS|IO|PP|MOT)"
                     r"|(?:^|_)(?:[AD]?VDD|VCC)(?:$|_)|^[+-]V[A-Z]?(?:$|_)|^[+-]?V(?:POS|NEG)(?:$|_)", re.IGNORECASE)
_NOT_SUPPLY = re.compile(r"[_-](?:EN|ENABLE|PG|PGOOD|PWRGD|SENSE|SNS|FB|OK|DET|DETECT)(?:$|[_\d])", re.IGNORECASE)


def ground_class(net: str) -> str | None:
    """``None`` (not ground-like), ``plain`` (GND, AGND, DGND, PGND, 24V_RTN: one class), ``shield`` (shield, chassis,
    earth, PE) or the isolation tag of an iso/secondary/primary/HV ground (GND_ISO -> ``ISO``, GND_ISO2 -> ``ISO2``,
    HV_GND -> ``HV``). Two classes in one island is a hidden merge across a barrier."""
    if _SHIELD.search(net):
        return "shield"
    if not _GROUND.search(net):
        return None
    if not _NOT_MAIN.search(net):
        return "plain"
    tag = re.sub(r"GND|GROUND|VSS|RETURN|RTN|(?<![A-Z0-9])0V(?![A-Z0-9])|[^A-Z0-9]", "", net.upper())
    return tag or net.upper()


def net_role(net: str) -> tuple[str, str] | None:
    """``("ground", class)`` (see :func:`ground_class`), ``("supply", reason)`` or ``None`` for a signal net.
    Name-based only: the reasons say which rule matched so a wrong stop is visible and can be overridden."""
    cls = ground_class(net)
    if cls is not None:
        return "ground", cls
    if _SUPPLY.search(net) and not _NOT_SUPPLY.search(net):
        return "supply", "supply-like name"
    return None


@dataclass
class Part:
    designator: str
    kind: str
    reason: str
    value_text: str = ""
    value: float | None = None
    value_source: str = ""                                     # "value" | "description" | "" (none found)
    comment: str = ""
    unit: str | None = None
    fitted: bool = True
    dnp_value: str = ""                                        # the value/comment text that says DNP/NF/no-pop
    pins: dict[str, str] = field(default_factory=dict)        # pin -> net
    description: str = ""
    library_reference: str = ""
    footprint: str = ""
    part_number: str = ""
    parameters: dict[str, Any] = field(default_factory=dict)

    @property
    def nets(self) -> list[str]:
        return sorted(set(self.pins.values()))

    def parameter(self, name: str) -> Any:
        wanted = re.sub(r"[^a-z0-9]", "", name.lower())
        for key, value in self.parameters.items():
            if re.sub(r"[^a-z0-9]", "", str(key).lower()) == wanted:
                return value
        return None

    def text(self) -> str:
        return " ".join(str(x) for x in (self.description, self.value_text, self.library_reference, self.part_number) if x)

def _prefix(designator: str) -> str:
    m = re.match(r"[A-Za-z_]+", designator)
    return m.group().upper() if m else ""


#: Altium component types that decide the kind by themselves (``component_kind`` from the schematic part,
#: ``pcb_component_kind`` from the placed footprint; see ``etch_design.normalize``).
_DECLARED_KINDS = {"net_tie": ("net_tie", "Net Tie"), "net_tie_bom": ("net_tie", "Net Tie (In BOM)"),
                   "jumper": ("jumper", "Jumper")}


def _declared_kind(component: dict) -> tuple[str, str] | None:
    for key, where in (("component_kind", "schematic"), ("pcb_component_kind", "footprint")):
        hit = _DECLARED_KINDS.get(str(component.get(key) or ""))
        if hit:
            return hit[0], f"{where} component type {hit[1]}"
    return None


def classify(designator: str, component: dict, *, override: str | None = None, override_reason: str = "") -> tuple[str, str]:
    """(kind, reason) for one export component; ``override`` (a kind) wins when given."""
    if override:
        return override, override_reason or "override"
    declared = _declared_kind(component)
    if declared:
        return declared
    prefix = _prefix(designator)
    base = next((kind for start, kind in _PREFIX if prefix == start), None)
    base = base or next((kind for start, kind in _PREFIX if len(start) == 1 and prefix[:1] == start), "unknown")
    base_reason = f"prefix {prefix}" if base != "unknown" else f"prefix {prefix or '-'} not recognised"
    text = " ".join(str(component.get(key) or "") for key in ("description", "comment", "library_reference"))
    text = f"{text} {part_number(component)} {value_of(component)}"
    for kind, pattern, reason in _KEYWORDS:
        if not re.search(pattern, text, re.IGNORECASE):
            continue
        if kind == "isolator":
            why = is_isolator(text)
            if why is None:
                continue
            reason = why
        if kind == "clamp" and base == "ic" and not re.search(_CLAMP_STRONG, text, re.IGNORECASE):
            continue
        if kind == base:
            return base, f"{base_reason}, {reason}"
        if kind in _REFINES.get(base, ()):
            return kind, f"{base_reason}, {reason}" if base != "unknown" else reason
    return base, base_reason


#: Proof that a pad-only part is mechanical: a hole/fiducial designator prefix, or a hole/standoff keyword in its
#: footprint, library reference or description ("for metal threads" is not one: a screw terminal pad is copper).
#: A mechanical part never merges nets in ``etch islands`` (see ``etch_islands._role``).
_HOLE_PREFIX = {"MH", "BH", "H", "FID", "M"}
_HOLE_TEXT = re.compile(r"mount(?:ing)?[\s_-]*hole|\bMTG\b|\bMH\d|fiducial|\bFID\b|stand[\s_-]?off|spacer|"
                        r"\bhole\b|\bNPTH\b|\bscrew\s*hole", re.IGNORECASE)


def refine_mechanical(designator: str, component: dict, pins: dict[str, str], reason: str) -> tuple[str, str]:
    """A part classed ``mechanical`` by its prefix (``PAD``, ``H``, ...) stays mechanical only when that is proven:
    no net on any pad, or a mounting-hole/fiducial pattern on at most one net. A pad-only part whose pads carry
    electrical nets (solder pads for the mains L/N wires) is a connector, i.e. a cable exit."""
    nets = {net for net in pins.values() if net}
    if not nets:
        return "mechanical", f"{reason}, no net on its pads"
    text = " ".join(str(component.get(key) or "") for key in ("footprint", "library_reference", "description", "comment"))
    hole = _prefix(designator) in _HOLE_PREFIX or _HOLE_TEXT.search(text)
    if hole:
        return "mechanical", f"{reason}, mounting-hole pattern"
    return "connector", (f"{reason}, but its pads carry {len(nets)} electrical net(s) and no mounting-hole pattern: "
                         "treated as a connector (cable exit)")


def _value(kind: str, component: dict) -> tuple[str, float | None, str]:
    candidates = []
    params = component.get("parameters") or {}
    for key, value in params.items():
        if re.sub(r"[^a-z]", "", str(key).lower()) == "value":
            candidates.append(str(value))
    candidates.append(value_of(component))
    text = next((c for c in candidates if c and parse_value(kind, c) is not None), "")
    if text:
        return text, parse_value(kind, text), "value"
    described = _description_value(kind, f"{component.get('description') or ''} {value_of(component)}")
    shown = next((c for c in candidates if c), "")
    return shown, described, "description" if described is not None else ""


class Netlist:
    """Nets, parts and pins of one export, every part classified."""

    def __init__(self, document: dict, *, overrides: dict[str, tuple[str, str]] | None = None):
        if "components" not in document or "nets" not in document:
            raise ValueError("not an etch export document (expected 'components' and 'nets')")
        document = upgrade(document)
        self.nets: dict[str, list[str]] = {name: [pin_ref(*split_pin(pin)) for pin in pins]
                                           for name, pins in (document.get("nets") or {}).items()}
        self.pin_net: dict[str, str] = {pin: name for name, pins in self.nets.items() for pin in pins}
        pins_of: dict[str, dict[str, str]] = {}
        for pin, net in self.pin_net.items():
            designator, number = split_pin(pin)
            pins_of.setdefault(designator, {})[number] = net
        components = document.get("components") or {}
        self.parts: dict[str, Part] = {}
        for designator in sorted(set(components) | set(pins_of)):
            component = components.get(designator) or {}
            kind, reason = classify(designator, component, **dict(zip(("override", "override_reason"),
                                                                       (overrides or {}).get(designator, (None, "")))))
            if kind == "mechanical" and designator not in (overrides or {}):
                kind, reason = refine_mechanical(designator, component, pins_of.get(designator, {}), reason)
            text, value, source = _value(kind, component) if kind in _UNIT_OF else (value_of(component), None, "")
            marked = [str(v) for k, v in (component.get("parameters") or {}).items()
                      if re.sub(r"[^a-z]", "", str(k).lower()) == "value" and dnp_mark(v)]
            marked += [t for t in (str(component.get("comment") or ""), value_of(component)) if dnp_mark(t)]
            self.parts[designator] = Part(
                designator, kind, reason, value_text=text, value=value, unit=_UNIT_OF.get(kind), value_source=source,
                comment=str(component.get("comment") or ""),
                fitted=bool(component.get("fitted", True)), dnp_value=marked[0] if marked else "", pins=dict(sorted(pins_of.get(designator, {}).items())),
                description=str(component.get("description") or ""),
                library_reference=str(component.get("library_reference") or ""),
                footprint=str(component.get("footprint") or ""), part_number=part_number(component),
                parameters=dict(component.get("parameters") or {}))

    def match(self, pattern: str) -> list[str]:
        """Designators matching a glob, or ``comment:`` / ``lib:`` / ``value:`` / ``description:`` globs."""
        field_name, _, glob = pattern.partition(":") if ":" in pattern else ("designator", "", pattern)
        getter = {"designator": lambda p: p.designator, "comment": lambda p: p.comment, "value": lambda p: p.value_text,
                  "lib": lambda p: p.library_reference, "description": lambda p: p.description,
                  "mpn": lambda p: p.part_number}.get(field_name.lower())
        if getter is None:
            raise ValueError(f"unknown rule field {field_name!r} (designator, comment, value, lib, description, mpn)")
        return [d for d, part in self.parts.items() if fnmatch.fnmatchcase(getter(part).lower(), glob.lower())]
