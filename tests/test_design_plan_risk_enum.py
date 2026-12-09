"""Design plans are valid design-plan-2.0.0 documents: every operation and approval risk is in the schema enum.

Both twins (Python pcb_mirror/design_plan and the C# ProviderData CLI) plan a managed layer-set and free-text edit and
the full plan is validated against schemas/design-plan-2.0.0.schema.json.
"""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest
from jsonschema import Draft202012Validator

from etch_for_altium.design_merkle import build_bundle, qualified_hash, read_collections
from etch_for_altium.design_plan import PROMOTED, _risk, build_pcb_plan
from etch_for_altium.pcb_mirror import SNAPSHOT_SCHEMA, VERSION, project
from providerdata_cli import LAZY_CLI

ROOT = Path(__file__).resolve().parents[1]
PLAN_SCHEMA = json.loads((ROOT / "schemas/design-plan-2.0.0.schema.json").read_text())
RISKS = PLAN_SCHEMA["$defs"]["operation"]["properties"]["risk"]["enum"]
MIGRATION = qualified_hash({"registry": "plan-risk-enum"})


def _snapshot() -> dict:
    text = {"unique_id": "TEXT0001", "ownership_index": 0, "family": "text", "layer_name": "Top Overlay", "locked": False,
            "net_name": None, "geometry": {"at_nm": [1_000_000, 5_000_000], "text": "REV A", "text_height_nm": 1_524_000,
                                          "stroke_width_nm": 254_000, "rotation_udeg": 0}}
    return {"schema": SNAPSHOT_SCHEMA, "version": VERSION, "path": "C:/lab/board.PcbDoc", "document_id": "lab-board",
            "native_sha256": qualified_hash({"board": "plan-risk-enum"}), "provider_fingerprint": qualified_hash({"provider": 1}),
            "free_primitives": [text],
            "layer_sets": [{"name": "Signal", "position": 0, "layer_ids": [1, 32], "active": True}]}


def _observed(tmp_path: Path, use_cli: bool) -> Path:
    out = tmp_path / "observed"
    if not use_cli:
        source = project(_snapshot())["bundle_input"]
        build_bundle(source, out)
        (out / "source.json").write_text(json.dumps(source))
        return out
    snapshot = tmp_path / "snapshot.json"
    snapshot.write_text(json.dumps(_snapshot()))
    result = subprocess.run(["dotnet", str(LAZY_CLI), "project-pcb-snapshot", "--snapshot", str(snapshot), "--output", str(out)],
                            capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return out


def _desired(tmp_path: Path, observed: Path) -> Path:
    source = project(_snapshot())["bundle_input"]
    manifest = json.loads((observed / "manifest.json").read_text())
    source["native"], source["policy_hash"] = manifest["native"], manifest["policy_hash"]
    collections = read_collections(observed / "manifest.json", observed)
    for rows in collections.values():
        for row in rows:
            if row["resource_type"] == "layer-set":
                row["ownership"] = "managed"
                row["spec"]["layer_ids"] = [1, 2, 32]
            elif row["resource_type"] == "text":
                row["ownership"] = "managed"
                row["spec"]["geometry"]["text"] = "REV B"
    source["collections"] = {name: rows for name, rows in collections.items() if rows}
    out = tmp_path / "desired"
    build_bundle(source, out)
    return out


def _plan(tmp_path: Path, desired: Path, observed: Path, use_cli: bool) -> dict:
    if not use_cli:
        return build_pcb_plan(desired, observed, MIGRATION)
    out = tmp_path / "plan.json"
    result = subprocess.run(["dotnet", str(LAZY_CLI), "plan-design-pcb", "--desired-manifest", str(desired / "manifest.json"),
                             "--desired-objects", str(desired), "--observed-manifest", str(observed / "manifest.json"),
                             "--observed-objects", str(observed), "--migration-fingerprint", MIGRATION, "--output", str(out)],
                            capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return json.loads(out.read_text())


@pytest.mark.parametrize("twin", ["python", "csharp"])
def test_layer_set_and_text_plan_validates_against_the_design_plan_schema(tmp_path: Path, twin: str):
    use_cli = twin == "csharp"
    observed = _observed(tmp_path, use_cli)
    plan = _plan(tmp_path, _desired(tmp_path, observed), observed, use_cli)
    risks = {row["address"].split("/")[1]: row["risk"] for row in plan["operations"] if row["action"] == "update"}
    assert risks == {"layer-set": "low-risk", "text": "low-risk"}
    assert {tuple_["risk"] for row in plan["operations"] for tuple_ in row["required_approvals"]} <= {"low-risk"}
    errors = sorted(Draft202012Validator(PLAN_SCHEMA).iter_errors(plan), key=lambda error: list(error.absolute_path))
    assert not errors, [f"{list(error.absolute_path)}: {error.message}" for error in errors]


def test_every_risk_the_planner_maps_is_in_the_schema_enum():
    assert {_risk(kind) for kind in PROMOTED | {"unknown"}} <= set(RISKS)
    source = (ROOT / "native/managed-plugin/src/Etch.ProviderData/DesignPlanCore.cs").read_text()
    mapping = source[source.index("private static string Risk(string resourceType)"):]
    mapping = mapping[:mapping.index("};")]
    arms = mapping[mapping.index("{"):].split("=>")[1:]  # skip the expression-body arrow before "switch {"
    emitted = {arm.split('"')[1] for arm in arms}
    assert {"top", "low-risk", "observe"} <= emitted <= set(RISKS), emitted - set(RISKS)
