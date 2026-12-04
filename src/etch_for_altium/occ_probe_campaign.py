from __future__ import annotations

"""Altium-free verifier for the pinned OCC-family cold-process probe matrix."""

import hashlib
import json
from pathlib import Path
from typing import Any

from .model_alignment import parse_step_geometry


PROBE_FILES = {
    "wrapper": "etch-m8-occ-wrapper.json",
    "document": "etch-m8-occ-document.json",
    "shape_tool": "etch-m8-occ-shape-tool.json",
    "transformation": "etch-m8-occ-transformation.json",
    "triangulation": "etch-m8-occ-triangulation.json",
    "step_xde_bbox": "etch-m8-occ-step-xde-bbox.json",
    "non_solid": "etch-m8-occ-non-solid.json",
    "explore_transform_distance": "etch-m8-occ-explore-transform-distance.json",
    "healing_roundtrip": "etch-m8-occ-healing-roundtrip.json",
    "mesh_iterator": "etch-m8-occ-mesh-iterator.json",
}


def _sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _load(path: Path) -> dict[str, Any]:
    value = json.loads(path.read_text(encoding="utf-8-sig"))
    if not isinstance(value, dict):
        raise ValueError(f"probe artifact is not an object: {path}")
    return value


def write_occ_probe_matrix(path: str | Path, report: dict[str, Any]) -> None:
    """Write deterministic BOM-free evidence; OCC measurements legitimately contain floats."""
    destination = Path(path)
    destination.parent.mkdir(parents=True, exist_ok=True)
    text = json.dumps(report, ensure_ascii=False, sort_keys=True, indent=2) + "\n"
    temporary = destination.with_name(destination.name + ".tmp")
    temporary.write_text(text, encoding="utf-8", newline="\n")
    temporary.replace(destination)


def _zero(value: Any, label: str) -> None:
    if value != 0:
        raise ValueError(f"{label} raw status is {value!r}, expected 0")


def _verify_exploration(result: dict[str, Any], label: str) -> dict[int, dict[str, Any]]:
    rows = result.get("exploration_statuses")
    if not isinstance(rows, list) or {row.get("kind") for row in rows} != {2, 3, 4, 7}:
        raise ValueError(f"{label} does not contain the complete solid/shell/face/vertex exploration status set")
    by_kind = {int(row["kind"]): row for row in rows}
    expected = result["counts"]
    for kind, name in ((2, "solids"), (3, "shells"), (4, "faces"), (7, "vertices")):
        if by_kind[kind].get("count") != expected[name]:
            raise ValueError(f"{label} explorer count differs from {name}")
        statuses = by_kind[kind].get("statuses")
        if not isinstance(statuses, dict) or not statuses:
            raise ValueError(f"{label} explorer {kind} omitted raw status buckets")
        for operation, buckets in statuses.items():
            if not isinstance(buckets, list) or not buckets:
                raise ValueError(f"{label} explorer {kind} has no {operation} statuses")
            for bucket in buckets:
                _zero(bucket.get("status"), f"{label}.explorer[{kind}].{operation}")
    face = by_kind[4]
    if not face.get("surfaceTypes") or "face_surface_type" not in face["statuses"] or "get_plane" not in face["statuses"]:
        raise ValueError(f"{label} did not retain face classification and planar-face probe results")
    vertex = by_kind[7]
    if not vertex.get("vertexBounds") or "to_vertex" not in vertex["statuses"] or "vertex_xyz" not in vertex["statuses"]:
        raise ValueError(f"{label} did not retain vertex conversion/coordinate probe results")
    return by_kind


def verify_occ_probe_matrix(
    artifact_directory: str | Path,
    source_step: str | Path,
    *,
    deadline_ms: float = 15_000,
) -> dict[str, Any]:
    root = Path(artifact_directory)
    artifacts: dict[str, dict[str, Any]] = {}
    rows: list[dict[str, Any]] = []
    for expected_probe, filename in PROBE_FILES.items():
        path = root / filename
        payload = _load(path)
        if payload.get("schema") != "org.etch.occ-cold-probe" or payload.get("version") != "0.1.0":
            raise ValueError(f"unsupported OCC probe envelope: {path}")
        if payload.get("probe") != expected_probe:
            raise ValueError(f"probe/file mismatch: {path}: {payload.get('probe')!r}")
        if payload.get("process", {}).get("cold_process_required") is not True:
            raise ValueError(f"probe is not marked cold-process: {expected_probe}")
        elapsed = float(payload.get("elapsed_ms", deadline_ms + 1))
        if elapsed > deadline_ms:
            raise ValueError(f"probe exceeded {deadline_ms} ms deadline: {expected_probe}={elapsed}")
        artifacts[expected_probe] = payload
        rows.append({
            "probe": expected_probe,
            "process_id": payload["process"]["process_id"],
            "elapsed_ms": elapsed,
            "artifact_sha256": _sha256(path),
        })

    process_ids = [row["process_id"] for row in rows]
    if len(set(process_ids)) != len(process_ids):
        raise ValueError("every OCC probe must run in a distinct Altium process")
    fingerprints = {payload.get("build_fingerprint_hash") for payload in artifacts.values()}
    if None in fingerprints or len(fingerprints) != 1:
        raise ValueError(f"probe build fingerprints differ: {sorted(str(value) for value in fingerprints)}")
    profiles = {payload.get("healing_profile", {}).get("id") for payload in artifacts.values()}
    if profiles != {"installed-native-default"}:
        raise ValueError(f"probe healing profiles differ: {sorted(str(value) for value in profiles)}")
    module_rows = artifacts["wrapper"].get("build_fingerprint", {}).get("modules", [])
    worker_rows = [row for row in module_rows if row.get("name") == "Etch.Worker.dll"]
    if len(worker_rows) != 1 or not worker_rows[0].get("sha256"):
        raise ValueError("build fingerprint does not bind the managed worker DLL")

    for probe in ("document", "shape_tool", "transformation", "triangulation"):
        _zero(artifacts[probe]["result"].get("raw_status"), probe)
    xde = artifacts["step_xde_bbox"]["result"]
    for name in ("load_status", "document_status", "tool_status"):
        _zero(xde.get(name), f"step_xde_bbox.{name}")
    if not xde.get("labels", {}).get("names") or xde.get("labels_survive") is not True:
        raise ValueError("known AP214 fixture lost all top-level labels")
    if xde.get("colors_observable") is not False or xde.get("colors_survive") is not None:
        raise ValueError("installed ABI must not claim color survival without a color getter")
    xde_exploration = _verify_exploration(xde, "step_xde_bbox")

    geometry = parse_step_geometry(source_step)
    if artifacts["step_xde_bbox"].get("fixture", {}).get("sha256") != geometry.sha256:
        raise ValueError("native XDE probe fixture hash differs from the reference STEP")
    if artifacts["healing_roundtrip"].get("fixture", {}).get("sha256") != geometry.sha256:
        raise ValueError("native healing probe fixture hash differs from the reference STEP")
    points = [vertex for solid in geometry.solids for vertex in solid.vertices_mm]
    if not points:
        raise ValueError("reference STEP parser found no vertex-referenced geometry")
    reference = {
        "x_min": min(point[0] for point in points), "y_min": min(point[1] for point in points),
        "z_min": min(point[2] for point in points), "x_max": max(point[0] for point in points),
        "y_max": max(point[1] for point in points), "z_max": max(point[2] for point in points),
    }
    native = {key: float(xde["bounds"]["".join(part.title() if index else part for index, part in enumerate(key.split("_")))])
              for key in reference}
    vertex_native = xde_exploration[7]["vertexBounds"]
    for key, expected in reference.items():
        if abs(float(vertex_native[key]) - expected) > 1e-9:
            raise ValueError(f"native vertex exploration differs from STEP vertex reference: {key}")
    padding = {
        key: (reference[key] - native[key] if key.endswith("min") else native[key] - reference[key])
        for key in reference
    }
    if any(value < -1e-9 or value > 1e-5 for value in padding.values()):
        raise ValueError(f"native bbox padding is out of the measured safety envelope: {padding}")

    non_solid = artifacts["non_solid"]["result"]
    if non_solid.get("counts", {}).get("solids") != 0 or non_solid.get("counts", {}).get("shells", 0) <= 0:
        raise ValueError("non-solid fixture was not retained as shell topology")
    _verify_exploration(non_solid, "non_solid")
    transform = artifacts["explore_transform_distance"]["result"]
    for name in ("create_transform_status", "identity_status", "translate_status", "transform_status", "min_distance_status"):
        _zero(transform.get(name), f"explore_transform_distance.{name}")
    if abs(float(transform.get("measured_translation_x", 0)) - 10.0) > 1e-9:
        raise ValueError("native transform did not preserve the requested 10 mm translation")
    if float(transform.get("min_distance", -1)) < 0:
        raise ValueError("native minimum distance is negative")
    _verify_exploration(transform, "explore_transform_distance")
    healing = artifacts["healing_roundtrip"]["result"]
    if healing.get("deterministic") is not True or healing.get("first") != healing.get("second"):
        raise ValueError("independent native STEP loads do not produce identical healed topology")
    _verify_exploration(healing["first"], "healing_roundtrip.first")
    _verify_exploration(healing["second"], "healing_roundtrip.second")
    if artifacts["mesh_iterator"]["result"].get("mesh_part_count", 0) <= 0:
        raise ValueError("native mesh iterator returned no mesh parts")

    report = {
        "schema": "org.etch.occ-cold-probe-matrix",
        "version": "1.0.0",
        "status": "passed",
        "backend_verdict": "viable-with-caveats",
        "build_fingerprint_hash": next(iter(fingerprints)),
        "worker_sha256": worker_rows[0]["sha256"],
        "healing_profile": "installed-native-default",
        "deadline_ms": deadline_ms,
        "probes": rows,
        "source_step": {
            "sha256": geometry.sha256,
            "solid_count": len(geometry.solids),
            "vertex_record_count": len(points),
            "reference_bounds_mm": reference,
        },
        "native_bounds_mm": native,
        "bbox_padding_mm": padding,
        "topology": xde["counts"],
        "face_surface_types": xde_exploration[4]["surfaceTypes"],
        "vertex_bounds_mm": vertex_native,
        "non_solid_topology": non_solid["counts"],
        "transform": {
            "translation_x_mm": transform["measured_translation_x"],
            "minimum_distance_mm": transform["min_distance"],
        },
        "mesh_part_count": artifacts["mesh_iterator"]["result"]["mesh_part_count"],
        "labels": xde["labels"]["names"],
        "color": {
            "observable": False,
            "survival": None,
            "caveat": xde["color_caveat"],
        },
        "healing": {
            "deterministic": True,
            "source_sha256": healing["source_sha256"],
            "rejected_route": healing["rejected_route"],
        },
        "authority": "Altium-free structural verifier over hash-bound native cold-process artifacts",
    }
    report["evidence_hash"] = "sha256:" + hashlib.sha256(
        json.dumps(report, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8")
    ).hexdigest()
    return report
