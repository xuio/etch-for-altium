"""Lock the two staged Bourns lands to their archived vendor drawings."""

from __future__ import annotations

import hashlib
import json
from pathlib import Path
import pytest

pytestmark = pytest.mark.monorepo  # reads monorepo files outside this tree (tests/conftest.py)


ROOT = Path(__file__).resolve().parents[3]
LANDS = ROOT / "hardware/altium/footprints/vendor-custom.json"


def test_srp5030ta_vendor_land_dimensions_and_source():
    land = json.loads(LANDS.read_text(encoding="utf-8"))["INDM570X520X280-SRP5030TA"]
    drawing = ROOT / "hardware/main-board/reference/usb-c-library/SRP5030TA.pdf"
    assert hashlib.sha256(drawing.read_bytes()).hexdigest() == (
        "4a4ce681e20e29b4b888dc3a783f7e30eb7a75541f16591b2c1da921b26c7e32"
    )
    pads = sorted(land["pads"], key=lambda pad: pad["x"])
    assert [pad["designator"] for pad in pads] == ["1", "2"]
    assert all((pad["width"], pad["height"], pad["shape"]) == (2.0, 1.8, "rectangle") for pad in pads)
    assert pads[1]["x"] + pads[1]["width"] / 2 - (pads[0]["x"] - pads[0]["width"] / 2) == 6.5
    assert pads[1]["x"] - pads[1]["width"] / 2 - (pads[0]["x"] + pads[0]["width"] / 2) == 2.5
    assert land["body"] == {"x": 5.7, "y": 5.2, "height": 2.8}


def test_srp1770ta_vendor_land_dimensions_and_source():
    land = json.loads(LANDS.read_text(encoding="utf-8"))["INDM1760X1690X670-SRP1770TA"]
    drawing = ROOT / "hardware/main-board/reference/usb-c-library/SRP1770TA.pdf"
    assert hashlib.sha256(drawing.read_bytes()).hexdigest() == (
        "682d365dcabb172e863ffe13ba11d66b712b0a6610353149d6293e3f8ac38b95"
    )
    pads = sorted(land["pads"], key=lambda pad: pad["x"])
    assert [pad["designator"] for pad in pads] == ["1", "2"]
    assert all((pad["width"], pad["height"], pad["shape"]) == (3.15, 12.5, "rectangle") for pad in pads)
    assert abs(pads[1]["x"] + pads[1]["width"] / 2 - (pads[0]["x"] - pads[0]["width"] / 2) - 18.5) < 1e-9
    assert abs(pads[1]["x"] - pads[1]["width"] / 2 - (pads[0]["x"] + pads[0]["width"] / 2) - 12.2) < 1e-9
    assert land["body"] == {"x": 17.6, "y": 16.9, "height": 6.7}
