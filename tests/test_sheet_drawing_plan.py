from __future__ import annotations

import copy
import json
import subprocess
import tempfile
from pathlib import Path
import pytest


ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
ARTIFACTS = ROOT.parent / "sch-layout/test/__artifacts__"


def _base(objects: list[dict]) -> dict:
    return {
        "schema": "org.etch.sheet-drawing-plan",
        "version": "0.1.1",
        "project": {"project_ref": "TEST", "page_key": "TEST-1", "doc_name": "Test.SchDoc"},
        "sheet": {"format": "A4", "orientation": "landscape", "title_block": {}},
        "objects": objects,
        "expected_netlist": [{"net": "A", "members": ["R1.1"], "scope": "local"}],
        "bindings": {"schlib_content_hash": "sha256:" + "1" * 64, "prior_sheet_state": "new"},
    }


def _validate(plan: dict) -> tuple[int, dict]:
    assert CLI.exists(), f"Build ProviderDataCli first: {CLI}"
    with tempfile.TemporaryDirectory() as directory:
        path = Path(directory) / "plan.json"
        path.write_text(json.dumps(plan), encoding="utf-8")
        completed = subprocess.run(
            ["dotnet", str(CLI), "validate-sheet-plan", "--plan", str(path)],
            text=True,
            capture_output=True,
            check=False,
        )
        return completed.returncode, json.loads(completed.stdout)


def test_plain_interior_crossing_is_accepted() -> None:
    code, report = _validate(_base([
        {"kind": "wire", "id": "H", "vertices": [{"x": 0, "y": 1000000}, {"x": 2000000, "y": 1000000}]},
        {"kind": "wire", "id": "V", "vertices": [{"x": 1000000, "y": 0}, {"x": 1000000, "y": 2000000}]},
    ]))
    assert code == 0
    assert report["status"] == "valid"


def test_t_join_is_accepted() -> None:
    code, report = _validate(_base([
        {"kind": "wire", "id": "THROUGH", "vertices": [{"x": 0, "y": 1000000}, {"x": 1000000, "y": 1000000}, {"x": 2000000, "y": 1000000}]},
        {"kind": "wire", "id": "BRANCH", "vertices": [{"x": 1000000, "y": 0}, {"x": 1000000, "y": 1000000}]},
        {"kind": "junction", "at": {"x": 1000000, "y": 1000000}},
    ]))
    assert code == 0
    assert report["status"] == "valid"


def test_two_arm_continuation_junction_is_rejected() -> None:
    code, report = _validate(_base([
        {"kind": "wire", "id": "LEFT", "vertices": [{"x": 0, "y": 1000000}, {"x": 1000000, "y": 1000000}]},
        {"kind": "wire", "id": "RIGHT", "vertices": [{"x": 1000000, "y": 1000000}, {"x": 2000000, "y": 1000000}]},
        {"kind": "junction", "at": {"x": 1000000, "y": 1000000}},
    ]))
    assert code == 3
    assert "REDUNDANT_JUNCTION" in {row["code"] for row in report["violations"]}


def test_x_style_join_is_rejected() -> None:
    code, report = _validate(_base([
        {"kind": "wire", "id": "H", "vertices": [{"x": 0, "y": 1000000}, {"x": 1000000, "y": 1000000}, {"x": 2000000, "y": 1000000}]},
        {"kind": "wire", "id": "V", "vertices": [{"x": 1000000, "y": 0}, {"x": 1000000, "y": 1000000}, {"x": 1000000, "y": 2000000}]},
        {"kind": "junction", "at": {"x": 1000000, "y": 1000000}},
    ]))
    assert code == 3
    assert report["error_code"] == "PLAN_INVALID"
    assert "X_STYLE_JOIN" in {row["code"] for row in report["violations"]}


def test_mid_segment_t_join_without_vertex_is_rejected() -> None:
    code, report = _validate(_base([
        {"kind": "wire", "id": "THROUGH", "vertices": [{"x": 0, "y": 1000000}, {"x": 2000000, "y": 1000000}]},
        {"kind": "wire", "id": "BRANCH", "vertices": [{"x": 1000000, "y": 0}, {"x": 1000000, "y": 1000000}]},
        {"kind": "junction", "at": {"x": 1000000, "y": 1000000}},
    ]))
    assert code == 3
    assert "JUNCTION_VERTEX_REQUIRED" in {row["code"] for row in report["violations"]}


def test_same_sheet_named_connectivity_rejects_reused_ports() -> None:
    port = {"kind": "port", "id": "P1", "name": "LOCAL", "io_type": "input", "at": {"x": 0, "y": 0}, "width": 1000000}
    second = copy.deepcopy(port)
    second.update({"id": "P2", "at": {"x": 1000000, "y": 0}})
    code, report = _validate(_base([port, second]))
    assert code == 3
    assert "SAME_SHEET_PORT_REUSE" in {row["code"] for row in report["violations"]}


def test_bind_candidate_accepts_exact_prior_state_hash() -> None:
    prior = "sha256:" + "a" * 64
    with tempfile.TemporaryDirectory() as directory:
        source = Path(directory) / "source.json"
        output = Path(directory) / "bound.json"
        source.write_text(json.dumps(_base([])), encoding="utf-8")
        completed = subprocess.run(
            [
                "dotnet", str(CLI), "bind-sheet-plan",
                "--plan", str(source), "--output", str(output),
                "--schlib-content-hash", "sha256:" + "b" * 64,
                "--prior-sheet-state", prior,
            ],
            text=True,
            capture_output=True,
            check=False,
        )
        assert completed.returncode == 0, completed.stderr
        assert json.loads(output.read_text(encoding="utf-8"))["bindings"]["prior_sheet_state"] == prior


@pytest.mark.monorepo
def test_all_m8_golden_fixtures_pass_geometry_validation() -> None:
    for name in ("audio-17", "main-19", "main-29"):
        plan = json.loads((ARTIFACTS / f"{name}.plan.json").read_text(encoding="utf-8"))
        code, report = _validate(plan)
        assert code == 0, (name, report["violations"])
