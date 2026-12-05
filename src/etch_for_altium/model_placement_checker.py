"""Independent, Altium-free numeric referee for model-placement plans.

This module deliberately does not share any native placement implementation.  It
reads the vendor STEP text, applies the proposed transform, and checks seating,
pad registration, and footprint centering.  Inconclusive topology is a review,
never an inferred pass.

Kept as a permanent release-gate checker (design rule) after the
M11-M13 solver was retired on 2026-09-27.  Known limits: its Y rotation sign
drifts from Altium's measured convention (the calibration's ry_p90 case), and
it is blind to THT leads and fused single-solid bodies.  It is not used by the
LLM-in-the-loop etch model loop (inspect/preview/apply).
"""

from __future__ import annotations

import hashlib
import json
import math
from pathlib import Path
from typing import Iterable

from .model_alignment import parse_step_geometry


SCHEMA = "org.etch.model-placement-numeric-assertion"
VERSION = "0.1.0"


def _canonical(value: dict) -> bytes:
    return json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode()


def _normalize_numbers(value):
    if isinstance(value, float) and value.is_integer():
        return int(value)
    if isinstance(value, list):
        return [_normalize_numbers(item) for item in value]
    if isinstance(value, dict):
        return {key: _normalize_numbers(item) for key, item in value.items()}
    return value


def _rotate(point: tuple[float, float, float], angles: list[float]) -> tuple[float, float, float]:
    x, y, z = point
    for angle, (a, b) in zip(angles, ((1, 2), (0, 2), (0, 1))):
        radians = math.radians(float(angle)); c, s = math.cos(radians), math.sin(radians)
        values = [x, y, z]
        values[a], values[b] = values[a] * c - values[b] * s, values[a] * s + values[b] * c
        x, y, z = values
    return x, y, z


def _transform(point: tuple[float, float, float], value: dict) -> tuple[float, float, float]:
    x, y, z = _rotate(point, value["model_rotation_deg"])
    planar = math.radians(float(value.get("rotation_deg", 0)))
    x, y = x * math.cos(planar) - y * math.sin(planar), x * math.sin(planar) + y * math.cos(planar)
    origin = value["origin_mm"]
    # The native board-carrier calibration proved that model_dz is geometric while the
    # ComponentBody standoff field is metadata and does not translate STEP.
    return (x + float(origin[0]), y + float(origin[1]), z + float(value.get("model_dz_mm", 0)))


def _bounds(points: Iterable[tuple[float, float, float]]) -> list[float]:
    rows = tuple(points)
    return [min(row[0] for row in rows), min(row[1] for row in rows), min(row[2] for row in rows),
            max(row[0] for row in rows), max(row[1] for row in rows), max(row[2] for row in rows)]


def _assignment(costs: list[list[float]]) -> tuple[str, list[float]]:
    """Exact subset-DP assignment for small terminal sets; larger sets review."""
    if not costs or not costs[0] or len(costs) != len(costs[0]):
        return "unavailable", []
    count = len(costs)
    if count > 18:
        return "topology-too-large-for-independent-exact-check", []
    states: dict[int, tuple[float, list[float]]] = {0: (0.0, [])}
    for row in costs:
        next_states: dict[int, tuple[float, list[float]]] = {}
        for mask, (total, distances) in states.items():
            for column, distance in enumerate(row):
                bit = 1 << column
                if mask & bit:
                    continue
                candidate = (total + distance * distance, distances + [distance])
                prior = next_states.get(mask | bit)
                if prior is None or candidate[0] < prior[0]:
                    next_states[mask | bit] = candidate
        states = next_states
    result = states[(1 << count) - 1]
    return "exact-subset-assignment", result[1]


def _number(value) -> float:
    number = float(value)
    if not math.isfinite(number):
        raise ValueError("model transform contains a non-finite value")
    return number


def _transform_vector(value: dict) -> tuple[float, ...]:
    origin = value.get("origin_mm", ())
    rotation = value.get("model_rotation_deg", ())
    if len(origin) != 2 or len(rotation) != 3:
        raise ValueError("model transform has invalid cardinality")
    return (*(_number(item) for item in origin), _number(value.get("rotation_deg", 0)),
            *(_number(item) for item in rotation), _number(value.get("model_dz_mm", 0)),
            _number(value.get("standoff_height_mm", 0)))


def _transform_error_mm(expected: dict, actual: dict) -> float:
    left, right = _transform_vector(expected), _transform_vector(actual)
    angle = lambda value: abs((value + 180) % 360 - 180)
    errors = [abs(left[0] - right[0]), abs(left[1] - right[1]), angle(left[2] - right[2]),
              angle(left[3] - right[3]), angle(left[4] - right[4]), angle(left[5] - right[5]),
              abs(left[6] - right[6]), abs(left[7] - right[7])]
    return max(errors)


def _orientation_class(plan: dict, actual: dict) -> str:
    actual_vector = _transform_vector(actual)
    best: tuple[float, str] | None = None
    for row in [plan.get("selected_class", {}), *plan.get("top_candidates", [])]:
        transform = row.get("transform")
        identity = row.get("class_id")
        if not isinstance(transform, dict) or not isinstance(identity, str):
            continue
        vector = _transform_vector(transform)
        angle = lambda value: abs((value + 180) % 360 - 180)
        error = max(angle(actual_vector[index] - vector[index]) for index in (2, 3, 4, 5))
        if best is None or error < best[0]:
            best = (error, identity)
    return best[1] if best is not None and best[0] <= 1e-6 else "operator-custom-orientation"


def check_model_placement(plan: dict, native_component: dict, step_path: str | Path,
                          *, mechanical_pad_designators: Iterable[str] = (),
                          transform_override: dict | None = None) -> dict:
    source = Path(step_path)
    raw_hash = hashlib.sha256(source.read_bytes()).hexdigest()
    if raw_hash != plan["step_identity"]["raw_sha256"]:
        raise ValueError("STEP asset does not match the plan binding")
    if native_component.get("footprint") != plan.get("footprint"):
        raise ValueError("native component does not match the plan footprint")
    model = next((item for item in native_component.get("models", [])
                  if item.get("body_unique_id") == plan.get("body_unique_id")), None)
    if model is None:
        raise ValueError("native body identity is absent from inspection")

    geometry = parse_step_geometry(source)
    transform = transform_override or plan["proposed_transform"]
    transformed = [[_transform(point, transform) for point in solid.vertices_mm] for solid in geometry.solids]
    overall = _bounds(point for solid in transformed for point in solid)
    native_pads = native_component.get("pads", [])
    forced_mechanical = set(mechanical_pad_designators)
    pads = []
    for pad in native_pads:
        hole = float(pad.get("hole_size_mm", 0)); plated = bool(pad.get("plated", True))
        designator = str(pad.get("designator", ""))
        role = "mechanical" if designator in forced_mechanical or hole > 0 and not plated else "signal"
        pads.append({"designator": designator, "center_mm": pad["center_mm"], "size_mm": pad["size_mm"],
                     "rotation_deg": pad.get("rotation_deg", 0), "hole_size_mm": hole, "plated": plated,
                     "is_surface_mount": hole <= 0, "role": role})
    pad_binding_hash = hashlib.sha256(json.dumps(_normalize_numbers(pads), ensure_ascii=False, sort_keys=True,
                                                separators=(",", ":")).encode()).hexdigest()
    signal = [pad for pad in pads if pad["role"] == "signal"]
    mechanical = [pad for pad in pads if pad["role"] == "mechanical"]
    pad_centers = [(float(pad["center_mm"][0]), float(pad["center_mm"][1])) for pad in signal]
    pad_envelope = _bounds((x, y, 0.0) for x, y in ([(float(p["center_mm"][0]), float(p["center_mm"][1])) for p in pads] or [(0.0, 0.0)]))
    model_center = ((overall[0] + overall[3]) / 2, (overall[1] + overall[4]) / 2)
    pad_center = ((pad_envelope[0] + pad_envelope[3]) / 2, (pad_envelope[1] + pad_envelope[4]) / 2)
    center_offset = math.hypot(model_center[0] - pad_center[0], model_center[1] - pad_center[1])

    terminal_centers: list[tuple[float, float]] = []
    nonterminal_penetration = 0.0
    nonterminal_pad_collisions = 0
    width, height = overall[3] - overall[0], overall[4] - overall[1]
    for solid, points in zip(geometry.solids, transformed):
        bounds = _bounds(points); low = bounds[2]
        bottom = [point for point in points if point[2] <= low + 0.04]
        name_signal = any(token in solid.name.lower() for token in ("pin", "lead", "contact", "terminal"))
        small = (bounds[3] - bounds[0]) <= max(0.8, width * 0.25) and (bounds[4] - bounds[1]) <= max(0.8, height * 0.25)
        terminal = bool(bottom and low <= 0.08 and (name_signal or small))
        if terminal:
            terminal_centers.append((sum(row[0] for row in bottom) / len(bottom), sum(row[1] for row in bottom) / len(bottom)))
        else:
            nonterminal_penetration = max(nonterminal_penetration, max(0.0, -low))
            if low <= 0.03 and bounds[5] >= -0.03:
                for pad in pads:
                    px, py = map(float, pad["center_mm"]); sx, sy = map(float, pad["size_mm"])
                    if bounds[0] < px + sx / 2 and bounds[3] > px - sx / 2 and bounds[1] < py + sy / 2 and bounds[4] > py - sy / 2:
                        nonterminal_pad_collisions += 1

    assignment_method, distances = _assignment([[math.hypot(tx - px, ty - py) for px, py in pad_centers]
                                                 for tx, ty in terminal_centers])
    rms = math.sqrt(sum(value * value for value in distances) / len(distances)) if distances else None
    pitch_values = sorted(math.hypot(ax - bx, ay - by) for index, (ax, ay) in enumerate(pad_centers)
                          for bx, by in pad_centers[index + 1:] if math.hypot(ax - bx, ay - by) > 1e-6)
    pitch = pitch_values[0] if pitch_values else None
    min_pad = min((min(float(pad["size_mm"][0]), float(pad["size_mm"][1])) for pad in signal), default=0.0)
    tolerance = min(0.25 * pitch, 0.4 * min_pad) if pitch is not None and min_pad else None
    seat_error = abs(float(overall[2]))
    reasons: list[str] = []
    if pad_binding_hash != plan["pad_set_sha256"]:
        reasons.append("PAD_SET_BINDING_MISMATCH")
    if seat_error > 0.05:
        reasons.append("SEAT_PLANE_OUTSIDE_0P05_MM")
    if nonterminal_penetration > 0.03:
        reasons.append("NONTERMINAL_BOARD_PENETRATION")
    if nonterminal_pad_collisions:
        reasons.append("NONTERMINAL_PAD_COLLISION")
    if signal and len(terminal_centers) != len(signal):
        reasons.append("TERMINAL_PAD_COUNT_MISMATCH")
    if signal and (assignment_method != "exact-subset-assignment" or rms is None or tolerance is None or rms > tolerance):
        reasons.append("EXACT_TERMINAL_ASSIGNMENT_NOT_PROVEN")
    if not signal and (not mechanical or center_offset > 0.15):
        reasons.append("MECHANICAL_CENTER_NOT_PROVEN")
    verdict = "accept" if not reasons else "review"
    result = {
        "schema": SCHEMA, "version": VERSION, "checker": "independent-step-pad-assertion-v1",
        "footprint": plan["footprint"], "body_unique_id": plan["body_unique_id"],
        "plan_hash": plan["plan_hash"], "orientation_class": plan["selected_class"]["class_id"],
        "verdict": verdict, "step_raw_sha256": raw_hash, "pad_set_sha256": plan["pad_set_sha256"],
        "observed_pad_set_sha256": pad_binding_hash,
        "measurements": {"seat_plane_z_mm": overall[2], "seat_error_mm": seat_error,
                         "model_bounds_mm": overall, "model_pad_center_offset_mm": center_offset,
                         "signal_pad_count": len(signal), "mechanical_pad_count": len(mechanical),
                         "terminal_count": len(terminal_centers), "assignment_method": assignment_method,
                         "terminal_rms_mm": rms, "terminal_tolerance_mm": tolerance,
                         "nonterminal_penetration_mm": nonterminal_penetration,
                         "nonterminal_pad_collision_count": nonterminal_pad_collisions},
        "reasons": reasons,
        "authority": "independent Python STEP-text geometry and exact small-set assignment; no OCC, Altium, native solver score, or render pixels",
    }
    result["assertion_sha256"] = hashlib.sha256(_canonical(result)).hexdigest()
    return result


def check_applied_model_placement(plan: dict, native_component: dict, step_path: str | Path,
                                  *, expected_native_sha256: str | None = None,
                                  observed_native_sha256: str | None = None,
                                  mechanical_pad_designators: Iterable[str] = (),
                                  expected_transform_key: str = "proposed_transform") -> dict:
    """Verify the pose actually read back from Altium, never the proposed pose.

    This remains independent of the .NET/OCC solver: the only native input is
    the typed inspection's actual transform and primitive set.
    """
    model = next((item for item in native_component.get("models", [])
                  if item.get("body_unique_id") == plan.get("body_unique_id")), None)
    if model is None or not isinstance(model.get("transform"), dict):
        raise ValueError("native applied transform is absent from inspection")
    actual = model["transform"]
    result = check_model_placement(plan, native_component, step_path,
                                   mechanical_pad_designators=mechanical_pad_designators,
                                   transform_override=actual)
    reasons = list(result["reasons"])
    if expected_transform_key not in {"proposed_transform", "current_transform"}:
        raise ValueError("expected_transform_key must be proposed_transform or current_transform")
    transform_error = _transform_error_mm(plan[expected_transform_key], actual)
    if transform_error > 1e-6:
        reasons.append("APPLIED_TRANSFORM_MISMATCH")
    if expected_native_sha256 is not None:
        if observed_native_sha256 is None or observed_native_sha256.lower().removeprefix("sha256:") != expected_native_sha256.lower().removeprefix("sha256:"):
            reasons.append("APPLIED_NATIVE_HASH_MISMATCH")
    result["checker"] = "independent-applied-step-pad-assertion-v1"
    result["verdict"] = "accept" if not reasons else "review"
    result["reasons"] = sorted(set(reasons))
    result["measurements"]["applied_transform_max_error"] = transform_error
    result["applied_transform"] = actual
    result["expected_transform_role"] = "solver-proposal" if expected_transform_key == "proposed_transform" else "operator-ground-truth-readback"
    result["orientation_class"] = _orientation_class(plan, actual)
    result["expected_native_sha256"] = expected_native_sha256
    result["observed_native_sha256"] = observed_native_sha256
    result["authority"] = "independent Python STEP-text geometry plus actual typed Altium transform/pads; no OCC, solver score, or render pixels"
    result.pop("assertion_sha256", None)
    result["assertion_sha256"] = hashlib.sha256(_canonical(result)).hexdigest()
    return result
