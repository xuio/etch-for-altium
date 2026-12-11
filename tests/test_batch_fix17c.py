"""BATCH-FIX17C: F23 (a rolled-back design.variant.apply leaves its observed bundle input untouched), F24 (advisory
warning when sheet_plan.plan adds a sheet no sheet symbol references), F18 additions from QUALIFY-ALL2."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from etch_for_altium import etch_upgrade_families as fam
from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _cli(tmp_path: Path, command: str, body: dict) -> dict:
    request = tmp_path / f"req-{command}-{len(list(tmp_path.glob('req-*.json')))}.json"
    request.write_text(json.dumps(body))
    out = subprocess.check_output(["dotnet", str(ensure_cli()), command, "--input", str(request)], text=True)
    return json.loads(out)


# ---------------------------------------------------------------- F23

def _bundle(tmp_path: Path) -> Path:
    root = tmp_path / "obs"
    (root / "collections").mkdir(parents=True)
    (root / "manifest.json").write_bytes(b'{"content_hash":"sha256:aa"}\n')
    (root / "collections" / "variants.json").write_bytes(b"[1,2,3]")
    return root


def test_f23_guard_restores_a_rewritten_bundle_byte_exact(tmp_path) -> None:
    root = _bundle(tmp_path)
    steps = [{"op": "write", "path": str(root / "manifest.json"), "text": '{"content_hash":"sha256:bb"}'},
             {"op": "delete", "path": str(root / "collections" / "variants.json")},
             {"op": "write", "path": str(root / "loss" / "report.json"), "text": "{}"}]
    result = _cli(tmp_path, "input-folder-guard", {"root": str(root), "steps": steps})
    assert result["unchanged_before_restore"] is False and result["unchanged"] is True
    assert result["restore"]["restored"] == ["collections/variants.json", "manifest.json"]
    assert result["restore"]["deleted"] == ["loss/report.json"]
    assert result["restore"]["removed_directories"] == ["loss"]
    assert (root / "manifest.json").read_bytes() == b'{"content_hash":"sha256:aa"}\n'
    assert not (root / "loss").exists()


def test_f23_guard_removes_a_bundle_that_did_not_exist(tmp_path) -> None:
    root = tmp_path / "fresh"
    result = _cli(tmp_path, "input-folder-guard", {"root": str(root), "steps": [
        {"op": "write", "path": str(root / "manifest.json"), "text": "{}"}]})
    assert result["unchanged"] is True and not root.exists()


def test_f23_variant_apply_rollback_restores_the_observed_bundle() -> None:
    apply = (PLUGIN / "VariantStateActions.cs").read_text(encoding="utf-8")
    body = apply[apply.index("internal static object Apply("):apply.index("private sealed record CurrentVariantRestore(")]
    capture = body.index("InputFolderGuard.Capture(input.ObservedRoot)")
    assert capture < body.index("var setters = 0;")          # kept before any mutation or pull
    catch = body[body.index("catch (Exception error)"):body.index('"VARIANT_ROLLBACK_FAILED"')]
    # the restore follows the verification pull (which writes into the observed root) and is then checked
    assert catch.index("VariantMirrorActions.Pull(") < catch.index("observedGuard.Restore()")
    assert "observedGuard.Unchanged()" in catch and '"observed_bundle_rollback"' in catch


# ---------------------------------------------------------------- F24

def _project(tmp_path: Path, sheets: dict[str, bytes]) -> Path:
    project = tmp_path / "P.PrjPcb"
    lines = ["[Design]"]
    for index, (name, data) in enumerate(sheets.items(), 1):
        (tmp_path / name).write_bytes(data)
        lines += [f"[Document{index}]", f"DocumentPath={name}"]
    project.write_text("\r\n".join(lines) + "\r\n")
    return project


def test_f24_warns_when_no_sheet_symbol_references_the_new_sheet(tmp_path) -> None:
    project = _project(tmp_path, {"Top.SchDoc": b"\xd0\xcf|RECORD=15|...|RECORD=33|TEXT=Other.SchDoc|"})
    result = _cli(tmp_path, "sheet-parent-check", {"project": str(project), "target": str(tmp_path / "New.SchDoc")})
    warning = result["warning"]
    assert warning["code"] == "NEW_SHEET_TOP_LEVEL" and warning["severity"] == "advisory"
    assert "sheet symbol" in warning["hint"] and "parent" in warning["hint"]


@pytest.mark.parametrize("data", [b"|RECORD=33|TEXT=new.schdoc|", "|TEXT=New.SchDoc|".encode("utf-16-le")])
def test_f24_no_warning_when_a_sheet_symbol_names_the_new_sheet(tmp_path, data) -> None:
    project = _project(tmp_path, {"Top.SchDoc": data})
    result = _cli(tmp_path, "sheet-parent-check", {"project": str(project), "target": str(tmp_path / "New.SchDoc")})
    assert result["warning"] is None


def test_f24_no_warning_for_a_new_project_or_an_existing_target(tmp_path) -> None:
    assert _cli(tmp_path, "sheet-parent-check", {"project": str(tmp_path / "None.PrjPcb"),
                                                 "target": str(tmp_path / "New.SchDoc")})["warning"] is None
    project = _project(tmp_path, {"Top.SchDoc": b"x", "New.SchDoc": b"y"})
    assert _cli(tmp_path, "sheet-parent-check", {"project": str(project),
                                                 "target": str(tmp_path / "New.SchDoc")})["warning"] is None


def test_f24_plan_reports_the_warning_and_never_blocks() -> None:
    actions = (PLUGIN / "SheetDrawingPlanActions.cs").read_text(encoding="utf-8")
    plan = actions[actions.index("internal static object Plan("):]
    plan = plan[:plan.index('authority = "host-side stable-address semantic plan"')]
    assert "SheetParentCheck.Warning(request.ProjectPath, request.TargetPath)" in plan
    assert "warnings" in plan
    assert "blockers\"]!.AsArray().Add" not in plan    # advisory only, never a blocker


# ---------------------------------------------------------------- F18 (QUALIFY-ALL2)

@pytest.mark.parametrize("family,route", [
    ("harness-multiboard", "multiboard.assembly.initialize"),
    ("draftsman", "design.draftsman.pull"),
    ("operations", "plan.attribution.query"),
    ("schematic-state", "schematic.refresh"),
    ("state", "schema.inspect"),
])
def test_f18c_qualify_all2_routes(family, route) -> None:
    entry = fam.MAINTAINER_PROVEN[family]
    assert route in entry["routes"]
    assert "QUALIFY-ALL2" in " ".join(entry["limits"])
    assert "proof_job" not in entry


def test_f18c_limits_name_the_open_points() -> None:
    assert "8db45676" in " ".join(fam.MAINTAINER_PROVEN["harness-multiboard"]["limits"])
    draftsman = " ".join(fam.MAINTAINER_PROVEN["draftsman"]["limits"])
    assert "loss_complete false" in draftsman and "2 loss blockers" in draftsman
    operations = fam.MAINTAINER_PROVEN["operations"]
    assert "plan.review" not in operations["routes"] and "plan.review" in " ".join(operations["limits"])
    # BATCH-FIX21 F18: plan.review is live-proven (LIVE-SWEEP2, job 72eae6dc); the limits say so, routes unchanged
    limits = " ".join(operations["limits"])
    assert "not live-proven" not in limits and "DOCUMENT_HASH_STALE" not in limits
    assert "LIVE-SWEEP2" in limits and "72eae6dc" in limits
