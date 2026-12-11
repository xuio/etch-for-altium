"""BATCH-FIX19 (F17b).

BATCH-FIX16D live (par5): after workspace.open_project the current workspace .DsnWrk is itself modified, so
workspace.project_group.export refused 409 PROJECT_GROUP_UNSAVED_CHANGES listing only that file (job 14d64d62), in
place with if_hash too. Ruling (main 19:11): (a) the export's unsaved-document check ignores the current workspace
file (the export's subject, not an operator document); any other modified document still refuses 409. (b) the
lifecycle accepts the export's output file as the new current workspace (expected, declared), never as
JOB_DOCUMENT_REMAINED_OPEN / OPERATOR_DOCUMENT_UNEXPECTEDLY_CLOSED.
"""

from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
EXPORT, IMPORT = "workspace.project_group.export", "workspace.project_group.import"


def _cli(tmp_path: Path, command: str, **values) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "input.json"
    path.write_text(json.dumps(values), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), command, "--input", str(path)], text=True))


def _between(text: str, start: str, end: str) -> str:
    return text[text.index(start):text.index(end, text.index(start))]


def _subject(tmp_path: Path, document: str, workspace: str | None) -> bool:
    return _cli(tmp_path, "export-workspace-subject", document=document, workspace=workspace)["subject"]


# (a) ---------------------------------------------------------------------------------------------------------------

def test_export_subject_is_exactly_the_current_workspace_file(tmp_path):
    ws = r"C:\Etch\instances\par5\work\bf19\s4c.DsnWrk"
    assert _subject(tmp_path, ws, ws) is True
    assert _subject(tmp_path, ws.upper(), ws) is True
    # The never-saved default group is the current workspace by its unrooted name.
    assert _subject(tmp_path, "Project Group 1.DsnWrk", "Project Group 1.DsnWrk") is True
    # Anything else stays an operator document that refuses the export.
    assert _subject(tmp_path, r"C:\Etch\instances\par5\work\bf19\s4c\TOP.SchDoc", ws) is False
    assert _subject(tmp_path, r"C:\Etch\instances\par5\work\bf19\other.DsnWrk", ws) is False
    assert _subject(tmp_path, "Project Group 2.DsnWrk", "Project Group 1.DsnWrk") is False
    assert _subject(tmp_path, ws, None) is False
    assert _subject(tmp_path, ws, "") is False
    assert _subject(tmp_path, "", ws) is False
    # Only a project group file can be the subject, whatever the workspace path says.
    assert _subject(tmp_path, r"C:\w\Bench1R.PrjPcb", r"C:\w\Bench1R.PrjPcb") is False


def test_export_ignores_only_the_current_workspace_in_its_unsaved_check():
    source = (SRC / "Etch.Plugin/WorkspaceProjectGroupActions.cs").read_text(encoding="utf-8")
    save = _between(source, "internal static object Save(", "private static string GroupPath(")
    check = _between(save, "var modified =", "workspace.Export_ToFile(outPath);")
    assert "DocumentLifecycleCore.ExportWorkspaceSubject(" in check and "current" in check
    assert "PROJECT_GROUP_UNSAVED_CHANGES" in check
    # The check runs before both the in-place (if_hash) and the new-path export write.
    assert save.index("var modified =") < save.index("workspace.Export_ToFile(outPath);")
    # Import keeps its full check (a modified workspace or document still refuses the switch).
    opened = _between(source, "internal static object Open(", "internal static object Save(")
    assert "ExportWorkspaceSubject" not in opened and "UnsavedChanges(client, workspace)" in opened


# (b) ---------------------------------------------------------------------------------------------------------------

def test_export_output_is_the_expected_new_workspace(tmp_path):
    out, old = r"C:\w\s4c-2.DsnWrk", r"C:\w\s4c.DsnWrk"
    reported = [old, out]
    assert _cli(tmp_path, "lifecycle-workspace-switch", action=EXPORT, path=out, document_paths=reported)["expected"] is True
    assert _cli(tmp_path, "lifecycle-workspace-switch", action=EXPORT, path=out.lower(), document_paths=reported)["expected"] is True
    assert _cli(tmp_path, "lifecycle-workspace-switch", action=EXPORT, path=r"C:\w\x.DsnWrk", document_paths=reported)["expected"] is False
    assert _cli(tmp_path, "lifecycle-workspace-switch", action="workspace.open_project", path=out, document_paths=reported)["expected"] is False


def test_export_reports_its_output_and_the_lifecycle_keeps_it_before_any_close():
    source = (SRC / "Etch.Plugin/WorkspaceProjectGroupActions.cs").read_text(encoding="utf-8")
    save = _between(source, "internal static object Save(", "private static string GroupPath(")
    assert "document_paths = ReportedPaths(current, outPath)" in save
    lifecycle = (SRC / "Etch.Plugin/DocumentLifecycle.cs").read_text(encoding="utf-8")
    new_docs = _between(lifecycle, "foreach (var state in beforeClose.Values.Where(value => !_initial.ContainsKey(value.Key))", "WarmDocuments.Keep(_client, warm);")
    keep = new_docs.index("DocumentLifecycleCore.WorkspaceSwitchExpected(_job.Action, state.Path, resourceActuals.DocumentPaths)")
    assert keep < new_docs.index("if (!Close(state.Path))")
    assert '"job-retained-workspace"' in new_docs[keep:keep + 300]
    census = _between(lifecycle, "var remainingOwned =", "foreach (var value in remainingOwned)")
    assert "WorkspaceSwitchExpected(_job.Action, value.Path, resourceActuals.DocumentPaths)" in census
