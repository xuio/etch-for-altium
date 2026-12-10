"""The host document lease path-checks only keys the action catalogue declares as file paths (DeclaredPathKeys)."""
from __future__ import annotations

import json
import os
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
GENERATED = ROOT / "native/managed-plugin/src/Etch.ProviderData/DeclaredPathKeys.g.cs"


def _guard(tmp_path: Path, params: dict, action: str = "pcb.room.apply") -> dict:
    source = tmp_path / "params.json"
    source.write_text(json.dumps(params))
    done = subprocess.run(["dotnet", str(ensure_cli()), "declared-path-guard", "--params", str(source),
                           "--root", "C:\\Etch\\", "--action", action],
                          check=True, capture_output=True, text=True, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"})
    return json.loads(done.stdout)


def _plan(hierarchy: str) -> dict:
    return {"path": "C:\\Etch\\work\\a\\A.PcbDoc", "expected_sha256": "ab",
            "plan": {"operations": [{"family": "component-placement",
                                     "properties": {"designator": "C5B", "source_hierarchical_path": hierarchy}}]}}


def test_hierarchy_string_in_a_plan_is_data_not_a_path(tmp_path):
    assert _guard(tmp_path, _plan("Top\\CH2")) == {"paths": ["C:\\Etch\\work\\a\\A.PcbDoc"]}


def test_declared_path_outside_the_roots_is_still_refused(tmp_path):
    params = {**_plan("Top\\CH2"), "path": "D:\\Elsewhere\\B.PcbDoc"}
    assert _guard(tmp_path, params) == {"error": "PATH_NOT_ALLOWED", "path": "D:\\Elsewhere\\B.PcbDoc"}


def test_nested_declared_path_key_is_still_refused(tmp_path):
    params = {**_plan(""), "plan": {"sheets": [{"path": "D:\\Elsewhere\\S.SchDoc"}]}}
    assert _guard(tmp_path, params)["error"] == "PATH_NOT_ALLOWED"


def test_generated_key_set_comes_from_the_catalogue():
    text = GENERATED.read_text(encoding="utf-8")
    assert '"path",' in text and '"output_path",' in text
    assert "source_hierarchical_path" not in text


def _release(entry: object) -> dict:
    return {"project_path": "C:\\Etch\\p\\A.PrjPcb", "output_directory": "C:\\Etch\\p\\rel",
            "artifact_path": "C:\\Etch\\p\\ledger.json",
            "expected_paths": ["A.GTL", entry], "expected_products": []}


def _walk(tmp_path: Path, params: dict, walk: str) -> dict:
    source = tmp_path / "params.json"
    source.write_text(json.dumps(params))
    done = subprocess.run(["dotnet", str(ensure_cli()), "declared-path-guard", "--params", str(source),
                           "--root", "C:\\Etch\\", "--action", "release.run", "--walk", walk],
                          check=True, capture_output=True, text=True, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"})
    return json.loads(done.stdout)


def test_release_expected_path_objects_are_relative_names_not_host_paths(tmp_path):
    params = _release({"path": "A-macro.APR_LIB", "allow_empty": True})
    assert _walk(tmp_path, params, "lease") == {"paths": ["C:\\Etch\\p\\A.PrjPcb", "C:\\Etch\\p\\ledger.json"]}
    assert _walk(tmp_path, _release({"path": "A.PcbDoc"}), "lifecycle") == {"paths": ["C:\\Etch\\p\\A.PrjPcb"]}
