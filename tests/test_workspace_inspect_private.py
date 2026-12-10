"""workspace.inspect lists only projects below a granted work root; projects the operator opened elsewhere are only
counted (outside_work_root_project_count), and the focused project/document is null when it lies outside."""

from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path

from test_output_folders import CLI, needs_cli

ROOT = Path(__file__).resolve().parents[1]
WORKSPACE = ROOT / "native/managed-plugin/src/Etch.Plugin/WorkspaceActions.cs"
ROOTS = [r"C:\Etch", r"D:\Work\etch"]


def _inside(paths: list[str], roots: list[str] = ROOTS) -> dict:
    args = ["dotnet", str(CLI), "work-root-contains"]
    for path in paths:
        args += ["--path", path]
    for root in roots:
        args += ["--root", root]
    return json.loads(subprocess.run(args, capture_output=True, text=True, check=True).stdout)["inside"]


@needs_cli
def test_project_below_a_work_root_is_inside():
    assert _inside([r"C:\Etch\canaries\x\a.PrjPcb", r"d:\work\ETCH\b\b.PrjPcb"]) == {
        r"C:\Etch\canaries\x\a.PrjPcb": True,
        r"d:\work\ETCH\b\b.PrjPcb": True,
    }


@needs_cli
def test_operator_project_and_lookalike_paths_are_outside():
    paths = [r"D:\CAD\Altium\V5\V5.PrjPcb", r"C:\EtchX\a.PrjPcb", r"C:\Etch", r"C:\Etch\..\Users\a.PrjPcb", r"Etch\a.PrjPcb", ""]
    assert not any(_inside([p for p in paths if p]).values())
    assert _inside([r"C:\Etch\a.PrjPcb"], roots=[]) == {r"C:\Etch\a.PrjPcb": False}


def _inspect_source() -> str:
    source = WORKSPACE.read_text()
    start = source.index("internal static object Inspect()")
    return source[start:source.index("private sealed record CompileSourceGuard", start)]


def test_inspect_filters_projects_and_focus_by_work_root():
    body = _inspect_source()
    assert "ServerConfig.Load();" in body
    assert re.search(r"if \(!EtchPaths\.IsInWorkRoot\(project\.DM_ProjectFullPath\(\)\)\)\s*\{\s*outsideWorkRoot\+\+;\s*//[^\n]*\n\s*outsideHandles\.Add\(new \{ handle = OutsideProjectHandle\.Of\([^\n]*\);\s*continue;", body)
    assert "project_count = projects.Count" in body
    assert "outside_work_root_project_count = outsideWorkRoot" in body
    assert "project_count = workspace.DM_ProjectCount()" not in body
    assert "EtchPaths.IsInWorkRoot(focusedProjectPath) ? focusedProjectPath : null" in body
    assert "EtchPaths.IsInWorkRoot(focusedDocumentPath) ? focusedDocumentPath : null" in body
