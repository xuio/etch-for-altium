"""Canonical symbol presentation derived from governed pin tables.

The pin CSV remains electrical/source truth.  This module is the single
presentation authority used by the library compiler; legacy builders may
import it only to verify that their projection agrees.
"""

from __future__ import annotations

import re


DAP_NAMES = {
    "DAP", "EP", "EPAD", "EXPOSED_PAD", "GND_DAP", "POWERPAD_GND", "P_VSS",
}

# Reviewed display-only aliases.  The source spelling remains in the pin CSV
# and in the pin description/metadata; these strings only control the visible
# symbol label.
DISPLAY_PIN_ALIASES = {
    ("U-USB2514BI-AEZG-TR", "3"): "USBDM_DN2",
    ("U-USB2514BI-AEZG-TR", "8"): "USBDM_DN4",
    ("U-USB2514BI-AEZG-TR", "22"): "SDA/SMBDATA",
    ("U-USB2514BI-AEZG-TR", "28"): "SUSP_IND/LOCAL_PWR",
    ("U-LM5122MH", "3"): "ISENSE_N",
    ("U-LM5122MH", "4"): "ISENSE_P",
}

DISTINCT_RAIL_MARKER = "DISTINCT-RAILS"


def overbar(name: str, active_low: bool) -> str:
    """Return Altium's per-character active-low overbar encoding."""
    return "".join(character + "\\" for character in name) if active_low else name


def strip_overbar(name: str) -> str:
    return name.replace("\\", "")


def _original_name(row: dict[str, str]) -> str:
    return (row.get("original_pin_name") or row.get("pin_name") or "").upper().replace(" ", "_")


def is_dap(row: dict[str, str]) -> bool:
    """Identify a chip-attached ground pad from identity or governed prose.

    USB2514Bi pin 37 is named VSS in the vendor table, but its governed
    description explicitly identifies it as the device's exposed DAP.  The
    description fallback is deliberately constrained to a power/GND row so an
    exposed signal/return pad such as LTC3896 VOUT- is never renamed.
    """
    name = _original_name(row)
    number = (row.get("pin_number") or "").upper()
    description = (row.get("description") or "").upper()
    # A repeated EP spelling can identify both a package paddle and an
    # ordinary lead internally bonded to that paddle. The latter remains EP
    # on the visible face; calling both DAP destroys the distinction and makes
    # the authored multiset unrecoverable (LM5146 pins 15 and 21).
    internally_connected_lead = (
        "INTERNALLY CONNECTED TO" in description
        and any(token in description for token in ("EXPOSED PAD", "PADDLE", "DAP", "EPAD"))
    )
    if internally_connected_lead:
        return False
    if (name in DAP_NAMES or number in {"DAP", "EP", "EPAD", "PAD", "POWERPAD"}) and not internally_connected_lead:
        return True
    group = (row.get("group") or "").upper()
    return (
        row.get("electrical_type") == "eElectricPower"
        and group in {"GND", "GROUND", "POWERPAD"}
        and "EXPOSED" in description
        and any(token in description for token in ("PAD", "PADDLE", "DAP", "EPAD"))
    )


def rail_base(name: str, row: dict[str, str]) -> str:
    """Collapse parallel physical rail ordinals unless source marks them distinct."""
    if DISTINCT_RAIL_MARKER in " ".join(str(value) for value in row.values()).upper():
        return name.upper()
    value = name.upper()
    electrical_type = row.get("electrical_type", "")
    group = row.get("group", "")
    underscored = re.fullmatch(r"(.+)_([0-9]+)", value)
    if underscored and (
        electrical_type == "eElectricPower"
        or group.upper() in {"POWER", "GND", "SUPPLY", "POWERPAD"}
        or underscored.group(1) in {"VIN", "SW"}
    ):
        return underscored.group(1)
    compact = re.fullmatch(
        r"(GND|AGND|DGND|PGND|VSS|AVSS|DVSS|VSSA|VSSD|VREFH|VREFL)([0-9]+)", value
    )
    return compact.group(1) if compact else value


def concise_rk3588_mux_name(name: str) -> str:
    """Show primary function plus GPIO identity while source keeps full mux text."""
    name = re.sub(r"^PCIE30_PORT([0-9]+)_", r"PCIE3_P\1_", name)
    alternatives = name.split("/")
    if len(alternatives) > 2 and alternatives[-1].startswith("GPIO"):
        return f"{alternatives[0]}/{alternatives[-1]}"
    if name.startswith("PCIE20_") and len(alternatives) > 1:
        return alternatives[0]
    if name.startswith(("MIPI_DPHY", "HDMI_TX", "TYPEC")) and len(alternatives) > 1:
        return alternatives[0]
    if name.startswith("MIPI_DPHY") and alternatives[-1] == "NO_USE":
        return alternatives[0]
    return name.replace("HDMI/EDP_", "HDMI_EDP_")


def presentation_base_name(symbol_name: str, source: dict[str, str]) -> str:
    """Derive the visible uppercase name before active-low decoration."""
    row = dict(source)
    row["original_pin_name"] = source.get("original_pin_name") or source.get("pin_name", "")
    name = row["original_pin_name"].upper()
    if symbol_name == "U-ZD25WQ16CEIGR" and row.get("pin_number", "").upper() == "EP":
        # The Zetta drawing specifies an exposed metal zone but assigns no
        # electrical rail.  Operator-approved isolated copper must not be
        # rendered as DAP, which the house convention reserves for grounded
        # die pads.  Keep the vendor identity in the pin table/description.
        return "EP_ISOLATED"
    name = DISPLAY_PIN_ALIASES.get((symbol_name, row.get("pin_number", "").upper()), name)
    if is_dap(row):
        return "DAP"
    name = rail_base(name, row)
    if symbol_name == "U-AK5578EN" and name in {"AVDD1", "AVDD2"}:
        name = "AVDD"
    if symbol_name == "U-RK3588":
        name = concise_rk3588_mux_name(name)
    return name


def presentation_pin_name(symbol_name: str, source: dict[str, str]) -> str:
    """Derive the exact visible Altium pin name from one governed CSV row."""
    return overbar(presentation_base_name(symbol_name, source), source.get("active_low") == "1")
