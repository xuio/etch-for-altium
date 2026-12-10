"""Deterministic full-corpus footprint quality gates for canonical IR."""

from __future__ import annotations

import csv
import json
import math
import re
from decimal import Decimal
from pathlib import Path
from typing import Any, Iterable

from .library_state import content_hash
from .managed_library import DEFAULT_LAYER_MAP


_PRIMITIVE_IDENTITY_FIELDS = {"unique_id", "primitive_id", "index"}
def _layout(profile=None) -> dict:
    """The library source layout of the drawing profile (gates.library_source_layout)."""
    from . import drawing_profile
    return (profile or drawing_profile.active()).get("gates.library_source_layout")


def _review_data(source_root: Path, layout: dict) -> dict:
    """Per-library footprint review data (renames, polarity targets, reviewed pad overlaps ...), an optional
    JSON file named by the layout. A library without one gets no special cases."""
    relative = layout.get("footprint_review_data")
    data = json.loads((source_root/relative).read_text(encoding="utf-8-sig")) if relative else {}
    return {"release_name_by_source_name": dict(data.get("release_name_by_source_name", {})),
            "polarity_targets": set(data.get("polarity_targets", [])),
            "polarity_minimum_primitives": dict(data.get("polarity_minimum_primitives", {})),
            "pad_field_long_axis_x": set(data.get("pad_field_long_axis_x", [])),
            "allowed_pad_overlaps": {(name, frozenset(map(str, pads))) for name, pads in data.get("allowed_pad_overlaps", [])},
            "exposed_pad_names": set(data.get("exposed_pad_names", []))}


def exact_duplicate_primitive_groups(primitives: list[dict]) -> list[dict]:
    """Return exact semantic duplicate groups, ignoring provider object identity."""
    groups: dict[str, list[int]] = {}
    normalized: dict[str, dict] = {}
    for index, primitive in enumerate(primitives):
        value = {key: item for key, item in primitive.items()
                 if key not in _PRIMITIVE_IDENTITY_FIELDS}
        digest = content_hash(value)
        groups.setdefault(digest, []).append(index)
        normalized[digest] = value
    return [{
        "primitive_hash": digest,
        "indices": indices,
        "count": len(indices),
        "kind": normalized[digest].get("kind"),
        "layer": normalized[digest].get("layer"),
    } for digest, indices in sorted(groups.items()) if len(indices) > 1]


IU_PER_MM = Decimal("393700.7874015748031496062992")


def _active():
    from . import drawing_profile
    return drawing_profile.active()


def _profile_mm(dotted: str, profile=None) -> int:
    from . import drawing_profile
    return int(IU_PER_MM * Decimal(str((profile or drawing_profile.active()).get(dotted))))


def mm_to_iu(value: object) -> int:
    return int((Decimal(str(value)) * IU_PER_MM).to_integral_value())


def _effective_pad_size(pad: dict) -> tuple[int, int]:
    rotation = Decimal(str(pad.get("rotation_deg", "0"))) % 180
    if abs(rotation - 90) < Decimal("0.001"):
        return int(pad["y_size_internal"]), int(pad["x_size_internal"])
    return int(pad["x_size_internal"]), int(pad["y_size_internal"])


def bounds(item: dict) -> tuple[int, int, int, int] | None:
    kind = item.get("kind")
    if kind == "pad":
        width, height = _effective_pad_size(item)
        x, y = int(item["x_internal"]), int(item["y_internal"])
        return x-width//2, y-height//2, x+width//2, y+height//2
    if kind == "track":
        half = int(item.get("width_internal", 0)) // 2
        return (min(item["x1_internal"], item["x2_internal"])-half,
                min(item["y1_internal"], item["y2_internal"])-half,
                max(item["x1_internal"], item["x2_internal"])+half,
                max(item["y1_internal"], item["y2_internal"])+half)
    if kind == "fill":
        length, width = int(item.get("length_internal", 0)), int(item.get("width_internal", 0))
        rotation = Decimal(str(item.get("rotation_deg", "0"))) % 180
        sx, sy = ((width, length) if abs(rotation-90) < Decimal("0.001") else (length, width))
        x, y = int(item["location_x_internal"]), int(item["location_y_internal"])
        return x-sx//2, y-sy//2, x+sx//2, y+sy//2
    if kind == "arc":
        radius = int(item.get("radius_internal", 0)) + int(item.get("width_internal", 0))//2
        x, y = int(item.get("center_x_internal", 0)), int(item.get("center_y_internal", 0))
        return x-radius, y-radius, x+radius, y+radius
    return None


def union(items: Iterable[tuple[int, int, int, int]]) -> tuple[int, int, int, int] | None:
    items = list(items)
    if not items:
        return None
    return min(x[0] for x in items), min(x[1] for x in items), max(x[2] for x in items), max(x[3] for x in items)


def contains(outer: tuple[int, int, int, int], inner: tuple[int, int, int, int], margin: int = 0) -> bool:
    return (outer[0] <= inner[0]-margin and outer[1] <= inner[1]-margin
            and outer[2] >= inner[2]+margin and outer[3] >= inner[3]+margin)


def box_gap(a: tuple[int, int, int, int], b: tuple[int, int, int, int]) -> tuple[int, int]:
    return max(a[0]-b[2], b[0]-a[2], 0), max(a[1]-b[3], b[1]-a[3], 0)


def _point_pad_distance_internal(pad: dict, x: float, y: float) -> float:
    """Exact planar distance from a point to the supported native pad shape.

    The native IR exposes only rectangles, rounded rectangles, circles and
    ovals in the released corpus.  Work in Altium internal units throughout so
    the release gate has no unit-rounding ambiguity.
    """
    cx, cy = float(pad["x_internal"]), float(pad["y_internal"])
    angle = math.radians(float(pad.get("rotation_deg", 0)))
    cosine, sine = math.cos(angle), math.sin(angle)
    dx, dy = x-cx, y-cy
    local_x = cosine*dx + sine*dy
    local_y = -sine*dx + cosine*dy
    half_x = float(pad["x_size_internal"])/2
    half_y = float(pad["y_size_internal"])/2
    shape = str(pad.get("shape", "rectangular")).lower()
    if shape == "rounded":
        radius = min(half_x, half_y)
        if abs(half_x-half_y) <= 2:
            return max(math.hypot(local_x, local_y)-radius, 0.0)
        if half_x > half_y:
            local_x = math.copysign(max(abs(local_x)-(half_x-radius), 0.0), local_x)
        else:
            local_y = math.copysign(max(abs(local_y)-(half_y-radius), 0.0), local_y)
        return max(math.hypot(local_x, local_y)-radius, 0.0)
    if shape == "roundedrectangular":
        radius = min(float(pad.get("corner_radius_internal", 0) or 0), half_x, half_y)
        qx = abs(local_x)-(half_x-radius)
        qy = abs(local_y)-(half_y-radius)
        signed = (math.hypot(max(qx, 0.0), max(qy, 0.0))
                  + min(max(qx, qy), 0.0)-radius)
        return max(signed, 0.0)
    return math.hypot(max(abs(local_x)-half_x, 0.0),
                      max(abs(local_y)-half_y, 0.0))


def _segment_pad_distance_internal(pad: dict, start: tuple[float, float],
                                   end: tuple[float, float]) -> float:
    """Minimum distance from a line segment to a convex pad."""
    x1, y1 = start; x2, y2 = end
    low, high = 0.0, 1.0
    # Distance to a convex set along a segment is convex.  Fixed-iteration
    # ternary search is deterministic and converges far below one native unit.
    for _ in range(72):
        left = (2*low+high)/3
        right = (low+2*high)/3
        left_distance = _point_pad_distance_internal(
            pad, x1+(x2-x1)*left, y1+(y2-y1)*left)
        right_distance = _point_pad_distance_internal(
            pad, x1+(x2-x1)*right, y1+(y2-y1)*right)
        if left_distance <= right_distance:
            high = right
        else:
            low = left
    position = (low+high)/2
    return _point_pad_distance_internal(
        pad, x1+(x2-x1)*position, y1+(y2-y1)*position)


def silk_pad_clearance_internal(silk: dict, pad: dict) -> float | None:
    """Return edge-to-edge copper clearance for one overlay primitive/pad.

    Full-circle arcs whose stroke closes the centre are treated as filled
    disks, matching Altium's pin-1-dot encoding.  Other arcs are sampled at a
    maximum half-degree step; the resulting chord error is below one micron
    even for a 25 mm radius and is guarded by the serializer tolerance in the
    caller.
    """
    kind = silk.get("kind")
    if kind == "track":
        centerline = _segment_pad_distance_internal(
            pad,
            (float(silk["x1_internal"]), float(silk["y1_internal"])),
            (float(silk["x2_internal"]), float(silk["y2_internal"])),
        )
        return centerline-float(silk.get("width_internal", 0) or 0)/2
    if kind == "arc":
        cx = float(silk.get("center_x_internal", 0))
        cy = float(silk.get("center_y_internal", 0))
        radius = float(silk.get("radius_internal", 0) or 0)
        width = float(silk.get("width_internal", 0) or 0)
        start = float(silk.get("start_deg", 0) or 0)
        end = float(silk.get("end_deg", 360) or 360)
        span = (end-start) % 360 or 360
        if span == 360 and width >= 2*radius-2:
            return _point_pad_distance_internal(pad, cx, cy)-(radius+width/2)
        steps = max(24, math.ceil(span/0.5))
        centerline = min(
            _point_pad_distance_internal(
                pad, cx+radius*math.cos(math.radians(start+span*index/steps)),
                cy+radius*math.sin(math.radians(start+span*index/steps)))
            for index in range(steps+1)
        )
        return centerline-width/2
    if kind == "fill":
        # The released corpus has only axis-aligned solid polarity bars.  Their
        # rectangle bounds are the copper-relevant shape, not a centreline.
        silk_box, pad_box = bounds(silk), bounds(pad)
        if silk_box is None or pad_box is None:
            return None
        dx, dy = box_gap(silk_box, pad_box)
        return math.hypot(dx, dy)
    return None


def intersects(a: tuple[int, int, int, int], b: tuple[int, int, int, int]) -> bool:
    return a[0] < b[2] and b[0] < a[2] and a[1] < b[3] and b[1] < a[3]


def pad_has_paste_source(
        pad: dict,
        pad_box: tuple[int, int, int, int],
        paste_primitives: list[tuple[dict, tuple[int, int, int, int]]]) -> bool:
    """Return whether an SMT pad produces paste implicitly or explicitly."""
    if pad.get("paste_mask_enabled", False):
        return True
    wanted = "TopPaste" if pad.get("layer") == "TopLayer" else "BottomPaste"
    return any(item.get("layer") == wanted and intersects(pad_box, aperture)
               for item, aperture in paste_primitives)


def pads_overlap(left: dict, right: dict) -> bool:
    """Shape-aware copper overlap; avoids circular-pad bbox false positives."""
    left_box, right_box = bounds(left), bounds(right)
    if left_box is None or right_box is None or not intersects(left_box, right_box):
        return False
    circular = {"rounded", "circle"}
    if left.get("shape") in circular and right.get("shape") in circular:
        lw, lh = _effective_pad_size(left); rw, rh = _effective_pad_size(right)
        if lw == lh and rw == rh:
            dx = int(left["x_internal"])-int(right["x_internal"])
            dy = int(left["y_internal"])-int(right["y_internal"])
            return dx*dx+dy*dy < ((lw+rw)//2)**2
    return True


def pads_share_copper_layer(left: dict, right: dict) -> bool:
    """Paste/mask pad objects are apertures, not copper short candidates."""
    copper = {"TopLayer", "BottomLayer", "MultiLayer"}
    left_layer, right_layer = left.get("layer"), right.get("layer")
    return (left_layer in copper and right_layer in copper
            and (left_layer == right_layer or "MultiLayer" in {left_layer, right_layer}))


def _released_footprints(source_root: Path, layout: dict | None = None) -> set[str]:
    layout = layout or _layout()
    with (source_root/layout["footprint_registry"]).open(encoding="utf-8-sig", newline="") as handle:
        return {row["output_name"].strip() for row in csv.DictReader(handle)
                if row.get("status", "").strip().upper() == "APPROVED"}


def _generator_max_heights(source_root: Path, layout: dict | None = None) -> dict[str, str]:
    layout = layout or _layout()
    result: dict[str, str] = {}
    for path in sorted(source_root.glob(layout["footprint_values_glob"])):
        with path.open(encoding="utf-8-sig", newline="") as handle:
            for row in csv.DictReader(handle):
                if row.get("column") == "Amax" and row.get("value", "").strip():
                    result[row["footprint_name"].strip()] = row["value"].strip()
    return result


def _required_b2_clearance_mm(voltage: Decimal, declaration: dict) -> Decimal:
    for row in declaration["table_6_1"]:
        if voltage <= Decimal(str(row["maximum_voltage_v"])):
            return Decimal(str(row["minimum_clearance_mm"]))
    return (Decimal("2.50") + (voltage-Decimal("500"))
            * Decimal(str(declaration["above_500_increment_mm_per_v"])))


def _paste_apertures(primitives: list[dict], pad_box: tuple[int, int, int, int]) -> list[dict]:
    # Independently rounded half-extents can differ by one internal unit at an
    # exact EP boundary.  Two IU is ~5 nm and only absorbs serializer rounding;
    # it is not a manufacturing tolerance.
    tolerance = 2
    tolerant_pad_box = (pad_box[0]-tolerance, pad_box[1]-tolerance,
                        pad_box[2]+tolerance, pad_box[3]+tolerance)
    result = []
    for item in primitives:
        if item.get("layer") not in {"TopPaste", "BottomPaste"}:
            continue
        aperture_box = bounds(item)
        if aperture_box is not None and contains(tolerant_pad_box, aperture_box):
            result.append(item)
    return result


def _area_internal(item: dict) -> Decimal:
    box = bounds(item)
    if box is None:
        return Decimal(0)
    return Decimal(max(0, box[2]-box[0])) * Decimal(max(0, box[3]-box[1]))


def _density_census(source_root: Path, resources: set[str], layout: dict | None = None) -> dict:
    layout = layout or _layout()
    declared: dict[str, str] = {}
    for path in sorted(source_root.glob(layout["footprint_values_glob"])):
        with path.open(encoding="utf-8-sig", newline="") as handle:
            for row in csv.DictReader(handle):
                if row.get("column") == "DensityLevel" and row.get("value", "").strip():
                    declared[row["footprint_name"].strip()] = row["value"].strip()
    reuse: dict[str, str] = {}
    with (source_root/layout["footprint_registry"]).open(
            encoding="utf-8-sig", newline="") as handle:
        for row in csv.DictReader(handle):
            if row.get("output_name", "").strip() in resources:
                reuse[row["output_name"].strip()] = row.get("reuse_policy", "").strip() or "undeclared"
    density_counts: dict[str, int] = {}
    reuse_counts: dict[str, int] = {}
    for name in resources:
        density = declared.get(name, "not-applicable-or-undeclared")
        density_counts[density] = density_counts.get(density, 0)+1
        source_class = reuse.get(name, "missing-registry-row")
        reuse_counts[source_class] = reuse_counts.get(source_class, 0)+1
    return {"status": "report-only", "declared_density_counts": dict(sorted(density_counts.items())),
            "reuse_policy_counts": dict(sorted(reuse_counts.items())),
            "declared_density_resources": len(set(declared) & resources)}


def validate_native_model_pose(render_directory: Path, policy_path: Path,
                               center_tolerance_mm: Decimal = Decimal("0.05"),
                               released_pcblib: Path | None = None,
                               z_tolerance_mm: Decimal = Decimal("0.01"),
                               rotation_tolerance_deg: Decimal = Decimal("0.001")) -> dict:
    """Gate E16 against Altium's post-transform body and assembly bounds."""
    policy = json.loads(policy_path.read_text(encoding="utf-8-sig"))
    findings: list[dict] = []
    results: dict[str, dict] = {}
    import hashlib
    released_sha256 = (None if released_pcblib is None else
                       hashlib.sha256(released_pcblib.read_bytes()).hexdigest())

    rendered_models: set[str] = set()
    for path in sorted(render_directory.glob("*--2d.native-ir.json")):
        document = json.loads(path.read_text(encoding="utf-8-sig"))
        if any(item.get("specific", {}).get("kind") == "component-body"
               for item in document.get("primitives", [])):
            rendered_models.add(path.name.removesuffix("--2d.native-ir.json"))
    declared_models = {row.get("release_name", name)
                       for name, row in policy["entries"].items()}
    if rendered_models != declared_models:
        findings.append({"check": "native_model_pose_coverage",
                         "missing_policy_entries": sorted(rendered_models-declared_models),
                         "stale_policy_entries": sorted(declared_models-rendered_models)})

    def angle_delta(actual: Any, expected: Any) -> Decimal:
        delta = (Decimal(str(actual))-Decimal(str(expected))) % Decimal(360)
        return min(delta, Decimal(360)-delta)

    def native_union(primitives: list[dict]) -> tuple[Decimal, Decimal, Decimal, Decimal] | None:
        boxes = [item.get("common", {}).get("paint_bounds_mm") for item in primitives]
        boxes = [box for box in boxes if isinstance(box, dict)]
        if not boxes:
            return None
        return (min(Decimal(str(box["x1"])) for box in boxes),
                min(Decimal(str(box["y1"])) for box in boxes),
                max(Decimal(str(box["x2"])) for box in boxes),
                max(Decimal(str(box["y2"])) for box in boxes))

    for source_name, declaration in sorted(policy["entries"].items()):
        name = declaration.get("release_name", source_name)
        ir_path = render_directory/f"{name}--2d.native-ir.json"
        required_views = [render_directory/f"{name}--{view}.png"
                          for view in ("2d", "top", "bottom", "front", "right", "isometric")]
        if not ir_path.is_file() or any(not path.is_file() for path in required_views):
            missing = [str(path) for path in [ir_path, *required_views] if not path.is_file()]
            findings.append({"footprint": name, "check": "native_model_pose_evidence",
                             "reason": "required native render evidence absent", "missing": missing})
            continue
        document = json.loads(ir_path.read_text(encoding="utf-8-sig"))
        primitives = document.get("primitives", [])
        bodies = [item for item in primitives
                  if item.get("specific", {}).get("kind") == "component-body"]
        assembly = [item for item in primitives
                    if item.get("specific", {}).get("kind") != "component-body"
                    and str(item.get("common", {}).get("layer_name", "")).endswith(
                        ("Mechanical9", "Mechanical13"))]
        declared_reference_layer = declaration.get("center_reference_layer")
        if declared_reference_layer:
            assembly = [item for item in primitives
                        if item.get("specific", {}).get("kind") != "component-body"
                        and str(item.get("common", {}).get("layer_name", "")).endswith(
                            str(declared_reference_layer))]
        body_bounds, assembly_bounds = native_union(bodies), native_union(assembly)
        if len(bodies) != 1 or body_bounds is None or assembly_bounds is None:
            findings.append({"footprint": name, "check": "native_model_pose_evidence",
                             "reason": "exactly one native body and a governed assembly envelope are required",
                             "body_count": len(bodies), "assembly_primitive_count": len(assembly)})
            continue
        body_center = ((body_bounds[0]+body_bounds[2])/2, (body_bounds[1]+body_bounds[3])/2)
        assembly_center = ((assembly_bounds[0]+assembly_bounds[2])/2,
                           (assembly_bounds[1]+assembly_bounds[3])/2)
        delta = (body_center[0]-assembly_center[0], body_center[1]-assembly_center[1])
        specific = bodies[0].get("specific", {})
        actual_rotation = specific.get("model_rotation_deg")
        actual_planar = specific.get("model_planar_rotation_deg")
        actual_dz = specific.get("model_dz_mm")
        actual_standoff = specific.get("standoff_height_mm")
        expected_rotation = declaration.get("model_rotation_deg")
        expected_planar = declaration.get("model_planar_rotation_deg")
        expected_dz = declaration.get("model_dz_mm")
        expected_standoff = declaration.get("standoff_height_mm")
        def canonical_number(value: Any) -> Any:
            # Native measurement fields arrive as binary floating-point values.
            # Preserve their exact decimal readback without placing non-integral
            # JSON numbers on a canonical hash surface.
            if isinstance(value, float):
                return str(value)
            if isinstance(value, list):
                return [canonical_number(item) for item in value]
            return value

        result = {"status": declaration["status"], "source_name": source_name,
                  "source_sha256": document.get("source_sha256"),
                  "released_pcblib_sha256": released_sha256,
                  "body_bounds_mm": [str(value) for value in body_bounds],
                  "assembly_bounds_mm": [str(value) for value in assembly_bounds],
                  "center_reference_layer": (declared_reference_layer
                                             or "Mechanical9|Mechanical13"),
                  "center_delta_mm": [str(value) for value in delta],
                  "z_seat": {"model_dz_mm": canonical_number(actual_dz),
                             "standoff_height_mm": canonical_number(actual_standoff),
                             "expected_model_dz_mm": expected_dz,
                             "expected_standoff_height_mm": expected_standoff},
                  "rotation": {"model_rotation_deg": canonical_number(actual_rotation),
                               "model_planar_rotation_deg": canonical_number(actual_planar),
                               "expected_model_rotation_deg": expected_rotation,
                               "expected_model_planar_rotation_deg": expected_planar},
                  "render_count": len(required_views)}
        results[name] = result
        # A policy label may explain provenance, but it must never exempt a
        # body from the same measurable pose contract.
        if any(abs(value) > center_tolerance_mm for value in delta):
            findings.append({"footprint": name, "check": "native_model_pose_center",
                             "maximum_center_delta_mm": str(center_tolerance_mm),
                             "observed_center_delta_mm": result["center_delta_mm"]})
        if released_sha256 is not None and document.get("source_sha256") != released_sha256:
            findings.append({"footprint": name, "check": "native_model_pose_source_hash",
                             "expected_sha256": released_sha256,
                             "observed_sha256": document.get("source_sha256")})
        if (expected_dz is None or expected_standoff is None or actual_dz is None
                or actual_standoff is None
                or abs(Decimal(str(actual_dz))-Decimal(str(expected_dz))) > z_tolerance_mm
                or abs(Decimal(str(actual_standoff))-Decimal(str(expected_standoff))) > z_tolerance_mm):
            findings.append({"footprint": name, "check": "native_model_pose_z_seat",
                             "observed": result["z_seat"], "tolerance_mm": str(z_tolerance_mm)})
        rotation_valid = (isinstance(actual_rotation, list) and len(actual_rotation) == 3
                          and isinstance(expected_rotation, list) and len(expected_rotation) == 3
                          and actual_planar is not None and expected_planar is not None
                          and all(angle_delta(a, e) <= rotation_tolerance_deg
                                  for a, e in zip(actual_rotation, expected_rotation))
                          and angle_delta(actual_planar, expected_planar) <= rotation_tolerance_deg)
        if not rotation_valid:
            findings.append({"footprint": name, "check": "native_model_pose_rotation",
                             "observed": result["rotation"],
                             "tolerance_deg": str(rotation_tolerance_deg)})

    report = {"schema": "org.etch.native-model-pose-gate", "version": "1.0.0",
              "status": "passed" if not findings else "failed",
              "policy_sha256": "sha256:"+hashlib.sha256(policy_path.read_bytes()).hexdigest(),
              "center_tolerance_mm": str(center_tolerance_mm),
              "z_tolerance_mm": str(z_tolerance_mm),
              "rotation_tolerance_deg": str(rotation_tolerance_deg),
              "released_pcblib_sha256": released_sha256,
              "footprints": len(results), "results": results, "findings": findings,
              "authority": "Altium native PcbLib RenderToDC companion IR post-transform paint bounds"}
    report["content_hash"] = content_hash(report)
    return report


def designator_text_findings(name: str, primitives: list[dict], profile=None) -> list[dict]:
    """footprint.designator: the number of ``.Designator`` strings the profile allows (etch-default: none; the
    component designator comes from the board), their height, stroke and rotation when a house profile names
    them; no literal reference or value text (docs/DRAWING-PROFILE.md)."""
    from . import drawing_profile
    p = profile or drawing_profile.active()
    rule = p.get("footprint.designator")
    texts = [item for item in primitives if item.get("kind") == "text"]
    special = [item for item in texts if item.get("is_designator") or str(item.get("text", "")).strip() == rule["text"]]
    out = []
    if len(special) != int(rule["count"]):
        reason = (f"{len(special)} {rule['text']} string(s); the footprint carries none (the board places the designator)"
                  if int(rule["count"]) == 0 else f"{len(special)} {rule['text']} strings, expected {rule['count']}")
        out.append({"footprint": name, "check": "footprint_designator", "reason": reason})
    mil = 10_000
    for item in special if int(rule["count"]) else []:
        height = int(item.get("size_internal") or item.get("height_internal") or 0)
        stroke = int(item.get("width_internal") or 0)
        rotation = float(str(item.get("rotation_deg", "0")) or 0)
        if "height_mil" in rule and height and height != int(rule["height_mil"]) * mil:
            out.append({"footprint": name, "check": "footprint_designator", "reason": f"height {height / mil:g} mil, expected {rule['height_mil']}"})
        if "stroke_mil" in rule and stroke and stroke != int(rule["stroke_mil"]) * mil:
            out.append({"footprint": name, "check": "footprint_designator", "reason": f"stroke {stroke / mil:g} mil, expected {rule['stroke_mil']}"})
        if "rotation_degrees" in rule and rotation % 360 != float(rule["rotation_degrees"]):
            out.append({"footprint": name, "check": "footprint_designator", "reason": f"rotation {rotation:g}, expected {rule['rotation_degrees']}"})
    if p.get("footprint.literal_reference_or_value_text_forbidden", False):
        for item in texts:
            value = str(item.get("text", "")).strip()
            if item in special or not value: continue
            if value.startswith(".") or re.fullmatch(r"[A-Z]{1,3}\d+|[A-Z]{1,3}\?", value):
                out.append({"footprint": name, "check": "footprint_literal_text", "reason": f"text {value!r} on {item.get('layer')}"})
    return out


def _layer_key(layer: object) -> str:
    """Layer names compared without spaces or case (``Mechanical 15`` == ``Mechanical15``)."""
    return str(layer or "").replace(" ", "").lower()


def _copper_pads(primitives: list[dict]) -> list[dict]:
    return [item for item in primitives if item.get("kind") == "pad"
            and _layer_key(item.get("layer")) in {"toplayer", "bottomlayer", "multilayer"}]


def _pad_area(pad: dict) -> int:
    box = bounds(pad)
    return 0 if box is None else (box[2] - box[0]) * (box[3] - box[1])


def courtyard_findings(name: str, primitives: list[dict], profile=None, courtyard_layer: str | None = None) -> list[dict]:
    """footprint.courtyard_line_width_mm and footprint.courtyard_margin_mm on the courtyard layer
    (``footprint.layers.courtyard``): every courtyard track or arc has the profile line width, and the courtyard
    encloses the copper lands by the margin."""
    from . import drawing_profile
    p = profile or drawing_profile.active()
    layers = {_layer_key(courtyard_layer)} if courtyard_layer else {_layer_key(x) for x in p.get("footprint.layers.courtyard")}
    width = _profile_mm("footprint.courtyard_line_width_mm", p)
    margin = _profile_mm("footprint.courtyard_margin_mm", p)
    lines = [item for item in primitives if _layer_key(item.get("layer")) in layers and item.get("kind") in {"track", "arc"}]
    out = []
    odd = sorted({int(item.get("width_internal", 0) or 0) for item in lines} - {width})
    if odd:
        out.append({"footprint": name, "check": "courtyard_line_width",
                    "expected_mm": str(p.get("footprint.courtyard_line_width_mm")),
                    "observed_mm": [str(Decimal(value) / IU_PER_MM) for value in odd]})
    outer = union(box for item in primitives if _layer_key(item.get("layer")) in layers and (box := bounds(item)))
    lands = union(box for pad in _copper_pads(primitives) if (box := bounds(pad)))
    if lands is not None and (outer is None or not contains(outer, lands, margin - 2)):  # 2 IU: serializer rounding
        out.append({"footprint": name, "check": "courtyard_margin",
                    "required_margin_mm": str(p.get("footprint.courtyard_margin_mm")),
                    "reason": "no courtyard" if outer is None else "the courtyard does not enclose the lands by the margin"})
    return out


def is_exposed_pad(pad: dict, pads: list[dict], profile=None) -> bool:
    """An exposed (thermal) pad: a named exposed-pad designator, or a land at least the profile's area ratio larger
    than the median land of the footprint (footprint.mask_and_paste)."""
    from . import drawing_profile
    rule = (profile or drawing_profile.active()).get("footprint.mask_and_paste")
    if str(pad.get("designator", "")).upper() in {str(x).upper() for x in rule["exposed_pad_designators"]}:
        return True
    areas = sorted(_pad_area(item) for item in pads)
    if len(areas) < 3: return False
    median = areas[len(areas) // 2]
    return median > 0 and _pad_area(pad) >= int(rule["exposed_pad_min_area_ratio"]) * median


def mask_paste_findings(name: str, primitives: list[dict], profile=None, *, declared_mask_overrides: bool = False) -> list[dict]:
    """footprint.mask_and_paste: solder mask and paste come from the board rules; the only per-pad override is a
    paste reduction (negative expansion or paste switched off for split apertures) on an exposed pad.
    ``declared_mask_overrides`` exempts a footprint whose mask override a library policy names."""
    from . import drawing_profile
    p = profile or drawing_profile.active()
    rule = p.get("footprint.mask_and_paste")
    pads = _copper_pads(primitives)
    out = []
    for pad in pads:
        designator = str(pad.get("designator"))
        if rule["solder_mask"] == "from_board_rules" and not declared_mask_overrides \
                and pad.get("solder_mask_expansion_mode", "rule") not in ("rule", None):
            out.append({"footprint": name, "check": "per_pad_solder_mask", "pad": designator,
                        "reason": f"solder mask {pad.get('solder_mask_expansion_mode')} on the pad; it comes from the board rules"})
        if rule["paste"] != "from_board_rules" or int(pad.get("hole_size_internal", 0) or 0) > 0:
            continue
        manual = pad.get("paste_mask_expansion_mode", "rule") not in ("rule", None)
        disabled = pad.get("paste_mask_enabled", True) is False
        if not (manual or disabled): continue
        reduction = disabled or int(pad.get("paste_mask_expansion_internal", 0) or 0) < 0
        if not (reduction and is_exposed_pad(pad, pads, p)):
            out.append({"footprint": name, "check": "per_pad_paste", "pad": designator,
                        "reason": "paste override on a pad that is not an exposed pad, or not a reduction; paste comes "
                                  "from the board rules"})
    return out


def pin1_marker_findings(name: str, primitives: list[dict], profile=None) -> list[dict]:
    """footprint.pin1_marker: etch-default accepts any pin-1 mark (dot, chamfer, line, number) and does not judge
    its form; a house profile may require a filled top-overlay dot on every footprint with more pads than
    ``applies_above_pad_count``."""
    from . import drawing_profile
    rule = (profile or drawing_profile.active()).get("footprint.pin1_marker")
    if not rule.get("filled_overlay_dot_required"): return []
    numbered = {str(pad.get("designator")) for pad in _copper_pads(primitives)} - {"", "0", "NP"}
    if len(numbered) <= int(rule["applies_above_pad_count"]): return []
    dots = [item for item in primitives if _layer_key(item.get("layer")) == "topoverlay" and item.get("kind") == "arc"
            and int(item.get("radius_internal", 0) or 0) <= int(item.get("width_internal", 0) or 0) * 1.01]
    if dots: return []
    return [{"footprint": name, "check": "pin1_marker", "reason": "no filled top-overlay pin-1 dot (the profile requires one)"}]


def pad_shape_findings(name: str, primitives: list[dict], profile=None) -> list[dict]:
    """footprint.pad_shape: rounded lands on IC lead families and QFN/DFN signal pins, rectangular elsewhere and on the exposed pad."""
    from .pad_convention import pad_shape_findings as findings
    return findings(name, primitives, profile)


def extrusion_findings(name: str, primitives: list[dict], profile=None) -> list[dict]:
    """model3d.simple_extrusion_policy: a component body without an embedded model is a simple extrusion."""
    from . import drawing_profile
    p = profile or drawing_profile.active()
    if p.get("model3d.simple_extrusion_policy") != "prohibited_in_release": return []
    bodies = [item for item in primitives if item.get("kind") == "component-body"]
    return [{"footprint": name, "check": "no_simple_extruded_3d_bodies", "reason": "component body is a simple extrusion"}
            for item in bodies if not item.get("embedded")]



_COPPER_LAYERS = {"toplayer", "bottomlayer", "multilayer"}
_NET_TIE_TEXT = re.compile(r"net[\s_-]*tie", re.IGNORECASE)


def _copper_box(item: dict) -> tuple[int, int, int, int] | None:
    if item.get("kind") == "region":
        points = [point for point in item.get("main_contour") or [] if isinstance(point, (list, tuple)) and len(point) == 2]
        try:
            xs, ys = [int(point[0]) for point in points], [int(point[1]) for point in points]
        except (TypeError, ValueError):
            return None
        return (min(xs), min(ys), max(xs), max(ys)) if xs else None
    return bounds(item)


def _copper_touch(left: dict, right: dict) -> bool:
    """Two copper primitives of one footprint touch (pads by shape, a track against a pad by its centre line and
    width, anything else by its bounding box)."""
    layers = {_layer_key(left.get("layer")), _layer_key(right.get("layer"))}
    if not layers <= _COPPER_LAYERS or (len(layers) == 2 and "multilayer" not in layers):
        return False
    if left.get("kind") == "pad" and right.get("kind") == "pad":
        return pads_overlap(left, right)
    pad, other = (left, right) if left.get("kind") == "pad" else (right, left) if right.get("kind") == "pad" else (None, None)
    if pad is not None and other.get("kind") == "track":
        start = (float(other["x1_internal"]), float(other["y1_internal"]))
        end = (float(other["x2_internal"]), float(other["y2_internal"]))
        return _segment_pad_distance_internal(pad, start, end) <= int(other.get("width_internal", 0)) / 2
    a, b = _copper_box(left), _copper_box(right)
    return a is not None and b is not None and box_gap(a, b) == (0, 0)


def joined_pad_groups(primitives: list[dict]) -> list[list[str]]:
    """Pad designators that copper inside the footprint joins together, one sorted list per group of two or more
    different designators (a net-tie pattern). Pads that share a designator are one pin and do not count."""
    copper = [item for item in primitives if _layer_key(item.get("layer")) in _COPPER_LAYERS
              and item.get("kind") in {"pad", "track", "arc", "fill", "region"} and not item.get("keepout")]
    parent = list(range(len(copper)))

    def find(index: int) -> int:
        while parent[index] != index:
            parent[index] = parent[parent[index]]
            index = parent[index]
        return index
    for i in range(len(copper)):
        for j in range(i + 1, len(copper)):
            if find(i) != find(j) and _copper_touch(copper[i], copper[j]):
                parent[find(i)] = find(j)
    groups: dict[int, set[str]] = {}
    for index, item in enumerate(copper):
        if item.get("kind") == "pad" and str(item.get("designator") or "") not in ("", "0"):
            groups.setdefault(find(index), set()).add(str(item["designator"]))
    return sorted(sorted(group) for group in groups.values() if len(group) > 1)


def net_tie_findings(name: str, spec: dict, description: str = "") -> list[dict]:
    """footprint.net_tie: copper that joins pads of different designators makes the footprint a net tie, and
    Altium accepts that joint (no short-circuit violation) only when the footprint's component type is Net Tie;
    a footprint typed Net Tie must join its pads; a footprint named or described as a net tie must be typed so."""
    from .library_form import NET_TIE_KINDS
    kind = str(spec.get("component_kind") or "standard")
    primitives = spec.get("primitives") or []
    groups = joined_pad_groups(primitives)
    pins = {str(pad.get("designator")) for pad in _copper_pads(primitives)} - {"", "0"}
    named = bool(_NET_TIE_TEXT.search(f"{name} {description or spec.get('description') or ''}"))
    out = []
    if groups and kind not in NET_TIE_KINDS:
        # Every pin joined (a pure tie) or a net-tie name: an error. A partial joint (a tab joined to the pin of the
        # same net, SOT-223 style) is legal on a board, so it is only a warning.
        pure = len(groups) == 1 and set(groups[0]) == pins
        out.append({"footprint": name, "check": "net_tie_component_kind", "severity": "error" if pure or named else "warning",
                    "reason": f"copper joins pads {' / '.join('+'.join(group) for group in groups)} but the component type is "
                              f"{kind}; set component_kind net_tie (or net_tie_bom) or Altium's DRC reports the joint as a short circuit"})
    elif kind in NET_TIE_KINDS and not groups:
        out.append({"footprint": name, "check": "net_tie_joint", "severity": "error",
                    "reason": f"component type {kind} but no copper joins two pads of different designators"})
    elif not groups and kind not in NET_TIE_KINDS and named:
        out.append({"footprint": name, "check": "net_tie_component_kind", "severity": "error",
                    "reason": f"named or described as a net tie but the component type is {kind} and no copper joins its pads"})
    return out


def lint_footprint_bundle(bundle: dict, profile=None) -> dict:
    """The drawing-profile footprint rules on every footprint of a PcbLib bundle (short or full form): designator
    string, courtyard line width and margin, mask and paste from the rules, pin-1 marker, no simple extrusions,
    net-tie component type, pad shape. The same report shape as :func:`etch_for_altium.symbol_lint.lint_bundle`."""
    from . import drawing_profile
    from .library_form import expand
    p = profile or drawing_profile.active()
    findings: list[dict] = []
    count = 0
    for resource in expand(bundle).get("resources", []):
        if resource.get("kind") != "footprint": continue
        count += 1
        name, primitives = resource["name"], resource.get("spec", {}).get("primitives", [])
        for found in (designator_text_findings(name, primitives, p) + courtyard_findings(name, primitives, p)
                      + mask_paste_findings(name, primitives, p) + pin1_marker_findings(name, primitives, p)
                      + extrusion_findings(name, primitives, p) + net_tie_findings(name, resource.get("spec", {}))
                      + pad_shape_findings(name, primitives, p)):
            findings.append({"footprint": name, "rule": found["check"], "severity": found.get("severity", "error"),
                             "message": found.get("reason") or json.dumps({k: v for k, v in found.items()
                                                                          if k not in ("footprint", "check")})})
    errors = [f for f in findings if f["severity"] == "error"]
    return {"status": "clean" if not errors else "violations", "footprints": count, "errors": len(errors),
            "warnings": len(findings) - len(errors), "findings": findings, "profile": p.identity()}


def format_footprint_findings(report: dict) -> list[str]:
    lines = [f"{f['footprint']}: {f['rule']} {f['message']}" for f in report["findings"]]
    profile = report.get("profile") or {}
    used = f" [drawing profile {profile['name']} {profile['hash'][:12]}]" if profile else ""
    lines.append(f"{report['footprints']} footprint(s), {report['errors']} error(s), {report['warnings']} warning(s){used}")
    return lines

def validate(bundle: dict, source_root: Path, profile=None) -> dict:
    layout = _layout(profile)
    review = _review_data(source_root, layout)
    courtyard_margin = _profile_mm("footprint.courtyard_margin_mm", profile)
    release_names = review["release_name_by_source_name"]
    source_names = {value: key for key, value in release_names.items()}
    # A "native-layer-identities" profile has no role entries: primitives keep their native Altium
    # layer names, so roles resolve through the default map (explicit roles still win). Every other
    # profile must name its roles itself (fail closed: a missing role raises KeyError).
    layer_profile = bundle["layer_profile"]
    layer_roles = ({**DEFAULT_LAYER_MAP, **layer_profile["roles"]} if layer_profile.get("id") == "native-layer-identities"
                   else layer_profile["roles"])
    courtyard_layer = layer_roles["courtyard.top"]
    assembly_layers = {layer_roles["assembly.top"], "Mechanical9", "Mechanical13"}
    resources = {resource["name"]: resource for resource in bundle.get("resources", [])}
    expected = {release_names.get(name, name) for name in _released_footprints(source_root, layout)}
    policy_resources = dict(resources)
    for source_name, release_name in release_names.items():
        if release_name in resources:
            policy_resources[source_name] = resources[release_name]
    findings: list[dict] = []
    footprint_summaries: dict[str, dict[str, int | bool]] = {}
    check_counts = {name: 0 for name in (
        "coverage", "courtyard_encloses_land_and_body", "paste_split_not_defeated",
        "silk_off_copper", "polarity_orientation_mark", "pad_field_orientation",
        "model_height_matches_declared", "different_designator_overlap", "model_standoff",
    )}

    if set(resources) != expected:
        findings.append({"check": "coverage", "missing": sorted(expected-set(resources)),
                         "unexpected": sorted(set(resources)-expected)})
    check_counts["coverage"] = len(resources)

    vendor = json.loads((source_root/layout["vendor_footprint_declarations"]).read_text(encoding="utf-8-sig"))
    debt_document = json.loads(
        (source_root/layout["footprint_model_debt"]).read_text(encoding="utf-8-sig"))
    model_debt = {name for names in debt_document["items"].values() for name in names}
    resolved_models = set(debt_document.get("resolved_required", []))
    native_generator_bodies = set(debt_document.get("native_generator_bodies", []))
    generator_max_heights = _generator_max_heights(source_root, layout)
    manufacturing = json.loads(
        (source_root/layout["manufacturing_policy"]).read_text(encoding="utf-8-sig"))
    stencil = json.loads(
        (source_root/layout["stencil_policy"]).read_text(encoding="utf-8-sig"))
    polarity_targets = review["polarity_targets"]
    allowed_overlap = review["allowed_pad_overlaps"]
    check_counts.update({name: 0 for name in (
        "minimum_printable_silkscreen", "explicit_nsmd", "manual_zero_solder_mask",
        "thermal_via_strategy", "paste_coverage_ratio", "ipc2221_b2_clearance",
        "exact_duplicate_primitive", "silk_clearance", "paste_source",
    )})
    silk_policy = manufacturing["silkscreen"]
    silk_layers = set(silk_policy["layers"])
    minimum_silk_width = mm_to_iu(silk_policy["minimum_line_width_mm"])
    minimum_silk_text = mm_to_iu(silk_policy["minimum_text_height_mm"])
    default_silk_clearance = (mm_to_iu(silk_policy["copper_clearance_mm"]) if "copper_clearance_mm" in silk_policy
                              else _profile_mm("footprint.silkscreen.pad_clearance_mm", profile))
    silk_clearance_exceptions = silk_policy.get("clearance_exceptions", {})
    for exception_name, declaration in silk_clearance_exceptions.items():
        missing = [field for field in ("minimum_clearance_mm", "reason", "citation",
                                        "operator_ruling", "approved_by", "approved_date")
                   if not declaration.get(field)]
        if missing:
            findings.append({"footprint": exception_name, "check": "silk_clearance_policy",
                             "reason": "per-resource exception is incomplete",
                             "missing_fields": missing})
    zero_mask_exceptions = set(
        manufacturing["solder_mask"]["manual_zero_expansion_exceptions"])
    nsmd_classes = [(row, re.compile(row["name_regex"]))
                    for row in manufacturing["solder_mask"]["explicit_nsmd_classes"]]

    for name, resource in sorted(resources.items()):
        source_name = source_names.get(name, name)
        primitives = resource["spec"].get("primitives", [])
        check_counts["exact_duplicate_primitive"] += len(primitives)
        for duplicate in exact_duplicate_primitive_groups(primitives):
            findings.append({"footprint": name, "check": "exact_duplicate_primitive",
                             **duplicate})
        pads = [item for item in primitives if item.get("kind") == "pad"]
        bodies = [item for item in primitives if item.get("kind") == "component-body"]
        texts = [item for item in primitives if item.get("kind") == "text"]
        pad_bounds = [(item, bounds(item)) for item in pads]
        pad_bounds = [(item, box) for item, box in pad_bounds if box is not None]
        assembly = [box for item in primitives if item.get("layer") in assembly_layers
                    and item.get("kind") != "component-body" and (box := bounds(item))]
        courtyard = [box for item in primitives if item.get("layer") == courtyard_layer
                     and (box := bounds(item))]
        target = union([box for _, box in pad_bounds] + assembly)
        outer = union(courtyard)
        footprint_summaries[name] = {
            "pads": len(pads),
            "smt_pads": sum(
                int(item.get("hole_size_internal", 0)) <= 0
                and item.get("layer") in {"TopLayer", "BottomLayer"}
                for item in pads
            ),
            "through_hole_pads": sum(int(item.get("hole_size_internal", 0)) > 0 for item in pads),
            "assembly": bool(assembly),
            "courtyard": bool(courtyard),
            "top_overlay_primitives": sum(item.get("layer") == "TopOverlay" for item in primitives),
            "component_bodies": len(bodies),
            "designator_texts": sum(bool(item.get("is_designator")) for item in texts),
            "embedded_models": sum(bool(item.get("embedded")) for item in bodies),
            "extruded_models": sum(not bool(item.get("embedded")) for item in bodies),
        }

        check_counts["footprint_designator"] = check_counts.get("footprint_designator", 0) + 1
        findings.extend(designator_text_findings(name, primitives, profile))
        check_counts["no_simple_extruded_3d_bodies"] = check_counts.get("no_simple_extruded_3d_bodies", 0) + 1
        findings.extend(extrusion_findings(name, primitives, profile))

        for item in primitives:
            if item.get("layer") not in silk_layers:
                continue
            if item.get("kind") in {"track", "arc"}:
                check_counts["minimum_printable_silkscreen"] += 1
                if int(item.get("width_internal", 0) or 0) < minimum_silk_width:
                    findings.append({"footprint": name,
                                     "check": "minimum_printable_silkscreen",
                                     "kind": item.get("kind"),
                                     "minimum_line_width_mm": str(silk_policy["minimum_line_width_mm"]),
                                     "observed_width_internal": item.get("width_internal")})
            elif item.get("kind") == "text":
                check_counts["minimum_printable_silkscreen"] += 1
                # Native IPC text carries a TTF height (or stroke-font size),
                # not the legacy synthetic text_height_internal field. A
                # zero fallback falsely rejects otherwise printable native
                # generator notes such as FCG484's Top Overlay annotation.
                observed = int((item.get("ttf_text_height_internal")
                                if item.get("use_ttf") else item.get("size_internal"))
                               or item.get("text_height_internal")
                               or item.get("height_internal") or 0)
                if observed < minimum_silk_text:
                    findings.append({"footprint": name,
                                     "check": "minimum_printable_silkscreen",
                                     "kind": "text",
                                     "minimum_text_height_mm": str(silk_policy["minimum_text_height_mm"]),
                                     "observed_height_internal": observed})

        matched_nsmd = [row for row, expression in nsmd_classes if expression.search(name)]
        for pad in pads:
            is_smt = (int(pad.get("hole_size_internal", 0) or 0) <= 0
                      and pad.get("layer") in {"TopLayer", "BottomLayer"})
            if not is_smt:
                continue
            mode = pad.get("solder_mask_expansion_mode")
            expansion = int(pad.get("solder_mask_expansion_internal", 0) or 0)
            if matched_nsmd:
                declaration = matched_nsmd[0]
                expected_expansion = mm_to_iu(declaration["radial_expansion_mm"])
                check_counts["explicit_nsmd"] += 1
                if mode != "manual" or expansion != expected_expansion:
                    findings.append({"footprint": name, "check": "explicit_nsmd",
                                     "pad": str(pad.get("designator")),
                                     "expected_expansion_mm": str(declaration["radial_expansion_mm"]),
                                     "observed_mode": mode, "observed_expansion_internal": expansion})
            if mode == "manual" and expansion == 0:
                check_counts["manual_zero_solder_mask"] += 1
                if source_name not in zero_mask_exceptions:
                    findings.append({"footprint": name, "check": "manual_zero_solder_mask",
                                     "pad": str(pad.get("designator")),
                                     "reason": "zero expansion lacks a named policy declaration"})
        check_counts["courtyard_encloses_land_and_body"] += 1
        if name not in {"TP-1MM-TOP", "TP-1MM-BOTTOM"} and (
            target is None or outer is None or not contains(outer, target, courtyard_margin)
        ):
            findings.append({"footprint": name, "check": "courtyard_encloses_land_and_body",
                             "required_margin_mm": str((profile or _active()).get("footprint.courtyard_margin_mm"))})
        check_counts["courtyard_line_width"] = check_counts.get("courtyard_line_width", 0) + 1
        findings.extend(item for item in courtyard_findings(name, primitives, profile, courtyard_layer)
                        if item["check"] == "courtyard_line_width")
        check_counts["mask_and_paste_from_rules"] = check_counts.get("mask_and_paste_from_rules", 0) + 1
        findings.extend(mask_paste_findings(name, primitives, profile, declared_mask_overrides=bool(matched_nsmd)
                                            or source_name in zero_mask_exceptions))
        check_counts["pin1_marker"] = check_counts.get("pin1_marker", 0) + 1
        findings.extend(pin1_marker_findings(name, primitives, profile))

        paste = [box for item in primitives if item.get("layer") in {"TopPaste", "BottomPaste"}
                 and (box := bounds(item))]
        # Altium-authored footprints may encode stencil apertures as pads on
        # TopPaste/BottomPaste.  Their native layer, not primitive kind, is
        # authoritative for whether they provide paste.
        paste_primitives = [(item, box) for item in primitives
                            if item.get("layer") in {"TopPaste", "BottomPaste"}
                            and (box := bounds(item))]
        for pad, box in pad_bounds:
            is_smt = (int(pad.get("hole_size_internal", 0) or 0) <= 0
                      and int(pad.get("hole_width_internal", 0) or 0) <= 0
                      and pad.get("layer") in {"TopLayer", "BottomLayer"})
            if is_smt:
                check_counts["paste_source"] += 1
                wanted = "TopPaste" if pad.get("layer") == "TopLayer" else "BottomPaste"
                if not pad_has_paste_source(pad, box, paste_primitives):
                    findings.append({
                        "footprint": name, "check": "paste_source",
                        "pad": str(pad.get("designator")),
                        "reason": ("SMT pad has paste disabled and no explicit "
                                   f"{wanted} aperture intersects it"),
                    })
            inside = [aperture for aperture in paste if contains(box, aperture)]
            if len(inside) >= 2:
                check_counts["paste_split_not_defeated"] += 1
                if pad.get("paste_mask_enabled", True):
                    findings.append({"footprint": name, "check": "paste_split_not_defeated",
                                     "pad": str(pad.get("designator")), "apertures": len(inside)})

        silk = [(item, bounds(item)) for item in primitives
                if item.get("layer") in silk_layers
                and item.get("kind") in {"track", "arc", "fill"}]
        exception = silk_clearance_exceptions.get(source_name)
        required_silk_clearance = mm_to_iu(exception["minimum_clearance_mm"]) if exception else default_silk_clearance
        minimum_observed: float | None = None
        for item, silk_box in ((item, box) for item, box in silk if box is not None):
            for pad, pad_box in pad_bounds:
                layer = item.get("layer")
                pad_layer = pad.get("layer")
                if ((layer == "TopOverlay" and pad_layer not in {"TopLayer", "MultiLayer"})
                        or (layer == "BottomOverlay" and pad_layer not in {"BottomLayer", "MultiLayer"})):
                    continue
                check_counts["silk_off_copper"] += 1
                check_counts["silk_clearance"] += 1
                dx, dy = box_gap(silk_box, pad_box)
                # A bbox farther away than the required gap cannot violate;
                # avoid expensive arc sampling for the overwhelming majority.
                if math.hypot(dx, dy) > required_silk_clearance+2:
                    clearance = math.hypot(dx, dy)
                else:
                    clearance = silk_pad_clearance_internal(item, pad)
                    if clearance is None:
                        continue
                minimum_observed = clearance if minimum_observed is None else min(
                    minimum_observed, clearance)
                # Two internal units absorb only native serializer rounding
                # (~5 nm); they are not a manufacturing tolerance.
                if clearance+2 < required_silk_clearance:
                    findings.append({
                        "footprint": name, "check": "silk_clearance",
                        "silk_kind": item.get("kind"),
                        "silk_unique_id": item.get("unique_id"),
                        "pad": str(pad.get("designator")),
                        "minimum_clearance_mm": str(
                            exception["minimum_clearance_mm"] if exception
                            else silk_policy["copper_clearance_mm"]),
                        "observed_clearance_mm": str(Decimal(str(clearance))/IU_PER_MM),
                        "exception": exception,
                    })
        footprint_summaries[name]["minimum_silk_clearance_mm"] = (
            str(Decimal(str(minimum_observed))/IU_PER_MM)
            if minimum_observed is not None else None)

        if source_name in polarity_targets:
            check_counts["polarity_orientation_mark"] += 1
            overlay = [item for item in primitives if item.get("layer") == "TopOverlay"]
            # A polarity/orientation cue must add asymmetry beyond a plain
            # two-line body outline. Native visual review still judges style.
            # SOT-323 legitimately consists of the body/orientation circle and
            # one filled pin-1 circle (encoded as a wide full-circle arc).
            minimum_primitives = int(review["polarity_minimum_primitives"].get(source_name, 3))
            if len(overlay) < minimum_primitives:
                findings.append({"footprint": name, "check": "polarity_orientation_mark",
                                 "reason": f"fewer than {minimum_primitives} top-overlay primitives"})

        if name in review["pad_field_long_axis_x"]:
            check_counts["pad_field_orientation"] += 1
            field = union(box for _, box in pad_bounds)
            if field is None or field[2]-field[0] <= field[3]-field[1]:
                findings.append({"footprint": name, "check": "pad_field_orientation",
                                 "expected": "long axis X"})

        body_declaration = (vendor.get(source_name, {}).get("body")
                            if isinstance(vendor.get(source_name), dict) else None)
        if isinstance(body_declaration, dict) and body_declaration.get("height") is not None:
            check_counts["model_height_matches_declared"] += 1
            expected_height_mm = (generator_max_heights[source_name]
                                  if source_name in native_generator_bodies and source_name in generator_max_heights
                                  else body_declaration["height"])
            expected_height = mm_to_iu(expected_height_mm)
            if (not bodies and source_name not in model_debt) or any(
                abs(int(body.get("overall_height_internal", 0))-expected_height) > 2
                for body in bodies
            ):
                findings.append({"footprint": name, "check": "model_height_matches_declared",
                                 "expected_height_mm": str(expected_height_mm),
                                 "height_authority": ("native-generator-Amax"
                                                      if source_name in native_generator_bodies else "vendor-body"),
                                 "observed_height_internal": [body.get("overall_height_internal") for body in bodies]})
        for body in (item for item in primitives if item.get("kind") == "component-body"):
            check_counts["model_standoff"] += 1
            if (int(body.get("standoff_height_internal", 0)) < -mm_to_iu("0.05")
                    and body.get("model_rotation", ["0", "0", "0"]) == ["0", "0", "0"]):
                findings.append({"footprint": name, "check": "model_standoff",
                                 "standoff_internal": body.get("standoff_height_internal")})

        for index, (left, left_box) in enumerate(pad_bounds):
            for right, right_box in pad_bounds[index+1:]:
                if not pads_share_copper_layer(left, right):
                    continue
                if str(left.get("designator")) == str(right.get("designator")):
                    continue
                check_counts["different_designator_overlap"] += 1
                pair = (source_name, frozenset((str(left.get("designator")), str(right.get("designator")))))
                if pair not in allowed_overlap and pads_overlap(left, right):
                    findings.append({"footprint": name, "check": "different_designator_overlap",
                                     "pads": sorted(pair[1])})

    thermal_entries = manufacturing["thermal"]["exposed_pads"]
    threshold = Decimal(str(manufacturing["thermal"]["via_strategy_threshold_area_mm2"]))
    declared_non_ep = manufacturing["thermal"].get("non_exposed_packages", {})
    for name, declaration in sorted(declared_non_ep.items()):
        if name not in policy_resources or not declaration.get("source") or not declaration.get("reason"):
            findings.append({"footprint": name, "check": "thermal_via_strategy",
                             "reason": "non-exposed package declaration is absent or uncited"})
    # Exposed-pad packages: the generic name predicate, plus the library's reviewed names the predicate
    # cannot see (footprint review data ``exposed_pad_names``).
    discovered_ep = {source_names.get(name, name) for name in resources if (
        re.search(r"(?:^|_)(?:QFN|WQFN|VSON|HSOP|HTSSOP|TSSOP38)", name)
        and ("EP" in name or name.startswith(("WQFN", "VSON")))
    )} | review["exposed_pad_names"]
    discovered_ep -= set(declared_non_ep)
    if discovered_ep != set(thermal_entries):
        findings.append({"check": "thermal_via_strategy",
                         "missing_policy": sorted(discovered_ep-set(thermal_entries)),
                         "stale_policy": sorted(set(thermal_entries)-discovered_ep)})
    for name, declaration in sorted(thermal_entries.items()):
        resource = policy_resources.get(name)
        check_counts["thermal_via_strategy"] += 1
        if resource is None:
            findings.append({"footprint": name, "check": "thermal_via_strategy",
                             "reason": "declared exposed-pad footprint is absent"})
            continue
        primitives = resource["spec"].get("primitives", [])
        selected = [item for item in primitives if item.get("kind") == "pad"
                    and str(item.get("designator")) in set(declaration["designators"])]
        if {str(item.get("designator")) for item in selected} != set(declaration["designators"]):
            findings.append({"footprint": name, "check": "thermal_via_strategy",
                             "reason": "declared exposed-pad designator is absent"})
            continue
        area = sum((_area_internal(item) for item in selected), Decimal(0)) / (IU_PER_MM*IU_PER_MM)
        strategy = declaration.get("strategy")
        if area >= threshold and strategy not in {"board-side-vias", "footprint-vias"}:
            findings.append({"footprint": name, "check": "thermal_via_strategy",
                             "area_mm2": str(area), "threshold_mm2": str(threshold),
                             "strategy": strategy})
        if area < threshold and strategy != "below-threshold":
            # Above-quality strategies are allowed below the threshold, but the
            # declaration still reports that they are intentionally conservative.
            pass
        if not declaration.get("source"):
            findings.append({"footprint": name, "check": "thermal_via_strategy",
                             "reason": "strategy has no governed source"})

    for name, pattern in sorted(stencil["patterns"].items()):
        check_counts["paste_coverage_ratio"] += 1
        resource = policy_resources.get(name)
        if resource is None:
            findings.append({"footprint": name, "check": "paste_coverage_ratio",
                             "reason": "stencil-policy footprint absent"})
            continue
        primitives = resource["spec"].get("primitives", [])
        pad = next((item for item in primitives if item.get("kind") == "pad"
                    and str(item.get("designator")) == str(pattern["ep_designator"])), None)
        if pad is None or bounds(pad) is None:
            findings.append({"footprint": name, "check": "paste_coverage_ratio",
                             "reason": "declared EP absent"})
            continue
        apertures = _paste_apertures(primitives, bounds(pad))
        ratio = (sum((_area_internal(item) for item in apertures), Decimal(0))
                 / _area_internal(pad))
        lower, upper = map(Decimal, map(str, pattern["coverage_bounds"]))
        if (len(apertures) != int(pattern["rows"])*int(pattern["columns"])
                or not lower <= ratio <= upper or pad.get("paste_mask_enabled", True)):
            findings.append({"footprint": name, "check": "paste_coverage_ratio",
                             "pad": str(pattern["ep_designator"]),
                             "apertures": len(apertures), "coverage_ratio": str(ratio),
                             "bounds": [str(lower), str(upper)],
                             "implicit_paste_enabled": pad.get("paste_mask_enabled", True)})

    for name, declaration in sorted(
            manufacturing["paste_coverage"]["additional_multi_pad"].items()):
        resource = policy_resources.get(name)
        for designator in declaration["designators"]:
            check_counts["paste_coverage_ratio"] += 1
            primitives = resource["spec"].get("primitives", []) if resource else []
            pad = next((item for item in primitives if item.get("kind") == "pad"
                        and str(item.get("designator")) == str(designator)), None)
            if pad is None or bounds(pad) is None:
                findings.append({"footprint": name, "check": "paste_coverage_ratio",
                                 "pad": str(designator), "reason": "declared thermal pad absent"})
                continue
            apertures = _paste_apertures(primitives, bounds(pad))
            ratio = sum((_area_internal(item) for item in apertures), Decimal(0)) / _area_internal(pad)
            lower = Decimal(str(declaration["minimum_ratio"])); upper = Decimal(str(declaration["maximum_ratio"]))
            if not apertures or not lower <= ratio <= upper or pad.get("paste_mask_enabled", True):
                findings.append({"footprint": name, "check": "paste_coverage_ratio",
                                 "pad": str(designator), "apertures": len(apertures),
                                 "coverage_ratio": str(ratio), "bounds": [str(lower), str(upper)]})

    voltage_policy = manufacturing["ipc2221_b2"]
    for name, declaration in sorted(voltage_policy["working_voltage_registry"].items()):
        resource = policy_resources.get(name)
        for pair in declaration["pad_pairs"]:
            check_counts["ipc2221_b2_clearance"] += 1
            pads = {str(item.get("designator")): item for item in
                    (resource["spec"].get("primitives", []) if resource else [])
                    if item.get("kind") == "pad"}
            if any(value not in pads for value in pair):
                findings.append({"footprint": name, "check": "ipc2221_b2_clearance",
                                 "pad_pair": pair, "reason": "declared pad absent"})
                continue
            left, right = bounds(pads[pair[0]]), bounds(pads[pair[1]])
            assert left is not None and right is not None
            dx, dy = box_gap(left, right)
            clearance = Decimal(dx*dx+dy*dy).sqrt()/IU_PER_MM
            required = _required_b2_clearance_mm(
                Decimal(str(declaration["working_voltage_v"])), voltage_policy)
            if clearance < required:
                findings.append({"footprint": name, "check": "ipc2221_b2_clearance",
                                 "pad_pair": pair, "working_voltage_v": declaration["working_voltage_v"],
                                 "observed_clearance_mm": str(clearance),
                                 "required_clearance_mm": str(required)})

    report = {
        "schema": "org.etch.footprint-quality-gate", "version": "1.0.0",
        "status": "passed" if not findings else "failed",
        "bundle_hash": content_hash(bundle), "footprints": len(resources),
        "expected_footprints": len(expected), "check_counts": check_counts,
        "declared_model_debt": sorted(model_debt),
        "resolved_models_required": sorted(resolved_models),
        "courtyard_density_census": _density_census(source_root, set(resources), layout),
        # Compatibility summary for consumers that need per-footprint pad
        # technology/census data. It is derived from the same native IR and is
        # covered by this report's content hash.
        "results": footprint_summaries,
        "findings": findings,
    }
    report["content_hash"] = content_hash(report)
    return report
