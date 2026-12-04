import json
from pathlib import Path

import pytest

from etch_for_altium.model_transform_roundtrip import (
    verify_board_step_placement_probe,
    verify_model_transform_roundtrip,
)

pytestmark = pytest.mark.monorepo  # reads monorepo files outside this tree (tests/conftest.py)


ROOT = Path(__file__).parents[1]
STEP = ROOT.parents[1] / "hardware/mechanical/steplib/USB_C_Receptacle_Amphenol_12401610E4-2A.step"


def _fixture(root: Path, *, rotation=(90, 0, 0)) -> None:
    root.mkdir()
    source = STEP.read_text(encoding="utf-8")
    for name in ("rx90-direct.step", "rx90-save-model.step"):
        (root / name).write_text(source, encoding="utf-8")
    placement = """
#900001=CARTESIAN_POINT('',(0.,0.,0.));
#900002=DIRECTION('',(0.,0.,1.));
#900003=DIRECTION('',(1.,0.,0.));
#900004=AXIS2_PLACEMENT_3D('',#900001,#900002,#900003);
#900005=CARTESIAN_POINT('',(0.,0.,0.));
#900006=DIRECTION('',(0.,0.,1.));
#900007=DIRECTION('',(1.,0.,0.));
#900008=AXIS2_PLACEMENT_3D('',#900005,#900006,#900007);
#900009=ITEM_DEFINED_TRANSFORMATION('','',#900004,#900008);
"""
    split = source.rfind("ENDSEC;")
    (root / "rx90-add-to.step").write_text(source[:split] + placement + source[split:], encoding="utf-8")
    transform = {"origin_internal": [0, 0], "origin_mm": [0, 0], "rotation_deg": 0,
                 "model_rotation_deg": list(rotation), "model_dz_internal": 0, "model_dz_mm": 0,
                 "standoff_height_internal": -354331, "standoff_height_mm": -0.90000074}
    model = {"body_unique_id": "model:fixture-step:0000", "legacy_body_id": "name:unstable", "transform": transform}
    before = {"path": r"C:\candidate.PcbLib", "source_sha256": "a" * 64,
              "components": [{"footprint": "FIXTURE", "models": [{**model, "transform": {**transform, "model_rotation_deg": [0, 0, 0]}}]}]}
    after = {"path": r"C:\candidate.PcbLib", "source_sha256": "b" * 64,
             "components": [{"footprint": "FIXTURE", "models": [model]}]}
    payloads = {"before.json": before, "after.json": after, "apply-job.json": {"status": "succeeded"},
                "export-direct.json": {}, "export-add-to.json": {}, "save-model-inspection.json": {},
                "worker-reload.json": {"result": {"sha256": "c" * 64, "generation": 1, "process_id": 2}}}
    for name, value in payloads.items():
        (root / name).write_text(json.dumps(value), encoding="utf-8")


def test_roundtrip_gate_blocks_three_native_routes_that_export_unplaced_geometry(tmp_path):
    root = tmp_path / "evidence"; _fixture(root)
    report = verify_model_transform_roundtrip(root, STEP)
    assert report["status"] == "blocked"
    assert report["gate_verdict"] == "native-export-not-placement-aware"
    assert len(report["approaches"]) == 3
    assert all(row["placement_folded"] is False for row in report["approaches"])
    assert report["measurements"]["source"]["lead_centroid_count"] == 24
    assert report["approaches"][2]["assembly_placements"][0]["identity"] is True
    assert set(report["unresolved"]) >= {"Euler sign", "Euler axis order", "standoff sign/interaction"}


def test_roundtrip_gate_rejects_non_rx_fixture(tmp_path):
    root = tmp_path / "evidence"; _fixture(root, rotation=(0, 90, 0))
    with pytest.raises(ValueError, match="not RX=90"):
        verify_model_transform_roundtrip(root, STEP)


def _board_probe_fixture(root: Path, *, z_axis=(0, -1, 0)) -> tuple[Path, Path, Path]:
    root.mkdir()
    source = STEP.read_text(encoding="utf-8")
    placement = f"""
#900001=CARTESIAN_POINT('',(0.,0.,0.));
#900002=DIRECTION('',(0.,0.,1.));
#900003=DIRECTION('',(1.,0.,0.));
#900004=AXIS2_PLACEMENT_3D('',#900001,#900002,#900003);
#900005=CARTESIAN_POINT('',(0.,0.,0.));
#900006=DIRECTION('',({z_axis[0]},{z_axis[1]},{z_axis[2]}));
#900007=DIRECTION('',(1.,0.,0.));
#900008=AXIS2_PLACEMENT_3D('',#900005,#900006,#900007);
#900009=ITEM_DEFINED_TRANSFORMATION('','',#900004,#900008);
"""
    split = source.rfind("ENDSEC;")
    board = root / "candidate.step"
    board.write_text(source[:split] + placement + source[split:], encoding="utf-8")
    native = root / "probe.json"
    native.write_text(json.dumps({
        "status": "exported", "scratch_board_restored": True, "scratch_outjob_preserved": True,
        "output_sha256": __import__("hashlib").sha256(board.read_bytes()).hexdigest(),
        "source_library_sha256": "a" * 64, "source_component": "FIXTURE", "body_unique_id": "model:fixture:0000",
        "stored_transform": {"model_rotation_deg": [90, 0, 0]},
        "component_placement": {"x_internal": 0, "y_internal": 0, "rotation_deg": 0, "bottom_side": False},
        "scratch_board_input_sha256": "b" * 64, "scratch_outjob_sha256": "c" * 64,
        "native_export": {"native_generator": "ExportSTEP", "accepted": True},
    }), encoding="utf-8")
    worker = root / "worker.json"
    worker.write_text(json.dumps({"result": {"generation": 4, "sha256": "d" * 64, "process_id": 42}}), encoding="utf-8")
    return native, board, worker


def test_board_step_probe_measures_folded_positive_rx_and_leads(tmp_path):
    native, board, worker = _board_probe_fixture(tmp_path / "ma1")
    report = verify_board_step_placement_probe(native, board, STEP, worker)
    assert report["status"] == "passed" and report["gate_verdict"] == "placement-folded"
    assert report["next_milestone"] == "M-A2"
    assert report["measurement"]["rx_sign"] == "positive_90"
    assert report["measurement"]["lead_centroid_count"] == 24
    assert report["measurement"]["model_bounds_mm"] == [-4.6, -3.28, -5.23, 4.6, 0.9, 5.27]


def test_board_step_probe_rejects_recanonicalized_identity_carrier(tmp_path):
    native, board, worker = _board_probe_fixture(tmp_path / "ma1", z_axis=(0, 0, 1))
    with pytest.raises(ValueError, match="candidate quarter-turn"):
        verify_board_step_placement_probe(native, board, STEP, worker)
