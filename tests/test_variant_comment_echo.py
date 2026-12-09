"""A fitted variation whose varied Comment Altium also reports as AlternatePart is not an alternate.

Altium's IComponentVariation.DM_AlternatePart returns the varied Comment on a fitted row even though
design.variant.apply writes it empty; the post-apply pull must not turn that echo into a loss blocker.
"""

from __future__ import annotations

import json
from pathlib import Path
import subprocess

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
SHA = "sha256:" + "ab" * 32
EMPTY_LINK = {"identifier_kind": 2, "library_identifier": None, "symbol_reference": None, "design_item_id": None,
              "source_library": None, "database_table": None, "vault_guid": None, "item_guid": None,
              "revision_guid": None, "footprint": None, "same_footprint": True, "display": "", "valid": False,
              "linked_to_vault": False}


def _component(designator: str, uid: str) -> dict:
    return {"physical_designator": designator, "logical_designator": designator, "unique_id": "\\" + uid,
            "unique_id_path": "", "source_path": "C:\\work\\board\\Board.SchDoc", "source_relative_path": "Board.SchDoc",
            "source_sha256": SHA, "source_unique_id": "", "source_designator": "", "library_reference": "RES_0402",
            "source_library": "Basic.IntLib", "footprint": "RES_0402"}


def _snapshot(alternate_part: str | None, comment: str = "22k") -> dict:
    variation = {"physical_designator": "R2", "unique_id": "\\BBBBBBBB", "kind": "fitted", "alternate_part": alternate_part,
                 "calculated_alternate_part": "", "reference_group_option": "", "parameters": {"Comment": comment},
                 "alternate_link": dict(EMPTY_LINK)}
    not_fitted = {"physical_designator": "R1", "unique_id": "\\AAAAAAAA", "kind": "not-fitted", "alternate_part": None,
                  "calculated_alternate_part": "", "reference_group_option": "", "parameters": {},
                  "alternate_link": dict(EMPTY_LINK)}
    return {"schema": "org.etch.project-variants-native-snapshot", "version": "2.0.0", "document_id": "board",
            "project_path": "C:\\work\\board\\Board.PrjPcb", "native_sha256": SHA, "compiled": True, "violation_count": 0,
            "source_dependencies": [{"relative_path": "Board.SchDoc", "sha256": SHA}],
            "components": [_component("R1", "AAAAAAAA"), _component("R2", "BBBBBBBB")],
            "variants": [{"name": "Lite", "description": None, "internal_name": "Variant", "unique_id": "LITEVARI",
                          "parameters": {}, "allow_variation_past_mask": False, "allow_fabrication_outputs": False,
                          "overwrite_schematic_symbol": False, "overwrite_pcb_footprint": False,
                          "variations": [not_fitted, variation]}],
            "blockers": []}


def _project(tmp_path: Path, snapshot: dict) -> dict:
    path = tmp_path / "snapshot.json"
    path.write_text(json.dumps(snapshot), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "project-variant-snapshot", "--snapshot", str(path)],
                            capture_output=True, text=True, check=True)
    return json.loads(result.stdout.strip().splitlines()[-1])


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
def test_comment_echo_on_a_fitted_variation_is_not_an_alternate(tmp_path):
    projected = _project(tmp_path, _snapshot("22k"))
    assert projected["blockers"] == [] and projected["complete"] is True
    rows = [row for row in projected["resources"] if row["resource_type"] == "component-variation"]
    assert {row["altium"]["properties"]["physical_designator"]: row["spec"]["alternate_part"] for row in rows} == {"R1": None, "R2": None}
    assert {row["altium"]["properties"]["physical_designator"]: row["spec"]["fitted"] for row in rows} == {"R1": False, "R2": True}


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
@pytest.mark.parametrize("alternate_part", ["RES_0603", "22K"])
def test_other_alternate_text_on_a_fitted_variation_still_blocks(tmp_path, alternate_part):
    projected = _project(tmp_path, _snapshot(alternate_part))
    assert projected["complete"] is False
    assert [blocker["code"] for blocker in projected["blockers"]] == ["COMPONENT_VARIATION_ALTERNATE_INCONSISTENT"]
