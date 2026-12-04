import json
import math
from pathlib import Path

import pytest

from etch_for_altium.model_transform_calibration import _component_records, _transform_equivalent, build_calibration_requests, verify_pose_calibration


ROOT = Path(__file__).parents[1]
MATRIX = ROOT / "fixtures/model-transform-calibration-matrix.json"
STEP = ROOT.parents[1] / "hardware/mechanical/steplib/USB_C_Receptacle_Amphenol_12401610E4-2A.step"


def _mul(left, right):
    return [[sum(left[r][k] * right[k][c] for k in range(3)) for c in range(3)] for r in range(3)]


def _rotation(axis, degrees):
    angle = math.radians(degrees); c, s = math.cos(angle), math.sin(angle)
    if axis == "x": return [[1, 0, 0], [0, c, -s], [0, s, c]]
    if axis == "y": return [[c, 0, s], [0, 1, 0], [-s, 0, c]]
    return [[c, -s, 0], [s, c, 0], [0, 0, 1]]


def _pose(case):
    transform = case["transform"]; rx, ry, rz = transform["model_rotation_deg"]
    model = _mul(_rotation("z", rz), _mul(_rotation("y", ry), _rotation("x", rx)))
    model = _mul(_rotation("z", transform["rotation_deg"]), model)
    component = _rotation("z", 0)
    if case["component_placement"]["bottom_side"]:
        component = _mul([[1, 0, 0], [0, -1, 0], [0, 0, -1]], component)
    matrix = _mul(component, model)
    origin = [*transform["origin_mm"]]
    origin.append(transform["model_dz_mm"] + transform["standoff_height_mm"])
    return matrix, origin


def _board_step(case, destination):
    matrix, origin = _pose(case); source = STEP.read_text(encoding="utf-8")
    x = [matrix[row][0] for row in range(3)]; z = [matrix[row][2] for row in range(3)]
    placement = f"""
#900001=PRODUCT('U1','U1','',(#8));
#900002=PRODUCT_DEFINITION_FORMATION('','',#900001);
#900003=PRODUCT_DEFINITION('design','',#900002,#208);
#900004=PRODUCT_DEFINITION_SHAPE('','',#900003);
#900005=CARTESIAN_POINT('',({origin[0]},{origin[1]},{origin[2]}));
#900006=DIRECTION('',({z[0]},{z[1]},{z[2]}));
#900007=DIRECTION('',({x[0]},{x[1]},{x[2]}));
#900008=AXIS2_PLACEMENT_3D('',#900005,#900006,#900007);
#900009=SHAPE_REPRESENTATION('',(#11,#900008),#3);
#900010=SHAPE_DEFINITION_REPRESENTATION(#900004,#900009);
"""
    split = source.rfind("ENDSEC;")
    destination.write_text(source[:split] + placement + source[split:], encoding="utf-8")


def _runtime(path):
    path.write_text(json.dumps({
        "schema": "org.etch.model-transform-calibration-runtime", "version": "1.0.0",
        "active_executable_sha256": "d" * 64, "worker_sha256": "e" * 64,
        "export_step_module_sha256": "f" * 64, "native_generator_module_set_sha256": "1" * 64,
        "healing_profile": {"id": "installed-native-default", "explicit_api_settings": []},
        "version_disclosure": "withheld; hashes are the invalidation authority",
    }), encoding="utf-8")
    return path


def _fixture(root):
    matrix = json.loads(MATRIX.read_text())
    for case in matrix["cases"]:
        case_root = root / case["id"]; case_root.mkdir(parents=True)
        step = case_root / "candidate.step"; _board_step(case, step)
        import hashlib
        native = {
            "status": "exported", "scratch_board_restored": True, "scratch_outjob_preserved": True,
            "output_sha256": hashlib.sha256(step.read_bytes()).hexdigest(), "requested_transform": case["transform"],
            "staged_transform": ({**case["transform"], "rotation_deg": 0, "model_rotation_deg": [0, 0, 37]} if case["id"] == "planar_p37" else case["transform"]),
            "component_placement": case["component_placement"], "source_library_sha256": "a" * 64,
            "scratch_board_input_sha256": "b" * 64, "scratch_outjob_sha256": "c" * 64,
        }
        if case["component_placement"]["bottom_side"]:
            native["live_native_readback"] = {"component_placement": {"rotation_deg": 0, "bottom_side": False, "layer": 32}}
            native["component_side_normalization"] = {"code": "BOTTOM_LAYER_WITH_FALSE_FLIPPED_FLAG"}
        if case["id"] == "planar_p37":
            native["transform_normalization"] = {"code": "PLANAR_ROTATION_FOLDED_TO_MODEL_RZ"}
        (case_root / "probe.json").write_text(json.dumps(native), encoding="utf-8")
        if case["capture_ipc2581"]:
            rotation = case["component_placement"]["rotation_deg"]; side = "bottom" if case["component_placement"]["bottom_side"] else "top"
            layer = "Bottom Layer" if side == "bottom" else "Top Layer"
            xform = f" rotation='{rotation}'" if rotation else ""
            if side == "bottom":
                xform += " mirror='true'"
            (case_root / "candidate.cvg").write_text(
                f"<IPC-2581><Components><Component refDes='U1' layerRef='{layer}' height='3.28' standoff='0' packageRef='USB_C_12401610E4_2A'><Xform{xform}/><Location x='0' y='0'/></Component></Components></IPC-2581>",
                encoding="utf-8")
    return root


@pytest.mark.monorepo
def test_complete_pose_matrix_derives_axes_composition_and_ipc_scope(tmp_path):
    report = verify_pose_calibration(_fixture(tmp_path / "evidence"), MATRIX, STEP, _runtime(tmp_path / "runtime.json"))
    assert report["status"] == "passed" and len(report["cases"]) == 18
    assert all(case["lead_centroid_count"] == 24 for case in report["cases"])
    assert report["derived_convention"]["component_rotation_carried_by_board_step"] is False
    assert report["derived_convention"]["component_composition_order"] == "not-observable-board-step-omits-component-planar-rotation"
    assert report["derived_convention"]["bottom_composition_order"] == "bottom_then_model"
    assert report["ipc2581_characterization"]["component_placement_carried"] is True
    assert report["ipc2581_characterization"]["model_body_transform_carried"] is False
    assert report["ipc2581_characterization"]["model_body_envelope_carried"] is False
    assert report["ipc2581_characterization"]["counts_as_second_carrier_for"] == "component-placement"


@pytest.mark.monorepo
def test_pose_matrix_fails_when_one_case_is_missing(tmp_path):
    root = _fixture(tmp_path / "evidence")
    (root / "rz_n90" / "candidate.step").unlink()
    with pytest.raises(ValueError, match="rz_n90 is incomplete"):
        verify_pose_calibration(root, MATRIX, STEP, _runtime(tmp_path / "runtime.json"))


@pytest.mark.monorepo
def test_pose_matrix_fails_without_exact_runtime_hashes(tmp_path):
    runtime = _runtime(tmp_path / "runtime.json")
    value = json.loads(runtime.read_text()); value["worker_sha256"] = "unknown"
    runtime.write_text(json.dumps(value), encoding="utf-8")
    with pytest.raises(ValueError, match="worker_sha256"):
        verify_pose_calibration(_fixture(tmp_path / "evidence"), MATRIX, STEP, runtime)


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
