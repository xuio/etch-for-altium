from __future__ import annotations

"""Independent M-A2 board-carrier pose-semantics calibration.

Altium creates the carrier; this module only reads the resulting STEP and
IPC-2581 files.  It deliberately derives the transform convention from
AXIS2_PLACEMENT_3D records instead of importing the solver's convention.
"""

from collections import Counter
import hashlib
import json
import math
from pathlib import Path
import re
from typing import Any, Iterable
import xml.etree.ElementTree as ET
from pathlib import PureWindowsPath

from .model_alignment import parse_step_geometry
from .model_transform_roundtrip import _bounds, _round_point, _sha256, _statements, _vector


SCHEMA = "org.etch.model-transform-pose-calibration"
VERSION = "1.0.0"
NATIVE_ANGLE_TOLERANCE_DEGREES = 0.00002


def build_calibration_requests(
    matrix_path: str | Path,
    native_root: str,
    library_path: str,
    library_sha256: str,
    board_path: str,
    board_sha256: str,
    outjob_path: str,
    outjob_sha256: str,
) -> dict[str, dict[str, Any]]:
    matrix = json.loads(Path(matrix_path).read_text(encoding="utf-8-sig"))
    fixture = matrix.get("fixture") or {}; root = PureWindowsPath(native_root)
    rows: dict[str, dict[str, Any]] = {}
    expected_source = {"origin_internal": [0, 0], "origin_mm": [0, 0], "rotation_deg": 0,
                       "model_rotation_deg": [90, 0, 0], "model_dz_internal": 0, "model_dz_mm": 0,
                       "standoff_height_internal": -354331, "standoff_height_mm": -0.90000074}
    for case in matrix.get("cases") or []:
        case_root = root / "cases" / case["id"]
        request = {"path": library_path, "expected_sha256": library_sha256,
                   "component": fixture["footprint"], "body_unique_id": fixture["body_unique_id"],
                   "expected_current_transform": expected_source, "desired_transform": case["transform"],
                   "component_placement": case["component_placement"], "board_path": board_path,
                   "board_expected_sha256": board_sha256, "outjob_path": outjob_path,
                   "outjob_expected_sha256": outjob_sha256, "output_path": str(case_root / "candidate.step"),
                   "artifact_path": str(case_root / "probe.json")}
        if case.get("capture_ipc2581"):
            request["ipc2581_output_directory"] = str(case_root / "ipc2581")
        rows[case["id"]] = request
    if len(rows) != 18:
        raise ValueError("calibration request builder requires the exact 18-case matrix")
    return rows


def write_calibration_requests(path: str | Path, requests: dict[str, dict[str, Any]]) -> None:
    destination = Path(path); destination.mkdir(parents=True, exist_ok=True)
    for case_id, request in requests.items():
        (destination / f"{case_id}.json").write_text(json.dumps(request, sort_keys=True, indent=2) + "\n", encoding="utf-8", newline="\n")


def _entities(path: Path) -> dict[int, tuple[str, str, list[int]]]:
    result: dict[int, tuple[str, str, list[int]]] = {}
    for statement in _statements(path.read_text(encoding="utf-8", errors="ignore")):
        match = re.match(r"#(\d+)\s*=\s*([A-Z0-9_]+)\s*\((.*)\)\s*$", statement, re.S | re.I)
        if match:
            args = match.group(3)
            result[int(match.group(1))] = (match.group(2).upper(), args, [int(value) for value in re.findall(r"#(\d+)", args)])
    return result


def _product_placement(path: Path, product_name: str = "U1") -> dict[str, Any]:
    entities = _entities(path)
    products = [identity for identity, (kind, args, _refs) in entities.items()
                if kind == "PRODUCT" and re.match(rf"\s*'{re.escape(product_name)}'\s*,", args, re.I)]
    if len(products) != 1:
        raise ValueError(f"STEP carrier has {len(products)} {product_name!r} products; expected one")
    product = products[0]

    def one(kind: str, reference: int) -> int:
        values = [identity for identity, (candidate, _args, refs) in entities.items()
                  if candidate == kind and reference in refs]
        if len(values) != 1:
            raise ValueError(f"STEP {kind} chain from #{reference} has {len(values)} matches")
        return values[0]

    formation = one("PRODUCT_DEFINITION_FORMATION", product)
    definition = one("PRODUCT_DEFINITION", formation)
    shape = one("PRODUCT_DEFINITION_SHAPE", definition)
    shape_definition = one("SHAPE_DEFINITION_REPRESENTATION", shape)
    representation_refs = entities[shape_definition][2]
    representations = [reference for reference in representation_refs if entities.get(reference, ("", "", []))[0] == "SHAPE_REPRESENTATION"]
    if len(representations) != 1:
        raise ValueError(f"STEP product representation chain has {len(representations)} matches")
    axes = [reference for reference in entities[representations[0]][2]
            if entities.get(reference, ("", "", []))[0] == "AXIS2_PLACEMENT_3D"]
    if len(axes) < 2:
        raise ValueError("STEP component representation has no distinct placement axis")
    identity = axes[-1]
    _kind, _args, refs = entities[identity]
    if len(refs) < 3:
        raise ValueError("STEP component placement is incomplete")
    origin = _vector(entities[refs[0]][1]); z_axis = _vector(entities[refs[1]][1]); x_axis = _vector(entities[refs[2]][1])
    y_axis = (z_axis[1] * x_axis[2] - z_axis[2] * x_axis[1],
              z_axis[2] * x_axis[0] - z_axis[0] * x_axis[2],
              z_axis[0] * x_axis[1] - z_axis[1] * x_axis[0])
    return {"entity": identity, "origin_mm": _round_point(origin), "x_axis": _round_point(x_axis),
            "y_axis": _round_point(y_axis), "z_axis": _round_point(z_axis)}


def _matrix(placement: dict[str, Any]) -> list[list[float]]:
    return [[placement[axis][row] for axis in ("x_axis", "y_axis", "z_axis")] for row in range(3)]


def _multiply(left: list[list[float]], right: list[list[float]]) -> list[list[float]]:
    return [[sum(left[row][k] * right[k][column] for k in range(3)) for column in range(3)] for row in range(3)]


def _matrix_residual(left: list[list[float]], right: list[list[float]]) -> float:
    return max(abs(left[row][column] - right[row][column]) for row in range(3) for column in range(3))


def _determinant(matrix: list[list[float]]) -> float:
    return (matrix[0][0] * (matrix[1][1] * matrix[2][2] - matrix[1][2] * matrix[2][1])
            - matrix[0][1] * (matrix[1][0] * matrix[2][2] - matrix[1][2] * matrix[2][0])
            + matrix[0][2] * (matrix[1][0] * matrix[2][1] - matrix[1][1] * matrix[2][0]))


def _transform(point: tuple[float, float, float], placement: dict[str, Any]) -> tuple[float, float, float]:
    matrix = _matrix(placement); origin = placement["origin_mm"]
    return tuple(origin[row] + sum(matrix[row][column] * point[column] for column in range(3))
                 for row in range(3))  # type: ignore[return-value]


def _source_leads(source: Any) -> list[tuple[float, float, float]]:
    values = []
    for solid in source.solids:
        box = _bounds(solid.vertices_mm); dx, dy, dz = box[3] - box[0], box[4] - box[1], box[5] - box[2]
        if dx <= 0.4 and dy <= 1.0 and dz <= 0.4 and box[2] >= -0.2 and box[5] <= 0.4:
            count = len(solid.vertices_mm)
            values.append(tuple(sum(point[axis] for point in solid.vertices_mm) / count for axis in range(3)))
    return values


def _component_records(path: Path) -> list[dict[str, Any]]:
    root = ET.parse(path).getroot(); anchors = []
    for element in root.iter():
        if element.tag.split("}")[-1].lower() != "component":
            continue
        direct = str(element.attrib.get("refDes", element.attrib.get("refdes", ""))).upper() == "U1"
        nested = any(
            child.tag.split("}")[-1].lower() == "refdes"
            and (child.text or "").strip().upper() == "U1"
            for child in element.iter()
        )
        if direct or nested:
            anchors.append(element)
    if len(anchors) != 1:
        raise ValueError(f"IPC-2581 carrier has {len(anchors)} U1 component records; expected one")
    unique = []
    for anchor in anchors:
        for element in anchor.iter():
            if element not in unique:
                unique.append(element)
    return sorted(({"tag": element.tag.split("}")[-1], "attributes": dict(sorted(element.attrib.items())),
                    "text": (element.text or "").strip()} for element in unique),
                  key=lambda value: json.dumps(value, sort_keys=True))


def _canonical(value: Any) -> str:
    return json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":"))


def _ipc_component_semantics(records: list[dict[str, Any]]) -> dict[str, Any]:
    by_tag = {record["tag"]: record for record in records}
    component = by_tag.get("Component", {}).get("attributes", {})
    return {
        "placement": {
            "layerRef": component.get("layerRef"),
            "xform": by_tag.get("Xform", {}).get("attributes", {}),
            "location": by_tag.get("Location", {}).get("attributes", {}),
        },
        "model_envelope": {
            "height": component.get("height"),
            "standoff": component.get("standoff"),
        },
    }


def _transform_equivalent(actual: dict[str, Any], expected: dict[str, Any]) -> bool:
    if actual.get("origin_internal") != expected.get("origin_internal"):
        return False
    for key in ("model_dz_internal", "standoff_height_internal"):
        if actual.get(key) != expected.get(key):
            return False
    if abs(float(actual.get("rotation_deg", 0)) - float(expected.get("rotation_deg", 0))) > NATIVE_ANGLE_TOLERANCE_DEGREES:
        return False
    for key in ("model_dz_mm", "standoff_height_mm"):
        if abs(float(actual.get(key, 0)) - float(expected.get(key, 0))) > 0.000000001:
            return False
    for key in ("origin_mm",):
        left, right = actual.get(key, []), expected.get(key, [])
        if len(left) != len(right) or any(abs(float(a) - float(b)) > 0.000000001 for a, b in zip(left, right)):
            return False
    left, right = actual.get("model_rotation_deg", []), expected.get("model_rotation_deg", [])
    if len(left) != len(right) or any(abs(float(a) - float(b)) > NATIVE_ANGLE_TOLERANCE_DEGREES for a, b in zip(left, right)):
        return False
    return True


def _runtime_binding(path: Path) -> dict[str, Any]:
    value = json.loads(path.read_text(encoding="utf-8-sig"))
    if value.get("schema") != "org.etch.model-transform-calibration-runtime" or value.get("version") != "1.0.0":
        raise ValueError("unsupported calibration runtime binding schema")
    required_hashes = ("active_executable_sha256", "worker_sha256", "export_step_module_sha256",
                       "native_generator_module_set_sha256")
    for key in required_hashes:
        if not re.fullmatch(r"[0-9a-f]{64}", str(value.get(key, ""))):
            raise ValueError(f"calibration runtime binding has no exact {key}")
    healing = value.get("healing_profile")
    if not isinstance(healing, dict) or healing.get("id") != "installed-native-default" or healing.get("explicit_api_settings") != []:
        raise ValueError("calibration runtime binding has no exact installed-native-default healing profile")
    return value


def verify_pose_calibration(
    evidence_root: str | Path,
    matrix_path: str | Path,
    source_step: str | Path,
    runtime_binding: str | Path,
) -> dict[str, Any]:
    root = Path(evidence_root); matrix_file = Path(matrix_path); source_path = Path(source_step); runtime_path = Path(runtime_binding)
    runtime = _runtime_binding(runtime_path)
    matrix_spec = json.loads(matrix_file.read_text(encoding="utf-8-sig"))
    if matrix_spec.get("schema") != "org.etch.model-transform-calibration-matrix" or matrix_spec.get("version") != "1.0.0":
        raise ValueError("unsupported calibration matrix schema")
    cases = matrix_spec.get("cases")
    if not isinstance(cases, list) or len(cases) != 18 or len({case.get("id") for case in cases}) != 18:
        raise ValueError("calibration requires the exact 18-case matrix")
    source = parse_step_geometry(source_path); source_signatures = Counter(tuple(sorted(set(solid.vertices_mm))) for solid in source.solids)
    source_points = [point for solid in source.solids for point in solid.vertices_mm]; local_leads = _source_leads(source)
    if len(local_leads) != 24:
        raise ValueError(f"calibration fixture has {len(local_leads)} leads; expected 24")
    rows = []
    native_hashes = set(); board_hashes = set(); outjob_hashes = set(); library_hashes = set()
    for case in cases:
        case_id = case["id"]; case_root = root / case_id
        artifact_path = case_root / "probe.json"; step_path = case_root / "candidate.step"
        if not artifact_path.is_file() or not step_path.is_file():
            raise ValueError(f"calibration case {case_id} is incomplete")
        native = json.loads(artifact_path.read_text(encoding="utf-8-sig"))
        if native.get("status") != "exported" or native.get("scratch_board_restored") is not True or native.get("scratch_outjob_preserved") is not True:
            raise ValueError(f"calibration case {case_id} did not restore its candidates")
        if native.get("output_sha256") != _sha256(step_path):
            raise ValueError(f"calibration case {case_id} STEP hash is stale")
        requested = native.get("requested_transform", native.get("staged_transform", native.get("stored_transform")))
        staged = native.get("staged_transform", native.get("stored_transform"))
        if requested != case["transform"] or native.get("component_placement", {}).get("rotation_deg") != case["component_placement"]["rotation_deg"] or native.get("component_placement", {}).get("bottom_side") != case["component_placement"]["bottom_side"]:
            raise ValueError(f"calibration case {case_id} native readback is not the declared fixture")
        if case_id == "planar_p37":
            expected_fold = {**case["transform"], "rotation_deg": 0, "model_rotation_deg": [0, 0, 37]}
            if not _transform_equivalent(staged, expected_fold) or native.get("transform_normalization", {}).get("code") != "PLANAR_ROTATION_FOLDED_TO_MODEL_RZ":
                raise ValueError("calibration planar case did not expose the exact native field fold")
        elif not _transform_equivalent(staged, case["transform"]):
            raise ValueError(f"calibration case {case_id} changed transform fields unexpectedly")
        if case["component_placement"]["bottom_side"]:
            placement_readback = native.get("live_native_readback", {}).get("component_placement", {})
            if placement_readback.get("layer") != 32 or placement_readback.get("bottom_side") is not False or native.get("component_side_normalization", {}).get("code") != "BOTTOM_LAYER_WITH_FALSE_FLIPPED_FLAG":
                raise ValueError(f"calibration case {case_id} did not retain the characterized native Bottom Layer state")
        board = parse_step_geometry(step_path); board_signatures = Counter(tuple(sorted(set(solid.vertices_mm))) for solid in board.solids)
        if any(board_signatures[signature] < count for signature, count in source_signatures.items()):
            raise ValueError(f"calibration case {case_id} does not contain the exact source B-Rep")
        placement = _product_placement(step_path)
        transformed = [_transform(point, placement) for point in source_points]
        leads = sorted(_round_point(_transform(point, placement)) for point in local_leads)
        bounds = [round(value, 9) for value in _bounds(transformed)]
        ipc = None
        if case.get("capture_ipc2581"):
            candidates = sorted(case_root.rglob("*.cvg"))
            if len(candidates) != 1:
                raise ValueError(f"calibration case {case_id} has {len(candidates)} IPC-2581 carriers")
            ipc = {"path": candidates[0].name, "sha256": _sha256(candidates[0]), "bytes": candidates[0].stat().st_size,
                   "component_records": _component_records(candidates[0])}
            if not ipc["component_records"]:
                raise ValueError(f"calibration case {case_id} IPC-2581 carrier has no U1 component records")
        native_hashes.add(_sha256(artifact_path)); board_hashes.add(native["scratch_board_input_sha256"])
        outjob_hashes.add(native["scratch_outjob_sha256"]); library_hashes.add(native["source_library_sha256"])
        rows.append({"id": case_id, "layer": case["layer"], "declared_transform": case["transform"], "native_staged_transform": staged,
                     "declared_component_placement": case["component_placement"], "measured_placement": placement,
                     "measured_matrix": [[round(value, 9) for value in row] for row in _matrix(placement)],
                     "model_bounds_mm": bounds, "seat_plane_min_z_mm": bounds[2], "seat_plane_max_z_mm": bounds[5],
                     "lead_centroid_count": len(leads), "lead_centroids_mm": leads,
                     "step_sha256": _sha256(step_path), "native_artifact_sha256": _sha256(artifact_path), "ipc2581": ipc})
    if len(board_hashes) != 1 or len(outjob_hashes) != 1 or len(library_hashes) != 1:
        raise ValueError("calibration cases are not bound to one board/OutJob/library fixture")
    by_id = {row["id"]: row for row in rows}
    identity_matrix = by_id["identity_all"]["measured_matrix"]
    model_rx = by_id["rx_p90"]["measured_matrix"]; component_r = by_id["comp_r90_only"]["measured_matrix"]
    composed = by_id["compose_rx90_comp_r90"]["measured_matrix"]
    component_carried = _matrix_residual(component_r, identity_matrix) > 0.000001
    component_residuals = {"component_omitted": max(_matrix_residual(component_r, identity_matrix), _matrix_residual(composed, model_rx))}
    component_order = "not-observable-board-step-omits-component-planar-rotation"
    if component_carried:
        component_residuals = {"component_then_model": _matrix_residual(composed, _multiply(component_r, model_rx)),
                               "model_then_component": _matrix_residual(composed, _multiply(model_rx, component_r))}
        component_order = min(component_residuals, key=component_residuals.get)
    model_ry = by_id["ry_p90"]["measured_matrix"]
    bottom = by_id["bottom_only"]["measured_matrix"]; bottom_composed = by_id["compose_ry90_bottom"]["measured_matrix"]
    if abs(_determinant(bottom) - 1.0) > 0.000001 or bottom[2][2] > -0.999999:
        raise ValueError("calibration bottom-side carrier is not a measured 3D side flip")
    bottom_residuals = {"bottom_then_model": _matrix_residual(bottom_composed, _multiply(bottom, model_ry)),
                        "model_then_bottom": _matrix_residual(bottom_composed, _multiply(model_ry, bottom))}
    bottom_order = min(bottom_residuals, key=bottom_residuals.get)
    if component_residuals[component_order if component_carried else "component_omitted"] > 0.000001 or bottom_residuals[bottom_order] > 0.000001:
        raise ValueError("calibration composition order is not explained by either measured matrix order")
    if abs(bottom_residuals["bottom_then_model"] - bottom_residuals["model_then_bottom"]) <= 0.000001:
        raise ValueError("calibration bottom composition case does not discriminate matrix order")
    ipc_records = {case_id: by_id[case_id]["ipc2581"]["component_records"] for case_id in ("identity_all", "rx_p90", "comp_r90_only", "compose_rx90_comp_r90", "bottom_only")}
    ipc_semantics = {case_id: _ipc_component_semantics(records) for case_id, records in ipc_records.items()}
    ipc_model_body = ipc_semantics["identity_all"]["placement"] != ipc_semantics["rx_p90"]["placement"]
    ipc_model_envelope = ipc_semantics["identity_all"]["model_envelope"] != ipc_semantics["rx_p90"]["model_envelope"]
    ipc_component = ipc_semantics["identity_all"]["placement"] != ipc_semantics["comp_r90_only"]["placement"]
    if not ipc_component:
        raise ValueError("IPC-2581 carrier did not expose the known component rotation")
    if ipc_semantics["identity_all"]["placement"] == ipc_semantics["bottom_only"]["placement"]:
        raise ValueError("IPC-2581 carrier did not expose the known component side")
    report: dict[str, Any] = {
        "schema": SCHEMA, "version": VERSION, "status": "passed", "milestone": "M-A2", "candidate_only": True,
        "production_documents_mutated": 0, "matrix": {"path": str(matrix_file), "sha256": _sha256(matrix_file), "case_count": len(rows)},
        "runtime_binding": {"path": str(runtime_path), "sha256": _sha256(runtime_path), **runtime},
        "fixture": {"source_step": str(source_path), "source_step_sha256": _sha256(source_path), "solid_count": len(source.solids),
                    "lead_centroid_count": len(local_leads), "library_sha256": next(iter(library_hashes)),
                    "scratch_board_sha256": next(iter(board_hashes)), "scratch_outjob_sha256": next(iter(outjob_hashes))},
        "cases": rows,
        "derived_convention": {
            "euler_cases": {case_id: by_id[case_id]["measured_placement"] for case_id in ("rx_p90", "rx_n90", "ry_p90", "ry_n90", "rz_p90", "rz_n90")},
            "planar_p37": by_id["planar_p37"]["measured_placement"],
            "origin_cases": {case_id: by_id[case_id]["measured_placement"] for case_id in ("origin_x_p1", "origin_y_p1")},
            "dz_cases": {case_id: by_id[case_id]["measured_placement"] for case_id in ("dz_p1", "dz_n1")},
            "standoff_cases": {case_id: by_id[case_id]["measured_placement"] for case_id in ("standoff_p1", "standoff_n1")},
            "component_rotation_carried_by_board_step": component_carried,
            "component_composition_order": component_order, "component_composition_residuals": component_residuals,
            "bottom_composition_order": bottom_order, "bottom_composition_residuals": bottom_residuals,
            "bottom_only": by_id["bottom_only"]["measured_placement"]},
        "ipc2581_characterization": {"component_placement_carried": ipc_component, "model_body_transform_carried": ipc_model_body,
                                     "model_body_envelope_carried": ipc_model_envelope,
                                     "counts_as_second_carrier_for": "component-placement" if ipc_component else "neither",
                                     "component_semantics": ipc_semantics, "component_records": ipc_records,
                                     "policy": "calibration-only structural inspection; production SI/PI carriers remain opaque capture-and-hash artifacts"},
        "invalidation": "re-run the complete matrix when the active Altium executable, worker, native ExportSTEP/IPC2581 generator module set, healing profile, matrix fixture, PcbLib, PcbDoc, OutJob, or source STEP hash changes; no time-based expiry",
        "authority": "Altium-free exact source-B-Rep subset checks, product-bound STEP AXIS2_PLACEMENT_3D matrices, 24 transformed lead centroids and seat extents per case; component order derived by matrix residual; IPC-2581 conclusion derived from U1-native component records",
    }
    canonical = _canonical(report).encode()
    report["evidence_hash"] = "sha256:" + hashlib.sha256(canonical).hexdigest()
    return report


def write_pose_calibration(path: str | Path, report: dict[str, Any]) -> None:
    destination = Path(path); destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_text(json.dumps(report, ensure_ascii=False, sort_keys=True, indent=2) + "\n", encoding="utf-8", newline="\n")
