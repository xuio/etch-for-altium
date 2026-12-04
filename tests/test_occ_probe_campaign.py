import json
from pathlib import Path

import pytest

from etch_for_altium.occ_probe_campaign import PROBE_FILES, verify_occ_probe_matrix


ROOT = Path(__file__).parents[1]
STEP = ROOT.parents[1] / "hardware/mechanical/steplib/USB_C_Receptacle_Amphenol_12401610E4-2A.step"


def _matrix(tmp_path: Path) -> None:
    def exploration(counts):
        rows = []
        for kind, name in ((2, "solids"), (3, "shells"), (4, "faces"), (7, "vertices")):
            statuses = {"create": [{"status": 0, "count": 1}], "init": [{"status": 0, "count": 1}],
                        "more": [{"status": 0, "count": counts[name] + 1}],
                        "current": [{"status": 0, "count": counts[name]}],
                        "next": [{"status": 0, "count": counts[name]}]}
            row = {"kind": kind, "count": counts[name], "statuses": statuses,
                   "surfaceTypes": {}, "vertexBounds": None}
            if kind == 4:
                statuses.update({"to_face": [{"status": 0, "count": counts[name]}],
                                 "face_surface_type": [{"status": 0, "count": counts[name]}],
                                 "get_plane": [{"status": 0, "count": counts[name]}]})
                row["surfaceTypes"] = {"0": counts[name]}
            if kind == 7:
                statuses.update({"to_vertex": [{"status": 0, "count": counts[name]}],
                                 "vertex_xyz": [{"status": 0, "count": counts[name]}]})
                row["vertexBounds"] = {"x_min": -4.6, "y_min": -5.23, "z_min": -0.9,
                                       "x_max": 4.6, "y_max": 5.27, "z_max": 3.28}
            rows.append(row)
        return rows
    solid_counts = {"solids": 39, "shells": 39, "faces": 555, "vertices": 5328}
    shell_counts = {"solids": 0, "shells": 6, "faces": 101, "vertices": 1114}
    common = {
        "schema": "org.etch.occ-cold-probe", "version": "0.1.0",
        "elapsed_ms": 10.0, "build_fingerprint_hash": "build",
        "build_fingerprint": {"modules": [{"name": "Etch.Worker.dll", "sha256": "worker"}]},
        "healing_profile": {"id": "installed-native-default"},
    }
    results = {
        "wrapper": {"returned_object": True},
        "document": {"raw_status": 0}, "shape_tool": {"raw_status": 0},
        "transformation": {"raw_status": 0}, "triangulation": {"raw_status": 0},
        "step_xde_bbox": {
            "load_status": 0, "document_status": 0, "tool_status": 0,
            "labels": {"names": ["fixture"]}, "labels_survive": True,
            "colors_observable": False, "colors_survive": None, "color_caveat": "no getter",
            "bounds": {"xMin": -4.6000001, "yMin": -5.2300001, "zMin": -0.9000001,
                       "xMax": 4.6000001, "yMax": 5.2700001, "zMax": 3.2800001},
            "counts": solid_counts, "exploration_statuses": exploration(solid_counts),
        },
        "non_solid": {"counts": shell_counts, "exploration_statuses": exploration(shell_counts)},
        "explore_transform_distance": {
            "create_transform_status": 0, "identity_status": 0, "translate_status": 0,
            "transform_status": 0, "min_distance_status": 0,
            "measured_translation_x": 10.0, "min_distance": 0.8,
            "counts": solid_counts, "exploration_statuses": exploration(solid_counts),
        },
        "healing_roundtrip": {
            "deterministic": True,
            "first": {"bounds": [1], "counts": solid_counts, "exploration_statuses": exploration(solid_counts)},
            "second": {"bounds": [1], "counts": solid_counts, "exploration_statuses": exploration(solid_counts)}, "source_sha256": "source",
            "rejected_route": "non-authoritative export",
        },
        "mesh_iterator": {"mesh_part_count": 1},
    }
    for pid, (probe, filename) in enumerate(PROBE_FILES.items(), 1):
        payload = {**common, "probe": probe,
                   "process": {"process_id": pid, "cold_process_required": True},
                   "result": results[probe]}
        if probe in {"step_xde_bbox", "healing_roundtrip"}:
            payload["fixture"] = {"sha256": "0fff21d93e9849e225695fc34dc559359fefeed80c8046e55eecc9f011ec2d87"}
        (tmp_path / filename).write_text(json.dumps(payload), encoding="utf-8")


@pytest.mark.monorepo
def test_occ_probe_matrix_is_cold_build_bound_and_altium_free(tmp_path):
    _matrix(tmp_path)
    report = verify_occ_probe_matrix(tmp_path, STEP)
    assert report["status"] == "passed"
    assert report["backend_verdict"] == "viable-with-caveats"
    assert len({row["process_id"] for row in report["probes"]}) == len(PROBE_FILES)
    assert max(report["bbox_padding_mm"].values()) < 1e-5
    assert report["color"]["survival"] is None
    assert report["healing"]["deterministic"] is True


def test_occ_probe_matrix_rejects_reused_process_and_unobservable_color_claim(tmp_path):
    _matrix(tmp_path)
    path = tmp_path / PROBE_FILES["document"]
    payload = json.loads(path.read_text())
    payload["process"]["process_id"] = 1
    path.write_text(json.dumps(payload), encoding="utf-8")
    with pytest.raises(ValueError, match="distinct Altium process"):
        verify_occ_probe_matrix(tmp_path, STEP)
    _matrix(tmp_path)
    path = tmp_path / PROBE_FILES["step_xde_bbox"]
    payload = json.loads(path.read_text())
    payload["result"]["colors_survive"] = False
    path.write_text(json.dumps(payload), encoding="utf-8")
    with pytest.raises(ValueError, match="must not claim color survival"):
        verify_occ_probe_matrix(tmp_path, STEP)
