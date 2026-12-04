from __future__ import annotations

"""Hash-bound STEP-to-footprint registration and collision analysis.

The solver never moves copper.  It proposes a rigid transform for an embedded
STEP model, preserves ambiguous rotations, and refuses automatic application
when the STEP topology or package anchors are insufficiently constrained.
"""

from dataclasses import dataclass
import hashlib
import json
import math
from pathlib import Path
import re
import statistics
from typing import Iterable

from .native_units import nm_to_coord
from .schema_ids import matches as schema_matches


SCHEMA = "org.etch.altium-model-alignment-plan"
VERSION = "1.0.0"
INPUT_SCHEMA = "org.etch.altium-model-alignment-input"


def _mm_to_coord(value: float) -> int:
    return nm_to_coord(int(round(float(value) * 1_000_000)))


def _complete_native_transform(value: dict) -> dict:
    result = json.loads(json.dumps(value))
    result["origin_internal"] = [_mm_to_coord(axis) for axis in result.get("origin_mm", [0, 0])]
    result["model_dz_internal"] = _mm_to_coord(result.get("model_dz_mm", 0))
    result["standoff_height_internal"] = _mm_to_coord(result.get("standoff_height_mm", 0))
    return result


@dataclass(frozen=True)
class Solid:
    name: str
    vertices_mm: tuple[tuple[float, float, float], ...]


@dataclass(frozen=True)
class StepGeometry:
    path: str
    sha256: str
    units: str
    scale_to_mm: float
    solids: tuple[Solid, ...]
    assembly_like: bool
    topology_complete: bool


def _sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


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


def parse_step_geometry(path: str | Path) -> StepGeometry:
    """Read topological vertices per STEP solid without tessellating the model."""
    source = Path(path)
    text = source.read_text(encoding="utf-8", errors="ignore")
    entities: dict[int, tuple[str, str, tuple[int, ...]]] = {}
    points: dict[int, tuple[float, float, float]] = {}
    for statement in _statements(text):
        match = re.match(r"\s*#(\d+)\s*=\s*([A-Z0-9_]+)\s*\((.*)\)\s*$", statement, re.S | re.I)
        if not match:
            continue
        identity, kind, args = int(match.group(1)), match.group(2).upper(), match.group(3)
        refs = tuple(int(value) for value in re.findall(r"#(\d+)", args))
        entities[identity] = (kind, args, refs)
        if kind == "CARTESIAN_POINT":
            vectors = re.findall(r"\(\s*([-+0-9.Ee]+)\s*,\s*([-+0-9.Ee]+)\s*,\s*([-+0-9.Ee]+)\s*\)", args)
            if vectors:
                points[identity] = tuple(float(value) for value in vectors[-1])  # type: ignore[assignment]
    upper = text.upper()
    if "SI_UNIT(.MILLI.,.METRE.)" in upper:
        unit, scale = "mm", 1.0
    elif "SI_UNIT($,.METRE.)" in upper:
        unit, scale = "m", 1000.0
    elif "'INCH'" in upper:
        unit, scale = "inch", 25.4
    else:
        unit, scale = "assumed-mm", 1.0
    vertex_points: dict[int, int] = {}
    for identity, (kind, _args, refs) in entities.items():
        if kind == "VERTEX_POINT" and refs:
            vertex_points[identity] = refs[-1]

    def descendants(root: int) -> set[int]:
        pending = [root]
        seen: set[int] = set()
        while pending:
            current = pending.pop()
            if current in seen:
                continue
            seen.add(current)
            pending.extend(entities.get(current, ("", "", ()))[2])
        return seen

    solids: list[Solid] = []
    solid_kinds = {"MANIFOLD_SOLID_BREP", "BREP_WITH_VOIDS", "FACETED_BREP"}
    for identity, (kind, args, _refs) in entities.items():
        if kind not in solid_kinds:
            continue
        name_match = re.match(r"\s*'((?:''|[^'])*)'", args)
        name = (name_match.group(1).replace("''", "'") if name_match else "") or f"solid-{identity}"
        vertex_ids = descendants(identity) & set(vertex_points)
        vertices = sorted({points[vertex_points[item]] for item in vertex_ids if vertex_points[item] in points})
        if vertices:
            solids.append(Solid(name, tuple(tuple(axis * scale for axis in point) for point in vertices)))
    if not solids:
        vertices = sorted({point for point in points.values()})
        if not vertices:
            raise ValueError(f"STEP contains no readable Cartesian geometry: {source}")
        solids.append(Solid("aggregate", tuple(tuple(axis * scale for axis in point) for point in vertices)))
    assembly_like = any(kind in {"NEXT_ASSEMBLY_USAGE_OCCURRENCE", "MAPPED_ITEM", "REPRESENTATION_RELATIONSHIP_WITH_TRANSFORMATION"} for kind, _, _ in entities.values())
    topology_complete = all(len(solid.vertices_mm) >= 4 for solid in solids) and not (assembly_like and len(solids) == 1)
    return StepGeometry(str(source), _sha256(source), unit, scale, tuple(solids), assembly_like, topology_complete)


def _rotate(point: tuple[float, float, float], rotation: tuple[float, float, float]) -> tuple[float, float, float]:
    x, y, z = point
    for angle, axes in zip(rotation, ((1, 2), (0, 2), (0, 1))):
        radians = math.radians(angle); c, s = math.cos(radians), math.sin(radians)
        values = [x, y, z]; a, b = axes
        values[a], values[b] = values[a] * c - values[b] * s, values[a] * s + values[b] * c
        x, y, z = values
    return x, y, z


def _transform(point: tuple[float, float, float], transform: dict) -> tuple[float, float, float]:
    rotations = transform.get("model_rotation_deg", [0.0, 0.0, 0.0])
    x, y, z = _rotate(point, tuple(float(value) for value in rotations))
    planar = math.radians(float(transform.get("rotation_deg", 0.0)))
    x, y = x * math.cos(planar) - y * math.sin(planar), x * math.sin(planar) + y * math.cos(planar)
    origin = transform.get("origin_mm", [0.0, 0.0])
    return x + float(origin[0]), y + float(origin[1]), z + float(transform.get("model_dz_mm", 0.0)) + float(transform.get("standoff_height_mm", 0.0))


def _bounds(points: Iterable[tuple[float, float, float]]) -> tuple[float, float, float, float, float, float]:
    values = tuple(points)
    if not values:
        raise ValueError("geometry has no points")
    return (min(v[0] for v in values), min(v[1] for v in values), min(v[2] for v in values),
            max(v[0] for v in values), max(v[1] for v in values), max(v[2] for v in values))


def _box_iou(left: tuple[float, float, float, float], right: tuple[float, float, float, float]) -> float:
    ix = max(0.0, min(left[2], right[2]) - max(left[0], right[0]))
    iy = max(0.0, min(left[3], right[3]) - max(left[1], right[1]))
    intersection = ix * iy
    union = max(1e-12, (left[2] - left[0]) * (left[3] - left[1]) + (right[2] - right[0]) * (right[3] - right[1]) - intersection)
    return intersection / union


def _overlap_area(left: tuple[float, float, float, float], right: tuple[float, float, float, float]) -> float:
    return max(0.0, min(left[2], right[2]) - max(left[0], right[0])) * max(0.0, min(left[3], right[3]) - max(left[1], right[1]))


def _pad_box(pad: dict) -> tuple[float, float, float, float]:
    x, y = (float(value) for value in pad["center_mm"])
    width, height = (float(value) for value in pad["size_mm"])
    angle = math.radians(float(pad.get("rotation_deg", 0.0)))
    bound_x = abs(width * math.cos(angle)) + abs(height * math.sin(angle))
    bound_y = abs(width * math.sin(angle)) + abs(height * math.cos(angle))
    return x - bound_x / 2, y - bound_y / 2, x + bound_x / 2, y + bound_y / 2


def _union(boxes: Iterable[tuple[float, float, float, float]]) -> tuple[float, float, float, float]:
    values = tuple(boxes)
    if not values:
        raise ValueError("alignment requires at least one pad or explicit anchor")
    return min(v[0] for v in values), min(v[1] for v in values), max(v[2] for v in values), max(v[3] for v in values)


def _center(box: tuple[float, float, float, float]) -> tuple[float, float]:
    return (box[0] + box[2]) / 2, (box[1] + box[3]) / 2


def _profile(contract: dict) -> dict:
    explicit = dict(contract.get("policy") or {})
    pads = contract["pads"]
    holes = [pad for pad in pads if float(pad.get("hole_size_mm", 0.0)) > 0]
    inferred = "tht-hole" if holes and len(holes) >= max(1, len(pads) // 2) else "regular-smd"
    explicit.setdefault("package_class", inferred)
    explicit.setdefault("anchor", "hole-centroid" if inferred == "tht-hole" else "assembly-center" if contract.get("assembly_bounds_mm") else "pad-envelope-center")
    explicit.setdefault("allowed_rotation_deltas_deg", [0, 90, 180, 270])
    explicit.setdefault("allow_rotation_change", True)
    explicit.setdefault("max_auto_translation_mm", 5.0)
    explicit.setdefault("max_auto_z_change_mm", 3.0)
    explicit.setdefault("minimum_auto_confidence", 0.90)
    explicit.setdefault("contact_tolerance_mm", 0.15)
    explicit.setdefault("board_penetration_tolerance_mm", 0.03)
    return explicit


def _anchor(contract: dict, profile: dict, pad_boxes: list[tuple[float, float, float, float]]) -> tuple[float, float]:
    if profile["anchor"] == "explicit":
        value = profile.get("anchor_mm")
        if not isinstance(value, list) or len(value) != 2:
            raise ValueError("explicit model anchor requires policy.anchor_mm")
        return float(value[0]), float(value[1])
    if profile["anchor"] == "hole-centroid":
        holes = [pad for pad in contract["pads"] if float(pad.get("hole_size_mm", 0.0)) > 0]
        if holes:
            return sum(float(pad["center_mm"][0]) for pad in holes) / len(holes), sum(float(pad["center_mm"][1]) for pad in holes) / len(holes)
    if profile["anchor"] == "assembly-center" and contract.get("assembly_bounds_mm"):
        return _center(tuple(float(value) for value in contract["assembly_bounds_mm"]))
    return _center(_union(pad_boxes))


def _terminal_snap_delta(geometry: StepGeometry, contract: dict, transform: dict,
                         profile: dict) -> tuple[float, float] | None:
    """Greedily register independently modeled terminals to unique pad centers."""
    transformed = [[_transform(point, transform) for point in solid.vertices_mm]
                   for solid in geometry.solids]
    boxes = [_bounds(points) for points in transformed]
    overall = _bounds(point for points in transformed for point in points)
    model_area = max(1e-12, (overall[3] - overall[0]) * (overall[4] - overall[1]))
    terminals = []
    for index, box in enumerate(boxes):
        area = max(1e-12, (box[3] - box[0]) * (box[4] - box[1]))
        thin = (area <= model_area * .22 or
                min(box[3] - box[0], box[4] - box[1]) <=
                min(overall[3] - overall[0], overall[4] - overall[1]) * .25)
        if thin and box[2] <= float(profile["contact_tolerance_mm"]):
            terminals.append((index, (box[0] + box[3]) / 2, (box[1] + box[4]) / 2))
    pads = contract["pads"]
    if profile["package_class"] == "tht-hole":
        pads = [pad for pad in pads if float(pad.get("hole_size_mm", 0.0)) > 0]
    if not terminals or not pads:
        return None
    pairs = sorted((math.hypot(tx - float(pad["center_mm"][0]), ty - float(pad["center_mm"][1])),
                    terminal_index, pad_index, tx, ty)
                   for terminal_index, tx, ty in terminals
                   for pad_index, pad in enumerate(pads))
    used_terminals: set[int] = set(); used_pads: set[int] = set(); offsets = []
    for _distance, terminal_index, pad_index, tx, ty in pairs:
        if terminal_index in used_terminals or pad_index in used_pads:
            continue
        used_terminals.add(terminal_index); used_pads.add(pad_index)
        offsets.append((float(pads[pad_index]["center_mm"][0]) - tx,
                        float(pads[pad_index]["center_mm"][1]) - ty))
    if len(offsets) < min(2, len(pads)):
        return None
    dx = statistics.median(value[0] for value in offsets)
    dy = statistics.median(value[1] for value in offsets)
    return dx, dy


def _evaluate(geometry: StepGeometry, contract: dict, transform: dict, profile: dict) -> dict:
    pads = contract["pads"]
    pad_boxes = [_pad_box(pad) for pad in pads]
    target = tuple(float(value) for value in (contract.get("assembly_bounds_mm") or _union(pad_boxes)))
    courtyard = tuple(float(value) for value in contract["courtyard_bounds_mm"]) if contract.get("courtyard_bounds_mm") else None
    transformed = [[_transform(point, transform) for point in solid.vertices_mm] for solid in geometry.solids]
    solid_bounds = [_bounds(points) for points in transformed]
    overall = _bounds(point for points in transformed for point in points)
    footprint_box = (overall[0], overall[1], overall[3], overall[4])
    outline_iou = _box_iou(footprint_box, target)
    contact_tolerance = float(profile["contact_tolerance_mm"])
    model_area = max(1e-12, (overall[3] - overall[0]) * (overall[4] - overall[1]))
    contacts = []
    plastic_collisions = []
    for solid, box in zip(geometry.solids, solid_bounds):
        xy = (box[0], box[1], box[3], box[4]); area = max(1e-12, (box[3] - box[0]) * (box[4] - box[1]))
        overlaps = [(index, _overlap_area(xy, pad_box)) for index, pad_box in enumerate(pad_boxes)]
        pad_index, overlap = max(overlaps, key=lambda item: item[1]) if overlaps else (-1, 0.0)
        near_board = box[2] <= contact_tolerance and box[5] >= -contact_tolerance
        terminal_shape = area <= model_area * 0.22 or min(box[3] - box[0], box[4] - box[1]) <= min(overall[3] - overall[0], overall[4] - overall[1]) * 0.25
        if near_board and overlap > 0 and terminal_shape:
            pad_area = max(1e-12, (pad_boxes[pad_index][2] - pad_boxes[pad_index][0]) * (pad_boxes[pad_index][3] - pad_boxes[pad_index][1]))
            contacts.append({"solid": solid.name, "pad": pads[pad_index].get("designator"), "coverage": min(1.0, overlap / min(area, pad_area))})
        elif near_board and overlap > 0 and geometry.topology_complete:
            # A single-solid STEP often merges plastic and terminals.  Keep the
            # overlap visible, but do not claim a confirmed plastic collision
            # unless independent solids make that classification meaningful.
            plastic_collisions.append({"solid": solid.name, "pad": pads[pad_index].get("designator"),
                "overlap_mm2": round(overlap, 9),
                "certainty": "confirmed" if len(geometry.solids) > 1 else "potential-unsegmented"})
    terminal_coverage = sum(item["coverage"] for item in contacts) / max(1, min(len(pads), len(geometry.solids)))
    hole_pads = [pad for pad in pads if float(pad.get("hole_size_mm", 0.0)) > 0]
    hole_hits = 0
    for pad in hole_pads:
        px, py = (float(value) for value in pad["center_mm"]); radius = float(pad["hole_size_mm"]) / 2 + contact_tolerance
        if any(box[0] - radius <= px <= box[3] + radius and box[1] - radius <= py <= box[4] + radius and box[2] <= contact_tolerance for box in solid_bounds):
            hole_hits += 1
    hole_alignment = hole_hits / len(hole_pads) if hole_pads else 1.0
    courtyard_overflow = 0.0
    if courtyard:
        outside_x = max(0.0, courtyard[0] - footprint_box[0]) + max(0.0, footprint_box[2] - courtyard[2])
        outside_y = max(0.0, courtyard[1] - footprint_box[1]) + max(0.0, footprint_box[3] - courtyard[3])
        courtyard_overflow = outside_x + outside_y
    penetration = max(0.0, -overall[2] - float(profile["board_penetration_tolerance_mm"]))
    score = max(0.0, min(1.0, .50 * outline_iou + .25 * terminal_coverage + .15 * hole_alignment + .10 * (1.0 if courtyard_overflow <= 1e-9 else 0.0) - .12 * len(plastic_collisions) - .20 * min(1.0, penetration)))
    return {"score": round(score, 9), "outline_iou": round(outline_iou, 9), "terminal_coverage": round(terminal_coverage, 9), "hole_alignment": round(hole_alignment, 9),
            "model_bounds_mm": [round(value, 9) for value in overall], "contacts": contacts, "plastic_pad_collisions": plastic_collisions,
            "board_penetration_mm": round(penetration, 9), "courtyard_overflow_mm": round(courtyard_overflow, 9)}


def build_alignment_plan(contract: dict, *, step_path: str | Path | None = None) -> dict:
    if not schema_matches(contract.get("schema"), INPUT_SCHEMA):
        raise ValueError(f"model alignment input schema must be {INPUT_SCHEMA}")
    required = ("source_sha256", "footprint", "pads", "model")
    if any(name not in contract for name in required) or len(str(contract["source_sha256"])) != 64:
        raise ValueError("alignment input is missing source hash, footprint, pads, or model")
    model = contract["model"]
    geometry = parse_step_geometry(step_path or model["asset_path"])
    expected_asset_hash = model.get("asset_sha256")
    if expected_asset_hash and expected_asset_hash != geometry.sha256:
        raise ValueError("STEP asset changed after native inspection")
    profile = _profile(contract)
    current = _complete_native_transform(model["transform"])
    current_eval = _evaluate(geometry, contract, current, profile)
    pad_boxes = [_pad_box(pad) for pad in contract["pads"]]
    target_x, target_y = _anchor(contract, profile, pad_boxes)
    candidates = []
    for delta in profile["allowed_rotation_deltas_deg"]:
        candidate = json.loads(json.dumps(current))
        candidate["rotation_deg"] = (float(current.get("rotation_deg", 0.0)) + float(delta)) % 360
        zero_origin = json.loads(json.dumps(candidate));zero_origin["origin_mm"] = [0.0, 0.0]
        zero_origin["model_dz_mm"] = 0.0;zero_origin["standoff_height_mm"] = float(current.get("standoff_height_mm", 0.0))
        raw = _bounds(_transform(point, zero_origin) for solid in geometry.solids for point in solid.vertices_mm)
        candidate["origin_mm"] = [target_x - (raw[0] + raw[3]) / 2, target_y - (raw[1] + raw[4]) / 2]
        candidate["model_dz_mm"] = float(current.get("model_dz_mm", 0.0)) - raw[2]
        candidate = _complete_native_transform(candidate)
        evaluation = _evaluate(geometry, contract, candidate, profile); snap_source = "package-anchor"
        snap = _terminal_snap_delta(geometry, contract, candidate, profile)
        if snap is not None:
            refined = json.loads(json.dumps(candidate));refined["origin_mm"][0] += snap[0];refined["origin_mm"][1] += snap[1]
            refined = _complete_native_transform(refined);refined_evaluation = _evaluate(geometry, contract, refined, profile)
            if refined_evaluation["score"] > evaluation["score"] + 1e-9:
                candidate, evaluation, snap_source = refined, refined_evaluation, "terminal-to-pad"
        candidates.append({"rotation_delta_deg": float(delta), "transform": candidate,
                           "evaluation": evaluation, "snap_source": snap_source})
    candidates.sort(key=lambda item: (-item["evaluation"]["score"], abs(item["rotation_delta_deg"])))
    best = candidates[0]
    second = candidates[1] if len(candidates) > 1 else None
    margin = best["evaluation"]["score"] - (second["evaluation"]["score"] if second else 0.0)
    rotation_ambiguous = second is not None and margin < 0.025 and best["rotation_delta_deg"] != second["rotation_delta_deg"]
    if rotation_ambiguous:
        preserved = next((item for item in candidates if abs(item["rotation_delta_deg"]) < 1e-9), best)
        best = preserved
    # Registration is a repair operation, not normalization for its own sake.
    # Never replace a stronger native placement with a lower-scoring anchor.
    if current_eval["score"] > best["evaluation"]["score"] + 1e-9:
        best = {"rotation_delta_deg": 0.0, "transform": current, "evaluation": current_eval,
                "snap_source": "preserved-current"}
    dx = float(best["transform"]["origin_mm"][0]) - float(current.get("origin_mm", [0, 0])[0])
    dy = float(best["transform"]["origin_mm"][1]) - float(current.get("origin_mm", [0, 0])[1])
    dz = float(best["transform"].get("model_dz_mm", 0)) - float(current.get("model_dz_mm", 0))
    improvement = best["evaluation"]["score"] - current_eval["score"]
    geometry_factor = 1.0 if geometry.topology_complete else .62
    confidence = max(0.0, min(1.0, geometry_factor * (.60 * best["evaluation"]["score"] + .25 * min(1.0, max(0.0, improvement) * 3) + .15 * (1.0 if not rotation_ambiguous else .4))))
    blocked_reasons = []
    if geometry.assembly_like and not geometry.topology_complete: blocked_reasons.append("STEP assembly placement is not fully resolved")
    if best["evaluation"]["board_penetration_mm"] > 0 and not (
            profile["package_class"] == "tht-hole" and best["evaluation"]["hole_alignment"] >= .8):
        blocked_reasons.append("proposed model penetrates board")
    confirmed_collisions = [item for item in best["evaluation"]["plastic_pad_collisions"] if item.get("certainty") == "confirmed"]
    if confirmed_collisions: blocked_reasons.append("proposed non-terminal solids obstruct pads")
    if math.hypot(dx, dy) > float(profile["max_auto_translation_mm"]): blocked_reasons.append("translation exceeds automatic limit")
    if abs(dz) > float(profile["max_auto_z_change_mm"]): blocked_reasons.append("Z correction exceeds automatic limit")
    if not profile["allow_rotation_change"] and abs(best["rotation_delta_deg"]) > 1e-9: blocked_reasons.append("policy forbids rotation change")
    disposition = ("blocked" if blocked_reasons else
        "auto-applicable" if confidence >= float(profile["minimum_auto_confidence"]) else
        "review-required")
    body = {"schema": SCHEMA, "version": VERSION, "source_path": contract.get("source_path"), "source_sha256": contract["source_sha256"],
            "footprint": contract["footprint"], "body_unique_id": model["body_unique_id"], "asset_sha256": geometry.sha256,
            "policy": profile, "current_transform": current, "proposed_transform": best["transform"], "current_evaluation": current_eval,
            "proposed_evaluation": best["evaluation"], "candidate_summary": [{"rotation_delta_deg": item["rotation_delta_deg"], "score": item["evaluation"]["score"], "snap_source": item.get("snap_source", "preserved-current")} for item in candidates],
            "selected_snap_source": best.get("snap_source", "package-anchor"),
            "translation_delta_mm": [round(dx, 9), round(dy, 9), round(dz, 9)], "rotation_ambiguous": rotation_ambiguous,
            "confidence": round(confidence, 9), "score_improvement": round(improvement, 9), "disposition": disposition,
            "blocked_reasons": blocked_reasons, "geometry": {"path": geometry.path, "units": geometry.units, "solid_count": len(geometry.solids),
                "assembly_like": geometry.assembly_like, "topology_complete": geometry.topology_complete},
            "authority": "hash-bound native Altium footprint/model transform plus STEP BRep topology; copper is immutable"}
    body["plan_hash"] = hashlib.sha256(json.dumps(body, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
    return body


def build_apply_request(plan: dict, *, reviewed: bool = False) -> dict:
    del plan, reviewed
    raise ValueError(
        "legacy boolean-reviewed model apply is retired; build a canonical "
        "M12 nudge plan and apply it with a Part-B approval assertion"
    )


def build_alignment_html(plans: list[dict], output: str | Path) -> dict:
    destination = Path(output);destination.parent.mkdir(parents=True, exist_ok=True)
    payload = json.dumps(plans, separators=(",", ":")).replace("</", "<\\/")
    html = """<!doctype html><html><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>3D model alignment review</title><style>
body{font:14px system-ui;background:#0b1016;color:#e9f0f7;margin:0}header{position:sticky;top:0;background:#0b1016ee;padding:16px;border-bottom:1px solid #304050}input,select{background:#151e29;color:inherit;border:1px solid #40536a;padding:8px;margin-right:8px}main{padding:16px;display:grid;gap:12px}.card{background:#141d27;border:1px solid #304050;border-radius:8px;padding:12px}.auto-applicable{border-color:#38c98b}.blocked{border-color:#ff6678}.review-required{border-color:#ffc857}pre{white-space:pre-wrap;font-size:11px;color:#b9c7d5}.metric{display:inline-block;margin-right:18px}</style></head><body><header><b>3D model alignment review</b> <input id=q placeholder='Filter footprint'><select id=f><option>all</option><option>auto-applicable</option><option>review-required</option><option>blocked</option></select></header><main id=list></main><script id=data type=application/json>PAYLOAD</script><script>
const rows=JSON.parse(data.textContent),list=document.querySelector('#list'),q=document.querySelector('#q'),f=document.querySelector('#f');function render(){list.replaceChildren();for(const x of rows){if(q.value&&!x.footprint.toLowerCase().includes(q.value.toLowerCase())||f.value!='all'&&x.disposition!=f.value)continue;const e=document.createElement('section');e.className='card '+x.disposition;e.innerHTML=`<b>${x.footprint}</b> — ${x.disposition}<div><span class=metric>confidence ${x.confidence}</span><span class=metric>score ${x.current_evaluation.score} → ${x.proposed_evaluation.score}</span><span class=metric>Δ ${x.translation_delta_mm.join(', ')} mm</span><span class=metric>snap ${x.selected_snap_source}</span></div><pre>${JSON.stringify({blocked_reasons:x.blocked_reasons,current:x.current_transform,proposed:x.proposed_transform,collisions_before:x.current_evaluation.plastic_pad_collisions,collisions_after:x.proposed_evaluation.plastic_pad_collisions,candidates:x.candidate_summary},null,2)}</pre>`;list.append(e)}}q.oninput=f.onchange=render;render()</script></body></html>""".replace("PAYLOAD", payload)
    destination.write_text(html, encoding="utf-8")
    return {"status": "passed", "path": str(destination), "sha256": _sha256(destination), "plan_count": len(plans)}
