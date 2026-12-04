from __future__ import annotations

import importlib.util
import json
from pathlib import Path
import pytest

pytestmark = pytest.mark.monorepo  # reads monorepo files outside this tree (tests/conftest.py)


SCRIPT = Path(__file__).parents[2] / ".." / "hardware" / "altium" / "scripts" / "build_library_review_bundle.py"
MODULE = None
if SCRIPT.is_file():  # monorepo script; absent standalone -> every test here skips via the marker
    SPEC = importlib.util.spec_from_file_location("build_library_review_bundle", SCRIPT.resolve())
    assert SPEC and SPEC.loader
    MODULE = importlib.util.module_from_spec(SPEC)
    SPEC.loader.exec_module(MODULE)


def test_nonempty_rejects_dictreader_surplus_column_key() -> None:
    assert MODULE.nonempty({"name": "U1", None: ["surplus"], "blank": ""}) == {"name": "U1"}


def test_per_resource_json_is_canonical_and_bom_free(tmp_path: Path) -> None:
    target = tmp_path / "resource.json"
    MODULE.write_json(target, {"z": 1, "a": 2})
    assert target.read_bytes() == b'{\n  "a": 2,\n  "z": 1\n}\n'
    assert json.loads(target.read_text()) == {"a": 2, "z": 1}


def test_safe_name_cannot_escape_bundle() -> None:
    assert MODULE.safe_name("../A/B:C") == "A_B_C"


def test_model_debt_categories_are_associated_with_each_footprint() -> None:
    assert MODULE.flatten_model_debt({"items": {
        "huntable": ["FP-A", "FP-B"],
        "unavailable": ["FP-C"],
    }}) == [
        {"footprint": "FP-A", "classification": "huntable"},
        {"footprint": "FP-B", "classification": "huntable"},
        {"footprint": "FP-C", "classification": "unavailable"},
    ]


def test_index_reference_validation_is_independent_of_key_order(tmp_path: Path) -> None:
    bundle = tmp_path / "bundle"
    repo = tmp_path / "repo"
    bundle.mkdir(); repo.mkdir()
    (bundle / "present.json").write_text("{}\n", encoding="utf-8")
    index = {
        "present": {"path": "present.json", "scope": "bundle"},
        "missing": {"scope": "repo", "path": "missing.csv"},
    }

    assert MODULE.unresolved_index_refs(index, bundle, repo) == [
        {"scope": "repo", "path": "missing.csv"},
    ]
