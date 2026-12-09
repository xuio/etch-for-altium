"""PARAMS-OUT-OF-STEP: the catalogue is the contract (PARAMFIX1)."""
from __future__ import annotations

import json
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
PARAMS = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))["actions"]


def _compile_only_lists() -> str:
    text = (PLUGIN / "WorkspaceActions.cs").read_text(encoding="utf-8")
    start = text.index("internal static object Compile(")
    return text[start:text.index("var page = InspectionArtifacts.Page", start)]


def test_compile_diagnostics_honours_max_diagnostics() -> None:
    spec = PARAMS["project.compile_diagnostics"]
    assert spec["params"]["max_diagnostics"] == {"default": 0, "type": "integer"}
    assert "INSPECTION_PARAMETER_RENAMED" not in spec["errors"]
    assert spec["errors"].get("INVALID_MAX_DIAGNOSTICS") == 400
    head = _compile_only_lists()
    diagnostics_list, compile_list = re.findall(r'\[([^\]]*)\]', head)[:2]
    assert '"max_diagnostics"' in diagnostics_list
    assert '"max_diagnostics"' not in compile_list  # project.compile returns no diagnostics list
    body = (PLUGIN / "WorkspaceActions.cs").read_text(encoding="utf-8")
    assert "diagnostics_cut" in body and "max_diagnostics = " in body


def test_paths_check_marks_primitives_required() -> None:
    assert PARAMS["pcb.routing.paths.check"]["params"]["primitives"].get("required") is True
    assert "FIELD_REQUIRED" in PARAMS["pcb.routing.paths.check"]["errors"]


def test_bom_export_output_path_required_outside_native_formats() -> None:
    spec = PARAMS["bom.export"]["params"]["output_path"]
    assert spec.get("required") is True or "native" in str(spec.get("required_unless", ""))


def test_param_drift_report_is_current_and_deterministic() -> None:
    script = ROOT / "scripts/param_drift.py"
    result = subprocess.run([sys.executable, str(script), "--check"], capture_output=True, text=True, cwd=ROOT)
    assert result.returncode == 0, result.stderr
    report = (ROOT / "docs/param-drift.txt").read_text(encoding="utf-8")
    assert "\tproject.compile_diagnostics\tmax_diagnostics" not in report
    assert "unmarked-required\tpcb.routing.paths.check\tprimitives" not in report


def test_param_drift_check_fails_on_unexplained_and_stale_rows(monkeypatch, capsys) -> None:
    import importlib.util
    spec = importlib.util.spec_from_file_location("param_drift_under_test", ROOT / "scripts/param_drift.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    real = module.rows()
    assert module.main(["--check"]) == 0
    monkeypatch.setattr(module, "rows", lambda: real + [("unmarked-required", "demo.action", "demo_field")])
    monkeypatch.setattr(module, "render", lambda found: (ROOT / "docs/param-drift.txt").read_text(encoding="utf-8"))
    assert module.main(["--check"]) == 1
    assert "unexplained param drift row" in capsys.readouterr().err
    monkeypatch.setattr(module, "rows", lambda: [row for row in real if row[1] != "library.inspect"])
    assert module.main(["--check"]) == 1
    assert "stale EXPLAINED entry" in capsys.readouterr().err


def test_every_drift_row_carries_a_reason() -> None:
    rows = [line for line in (ROOT / "docs/param-drift.txt").read_text(encoding="utf-8").splitlines() if not line.startswith("#")]
    assert rows and all("\texplained: " in line for line in rows)
