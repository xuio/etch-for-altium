from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_project_options_schemas_exist_and_require_top_tier():
    state = (ROOT / "schemas/project-options.schema.json").read_text(encoding="utf-8")
    plan = (ROOT / "schemas/project-options-plan.schema.json").read_text(encoding="utf-8")
    assert '"org.etch.project-options"' in state
    assert '"minItems": 289' in state and '"maxItems": 289' in state
    assert '"required_tier": {"const": "top"}' in plan
