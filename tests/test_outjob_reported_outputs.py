"""outjob.run refuses a run whose Status Report.Txt names a generated file that is not under the output folder
(reported_output_missing). Live case: a footprint comparison run reported Generated File[<project>.html] and wrote
only Status Report.Txt."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"

REPORT = """Output: Footprint Comparison Report
Type  : Footprint Comparison Report
From  : Project [Board.PrjPcb]
   Generated File[Board.html]

Files Generated   : 1
Documents Printed : 0
"""


def check(tmp_path: Path, text: str, existing: list[str]) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "input.json"
    path.write_text(json.dumps({"status_report_text": text, "existing": existing}))
    run = subprocess.run(["dotnet", str(CLI), "reported-outputs", "--input", str(path)], capture_output=True, text=True, check=True)
    return json.loads(run.stdout)


def test_report_without_its_file_is_missing(tmp_path: Path) -> None:
    out = check(tmp_path, REPORT, ["Status Report.Txt"])
    assert out == {"reported": ["Board.html"], "missing": ["Board.html"]}


def test_report_with_its_file_in_a_subfolder_passes(tmp_path: Path) -> None:
    assert check(tmp_path, REPORT, ["Status Report.Txt", "fpc\\board.HTML"])["missing"] == []


def test_reported_relative_path_must_match_exactly(tmp_path: Path) -> None:
    text = "   Generated File[Gerber\\Board.GTL]\n   Generated File[Gerber\\Board.GBL]\n"
    out = check(tmp_path, text, ["Gerber/Board.GTL", "Other\\Board.GBL"])
    assert out["missing"] == ["Gerber\\Board.GBL"]


def test_report_without_generated_lines_has_nothing_missing(tmp_path: Path) -> None:
    out = check(tmp_path, "Files Generated   : 0\n", [])
    assert out == {"reported": [], "missing": []}
