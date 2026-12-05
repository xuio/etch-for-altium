from __future__ import annotations

"""Independent M9 verifier for native model-transform export probes.

This module deliberately does not implement Altium's Euler convention.  It
measures exported STEP geometry and assembly placement records, then determines
whether either possible RX=90-degree sign is observable.  A raw/unplaced export
is a blocker, never evidence for a convention.
"""

import hashlib
import json
import math
from pathlib import Path
import re
from typing import Any, Iterable

from .model_alignment import parse_step_geometry


SCHEMA = "org.etch.model-transform-roundtrip-gate"
VERSION = "1.0.0"
BOARD_PROBE_SCHEMA = "org.etch.model-transform-board-placement-gate"
BOARD_PROBE_VERSION = "1.0.0"


def _sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _bounds(points: Iterable[tuple[float, float, float]]) -> list[float]:
    values = tuple(points)
    if not values:
        raise ValueError("STEP geometry has no vertex-referenced points")
    return [min(p[0] for p in values), min(p[1] for p in values), min(p[2] for p in values),
            max(p[0] for p in values), max(p[1] for p in values), max(p[2] for p in values)]


def _round_point(point: tuple[float, float, float]) -> list[float]:
    return [round(value, 9) for value in point]


def _geometry(path: Path) -> dict[str, Any]:
    geometry = parse_step_geometry(path)
    points = [point for solid in geometry.solids for point in solid.vertices_mm]
    canonical_solids = sorted(
        [[_round_point(point) for point in sorted(set(solid.vertices_mm))] for solid in geometry.solids],
        key=lambda value: (len(value), value),
    )
    solid_boxes = [_bounds(solid.vertices_mm) for solid in geometry.solids]
    lead_centroids = []
    for solid, box in zip(geometry.solids, solid_boxes):
        dx, dy, dz = box[3] - box[0], box[4] - box[1], box[5] - box[2]
        if dx <= 0.4 and dy <= 1.0 and dz <= 0.4 and box[2] >= -0.2 and box[5] <= 0.4:
            count = len(solid.vertices_mm)
            lead_centroids.append(_round_point(tuple(
                sum(point[axis] for point in solid.vertices_mm) / count for axis in range(3)
            )))
    return {
        "sha256": geometry.sha256,
        "geometry_hash": hashlib.sha256(json.dumps(canonical_solids, separators=(",", ":")).encode()).hexdigest(),
        "solid_count": len(geometry.solids),
        "vertex_reference_count": len(points),
        "bounds_mm": [round(value, 9) for value in _bounds(points)],
        "seat_min_z_mm": round(min(point[2] for point in points), 9),
        "lead_centroid_count": len(lead_centroids),
        "lead_centroids_mm": sorted(lead_centroids),
    }


def _statements(text: str) -> Iterable[str]:
    start = 0
    quoted = False
    index = 0
    while index < len(text):
        if text[index] == "'":
            if quoted and index + 1 < len(text) and text[index + 1] == "'":
                index += 2
                continue
            quoted = not quoted
        elif text[index] == ";" and not quoted:
            yield text[start:index].strip()
            start = index + 1
        index += 1


def _vector(args: str) -> tuple[float, float, float]:
    values = re.findall(r"[-+]?(?:\d+(?:\.\d*)?|\.\d+)(?:[Ee][-+]?\d+)?", args)
    if len(values) < 3:
        raise ValueError(f"STEP vector has fewer than three coordinates: {args!r}")
    return tuple(float(value) for value in values[-3:])  # type: ignore[return-value]


def _assembly_placements(path: Path) -> list[dict[str, Any]]:
    entities: dict[int, tuple[str, str, list[int]]] = {}
    for statement in _statements(path.read_text(encoding="utf-8", errors="ignore")):
        match = re.match(r"#(\d+)\s*=\s*([A-Z0-9_]+)\s*\((.*)\)\s*$", statement, re.S | re.I)
        if match:
            args = match.group(3)
            entities[int(match.group(1))] = (match.group(2).upper(), args, [int(value) for value in re.findall(r"#(\d+)", args)])

    def placement(identity: int) -> dict[str, Any]:
        kind, _args, refs = entities.get(identity, ("", "", []))
        if kind != "AXIS2_PLACEMENT_3D" or len(refs) < 3:
            raise ValueError(f"STEP placement #{identity} is not a complete AXIS2_PLACEMENT_3D")
        point = _vector(entities[refs[0]][1]); axis = _vector(entities[refs[1]][1]); ref = _vector(entities[refs[2]][1])
        return {"entity": identity, "origin_mm": _round_point(point), "z_axis": _round_point(axis), "x_axis": _round_point(ref)}

    rows = []
    for identity, (kind, _args, refs) in entities.items():
        if kind != "ITEM_DEFINED_TRANSFORMATION" or len(refs) < 2:
            continue
        source, target = placement(refs[-2]), placement(refs[-1])
        expected_origin = [0.0, 0.0, 0.0]; expected_z = [0.0, 0.0, 1.0]; expected_x = [1.0, 0.0, 0.0]
        rows.append({"entity": identity, "source": source, "target": target,
                     "identity": source["origin_mm"] == expected_origin and target["origin_mm"] == expected_origin
                     and source["z_axis"] == expected_z and target["z_axis"] == expected_z
                     and source["x_axis"] == expected_x and target["x_axis"] == expected_x})
    return rows


def _rx_bounds(points: Iterable[tuple[float, float, float]], sign: int) -> list[float]:
    angle = math.radians(90.0 * sign); c, s = math.cos(angle), math.sin(angle)
    rotated = [(x, y * c - z * s, y * s + z * c) for x, y, z in points]
    return [round(value, 9) for value in _bounds(rotated)]


def _axis_transform(point: tuple[float, float, float], placement: dict[str, Any]) -> tuple[float, float, float]:
    """Apply a measured STEP AXIS2_PLACEMENT_3D without importing Altium conventions."""
    origin = placement["origin_mm"]; x_axis = placement["x_axis"]; z_axis = placement["z_axis"]
    y_axis = [z_axis[1] * x_axis[2] - z_axis[2] * x_axis[1],
              z_axis[2] * x_axis[0] - z_axis[0] * x_axis[2],
              z_axis[0] * x_axis[1] - z_axis[1] * x_axis[0]]
    return tuple(origin[i] + point[0] * x_axis[i] + point[1] * y_axis[i] + point[2] * z_axis[i]
                 for i in range(3))  # type: ignore[return-value]


def verify_board_step_placement_probe(
    native_artifact: str | Path,
    board_step: str | Path,
    source_step: str | Path,
    worker_reload: str | Path,
) -> dict[str, Any]:
    """Decide the board probe from native board STEP geometry and placement records.

    The native receipt proves what was staged.  This verifier independently
    reads the STEP carrier, requires the source B-Rep to be present exactly,
    and derives lead centroids and the seat plane from the measured placement.
    """
    native_path, board_path, source_path, worker_path = map(Path, (native_artifact, board_step, source_step, worker_reload))
    for path in (native_path, board_path, source_path, worker_path):
        if not path.is_file():
            raise ValueError(f"board-probe evidence is missing: {path}")
    native = json.loads(native_path.read_text(encoding="utf-8-sig"))
    worker_job = json.loads(worker_path.read_text(encoding="utf-8-sig"))
    worker = worker_job.get("result", {}).get("worker", worker_job.get("result", {}))
    if native.get("status") != "exported" or native.get("scratch_board_restored") is not True or native.get("scratch_outjob_preserved") is not True:
        raise ValueError("native board-probe transaction did not export and restore both candidate documents")
    if native.get("output_sha256") != _sha256(board_path):
        raise ValueError("native board-probe receipt is not bound to the supplied board STEP")
    stored = native.get("stored_transform", {})
    if stored.get("model_rotation_deg") != [90, 0, 0] or native.get("component_placement") != {
        "x_internal": 0, "y_internal": 0, "rotation_deg": 0, "bottom_side": False,
    }:
        raise ValueError("the board probe did not stage the exact RX=90 / identity-component fixture")

    source = parse_step_geometry(source_path); board = parse_step_geometry(board_path)
    source_signatures = sorted(tuple(sorted(set(solid.vertices_mm))) for solid in source.solids)
    board_signatures = sorted(tuple(sorted(set(solid.vertices_mm))) for solid in board.solids)
    remaining = list(board_signatures)
    for signature in source_signatures:
        try:
            remaining.remove(signature)
        except ValueError as error:
            raise ValueError("board STEP does not contain the exact source model B-Rep") from error

    placements = _assembly_placements(board_path)
    rotated = [row for row in placements if abs(row["target"]["z_axis"][1]) > 0.999999
               and abs(row["target"]["z_axis"][2]) < 0.000001]
    if len(rotated) != 1:
        raise ValueError(f"board STEP has {len(rotated)} candidate quarter-turn model placements; expected exactly one")
    measured = rotated[0]["target"]
    sign = "positive_90" if measured["z_axis"][1] < 0 else "negative_90"
    all_points = [point for solid in source.solids for point in solid.vertices_mm]
    transformed_points = [_axis_transform(point, measured) for point in all_points]
    lead_centroids: list[list[float]] = []
    for solid in source.solids:
        box = _bounds(solid.vertices_mm); dx, dy, dz = box[3] - box[0], box[4] - box[1], box[5] - box[2]
        if dx <= 0.4 and dy <= 1.0 and dz <= 0.4 and box[2] >= -0.2 and box[5] <= 0.4:
            count = len(solid.vertices_mm)
            local = tuple(sum(point[axis] for point in solid.vertices_mm) / count for axis in range(3))
            lead_centroids.append(_round_point(_axis_transform(local, measured)))
    if len(lead_centroids) != 24:
        raise ValueError(f"expected 24 independently classified connector leads, found {len(lead_centroids)}")
    measured_bounds = [round(value, 9) for value in _bounds(transformed_points)]
    expected_bounds = _rx_bounds(all_points, 1 if sign == "positive_90" else -1)
    if any(abs(actual - expected) > 0.000001 for actual, expected in zip(measured_bounds, expected_bounds)):
        raise ValueError(f"measured placement axes and transformed B-Rep disagree: {measured_bounds} != {expected_bounds}")

    report: dict[str, Any] = {
        "schema": BOARD_PROBE_SCHEMA, "version": BOARD_PROBE_VERSION, "status": "passed", "milestone": "M-A1",
        "gate_verdict": "placement-folded", "next_milestone": "M-A2", "candidate_only": True,
        "production_documents_mutated": 0,
        "candidate": {"library_sha256": native["source_library_sha256"], "footprint": native["source_component"],
                      "body_unique_id": native["body_unique_id"], "stored_transform": stored,
                      "component_placement": native["component_placement"],
                      "scratch_board_sha256": native["scratch_board_input_sha256"],
                      "scratch_outjob_sha256": native["scratch_outjob_sha256"]},
        "native_export": native["native_export"],
        "measurement": {"source_model_sha256": _sha256(source_path), "board_step_sha256": _sha256(board_path),
                        "source_solid_count": len(source.solids), "board_solid_count": len(board.solids),
                        "non_model_solid_count": len(remaining), "assembly_placements": placements,
                        "model_placement": measured, "rx_sign": sign, "model_bounds_mm": measured_bounds,
                        "seat_plane_min_z_mm": measured_bounds[2], "seat_plane_max_z_mm": measured_bounds[5],
                        "lead_centroid_count": len(lead_centroids),
                        "lead_centroids_mm": sorted(lead_centroids)},
        "worker": {key: worker.get(key) for key in ("version", "generation", "sha256", "process_id", "loaded_utc")},
        "artifacts": {path.name: {"sha256": _sha256(path), "bytes": path.stat().st_size}
                      for path in (native_path, board_path, source_path, worker_path)},
        "authority": "Altium-free exact B-Rep subset check plus STEP AXIS2_PLACEMENT_3D measurement; lead centroids and seat extents are transformed from measured carrier axes; no Altium Euler convention imported",
    }
    canonical = json.dumps(report, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode()
    report["evidence_hash"] = "sha256:" + hashlib.sha256(canonical).hexdigest()
    return report


def verify_model_transform_roundtrip(evidence_directory: str | Path, source_step: str | Path) -> dict[str, Any]:
    root = Path(evidence_directory); source_path = Path(source_step)
    files = {name: root / name for name in (
        "before.json", "after.json", "apply-job.json", "export-direct.json", "export-add-to.json",
        "save-model-inspection.json", "worker-reload.json", "rx90-direct.step", "rx90-add-to.step", "rx90-save-model.step",
    )}
    missing = [str(path) for path in files.values() if not path.is_file()]
    if missing:
        raise ValueError(f"round-trip evidence is incomplete: {missing}")
    load = lambda name: json.loads(files[name].read_text(encoding="utf-8-sig"))
    before, after, apply_job = load("before.json"), load("after.json"), load("apply-job.json")
    if apply_job.get("status") != "succeeded":
        raise ValueError("known RX=90 transform did not apply successfully")
    before_model = before["components"][0]["models"][0]; after_model = after["components"][0]["models"][0]
    rotations = [float(value) for value in after_model["transform"]["model_rotation_deg"]]
    if rotations != [90.0, 0.0, 0.0]:
        raise ValueError(f"candidate readback is not RX=90: {rotations}")
    if before["source_sha256"] == after["source_sha256"]:
        raise ValueError("candidate native hash did not change after the known transform")
    if not str(after_model["body_unique_id"]).startswith("model:"):
        raise ValueError("candidate did not use the stable model-body fallback identity")

    measurements = {"source": _geometry(source_path)}
    for key, filename in (("direct", "rx90-direct.step"), ("add_to", "rx90-add-to.step"), ("save_model", "rx90-save-model.step")):
        measurements[key] = _geometry(files[filename])
    source_geometry_hash = measurements["source"]["geometry_hash"]
    if any(measurements[key]["geometry_hash"] != source_geometry_hash for key in ("direct", "add_to", "save_model")):
        raise ValueError("one native export changed local B-Rep geometry; this verifier only characterizes the no-placement-folding result")
    placements = _assembly_placements(files["rx90-add-to.step"])
    if len(placements) != 1 or placements[0]["identity"] is not True:
        raise ValueError(f"AddTo export did not contain the observed single identity placement: {placements}")

    geometry = parse_step_geometry(source_path)
    points = [point for solid in geometry.solids for point in solid.vertices_mm]
    possible_rx_bounds = {"positive_90": _rx_bounds(points, 1), "negative_90": _rx_bounds(points, -1)}
    observed = measurements["add_to"]["bounds_mm"]
    if observed in possible_rx_bounds.values():
        raise ValueError("native export unexpectedly contains an RX=90 placement; gate should be revisited")

    worker = load("worker-reload.json")["result"]
    approaches = [
        {"route": "IPCB_Model.ExportToStep", "placement_folded": False, "geometry_hash": measurements["direct"]["geometry_hash"]},
        {"route": "IPCB_ComponentBody.SaveModelToFile", "placement_folded": False, "geometry_hash": measurements["save_model"]["geometry_hash"]},
        {"route": "IPCB_Model.AddTo(identity) + IOccWrapper.ExportToStep", "placement_folded": False,
         "geometry_hash": measurements["add_to"]["geometry_hash"], "assembly_placements": placements},
    ]
    report: dict[str, Any] = {
        "schema": SCHEMA, "version": VERSION, "status": "blocked", "milestone": 9,
        "gate_verdict": "native-export-not-placement-aware",
        "required_action": "operator-rediscussion",
        "candidate_only": True, "production_documents_mutated": 0,
        "candidate": {"path": after["path"], "before_sha256": before["source_sha256"], "after_sha256": after["source_sha256"],
                      "footprint": after["components"][0]["footprint"], "body_unique_id": after_model["body_unique_id"],
                      "legacy_body_id_before": before_model.get("legacy_body_id"), "stored_transform": after_model["transform"]},
        "worker": {"sha256": worker["sha256"], "generation": worker["generation"], "process_id": worker["process_id"]},
        "measurements": measurements, "possible_rx_bounds_mm": possible_rx_bounds, "approaches": approaches,
        "unresolved": ["Euler sign", "Euler axis order", "origin folding", "planar rotation folding", "model dz sign", "standoff sign/interaction"],
        "artifacts": {name: {"sha256": _sha256(path), "bytes": path.stat().st_size} for name, path in files.items()},
        "authority": "Altium-free STEP B-Rep/assembly-placement measurement over exact native apply/export artifacts; no solver convention imported",
    }
    canonical = json.dumps(report, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode()
    report["evidence_hash"] = "sha256:" + hashlib.sha256(canonical).hexdigest()
    return report


def write_roundtrip_report(path: str | Path, report: dict[str, Any]) -> None:
    destination = Path(path); destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_text(json.dumps(report, ensure_ascii=False, sort_keys=True, indent=2) + "\n", encoding="utf-8", newline="\n")
