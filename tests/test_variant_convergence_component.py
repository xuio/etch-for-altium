"""A variation row's component identity is Altium-derived: it never blocks a plan or breaks convergence.

variant_edit copies only the component's IPart properties into a new variation row; the post-apply pull
fills the row with the owning component's full identity (footprint, library reference, designators,
source library and document). The second plan after apply must still be empty, while a requested
alternate part must read back as the component's library reference.
"""

from __future__ import annotations

import json
from pathlib import Path
import subprocess

import pytest

from etch_for_altium.design_merkle import build_bundle, read_collections, read_root_document
from etch_for_altium.variant_edit import build_desired
from test_variant_comment_echo import CLI, _snapshot


def _cli(*args) -> dict:
    result = subprocess.run(["dotnet", str(CLI), *map(str, args)], capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout.strip().splitlines()[-1])


def _bundle(tmp_path: Path, name: str, snapshot: dict) -> Path:
    source = tmp_path / (name + ".json")
    source.write_text(json.dumps(snapshot), encoding="utf-8")
    assert _cli("project-variant-snapshot", "--snapshot", source, "--output", tmp_path / name)["complete"] is True
    return tmp_path / name


def _plan(desired: Path, observed: Path) -> dict:
    return _cli("plan-variants", "--desired-manifest", desired / "manifest.json", "--desired-objects", desired,
                "--observed-manifest", observed / "manifest.json", "--observed-objects", observed)


def _rebuild(source: Path, output: Path, resources: list[dict]) -> Path:
    manifest_path = source / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    build_bundle({"document_kind": "project-variants", "document_id": manifest["document_id"], "native": manifest["native"],
                  "policy_hash": manifest["policy_hash"], "collections": {"resources": resources},
                  "loss_report": read_root_document(manifest_path, source, "loss"),
                  "assets": read_root_document(manifest_path, source, "assets")}, output)
    return output


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
def test_new_variation_converges_although_the_pull_fills_component_identity(tmp_path):
    before = _snapshot("22k")
    before["variants"][0]["variations"] = before["variants"][0]["variations"][:1]
    observed = _bundle(tmp_path, "observed", before)
    build_desired(observed, {"variant": "Lite", "parameter_variations": {"R2": {"Comment": "22k"}}}, tmp_path / "desired")
    assert len(_plan(tmp_path / "desired", observed)["operations"]) == 1
    applied = _bundle(tmp_path, "applied", _snapshot("22k"))
    rows = [r for r in read_collections(applied / "manifest.json", applied)["resources"] if r["resource_type"] == "component-variation"]
    assert all(r["altium"]["properties"]["component"]["library_reference"] == "RES_0402" for r in rows)
    second = _plan(tmp_path / "desired", applied)
    assert second["operations"] == [] and second["blockers"] == []


def _alternate(resources: list[dict], library_reference: str | None) -> list[dict]:
    resources = json.loads(json.dumps(resources))
    for row in resources:
        if row["resource_type"] == "component-variation" and row["altium"]["properties"]["physical_designator"] == "R2":
            row["ownership"] = "managed"
            row["spec"]["alternate_part"] = "RES_0603"
            if library_reference is None:
                row["altium"]["properties"]["component"] = {"unique_id": "\\BBBBBBBB"}
            else:
                row["altium"]["properties"]["component"]["library_reference"] = library_reference
    return resources


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
@pytest.mark.parametrize(("library_reference", "blocked"), [("RES_0603", False), ("RES_0402", True)])
def test_requested_alternate_must_read_back_as_the_library_reference(tmp_path, library_reference, blocked):
    applied = _bundle(tmp_path, "applied", _snapshot("22k"))
    resources = read_collections(applied / "manifest.json", applied)["resources"]
    desired = _rebuild(applied, tmp_path / "desired", _alternate(resources, None))
    observed = _rebuild(applied, tmp_path / "observed", _alternate(resources, library_reference))
    plan = _plan(desired, observed)
    assert plan["operations"] == []
    assert [b["reason"].startswith("alternate part not linked") for b in plan["blockers"]] == ([True] if blocked else [])
