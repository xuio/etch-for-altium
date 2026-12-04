"""Output folders of apply-type actions are ready before any lock, backup or native work."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
needs_cli = pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")

# (file, method marker, refusal checks that must stay BEFORE the prepare, work that must come AFTER it)
REFUSALS = ("TestHostApproval.Gate(", "TestHostApproval.Preflight(", "ApprovalAttributionActions.Preflight(", "ApprovalInputGuard.Plan(")
WORK = ("ProviderStateLock.Acquire", "Backup(", "Context(client", "DM_OpenProject(", "WorkspaceActions.ResolveProject(", "Compare(client",
        "BuildFresh(client", "File.ReadAllBytes(destination)", "File.ReadAllBytes(output)")
WIRED = [
    ("AnnotationSwapActions.cs", '"design.annotation_swap.apply params"'),
    ("AnnotationSwapActions.cs", '"design.annotation_swap.trial params"'),
    ("DesignPcbStateActions.cs", '"design.pcb.apply params"'),
    ("DraftsmanStateActions.cs", '"design.draftsman.apply params"'),
    ("OutJobStateActions.cs", '"design.outjob.apply params"'),
    ("ProjectOptionsActions.cs", '"project.options.apply params"'),
    ("WorkspaceStateActions.cs", '"design.workspace.apply params"'),
    ("VariantStateActions.cs", '"design.variant.apply params"'),
    ("ProjectConvergenceActions.cs", '"project.convergence.apply params"'),
    ("SwapOptimizerActions.cs", '"design.swap_optimizer.run params"'),
    ("LibraryReleaseActions.cs", '"library.release.prepare params"'),
    ("LibraryReleaseActions.cs", '"library.release.publish params"'),
    ("LibraryStateActions.cs", '"library.converge params"'),
    ("LibrarySchemaActions.cs", '"library.schema.apply params"'),
    ("SchemaMigrationActions.cs", '"schema.migration.apply params"'),
    ("SchemaMigrationActions.cs", '"schema.migration.rollback params"'),
    ("SheetDrawingBookActions.cs", '"schematic.sheet_book.apply params"'),
    ("SheetDrawingPlanActions.cs", '"schematic.sheet_plan.apply params"'),
]


def _body(file: str, marker: str) -> str:
    source = (POC / file).read_text(encoding="utf-8")
    start = source.index(marker)
    end = source.find("    internal static object ", start)
    return source[start:end if end > 0 else len(source)]


@pytest.mark.parametrize("file,marker", WIRED, ids=[marker.strip('"').removesuffix(" params") for _, marker in WIRED])
def test_prepare_runs_after_refusals_and_before_any_lock_backup_or_native_work(file, marker):
    body = _body(file, marker)
    prepare = body.index("OutputFolders.")
    for refusal in REFUSALS:
        if refusal in body:
            assert body.index(refusal) < prepare, f"{refusal} must stay before the output-folder prepare"
    for work in WORK:
        if work in body:
            assert prepare < body.index(work), f"output folders must be ready before {work}"


def test_eco_prepares_in_both_branches_before_the_native_compare():
    body = _body("PcbEcoStateActions.cs", '"pcb.eco_from_schematic params"')
    plan_now, saved = body.index("if (planNow)\n"), body.index("        else\n", body.index("if (planNow)\n"))
    first, second = body.index("OutputFolders.", plan_now), body.index("OutputFolders.", saved)
    assert body.index("ApprovalAttributionActions.Preflight(") < first < body.index("Compare(client", plan_now) < saved
    assert body.index("ApprovalInputGuard.Plan(", saved) < second < body.index("Compare(client", saved)


def test_annotation_swap_declares_every_output_field_and_drc_checks_its_extension_first():
    body = _body("AnnotationSwapActions.cs", '"design.annotation_swap.apply params"')
    call = body[body.index("OutputFolders.Prepare("):]
    call = call[:call.index(";")]
    for field in ("attribution_ledger_path", "journal_path", "receipt_path", "sync_report_path", "sync_artifact_path", "drc_report_path", "artifact_path"):
        assert f'"{field}"' in call
    drc = (POC / "PcbActions.cs").read_text(encoding="utf-8")
    drc = drc[drc.index("internal static object RunDrc("):]
    assert drc.index("OutputFolders.RequireDrcReportExtension(report)") < drc.index("Directory.CreateDirectory") < drc.index("GetDocumentByPath")


def test_helper_is_shared_and_linked_into_the_worker():
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text()
    assert "OutputFolders.cs" in worker
    helper = (POC / "OutputFolders.cs").read_text(encoding="utf-8")
    assert "config.RequireAllowedPath" in helper and "OutputFolderCore" in helper
    assert not any("Directory.CreateDirectory" in line and "OutputFolders" in line for line in
                   "".join(_body(file, marker) for file, marker in WIRED).splitlines())


def _prepare(root: Path, *fields: str) -> subprocess.CompletedProcess:
    args = ["dotnet", str(CLI), "output-folders-prepare", "--root", str(root)]
    for field in fields:
        args += ["--field", field]
    return subprocess.run(args, capture_output=True, text=True)


def _error(result) -> dict:
    assert result.returncode == 3, result.stderr + result.stdout
    return json.loads(result.stderr.strip().splitlines()[-1])["error"]


@needs_cli
def test_missing_output_folders_are_created_and_existing_ones_left_alone(tmp_path):
    (tmp_path / "existing").mkdir()
    result = _prepare(tmp_path, f"journal_path={tmp_path / 'op01' / 'out' / 'journal.json'}",
                      f"drc_report_path={tmp_path / 'op01' / 'drc' / 'drc.TXT'}", f"receipt_path={tmp_path / 'existing' / 'r.json'}",
                      "artifact_path=")
    assert result.returncode == 0, result.stderr
    created = json.loads(result.stdout)["created"]
    assert sorted(Path(value).relative_to(tmp_path).as_posix() for value in created) == ["op01/drc", "op01/out"]
    assert (tmp_path / "op01" / "out").is_dir() and not any((tmp_path / "op01" / "out").iterdir())
    again = _prepare(tmp_path, f"journal_path={tmp_path / 'op01' / 'out' / 'journal.json'}")
    assert json.loads(again.stdout)["created"] == []


@needs_cli
@pytest.mark.parametrize("name", ["drc.json", "drc.htm", "drc"])
def test_drc_reports_altium_would_rename_are_refused_before_any_folder_is_made(tmp_path, name):
    body = _error(_prepare(tmp_path, f"drc_report_path={tmp_path / 'new' / name}"))
    assert body["status"] == 400 and body["code"] == "DRC_REPORT_EXTENSION_UNSUPPORTED"
    assert body["details"]["supported"] == [".txt", ".html"] and body["details"]["field"] == "drc_report_path"
    assert not (tmp_path / "new").exists()


@needs_cli
def test_paths_outside_the_allowed_roots_are_refused_and_nothing_is_created(tmp_path):
    allowed = tmp_path / "allowed"
    allowed.mkdir()
    body = _error(_prepare(allowed, f"receipt_path={allowed / 'a' / 'r.json'}", f"journal_path={tmp_path / 'outside' / 'j.json'}"))
    assert body["status"] == 403 and body["code"] == "PATH_NOT_ALLOWED"
    assert not (tmp_path / "outside").exists() and not (allowed / "a").exists()     # validated before any folder is made
