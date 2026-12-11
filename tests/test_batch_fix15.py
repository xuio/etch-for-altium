"""BATCH-FIX15 (F16): the Status Report.Txt parser keeps bracketed file names whole.

Live case (schematic.export through an OutJob "AutoCAD dwg/dxf Schematic" output, medium "Folder Structure"):
Altium wrote `[Project Physical Documents].dwg` and reported it as
`Generated File[[Project Physical Documents].dwg]`; the parser cut the name at the first "]" and the run failed
422 REPORTED_OUTPUT_MISSING with missing_files ["[Project Physical Documents"]. Also: the schematic.export docs
must say that output_medium is required (the action refuses 400 FIELD_REQUIRED without it).
"""
from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
DWG = "[Project Physical Documents].dwg"

REPORT = f"""Output: AutoCAD dwg/dxf File Schematic
Type  : AutoCAD dwg/dxf Schematic
From  : Project [Sp.PrjPcb]
   Generated File[{DWG}]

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


def test_bracketed_name_written_is_not_missing(tmp_path: Path) -> None:
    out = check(tmp_path, REPORT, ["Status Report.Txt", DWG])
    assert out == {"reported": [DWG], "missing": []}


def test_bracketed_name_not_written_is_missing_whole(tmp_path: Path) -> None:
    out = check(tmp_path, REPORT, ["Status Report.Txt"])
    assert out == {"reported": [DWG], "missing": [DWG]}


def test_bracketed_name_in_a_folder_and_plain_names_together(tmp_path: Path) -> None:
    text = f"   Generated File[DWG\\{DWG}]\n   Generated File[Board.html]\n"
    out = check(tmp_path, text, ["DWG/" + DWG])
    assert out == {"reported": ["DWG\\" + DWG, "Board.html"], "missing": ["Board.html"]}


def test_schematic_export_docs_say_output_medium_is_required() -> None:
    text = (ROOT / "docs/MANAGED-API.md").read_text(encoding="utf-8")
    section = text[text.index("### Schematic DWG export (`schematic.export`)"):]
    section = section[: section.index("\n### ", 1)]
    assert re.search(r"`output_medium`[^.]*\brequired\b", section), "schematic.export docs must state output_medium is required"
    assert "FIELD_REQUIRED" in section
