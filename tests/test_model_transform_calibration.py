import json
import math
from pathlib import Path

import pytest

from etch_for_altium.model_transform_calibration import _component_records, _transform_equivalent, build_calibration_requests, verify_pose_calibration


ROOT = Path(__file__).parents[1]
MATRIX = ROOT / "fixtures/model-transform-calibration-matrix.json"


def test_native_euler_quantization_is_bounded_without_weakening_exact_coordinates():
    expected = {
        "origin_internal": [0, 0], "origin_mm": [0, 0], "rotation_deg": 0,
        "model_rotation_deg": [-90, 0, 0], "model_dz_internal": 0,
        "model_dz_mm": 0, "standoff_height_internal": 0, "standoff_height_mm": 0,
    }
    assert _transform_equivalent(
        {**expected, "model_rotation_deg": [-90.00000933466734, 0, 0.00000500895635]},
        expected,
    )
    assert not _transform_equivalent(
        {**expected, "model_rotation_deg": [-90.00003, 0, 0]}, expected
    )
    assert not _transform_equivalent({**expected, "origin_internal": [1, 0]}, expected)


def test_ipc_component_record_includes_nested_native_placement(tmp_path):
    carrier = tmp_path / "nested.cvg"
    carrier.write_text("""<IPC-2581><Components><Component packageRef='P1'>
      <RefDes>U1</RefDes><Xform rotation='90' mirror='false'/><Location x='1' y='2'/>
    </Component></Components></IPC-2581>""", encoding="utf-8")
    records = _component_records(carrier)
    assert {row["tag"] for row in records} == {"Component", "RefDes", "Xform", "Location"}
    assert any(row["attributes"].get("rotation") == "90" for row in records)


def test_request_builder_emits_exact_case_paths_and_optional_ipc():
    rows = build_calibration_requests(MATRIX, r"C:\Etch\canaries\etch-operations-ma2",
                                      r"C:\fixture.PcbLib", "a" * 64, r"C:\candidate.PcbDoc", "b" * 64,
                                      r"C:\candidate.OutJob", "c" * 64)
    assert list(rows)[0] == "identity_all" and len(rows) == 18
    assert rows["rx_p90"]["output_path"].endswith(r"cases\rx_p90\candidate.step")
    assert rows["identity_all"]["ipc2581_output_directory"].endswith(r"cases\identity_all\ipc2581")
    assert "ipc2581_output_directory" not in rows["rx_n90"]
