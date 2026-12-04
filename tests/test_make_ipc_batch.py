from __future__ import annotations

import importlib.util
from pathlib import Path

import pytest

pytestmark = pytest.mark.monorepo  # reads monorepo files outside this tree (tests/conftest.py)


SCRIPT = Path(__file__).parents[3] / "hardware" / "altium" / "scripts" / "make_ipc_batch.py"
MODULE = None
if SCRIPT.is_file():  # monorepo script; absent standalone -> every test here skips via the marker
    SPEC = importlib.util.spec_from_file_location("make_ipc_batch", SCRIPT)
    assert SPEC and SPEC.loader
    MODULE = importlib.util.module_from_spec(SPEC)
    SPEC.loader.exec_module(MODULE)


def test_generator_values_excludes_only_recognized_patch_groups() -> None:
    complete, patch_only = MODULE.generator_values({
        "VSSOP8": {"FootprintDescription": "complete", "PinCount": "8", "Pitch": "0.5"},
        "HTSSOP20_EP": {"D2min": "2.94", "E2max": "3.15", "VendorLandL": "1.78"},
    })
    assert list(complete) == ["VSSOP8"]
    assert patch_only == ["HTSSOP20_EP"]


def test_generator_values_rejects_accidentally_incomplete_definition() -> None:
    with pytest.raises(ValueError, match="missing FootprintDescription"):
        MODULE.generator_values({"BROKEN": {"PinCount": "8", "Pitch": "0.5"}})


def test_drt_vendor_row_pitch_projects_to_required_native_pitch1() -> None:
    projected = MODULE.native_field_projection(
        "SOT23", "SOT9X3-3P70_100X80X50-DRT",
        {"VendorRowPitch": "0.85", "Pitch": "0.70"})
    assert projected["Pitch1"] == "0.85"
    assert projected["Pitch"] == "0.70"


def test_native_pitch_projection_is_exactly_scoped_and_conflict_safe() -> None:
    assert "Pitch1" not in MODULE.native_field_projection(
        "SOT23", "SOT23-3P95_290X160X145", {"VendorRowPitch": "1.90"})
    with pytest.raises(ValueError, match="conflicts"):
        MODULE.native_field_projection(
            "SOT23", "SOT9X3-3P70_100X80X50-DRT",
            {"VendorRowPitch": "0.85", "Pitch1": "0.90"})
