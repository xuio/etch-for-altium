import hashlib
import json
from pathlib import Path
from tempfile import TemporaryDirectory

from etch_for_altium.model_alignment import (
    INPUT_SCHEMA, build_alignment_html, build_alignment_plan,
    build_apply_request, parse_step_geometry,
)


def step_box_model(path: Path, boxes: list[tuple[str, tuple[float, float, float, float, float, float]]]):
    lines = ["ISO-10303-21;", "HEADER;ENDSEC;", "DATA;", "#1=SI_UNIT(.MILLI.,.METRE.);"]
    identity = 10
    for solid_index, (name, (x1, y1, z1, x2, y2, z2)) in enumerate(boxes):
        vertices = []
        for x, y, z in ((x1,y1,z1),(x2,y1,z1),(x2,y2,z1),(x1,y2,z1),(x1,y1,z2),(x2,y1,z2),(x2,y2,z2),(x1,y2,z2)):
            point = identity; vertex = identity + 1; identity += 2
            lines.append(f"#{point}=CARTESIAN_POINT('',({x},{y},{z}));")
            lines.append(f"#{vertex}=VERTEX_POINT('',#{point});"); vertices.append(vertex)
        lines.append(f"#{200+solid_index}=MANIFOLD_SOLID_BREP('{name}',({','.join('#'+str(v) for v in vertices)}));")
    lines.extend(["ENDSEC;", "END-ISO-10303-21;"])
    path.write_text("\n".join(lines), encoding="utf-8")


def contract(step: Path, *, body_z1: float = .2) -> dict:
    return {
        "schema": INPUT_SCHEMA, "source_path": r"C:\work\test.PcbLib", "source_sha256": "a" * 64,
        "footprint": "R-0402-H", "component_origin_mm": [0, 0],
        "pads": [
            {"designator": "1", "center_mm": [-.8, 0], "size_mm": [.5, .6], "rotation_deg": 0, "hole_size_mm": 0},
            {"designator": "2", "center_mm": [.8, 0], "size_mm": [.5, .6], "rotation_deg": 0, "hole_size_mm": 0},
        ],
        "assembly_bounds_mm": [-1, -.5, 1, .5], "courtyard_bounds_mm": [-1.2, -.7, 1.2, .7],
        "model": {"body_unique_id": "BODY1", "asset_path": str(step),
            "asset_sha256": hashlib.sha256(step.read_bytes()).hexdigest(),
            "transform": {"origin_mm": [4, 3], "rotation_deg": 0, "model_rotation_deg": [0, 0, 0],
                "model_dz_mm": 0, "standoff_height_mm": 0}},
    }


def test_step_topology_and_alignment_plan_are_hash_bound_and_preserve_ambiguous_rotation():
    with TemporaryDirectory() as temporary:
        step = Path(temporary) / "part.step"
        step_box_model(step, [("left-terminal", (-1,-.3,0,-.55,.3,.2)),
                              ("right-terminal", (.55,-.3,0,1,.3,.2)),
                              ("body", (-.55,-.5,.2,.55,.5,1))])
        geometry = parse_step_geometry(step)
        assert geometry.units == "mm" and len(geometry.solids) == 3 and geometry.topology_complete
        plan = build_alignment_plan(contract(step))
        assert plan["schema"].endswith("model-alignment-plan") and len(plan["plan_hash"]) == 64
        assert plan["proposed_transform"]["origin_mm"] == [0.0, 0.0]
        assert plan["proposed_transform"]["rotation_deg"] == 0
        assert plan["rotation_ambiguous"] is True
        assert plan["current_evaluation"]["score"] < plan["proposed_evaluation"]["score"]
        assert plan["proposed_evaluation"]["plastic_pad_collisions"] == []
        assert plan["disposition"] == "auto-applicable"
        try: build_apply_request(plan)
        except ValueError as error: assert "Part-B" in str(error)
        else: raise AssertionError("legacy boolean-reviewed apply must stay retired")


def test_plastic_pad_collision_blocks_automatic_apply_and_review_can_override():
    with TemporaryDirectory() as temporary:
        step = Path(temporary) / "collision.step"
        step_box_model(step, [("body", (-1,-.5,0,1,.5,1))])
        value = contract(step)
        value["model"]["transform"]["origin_mm"] = [0, 0]
        plan = build_alignment_plan(value)
        assert plan["proposed_evaluation"]["plastic_pad_collisions"]
        assert plan["disposition"] != "auto-applicable"
        for reviewed in (False, True):
            try: build_apply_request(plan, reviewed=reviewed)
            except ValueError as error: assert "Part-B" in str(error)
            else: raise AssertionError("a boolean must never authorize model placement")


def test_alignment_report_is_interactive_and_contains_collision_evidence():
    with TemporaryDirectory() as temporary:
        step = Path(temporary) / "part.step"
        step_box_model(step, [("body", (-1,-.5,.2,1,.5,1))])
        plan = build_alignment_plan(contract(step))
        output = Path(temporary) / "review.html"
        result = build_alignment_html([plan], output)
        assert result["status"] == "passed" and len(result["sha256"]) == 64
        text = output.read_text()
        assert "3D model alignment review" in text and "plastic_pad_collisions" in json.dumps(plan)
